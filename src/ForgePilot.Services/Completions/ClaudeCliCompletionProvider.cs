using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ForgePilot.Services.ClaudeCli;
using ForgePilot.Services.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgePilot.Services.Completions;

/// <summary>
/// Inline completions through the Claude Code CLI, authenticated by the same
/// subscription login the chat window uses. No API key, and nothing billed per
/// request.
///
/// <para><b>Why a long-lived process.</b> Measured on this machine, a one-shot
/// <c>claude -p</c> costs 7.5–11s end to end, and a trivial prompt costs nearly
/// as much as a real one — the overhead is per-invocation CLI setup, not
/// generation, so no amount of prompt trimming touches it. (Node boot alone is
/// ~1s, so it is not process spawn either.) Keeping one process alive pays that
/// cost once and leaves only the model round trip per completion.</para>
///
/// <para><b>Why not the chat's process host.</b> That host is wired to the MCP
/// permission pipe and the question broker, and its conversation is the user's.
/// Completions must not appear in that transcript, must not trigger permission
/// banners, and must not queue behind a long agent turn.</para>
///
/// <para><b>Flags.</b> <c>--safe-mode</c> drops CLAUDE.md, MCP servers, hooks
/// and plugins while explicitly leaving auth working; <c>--tools ""</c> removes
/// the tool set entirely, so a completion can never touch the filesystem.
/// <c>--bare</c> looks similar but is unusable here: it reads auth strictly
/// from <c>ANTHROPIC_API_KEY</c>, never the OAuth login — the exact thing this
/// provider exists to avoid.</para>
/// </summary>
public sealed class ClaudeCliCompletionProvider : ICompletionProvider, IDisposable
{
    /// <summary>
    /// Every completion is a fresh turn appended to the same CLI conversation,
    /// so history grows without ever being useful — earlier completions are
    /// unrelated to the current caret. The process is recycled after this many
    /// turns to keep the prompt small and predictable.
    /// </summary>
    private const int MaxTurnsPerProcess = 20;

    /// <summary>
    /// Ceiling on a warm-up turn. Generous because nobody is waiting on it,
    /// and a warm-up that gives up early leaves the next real request cold.
    /// </summary>
    private static readonly TimeSpan WarmUpTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How long the next request will wait for an abandoned turn's result to
    /// drain off stdout before giving up on the process entirely. Draining is
    /// strictly cheaper than a cold start, but not without limit.
    /// </summary>
    private static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(25);

    private const string SystemPrompt =
        "You are a code completion engine. You will be given a file with <CURSOR> marking a " +
        "caret position. Reply with ONLY the code that should be inserted at <CURSOR>. " +
        "No prose, no explanation, no markdown fences, and never repeat code that already " +
        "surrounds the cursor. If nothing sensible can be completed, reply with nothing at all.";

    private readonly ForgePilotOptions _options;
    private readonly CompletionOptions _completionOptions;
    private readonly ILogger _logger;

    // One request at a time: the process is a single conversation, so two
    // concurrent turns would interleave on the same stdin/stdout pair.
    private readonly SemaphoreSlim _requestGate = new(1, 1);

    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private int _turnsOnCurrentProcess;
    private bool _disposed;

    /// <summary>
    /// Results still sitting on stdout that belong to turns nobody is waiting
    /// for any more.
    ///
    /// <para>When a request times out, the CLI is still working and will
    /// eventually emit that turn's <c>result</c>. Killing the process to be rid
    /// of it is what made a single slow completion poison every one after it:
    /// the next request then paid a 14s cold start and timed out in turn.
    /// Keeping the process means the stale result must be read and thrown away
    /// before the next turn's answer is believed — otherwise a completion for
    /// the previous caret gets inserted at the current one, which is worse than
    /// being slow.</para>
    ///
    /// <para>Nothing reads stdout between requests, so an abandoned result just
    /// sits in the pipe buffer until the next request drains it. Safe only
    /// because a completion result is small; a megabyte of pending output would
    /// block the child instead.</para>
    /// </summary>
    private int _resultsToDiscard;

    public ClaudeCliCompletionProvider(
        ForgePilotOptions options,
        CompletionOptions completionOptions,
        ILogger<ClaudeCliCompletionProvider>? logger = null)
    {
        _options = options;
        _completionOptions = completionOptions;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Always true: authentication belongs to the CLI, so there is nothing to
    /// configure here. A CLI that is not logged in surfaces that on first use
    /// rather than being predictable up front.
    /// </summary>
    public bool IsConfigured => true;

    public async Task<CompletionResult> CompleteAsync(
        CompletionContext context, CancellationToken cancellationToken)
    {
        if (_disposed || context.IsTriviallyEmpty) return CompletionResult.Declined();

        // Don't queue: if a completion is already running, the caret has moved
        // on and waiting would only produce a stale suggestion late.
        if (!await _requestGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return CompletionResult.Busy();

        var budget = RequestTimeout();
        var started = Stopwatch.StartNew();

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(budget);

            var result = await RequestAsync(context, timeout.Token).ConfigureAwait(false);

            _logger.LogInformation(
                "[Completions] {Status} in {Elapsed}ms (turn {Turn} on this process, {Chars} chars)",
                result.Status, started.ElapsedMilliseconds, _turnsOnCurrentProcess,
                result.Text?.Length ?? 0);

            return result;
        }
        catch (OperationCanceledException)
        {
            // Two different things arrive here and they are not the same event.
            //
            // The caller cancelled (the user kept typing): nothing is wrong,
            // but a turn is in flight whose result nobody wants.
            //
            // Or the budget ran out: also a turn in flight. Either way the fix
            // is the same and it is NOT to kill the process — doing that is
            // what made one slow completion condemn the next, because the
            // replacement paid a cold start and ran out of budget too. Mark the
            // orphaned result for discard and keep the warm process.
            //
            // The counter itself is maintained by RequestAsync, the only code
            // that knows whether this turn reached stdin. Incrementing here
            // would invent an orphan whenever cancellation landed before the
            // write - while draining a previous one, say - and the next request
            // would then wait out the whole drain budget for a result that was
            // never coming, and throw away a perfectly healthy process.
            var userCancelled = cancellationToken.IsCancellationRequested;
            _logger.LogInformation(
                "[Completions] {Reason} after {Elapsed}ms of a {Budget}ms budget; " +
                "keeping the process and discarding {Pending} orphaned result(s)",
                userCancelled ? "Cancelled by the caller" : "Timed out",
                started.ElapsedMilliseconds, (int)budget.TotalMilliseconds, _resultsToDiscard);

            return userCancelled ? CompletionResult.Cancelled() : CompletionResult.TimedOut();
        }
        catch (Exception ex)
        {
            // A real fault: the stream is in an unknown state, so the process
            // genuinely cannot be trusted any more.
            _logger.LogWarning(ex, "[Completions] CLI request failed after {Elapsed}ms",
                started.ElapsedMilliseconds);
            StopProcess();
            return CompletionResult.Failed();
        }
        finally
        {
            _requestGate.Release();
        }
    }

    /// <summary>
    /// Budget for one request, from options, clamped to something a human will
    /// actually sit through.
    ///
    /// <para>Both routes into completions answer only
    /// <c>ProposalScenario.ExplicitInvocation</c> — the user pressed a key and
    /// is waiting — so this is not a typing-pause deadline. It was 20 seconds
    /// flat, which sounds generous and was not: it had to cover the CLI's
    /// 11–14s session set-up, leaving a few seconds for the model and
    /// guaranteeing a timeout whenever the process was cold. With warm-up doing
    /// its job a request lands in 3.6–5.9s and this ceiling is never
    /// approached.</para>
    /// </summary>
    private TimeSpan RequestTimeout()
    {
        var seconds = _completionOptions.TimeoutSeconds;
        if (seconds < 5) seconds = 5;
        if (seconds > 180) seconds = 180;
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// Starts the CLI and sends one throwaway turn, so the session set-up a
    /// real completion would otherwise pay for is already done.
    /// </summary>
    public async Task WarmUpAsync(CancellationToken cancellationToken)
    {
        if (_disposed) return;

        // A warm-up is never worth making a real request wait.
        if (!await _requestGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;

        var started = Stopwatch.StartNew();

        try
        {
            if (_process is { HasExited: false } && _turnsOnCurrentProcess > 0)
                return; // already warm

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(WarmUpTimeout);

            // An empty file at the caret. The model correctly has nothing to
            // add and replies with an empty string, so the turn costs almost no
            // output tokens while still paying the whole set-up cost.
            var result = await RequestAsync(CompletionContext.ForWarmUp(), timeout.Token)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "[Completions] Warm-up turn finished in {Elapsed}ms ({Status})",
                started.ElapsedMilliseconds, result.Status);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[Completions] Warm-up abandoned after {Elapsed}ms",
                started.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            // Nothing is waiting on this, so a failure is only worth a note.
            _logger.LogWarning(ex, "[Completions] Warm-up failed after {Elapsed}ms",
                started.ElapsedMilliseconds);
            StopProcess();
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task<CompletionResult> RequestAsync(CompletionContext context, CancellationToken cancel)
    {
        EnsureProcess();

        // Clear any orphaned result before this turn's own answer is believed.
        // Done under its own budget: draining is cheaper than a cold start, but
        // if the abandoned turn is wedged, a fresh process beats waiting.
        if (_resultsToDiscard > 0 && !await DrainOrphanedResultsAsync(cancel).ConfigureAwait(false))
        {
            _logger.LogWarning(
                "[Completions] Could not drain {Pending} orphaned result(s) within {Budget}ms; " +
                "restarting the CLI",
                _resultsToDiscard, (int)DrainBudget.TotalMilliseconds);
            StopProcess();
            EnsureProcess();
        }

        var payload = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "user",
            ["message"] = new Dictionary<string, object>
            {
                ["role"] = "user",
                ["content"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["type"] = "text",
                        ["text"] = BuildPrompt(context)
                    }
                }
            }
        });

        await _stdin!.WriteLineAsync(payload).ConfigureAwait(false);
        await _stdin!.FlushAsync().ConfigureAwait(false);

        _turnsOnCurrentProcess++;

        CompletionResult outcome;

        try
        {
            outcome = await ReadResultAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The turn is already on its way to the CLI and will produce a
            // result nobody is waiting for. Counted here, where the write is
            // known to have happened, so the tally can never run ahead of
            // what is actually queued on stdout.
            _resultsToDiscard++;
            throw;
        }

        // Recycle before the conversation grows enough to slow every later
        // completion down. Re-warming is left to the caller: doing it here
        // would hold the request gate and make the user wait for it.
        if (_turnsOnCurrentProcess >= MaxTurnsPerProcess)
        {
            _logger.LogInformation(
                "[Completions] Recycling the CLI process after {Turns} turns", _turnsOnCurrentProcess);
            StopProcess();
            NeedsWarmUp = true;
        }

        if (outcome.Status != CompletionStatus.Suggested) return outcome;

        var cleaned = Clean(outcome.Text);
        return cleaned is null ? CompletionResult.Declined() : CompletionResult.Suggested(cleaned);
    }

    /// <summary>
    /// True when the process was deliberately stopped and the next real request
    /// would otherwise pay a cold start. Cleared by the next warm-up.
    /// </summary>
    public bool NeedsWarmUp { get; private set; }

    /// <summary>
    /// Reads and throws away results belonging to turns nobody is waiting for.
    /// Returns false if they did not all arrive within <see cref="DrainBudget"/>.
    /// </summary>
    private async Task<bool> DrainOrphanedResultsAsync(CancellationToken cancel)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(DrainBudget);

        var started = Stopwatch.StartNew();

        try
        {
            while (_resultsToDiscard > 0)
            {
                budget.Token.ThrowIfCancellationRequested();

                var line = await _stdout!.ReadLineAsync().ConfigureAwait(false);

                // The process exited; there is nothing left to drain and the
                // counter would otherwise stall every later request.
                if (line is null)
                {
                    _resultsToDiscard = 0;
                    return false;
                }

                if (line.Length == 0) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("type", out var type) &&
                        type.GetString() == "result")
                    {
                        _resultsToDiscard--;
                    }
                }
                catch (JsonException)
                {
                    // Not a stream-json line; nothing to count.
                }
            }

            _logger.LogInformation("[Completions] Drained orphaned result(s) in {Elapsed}ms",
                started.ElapsedMilliseconds);
            return true;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads stream-json lines until the turn's <c>result</c> event arrives.
    /// Everything else on the stream (init, partial assistant messages) is
    /// ignored — only the final text is wanted.
    /// </summary>
    private async Task<CompletionResult> ReadResultAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            var line = await _stdout!.ReadLineAsync().ConfigureAwait(false);

            // Null means the CLI exited - usually a login problem or a bad CLI
            // path. A failure, not an empty suggestion: the difference decides
            // whether the caller may cache this answer for the caret.
            if (line is null)
            {
                _logger.LogWarning(
                    "[Completions] The CLI closed stdout without a result (exited={Exited})",
                    _process?.HasExited);
                return CompletionResult.Failed();
            }

            if (line.Length == 0) continue;

            JsonElement evt;
            try
            {
                using var doc = JsonDocument.Parse(line);
                evt = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }

            if (!evt.TryGetProperty("type", out var type) || type.GetString() != "result")
                continue;

            if (evt.TryGetProperty("is_error", out var isError) &&
                isError.ValueKind == JsonValueKind.True)
            {
                _logger.LogWarning("[Completions] CLI reported an error result: {Subtype}",
                    evt.TryGetProperty("subtype", out var sub) ? sub.GetString() : "unknown");
                return CompletionResult.Failed();
            }

            var text = evt.TryGetProperty("result", out var result) ? result.GetString() : null;

            // An empty reply is the system prompt working as intended: the
            // model was told to say nothing when there is nothing to add. That
            // is a real answer about this caret, so it is reported as a decline
            // rather than a failure, and the caller may remember it.
            return string.IsNullOrEmpty(text)
                ? CompletionResult.Declined()
                : CompletionResult.Suggested(text!);
        }

        cancel.ThrowIfCancellationRequested();
        return CompletionResult.Cancelled();
    }

    private string BuildPrompt(CompletionContext context)
    {
        var language = string.IsNullOrWhiteSpace(context.LanguageId) ? "code" : context.LanguageId;

        return new StringBuilder()
            .Append("Language: ").Append(language).Append('\n')
            .Append("File: ").Append(SafeFileName(context.FilePath)).Append("\n\n")
            .Append("<code>\n")
            .Append(context.Prefix)
            .Append("<CURSOR>")
            .Append(context.Suffix)
            .Append("\n</code>")
            .ToString();
    }

    private void EnsureProcess()
    {
        if (_process is { HasExited: false }) return;

        StopProcess();

        var psi = new ProcessStartInfo
        {
            FileName = _options.ClaudeCliPath,
            Arguments = BuildArguments(),
            WorkingDirectory = _options.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
        };

        _process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start '{_options.ClaudeCliPath}'.");

        // Force BOM-less UTF-8 with Unix line endings on stdin, the way the
        // chat host already does.
        //
        // net472's ProcessStartInfo has no StandardInputEncoding, so the writer
        // .NET hands back encodes with the system ANSI code page: any non-ASCII
        // in the file being completed - Cyrillic, CJK, an em-dash in a comment,
        // an emoji in a string literal - reached the CLI as '?'. The model was
        // then completing code it had been shown incorrectly, silently, and
        // only for users whose code is not pure ASCII.
        //
        // NewLine matters too. The default on Windows is CRLF, so every
        // request arrived with a trailing carriage return inside the
        // stream-json line. It is tolerated today, which is exactly what makes
        // it worth pinning: nothing would announce it if that stopped being
        // true.
        _stdin = new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(false))
        {
            AutoFlush = false,
            NewLine = "\n",
        };

        _stdout = _process.StandardOutput;
        _turnsOnCurrentProcess = 0;
        NeedsWarmUp = false;

        // Drained on a background task: a full stderr pipe blocks the child,
        // which would look like a completion that never returns.
        _ = Task.Run(async () =>
        {
            try
            {
                var stderr = await _process!.StandardError.ReadToEndAsync().ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(stderr))
                    _logger.LogWarning("[Completions] CLI stderr: {Stderr}", stderr.Trim());
            }
            catch { /* the process is gone; nothing to report */ }
        });

        // The CLI is killed with the IDE rather than outliving it.
        ChildProcessTracker.AddProcess(_process);

        _logger.LogInformation("[Completions] Started CLI completion process (model={Model})",
            _completionOptions.Model);
    }

    private string BuildArguments()
    {
        var sb = new StringBuilder();
        sb.Append("-p --input-format stream-json --output-format stream-json --verbose");

        // No tools at all: a completion has no business reading or writing
        // anything, and the tool definitions are prompt weight on every turn.
        sb.Append(" --tools \"\"");

        // Drops CLAUDE.md, MCP servers, hooks and plugins. Auth is explicitly
        // unaffected, which is what makes this usable on a subscription.
        sb.Append(" --safe-mode");
        sb.Append(" --disable-slash-commands");

        if (!string.IsNullOrWhiteSpace(_completionOptions.Model))
        {
            sb.Append(" --model ");
            sb.Append(EscapeArgument(_completionOptions.Model.Trim()));
        }

        sb.Append(" --system-prompt ");
        sb.Append(EscapeArgument(SystemPrompt));

        return sb.ToString();
    }

    /// <summary>
    /// Strips the wrappers the model still occasionally adds despite the system
    /// prompt, and rejects whitespace-only replies — those would render as an
    /// invisible suggestion the user can "accept" to no effect.
    /// </summary>
    private static string? Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;

        var result = StripCodeFence(text!);
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private static string StripCodeFence(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal)) return text;

        var firstNewline = trimmed.IndexOf('\n');
        if (firstNewline < 0) return "";

        var body = trimmed.Substring(firstNewline + 1);
        var closing = body.LastIndexOf("```", StringComparison.Ordinal);
        return closing >= 0 ? body.Substring(0, closing).TrimEnd('\n') : body;
    }

    private static string EscapeArgument(string value) =>
        "\"" + value.Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ") + "\"";

    private static string SafeFileName(string path)
    {
        if (string.IsNullOrEmpty(path)) return "untitled";
        try { return Path.GetFileName(path); }
        catch { return "untitled"; }
    }

    private void StopProcess()
    {
        var process = _process;
        _process = null;
        _stdin = null;
        _stdout = null;
        _turnsOnCurrentProcess = 0;

        // The orphaned results belonged to that process; they can never arrive
        // now, and a stale count would make every later request drain-and-fail.
        _resultsToDiscard = 0;

        if (process is null) return;

        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch { /* already gone */ }
        finally
        {
            try { process.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopProcess();
        _requestGate.Dispose();
    }
}
