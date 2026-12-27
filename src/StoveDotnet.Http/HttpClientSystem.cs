using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace StoveDotnet.Http;

/// <summary>Options of the HTTP client Stove uses to call an application under test.</summary>
public sealed class HttpClientOptions
{
    /// <summary>What failure output and assertion messages may show of requests and responses.</summary>
    public HttpDiagnosticsOptions Diagnostics { get; } = new();
    /// <summary>Name of the application to bind to. Null resolves the default or only application.</summary>
    public string? ApplicationName { get; set; }
    /// <summary>Base address for relative URIs. Defaults to the application under test's Kestrel address.</summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>
    /// Serializer options for request bodies and typed response bodies. Defaults to web defaults; match the
    /// application's converters (for example string enums).
    /// </summary>
    public JsonSerializerOptions JsonSerializerOptions { get; set; } = new(JsonSerializerDefaults.Web);

    /// <summary>Timeout of a single request. Defaults to 30 seconds.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Headers sent with every request of this client, e.g. an Authorization header.</summary>
    public IDictionary<string, string> DefaultHeaders { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Calls the application under test over real HTTP, tagging every request with the running test's trace. The exchanges
/// of a failed test are attached to its failure output, whichever assertion library detected the failure. Cookies set by
/// the application are sent back within the same test and never reach another test.
/// </summary>
public sealed class HttpClientSystem : IPluggedSystem, IAfterApplicationsStarted, ITestScopeAware, IFailureDetailsProvider
{
    private const int MaxExchangesPerTest = 20;
    private const int MaxSuccessBodyLength = 300;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _exchanges = new(StringComparer.Ordinal);
    // One client per test: the handler holds the cookies, so a shared one would carry a login into other tests.
    private readonly ConcurrentDictionary<string, Lazy<HttpClient>> _clients = new(StringComparer.Ordinal);
    private readonly HttpClientOptions _options;

    /// <summary>
    /// Creates the system. Tests normally register it through the builder extension, which also applies the options
    /// callback.
    /// </summary>
    public HttpClientSystem(string? name, HttpClientOptions options)
    {
        Name = name;
        _options = options;
    }

    /// <inheritdoc />
    public string? Name { get; }

    /// <inheritdoc />
    public Task OnApplicationsStartedAsync(Stove stove, CancellationToken cancellationToken)
    {
        if (_options.BaseAddress is not null) return Task.CompletedTask;
        if (_options.ApplicationName is null && stove.Application is null) return Task.CompletedTask;
        _options.BaseAddress = stove.GetApplication(_options.ApplicationName).BaseAddress;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Sends a GET and returns the buffered response; <see cref="StoveHttpResponse{T}.Body"/> deserializes the JSON
    /// body on first access.
    /// </summary>
    public Task<StoveHttpResponse<T>> Get<T>(string uri, IDictionary<string, string>? headers = null) =>
        Send<T>(HttpMethod.Get, uri, body: null, headers);

    /// <summary>Sends a GET and returns the buffered response.</summary>
    public Task<StoveHttpResponse> Get(string uri, IDictionary<string, string>? headers = null) =>
        Send(HttpMethod.Get, uri, body: null, headers);

    /// <summary>
    /// Sends a POST with <paramref name="body"/> as JSON (or as is, when it is an <see cref="HttpContent"/>) and
    /// returns the buffered, typed response.
    /// </summary>
    public Task<StoveHttpResponse<T>> Post<T>(string uri, object? body = null, IDictionary<string, string>? headers = null) =>
        Send<T>(HttpMethod.Post, uri, body, headers);

    /// <summary>
    /// Sends a POST with <paramref name="body"/> as JSON (or as is, when it is an <see cref="HttpContent"/>) and
    /// returns the buffered response.
    /// </summary>
    public Task<StoveHttpResponse> Post(string uri, object? body = null, IDictionary<string, string>? headers = null) =>
        Send(HttpMethod.Post, uri, body, headers);

    /// <summary>
    /// Sends a PUT with <paramref name="body"/> as JSON (or as is, when it is an <see cref="HttpContent"/>) and
    /// returns the buffered, typed response.
    /// </summary>
    public Task<StoveHttpResponse<T>> Put<T>(string uri, object? body = null, IDictionary<string, string>? headers = null) =>
        Send<T>(HttpMethod.Put, uri, body, headers);

    /// <summary>
    /// Sends a PUT with <paramref name="body"/> as JSON (or as is, when it is an <see cref="HttpContent"/>) and
    /// returns the buffered response.
    /// </summary>
    public Task<StoveHttpResponse> Put(string uri, object? body = null, IDictionary<string, string>? headers = null) =>
        Send(HttpMethod.Put, uri, body, headers);

    /// <summary>
    /// Sends a PATCH with <paramref name="body"/> as JSON (or as is, when it is an <see cref="HttpContent"/>) and
    /// returns the buffered, typed response.
    /// </summary>
    public Task<StoveHttpResponse<T>> Patch<T>(string uri, object? body = null, IDictionary<string, string>? headers = null) =>
        Send<T>(HttpMethod.Patch, uri, body, headers);

    /// <summary>
    /// Sends a PATCH with <paramref name="body"/> as JSON (or as is, when it is an <see cref="HttpContent"/>) and
    /// returns the buffered response.
    /// </summary>
    public Task<StoveHttpResponse> Patch(string uri, object? body = null, IDictionary<string, string>? headers = null) =>
        Send(HttpMethod.Patch, uri, body, headers);

    /// <summary>Sends a DELETE and returns the buffered, typed response.</summary>
    public Task<StoveHttpResponse<T>> Delete<T>(string uri, IDictionary<string, string>? headers = null) =>
        Send<T>(HttpMethod.Delete, uri, body: null, headers);

    /// <summary>Sends a DELETE and returns the buffered response.</summary>
    public Task<StoveHttpResponse> Delete(string uri, IDictionary<string, string>? headers = null) =>
        Send(HttpMethod.Delete, uri, body: null, headers);

    /// <summary>
    /// Sends a request with any method and returns the buffered, typed response. Per-request <paramref
    /// name="headers"/> override the client's default headers.
    /// </summary>
    public async Task<StoveHttpResponse<T>> Send<T>(HttpMethod method, string uri, object? body = null, IDictionary<string, string>? headers = null)
    {
        var response = await Send(method, uri, body, headers).ConfigureAwait(false);
        return new StoveHttpResponse<T>(response, _options.JsonSerializerOptions);
    }

    /// <summary>
    /// Sends a request with any method and returns the buffered response. Per-request <paramref name="headers"/>
    /// override the client's default headers.
    /// </summary>
    public async Task<StoveHttpResponse> Send(HttpMethod method, string uri, object? body = null, IDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = body as HttpContent ?? JsonContent.Create(body, body.GetType(), options: _options.JsonSerializerOptions);
        }

        foreach (var (key, value) in _options.DefaultHeaders.Concat(headers ?? new Dictionary<string, string>()))
        {
            request.Headers.Remove(key);
            request.Headers.TryAddWithoutValidation(key, value);
        }

        return await Send(request).ConfigureAwait(false);
    }

    /// <summary>Sends caller-owned content with correlation and returns a buffered Stove response. The caller owns the request.</summary>
    public async Task<StoveHttpResponse> Send(HttpRequestMessage request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var test = StoveTestContext.Require();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(test.CancellationToken, cancellationToken);
        var requestBody = _options.Diagnostics.IncludeRequestBody && request.Content is not null
            ? _options.Diagnostics.Body(await request.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false), test.Redact, request: true) : null;
        var watch = Stopwatch.StartNew();
        using var response = await SendCore(test, request, requestBody, watch, linked.Token).ConfigureAwait(false);
        var rawBody = await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
        var fullBody = _options.Diagnostics.Body(rawBody, test.Redact);
        var shownBody = fullBody;
        if (response.IsSuccessStatusCode && shownBody.Length > MaxSuccessBodyLength) shownBody = shownBody[..MaxSuccessBodyLength] + "… [truncated]";
        Record(test, request, requestBody, watch, $"{(int)response.StatusCode} {response.StatusCode}",
            $"Response body: {(rawBody.Length == 0 ? "(empty)" : shownBody)}");
        var responseHeaders = response.Headers.Concat(response.Content.Headers)
            .ToDictionary(h => h.Key, h => (IReadOnlyList<string>)h.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        var diagnostic = $"{request.Method} {_options.Diagnostics.Url(request.RequestUri)} → {(int)response.StatusCode} {response.StatusCode}\n"
            + $"Request headers:\n{_options.Diagnostics.Headers(request.Headers)}\n"
            + (requestBody is null ? "" : $"Request body: {requestBody}\n")
            + $"Response headers:\n{_options.Diagnostics.Headers(response.Headers)}\n{_options.Diagnostics.Headers(response.Content.Headers)}\n"
            + $"Response body: {fullBody}";
        return new StoveHttpResponse(response.StatusCode, responseHeaders, rawBody, test.Redact(diagnostic));
    }

    /// <summary>
    /// Sends caller-owned content with correlation and returns a buffered, typed response. The caller owns the
    /// request.
    /// </summary>
    public async Task<StoveHttpResponse<T>> Send<T>(HttpRequestMessage request, CancellationToken cancellationToken = default) =>
        new(await Send(request, cancellationToken).ConfigureAwait(false), _options.JsonSerializerOptions);

    /// <summary>Sends a hand-built request; correlation headers are still added. The caller reads and disposes the response.</summary>
    public async Task<HttpResponseMessage> SendRaw(HttpRequestMessage request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var test = StoveTestContext.Require();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(test.CancellationToken, cancellationToken);
        var watch = Stopwatch.StartNew();
        var response = await SendCore(test, request, requestBody: null, watch, linked.Token).ConfigureAwait(false);
        Record(test, request, requestBody: null, watch, $"{(int)response.StatusCode} {response.StatusCode}", "Response body: (not read by Stove; raw response)");
        return response;
    }

    private async Task<HttpResponseMessage> SendCore(StoveTestContext test, HttpRequestMessage request, string? requestBody, Stopwatch watch, CancellationToken cancellationToken)
    {
        foreach (var (key, value) in _options.DefaultHeaders)
            if (!request.Headers.Contains(key)) request.Headers.TryAddWithoutValidation(key, value);
        // The runtime's HTTP handler starts a client span under the activity below and writes that span into
        // traceparent, unless the header is already there. Leaving the header to it makes the application's request
        // span a child of the call that caused it; Stove writes the header itself only where the runtime will not.
        var runtimePropagates = RuntimePropagatesTraceContext();
        foreach (var (key, value) in test.CorrelationHeaders())
        {
            request.Headers.Remove(key);
            if (runtimePropagates && string.Equals(key, StoveHeaders.Traceparent, StringComparison.OrdinalIgnoreCase)) continue;
            request.Headers.TryAddWithoutValidation(key, value);
        }

        // With this activity current, the client span and everything the application does for the request stay in
        // the test's trace.
        using var activity = test.StartCorrelatedActivity("stove.http");
        try
        {
            return await Client(test).SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // No response to show: a refused connection or a timeout is the evidence.
            Record(test, request, requestBody, watch, $"no response: {ex.GetType().Name}: {ex.Message}", detail: null);
            throw;
        }
    }

    private static bool RuntimePropagatesTraceContext()
    {
        if (AppContext.TryGetSwitch("System.Net.Http.EnableActivityPropagation", out var enabled) && !enabled) return false;
        var variable = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_NET_HTTP_ENABLEACTIVITYPROPAGATION");
        if (variable is "0" || string.Equals(variable, "false", StringComparison.OrdinalIgnoreCase)) return false;
        // An application may replace the propagator, for example with one that writes no headers or another format.
        return DistributedContextPropagator.Current.Fields.Contains(StoveHeaders.Traceparent, StringComparer.OrdinalIgnoreCase);
    }

    private void Record(StoveTestContext test, HttpRequestMessage request, string? requestBody, Stopwatch watch, string outcome, string? detail)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"  {request.Method} {_options.Diagnostics.Url(request.RequestUri)} → {outcome} ({watch.Elapsed.TotalMilliseconds:0.#}ms)");
        if (requestBody is not null) line += $"{Environment.NewLine}    Request body: {requestBody}";
        if (detail is not null) line += $"{Environment.NewLine}    {detail}";
        var exchanges = _exchanges.GetOrAdd(test.TestId, _ => new ConcurrentQueue<string>());
        exchanges.Enqueue(line);
        while (exchanges.Count > MaxExchangesPerTest) exchanges.TryDequeue(out _);
    }

    /// <inheritdoc />
    public Task OnTestStartedAsync(StoveTestContext test) => Task.CompletedTask;

    /// <inheritdoc />
    public Task OnTestEndedAsync(StoveTestContext test, Exception? failure)
    {
        ArgumentNullException.ThrowIfNull(test);
        if (_clients.TryRemove(test.TestId, out var client) && client.IsValueCreated) client.Value.Dispose();
        // Failure details are collected after the scope ends; keep a failed test's exchanges until then.
        if (failure is null) _exchanges.TryRemove(test.TestId, out _);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<FailureDetails?> DescribeAsync(StoveTestContext test, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(test);
        if (!_exchanges.TryRemove(test.TestId, out var exchanges) || exchanges.IsEmpty) return Task.FromResult<FailureDetails?>(null);
        var lines = exchanges.ToArray();
        var header = lines.Length < MaxExchangesPerTest ? $"Requests sent ({lines.Length}):" : $"Requests sent (latest {lines.Length}):";
        return Task.FromResult<FailureDetails?>(new FailureDetails(
            Name is null ? "http" : $"http '{Name}'", header + Environment.NewLine + string.Join(Environment.NewLine, lines)));
    }

    private HttpClient Client(StoveTestContext test) =>
        _clients.GetOrAdd(test.TestId, _ => new Lazy<HttpClient>(CreateClient)).Value;

    private HttpClient CreateClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        BaseAddress = _options.BaseAddress
            ?? throw new InvalidOperationException("HttpClient has no BaseAddress and Stove was started without an application."),
        Timeout = _options.Timeout,
    };

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        foreach (var client in _clients.Values.Where(c => c.IsValueCreated)) client.Value.Dispose();
        _clients.Clear();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// A buffered HTTP response. Reading it never fails; assert on <see cref="StatusCode"/> yourself or call <see
/// cref="Expect"/>.
/// </summary>
/// <param name="statusCode">The response status.</param>
/// <param name="headers">Response and content headers, case-insensitive by name.</param>
/// <param name="rawBody">The body as text.</param>
public class StoveHttpResponse(HttpStatusCode statusCode, IReadOnlyDictionary<string, IReadOnlyList<string>> headers, string rawBody)
{
    private readonly string _diagnostic = $"{(int)statusCode} {statusCode}: {new HttpDiagnosticsOptions().Body(rawBody)}";

    internal StoveHttpResponse(HttpStatusCode statusCode, IReadOnlyDictionary<string, IReadOnlyList<string>> headers, string rawBody, string diagnostic)
        : this(statusCode, headers, rawBody) => _diagnostic = diagnostic;

    /// <summary>Copies a response, keeping its diagnostic text.</summary>
    protected StoveHttpResponse(StoveHttpResponse response) : this(response.StatusCode, response.Headers, response.RawBody, response._diagnostic) { }

    /// <summary>
    /// Fails with a <see cref="StoveAssertionException"/> showing the request and the response when the status
    /// differs; otherwise returns this response for chaining.
    /// </summary>
    public StoveHttpResponse Expect(HttpStatusCode expected)
    {
        if (StatusCode != expected)
            throw new StoveAssertionException($"Expected HTTP {(int)expected} {expected}, actual {(int)StatusCode} {StatusCode}.\n{this}");
        return this;
    }
    /// <summary>The response status.</summary>
    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>Response and content headers, case-insensitive by name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Headers { get; } = headers;

    /// <summary>The body as text, exactly as received.</summary>
    public string RawBody { get; } = rawBody;

    /// <summary>Whether the status is in the 200 to 299 range.</summary>
    public bool IsSuccessStatusCode => (int)StatusCode is >= 200 and < 300;

    /// <summary>The request line, headers and bounded, redacted bodies, as used in assertion messages.</summary>
    public override string ToString() => _diagnostic;
}

/// <summary>
/// A buffered HTTP response whose JSON body deserializes to <typeparamref name="T"/> on first access.
/// </summary>
/// <param name="response">The buffered response.</param>
/// <param name="jsonSerializerOptions">Serializer options used for <see cref="Body"/>.</param>
public sealed class StoveHttpResponse<T>(StoveHttpResponse response, JsonSerializerOptions jsonSerializerOptions)
    : StoveHttpResponse(response)
{
    /// <summary>
    /// Fails with a <see cref="StoveAssertionException"/> showing the request and the response when the status
    /// differs; otherwise returns this response for chaining.
    /// </summary>
    public new StoveHttpResponse<T> Expect(HttpStatusCode expected) { base.Expect(expected); return this; }
    private readonly Lazy<T> _body = new(() => Deserialize(response, jsonSerializerOptions));

    /// <summary>The JSON body deserialized on first access; failures preserve the original exception and include bounded, redacted response diagnostics.</summary>
    public T Body => _body.Value;

    private static T Deserialize(StoveHttpResponse response, JsonSerializerOptions options)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(response.RawBody, options)
                ?? throw new JsonException("The response body is null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Could not deserialize the response body to {typeof(T).FullName}: {ex.Message}\n"
                + $"JSON path: {ex.Path ?? "(unknown)"}; line: {ex.LineNumber}; byte: {ex.BytePositionInLine}.\nResponse: {response}", ex);
        }
    }
}

/// <summary>Registers the module on a <see cref="StoveBuilder"/> and resolves it from a test context.</summary>
public static class HttpStoveExtensions
{
    /// <summary>Registers the default (unnamed) instance.</summary>
    public static StoveBuilder WithHttpClient(this StoveBuilder builder, Action<HttpClientOptions>? configure = null) =>
        builder.WithHttpClient(name: null, configure);

    /// <summary>
    /// Registers a named instance, so several of the same kind can run side by side. Resolve it in a test by
    /// passing the same name to the accessor.
    /// </summary>
    public static StoveBuilder WithHttpClient(this StoveBuilder builder, string? name, Action<HttpClientOptions>? configure = null)
    {
        var options = new HttpClientOptions();
        configure?.Invoke(options);
        return builder.WithSystem(new HttpClientSystem(name, options));
    }

    /// <summary>
    /// The system registered on the running environment: the instance with the given name; without a name, the
    /// unnamed instance or the only one registered.
    /// </summary>
    public static HttpClientSystem Http(this StoveTestContext test, string? name = null) => test.GetSystem<HttpClientSystem>(name);
}
