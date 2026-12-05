using System;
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
                var provider = new ClaudeCliCompletionProvider(
                    ForgePilotOptionsPage.ReadCliOptionsForCompletions(),
                    ForgePilotOptionsPage.ReadCompletionOptions());
                _service = new CachingCompletionService(provider);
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

    /// <summary>Session totals, surfaced for cost visibility.</summary>
    internal static (int Requests, int CacheHits) GetUsage()
    {
        lock (Gate)
        {
            return _service is null ? (0, 0) : (_service.RequestCount, _service.CacheHitCount);
        }
    }
}
