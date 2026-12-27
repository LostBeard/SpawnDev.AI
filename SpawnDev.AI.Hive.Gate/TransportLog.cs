using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

/// <summary>Throwaway: everything the WebRTC transport says, with times, kept in memory and written only when the test fails.</summary>
internal sealed class TransportLog : ILoggerFactory, ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<(double Ms, int Thread, LogLevel Level, string Text)> _lines = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    public void AddProvider(ILoggerProvider provider) { }
    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
        => _lines.Enqueue((Clock.Elapsed.TotalMilliseconds, Environment.CurrentManagedThreadId, level, formatter(state, ex) + (ex == null ? "" : " " + ex.Message)));
    public void Say(string text) => _lines.Enqueue((Clock.Elapsed.TotalMilliseconds, Environment.CurrentManagedThreadId, LogLevel.Critical, "### " + text));
    public void Write(string path) => File.WriteAllLines(path, _lines.Select(l => $"{l.Ms,10:F1} [{l.Thread,3}] {l.Level.ToString()[..4]} {l.Text.ReplaceLineEndings(" ")}"));
}
