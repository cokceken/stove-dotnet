# Writing StoveDotnet tests

## Shape of a test

```csharp
[Fact]
public Task Rejects_order_when_out_of_stock() => stove.Test(async t =>
{
    // Arrange: seed data and stub third parties through t
    // Act: call the app like a client would (HTTP, Kafka message)
    // Assert: observable outcomes (response, rows, published messages, outgoing calls, spans)
});
```

Rules for `stove.Test(Func<StoveTestContext, Task> body, CancellationToken cancellationToken = default)`:

- **Naming.** The test is named `{FileName}.{MethodName}` automatically. Keep method names descriptive.
- **Access.** Systems are reachable only through `t`, via extension methods such as `t.Http()`, `t.Postgres()`,
  `t.Kafka()`, `t.Redis()`, `t.WireMock(name)`, `t.Telemetry()` and `t.Using<T>()`.
- **No nesting.** One `stove.Test` per test method.
- **Cancellation.** Pass the framework token when there is one (xUnit: `TestContext.Current.CancellationToken`). Inside
  the body, use `t.CancellationToken`.
- **Failures.** A failure is rethrown as `StoveTestFailedException` with the original as `InnerException`. Skip,
  inconclusive and pass exceptions from test frameworks pass through unchanged.
- **Test context.** `t.TestId`, `t.TraceId`, `t.Traceparent` and `t.Application` (`Services`, `BaseAddress`) are
  available when needed.

Assert with the project's assertion library. Stove's own helpers throw `StoveAssertionException` or
`StoveTimeoutException`.

## Module DSL

### Custom containers (`t.Container(name?)`)

Use `StoveDotnet.Containers` for dependency images without dedicated modules. `t.Container("storage").Container`
returns the native Testcontainers `IContainer`: use its mapped host/ports with your SDK and forward test cancellation
to native operations. Stove owns the container; you own SDK clients. There is no implicit reset or protocol-specific
assertion/correlation. Use unique keys for shared fixtures or separate containers for isolation. Logs are opt-in through
`IncludeLogs`, with `MaxLogLength` and `RedactLogs`; they are shared, not test-correlated. Redaction affects only Stove's
excerpt, not native startup errors or application/client logs. See repository `docs/custom-containers.md`.

### HTTP (`t.Http(name?)`)

Prefer generic HTTP methods with the API's response DTO when expecting a successful JSON response with a known
contract. Reuse the project's contract types, or define a concrete test DTO if they are unavailable. Assert the status
with `Expect` before reading the typed `Body`; do not default to `dynamic`, `JsonElement`, or manual `RawBody` parsing.
Untyped methods are appropriate for status-only checks, empty/non-JSON responses, or deliberately unknown contracts.
Error responses can also be typed when their contract is known.

```csharp
var response = (await t.Http().Post<OrderDto>("/orders", new CreateOrderRequest("chair")))
    .Expect(HttpStatusCode.Created);
Assert.Equal(OrderStatus.Created, response.Body.Status);
```

```csharp
StoveHttpResponse<T> r = await t.Http().Get<T>("/orders/1", headers: null);
StoveHttpResponse    r = await t.Http().Post("/orders", body);          // also Put, Patch, Delete; generic <T> variants
r.StatusCode; r.Headers; r.RawBody; r.IsSuccessStatusCode;
T body = r.Expect(HttpStatusCode.OK).Body; // generic only; lazy, with bounded/redacted diagnostics on failure
using var request = new HttpRequestMessage(HttpMethod.Get, "/orders/1");
StoveHttpResponse<T> custom = await t.Http().Send<T>(request, t.CancellationToken);
HttpResponseMessage raw = await t.Http().SendRaw(new HttpRequestMessage(...));
```

- Request serialization and typed response deserialization use `HttpClientOptions.JsonSerializerOptions`, defaulting
  to System.Text.Json web settings (camelCase). Stove does not inherit the application's JSON configuration.
  Match the API's converters and naming policies in the fixture; do not bypass a mismatch by switching to untyped JSON.
  For an API using string enums:

  ```csharp
  .WithHttpClient(o => o.JsonSerializerOptions.Converters.Add(
      new System.Text.Json.Serialization.JsonStringEnumConverter()))
  ```

  Match any custom enum naming policy or converter from the application as well.
- Typed `Body` is lazy. Deserialization failures include the serializer's message, JSON path and location, and preserve
  the original `JsonException` as `InnerException` alongside response diagnostics. Custom converter exceptions that
  are not `JsonException` propagate unchanged. Diagnostic redaction applies to response previews, not native exception messages.
- Redirects are not followed.
- For auth, add headers per call or use `HttpClientOptions.DefaultHeaders`.
- `Expect(status)` returns the same typed/untyped wrapper without deserializing. Custom `Send` preserves correlation;
  the caller owns its request. `SendRaw` leaves response disposal to the caller.
- `HttpClientOptions.Diagnostics` bounds previews (2,048 characters by default), masks credential headers and URL
  queries, and accepts `RedactUrl`, `RedactRequestBody` and `RedactResponseBody`. Request-body capture is opt-in.
  Add project-specific sensitive headers. `RawBody` and wire data are unchanged; Stove removes well-known secrets from all its failure output; extend it with `Configure(o => o.Redaction...)`.

### Postgres (`t.Postgres(name?)`)

```csharp
int rows = await t.Postgres().Execute("insert into orders (id, status) values (@id, @status)",
    new NpgsqlParameter("id", id), new NpgsqlParameter("status", "Created"));
IReadOnlyList<T> list = await t.Postgres().Query("select ...", reader => reader.GetString(0), params NpgsqlParameter[]);
NpgsqlDataSource ds = t.Postgres().DataSource;
```

- Raw Npgsql only; there is no Dapper or EF.
- The mapper receives `NpgsqlDataReader`.
- `Query` runs once and returns the rows; assert on them with the project's assertion library. Wrap the query and
  the assertion in `Eventually.AssertAsync` when the app writes asynchronously.

### Kafka (`t.Kafka(name?)`): broker observation with propagated correlation

```csharp
await t.Kafka().Publish("payments.completed", new PaymentCompleted(orderId, "pay-1"), key: orderId.ToString(), headers: null);
await t.Kafka().PublishRaw(topic, bytes, key: null, headers: null);

ObservedMessage<T> m = await t.Kafka().ShouldBePublished<T>(m => m.Value.OrderId == id, timeout: null, topic: null);
ObservedMessage<T> m = await t.Kafka().ShouldBeConsumed<T>(m => m.Value.OrderId == id, timeout: null, topic: null, consumerGroup: "order-service");
ObservedMessage<T> m = await t.Kafka().ShouldBeFailed<T>(m => ..., timeout: null);   // on topics ending with .error / .DLT
IReadOnlyList<ObservedMessage<T>> seen = await t.Kafka().Peek<T>(topic: "orders.created"); // no waiting
m.Value; m.Key; m.Topic; m.Headers; m.Record.Partition; m.Record.Offset;
```

How it works:

- Stove tails all topics with its own consumer.
- `ShouldBePublished` matches any message the test can see, including ones Stove itself published.
- `ShouldBeConsumed` first finds the message, then waits until a consumer group (other than Stove's) has committed an
  offset past it. Pass the app's `consumerGroup`; otherwise all groups are checked.
- The default timeout is `KafkaOptions.DefaultTimeout` (10s).
- Use `ShouldNotBePublished<T>(condition, within, topic)` for a bounded absence observation; `Peek` is only a snapshot.
- Strict matching requires a valid matching traceparent or test id; when both are present they must agree.
- Records are retained only for active scopes within `Observation` limits. Overflow fails observation explicitly.
- `ShouldBeConsumed` proves a committed offset, not successful business processing.

### Redis (`t.Redis(name?)`)

`t.Redis().Database()` returns a StackExchange.Redis `IDatabase`, and `t.Redis().Multiplexer` returns an
`IConnectionMultiplexer`. There are no assertion helpers; use the client directly.

### Azure Service Bus (`t.AzureServiceBus(name?)`)

```csharp
await t.AzureServiceBus().Queue("commands").Publish(new StartOrder(id));
await t.AzureServiceBus().Queue("reminders").Schedule(new SendReminder(id), DateTimeOffset.UtcNow.AddDays(7));
AzureServiceBusMessage<SendReminder> scheduled = await t.AzureServiceBus().Queue("reminders")
    .ShouldBeScheduled<SendReminder>(m => m.Value.Id == id);
IReadOnlyList<AzureServiceBusMessage<SendReminder>> messages = await t.AzureServiceBus().Queue("reminders").Peek<SendReminder>();

await using AzureServiceBusDelivery<OrderCreated> delivery = await t.AzureServiceBus()
    .Subscription("events", "billing").Receive<OrderCreated>();
await delivery.Complete(); // or Abandon, DeadLetter, Defer
```

- `Publish` and `Schedule` add `traceparent` and `X-Stove-Test-Id`. Verify application consumption with a business
  side effect; there is no `ShouldBeConsumed` inference from broker settlement.
- `Peek` and `ShouldBeScheduled` are non-destructive and strictly correlated. They scan at most `MaxPeekMessages`.
  Discovered test schedules are cancelled at scope end by default, so a seven-day message does not activate later.
- `Receive` is destructive peek-lock consumption with explicit settlement. Do not use it on an entity also consumed by
  the application or another overlapping test. Service Bus locks before client-side correlation can inspect a message;
  test headers cannot prevent competing consumers.
- Parallel correlated publish-to-application and scheduled peek scenarios can share stable topology when business ids
  are unique. Serialize tests involving shared sessions, ordering, duplicate detection, counts, dead letters, purges or
  destructive receives, or give them separate entities/environments.
- `Client` and `AdministrationClient` expose native Azure SDK clients. Caller-created senders/receivers are caller-owned.

### WireMock (`t.WireMock(name)`)

Prefer a typed fake per third-party API (see `openapi-fakes.md`). The raw API:

```csharp
wm.MockGet(path, statusCode: 200, responseBody: obj, responseHeaders: null, delay: null);
wm.MockPost(path, statusCode: 200, responseBody: obj, requestBody: obj /* JSON equality match */, responseHeaders: null, delay: null);
wm.MockPut / MockPatch (same as MockPost) / MockDelete (same as MockGet);
wm.MockRaw(method, path, statusCode, "<xml/>" or byte[], contentType, responseHeaders: null, delay: null);
wm.Stub(req => req.WithPathTemplate("/items/{id}").UsingGet().WithHeader("Authorization", "*"), res => res.WithStatusCode(204));
IReadOnlyList<RecordedRequest> reqs = wm.Requests(method: "POST", path: "/charges");
IReadOnlyList<RecordedRequest> reqs = await wm.ShouldHaveBeenCalled("POST", "/charges", times: 1, within: null);
await wm.ShouldNotHaveBeenCalled("POST", "/charges"); // so far; add a TimeSpan to watch an interval
reqs[0].BodyAs<T>(); reqs[0].PathParameters["id"]; reqs[0].QueryValue("page"); reqs[0].Header("Authorization"); reqs[0].Body;
```

- **Paths.** `path` is an exact path or an OpenAPI template: `{name}` matches one segment and `{name+}` matches the rest,
  including slashes. Matching ignores case. It starts with `/` and has no query string (that throws): any query matches.
  To match on one, use `Stub(req => req.WithPathTemplate("/items").WithParam("page", "2").UsingGet(), ...)`.
- **Response bodies.** A `string` body is sent as-is. Other objects are serialized to JSON with the
  `application/json` content type.
- **Address.** The server listens on `127.0.0.1` only. For an app in a container, set
  `o.ConfigureSettings = s => s.Urls = ["http://*:0"]` and map the host's address (such as `host.docker.internal`) with `c.Port`.
- **Stub lifetime.** Stubs registered in a test are deleted when it ends. The newest matching stub wins in WireMock.Net
  when several match.

### Telemetry (`t.Telemetry()`)

```csharp
SpanRecord span = await t.Telemetry().ShouldContainSpan(s => s.Kind == "Server" && s.Attribute("http.route") as string == "/orders");
IReadOnlyList<SpanRecord> spans = await t.Telemetry().Spans();      // finished spans; waits only for spans still in flight
span.Name; span.Kind; span.Source; span.IsError; span.Attribute("http.response.status_code");
await t.Telemetry().ShouldNotHaveFailedSpans();
string tree = t.Telemetry().RenderTree();
```

Span `Kind` values are `"Server"`, `"Client"`, `"Internal"`, `"Producer"` and `"Consumer"`. Attributes follow
OpenTelemetry semantic conventions (`http.route`, `url.full`, `db.statement`...).

### App services (`t.Using<T>`)

```csharp
await t.Using<OrderRepository>(async repo => Assert.Equal("Paid", (await repo.Find(id, t.CancellationToken))?.Status));
var count = await t.Using<IOrderQueries, int>(q => q.Count());
await t.Using<IServiceA, IServiceB>(async (a, b) => { ... });   // up to 3 services
```

- Each call gets a new DI scope.
- Use it to arrange or assert through the app's own code when there is no external interface.
- Prefer external observation (HTTP, database, messages) when one exists.

### Waiting for eventual outcomes

```csharp
await Eventually.AssertAsync(async () =>
    Assert.Equal(["Paid"], await t.Postgres().Query("select status from orders where id = @id",
        r => r.GetString(0), new NpgsqlParameter("id", id))),
    TimeSpan.FromSeconds(10), t.CancellationToken);
```

Never use `Task.Delay` to wait for the app. Use Kafka `ShouldBe*` waits, WireMock `ShouldHaveBeenCalled(..., within: ...)`, telemetry
`ShouldContainSpan`, or `Eventually`.

`AssertAsync` retries every exception, including a call's own timeout; only the caller's cancellation ends it. So assertions from xUnit, NUnit, MSTest or TUnit work as
they are. `AssertAsync(Func<CancellationToken, Task>, timeout, options?, ct)` behaves the same and also hands the
deadline token to the assertion; forward it to I/O. `UntilAsync<T>(probe, matches, timeout, options?, describeValue?, ct)`
polls a value, returns the match and reports the last observation on timeout (redact it with `describeValue` when
needed); an exception from its probe is an error and propagates. `EventuallyOptions.RetryOn` overrides either default.
`ThroughoutAsync(assertion, duration, pollInterval?, ct)` samples sequentially with immediate failure, no retries or final
boundary probe. Cancellation is cooperative: Stove awaits an unfinished probe instead of overlapping or abandoning it.
Caller cancellation is distinct from timeout. See repository `docs/practical-testing.md` for details.

### Application time and identity

`StoveDotnet.Hosting` provides `services.UseStoveTime(clock)` for a fixture-owned Microsoft `FakeTimeProvider` and
`t.Clock("api")` for lookup. Advance only after the application has armed its provider-aware timers. Shared clocks
require serialized mutation; independent clocks/hosts can run in parallel. This does not change PostgreSQL, external
systems or JWT validation time. Never assume advancing time drains all asynchronous work. An app that hangs after a failed
HTTP call under a `FakeTimeProvider` is waiting for a retry on that clock: use `RunningTimeProvider` instead.

`StoveDotnet.Oidc` provides `WithOidc(name?, configure)` and `t.Oidc(name?).IssueToken(configure?)` with issuer, audience,
claims, expiry and signature options. Configure the real JWT bearer pipeline from exposed issuer/metadata/audience;
permit HTTP metadata only in tests. Keep domain roles in the consumer. This module has no interactive login/token endpoint.

## Correlation and parallel tests

- Each test has its own W3C trace. Stove's HTTP calls and broker publishes carry `traceparent` and `X-Stove-Test-Id`.
  Calls made directly in the body (a raw `HttpClient`, SDK clients) also join the trace through the current `Activity`.
- Kafka/RabbitMQ/Azure Service Bus messages need matching correlation by default; both headers must agree when present. Headerless
  messages are excluded unless the explicit `SingleActiveTest` fallback applies. That fallback cannot distinguish
  delayed previous work from a new single scope. Other modules retain their existing permissive headerless behavior.
- **Parallel tests** need the app to propagate trace context. ASP.NET Core and HttpClient instrumentation do this;
  Kafka/RabbitMQ/Azure Service Bus producers must copy `traceparent`. If they overlap on the same third-party endpoint, set
  `WireMockOptions.ScopeStubsToTest = true`.
- Prefer unique data per test (new ids, distinct product names) so tests stay independent of each other's rows.
- A transaction in test code cannot roll back HTTP or background-worker writes on independent connections. Use
  independently owned databases/brokers/hosts for resets or colliding data; see repository `examples/Isolation`.

## Test design guidance

- Name tests after behavior: `Rejects_order_when_out_of_stock_without_charging`.
- Assert outcomes at the boundaries: the response, the stored state, published messages, outgoing third-party calls.
  Do not assert internal method calls.
- Cover the failure paths the third-party spec defines (declined, not found, unavailable) through typed fake scenario
  methods.
- Keep one environment per run. Do not start Stove in constructors or per test class unless isolation truly needs a
  separate application.

## MongoDB (`t.MongoDb(name?)`)

Use namespace `StoveDotnet.MongoDb` with `MongoDB.Driver`/`MongoDB.Bson`.

```csharp
var id = ObjectId.GenerateNewId();
await t.MongoDb().Insert("records", new BsonDocument { ["_id"] = id, ["value"] = "ready" });
IReadOnlyList<BsonDocument> documents = await t.MongoDb().Query<BsonDocument>(
    "records", Builders<BsonDocument>.Filter.Eq("_id", id));
IMongoCollection<BsonDocument> collection = t.MongoDb().Collection<BsonDocument>("records");
IMongoDatabase database = t.MongoDb().Database;
IMongoClient client = t.MongoDb().Client;
```

Queries read current matches once with native filters; no implied ordering or retry. Use collection APIs for
projections, pagination, serializers and sessions. Pass `t.CancellationToken` to native calls; dispose sessions/cursors
you create. The default replica set supports native transactions, but they do not include the app's separate session.
Stove does not install global BSON conventions or reset documents between tests.

## MySQL (`t.MySql(name?)`)

Use namespace `StoveDotnet.MySql` with `MySqlConnector`.

```csharp
await t.MySql().Execute("insert into records values (@id, @value)",
    new MySqlParameter("id", id), new MySqlParameter("value", "ready"));
IReadOnlyList<string> values = await t.MySql().Query("select value from records", r => r.GetString(0));
MySqlDataSource dataSource = t.MySql().DataSource;
```

The DSL owns its connection/command/reader and uses test cancellation. Native connections obtained from `DataSource`
are caller-owned. Queries read once, and test correlation does not isolate rows. MariaDB compatibility is unverified.

## RabbitMQ (`t.RabbitMq(name?)`)

Use namespace `StoveDotnet.RabbitMq`. Configure named-exchange `Bindings` before asserting.

```csharp
await t.RabbitMq().Publish("orders", "orders.submit", new { id, value = "hello" });
RabbitMqMessage<JsonElement> message = await t.RabbitMq().ShouldBePublished<JsonElement>(
    m => m.Value.GetProperty("id").GetString() == id, routingKey: "orders.processed");
await t.RabbitMq().ShouldNotBePublished<JsonElement>(_ => true, TimeSpan.FromMilliseconds(200), routingKey: "orders.failed");
IReadOnlyList<RabbitMqMessage<JsonElement>> records = await t.RabbitMq().Peek<JsonElement>();
```

`Publish` waits for publisher confirmation with mandatory routing enabled by default. An unroutable message raises
native `PublishReturnException`. `PublishRaw(exchange, routingKey, ReadOnlyMemory<byte>, headers?, mandatory?, contentType?)`
supports bytes; the default content type is application/octet-stream. JSON uses web serializer defaults.
`RabbitMqMessage<T>` contains `Value` and `Record` (Exchange, RoutingKey, Body, text Headers, MessageId, ObservedAt).
Assertion exchange/routing-key filters are exact strings, not binding patterns.

Stove observes copies on its own queue; it never consumes the work queue. A mandatory publish may route only to Stove,
so even a confirmed observed message does not prove application processing. Verify a business side effect. There is no
RabbitMQ `ShouldBeConsumed` API. Native `Connection` supports caller-owned channels; pass cancellation and serialize
concurrent native channel access. Observer connection/channel loss or consumer cancellation invalidates assertions.

### Runnable framework references

In the StoveDotnet repository, `examples/Frameworks` provides independent xUnit v3, NUnit, MSTest and TUnit
examples, and `docs/test-frameworks.md` documents adoption on .NET 10 / Microsoft.Testing.Platform.
MSTest assembly hooks are static methods in a nonstatic `[TestClass]`. Current TUnit uses
`TestContext.Current!.Execution.CancellationToken`; NUnit uses `TestContext.CurrentContext.CancellationToken`,
and MSTest uses the injected `TestContext.CancellationToken`. Do not copy xUnit's token accessor to every framework.
