using Microsoft.Extensions.Time.Testing;

namespace StoveDotnet.Hosting;

/// <summary>
/// A test clock that keeps running with real time and can still jump ahead with <see cref="FakeTimeProvider.Advance"/>.
/// Use it when the application measures time through <see cref="TimeProvider"/> in places the test does not drive: the
/// .NET HTTP resilience handlers take their retry delays and timeouts from the registered provider, so with a clock that
/// stands still a single failed call is never retried and never times out.
/// </summary>
/// <remarks>
/// Time moves in small steps, so timers can fire some milliseconds late. Dispose the clock after Stove: the application
/// may need moving time to shut down. A disposed clock stands still.
/// </remarks>
public sealed class RunningTimeProvider : FakeTimeProvider, IDisposable
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(10);
    private readonly Timer _timer;
    private long _last = System.GetTimestamp();

    /// <summary>Starts the clock at the current time.</summary>
    public RunningTimeProvider() : this(DateTimeOffset.UtcNow) { }

    /// <summary>Starts the clock at the given time.</summary>
    public RunningTimeProvider(DateTimeOffset start) : base(start) =>
        _timer = new Timer(_ => Tick(), null, Step, Step);

    /// <summary>Stops the clock.</summary>
    public void Dispose() => _timer.Dispose();

    private void Tick()
    {
        // Ticks can overlap when a timer callback of the application is slow. Each takes only the time since the last.
        var now = System.GetTimestamp();
        var elapsed = System.GetElapsedTime(Interlocked.Exchange(ref _last, now), now);
        if (elapsed > TimeSpan.Zero) Advance(elapsed);
    }
}
