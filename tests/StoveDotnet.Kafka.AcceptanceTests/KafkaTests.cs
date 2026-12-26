using Confluent.Kafka;
using Confluent.Kafka.Admin;
using StoveDotnet.Kafka;
using Xunit;

namespace StoveDotnet.Kafka.AcceptanceTests;

public sealed class KafkaFixture : IAsyncLifetime
{
    public Stove Stove { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Stove = await StoveBuilder.Create()
            .WithKafka(o => o.Migrations.Add((ctx, _) => ctx.Admin.CreateTopicsAsync(
            [
                new TopicSpecification { Name = "orders.created", NumPartitions = 1, ReplicationFactor = 1 },
                new TopicSpecification { Name = "orders.unconsumed", NumPartitions = 1, ReplicationFactor = 1 },
            ])))
            .StartAsync();
    }

    public async ValueTask DisposeAsync() => await Stove.DisposeAsync();
}

public sealed record OrderCreated(string OrderId, decimal Amount);

public sealed class KafkaTests(KafkaFixture fixture) : IClassFixture<KafkaFixture>
{
    private readonly Stove _stove = fixture.Stove;

    [Fact]
    public Task Published_messages_are_observed() => _stove.Test(async t =>
    {
        await t.Kafka().Publish("orders.created", new OrderCreated("o-1", 10m), key: "o-1");

        var message = await t.Kafka().ShouldBePublished<OrderCreated>(m => m.Value.OrderId == "o-1");

        Assert.Equal("orders.created", message.Topic);
        Assert.Equal("o-1", message.Key);
        Assert.Equal(t.TestId, message.Headers[StoveHeaders.TestId]);
    });

    [Fact]
    public Task Consumed_when_a_consumer_group_commits_past_the_message() => _stove.Test(async t =>
    {
        var kafka = t.Kafka();
        await kafka.Publish("orders.created", new OrderCreated("o-2", 20m));

        await ConsumeAndCommit(kafka, "orders-app", "orders.created", t.CancellationToken);

        await kafka.ShouldBeConsumed<OrderCreated>(m => m.Value.OrderId == "o-2", consumerGroup: "orders-app");
    });

    [Fact]
    public Task Not_consumed_messages_time_out_with_details() => _stove.Test(async t =>
    {
        await t.Kafka().Publish("orders.unconsumed", new OrderCreated("o-3", 30m));

        var error = await Assert.ThrowsAsync<StoveTimeoutException>(() =>
            t.Kafka().ShouldBeConsumed<OrderCreated>(m => m.Value.OrderId == "o-3", TimeSpan.FromSeconds(8), consumerGroup: "nobody"));

        Assert.Contains("was published but not consumed", error.Message, StringComparison.Ordinal);
    });

    [Fact]
    public Task Failed_messages_land_on_error_topics() => _stove.Test(async t =>
    {
        await t.Kafka().Publish("payments.error", new OrderCreated("o-4", 40m));

        var failed = await t.Kafka().ShouldBeFailed<OrderCreated>(m => m.Value.OrderId == "o-4", TimeSpan.FromSeconds(20));

        Assert.Equal("payments.error", failed.Topic);
    });

    [Fact]
    public async Task Messages_of_other_tests_are_not_visible()
    {
        await _stove.Test(t => t.Kafka().Publish("orders.created", new OrderCreated("isolated", 1m)));

        await _stove.Test(async t =>
        {
            await t.Kafka().Publish("orders.created", new OrderCreated("mine", 1m));
            await t.Kafka().ShouldBePublished<OrderCreated>(m => m.Value.OrderId == "mine");

            Assert.DoesNotContain(await t.Kafka().Peek<OrderCreated>("orders.created"), m => m.Value.OrderId == "isolated");
        });
    }

    [Fact]
    public Task Absence_observation_waits_for_the_full_interval() => _stove.Test(async t =>
    {
        var started = TimeProvider.System.GetTimestamp();
        await t.Kafka().ShouldNotBePublished<OrderCreated>(m => m.Value.OrderId == Guid.Empty.ToString(), TimeSpan.FromMilliseconds(200));
        Assert.True(TimeProvider.System.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(200));
    }, TestContext.Current.CancellationToken);

    [Fact]
    public Task Absence_observation_fails_when_a_message_arrives_during_the_interval() => _stove.Test(async t =>
    {
        var id = Guid.NewGuid().ToString();
        var observation = t.Kafka().ShouldNotBePublished<OrderCreated>(m => m.Value.OrderId == id, TimeSpan.FromSeconds(15), "orders.created");
        await t.Kafka().Publish("orders.created", new OrderCreated(id, 1m));
        var error = await Assert.ThrowsAsync<StoveAssertionException>(() => observation);
        Assert.Contains("orders.created", error.Message, StringComparison.Ordinal);
    }, TestContext.Current.CancellationToken);

    [Fact]
    public Task Absence_observation_fails_for_a_topic_the_observer_has_not_discovered_yet() => _stove.Test(async t =>
    {
        var topic = $"late-{Guid.NewGuid():N}";
        await t.Kafka().Publish(topic, new OrderCreated("late", 1m));
        var error = await Assert.ThrowsAsync<StoveAssertionException>(() =>
            t.Kafka().ShouldNotBePublished<OrderCreated>(m => m.Value.OrderId == "late", TimeSpan.FromMilliseconds(1), topic));
        Assert.Contains(topic, error.Message, StringComparison.Ordinal);
    }, TestContext.Current.CancellationToken);

    [Fact]
    public Task Absence_observation_gets_past_transaction_markers() => _stove.Test(async t =>
    {
        using var producer = new ProducerBuilder<Null, string>(new ProducerConfig
        {
            BootstrapServers = t.Kafka().ExposedConfiguration.BootstrapServers, TransactionalId = Guid.NewGuid().ToString(),
        }).Build();
        var topic = $"transactional-{Guid.NewGuid():N}";
        await t.Kafka().Publish(topic, new OrderCreated("first", 1m));
        producer.InitTransactions(TimeSpan.FromSeconds(30));
        producer.BeginTransaction();
        await producer.ProduceAsync(topic, new Message<Null, string> { Value = "{}" }, t.CancellationToken);
        producer.CommitTransaction();
        await t.Kafka().ShouldNotBePublished<OrderCreated>(m => m.Value.OrderId == "never", TimeSpan.FromMilliseconds(1), topic);
    }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Secrets_are_left_out_of_kafka_output_but_not_of_the_message()
    {
        var failure = await Assert.ThrowsAsync<StoveTestFailedException>(() => _stove.Test(async t =>
        {
            await t.Kafka().Publish("orders.created", new { orderId = "visible", password = "hunter2" });
            var message = await t.Kafka().ShouldBePublished<System.Text.Json.JsonElement>(m => m.Value.GetProperty("orderId").GetString() == "visible");
            Assert.Equal("hunter2", message.Value.GetProperty("password").GetString());
            await t.Kafka().ShouldBePublished<OrderCreated>(_ => false, TimeSpan.FromMilliseconds(100));
        }, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("hunter2", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("visible", failure.InnerException!.Message, StringComparison.Ordinal);
        Assert.Contains(failure.Details, d => d.Content.Contains("[redacted]", StringComparison.Ordinal));
    }

    [Fact]
    public Task Messages_are_observed_once_when_new_topics_appear() => _stove.Test(async t =>
    {
        await t.Kafka().Publish("orders.created", new OrderCreated("once", 1m));
        await t.Kafka().ShouldBePublished<OrderCreated>(m => m.Value.OrderId == "once", topic: "orders.created");
        var topic = $"new-{Guid.NewGuid():N}";
        await t.Kafka().Publish(topic, new OrderCreated("other", 1m));
        await t.Kafka().ShouldBePublished<OrderCreated>(m => m.Value.OrderId == "other", topic: topic);
        await t.Kafka().Publish("orders.created", new OrderCreated("barrier", 1m));
        await t.Kafka().ShouldBePublished<OrderCreated>(m => m.Value.OrderId == "barrier", topic: "orders.created");
        Assert.Single(await t.Kafka().Peek<OrderCreated>("orders.created"), m => m.Value.OrderId == "once");
    }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Absence_observation_honors_cancellation()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _stove.Test(async t =>
        {
            var observation = t.Kafka().ShouldNotBePublished<OrderCreated>(_ => true, TimeSpan.FromSeconds(30));
            cancellation.Cancel();
            await observation;
        }, cancellation.Token));
    }

    [Fact]
    public Task Strict_mode_ignores_headerless_records_and_accepts_native_trace_propagation() => _stove.Test(async t =>
    {
        using var producer = new ProducerBuilder<Null, string>(new ProducerConfig { BootstrapServers = t.Kafka().ExposedConfiguration.BootstrapServers }).Build();
        var id = Guid.NewGuid().ToString();
        await producer.ProduceAsync("orders.created", new Message<Null, string> { Value = "{\"orderId\":\"" + id + "\",\"amount\":1}" }, t.CancellationToken);
        var headers = new Headers { { StoveHeaders.Traceparent, System.Text.Encoding.UTF8.GetBytes(t.Traceparent) } };
        await producer.ProduceAsync("orders.created", new Message<Null, string> { Value = "{\"orderId\":\"barrier\",\"amount\":1}", Headers = headers }, t.CancellationToken);
        await t.Kafka().ShouldBePublished<OrderCreated>(m => m.Value.OrderId == "barrier");
        Assert.DoesNotContain(await t.Kafka().Peek<OrderCreated>(), m => m.Value.OrderId == id);
    }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Retention_overflow_cannot_pass_an_absence_assertion()
    {
        string servers = "";
        await _stove.Test(t => { servers = t.Kafka().ExposedConfiguration.BootstrapServers; return Task.CompletedTask; });
        await using var stove = await StoveBuilder.Create().WithKafka(o =>
        {
            o.UseExisting(servers, runMigrations: false);
            o.Observation.MaxMessagesPerTest = 1;
        }).StartAsync(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<StoveTestFailedException>(() => stove.Test(async t =>
        {
            await t.Kafka().Publish("orders.created", new OrderCreated("first", 1));
            await t.Kafka().ShouldBePublished<OrderCreated>(m => m.Value.OrderId == "first");
            var observation = t.Kafka().ShouldNotBePublished<OrderCreated>(m => m.Value.OrderId == "never", TimeSpan.FromSeconds(10));
            await t.Kafka().Publish("orders.created", new OrderCreated("second", 1));
            await observation;
        }, TestContext.Current.CancellationToken));
        Assert.Contains("retention limit", error.InnerException!.Message, StringComparison.Ordinal);
        Assert.Contains(error.Details, d => d.Content.Contains("retention limit", StringComparison.Ordinal));
        await stove.Test(async t => Assert.Empty(await t.Kafka().Peek<OrderCreated>()));
    }

    [Fact]
    public async Task Explicit_fallback_does_not_replay_records_into_later_tests()
    {
        string servers = "";
        await _stove.Test(t => { servers = t.Kafka().ExposedConfiguration.BootstrapServers; return Task.CompletedTask; });
        await using var stove = await StoveBuilder.Create().WithKafka(o =>
        {
            o.UseExisting(servers, runMigrations: false);
            o.Observation.UncorrelatedMessages = UncorrelatedMessagePolicy.SingleActiveTest;
        }).StartAsync(TestContext.Current.CancellationToken);
        using var producer = new ProducerBuilder<Null, string>(new ProducerConfig { BootstrapServers = servers }).Build();
        var id = Guid.NewGuid().ToString();
        await stove.Test(async t =>
        {
            await producer.ProduceAsync("orders.created", new Message<Null, string> { Value = System.Text.Json.JsonSerializer.Serialize(new { orderId = id, amount = 1 }) }, t.CancellationToken);
            await t.Kafka().ShouldBePublished<OrderCreated>(m => m.Value.OrderId == id);
        });
        await stove.Test(async t =>
        {
            await t.Kafka().Publish("orders.created", new OrderCreated("barrier", 1));
            await t.Kafka().ShouldBePublished<OrderCreated>(m => m.Value.OrderId == "barrier");
            Assert.DoesNotContain(await t.Kafka().Peek<OrderCreated>(), m => m.Value.OrderId == id);
        });
    }

    private static async Task ConsumeAndCommit(KafkaSystem kafka, string groupId, string topic, CancellationToken cancellationToken)
    {
        var bootstrapServers = kafka.ExposedConfiguration.BootstrapServers;
        await Task.Run(() =>
        {
            using var consumer = new ConsumerBuilder<Ignore, string>(new ConsumerConfig
            {
                BootstrapServers = bootstrapServers,
                GroupId = groupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoCommit = false,
            }).Build();
            consumer.Subscribe(topic);
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                var result = consumer.Consume(TimeSpan.FromMilliseconds(200));
                if (result?.Message?.Value?.Contains("o-2", StringComparison.Ordinal) == true)
                {
                    consumer.Commit(result);
                    break;
                }
            }

            consumer.Close();
        }, cancellationToken);
    }
}
