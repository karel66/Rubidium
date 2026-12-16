using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Rubidium.Authentication;
using Rubidium.Hosting;
using Rubidium.Http;
using Rubidium.Scheduling;

namespace Rubidium.Tests.Support;

/// <summary>
/// Wraps a <see cref="FakeTimeProvider"/> and reports each timer a runner creates, so a test knows the runner
/// is waiting (and for how long) before it advances the clock.
/// </summary>
internal sealed class WaitTrackingTimeProvider(FakeTimeProvider inner) : TimeProvider
{
    private readonly BlockingCollection<TimeSpan> _waits = [];

    /// <summary>
    /// Moves the wall clock the runner sees without moving the monotonic timestamp, like an NTP correction or a
    /// manual clock change. (FakeTimeProvider itself can't go backwards.)
    /// </summary>
    public TimeSpan WallClockShift { get; set; }

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + WallClockShift;
    public override long GetTimestamp() => inner.GetTimestamp();
    public override long TimestampFrequency => inner.TimestampFrequency;
    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = inner.CreateTimer(callback, state, dueTime, period);
        _waits.Add(dueTime);
        return timer;
    }

    /// <summary>Blocks until a runner starts its next wait and returns its length.</summary>
    public TimeSpan NextWait() =>
        _waits.TryTake(out var wait, TimeSpan.FromSeconds(5)) ? wait : throw new TimeoutException("The runner did not start waiting.");

    /// <summary>Waits for the runner's next wait and lets it elapse.</summary>
    public TimeSpan CompleteNextWait()
    {
        var wait = NextWait();
        inner.Advance(wait);
        return wait;
    }
}

internal sealed record RecordedRequest(Uri Url, DateTimeOffset At);

/// <summary>HTTP handler that records each call (with its time from the fake clock) and returns 200 by default.</summary>
internal sealed class RecordingHandler(TimeProvider time) : HttpMessageHandler
{
    public BlockingCollection<RecordedRequest> Requests { get; } = [];

    public Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> Respond { get; set; } =
        (_, _) => new HttpResponseMessage(HttpStatusCode.OK);

    public RecordedRequest NextRequest() =>
        Requests.TryTake(out var request, TimeSpan.FromSeconds(5)) ? request : throw new TimeoutException("No request was sent.");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(new RecordedRequest(request.RequestUri!, time.GetUtcNow()));
        return Task.Run(() => Respond(request, cancellationToken), CancellationToken.None);
    }
}

internal sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
}

internal static class TestSeed
{
    /// <summary>The RFC 6238 test key "12345678901234567890" in base32.</summary>
    public const string Value = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
}

internal sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

internal sealed class ListLogger : ILogger, ILoggerProvider
{
    public ConcurrentQueue<LogEntry> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));

    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
}

internal sealed class RecordingServiceFailure : IServiceFailure
{
    private int _exitCode;

    public ManualResetEventSlim Stopped { get; } = new();

    public int ExitCode => Volatile.Read(ref _exitCode);

    public bool StopRequested => Stopped.IsSet;

    public void SetExitCode(int exitCode)
    {
        if (exitCode != ExitCodes.Success)
            Interlocked.CompareExchange(ref _exitCode, exitCode, ExitCodes.Success);
    }

    public void StopService(int exitCode)
    {
        SetExitCode(exitCode);
        Stopped.Set();
    }
}

internal sealed class StubHostEnvironment(string environmentName = "Production", string contentRootPath = "") : IHostEnvironment
{
    public string EnvironmentName { get; set; } = environmentName;
    public string ApplicationName { get; set; } = Program.ServiceName;
    public string ContentRootPath { get; set; } = contentRootPath;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

/// <summary>A clock, an HTTP stub and a logger wired together for runner and service tests.</summary>
internal sealed class Harness
{
    public RecordingServiceFailure Failure { get; } = new();

    public static readonly DateTimeOffset Start = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    public FakeTimeProvider Clock { get; } = new(Start);
    public WaitTrackingTimeProvider RunnerClock { get; }
    public RecordingHandler Http { get; }
    public IActionInvoker Invoker { get; }
    public ListLogger Log { get; } = new();

    public Harness()
    {
        RunnerClock = new WaitTrackingTimeProvider(Clock);
        Http = new RecordingHandler(Clock);
        // The invoker uses the plain fake clock so its timeout timers don't show up as runner waits.
        Assert.True(Totp.TryCreate(TestSeed.Value, Clock, out var totp, out _));
        Invoker = new ActionInvoker(new HandlerFactory(Http), Clock, totp!);
    }

    public static Schedule Schedule(string cron, string name = "job", int timeoutSeconds = 30)
    {
        Assert.True(Rubidium.Scheduling.Schedule.TryParseCron(cron, out var expression, out var error), error);
        return new Schedule(name, cron, expression, new Uri($"http://app.local/{name}"), TimeZoneInfo.Utc,
            TimeSpan.FromSeconds(timeoutSeconds));
    }

    public ScheduleRunner Runner(Schedule schedule, Action<Exception>? onFatal = null) =>
        new(schedule, Invoker, RunnerClock, Log, onFatal);
}

/// <summary>A clock that throws: stands in for an internal bug in a runner, outside the HTTP call.</summary>
internal sealed class BrokenClock : TimeProvider
{
    public const string Message = "The clock broke.";

    public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException(Message);
}

/// <summary>A logger whose every write fails.</summary>
internal sealed class ThrowingLogger : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        throw new IOException("The log is unavailable.");
}
