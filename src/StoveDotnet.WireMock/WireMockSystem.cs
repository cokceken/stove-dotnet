using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using WireMock;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Settings;
using WireMock.Types;

namespace StoveDotnet.WireMock;

/// <summary>Address of the running WireMock server.</summary>
/// <param name="BaseUrl">Base address to configure as the third-party API's URL.</param>
/// <param name="Host">Host name of the server.</param>
/// <param name="Port">Port of the server.</param>
public sealed record WireMockExposedConfiguration(Uri BaseUrl, string Host, int Port) : IExposedConfiguration;

/// <summary>Options of an in-process WireMock.Net server.</summary>
public sealed class WireMockOptions : SystemOptions<WireMockExposedConfiguration>
{
    /// <summary>Port to listen on; 0 picks a free port.</summary>
    public int Port { get; set; }

    /// <summary>Serializer used for request-body matching and JSON response bodies.</summary>
    public JsonSerializerOptions JsonSerializerOptions { get; set; } = new(JsonSerializerDefaults.Web);

    /// <summary>By default, stubs created inside a test are removed when the test ends.</summary>
    public bool KeepStubsAfterTest { get; set; }

    /// <summary>
    /// When true, stubs created inside a test only match requests that continue the test's trace (W3C
    /// <c>traceparent</c>). Lets parallel tests stub the same endpoint differently; requires the application to
    /// propagate trace context on outgoing HTTP calls.
    /// </summary>
    public bool ScopeStubsToTest { get; set; }

    /// <summary>
    /// Additional WireMock.Net server settings. The server listens on 127.0.0.1 only; set
    /// <see cref="WireMockServerSettings.Urls"/>, for example to <c>http://*:0</c>, to let containers or other machines
    /// reach it.
    /// </summary>
    public Action<WireMockServerSettings>? ConfigureSettings { get; set; }
}

/// <summary>An in-process WireMock.Net server standing in for a third-party HTTP dependency.</summary>
public sealed class WireMockSystem
    : ExposingSystem<WireMockOptions, WireMockExposedConfiguration>, IRunAware, ITestScopeAware, IFailureDetailsProvider
{
    private const int MaxDescribedLines = 50;
    private readonly ConcurrentDictionary<string, ConcurrentBag<Guid>> _stubsByTest = new(StringComparer.Ordinal);
    private WireMockServer? _server;

    /// <summary>
    /// Creates the system. Tests normally register it through the builder extension, which also applies the options
    /// callback.
    /// </summary>
    public WireMockSystem(string? name, WireMockOptions options)
        : base(name, options)
    {
    }

    /// <summary>The underlying WireMock.Net server for anything the Stove DSL does not cover.</summary>
    public WireMockServer Server => _server ?? throw new InvalidOperationException($"{DisplayName} is not running yet.");

    /// <inheritdoc />
    public Task RunAsync(CancellationToken cancellationToken)
    {
        var settings = new WireMockServerSettings { Port = Options.Port, StartAdminInterface = false };
        Options.ConfigureSettings?.Invoke(settings);
        if (settings.Urls is not { Length: > 0 }) settings.Urls = LoopbackUrls(settings);
        _server = WireMockServer.Start(settings);

        var baseUrl = new Uri(_server.Url!);
        Expose(new WireMockExposedConfiguration(baseUrl, baseUrl.Host, _server.Port));
        return Task.CompletedTask;
    }

    // WireMock.Net itself listens on every network interface when it is given only a port.
    private static string[] LoopbackUrls(WireMockServerSettings settings)
    {
        var port = settings.Port ?? 0;
        var scheme = settings.HostingScheme ?? (settings.UseSSL == true ? HostingScheme.Https : HostingScheme.Http);
        return scheme switch
        {
            HostingScheme.Https => [$"https://127.0.0.1:{port}"],
            HostingScheme.HttpAndHttps => [$"http://127.0.0.1:{port}", "https://127.0.0.1:0"],
            _ => [$"http://127.0.0.1:{port}"],
        };
    }

    /// <summary>
    /// Stubs a GET. <paramref name="path"/> is an exact path or a template such as <c>/stock/{productId}</c>; a
    /// non-string <paramref name="responseBody"/> is sent as JSON. Returns the stub id. The stub is removed when
    /// the test ends.
    /// </summary>
    public Guid MockGet(string path, int statusCode = 200, object? responseBody = null,
        IDictionary<string, string>? responseHeaders = null, TimeSpan? delay = null) =>
        Mock("GET", path, statusCode, requestBody: null, responseBody, responseHeaders, delay);

    /// <summary>
    /// Stubs a POST. When <paramref name="requestBody"/> is given, the stub only matches requests whose JSON body
    /// equals it. Returns the stub id. The stub is removed when the test ends.
    /// </summary>
    public Guid MockPost(string path, int statusCode = 200, object? responseBody = null, object? requestBody = null,
        IDictionary<string, string>? responseHeaders = null, TimeSpan? delay = null) =>
        Mock("POST", path, statusCode, requestBody, responseBody, responseHeaders, delay);

    /// <summary>
    /// Stubs a PUT. When <paramref name="requestBody"/> is given, the stub only matches requests whose JSON body
    /// equals it. Returns the stub id. The stub is removed when the test ends.
    /// </summary>
    public Guid MockPut(string path, int statusCode = 200, object? responseBody = null, object? requestBody = null,
        IDictionary<string, string>? responseHeaders = null, TimeSpan? delay = null) =>
        Mock("PUT", path, statusCode, requestBody, responseBody, responseHeaders, delay);

    /// <summary>
    /// Stubs a PATCH. When <paramref name="requestBody"/> is given, the stub only matches requests whose JSON body
    /// equals it. Returns the stub id. The stub is removed when the test ends.
    /// </summary>
    public Guid MockPatch(string path, int statusCode = 200, object? responseBody = null, object? requestBody = null,
        IDictionary<string, string>? responseHeaders = null, TimeSpan? delay = null) =>
        Mock("PATCH", path, statusCode, requestBody, responseBody, responseHeaders, delay);

    /// <summary>Stubs a DELETE. Returns the stub id. The stub is removed when the test ends.</summary>
    public Guid MockDelete(string path, int statusCode = 200, object? responseBody = null,
        IDictionary<string, string>? responseHeaders = null, TimeSpan? delay = null) =>
        Mock("DELETE", path, statusCode, requestBody: null, responseBody, responseHeaders, delay);

    /// <summary>Creates a stub with WireMock.Net's own builders, e.g. <c>Stub(r => r.WithPath("/x").UsingGet(), r => r.WithStatusCode(204))</c>.</summary>
    public Guid Stub(Func<IRequestBuilder, IRequestBuilder> request, Func<IResponseBuilder, IResponseBuilder> response)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        var test = StoveTestContext.Require();
        var requestBuilder = request(Request.Create());
        if (Options.ScopeStubsToTest)
        {
            requestBuilder = requestBuilder.WithHeader(
                StoveHeaders.Traceparent, $"00-{test.TraceId}-*", ignoreCase: true, MatchBehaviour.AcceptOnMatch);
        }

        var guid = Guid.NewGuid();
        Server.Given(requestBuilder).WithGuid(guid).RespondWith(response(Response.Create()));
        _stubsByTest.GetOrAdd(test.TestId, _ => []).Add(guid);
        return guid;
    }

    /// <summary>
    /// Stubs a non-JSON text response, e.g. XML for S3-style APIs. <paramref name="path"/> may be a template such as
    /// <c>/{bucket}/{key+}</c>.
    /// </summary>
    public Guid MockRaw(string method, string path, int statusCode, string body, string contentType,
        IDictionary<string, string>? responseHeaders = null, TimeSpan? delay = null) =>
        Stub(
            request => request.WithPathTemplate(path).UsingMethod(method),
            response => WithHeadersAndDelay(response.WithStatusCode(statusCode).WithHeader("Content-Type", contentType).WithBody(body), responseHeaders, delay));

    /// <summary>Stubs a binary response, e.g. a file download.</summary>
    public Guid MockRaw(string method, string path, int statusCode, byte[] body, string contentType,
        IDictionary<string, string>? responseHeaders = null, TimeSpan? delay = null) =>
        Stub(
            request => request.WithPathTemplate(path).UsingMethod(method),
            response => WithHeadersAndDelay(response.WithStatusCode(statusCode).WithHeader("Content-Type", contentType).WithBody(body), responseHeaders, delay));

    /// <summary>
    /// Requests the current test sent to this instance, optionally filtered by method and by a path or path template
    /// (e.g. <c>/stock/{productId}</c>). Path parameters are extracted from the template.
    /// </summary>
    public IReadOnlyList<RecordedRequest> Requests(string? method = null, string? path = null)
    {
        var test = StoveTestContext.Require();
        var template = path is null ? null : PathTemplate.Parse(path);
        var requests = new List<RecordedRequest>();
        foreach (var message in RequestsOf(test))
        {
            if (method is not null && !string.Equals(message.Method, method, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IReadOnlyDictionary<string, string> parameters = new Dictionary<string, string>();
            if (template is not null && !template.TryMatch(message.Path, out parameters))
            {
                continue;
            }

            requests.Add(new RecordedRequest(message, parameters, Options.JsonSerializerOptions, test.Redact));
        }

        return requests;
    }

    /// <summary>
    /// Asserts that, up to now, the current test caused exactly <paramref name="times"/> requests matching
    /// <paramref name="method"/> and <paramref name="path"/> (a path or template) and returns them, e.g. to assert on
    /// their bodies. A request counts as soon as the application has its response, so a call the application awaited is
    /// always seen. For calls the application makes in the background, pass <paramref name="within"/>: the assertion
    /// then waits up to that long and returns as soon as the requests have arrived.
    /// </summary>
    public async Task<IReadOnlyList<RecordedRequest>> ShouldHaveBeenCalled(string method, string path, int times = 1, TimeSpan? within = null)
    {
        var test = StoveTestContext.Require();
        // Expecting none means watching for the first one during the whole interval.
        if (within is { } wait) await WaitForRequests(test, method, path, Math.Max(times, 1), wait).ConfigureAwait(false);

        var requests = Requests(method, path);
        if (requests.Count == times) return requests;
        var hint = within is null && requests.Count < times
            ? " This checks the calls made so far; if the application makes this call in the background, pass 'within' to wait for it."
            : string.Empty;
        throw new StoveAssertionException(
            $"{DisplayName}: expected {method} {path} to be called {times} time(s) but it was called {requests.Count} time(s).{hint}{Environment.NewLine}{DescribeRequests(test)}");
    }

    /// <summary>
    /// Asserts that, up to now, the current test caused no request matching <paramref name="method"/> and
    /// <paramref name="path"/>.
    /// </summary>
    public async Task ShouldNotHaveBeenCalled(string method, string path) =>
        await ShouldHaveBeenCalled(method, path, times: 0).ConfigureAwait(false);

    /// <summary>
    /// Asserts that no request matching <paramref name="method"/> and <paramref name="path"/> has been made and none
    /// arrives during <paramref name="within"/>. Always takes the whole interval unless a request arrives.
    /// </summary>
    public async Task ShouldNotHaveBeenCalled(string method, string path, TimeSpan within) =>
        await ShouldHaveBeenCalled(method, path, times: 0, within).ConfigureAwait(false);

    private async Task WaitForRequests(StoveTestContext test, string method, string path, int count, TimeSpan within)
    {
        try
        {
            await Eventually.UntilAsync(
                _ => ValueTask.FromResult(Requests(method, path).Count >= count),
                within,
                () => string.Empty,
                cancellationToken: test.CancellationToken).ConfigureAwait(false);
        }
        catch (StoveTimeoutException)
        {
            // The caller checks and reports the actual count.
        }
    }

    /// <inheritdoc />
    public Task OnTestStartedAsync(StoveTestContext test) => Task.CompletedTask;

    /// <inheritdoc />
    public Task OnTestEndedAsync(StoveTestContext test, Exception? failure)
    {
        ArgumentNullException.ThrowIfNull(test);
        if (!Options.KeepStubsAfterTest && _server is not null && _stubsByTest.TryRemove(test.TestId, out var stubs))
        {
            foreach (var guid in stubs)
            {
                _server.DeleteMapping(guid);
            }
        }

        return Task.CompletedTask;
    }

    // The server's request log is never trimmed while it runs. WireMock.Net picks the insert position of a new entry
    // before taking its lock and ignores a failed insert, so removing entries while requests arrive makes it drop
    // requests from the log without a trace.
    /// <inheritdoc />
    public Task<FailureDetails?> DescribeAsync(StoveTestContext test, CancellationToken cancellationToken) =>
        Task.FromResult<FailureDetails?>(new FailureDetails(
            Name is null ? "wiremock" : $"wiremock '{Name}'",
            DescribeRequests(test)));

    private Guid Mock(string method, string path, int statusCode, object? requestBody, object? responseBody,
        IDictionary<string, string>? responseHeaders, TimeSpan? delay) =>
        Stub(
            request =>
            {
                var builder = request.WithPathTemplate(path).UsingMethod(method);
                return requestBody is null
                    ? builder
                    : builder.WithBody(new JsonMatcher(Serialize(requestBody), ignoreCase: false));
            },
            response =>
            {
                var builder = response.WithStatusCode(statusCode);
                if (responseBody is not null)
                {
                    builder = responseBody is string text
                        ? builder.WithBody(text)
                        : builder.WithHeader("Content-Type", "application/json").WithBody(Serialize(responseBody));
                }

                return WithHeadersAndDelay(builder, responseHeaders, delay);
            });

    private static IResponseBuilder WithHeadersAndDelay(IResponseBuilder builder, IDictionary<string, string>? headers, TimeSpan? delay)
    {
        foreach (var (key, value) in headers ?? new Dictionary<string, string>())
        {
            builder = builder.WithHeader(key, value);
        }

        return delay is null ? builder : builder.WithDelay(delay.Value);
    }

    private string Serialize(object value) => JsonSerializer.Serialize(value, value.GetType(), Options.JsonSerializerOptions);

    private IEnumerable<IRequestMessage> RequestsOf(StoveTestContext test) =>
        EntriesOf(test).Select(e => e.RequestMessage!);

    private IEnumerable<global::WireMock.Logging.ILogEntry> EntriesOf(StoveTestContext test) =>
        Server.LogEntries
            .Where(e => e.RequestMessage is not null)
            .Where(e => test.Owns(Header(e.RequestMessage!, StoveHeaders.TestId), Header(e.RequestMessage!, StoveHeaders.Traceparent)));

    private string DescribeRequests(StoveTestContext test)
    {
        var entries = EntriesOf(test).ToList();
        if (entries.Count == 0)
        {
            return "Requests received: (none)";
        }

        var output = new StringBuilder().AppendLine(CultureInfo.InvariantCulture, $"Requests received ({entries.Count}):");
        // A polling application repeats the same request; print it once with a count.
        var lines = entries.GroupBy(e => (e.RequestMessage!.Method, e.RequestMessage.Url, e.RequestMessage.Body, e.ResponseMessage?.StatusCode, Matched: e.MappingGuid is not null))
            .ToList();
        if (lines.Count > MaxDescribedLines) output.AppendLine(CultureInfo.InvariantCulture, $"  ({lines.Count - MaxDescribedLines} earlier different requests not shown)");
        foreach (var line in lines.TakeLast(MaxDescribedLines))
        {
            var request = line.Key;
            var count = line.Count();
            output.AppendLine(CultureInfo.InvariantCulture,
                $"  {request.Method} {test.Redact(request.Url)} -> {request.StatusCode} ({(request.Matched ? "matched" : "UNMATCHED")}){(count > 1 ? $" x{count}" : "")} {Truncate(test.Redact(request.Body ?? string.Empty))}");
        }

        return output.ToString().TrimEnd();
    }

    private static string? Header(IRequestMessage request, string name)
    {
        if (request.Headers is null)
        {
            return null;
        }

        var header = request.Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase));
        return header.Value?.FirstOrDefault();
    }

    private static string Truncate(string body) =>
        body.Length <= 300 ? body : string.Concat(body.AsSpan(0, 300), "...");

    /// <inheritdoc />
    public override ValueTask DisposeAsync()
    {
        _server?.Stop();
        _server?.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Registers the module on a <see cref="StoveBuilder"/> and resolves it from a test context.</summary>
public static class WireMockStoveExtensions
{
    /// <summary>Registers the default (unnamed) instance.</summary>
    public static StoveBuilder WithWireMock(this StoveBuilder builder, Action<WireMockOptions>? configure = null) =>
        builder.WithWireMock(name: null, configure);

    /// <summary>
    /// Registers a named instance, so several of the same kind can run side by side. Resolve it in a test by
    /// passing the same name to the accessor.
    /// </summary>
    public static StoveBuilder WithWireMock(this StoveBuilder builder, string? name, Action<WireMockOptions>? configure = null)
    {
        var options = new WireMockOptions();
        configure?.Invoke(options);
        return builder.WithSystem(new WireMockSystem(name, options));
    }

    /// <summary>
    /// The system registered on the running environment: the instance with the given name; without a name, the
    /// unnamed instance or the only one registered.
    /// </summary>
    public static WireMockSystem WireMock(this StoveTestContext test, string? name = null) => test.GetSystem<WireMockSystem>(name);
}
