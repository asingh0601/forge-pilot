using System;

namespace ForgePilot.Services.Git;

/// <summary>
/// What the repo bar needs to draw itself: which branch the working directory
/// is on, how far it has drifted, and where a pull request would be opened.
///
/// A record rather than a live object: it is a reading taken at a moment, and
/// the bar refreshes by taking another one. Nothing here is a handle to git.
/// </summary>
public sealed class GitRepositoryInfo
{
    /// <summary>False when the working directory is not inside a git work tree.</summary>
    public bool IsRepository { get; set; }

    /// <summary>Branch name, or null in detached HEAD.</summary>
    public string? Branch { get; set; }

    /// <summary>Short commit hash, for the detached-HEAD case and the tooltip.</summary>
    public string? Head { get; set; }

    /// <summary>Files with staged or unstaged changes, excluding untracked.</summary>
    public int FilesChanged { get; set; }

    public int Insertions { get; set; }

    public int Deletions { get; set; }

    /// <summary>Untracked files, counted separately — they are not in the diff.</summary>
    public int Untracked { get; set; }

    /// <summary>
    /// The branch this one would be merged into: the remote's default branch
    /// where that can be read, else null.
    /// </summary>
    public string? DefaultBranch { get; set; }

    /// <summary>
    /// Browser URL that opens a "new pull request" form for this branch, or
    /// null when one cannot be built — no remote, an unrecognised host, or the
    /// branch is already the default.
    /// </summary>
    public string? PullRequestUrl { get; set; }

    /// <summary>
    /// Why <see cref="PullRequestUrl"/> is null, phrased for a tooltip. Null
    /// when a URL is available.
    /// </summary>
    public string? PullRequestBlockedReason { get; set; }

    /// <summary>False when the branch has no upstream, so a PR page would have nothing to compare.</summary>
    public bool HasUpstream { get; set; }

    /// <summary>
    /// True when the remote's host calls it a merge request — GitLab — so the
    /// bar can use the host's own word instead of "pull request".
    /// </summary>
    public bool UsesMergeRequestWording { get; set; }

    /// <summary>What to call the thing the button opens, in the host's wording.</summary>
    public string PullRequestNoun => UsesMergeRequestWording ? "merge request" : "pull request";

    /// <summary>True when the working tree is clean and nothing is untracked.</summary>
    public bool IsClean => FilesChanged == 0 && Untracked == 0;

    /// <summary>
    /// What the bar shows next to the branch: "+128 −14" style, or "no changes".
    /// Untracked files are called out separately because they contribute no
    /// line counts and a bare "no changes" next to five new files is a lie.
    /// </summary>
    public string DiffSummary
    {
        get
        {
            if (!IsRepository) return "";

            if (FilesChanged == 0)
                return Untracked > 0 ? $"{Untracked} untracked" : "no changes";

            // "21 files changed", git's own wording. "21 files" on its own
            // could as easily mean the repository has 21 files in it.
            var files = FilesChanged == 1 ? "1 file changed" : $"{FilesChanged} files changed";
            var summary = $"{files}  +{Insertions} −{Deletions}";
            return Untracked > 0 ? $"{summary}  · {Untracked} untracked" : summary;
        }
    }

    public static GitRepositoryInfo NotARepository() => new() { IsRepository = false };
}
