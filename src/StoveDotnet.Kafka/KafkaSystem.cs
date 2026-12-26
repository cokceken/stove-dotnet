using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Networks;
using Testcontainers.Kafka;

namespace StoveDotnet.Kafka;

/// <summary>
/// A real Kafka broker for the application under test. Verification is black-box: Stove observes every topic through
/// its own consumer and reads consumer-group offsets, so the application needs no Stove-specific code.
/// </summary>
public sealed class KafkaSystem : ExposingSystem<KafkaOptions, KafkaExposedConfiguration>, IRunAware, IFailureDetailsProvider, ITestScopeAware
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly ScopedMessageBuffer<ObservedRecord> _store;
    private readonly CancellationTokenSource _stopping = new();
    private static readonly TimeSpan MinimumOffsetWait = TimeSpan.FromMilliseconds(250);
    // Next offset the observer will read, per partition. Written by the observer thread only.
    private readonly ConcurrentDictionary<TopicPartition, long> _observed = new();
    private IsolationLevel _observerIsolation = IsolationLevel.ReadCommitted;
    private readonly string _observerGroupId = $"stove-observer-{Guid.NewGuid():N}";
    private KafkaContainer? _container;
    private INetwork? _network;
    /// <summary>Whether Stove owns the broker container, as opposed to <see cref="KafkaOptions.UseExisting"/>.</summary>
    public bool IsManaged => Options.ExistingBootstrapServers is null;
    // Schema Registry plumbing: a private container network shared with the registry container. Set before startup.
    internal bool NeedsRegistryNetwork { get; set; }
    internal INetwork RegistryNetwork => _network ?? throw new InvalidOperationException("Kafka registry network is not running.");
    internal string RegistryBootstrapServers => Options.ExistingBootstrapServers ?? "stove-kafka:9093";
    private IProducer<byte[]?, byte[]?>? _producer;
    private IAdminClient? _admin;
    private Task? _observer;
    private int _disposed;

    /// <summary>
    /// Creates the system. Tests normally register it through the builder extension, which also applies the options
    /// callback.
    /// </summary>
    public KafkaSystem(string? name, KafkaOptions options)
        : base(name, options)
    {
        _store = new(options.Observation);
    }

    /// <summary>Admin client for anything the DSL does not cover (topics, groups, configs).</summary>
    public IAdminClient Admin => _admin ?? throw new InvalidOperationException($"{DisplayName} is not running yet.");

    /// <inheritdoc />
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Options.Security.Validate(Options.ExistingBootstrapServers is null);
        string bootstrapServers;
        var runMigrations = true;
        if (Options.ExistingBootstrapServers is { } existing)
        {
            bootstrapServers = existing;
            runMigrations = Options.RunMigrationsOnExisting;
        }
        else
        {
            var builder = Options.Security.ConfigureBroker(new KafkaBuilder(Options.Image));
            if (NeedsRegistryNetwork)
            {
                _network = new NetworkBuilder().Build();
                await _network.CreateAsync(cancellationToken).ConfigureAwait(false);
                builder = builder.WithNetwork(_network).WithNetworkAliases("stove-kafka");
            }
            _container = (Options.ConfigureContainer?.Invoke(builder) ?? builder).Build();
            await _container.StartAsync(cancellationToken).ConfigureAwait(false);
            bootstrapServers = new UriBuilder("tcp", _container.Hostname, _container.GetMappedPublicPort(KafkaBuilder.KafkaPort)).Uri.Authority;
        }

        var exposed = new KafkaExposedConfiguration(bootstrapServers) { Security = Options.Security };
        Expose(exposed);

        _admin = new AdminClientBuilder(ClientConfig(new AdminClientConfig())).Build();
        _producer = new ProducerBuilder<byte[]?, byte[]?>(ClientConfig(new ProducerConfig { Acks = Acks.All, LingerMs = 0 })).Build();

        // Building a native client does not connect. Verify TLS/authentication before migrations or the application.
        await Task.Run(() => Admin.GetMetadata(Options.StartupTimeout), cancellationToken).ConfigureAwait(false);

        if (runMigrations)
        {
            await Options.Migrations.RunAsync(new KafkaMigrationContext(_admin, exposed), cancellationToken).ConfigureAwait(false);
        }

        _observer = StartObserver();
    }

    /// <summary>Publishes <paramref name="message"/> as the running test, serialized with the configured serde.</summary>
    public async Task<TopicPartitionOffset> Publish<T>(string topic, T message, string? key = null, IDictionary<string, string>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        var test = StoveTestContext.Require();
        var data = Options.AsyncSerde is { } serde
            ? await serde.SerializeAsync(message, new SerializationContext(MessageComponentType.Value, topic), test.CancellationToken).ConfigureAwait(false)
            : Options.Serde.Serialize(message, typeof(T));
        return await PublishRaw(topic, data, key is null ? null : Encoding.UTF8.GetBytes(key), headers).ConfigureAwait(false);
    }

    /// <summary>Publishes raw bytes as the running test.</summary>
    public async Task<TopicPartitionOffset> PublishRaw(string topic, byte[]? value, byte[]? key = null, IDictionary<string, string>? headers = null)
    {
        var test = StoveTestContext.Require();
        var kafkaHeaders = new Headers();
        foreach (var (name, headerValue) in test.CorrelationHeaders().Concat(headers ?? new Dictionary<string, string>()))
        {
            kafkaHeaders.Remove(name);
            kafkaHeaders.Add(name, Encoding.UTF8.GetBytes(headerValue));
        }

        using var activity = test.StartCorrelatedActivity("stove.kafka.publish");
        var result = await Producer.ProduceAsync(
            topic,
            new Message<byte[]?, byte[]?> { Key = key, Value = value, Headers = kafkaHeaders },
            test.CancellationToken).ConfigureAwait(false);
        return result.TopicPartitionOffset;
    }

    /// <summary>Waits until a message of the running test matching <paramref name="condition"/> appears on the broker.</summary>
    public Task<ObservedMessage<T>> ShouldBePublished<T>(Func<ObservedMessage<T>, bool> condition, TimeSpan? timeout = null, string? topic = null) =>
        WaitForMessage(condition, timeout, record => topic is null || record.Topic == topic, "published");

    /// <summary>
    /// Observes for the entire specified interval and fails if a matching message was published. At the end of the
    /// interval it waits, up to <see cref="KafkaOptions.DefaultTimeout"/>, until Stove's observer has read everything
    /// the broker held at that moment, including topics created during the test, and fails when the observer cannot
    /// catch up. It cannot prove that no message arrives after the interval.
    /// </summary>
    public async Task ShouldNotBePublished<T>(Func<ObservedMessage<T>, bool> condition, TimeSpan within, string? topic = null)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (within <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(within), "An observation interval must be positive.");
        }

        var test = StoveTestContext.Require();
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            test.CancellationToken.ThrowIfCancellationRequested();
            var changed = _store.Changed.NextChange();
            var matches = await MatchingAsync(test, record => topic is null || record.Topic == topic, condition, firstOnly: true).ConfigureAwait(false);
            if (matches.Count > 0) throw Unexpected(matches[0]);

            var remaining = within - TimeProvider.System.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) break;
            try
            {
                await changed.WaitAsync(remaining, test.CancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Inspect once more at the end of the observation interval.
            }
        }

        var ends = await ObserverCaughtUp(test, topic).ConfigureAwait(false);
        var late = await MatchingAsync(
            test,
            record => ends.TryGetValue(new TopicPartition(record.Topic, record.Partition), out var end) && record.Offset < end,
            condition,
            firstOnly: true).ConfigureAwait(false);
        if (late.Count > 0) throw Unexpected(late[0]);
    }

    private static StoveAssertionException Unexpected<T>(ObservedMessage<T> message) =>
        new($"Unexpected {typeof(T).Name} observed at {message.Topic}[{message.Record.Partition}]@{message.Record.Offset}.");

    /// <summary>
    /// Takes the end offset of every observed partition and waits until the observer has read up to it. The observer
    /// finds a new topic only at its next metadata refresh, so "nothing seen yet" alone does not mean "nothing there".
    /// </summary>
    private async Task<IReadOnlyDictionary<TopicPartition, long>> ObserverCaughtUp(StoveTestContext test, string? topic)
    {
        Dictionary<TopicPartition, long>? ends = null;
        var behind = new List<TopicPartition>();
        await Eventually.UntilAsync(
            async ct =>
            {
                _store.Snapshot(test); // Throws when the observer has stopped; waiting for it would be pointless.
                try
                {
                    var partitions = await ObservedPartitions(topic, ct).ConfigureAwait(false);
                    ends ??= await EndOffsets(partitions).ConfigureAwait(false);
                    // A topic deleted meanwhile, for example by a parallel test, can never be caught up with.
                    foreach (var gone in ends.Keys.Except(partitions).ToList()) ends.Remove(gone);
                }
                catch (KafkaException ex) when (!ex.Error.IsFatal)
                {
                    return false; // For example a topic that is still electing its leader.
                }

                behind = ends.Where(e => e.Value > 0 && _observed.GetValueOrDefault(e.Key) < e.Value).Select(e => e.Key).ToList();
                return behind.Count == 0;
            },
            Options.DefaultTimeout,
            () => "Message observation incomplete: Stove's observer has not read everything the broker holds, so the absence of a message cannot be established. "
                + (ends is null
                    ? "The broker did not report the end offsets of the observed topics."
                    : $"Behind on: {string.Join(", ", behind.Take(10).Select(p => $"{p.Topic}[{p.Partition.Value}] at {_observed.GetValueOrDefault(p)} of {ends[p]}"))}."),
            cancellationToken: test.CancellationToken).ConfigureAwait(false);
        return ends!;
    }

    private async Task<List<TopicPartition>> ObservedPartitions(string? topic, CancellationToken cancellationToken)
    {
        // Metadata for all topics: asking for one by name could create it.
        var metadata = await Task.Run(() => Admin.GetMetadata(Options.DefaultTimeout), cancellationToken).ConfigureAwait(false);
        return metadata.Topics
            .Where(t => (topic is null || t.Topic == topic) && IsObserved(t.Topic))
            .SelectMany(t => t.Partitions.Select(p => new TopicPartition(t.Topic, p.PartitionId)))
            .ToList();
    }

    // librdkafka treats a subscription starting with ^ as a regular expression and anything else as a topic name.
    private bool IsObserved(string topic) => Options.ObservedTopicsPattern.StartsWith('^')
        ? Regex.IsMatch(topic, Options.ObservedTopicsPattern)
        : topic == Options.ObservedTopicsPattern;

    private async Task<Dictionary<TopicPartition, long>> EndOffsets(List<TopicPartition> partitions)
    {
        if (partitions.Count == 0) return [];
        var result = await Admin.ListOffsetsAsync(
            partitions.Select(p => new TopicPartitionOffsetSpec { TopicPartition = p, OffsetSpec = OffsetSpec.Latest() }),
            new ListOffsetsOptions { IsolationLevel = _observerIsolation, RequestTimeout = Options.DefaultTimeout }).ConfigureAwait(false);
        return result.ResultInfos.ToDictionary(r => r.TopicPartitionOffsetError.TopicPartition, r => r.TopicPartitionOffsetError.Offset.Value);
    }

    /// <summary>
    /// Waits until a matching message exists and a consumer group (other than Stove's) has committed past it. Consumer
    /// groups come from <see cref="KafkaOptions.ConsumerGroups"/> unless <paramref name="consumerGroup"/> is given.
    /// </summary>
    public async Task<ObservedMessage<T>> ShouldBeConsumed<T>(
        Func<ObservedMessage<T>, bool> condition,
        TimeSpan? timeout = null,
        string? topic = null,
        string? consumerGroup = null)
    {
        var test = StoveTestContext.Require();
        var wait = timeout ?? Options.DefaultTimeout;
        var started = TimeProvider.System.GetTimestamp();
        var message = await ShouldBePublished(condition, wait, topic).ConfigureAwait(false);
        var record = message.Record;

        var lastSeen = new Dictionary<string, long>(StringComparer.Ordinal);
        await Eventually.UntilAsync(
            async ct =>
            {
                foreach (var group in await ConsumerGroups(consumerGroup, ct).ConfigureAwait(false))
                {
                    var committed = await CommittedOffset(group, record.Topic, record.Partition).ConfigureAwait(false);
                    lastSeen[group] = committed;
                    if (committed > record.Offset)
                    {
                        return true;
                    }
                }

                return false;
            },
            // Finding the message may have used the whole budget; still read the committed offsets once.
            (wait - TimeProvider.System.GetElapsedTime(started)) is var remaining && remaining > MinimumOffsetWait ? remaining : MinimumOffsetWait,
            () => $"{typeof(T).Name} at {record.Topic}[{record.Partition}]@{record.Offset} was published but not consumed. " +
                  $"Committed offsets: {(lastSeen.Count == 0 ? "(no consumer groups found)" : string.Join(", ", lastSeen.Select(g => $"{g.Key}={g.Value}")))}",
            cancellationToken: test.CancellationToken).ConfigureAwait(false);

        return message;
    }

    /// <summary>Waits until a matching message of the running test appears on an error topic (see <see cref="KafkaOptions.ErrorTopicSuffixes"/>).</summary>
    public Task<ObservedMessage<T>> ShouldBeFailed<T>(Func<ObservedMessage<T>, bool> condition, TimeSpan? timeout = null) =>
        WaitForMessage(condition, timeout, record => Options.ErrorTopicSuffixes.Any(s => record.Topic.EndsWith(s, StringComparison.Ordinal)), "published to an error topic");

    /// <summary>
    /// Messages of the running test observed so far that deserialize to <typeparamref name="T"/>, without waiting.
    /// Registry-backed formats may fetch a schema while decoding.
    /// </summary>
    public Task<IReadOnlyList<ObservedMessage<T>>> Peek<T>(string? topic = null) =>
        MatchingAsync<T>(StoveTestContext.Require(), record => topic is null || record.Topic == topic, _ => true);

    /// <inheritdoc />
    public async Task<FailureDetails?> DescribeAsync(StoveTestContext test, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(test);
        var snapshot = _store.Inspect(test);
        var records = snapshot.Records;
        var content = new StringBuilder().AppendLine(CultureInfo.InvariantCulture, $"Messages observed ({records.Count}):");
        if (snapshot.Error is not null) content.AppendLine(snapshot.Error);
        using var limit = DescriptionLimit(cancellationToken);
        foreach (var record in records.TakeLast(50))
        {
            var value = await DescribeValue(test, record, limit.Token).ConfigureAwait(false);
            content.AppendLine(CultureInfo.InvariantCulture,
                $"  {record.Topic}[{record.Partition}]@{record.Offset} key={TextOrSize(record.Key)} value={value}");
        }

        return new FailureDetails(Name is null ? "kafka" : $"kafka '{Name}'", content.ToString().TrimEnd());
    }

    private async Task<ObservedMessage<T>> WaitForMessage<T>(
        Func<ObservedMessage<T>, bool> condition,
        TimeSpan? timeout,
        Func<ObservedRecord, bool> recordFilter,
        string expectation)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var test = StoveTestContext.Require();
        ObservedMessage<T>? match = null;
        await Eventually.UntilAsync(
            async _ =>
            {
                var matches = await MatchingAsync(test, recordFilter, condition, firstOnly: true).ConfigureAwait(false);
                match = matches.Count > 0 ? matches[0] : null;
                return match is not null;
            },
            timeout ?? Options.DefaultTimeout,
            // The description callback is synchronous. This runs once, after the wait has failed, and is time-limited.
            () => $"no {typeof(T).Name} matching the condition was {expectation}. {Task.Run(() => DescribeObserved(test)).GetAwaiter().GetResult()}",
            _store.Changed,
            cancellationToken: test.CancellationToken).ConfigureAwait(false);
        return match!;
    }

    private async Task<IReadOnlyList<ObservedMessage<T>>> MatchingAsync<T>(StoveTestContext test, Func<ObservedRecord, bool> recordFilter, Func<ObservedMessage<T>, bool> condition, bool firstOnly = false)
    {
        test.CancellationToken.ThrowIfCancellationRequested();
        var matches = new List<ObservedMessage<T>>();
        foreach (var record in Owned(test).Where(recordFilter))
        {
            if (record.Value is null) continue;
            T value;
            try
            {
                var decoded = Options.AsyncSerde is { } serde
                    ? await serde.DeserializeAsync<T>(record.Value, new SerializationContext(MessageComponentType.Value, record.Topic), test.CancellationToken).ConfigureAwait(false)
                    : Options.Serde.Deserialize(record.Value, typeof(T));
                if (decoded is not T typed) continue;
                value = typed;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                // A record in a different format or schema is not a match for T.
                continue;
            }
            var message = new ObservedMessage<T>(value, record);
            if (condition(message))
            {
                matches.Add(message);
                if (firstOnly) break;
            }
        }
        return matches;
    }

    /// <inheritdoc />
    public Task OnTestStartedAsync(StoveTestContext test) { _store.Start(test); return Task.CompletedTask; }
    /// <inheritdoc />
    public Task OnTestEndedAsync(StoveTestContext test, Exception? failure) { _store.End(test, failure); return Task.CompletedTask; }

    private IEnumerable<ObservedRecord> Owned(StoveTestContext test) => _store.Snapshot(test);

    private async Task<string> DescribeObserved(StoveTestContext test)
    {
        var records = Owned(test).ToList();
        if (records.Count == 0) return "No messages were observed for this test.";
        using var limit = DescriptionLimit(CancellationToken.None);
        var described = new List<string>();
        foreach (var r in records.TakeLast(10))
        {
            described.Add($"{r.Topic}@{r.Offset} {await DescribeValue(test, r, limit.Token).ConfigureAwait(false)}");
        }

        return "Observed: " + string.Join("; ", described);
    }

    // Decoding may ask the schema registry. When that is slow or down, the report falls back to sizes.
    private static CancellationTokenSource DescriptionLimit(CancellationToken cancellationToken)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        return limit;
    }

    private async Task<string> DescribeValue(StoveTestContext test, ObservedRecord record, CancellationToken cancellationToken)
    {
        if (record.Value is not { } value) return "(null)";
        string? text = null;
        if (Options.AsyncSerde is { } serde)
        {
            try
            {
                text = await serde.DescribeAsync(value, new SerializationContext(MessageComponentType.Value, record.Topic), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Not in the serde's format, or its schema cannot be read right now.
            }
        }

        return Truncate(test, text ?? TextOrSize(value));
    }

    private static string TextOrSize(byte[]? data)
    {
        if (data is null) return "(null)";
        try
        {
            var text = StrictUtf8.GetString(data);
            if (!text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'))) return text;
        }
        catch (DecoderFallbackException)
        {
            // Binary.
        }

        return $"({data.Length} bytes, not text)";
    }

    private async Task<IReadOnlyList<string>> ConsumerGroups(string? requested, CancellationToken cancellationToken)
    {
        if (requested is not null)
        {
            return [requested];
        }

        if (Options.ConsumerGroups.Count > 0)
        {
            return Options.ConsumerGroups.ToList();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var groups = await Admin.ListConsumerGroupsAsync().ConfigureAwait(false);
        return groups.Valid.Select(g => g.GroupId).Where(g => !g.StartsWith("stove-observer-", StringComparison.Ordinal)).ToList();
    }

    private async Task<long> CommittedOffset(string group, string topic, int partition)
    {
        var results = await Admin.ListConsumerGroupOffsetsAsync(
            [new ConsumerGroupTopicPartitions(group, [new TopicPartition(topic, partition)])]).ConfigureAwait(false);
        return results.SelectMany(r => r.Partitions)
            .Where(p => p.Topic == topic && p.Partition.Value == partition && p.Offset != Offset.Unset)
            .Select(p => p.Offset.Value)
            .DefaultIfEmpty(-1)
            .Max();
    }

    private Task StartObserver()
    {
        var config = ClientConfig(new ConsumerConfig
        {
            GroupId = _observerGroupId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            TopicMetadataRefreshIntervalMs = 1000,
            AllowAutoCreateTopics = false,
        });

        // End-of-partition events move the position past records the consumer never returns, such as transaction markers.
        config.EnablePartitionEof = true;
        _observerIsolation = config.IsolationLevel ?? IsolationLevel.ReadCommitted;

        var consumer = new ConsumerBuilder<byte[]?, byte[]?>(config)
            .SetErrorHandler((_, _) => { })
            // The observer commits nothing, so without this every new topic (a rebalance) would make it read all
            // partitions from the beginning again and report the same messages twice.
            .SetPartitionsAssignedHandler((c, assigned) =>
            {
                foreach (var gone in _observed.Keys.Except(assigned.Concat(c.Assignment)).ToList()) _observed.TryRemove(gone, out _);
                return assigned.Select(p => new TopicPartitionOffset(p, _observed.TryGetValue(p, out var next) ? next : Offset.Unset)).ToList();
            })
            .Build();
        consumer.Subscribe(Options.ObservedTopicsPattern);

        return Task.Factory.StartNew(() =>
        {
            using (consumer)
            {
                while (!_stopping.IsCancellationRequested)
                {
                    try
                    {
                        var result = consumer.Consume(TimeSpan.FromMilliseconds(100));
                        if (result is null) continue;
                        if (result.IsPartitionEOF)
                        {
                            _observed[result.TopicPartition] = result.Offset.Value;
                        }
                        else if (result.Message is { } message)
                        {
                            var record = new ObservedRecord(
                                result.Topic,
                                result.Partition.Value,
                                result.Offset.Value,
                                message.Key,
                                message.Value,
                                (message.Headers ?? [])
                                    .GroupBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
                                    .ToDictionary(g => g.Key, g => Encoding.UTF8.GetString(g.Last().GetValueBytes() ?? []), StringComparer.OrdinalIgnoreCase),
                                message.Timestamp.UtcDateTime);
                            _store.Add(record, (long)(record.Key?.Length ?? 0) + (record.Value?.Length ?? 0)
                                + Encoding.UTF8.GetByteCount(record.Topic) + record.Headers.Sum(h => (long)Encoding.UTF8.GetByteCount(h.Key) + Encoding.UTF8.GetByteCount(h.Value)),
                                record.Header(StoveHeaders.TestId), record.Header(StoveHeaders.Traceparent));
                            _observed[result.TopicPartition] = result.Offset.Value + 1;
                        }
                    }
                    catch (ConsumeException ex) when (!ex.Error.IsFatal)
                    {
                        // Transient broker errors (e.g. topic being created); keep observing.
                    }
                    catch (Exception ex)
                    {
                        _store.Fail($"Kafka observer stopped: {ex.Message}");
                        break;
                    }
                }

                consumer.Close();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private IProducer<byte[]?, byte[]?> Producer => _producer ?? throw new InvalidOperationException($"{DisplayName} is not running yet.");

    private TConfig ClientConfig<TConfig>(TConfig config) where TConfig : ClientConfig
    {
        config.BootstrapServers = ExposedConfiguration.BootstrapServers;
        Options.ConfigureClient?.Invoke(config);
        Options.Security.ApplyTo(config);
        return config;
    }

    private static string Truncate(StoveTestContext test, string value)
    {
        var safe = test.Redact(value);
        return safe.Length <= 200 ? safe : string.Concat(safe.AsSpan(0, 200), "...");
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await DisposeResourcesAsync(
            () => new ValueTask(_stopping.CancelAsync()),
            () => _observer is null ? ValueTask.CompletedTask : new ValueTask(_observer),
            () => _admin is not null && Options.Cleanup is not null
                ? new ValueTask(Options.Cleanup(_admin, CancellationToken.None)) : ValueTask.CompletedTask,
            async () =>
            {
                if (_admin is not null && _container is null && _observer is not null)
                {
                    try
                    {
                        await _admin.DeleteGroupsAsync([_observerGroupId]).ConfigureAwait(false);
                    }
                    catch (DeleteGroupsException)
                    {
                        // The observer never committed, so the group may not exist.
                    }
                }
            },
            () => { _producer?.Dispose(); return ValueTask.CompletedTask; },
            () => { _admin?.Dispose(); return ValueTask.CompletedTask; },
            () => { _stopping.Dispose(); return ValueTask.CompletedTask; },
            () => _container?.DisposeAsync() ?? ValueTask.CompletedTask,
            () => _network?.DisposeAsync() ?? ValueTask.CompletedTask).ConfigureAwait(false);
    }
}

/// <summary>Registers the module on a <see cref="StoveBuilder"/> and resolves it from a test context.</summary>
public static class KafkaStoveExtensions
{
    /// <summary>Registers the default (unnamed) instance.</summary>
    public static StoveBuilder WithKafka(this StoveBuilder builder, Action<KafkaOptions>? configure = null) =>
        builder.WithKafka(name: null, configure);

    /// <summary>
    /// Registers a named instance, so several of the same kind can run side by side. Resolve it in a test by
    /// passing the same name to the accessor.
    /// </summary>
    public static StoveBuilder WithKafka(this StoveBuilder builder, string? name, Action<KafkaOptions>? configure = null)
    {
        var options = new KafkaOptions();
        configure?.Invoke(options);
        return builder.WithSystem(new KafkaSystem(name, options));
    }

    /// <summary>
    /// The system registered on the running environment: the instance with the given name; without a name, the
    /// unnamed instance or the only one registered.
    /// </summary>
    public static KafkaSystem Kafka(this StoveTestContext test, string? name = null) => test.GetSystem<KafkaSystem>(name);
}
