using System.Diagnostics;
using System.Security.Cryptography;

namespace StoveDotnet;

/// <summary>
/// The scope of a single e2e test. Created by <see cref="Stove.Test"/>; module packages add accessors such as
/// <c>t.Http()</c> or <c>t.Postgres()</c> as extension methods.
/// </summary>
public sealed class StoveTestContext
{
    private static readonly AsyncLocal<StoveTestContext?> CurrentTest = new();

    internal StoveTestContext(Stove stove, string testName, CancellationToken cancellationToken)
    {
        Stove = stove;
        TestName = testName;
        TestId = $"{testName}#{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
        TraceId = TraceContext.NewTraceId();
        RootSpanId = TraceContext.NewSpanId();
        CancellationToken = cancellationToken;
    }

    /// <summary>
    /// The test currently running on this async flow, or <c>null</c>. Intended for module authors that need to
    /// correlate data with the running test; tests should use the context passed to their body.
    /// </summary>
    public static StoveTestContext? Current
    {
        get => CurrentTest.Value;
        internal set => CurrentTest.Value = value;
    }

    /// <summary>The environment this test runs in.</summary>
    public Stove Stove { get; }

    /// <summary>Derived from the test file and method, e.g. <c>OrderTests.Creates_order</c>.</summary>
    public string TestName { get; }

    /// <summary>Unique per run of a test (theory rows get distinct ids). Sent as <see cref="StoveHeaders.TestId"/>.</summary>
    public string TestId { get; }

    /// <summary>W3C trace id (32 lowercase hex chars) that every Stove-originated call of this test continues.</summary>
    public string TraceId { get; }

    /// <summary>
    /// Span id (16 lowercase hex chars) of the test's root span; the parent of Stove-originated calls.
    /// </summary>
    public string RootSpanId { get; }

    /// <summary>When the test scope was created; lets modules relate uncorrelated evidence to the test's time window.</summary>
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>W3C <c>traceparent</c> header value for this test.</summary>
    public string Traceparent => TraceContext.FormatTraceparent(TraceId, RootSpanId);

    /// <summary>
    /// Cancels the test's waits and I/O. It is the token passed to <see cref="Stove.Test"/>; forward it to your own
    /// I/O.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>The running application, if Stove started one.</summary>
    public IApplicationContext Application =>
        Stove.Application ?? throw new InvalidOperationException("Stove was started without an application under test.");

    /// <summary>
    /// A running application: the one with the given name; without a name, the unnamed application or the only one
    /// registered.
    /// </summary>
    public IApplicationContext GetApplication(string? name = null) => Stove.GetApplication(name);

    /// <summary>Resolves a registered system. See <c>StoveBuilder</c> for name resolution rules.</summary>
    public T GetSystem<T>(string? name = null) where T : class, IPluggedSystem => Stove.Registry.Resolve<T>(name);

    /// <summary>
    /// Starts an <see cref="Activity"/> that continues this test's trace and makes it current. The application runs in
    /// the same process, so its instrumentation (e.g. HttpClient) observes Stove's own calls; with this activity current
    /// the spans it creates and the context it propagates stay in the test's trace. Dispose it when the call completes.
    /// </summary>
    public Activity StartCorrelatedActivity(string operationName)
    {
        var activity = new Activity(operationName);
        activity.SetParentId(
            ActivityTraceId.CreateFromString(TraceId),
            ActivitySpanId.CreateFromString(RootSpanId),
            ActivityTraceFlags.Recorded);
        activity.AddBaggage(StoveBaggage.TestId, TestId);
        return activity.Start();
    }

    /// <summary>
    /// Removes secrets from text according to <see cref="StoveOptions.Redaction"/>. Module authors: failure details are
    /// redacted by Stove; use this for exception messages, and before cutting a long value short.
    /// </summary>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Stove.Redaction.Apply(text);
    }

    /// <summary>Headers that tie a request or message to this test.</summary>
    public IEnumerable<KeyValuePair<string, string>> CorrelationHeaders()
    {
        yield return new(StoveHeaders.Traceparent, Traceparent);
        yield return new(StoveHeaders.TestId, TestId);
    }

    /// <summary>
    /// Whether data observed with the given headers belongs to this test. Data carrying another test's id or trace is
    /// excluded; data without correlation headers is included.
    /// </summary>
    public bool Owns(string? testIdHeader, string? traceparentHeader)
    {
        if (!string.IsNullOrEmpty(testIdHeader))
        {
            return string.Equals(testIdHeader, TestId, StringComparison.Ordinal);
        }

        return !TraceContext.TryParseTraceId(traceparentHeader, out var traceId)
            || string.Equals(traceId, TraceId, StringComparison.Ordinal);
    }

    /// <summary>Throws when a module DSL is used outside of <see cref="Stove.Test"/>.</summary>
    public static StoveTestContext Require() =>
        Current ?? throw new InvalidOperationException("This Stove operation must be called inside stove.Test(async t => ...).");
}

/// <summary>Header names Stove uses to tie requests and messages to a test.</summary>
public static class StoveHeaders
{
    /// <summary>The W3C trace context header.</summary>
    public const string Traceparent = "traceparent";
    /// <summary>
    /// Header carrying <see cref="StoveTestContext.TestId"/>. Forward it across brokers when trace context is not
    /// propagated.
    /// </summary>
    public const string TestId = "X-Stove-Test-Id";
}

/// <summary>W3C baggage keys Stove sets on the activities it starts.</summary>
public static class StoveBaggage
{
    /// <summary>W3C baggage key carrying the test id through applications that propagate baggage.</summary>
    public const string TestId = "stove.test.id";
}
