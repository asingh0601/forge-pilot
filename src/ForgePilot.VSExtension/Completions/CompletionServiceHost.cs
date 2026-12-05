using System;
using System.Threading;
using System.Threading.Tasks;
using ForgePilot.Services.Completions;
using ForgePilot.VSExtension.Options;

namespace ForgePilot.VSExtension.Completions;

/// <summary>
/// Owns the one completion stack for the IDE session.
///
/// There are two entry points into completions and they must share state: the
/// MEF proposal source (ghost text, driven by the editor) and
/// <c>RequestCompletionCommand</c> (the keybinding). A per-entry-point service
/// would mean two warm CLI processes and two caches, so the same context typed
/// in the editor and then asked for explicitly would pay twice.
///
/// Built lazily rather than at package load: a user who never turns
/// completions on should never see a second <c>claude</c> process start.
/// </summary>
internal static class CompletionServiceHost
{
    private static readonly object Gate = new();
    private static CachingCompletionService? _service;
    private static ClaudeCliCompletionProvider? _provider;
    private static Task? _warmUp;

    /// <summary>
    /// The shared service, created on first use. Null only if construction
    /// throws, which is treated as "completions unavailable" rather than
    /// propagated — a throw out of the MEF provider disables inline
    /// completions for the whole session.
    /// </summary>
    internal static CachingCompletionService? GetOrCreate()
    {
        lock (Gate)
        {
            if (_service is not null) return _service;

            try
            {
                _provider = new ClaudeCliCompletionProvider(
                    ForgePilotOptionsPage.ReadCliOptionsForCompletions(),
                    ForgePilotOptionsPage.ReadCompletionOptions(),
                    // Without a logger every diagnostic the provider writes goes
                    // to NullLogger, which is how a path that was timing out on
                    // every cold request left no trace in the log at all. The
                    // provider's own warnings are the only window into it.
                    CompletionLogger.Create());

                _service = new CachingCompletionService(_provider);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"ForgePilot: completion service unavailable: {ex}");
                return null;
            }

            return _service;
        }
    }

    /// <summary>
    /// Starts the warm-up without waiting for it.
    ///
    /// <para>Called when completions are switched on, and again after the
    /// provider recycles its process, so the fixed session set-up cost never
    /// lands on a request the user is waiting for. Deliberately fire-and-forget:
    /// a warm-up that fails or is slow must not block the UI thread or the menu
    /// click that triggered it.</para>
    /// </summary>
    internal static void WarmUpInBackground()
    {
        CachingCompletionService? service;

        lock (Gate)
        {
            if (!ForgePilotOptionsPage.ReadCompletionOptions().WarmUpOnEnable) return;

            // One at a time. Without this, toggling the setting twice would
            // start two CLI processes racing for the same request gate.
            if (_warmUp is { IsCompleted: false }) return;

            service = GetOrCreate();
            if (service is null) return;

            _warmUp = Task.Run(async () =>
            {
                try
                {
                    await service.WarmUpAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Nothing is waiting on this.
                    System.Diagnostics.Debug.WriteLine($"ForgePilot: warm-up failed: {ex}");
                }
            });
        }
    }

    /// <summary>
    /// Re-warms if the provider recycled its process since the last request,
    /// so the turn after a recycle is not the one that pays for a cold start.
    /// </summary>
    internal static void WarmUpIfRecycled()
    {
        lock (Gate)
        {
            if (_provider is null || !_provider.NeedsWarmUp) return;
        }

        WarmUpInBackground();
    }

    /// <summary>Session totals, surfaced for cost visibility.</summary>
    internal static (int Requests, int CacheHits) GetUsage()
    {
        lock (Gate)
        {
            return _service is null ? (0, 0) : (_service.RequestCount, _service.CacheHitCount);
        }
    }
}
