using System.Threading;
using System.Threading.Tasks;
using ForgePilot.Services.Completions;
using Xunit;

namespace ForgePilot.Tests;

public class CompletionContextTests
{
    [Fact]
    public void FromDocument_SplitsAtTheCaret()
    {
        var context = CompletionContext.FromDocument("abcdef", 3, "C:/x.cs", "CSharp");

        Assert.Equal("abc", context.Prefix);
        Assert.Equal("def", context.Suffix);
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(999)]
    public void FromDocument_ClampsACaretOutsideTheDocument(int caret)
    {
        // An offset past the end arrives for real: the caller captures the
        // caret and the snapshot separately, and the buffer can grow between.
        var context = CompletionContext.FromDocument("abc", caret, "C:/x.cs", "CSharp");

        Assert.Equal("abc", context.Prefix + context.Suffix);
    }

    [Fact]
    public void FromDocument_KeepsTheLinesNearestTheCaret()
    {
        var document = string.Join("\n", Enumerable.Range(1, 200).Select(i => "line" + i));
        var caret = document.Length;

        var context = CompletionContext.FromDocument(document, caret, "C:/x.cs", "CSharp");
        var lines = context.Prefix.Split('\n');

        Assert.Equal(CompletionContext.MaxLinesBefore, lines.Length);

        // The lines kept are the ones next to the caret, not the first ones in
        // the file — trimming from the wrong end sends the model the top of a
        // file it was not asked about.
        // Indexed from the end the long way round: this project has no
        // PolySharp reference, so `lines[^1]` does not compile on net472.
        Assert.Equal("line200", lines[lines.Length - 1]);
    }

    [Fact]
    public void FromDocument_AppliesTheCharacterCapToOneEnormousLine()
    {
        // One minified line can blow past the character budget while staying
        // well inside the line budget.
        var document = new string('x', CompletionContext.MaxChars * 2);

        var context = CompletionContext.FromDocument(document, document.Length, "C:/x.js", "JavaScript");

        Assert.Equal(CompletionContext.MaxChars, context.Prefix.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\n  \t")]
    public void IsTriviallyEmpty_IsTrueForWhitespaceOnlyPrefixes(string prefix)
        => Assert.True(new CompletionContext(prefix, "", "", "").IsTriviallyEmpty);

    [Fact]
    public void IsTriviallyEmpty_IsFalseOnceThereIsCode()
        => Assert.False(new CompletionContext("var x =", "", "", "").IsTriviallyEmpty);

    [Fact]
    public void CacheKey_IgnoresTheFilePath()
    {
        // The same surroundings in a renamed file should still hit. Including
        // the path would miss on every rename and on every copy of a file.
        var a = new CompletionContext("pre", "post", "C:/one.cs", "CSharp");
        var b = new CompletionContext("pre", "post", "C:/two.cs", "CSharp");

        Assert.Equal(a.CacheKey, b.CacheKey);
    }

    [Fact]
    public void CacheKey_SeparatesPrefixFromSuffix()
    {
        // Without a separator, ("ab","c") and ("a","bc") hash identically and
        // one context serves the other's suggestion.
        var a = new CompletionContext("ab", "c", "", "");
        var b = new CompletionContext("a", "bc", "", "");

        Assert.NotEqual(a.CacheKey, b.CacheKey);
    }
}

public class CachingCompletionServiceTests
{
    private sealed class StubProvider : ICompletionProvider
    {
        private readonly CompletionResult _result;
        private readonly Action? _onCall;

        public int Calls { get; private set; }
        public int WarmUps { get; private set; }

        public StubProvider(string? result, Action? onCall = null)
            : this(result is null ? CompletionResult.Declined() : CompletionResult.Suggested(result),
                   onCall)
        {
        }

        public StubProvider(CompletionResult result, Action? onCall = null)
        {
            _result = result;
            _onCall = onCall;
        }

        public bool IsConfigured => true;

        public Task<CompletionResult> CompleteAsync(
            CompletionContext context, CancellationToken cancellationToken)
        {
            Calls++;
            _onCall?.Invoke();
            return Task.FromResult(_result);
        }

        public Task WarmUpAsync(CancellationToken cancellationToken)
        {
            WarmUps++;
            return Task.CompletedTask;
        }
    }

    private static CompletionContext Context(string prefix = "pre", string suffix = "post")
        => new(prefix, suffix, "C:/x.cs", "CSharp");

    [Fact]
    public async Task SecondIdenticalRequestIsServedFromTheCache()
    {
        var provider = new StubProvider("Console.WriteLine();");
        var service = new CachingCompletionService(provider);

        var first = await service.CompleteAsync(Context(), CancellationToken.None);
        var second = await service.CompleteAsync(Context(), CancellationToken.None);

        Assert.Equal(first.Text, second.Text);
        Assert.Equal(first.Status, second.Status);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(1, service.CacheHitCount);
        Assert.Equal(1, service.RequestCount);
    }

    [Fact]
    public async Task DifferentContextsAreNotConflated()
    {
        var provider = new StubProvider("x");
        var service = new CachingCompletionService(provider);

        await service.CompleteAsync(Context("one"), CancellationToken.None);
        await service.CompleteAsync(Context("two"), CancellationToken.None);

        Assert.Equal(2, provider.Calls);
        Assert.Equal(0, service.CacheHitCount);
    }

    [Fact]
    public async Task ACancelledRequestIsNotCached()
    {
        // The user simply kept typing. Caching the null would suppress a real
        // suggestion for that context for the rest of the session.
        using var cts = new CancellationTokenSource();
        var provider = new StubProvider("suggestion", onCall: () => cts.Cancel());
        var service = new CachingCompletionService(provider);

        var cancelled = await service.CompleteAsync(Context(), cts.Token);
        Assert.Equal(CompletionStatus.Cancelled, cancelled.Status);

        var afterwards = await service.CompleteAsync(Context(), CancellationToken.None);

        Assert.Equal("suggestion", afterwards.Text);
        Assert.Equal(0, service.CacheHitCount);
    }

    [Fact]
    public async Task ATimedOutRequestIsNotCached()
    {
        // The defect this exists for: a timeout used to be stored as "nothing
        // to suggest here". Every later request at that caret then returned
        // empty instantly from cache, so one slow completion made that caret
        // permanently dead - and the status bar called it "no suggestion".
        var provider = new StubProvider(CompletionResult.TimedOut());
        var service = new CachingCompletionService(provider);

        var first = await service.CompleteAsync(Context(), CancellationToken.None);
        var second = await service.CompleteAsync(Context(), CancellationToken.None);

        Assert.Equal(CompletionStatus.TimedOut, first.Status);
        Assert.Equal(CompletionStatus.TimedOut, second.Status);
        Assert.Equal(2, provider.Calls);
        Assert.Equal(0, service.CacheHitCount);
    }

    [Fact]
    public async Task AFailedRequestIsNotCached()
    {
        // A CLI that exited says nothing about the caret.
        var provider = new StubProvider(CompletionResult.Failed());
        var service = new CachingCompletionService(provider);

        await service.CompleteAsync(Context(), CancellationToken.None);
        await service.CompleteAsync(Context(), CancellationToken.None);

        Assert.Equal(2, provider.Calls);
        Assert.Equal(0, service.CacheHitCount);
    }

    [Fact]
    public async Task ADeclineIsCachedButAFailureIsNot()
    {
        // The whole point of separating the two statuses.
        Assert.True(CompletionResult.Declined().IsCacheable);
        Assert.True(CompletionResult.Suggested("x").IsCacheable);
        Assert.False(CompletionResult.TimedOut().IsCacheable);
        Assert.False(CompletionResult.Failed().IsCacheable);
        Assert.False(CompletionResult.Busy().IsCacheable);
        Assert.False(CompletionResult.Cancelled().IsCacheable);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task WarmUpReachesTheProvider()
    {
        var provider = new StubProvider("x");
        var service = new CachingCompletionService(provider);

        await service.WarmUpAsync(CancellationToken.None);

        Assert.Equal(1, provider.WarmUps);
    }

    [Fact]
    public async Task InvalidateMakesTheNextRequestAskAgain()
    {
        var provider = new StubProvider("x");
        var service = new CachingCompletionService(provider);

        await service.CompleteAsync(Context(), CancellationToken.None);
        service.Invalidate(Context());
        await service.CompleteAsync(Context(), CancellationToken.None);

        Assert.Equal(2, provider.Calls);
        Assert.Equal(0, service.CacheHitCount);
    }

    [Fact]
    public void AnEmptySuggestionIsNeverReportedAsText()
    {
        // Suggested("") would render as an invisible proposal the user can
        // "accept" to no effect.
        Assert.False(CompletionResult.Suggested("").HasText);
        Assert.False(CompletionResult.Declined().HasText);
        Assert.True(CompletionResult.Suggested("x").HasText);
        Assert.Null(CompletionResult.Declined().TextOrNull);
    }

    [Fact]
    public async Task ADeclinedAnswerIsCached()
    {
        // "Nothing to suggest here" is an answer about this caret, and asking
        // again costs several seconds of CLI time to be told the same thing.
        var provider = new StubProvider(null);
        var service = new CachingCompletionService(provider);

        await service.CompleteAsync(Context(), CancellationToken.None);
        await service.CompleteAsync(Context(), CancellationToken.None);

        Assert.Equal(1, provider.Calls);
        Assert.Equal(1, service.CacheHitCount);
    }

    [Fact]
    public async Task CapacityHasAFloor()
    {
        // The constructor clamps to 16. A cache of two entries evicts the
        // answer you are about to ask for again, and each miss is seconds of
        // CLI time — so a tiny capacity is worse than none.
        var provider = new StubProvider("x");
        var service = new CachingCompletionService(provider, capacity: 2);

        for (var i = 0; i < 16; i++)
            await service.CompleteAsync(Context("k" + i), CancellationToken.None);

        // Nothing was evicted: all sixteen still answer from cache.
        var callsBefore = provider.Calls;
        for (var i = 0; i < 16; i++)
            await service.CompleteAsync(Context("k" + i), CancellationToken.None);

        Assert.Equal(callsBefore, provider.Calls);
    }

    [Fact]
    public async Task TheLeastRecentlyUsedEntryIsEvictedFirst()
    {
        var provider = new StubProvider("x");
        var service = new CachingCompletionService(provider, capacity: 16);

        for (var i = 0; i < 16; i++)
            await service.CompleteAsync(Context("k" + i), CancellationToken.None);

        // Touch k0 so k1 becomes the least recently used.
        await service.CompleteAsync(Context("k0"), CancellationToken.None);

        // One more entry pushes the cache over capacity.
        await service.CompleteAsync(Context("k16"), CancellationToken.None);

        var hitsBefore = service.CacheHitCount;
        await service.CompleteAsync(Context("k0"), CancellationToken.None);
        Assert.Equal(hitsBefore + 1, service.CacheHitCount);

        // k1 was the one evicted, so it has to be fetched again.
        var callsBefore = provider.Calls;
        await service.CompleteAsync(Context("k1"), CancellationToken.None);
        Assert.Equal(callsBefore + 1, provider.Calls);
    }

    [Theory]
    [InlineData("Console.WriteLine();", "Cons", true)]
    [InlineData("Console.WriteLine();", "Console.WriteLine();", true)]
    [InlineData("Console.WriteLine();", "Conx", false)]
    [InlineData("", "Cons", false)]
    [InlineData("Console", "", false)]
    public void IsTypingAlong_MatchesOnlyAPrefixOfTheLiveSuggestion(
        string suggestion, string typed, bool expected)
        => Assert.Equal(expected, CachingCompletionService.IsTypingAlong(suggestion, typed));

    [Fact]
    public void IsTypingAlong_IsCaseSensitive()
        => Assert.False(CachingCompletionService.IsTypingAlong("Console", "cons"));
}
