using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ForgePilot.Services.Completions;

/// <summary>
/// Wraps a provider with the two things that decide whether inline completion
/// is affordable: an LRU cache, and suppression of requests the user has
/// already answered by typing.
///
/// Both exist for the same reason. Every request costs money and latency, and
/// a naive implementation issues one per keystroke pause — including for
/// context it has already seen a moment ago, and for text the user is simply
/// typing along with an existing suggestion.
/// </summary>
public sealed class CachingCompletionService
{
    private readonly ICompletionProvider _inner;
    private readonly int _capacity;

    private readonly object _gate = new();
    private readonly Dictionary<string, CompletionResult> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _recency = new();

    /// <summary>Requests actually sent to the provider this session.</summary>
    public int RequestCount { get; private set; }

    /// <summary>Requests answered from cache.</summary>
    public int CacheHitCount { get; private set; }

    public CachingCompletionService(ICompletionProvider inner, int capacity = 256)
    {
        _inner = inner;
        _capacity = Math.Max(16, capacity);
    }

    public bool IsConfigured => _inner.IsConfigured;

    public async Task<CompletionResult> CompleteAsync(
        CompletionContext context, CancellationToken cancellationToken)
    {
        var key = context.CacheKey;

        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached))
            {
                Touch(key);
                CacheHitCount++;
                return cached;
            }
        }

        var result = await _inner.CompleteAsync(context, cancellationToken).ConfigureAwait(false);

        // The caller gave up while the request was in flight - the user kept
        // typing. Report that rather than a suggestion they have already typed
        // past, and remember nothing.
        if (cancellationToken.IsCancellationRequested)
        {
            lock (_gate) { RequestCount++; }
            return CompletionResult.Cancelled();
        }

        // Only outcomes that describe the caret are remembered.
        //
        // This used to store whatever came back, guarded by a check on the
        // caller's token alone. That check cannot see the provider's own
        // request timeout, which is a linked source the provider catches
        // internally before returning an ordinary null - so a timed-out
        // request was cached as "nothing to suggest here", and every later
        // request at that caret returned empty instantly from cache. A slow
        // completion became a permanently empty one.
        //
        // A decline is still cached: the model looked and had nothing to add,
        // and it will say the same next time.
        if (!result.IsCacheable)
        {
            lock (_gate) { RequestCount++; }
            return result;
        }

        lock (_gate)
        {
            RequestCount++;
            Store(key, result);
        }

        return result;
    }

    /// <summary>
    /// Pays the provider's start-up cost in the background. Safe to call more
    /// than once; the provider decides whether anything is needed.
    /// </summary>
    public Task WarmUpAsync(CancellationToken cancellationToken) =>
        _inner.WarmUpAsync(cancellationToken);

    /// <summary>Forgets one context, so the next request at it asks again.</summary>
    public void Invalidate(CompletionContext context)
    {
        lock (_gate)
        {
            var key = context.CacheKey;
            if (_cache.Remove(key))
            {
                var node = _recency.Find(key);
                if (node is not null) _recency.Remove(node);
            }
        }
    }

    /// <summary>
    /// True when <paramref name="typed"/> is the user typing along with a
    /// suggestion already on screen. The caller skips the request entirely and
    /// keeps showing the remainder.
    /// </summary>
    public static bool IsTypingAlong(string activeSuggestion, string typed) =>
        !string.IsNullOrEmpty(activeSuggestion) &&
        !string.IsNullOrEmpty(typed) &&
        activeSuggestion.StartsWith(typed, StringComparison.Ordinal);

    private void Store(string key, CompletionResult value)
    {
        if (_cache.ContainsKey(key))
        {
            _cache[key] = value;
            Touch(key);
            return;
        }

        if (_cache.Count >= _capacity)
        {
            var oldest = _recency.Last;
            if (oldest is not null)
            {
                _recency.RemoveLast();
                _cache.Remove(oldest.Value);
            }
        }

        _cache[key] = value;
        _recency.AddFirst(key);
    }

    private void Touch(string key)
    {
        var node = _recency.Find(key);
        if (node is null) return;
        _recency.Remove(node);
        _recency.AddFirst(node);
    }
}
