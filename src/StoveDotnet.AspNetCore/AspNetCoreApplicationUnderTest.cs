using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StoveDotnet.Hosting;

namespace StoveDotnet.AspNetCore;

/// <summary>
/// Options of an ASP.NET Core application under test, including per-application configuration and readiness from
/// <see cref="ApplicationOptions"/>.
/// </summary>
public sealed class AspNetCoreApplicationOptions : ApplicationOptions
{
    /// <summary>Kestrel port; 0 picks a free port.</summary>
    public int Port { get; set; }

    /// <summary>Hosting environment name. Defaults to WebApplicationFactory's default (Development).</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Extra web host customization. Anything done here (e.g. replacing services) is the test author's decision; Stove
    /// itself never replaces application services.
    /// </summary>
    public Action<IWebHostBuilder>? ConfigureWebHost { get; set; }
}

/// <summary>Runs an ASP.NET Core application in-process on a real Kestrel port.</summary>
public sealed class AspNetCoreApplicationUnderTest<TEntryPoint> : IApplicationUnderTest, IFailureDetailsProvider where TEntryPoint : class
{
    // How long a cancelled startup may take to unwind before Stove stops waiting for it.
    private static readonly TimeSpan CancelledStartupGrace = TimeSpan.FromSeconds(5);
    private readonly ApplicationLogCollector _logs = new();
    private readonly AspNetCoreApplicationOptions _options;
    private StoveWebApplicationFactory? _factory;

    /// <summary>Creates the adapter. Tests normally use <c>WithAspNetCoreApplication</c>.</summary>
    public AspNetCoreApplicationUnderTest(AspNetCoreApplicationOptions options)
    {
        _options = options;
    }

    /// <inheritdoc />
    public async Task<IApplicationContext> StartAsync(IReadOnlyDictionary<string, string?> configuration, CancellationToken cancellationToken)
    {
        _factory = new StoveWebApplicationFactory(configuration, _options, _logs, cancellationToken);
        // The endpoint is part of the Kestrel options, which are applied before the host is built.
        // WebApplicationFactory.UseKestrel(int port) instead sets the address after the build, while the application's
        // own entry point is already on its way to starting the server; when the entry point wins, startup fails with
        // "IServerAddressesFeature.Addresses cannot be modified after the server has started".
        var port = _options.Port;
        _factory.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port));
        var startup = Task.Run(_factory.StartServer, cancellationToken);
        try
        {
            await startup.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The factory has asked the host to stop. Application code that ignores that cannot be interrupted, so the
            // wait for it is bounded, and whatever it throws later is no longer of interest.
            _ = startup.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            await Task.WhenAny(startup, Task.Delay(CancelledStartupGrace, CancellationToken.None)).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            _logs.AttachStartupLogs(ex);
            throw;
        }

        var addresses = _factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        var address = addresses?.FirstOrDefault()
            ?? throw new InvalidOperationException("The application started but Kestrel reported no listening address.");

        return new AspNetCoreApplicationContext(_factory.Services, new Uri(address.Replace("[::]", "localhost", StringComparison.Ordinal)));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<FailureDetails?> DescribeAsync(StoveTestContext test, CancellationToken cancellationToken) => _logs.DescribeAsync(test, cancellationToken);

    private sealed class StoveWebApplicationFactory(
        IReadOnlyDictionary<string, string?> configuration,
        AspNetCoreApplicationOptions options, ApplicationLogCollector logs, CancellationToken startupCancellation) : WebApplicationFactory<TEntryPoint>
    {
        // Same as the base implementation, which has no way to cancel a start that hangs.
        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = builder.Build();
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            // Program.cs starts the host itself, without this token; stopping the application is what cancels it there.
            using var stop = startupCancellation.Register(lifetime.StopApplication);
            host.StartAsync(startupCancellation).GetAwaiter().GetResult();
            return host;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            if (options.Environment is not null)
            {
                builder.UseEnvironment(options.Environment);
            }

            // UseSetting values are visible to top-level Program.cs code before Build().
            foreach (var (key, value) in configuration)
            {
                builder.UseSetting(key, value);
            }

            options.ConfigureWebHost?.Invoke(builder);
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
        }
    }

    private sealed record AspNetCoreApplicationContext(IServiceProvider Services, Uri BaseAddress) : IApplicationContext;
}

/// <summary>Registers the module on a <see cref="StoveBuilder"/> and resolves it from a test context.</summary>
public static class AspNetCoreStoveBuilderExtensions
{
    /// <summary>Runs <typeparamref name="TEntryPoint"/>'s application (usually <c>Program</c>) on a real Kestrel port.</summary>
    public static StoveBuilder WithAspNetCoreApplication<TEntryPoint>(
        this StoveBuilder builder,
        Action<AspNetCoreApplicationOptions>? configure = null) where TEntryPoint : class
        => builder.WithAspNetCoreApplication<TEntryPoint>(null, configure);

    /// <summary>
    /// Runs <typeparamref name="TEntryPoint"/>'s application on a real Kestrel port under a name, so several
    /// applications can run side by side.
    /// </summary>
    public static StoveBuilder WithAspNetCoreApplication<TEntryPoint>(
        this StoveBuilder builder, string? name,
        Action<AspNetCoreApplicationOptions>? configure = null) where TEntryPoint : class
    {
        var options = new AspNetCoreApplicationOptions();
        configure?.Invoke(options);
        return builder.WithApplication(name, new AspNetCoreApplicationUnderTest<TEntryPoint>(options), options);
    }
}
