using System.Diagnostics;
using Xunit;

namespace StoveDotnet.UnitTests;

public sealed class RedactionTests
{
    [Theory]
    [InlineData("""{"user":"ann","password":"hunter2"}""", """{"user":"ann","password":"[redacted]"}""")]
    [InlineData("""{"refresh_token" : "a\"hunter2","id":7}""", """{"refresh_token" : "[redacted]","id":7}""")]
    [InlineData("""{"clientSecret":"hunter2 cut off he""", """{"clientSecret":"[redacted]" """)]
    [InlineData("""{"cvv":123,"token":null,"passwords":1}""", """{"cvv":"[redacted]","token":null,"passwords":1}""")]
    [InlineData("""{"payload":"{\"apiKey\":\"hunter2\",\"id\":7}"}""", """{"payload":"{\"apiKey\":\"[redacted]\",\"id\":7}"}""")]
    [InlineData("""{"token":["hunter2","hunter2"],"id":7}""", """{"token":"[redacted]","id":7}""")]
    [InlineData("""{"items":[{"id":7,"password":"hunter2"}],"data":"q=1&token=hunter2"}""", """{"items":[{"id":7,"password":"[redacted]"}],"data":"q=1&token=[redacted]"}""")]
    [InlineData("""{"payload":"{\"token\":\"a\\\"hunter2\",\"id\":7}"}""", """{"payload":"{\"token\":\"[redacted]\",\"id\":7}"}""")]
    [InlineData("login: password: hunter2 ok", "login: password: [redacted] ok")]
    [InlineData("login: password: \"hunter2 hunter2\" ok", "login: password: [redacted] ok")]
    [InlineData("login: password: 'hunter2 hunter2' ok", "login: password: [redacted] ok")]
    [InlineData("GET http://x/cb?code=1&access_token=hunter2&page=2 -> 200", "GET http://x/cb?code=1&access_token=[redacted]&page=2 -> 200")]
    [InlineData("Host=db;Username=app;Password=hunter2;Pooling=true", "Host=db;Username=app;Password=[redacted];Pooling=true")]
    [InlineData("Endpoint=sb://x/;SharedAccessKeyName=Root;SharedAccessKey=hunter2=;", "Endpoint=sb://x/;SharedAccessKeyName=Root;SharedAccessKey=[redacted];")]
    [InlineData("Login { User = ann, Password = hunter2, Id = 7 }", "Login { User = ann, Password = [redacted] Id = 7 }")]
    [InlineData("Authorization: Basic hunter2 hunter2\r\nAccept: a", "Authorization: [redacted]\r\nAccept: a")]
    [InlineData("X-Api-Key: hunter2\nAccept: a", "X-Api-Key: [redacted]\nAccept: a")]
    [InlineData("amqp://app:hunter2@host:5672/", "amqp://[redacted]@host:5672/")]
    [InlineData("sent Bearer hunter2hunter2hunter2 to x", "sent Bearer [redacted] to x")]
    [InlineData("got eyJhbGciOi.eyJzdWIi.c2ln here", "got [redacted] here")]
    [InlineData("Bearer authentication failed at 10:00:00 for order 6de5", "Bearer authentication failed at 10:00:00 for order 6de5")]
    public void Well_known_secrets_are_removed_and_the_rest_stays(string text, string expected)
    {
        var redacted = new RedactionOptions().Apply(text);
        Assert.Equal(expected.TrimEnd(), redacted);
        Assert.Equal(redacted, new RedactionOptions().Apply(redacted));
    }

    [Fact]
    public void Names_and_custom_rules_are_configurable_and_fail_closed()
    {
        var options = new RedactionOptions { Redact = text => text.Replace("ann@example.com", "[email]", StringComparison.Ordinal) };
        options.SensitiveNames.Remove("token");
        options.SensitiveNames.Add("customer_ref");
        Assert.Equal("token=a&customerRef=[redacted]&to=[email]", options.Apply("token=a&customerRef=b&to=ann@example.com"));

        options.Redact = _ => throw new InvalidOperationException("ann@example.com");
        Assert.Equal("[redaction failed]", options.Apply("to=ann@example.com"));
        options.Enabled = false;
        Assert.Equal("password=a", options.Apply("password=a"));
    }

    [Fact]
    public void Large_text_is_handled_in_linear_time()
    {
        var watch = Stopwatch.StartNew();
        foreach (var text in new[] { new string('a', 2_000_000), new string('"', 200_000), new string('\\', 200_000), string.Concat(Enumerable.Repeat("a-b.c:", 200_000)),
                     string.Concat(Enumerable.Repeat("\"a\":[", 200_000)), string.Concat(Enumerable.Repeat("token= ", 200_000)) })
            _ = new RedactionOptions().Apply(text);
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Failure_reports_and_startup_logs_are_redacted_for_every_module()
    {
        await using var stove = await StoveBuilder.Create().WithSystem(new Leaky()).StartAsync(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<StoveTestFailedException>(() => stove.Test(_ => throw new InvalidOperationException("failed")));
        Assert.Contains("password=[redacted]", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", error.ToString(), StringComparison.Ordinal);

        var cause = new InvalidOperationException("not ready");
        cause.Data[StoveStartupException.DetailsKey] = "log: password=hunter2";
        var startup = await Assert.ThrowsAsync<StoveStartupException>(() => StoveBuilder.Create()
            .WithApplication(new FailingApplication(cause)).StartAsync(TestContext.Current.CancellationToken));
        Assert.Contains("password=[redacted]", startup.Message, StringComparison.Ordinal);
    }

    private sealed class Leaky : IPluggedSystem, IFailureDetailsProvider
    {
        public string? Name => null;
        public Task<FailureDetails?> DescribeAsync(StoveTestContext test, CancellationToken cancellationToken) =>
            Task.FromResult<FailureDetails?>(new FailureDetails("leaky", "password=hunter2"));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FailingApplication(Exception cause) : IApplicationUnderTest
    {
        public Task<IApplicationContext> StartAsync(IReadOnlyDictionary<string, string?> configuration, CancellationToken cancellationToken) => throw cause;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
