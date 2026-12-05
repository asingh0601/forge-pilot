using System.Threading;
using System.Threading.Tasks;

namespace ForgePilot.Services.Completions;

/// <summary>
/// Produces a single inline completion for the code at a caret.
///
/// Deliberately separate from <c>IChatService</c>: the chat drives the Claude
/// Code CLI as an agent loop with tools, permissions and a conversation that
/// belongs to the user. A completion must not appear in that transcript, must
/// not raise permission banners, and must not queue behind a long agent turn.
/// </summary>
public interface ICompletionProvider
{
    /// <summary>True when the provider is configured enough to be called at all.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Returns the text to insert at the caret, together with why the request
    /// ended the way it did. Implementations must honour cancellation promptly.
    /// </summary>
    Task<CompletionResult> CompleteAsync(CompletionContext context, CancellationToken cancellationToken);

    /// <summary>
    /// Pays whatever fixed start-up cost the provider has, off the path of a
    /// request the user is waiting on.
    ///
    /// <para>Measured against Claude Code CLI 2.1.220 on this machine: the
    /// first turn of a fresh process costs 14.2s, a second turn on the same
    /// process 3.3s. The gap is session set-up, and it is not reachable by
    /// merely spawning the process — the CLI emits nothing at all until input
    /// arrives (no init event inside 25s of silence), so the only way to pay
    /// set-up early is to send a turn. A trivial priming turn costs 3.9s and
    /// returns an empty string, after which a real completion lands in
    /// 3.6–5.9s.</para>
    ///
    /// <para>Never throws and never blocks on a result the caller needs: a
    /// warm-up that fails just leaves the next real request cold.</para>
    /// </summary>
    Task WarmUpAsync(CancellationToken cancellationToken);
}
