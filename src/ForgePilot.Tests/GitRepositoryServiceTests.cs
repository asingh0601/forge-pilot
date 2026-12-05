using ForgePilot.Services.Git;
using Xunit;

namespace ForgePilot.Tests;

/// <summary>
/// The repo bar's parsers. Everything here is a string transformation over
/// git's output, which is the part that can be wrong without anybody noticing:
/// a bad parse shows a plausible number rather than throwing.
/// </summary>
public class GitRepositoryServiceTests
{
    // ── git diff --shortstat ───────────────────────────────────────────────

    [Fact]
    public void ApplyShortStat_ReadsAllThreeCounts()
    {
        var info = new GitRepositoryInfo();
        GitRepositoryService.ApplyShortStat(info, " 7 files changed, 128 insertions(+), 14 deletions(-)");

        Assert.Equal(7, info.FilesChanged);
        Assert.Equal(128, info.Insertions);
        Assert.Equal(14, info.Deletions);
    }

    [Fact]
    public void ApplyShortStat_HandlesMissingDeletionsClause()
    {
        // git omits a clause entirely when its count is zero, so the three
        // numbers cannot be read positionally.
        var info = new GitRepositoryInfo();
        GitRepositoryService.ApplyShortStat(info, " 1 file changed, 3 insertions(+)");

        Assert.Equal(1, info.FilesChanged);
        Assert.Equal(3, info.Insertions);
        Assert.Equal(0, info.Deletions);
    }

    [Fact]
    public void ApplyShortStat_HandlesMissingInsertionsClause()
    {
        var info = new GitRepositoryInfo();
        GitRepositoryService.ApplyShortStat(info, " 2 files changed, 9 deletions(-)");

        Assert.Equal(2, info.FilesChanged);
        Assert.Equal(0, info.Insertions);
        Assert.Equal(9, info.Deletions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ApplyShortStat_LeavesCountsAtZeroForAnEmptyDiff(string? shortStat)
    {
        var info = new GitRepositoryInfo();
        GitRepositoryService.ApplyShortStat(info, shortStat);

        Assert.Equal(0, info.FilesChanged);
        Assert.Equal(0, info.Insertions);
        Assert.Equal(0, info.Deletions);
    }

    // ── Diff summary ───────────────────────────────────────────────────────

    [Fact]
    public void DiffSummary_SaysNoChangesForACleanTree()
    {
        var info = new GitRepositoryInfo { IsRepository = true };
        Assert.Equal("no changes", info.DiffSummary);
        Assert.True(info.IsClean);
    }

    [Fact]
    public void DiffSummary_CountsUntrackedFilesEvenWithAnEmptyDiff()
    {
        // "no changes" next to five new files is a lie: untracked files
        // contribute no line counts, so they are reported separately.
        var info = new GitRepositoryInfo { IsRepository = true, Untracked = 5 };

        Assert.Equal("5 untracked", info.DiffSummary);
        Assert.False(info.IsClean);
    }

    [Fact]
    public void DiffSummary_SingularisesOneFile()
    {
        var info = new GitRepositoryInfo
        {
            IsRepository = true,
            FilesChanged = 1,
            Insertions = 2,
            Deletions = 0,
        };

        Assert.Equal("1 file changed  +2 −0", info.DiffSummary);
    }

    [Fact]
    public void DiffSummary_IsEmptyOutsideARepository()
        => Assert.Equal("", new GitRepositoryInfo { IsRepository = false }.DiffSummary);

    // ── origin/HEAD ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("origin/main", "main")]
    [InlineData("origin/release/2.1", "release/2.1")]
    [InlineData("main", "main")]
    public void ParseDefaultBranch_StripsTheRemoteName(string input, string expected)
        => Assert.Equal(expected, GitRepositoryService.ParseDefaultBranch(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ParseDefaultBranch_ReturnsNullWhenTheRefIsAbsent(string? input)
        => Assert.Null(GitRepositoryService.ParseDefaultBranch(input));

    // ── Remote parsing ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("git@github.com:owner/repo.git", "github.com", "owner/repo")]
    [InlineData("https://github.com/owner/repo.git", "github.com", "owner/repo")]
    [InlineData("https://github.com/owner/repo", "github.com", "owner/repo")]
    [InlineData("ssh://git@github.com/owner/repo.git", "github.com", "owner/repo")]
    [InlineData("https://gitlab.com/group/sub/repo.git", "gitlab.com", "group/sub/repo")]
    public void ParseRemote_SplitsHostFromPath(string remote, string host, string path)
    {
        var parsed = GitRepositoryService.ParseRemote(remote);

        Assert.NotNull(parsed);
        Assert.Equal(host, parsed!.Value.Host);
        Assert.Equal(path, parsed.Value.Path);
    }

    [Fact]
    public void ParseRemote_StripsEmbeddedCredentials()
    {
        // A token baked into a remote must never reach a browser URL — or a
        // log line, or a tooltip.
        var parsed = GitRepositoryService.ParseRemote("https://user:ghp_secret@github.com/owner/repo.git");

        Assert.NotNull(parsed);
        Assert.Equal("github.com", parsed!.Value.Host);
        Assert.DoesNotContain("ghp_secret", parsed.Value.Host + parsed.Value.Path);
    }

    // ── Pull request URLs ──────────────────────────────────────────────────

    [Fact]
    public void BuildPullRequestUrl_UsesTheCompareFormWhenTheBaseIsKnown()
    {
        var (url, reason) = GitRepositoryService.BuildPullRequestUrl(
            "git@github.com:owner/repo.git", "feature/x", "main");

        Assert.Null(reason);
        Assert.Equal("https://github.com/owner/repo/compare/main...feature%2Fx?expand=1", url);
    }

    [Fact]
    public void BuildPullRequestUrl_FallsBackToPullNewWithoutABase()
    {
        var (url, reason) = GitRepositoryService.BuildPullRequestUrl(
            "https://github.com/owner/repo.git", "feature/x", null);

        Assert.Null(reason);
        Assert.Equal("https://github.com/owner/repo/pull/new/feature%2Fx", url);
    }

    [Fact]
    public void BuildPullRequestUrl_RefusesWhenAlreadyOnTheDefaultBranch()
    {
        // The bar would otherwise offer to open a pull request from main into
        // main, which is the state most repositories sit in most of the time.
        var (url, reason) = GitRepositoryService.BuildPullRequestUrl(
            "git@github.com:owner/repo.git", "main", "main");

        Assert.Null(url);
        Assert.Contains("default branch", reason);
    }

    [Fact]
    public void BuildPullRequestUrl_RefusesOnADetachedHead()
    {
        var (url, reason) = GitRepositoryService.BuildPullRequestUrl(
            "git@github.com:owner/repo.git", null, "main");

        Assert.Null(url);
        Assert.Contains("detached", reason);
    }

    [Fact]
    public void BuildPullRequestUrl_RefusesWithoutARemote()
    {
        var (url, reason) = GitRepositoryService.BuildPullRequestUrl(null, "feature/x", "main");

        Assert.Null(url);
        Assert.Contains("origin", reason);
    }

    [Fact]
    public void BuildPullRequestUrl_HandlesGitLab()
    {
        var (url, _) = GitRepositoryService.BuildPullRequestUrl(
            "git@gitlab.com:group/repo.git", "feature/x", "main");

        Assert.StartsWith("https://gitlab.com/group/repo/-/merge_requests/new", url);
        Assert.Contains("feature%2Fx", url);
    }

    [Fact]
    public void BuildPullRequestUrl_HandlesAzureDevOps()
    {
        var (url, _) = GitRepositoryService.BuildPullRequestUrl(
            "https://dev.azure.com/org/project/_git/repo", "feature/x", "main");

        Assert.Contains("pullrequestcreate?sourceRef=feature%2Fx", url);
    }

    [Fact]
    public void BuildPullRequestUrl_SaysSoForAnUnknownHost()
    {
        // A guessed URL that 404s is worse than a disabled button that
        // explains itself.
        var (url, reason) = GitRepositoryService.BuildPullRequestUrl(
            "git@git.example.internal:team/repo.git", "feature/x", "main");

        Assert.Null(url);
        Assert.Contains("git.example.internal", reason);
    }

    // ── Host wording ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("git@gitlab.com:group/repo.git", true)]
    [InlineData("https://gitlab.example.com/group/repo.git", true)]
    [InlineData("git@github.com:owner/repo.git", false)]
    [InlineData("https://dev.azure.com/org/project/_git/repo", false)]
    [InlineData(null, false)]
    public void IsMergeRequestHost_FollowsTheHost(string? remote, bool expected)
        => Assert.Equal(expected, GitRepositoryService.IsMergeRequestHost(remote));

    [Fact]
    public void PullRequestNoun_UsesTheHostsOwnWord()
    {
        // A button reading "pull request" that opens a page headed "New merge
        // request" is a small lie told to every GitLab user every time.
        Assert.Equal("merge request",
            new GitRepositoryInfo { UsesMergeRequestWording = true }.PullRequestNoun);
        Assert.Equal("pull request",
            new GitRepositoryInfo { UsesMergeRequestWording = false }.PullRequestNoun);
    }

    // ── Untracked file counting ────────────────────────────────────────────

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("\n", 0)]
    [InlineData("a.txt", 1)]
    [InlineData("a.txt\nb.txt\n", 2)]
    [InlineData("a.txt\r\nb.txt\r\nc.txt", 3)]
    public void CountLines_CountsNonEmptyLines(string? input, int expected)
        => Assert.Equal(expected, GitRepositoryService.CountLines(input));
}
