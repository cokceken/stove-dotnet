using System.Text.Json;
using Azure.Messaging.ServiceBus;

namespace StoveDotnet.Azure.ServiceBus;

/// <summary>A message read from Service Bus with its body deserialized.</summary>
/// <param name="Value">The deserialized JSON body.</param>
/// <param name="NativeMessage">The SDK message, for properties, sequence number and state.</param>
public sealed record AzureServiceBusMessage<T>(T Value, ServiceBusReceivedMessage NativeMessage);

/// <summary>
/// A queue, topic or subscription of the running namespace. Obtain it from <see
/// cref="AzureServiceBusSystem.Queue"/>, <see cref="AzureServiceBusSystem.Topic"/> or <see
/// cref="AzureServiceBusSystem.Subscription"/>.
/// </summary>
public sealed class AzureServiceBusEntity
{
    private readonly AzureServiceBusSystem _system;
    private readonly string _entity;
    private readonly string? _subscription;
    private readonly bool _canSend;

    internal AzureServiceBusEntity(AzureServiceBusSystem system, string entity, string? subscription, bool canSend)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entity);
        if (subscription is not null) ArgumentException.ThrowIfNullOrWhiteSpace(subscription);
        _system = system;
        _entity = entity;
        _subscription = subscription;
        _canSend = canSend;
    }

    /// <summary>
    /// Publishes <paramref name="value"/> as JSON to the queue or topic, carrying the running test's correlation
    /// properties.
    /// </summary>
    public async Task Publish<T>(T value, IDictionary<string, object>? applicationProperties = null)
        => await Publish(_system.CreateMessage(value, applicationProperties)).ConfigureAwait(false);

    /// <summary>Sends a native message after applying this test's correlation properties.</summary>
    public async Task Publish(ServiceBusMessage message)
    {
        EnsureCanSend();
        ArgumentNullException.ThrowIfNull(message);
        var test = StoveTestContext.Require();
        using var activity = test.StartCorrelatedActivity("stove.azure.servicebus.publish");
        ApplyCorrelation(message, test);
        await using var sender = _system.Client.CreateSender(_entity);
        await sender.SendMessageAsync(message, test.CancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Schedules <paramref name="value"/> as JSON for delivery at <paramref name="enqueueAt"/> and returns the
    /// sequence number, which can cancel it.
    /// </summary>
    public async Task<long> Schedule<T>(T value, DateTimeOffset enqueueAt, IDictionary<string, object>? applicationProperties = null)
        => await Schedule(_system.CreateMessage(value, applicationProperties), enqueueAt).ConfigureAwait(false);

    /// <summary>Schedules a native message after applying this test's correlation properties.</summary>
    public async Task<long> Schedule(ServiceBusMessage message, DateTimeOffset enqueueAt)
    {
        EnsureCanSend();
        ArgumentNullException.ThrowIfNull(message);
        var test = StoveTestContext.Require();
        using var activity = test.StartCorrelatedActivity("stove.azure.servicebus.schedule");
        ApplyCorrelation(message, test);
        await using var sender = _system.Client.CreateSender(_entity);
        var sequenceNumber = await sender.ScheduleMessageAsync(
            message, enqueueAt, test.CancellationToken).ConfigureAwait(false);
        _system.TrackScheduled(_entity, sequenceNumber, test);
        return sequenceNumber;
    }

    /// <summary>Non-destructively peeks correlated broker state. Results are bounded by MaxPeekMessages.</summary>
    public async Task<IReadOnlyList<AzureServiceBusMessage<T>>> Peek<T>()
    {
        var test = StoveTestContext.Require();
        var messages = await PeekEntity(test.CancellationToken).ConfigureAwait(false);
        return messages.Where(m => _system.Owns(m, test)).Select(Deserialize<T>).Where(m => m is not null).Cast<AzureServiceBusMessage<T>>().ToArray();
    }

    /// <summary>
    /// Waits until a scheduled message of the running test matches <paramref name="condition"/>. Inspects broker
    /// state without receiving, so the message stays scheduled.
    /// </summary>
    public async Task<AzureServiceBusMessage<T>> ShouldBeScheduled<T>(
        Func<AzureServiceBusMessage<T>, bool> condition,
        TimeSpan? timeout = null)
    {
        EnsureCanSend();
        ArgumentNullException.ThrowIfNull(condition);
        var test = StoveTestContext.Require();
        AzureServiceBusMessage<T>? match = null;
        var inspected = 0;
        await Eventually.UntilAsync(async ct =>
        {
            var messages = await PeekEntity(ct).ConfigureAwait(false);
            inspected = messages.Count;
            match = messages.Where(m => m.State == ServiceBusMessageState.Scheduled && _system.Owns(m, test))
                .Select(Deserialize<T>).Where(m => m is not null).Cast<AzureServiceBusMessage<T>>().FirstOrDefault(condition);
            return match is not null;
        }, timeout ?? _system.Options.DefaultTimeout,
        () => $"No correlated scheduled {typeof(T).Name} matching the condition was found on '{_entity}'."
            + (inspected < _system.Options.MaxPeekMessages ? "" : $" Only the first {inspected} messages were inspected; raise MaxPeekMessages to look further."),
        cancellationToken: test.CancellationToken).ConfigureAwait(false);
        _system.TrackScheduled(_entity, match!.NativeMessage.SequenceNumber, test);
        return match;
    }

    /// <summary>
    /// Destructively receives the next message in peek-lock mode. Do not share this entity with another test receiver
    /// or the application under test; correlation cannot prevent competing consumers from acquiring the lock first.
    /// </summary>
    public async Task<AzureServiceBusDelivery<T>> Receive<T>(TimeSpan? timeout = null)
    {
        var test = StoveTestContext.Require();
        var receiver = CreateReceiver();
        try
        {
            var message = await receiver.ReceiveMessageAsync(timeout ?? _system.Options.DefaultTimeout, test.CancellationToken).ConfigureAwait(false)
                ?? throw new StoveTimeoutException($"No message was received from '{Path}'.");
            if (!_system.Owns(message, test))
            {
                await receiver.AbandonMessageAsync(message, cancellationToken: test.CancellationToken).ConfigureAwait(false);
                throw new StoveAssertionException($"The next message on '{Path}' belongs to another or no test. Receive is destructive and requires an exclusive entity when tests overlap.");
            }
            if (Deserialize<T>(message) is not { } decoded)
            {
                // Without this the message stays locked, and looks lost, until the broker's lock expires.
                await receiver.AbandonMessageAsync(message, cancellationToken: test.CancellationToken).ConfigureAwait(false);
                throw new StoveAssertionException($"Message '{message.MessageId}' on '{Path}' is not valid {typeof(T).Name} JSON.");
            }

            return new AzureServiceBusDelivery<T>(decoded.Value, message, receiver, test.CancellationToken);
        }
        catch
        {
            await receiver.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // One peek returns as many messages as the broker chooses to put in a batch, often far fewer than asked for.
    private async Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekEntity(CancellationToken cancellationToken)
    {
        var limit = _system.Options.MaxPeekMessages;
        var messages = new List<ServiceBusReceivedMessage>();
        await using var receiver = CreateReceiver();
        while (messages.Count < limit)
        {
            // Without a sequence number the receiver continues after the last message it peeked.
            var batch = await receiver.PeekMessagesAsync(limit - messages.Count, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (batch.Count == 0) break;
            messages.AddRange(batch);
        }
        return messages;
    }

    private ServiceBusReceiver CreateReceiver()
    {
        var options = new ServiceBusReceiverOptions { ReceiveMode = ServiceBusReceiveMode.PeekLock };
        return _subscription is null
            ? _system.Client.CreateReceiver(_entity, options)
            : _system.Client.CreateReceiver(_entity, _subscription, options);
    }

    private AzureServiceBusMessage<T>? Deserialize<T>(ServiceBusReceivedMessage message)
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(message.Body.ToMemory().Span, _system.Options.JsonSerializerOptions);
            return value is null ? null : new(value, message);
        }
        catch (JsonException) { return null; }
    }

    private string Path => _subscription is null ? _entity : $"{_entity}/Subscriptions/{_subscription}";
    private static void ApplyCorrelation(ServiceBusMessage message, StoveTestContext test)
    {
        foreach (var (key, value) in test.CorrelationHeaders()) message.ApplicationProperties[key] = value;
    }

    private void EnsureCanSend()
    {
        if (!_canSend) throw new InvalidOperationException($"'{Path}' is a subscription and cannot be used as a send target.");
    }
}

/// <summary>
/// A message received in peek-lock mode. Settle it exactly once with <see cref="Complete"/>, <see cref="Abandon"/>,
/// <see cref="DeadLetter"/> or <see cref="Defer"/>, then dispose it.
/// </summary>
public sealed class AzureServiceBusDelivery<T> : IAsyncDisposable
{
    private readonly ServiceBusReceiver _receiver;
    private readonly CancellationToken _cancellationToken;
    private int _settled;

    internal AzureServiceBusDelivery(T value, ServiceBusReceivedMessage nativeMessage, ServiceBusReceiver receiver, CancellationToken cancellationToken)
    {
        Value = value;
        NativeMessage = nativeMessage;
        _receiver = receiver;
        _cancellationToken = cancellationToken;
    }

    /// <summary>The deserialized JSON body.</summary>
    public T Value { get; }
    /// <summary>The SDK message, for properties, delivery count and lock details.</summary>
    public ServiceBusReceivedMessage NativeMessage { get; }

    /// <summary>Completes the message, removing it from the entity.</summary>
    public Task Complete() => Settle(ct => _receiver.CompleteMessageAsync(NativeMessage, ct));
    /// <summary>
    /// Releases the lock so the message is delivered again, optionally changing application properties.
    /// </summary>
    public Task Abandon(IDictionary<string, object>? propertiesToModify = null) =>
        Settle(ct => _receiver.AbandonMessageAsync(NativeMessage, propertiesToModify, ct));
    /// <summary>Moves the message to the dead-letter subqueue with an optional reason and description.</summary>
    public Task DeadLetter(string? reason = null, string? description = null) =>
        Settle(ct => _receiver.DeadLetterMessageAsync(NativeMessage, reason, description, ct));
    /// <summary>Defers the message; it can only be received again by its sequence number.</summary>
    public Task Defer(IDictionary<string, object>? propertiesToModify = null) =>
        Settle(ct => _receiver.DeferMessageAsync(NativeMessage, propertiesToModify, ct));

    private async Task Settle(Func<CancellationToken, Task> action)
    {
        if (Interlocked.CompareExchange(ref _settled, -1, 0) != 0)
            throw new InvalidOperationException("The Service Bus delivery is already settled or settlement is in progress.");
        try
        {
            await action(_cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _settled, 1);
        }
        catch
        {
            Volatile.Write(ref _settled, 0);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _settled, 1, 0) == 0)
        {
            try { await _receiver.AbandonMessageAsync(NativeMessage, cancellationToken: CancellationToken.None).ConfigureAwait(false); }
            catch (ServiceBusException) { }
        }
        await _receiver.DisposeAsync().ConfigureAwait(false);
    }
}
