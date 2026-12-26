<!-- Rename to the tag (release-notes/<tag>.md) when releasing. -->
## Fixes ahead of 1.0

### Changed behaviour

- **WireMock call assertions check immediately.** `ShouldHaveBeenCalled` no longer waits up to 5 seconds. A call the
  application awaited has already been recorded; for calls made in the background pass `within:`.
  `WireMockOptions.DefaultTimeout` is removed. New: `ShouldNotHaveBeenCalled(method, path, within)` watches an interval.
- **Lower driver requirements.** The packages now accept older drivers instead of demanding the newest, so tests run
  your application with the versions it ships: Npgsql 8.0.9, Microsoft.Data.SqlClient 5.2.3, MySqlConnector 2.6.1,
  MongoDB.Driver 3.9.0, StackExchange.Redis 2.8.0, RabbitMQ.Client 7.0.0, Confluent.Kafka 2.6.1,
  Azure.Messaging.ServiceBus 7.20.1 and Microsoft.Extensions.* 10.0.0. If your test project relied on Stove for a newer
  driver, reference that version directly.
- **HTTP cookies no longer leak between tests.** Each test starts without cookies. A test that relied on an earlier
  test's login has to log in itself.
- **Kafka `ShouldNotBePublished` waits for its observer.** After the interval it reads everything the broker holds, so a
  message on a newly created topic is no longer missed. It fails when the observer cannot catch up within
  `DefaultTimeout`; pass `topic` to narrow it on a shared broker.
- **Timeouts during startup are `StoveStartupException`.** Only cancelling your own token still surfaces as
  `OperationCanceledException`.

- **Secrets are removed from failure output.** Values of well-known names (`password`, `token`, `api-key`, ...), bearer
  tokens, JWTs and URL credentials are replaced by `[redacted]` in every report section and in Stove's own assertion
  messages. Configure it with `StoveBuilder.Configure(o => o.Redaction...)`; set `Redaction.Enabled = false` to turn it
  off. The data your test reads is unchanged.
- **`Eventually.AssertAsync` retries timeouts of the call itself**, such as `HttpClient.Timeout`. A `RetryOn` filter now
  also sees these exceptions.

### Fixed

- Cancelling `StartAsync` stops waiting for an ASP.NET Core application that hangs while starting.
- A startup timeout is reported next to other systems' failures instead of being dropped.
- Azure Service Bus `Peek` and `ShouldBeScheduled` look past the broker's first batch, up to `MaxPeekMessages`.
- Kafka messages are no longer observed twice after a new topic appears.
