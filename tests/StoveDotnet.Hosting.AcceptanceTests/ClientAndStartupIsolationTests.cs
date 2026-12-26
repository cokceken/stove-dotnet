using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using StoveDotnet.AspNetCore;
using StoveDotnet.Http;
using Xunit;

namespace StoveDotnet.Hosting.AcceptanceTests;

public sealed class ClientAndStartupIsolationTests(InProcessStoveFixture fixture)
{
    [Fact]
    public async Task Cookies_stay_within_the_test_that_received_them()
    {
        var loggedIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedOther = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.WhenAll(
            fixture.Stove.Test(async t =>
            {
                await t.Http().Get("/login/alice");
                loggedIn.SetResult();
                await checkedOther.Task.WaitAsync(t.CancellationToken);
                Assert.Equal("alice", (await t.Http().Get("/me")).RawBody);
            }, TestContext.Current.CancellationToken),
            fixture.Stove.Test(async t =>
            {
                await loggedIn.Task.WaitAsync(t.CancellationToken);
                try { Assert.Equal("anonymous", (await t.Http().Get("/me")).RawBody); }
                finally { checkedOther.SetResult(); }
            }, TestContext.Current.CancellationToken));

        await fixture.Stove.Test(async t => Assert.Equal("anonymous", (await t.Http().Get("/me")).RawBody),
            TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_startup_returns_while_the_application_hangs(bool honorsCancellation)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new HangingService(honorsCancellation, release.Task);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var start = StoveBuilder.Create().WithAspNetCoreApplication<Program>(o =>
        {
            o.Configuration["TestApp:Greeting"] = "hello";
            o.ConfigureWebHost = web => web.ConfigureServices(s => s.AddSingleton<IHostedService>(service));
        }).StartAsync(cancellation.Token);
        try
        {
            await service.Starting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            var watch = Stopwatch.StartNew();
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(15));
            Assert.Equal(honorsCancellation, service.WasCancelled);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Startup_logs_written_inside_a_trace_are_part_of_the_startup_error()
    {
        var error = await Assert.ThrowsAsync<StoveStartupException>(() => StoveBuilder.Create().WithAspNetCoreApplication<Program>(o =>
        {
            o.Configuration["TestApp:Greeting"] = "hello";
            o.ConfigureWebHost = web => web.ConfigureServices(s => s.AddHostedService<TracedStartupFailure>());
        }).StartAsync(TestContext.Current.CancellationToken));
        Assert.Contains("the schema is out of date", error.Message, StringComparison.Ordinal);
    }

    private sealed class TracedStartupFailure(Microsoft.Extensions.Logging.ILogger<TracedStartupFailure> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            using var activity = new Activity("migrate").Start();
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, "the schema is out of date");
            throw new InvalidOperationException("cannot start");
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class HangingService(bool honorsCancellation, Task release) : IHostedService
    {
        private readonly TaskCompletionSource _starting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Starting => _starting.Task;
        public bool WasCancelled { get; private set; }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            _starting.TrySetResult();
            try { await release.WaitAsync(honorsCancellation ? cancellationToken : CancellationToken.None); }
            catch (OperationCanceledException) { WasCancelled = true; throw; }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
