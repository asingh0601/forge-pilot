using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ForgePilot.Services.Git;

/// <summary>
/// Reads branch and diff state for a working directory by shelling out to
/// <c>git</c>.
///
/// <para><b>Why git and not a library.</b> LibGit2Sharp would add a native
/// dependency per architecture to a VSIX that currently ships pure managed
/// code, to answer three questions a one-line command already answers. Anyone
/// using this extension has git on PATH — the alternative is that none of this
/// applies to them, which the bar handles by not appearing.</para>
///
/// <para><b>Why no <c>gh</c>.</b> "Create PR" could shell out to
/// <c>gh pr create --web</c>, but that command's own behaviour is to open a
/// browser at a compare URL — so the only thing <c>gh</c> contributes is
/// working out the base branch and the fork relationship, and
/// <c>git symbolic-ref refs/remotes/origin/HEAD</c> already gives us the base
/// locally. Taking the dependency would mean <c>gh</c> must be installed,
/// authenticated and on PATH, with a degraded path for when it is not — the
/// degraded path being exactly what we would have built anyway. So the URL is
/// built here and opened in the browser, and the only thing that can be
/// missing is a remote.</para>
///
/// <para>Every method is best-effort. A missing git, a repository in a strange
/// state, or a command that times out all resolve to "no information", never
/// to an exception — the bar is ambient, and nothing it reports is worth
/// interrupting a conversation for.</para>
/// </summary>
public sealed class GitRepositoryService : IGitRepositoryService
{
    /// <summary>
    /// Ceiling on a single git invocation. A repository on a disconnected
    /// network share can hang indefinitely, and this runs on a refresh timer.
    /// </summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    private readonly string _workingDirectory;

    public GitRepositoryService(string workingDirectory)
    {
        _workingDirectory = workingDirectory ?? "";
    }

    public async Task<GitRepositoryInfo> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_workingDirectory) ||
            !System.IO.Directory.Exists(_workingDirectory))
        {
            return GitRepositoryInfo.NotARepository();
        }

        var inside = await RunAsync("rev-parse --is-inside-work-tree", cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(inside?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            return GitRepositoryInfo.NotARepository();

        var info = new GitRepositoryInfo { IsRepository = true };

        // --abbrev-ref prints "HEAD" literally when detached, which is why the
        // short hash is read as well rather than instead.
        var branch = (await RunAsync("rev-parse --abbrev-ref HEAD", cancellationToken)
            .ConfigureAwait(false))?.Trim();
        info.Branch = string.IsNullOrEmpty(branch) || branch == "HEAD" ? null : branch;
        info.Head = (await RunAsync("rev-parse --short HEAD", cancellationToken)
            .ConfigureAwait(false))?.Trim();

        // Staged and unstaged together: the bar answers "how far has this
        // conversation moved the tree", and which side of the index a change
        // sits on is not part of that question.
        ApplyShortStat(info, await RunAsync("diff --shortstat HEAD", cancellationToken)
            .ConfigureAwait(false));

        var untracked = await RunAsync("ls-files --others --exclude-standard", cancellationToken)
            .ConfigureAwait(false);
        info.Untracked = CountLines(untracked);

        info.HasUpstream = !string.IsNullOrWhiteSpace(
            await RunAsync("rev-parse --abbrev-ref --symbolic-full-name @{upstream}", cancellationToken)
                .ConfigureAwait(false));

        info.DefaultBranch = ParseDefaultBranch(
            await RunAsync("symbolic-ref --short refs/remotes/origin/HEAD", cancellationToken)
                .ConfigureAwait(false));

        // origin/HEAD is written by `git clone` and by nothing else, so a
        // repository that was `git init`-ed locally and pushed has no such ref
        // — which is a great many of them, this one included. Without a base
        // branch the bar cannot tell that you are standing on the default
        // branch, and it would happily offer to open a pull request from main
        // into main. Falling back to whichever conventional name exists as a
        // remote-tracking ref recovers the common case; `rev-parse --verify`
        // reads local refs only and never touches the network.
        if (string.IsNullOrEmpty(info.DefaultBranch))
        {
            info.DefaultBranch = await ResolveConventionalDefaultBranchAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var remote = (await RunAsync("remote get-url origin", cancellationToken)
            .ConfigureAwait(false))?.Trim();

        var (url, reason) = BuildPullRequestUrl(remote, info.Branch, info.DefaultBranch);
        info.PullRequestUrl = url;
        info.PullRequestBlockedReason = reason;
        info.UsesMergeRequestWording = IsMergeRequestHost(remote);

        return info;
    }

    /// <summary>
    /// The two names a host actually defaults to. Deliberately not "develop"
    /// or "trunk": those are branches a team works on, not the branch a pull
    /// request targets by default, and guessing wrong here would block the
    /// Create PR action on a branch that genuinely wants one.
    /// </summary>
    private static readonly string[] ConventionalDefaultBranches = { "main", "master" };

    private async Task<string?> ResolveConventionalDefaultBranchAsync(CancellationToken cancellationToken)
    {
        foreach (var name in ConventionalDefaultBranches)
        {
            var hash = await RunAsync(
                $"rev-parse --verify --quiet refs/remotes/origin/{name}", cancellationToken)
                .ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(hash))
                return name;
        }

        return null;
    }

    // ── Pure helpers ───────────────────────────────────────────────────────
    // Separated from the process plumbing so they can be tested without a
    // repository on disk. Everything below here is a string transformation.

    /// <summary>
    /// Reads <c>git diff --shortstat</c> into the info object.
    ///
    /// The output is one line of the form
    /// <c> 7 files changed, 128 insertions(+), 14 deletions(-)</c>, with the
    /// insertion or deletion clause omitted entirely when it is zero — so the
    /// clauses are matched independently rather than by one positional regex.
    /// An empty diff prints nothing at all.
    /// </summary>
    internal static void ApplyShortStat(GitRepositoryInfo info, string? shortStat)
    {
        if (string.IsNullOrWhiteSpace(shortStat)) return;

        info.FilesChanged = MatchCount(shortStat!, @"(\d+)\s+files?\s+changed");
        info.Insertions = MatchCount(shortStat!, @"(\d+)\s+insertions?\(\+\)");
        info.Deletions = MatchCount(shortStat!, @"(\d+)\s+deletions?\(-\)");

        static int MatchCount(string text, string pattern)
        {
            var match = Regex.Match(text, pattern, RegexOptions.CultureInvariant);
            return match.Success &&
                   int.TryParse(match.Groups[1].Value, NumberStyles.Integer,
                       CultureInfo.InvariantCulture, out var value)
                ? value
                : 0;
        }
    }

    /// <summary>
    /// <c>symbolic-ref --short refs/remotes/origin/HEAD</c> prints
    /// <c>origin/main</c>; the bar wants <c>main</c>. Returns null when the ref
    /// is absent, which is common in a clone made with <c>--single-branch</c>
    /// or in a repository whose origin HEAD has never been set.
    /// </summary>
    internal static string? ParseDefaultBranch(string? symbolicRef)
    {
        var value = symbolicRef?.Trim();
        if (string.IsNullOrEmpty(value)) return null;

        var slash = value!.IndexOf('/');
        var name = slash >= 0 ? value.Substring(slash + 1) : value;
        return string.IsNullOrEmpty(name) ? null : name;
    }

    /// <summary>
    /// Builds the browser URL that opens a new-pull-request form for
    /// <paramref name="branch"/>, or explains why it cannot.
    ///
    /// Handles the three hosts worth handling — GitHub, GitLab and Azure DevOps
    /// — over both SSH and HTTPS remotes. Anything else returns no URL rather
    /// than a guess: sending someone to a 404 is worse than a disabled button
    /// that says why.
    /// </summary>
    /// <returns>(url, null) on success, (null, reason) otherwise.</returns>
    internal static (string? Url, string? Reason) BuildPullRequestUrl(
        string? remoteUrl, string? branch, string? defaultBranch)
    {
        if (string.IsNullOrWhiteSpace(branch))
            return (null, "HEAD is detached, so there is no branch to open a pull request for.");

        if (string.IsNullOrWhiteSpace(remoteUrl))
            return (null, "This repository has no 'origin' remote.");

        if (!string.IsNullOrWhiteSpace(defaultBranch) &&
            string.Equals(branch, defaultBranch, StringComparison.Ordinal))
        {
            return (null, $"'{branch}' is the default branch — switch to a feature branch first.");
        }

        var parsed = ParseRemote(remoteUrl!);
        if (parsed is null)
            return (null, $"Unrecognised remote '{remoteUrl!.Trim()}'.");

        var (host, path) = parsed.Value;
        var encodedBranch = Uri.EscapeDataString(branch!);

        // github.com, and GitHub Enterprise under any host name: the compare
        // route is the same.
        if (host.IndexOf("github", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var baseBranch = string.IsNullOrWhiteSpace(defaultBranch) ? null : Uri.EscapeDataString(defaultBranch!);
            // Without a known base, GitHub's own default is used by omitting
            // the "base...head" form entirely.
            return baseBranch is null
                ? ($"https://{host}/{path}/pull/new/{encodedBranch}", null)
                : ($"https://{host}/{path}/compare/{baseBranch}...{encodedBranch}?expand=1", null);
        }

        if (host.IndexOf("gitlab", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            // GitLab calls it a merge request, so the bar does too — see
            // IsMergeRequestHost. A button labelled "pull request" that opens
            // a page headed "New merge request" is a small lie told to every
            // GitLab user, every time.
            var url = $"https://{host}/{path}/-/merge_requests/new" +
                      $"?merge_request%5Bsource_branch%5D={encodedBranch}";
            return (url, null);
        }

        // Azure DevOps: dev.azure.com/<org>/<project>/_git/<repo>
        if (host.IndexOf("dev.azure.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
            host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase))
        {
            return ($"https://{host}/{path}/pullrequestcreate?sourceRef={encodedBranch}", null);
        }

        return (null, $"'{host}' is not a host Forge Pilot knows how to open a pull request on.");
    }

    /// <summary>
    /// True when the host calls it a merge request rather than a pull request.
    /// GitHub and Azure DevOps both say "pull request"; GitLab says "merge
    /// request". The label on the bar follows the host.
    /// </summary>
    internal static bool IsMergeRequestHost(string? remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl)) return false;

        var parsed = ParseRemote(remoteUrl!);
        return parsed is not null
               && parsed.Value.Host.IndexOf("gitlab", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// Splits a git remote into host and repository path.
    ///
    /// Covers <c>git@host:owner/repo.git</c>, <c>ssh://git@host/owner/repo.git</c>
    /// and <c>https://host/owner/repo.git</c>, and strips embedded credentials
    /// so a token baked into a remote never reaches a browser URL.
    /// </summary>
    internal static (string Host, string Path)? ParseRemote(string remoteUrl)
    {
        var value = remoteUrl.Trim();
        if (value.Length == 0) return null;

        string host;
        string path;

        // scp-like syntax has no scheme and uses a colon rather than a slash.
        var scp = Regex.Match(value, @"^(?:([^@/]+)@)?([^:/@]+):(?!//)(.+)$");
        if (scp.Success)
        {
            host = scp.Groups[2].Value;
            path = scp.Groups[3].Value;
        }
        else
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
            if (uri.IsFile) return null;
            host = uri.Host;
            path = uri.AbsolutePath;
        }

        host = host.Trim('/');
        path = path.Trim('/');

        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path.Substring(0, path.Length - 4);

        return string.IsNullOrEmpty(host) || string.IsNullOrEmpty(path)
            ? null
            : (host, path);
    }

    internal static int CountLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;

        var count = 0;
        foreach (var line in text!.Split('\n'))
        {
            if (line.Trim().Length > 0) count++;
        }
        return count;
    }

    // ── Process plumbing ───────────────────────────────────────────────────

    /// <summary>
    /// Runs one git command and returns stdout, or null on any failure.
    ///
    /// A non-zero exit is an expected outcome here, not an error: asking for
    /// <c>@{upstream}</c> on a branch that has none exits 128, and that is the
    /// answer rather than a fault.
    /// </summary>
    private async Task<string?> RunAsync(string arguments, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = _workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            // Stops git from opening a credential dialog or an editor on a
            // background refresh, which would be a modal window nobody asked
            // for appearing over the IDE.
            psi.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            psi.EnvironmentVariables["GIT_OPTIONAL_LOCKS"] = "0";

            using var process = new Process { StartInfo = psi };
            if (!process.Start()) return null;

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            // Drained but discarded: an undrained stderr pipe can fill and
            // block the child, which would look like git hanging.
            var stderrTask = process.StandardError.ReadToEndAsync();

            var exited = await Task.Run(
                () => process.WaitForExit((int)CommandTimeout.TotalMilliseconds),
                cancellationToken).ConfigureAwait(false);

            if (!exited)
            {
                try { process.Kill(); } catch { /* already gone */ }
                return null;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            await stderrTask.ConfigureAwait(false);

            return process.ExitCode == 0 ? stdout : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // git missing from PATH, a permissions problem, a repository in a
            // state git refuses to read — all the same answer to the bar.
            return null;
        }
    }
}
