using System;
using System.IO;
using Microsoft.Extensions.Logging;

namespace ForgePilot.VSExtension.Completions;

/// <summary>
/// A file logger for the completion path only.
///
/// <para><b>Why not the shared Serilog sink.</b> <c>Log.Logger</c> is
/// configured while the chat tool window is being built, and completions do not
/// depend on that window ever being opened — a user can enable completions and
/// press the keybinding without the chat ever loading, in which case every
/// message would go to Serilog's silent default. The completion stack was
/// previously constructed with its logger argument omitted, so it got
/// <c>NullLogger</c> instead and the path produced no diagnostics at all: a
/// request that timed out on a cold CLI left nothing behind to find.</para>
///
/// <para>Its own file rather than the shared one, because the questions asked
/// of it are narrow and timing-shaped — how long did that take, was it a
/// timeout or a decline, is the process being recycled — and they are easier to
/// read without a session transcript interleaved.</para>
/// </summary>
internal sealed class CompletionLogger : ILogger
{
    private static readonly object WriteGate = new();

    private readonly string _path;

    private CompletionLogger(string path) => _path = path;

    /// <summary>The log file for today, which is what to read when testing.</summary>
    internal static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ForgePilot", "logs", $"completions-{DateTime.Now:yyyyMMdd}.log");

    /// <summary>
    /// A logger, or null if the log directory cannot be created — in which case
    /// the provider falls back to its own NullLogger and simply stays quiet.
    /// </summary>
    internal static ILogger<ForgePilot.Services.Completions.ClaudeCliCompletionProvider>? Create()
    {
        try
        {
            var path = LogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return new Typed(new CompletionLogger(path));
        }
        catch
        {
            return null;
        }
    }

    public IDisposable BeginScope<TState>(TState state) => NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;

        try
        {
            var line = $"{DateTime.Now:HH:mm:ss.fff} [{Abbreviate(logLevel)}] " +
                       formatter(state, exception);

            if (exception is not null) line += Environment.NewLine + exception;

            // Serialised: the provider logs from a background request task and
            // the warm-up logs from another, so two writers are normal.
            lock (WriteGate)
            {
                File.AppendAllText(_path, line + Environment.NewLine);
            }
        }
        catch
        {
            // Diagnostics must never break the thing they are diagnosing.
        }
    }

    private static string Abbreviate(LogLevel level) => level switch
    {
        LogLevel.Critical => "CRT",
        LogLevel.Error => "ERR",
        LogLevel.Warning => "WRN",
        LogLevel.Information => "INF",
        LogLevel.Debug => "DBG",
        _ => "TRC",
    };

    /// <summary>
    /// The provider asks for <c>ILogger&lt;T&gt;</c>; this is the same logger
    /// wearing that type.
    /// </summary>
    private sealed class Typed : ILogger<ForgePilot.Services.Completions.ClaudeCliCompletionProvider>
    {
        private readonly ILogger _inner;

        internal Typed(ILogger inner) => _inner = inner;

        public IDisposable BeginScope<TState>(TState state) => _inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => _inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private sealed class NullScope : IDisposable
    {
        internal static readonly NullScope Instance = new();
        private NullScope() { }
        public void Dispose() { }
    }
}
