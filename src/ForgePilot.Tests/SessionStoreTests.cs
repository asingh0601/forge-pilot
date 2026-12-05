using System.IO;
using System.Threading.Tasks;
using ForgePilot.Services.Models;
using ForgePilot.Services.Services;
using Xunit;

namespace ForgePilot.Tests;

/// <summary>
/// Transcript search, over a real store in a temp directory.
///
/// Not mocked: the thing being tested is how sessions are laid out on disk and
/// how they are read back, and a fake store would test the fake. The directory
/// is deleted afterwards.
/// </summary>
public class SessionStoreSearchTests : IDisposable
{
    private readonly string _root;
    private readonly JsonSessionStore _store;
    private readonly string _workspace;

    public SessionStoreSearchTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ForgePilot.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        _store = new JsonSessionStore(_root);
        _workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private async Task<int> SeedAsync(string title, params PersistedMessage[] messages)
    {
        await _store.EnsureWorkspaceAsync(_workspace);
        var entry = await _store.CreateSessionAsync(_workspace, title);
        await _store.SaveMessagesAsync(_workspace, entry.Id, messages);
        return entry.Id;
    }

    private static PersistedMessage Message(string content, string type = "Assistant")
        => new() { ItemType = type, Content = content, CreatedUtc = DateTime.UtcNow };

    [Fact]
    public async Task FindsASessionByWhatWasSaidInIt()
    {
        // The reason content search exists: titles are generated from the first
        // message, so searching titles finds a session only if you remember how
        // it opened.
        var id = await SeedAsync("Chat 1", Message("The dispatcher binds to liveness, not the channel."));
        await SeedAsync("Chat 2", Message("Something else entirely."));

        var matches = await _store.SearchTranscriptsAsync(_workspace, "dispatcher");

        Assert.Single(matches);
        Assert.Equal(id, matches.First().SessionId);
    }

    [Fact]
    public async Task MatchingIsCaseInsensitive()
    {
        await SeedAsync("Chat 1", Message("RenderTargetBitmap renders off-screen."));

        var matches = await _store.SearchTranscriptsAsync(_workspace, "rendertargetbitmap");

        Assert.Single(matches);
    }

    [Fact]
    public async Task DoesNotMatchFieldNamesInTheStoredJson()
    {
        // Searching the raw file would match "Content", "ItemType" and
        // "StatusText" and return every session for almost any query.
        await SeedAsync("Chat 1", Message("nothing relevant here"));

        Assert.Empty(await _store.SearchTranscriptsAsync(_workspace, "ItemType"));
        Assert.Empty(await _store.SearchTranscriptsAsync(_workspace, "StatusText"));
    }

    [Fact]
    public async Task SearchesToolArgumentsAndCollapsedBodies()
    {
        await SeedAsync("Chat 1", new PersistedMessage
        {
            ItemType = "ToolStep",
            Content = "",
            ToolName = "Grep",
            ToolArgs = "EnsureDispatcherStarted in src",
            Body = "3 matches in ClaudeCliChatService.cs",
        });

        Assert.Single(await _store.SearchTranscriptsAsync(_workspace, "EnsureDispatcherStarted"));
        Assert.Single(await _store.SearchTranscriptsAsync(_workspace, "ClaudeCliChatService"));
    }

    [Fact]
    public async Task ReturnsASnippetShowingWhyTheSessionMatched()
    {
        // Without it, the list shows a session whose title has nothing to do
        // with the query and you have to open it to find out why.
        await SeedAsync("Chat 1",
            Message("This message opens with more than forty characters of preamble " +
                    "before the word dispatcher appears, and it carries on well past it too."));

        var match = (await _store.SearchTranscriptsAsync(_workspace, "dispatcher")).Single();

        Assert.Contains("dispatcher", match.Snippet);
        Assert.StartsWith("…", match.Snippet);
    }

    [Fact]
    public async Task AnEmptyQueryMatchesNothing()
    {
        await SeedAsync("Chat 1", Message("anything"));

        Assert.Empty(await _store.SearchTranscriptsAsync(_workspace, ""));
        Assert.Empty(await _store.SearchTranscriptsAsync(_workspace, "   "));
    }

    [Fact]
    public async Task AWorkspaceWithNoSessionsIsNotAnError()
    {
        var empty = Path.Combine(_root, "never-used");
        Directory.CreateDirectory(empty);

        Assert.Empty(await _store.SearchTranscriptsAsync(empty, "anything"));
    }

    // ── Snippets ───────────────────────────────────────────────────────────

    [Fact]
    public void ExtractSnippet_CollapsesWhitespaceToOneLine()
    {
        // Transcript text is markdown; a match inside a fenced block would
        // otherwise drag newlines and indentation into a list entry.
        var text = "before\n\n    indented   match   here\n\nafter";
        var snippet = JsonSessionStore.ExtractSnippet(text, text.IndexOf("match"), 5);

        Assert.DoesNotContain("\n", snippet);
        Assert.DoesNotContain("   ", snippet);
        Assert.Contains("match", snippet);
    }

    [Fact]
    public void ExtractSnippet_MarksBothTruncatedEnds()
    {
        var text = new string('a', 200) + "needle" + new string('b', 200);
        var snippet = JsonSessionStore.ExtractSnippet(text, 200, 6);

        Assert.StartsWith("…", snippet);
        Assert.EndsWith("…", snippet);
        Assert.Contains("needle", snippet);
    }

    [Fact]
    public void ExtractSnippet_DoesNotMarkEndsItDidNotTruncate()
    {
        // Off-by-one at the ends of a string is exactly what this gets wrong.
        var text = "needle and nothing much after it";
        var snippet = JsonSessionStore.ExtractSnippet(text, 0, 6);

        Assert.Equal(text, snippet);
    }
}

public class SessionEntryTests
{
    [Fact]
    public void UsageFieldsAreNullOnAnEntryWrittenBeforeTheyExisted()
    {
        // The index is JSON on disk; an older file simply has no such keys.
        // Everything that reads them has to cope with null, so the default
        // must be null rather than zero — zero would be displayed as a figure.
        var entry = new SessionEntry();

        Assert.Null(entry.TotalCostUsd);
        Assert.Null(entry.ContextTokens);
        Assert.Null(entry.TurnCount);
    }
}

public class SessionUsageTests
{
    [Fact]
    public void HasDataIsFalseUntilATurnCompletes()
        => Assert.False(new SessionUsage().HasData);

    [Fact]
    public void MarkdownSaysWhatTheCostActuallyIs()
    {
        // People read a running dollar amount beside a composer as money
        // leaving their account, which on a subscription it is not.
        var markdown = new SessionUsage { Turns = 2, TotalCostUsd = 0.5m }.ToMarkdown();

        Assert.Contains("subscription", markdown);
        Assert.Contains("$0.5000", markdown);
    }

    [Fact]
    public void MarkdownSaysWhenTheCliReportedNoCost()
    {
        var markdown = new SessionUsage { Turns = 1 }.ToMarkdown();

        Assert.Contains("no cost", markdown);
        Assert.DoesNotContain("$", markdown);
    }
}
