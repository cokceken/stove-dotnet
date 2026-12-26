using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text;
using StoveDotnet.WireMock;
using WireMock.Settings;
using WireMock.Types;
using Xunit;

namespace StoveDotnet.Hosting.AcceptanceTests;

public sealed class WireMockHelperTests(InProcessStoveFixture fixture)
{
    private readonly Stove _stove = fixture.Stove;

    [Theory]
    [InlineData("/stock/{productId}", "/stock/chair", true)]
    [InlineData("/stock/{productId}", "/STOCK/chair", true)]
    [InlineData("/stock/{productId}", "/stock/chair/extra", false)]
    [InlineData("/{bucket}/{key+}", "/invoices/2026/09/inv-1.pdf", true)]
    [InlineData("/charges", "/charges", true)]
    [InlineData("/charges", "/charges/1", false)]
    [InlineData("/v1.0/items(1)", "/v1.0/items(1)", true)]
    public void Path_templates_match_like_openapi(string template, string path, bool expected) =>
        Assert.Equal(expected, PathTemplate.Parse(template).IsMatch(path));

    [Theory]
    [InlineData("/stock?id=5")]
    [InlineData("/stock#top")]
    [InlineData("stock/{id}")]
    [InlineData("{id}")]
    [InlineData("http://localhost/stock")]
    public Task Paths_that_can_never_match_are_rejected(string path) => _stove.Test(async t =>
    {
        // Otherwise the stub silently never answers, and the absence assertion passes whatever the application does.
        var wireMock = t.WireMock("downstream");
        Assert.Throws<ArgumentException>(() => wireMock.MockGet(path));
        await Assert.ThrowsAsync<ArgumentException>(() => wireMock.ShouldNotHaveBeenCalled("GET", path));
    }, TestContext.Current.CancellationToken);

    public static TheoryData<string, Action<WireMockServerSettings>?, string, string> ListenerCases => new()
    {
        { "default", null, "http", "127.0.0.1" },
        { "ssl", s => s.UseSSL = true, "https", "127.0.0.1" },
        { "https scheme", s => s.HostingScheme = HostingScheme.Https, "https", "127.0.0.1" },
        { "both schemes", s => s.HostingScheme = HostingScheme.HttpAndHttps, "http", "127.0.0.1" },
        { "own urls", s => s.Urls = ["http://[::1]:0"], "http", "::1" },
    };

    [Theory]
    [MemberData(nameof(ListenerCases), DisableDiscoveryEnumeration = true)]
    public async Task Server_is_reachable_from_this_machine_only_unless_urls_are_set(
        string name, Action<WireMockServerSettings>? configure, string scheme, string address)
    {
        // Listening on every interface exposes the fake to the network, and makes Windows Firewall ask about each new
        // test executable.
        await using var stove = await StoveBuilder.Create().WithWireMock(name, o => o.ConfigureSettings = configure)
            .StartAsync(TestContext.Current.CancellationToken);
        await stove.Test(t =>
        {
            var server = t.WireMock(name);
            Assert.Equal(scheme, server.ExposedConfiguration.BaseUrl.Scheme);
            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Where(l => server.Server.Ports.Contains(l.Port)).ToList();
            Assert.NotEmpty(listeners);
            Assert.All(listeners, l => Assert.Equal(IPAddress.Parse(address), l.Address));
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Repeated_and_numerous_requests_do_not_flood_the_report()
    {
        var failure = await Assert.ThrowsAsync<StoveTestFailedException>(() => _stove.Test(async t =>
        {
            var wireMock = t.WireMock("downstream");
            wireMock.MockGet("/flood/{id}");
            using var client = new HttpClient { BaseAddress = wireMock.ExposedConfiguration.BaseUrl };
            for (var i = 0; i < 40; i++) await client.GetAsync("/flood/polled", t.CancellationToken);
            for (var i = 0; i < 80; i++) await client.GetAsync($"/flood/{i}", t.CancellationToken);
            throw new InvalidOperationException("failed");
        }, TestContext.Current.CancellationToken));

        var report = Assert.Single(failure.Details, d => d.Title == "wiremock 'downstream'").Content;
        Assert.Contains("Requests received (120):", report, StringComparison.Ordinal);
        Assert.Contains("/flood/79 ", report, StringComparison.Ordinal);
        Assert.InRange(report.Split('\n').Length, 2, 60);
    }

    [Fact]
    public void Path_templates_extract_parameters()
    {
        Assert.True(PathTemplate.Parse("/{bucket}/{object-key+}").TryMatch("/invoices/2026/inv%201.pdf", out var parameters));

        Assert.Equal("invoices", parameters["bucket"]);
        Assert.Equal("2026/inv 1.pdf", parameters["object-key"]);
    }

    [Fact]
    public async Task Secrets_are_left_out_of_wiremock_output_but_not_of_the_recorded_data()
    {
        var failure = await Assert.ThrowsAsync<StoveTestFailedException>(() => _stove.Test(async t =>
        {
            var wireMock = t.WireMock("downstream");
            wireMock.MockPost("/secrets");
            using var client = new HttpClient { BaseAddress = wireMock.ExposedConfiguration.BaseUrl };
            await client.PostAsJsonAsync("/secrets?api_key=hunter2", new { cardNumber = "hunter2", amount = 5 }, t.CancellationToken);

            var request = Assert.Single(wireMock.Requests("POST", "/secrets"));
            Assert.Equal("hunter2", request.QueryValue("api_key"));
            Assert.Contains("hunter2", request.Body!, StringComparison.Ordinal);
            Assert.DoesNotContain("hunter2", request.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("hunter2", Assert.Throws<InvalidOperationException>(() => request.BodyAs<int>()).Message, StringComparison.Ordinal);
            await wireMock.ShouldHaveBeenCalled("POST", "/secrets", times: 2, within: TimeSpan.FromMilliseconds(50));
        }, TestContext.Current.CancellationToken));

        Assert.DoesNotContain("hunter2", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("api_key=[redacted]", failure.InnerException!.Message, StringComparison.Ordinal);
        Assert.Contains("\"amount\":5", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public Task Templated_stubs_record_requests_with_parameters_and_bodies() => _stove.Test(async t =>
    {
        var wireMock = t.WireMock("downstream");
        wireMock.MockPost("/accounts/{accountId}/charges", statusCode: 201, responseBody: new { id = "c-1" });
        using var client = new HttpClient { BaseAddress = wireMock.ExposedConfiguration.BaseUrl };

        var response = await client.PostAsJsonAsync("/accounts/acc-7/charges?currency=EUR", new Charge("order-1", 20m), t.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var request = Assert.Single(await wireMock.ShouldHaveBeenCalled("POST", "/accounts/{accountId}/charges"));
        Assert.Equal("acc-7", request.PathParameters["accountId"]);
        Assert.Equal("EUR", request.QueryValue("currency"));
        Assert.Equal(new Charge("order-1", 20m), request.BodyAs<Charge>());
        Assert.Empty(wireMock.Requests("GET"));
        await Assert.ThrowsAsync<StoveAssertionException>(() => wireMock.ShouldHaveBeenCalled("POST", "/accounts/{accountId}/charges", times: 2, within: TimeSpan.FromMilliseconds(200)));
    });

    [Fact]
    public Task Call_assertions_check_now_and_wait_only_when_asked() => _stove.Test(async t =>
    {
        var wireMock = t.WireMock("downstream");
        wireMock.MockPost("/background");
        using var client = new HttpClient { BaseAddress = wireMock.ExposedConfiguration.BaseUrl };
        async Task CallLater()
        {
            await Task.Delay(300, t.CancellationToken);
            await client.PostAsync("/background", null, t.CancellationToken);
        }

        var first = CallLater();
        await wireMock.ShouldNotHaveBeenCalled("POST", "/background");
        var early = await Assert.ThrowsAsync<StoveAssertionException>(() => wireMock.ShouldHaveBeenCalled("POST", "/background"));
        Assert.Contains("'within'", early.Message, StringComparison.Ordinal);
        Assert.False(first.IsCompleted, "The assertions waited for the background call.");
        await wireMock.ShouldHaveBeenCalled("POST", "/background", within: TimeSpan.FromSeconds(10));
        await first;
        await wireMock.ShouldHaveBeenCalled("POST", "/background");

        // Absence with an interval keeps watching: a call that arrives late fails it, silence passes it.
        wireMock.MockPost("/background/{id}");
        var late = Task.Run(async () => { await Task.Delay(300, t.CancellationToken); await client.PostAsync("/background/1", null, t.CancellationToken); }, t.CancellationToken);
        await Assert.ThrowsAsync<StoveAssertionException>(() => wireMock.ShouldNotHaveBeenCalled("POST", "/background/{id}", TimeSpan.FromSeconds(10)));
        await late;
        await wireMock.ShouldNotHaveBeenCalled("DELETE", "/background", TimeSpan.FromMilliseconds(100));
    }, TestContext.Current.CancellationToken);

    [Fact]
    public Task Raw_responses_serve_xml_and_binary_bodies() => _stove.Test(async t =>
    {
        var wireMock = t.WireMock("downstream");
        // The fixture's WireMock is shared with tests running in parallel: a catch-all template such as
        // /{bucket}/{key+} would also answer their requests, so the stubs stay under their own prefix.
        wireMock.MockRaw("PUT", "/storage/{bucket}/{key+}", 200, "<PutObjectResult/>", "application/xml", new Dictionary<string, string> { ["ETag"] = "\"abc\"" });
        wireMock.MockRaw("GET", "/storage/{bucket}/{key+}", 200, [1, 2, 3], "application/pdf");
        using var client = new HttpClient { BaseAddress = wireMock.ExposedConfiguration.BaseUrl };

        using var put = await client.PutAsync("/storage/invoices/2026/inv-1.pdf", new ByteArrayContent(Encoding.UTF8.GetBytes("pdf")), t.CancellationToken);
        var download = await client.GetByteArrayAsync("/storage/invoices/2026/inv-1.pdf", t.CancellationToken);

        Assert.Equal("<PutObjectResult/>", await put.Content.ReadAsStringAsync(t.CancellationToken));
        Assert.Equal("\"abc\"", put.Headers.ETag?.Tag);
        Assert.Equal([1, 2, 3], download);
        var upload = Assert.Single(await wireMock.ShouldHaveBeenCalled("PUT", "/storage/{bucket}/{key+}"));
        Assert.Equal("2026/inv-1.pdf", upload.PathParameters["key"]);
    });

    [Fact]
    public async Task Requests_of_other_tests_are_not_returned()
    {
        var foreignTestId = string.Empty;
        await _stove.Test(async t =>
        {
            var wireMock = t.WireMock("downstream");
            wireMock.Server.Given(global::WireMock.RequestBuilders.Request.Create().WithPath("/shared").UsingGet())
                .RespondWith(global::WireMock.ResponseBuilders.Response.Create().WithStatusCode(204));
            using var client = new HttpClient { BaseAddress = wireMock.ExposedConfiguration.BaseUrl };
            using var request = new HttpRequestMessage(HttpMethod.Get, "/shared");
            request.Headers.Add(StoveHeaders.TestId, t.TestId);
            foreignTestId = t.TestId;
            await client.SendAsync(request, t.CancellationToken);
        });

        await _stove.Test(async t =>
        {
            Assert.NotEqual(foreignTestId, t.TestId);
            await t.WireMock("downstream").ShouldNotHaveBeenCalled("GET", "/shared");
        });
    }

    private sealed record Charge(string OrderId, decimal Amount);
}
