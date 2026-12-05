using System.Diagnostics;
using ForgePilot.Services.Git;

namespace ForgePilot.Console;

/// <summary>
/// <c>ForgePilot.Console --git [path]</c> — prints the reading the repo bar
/// would draw itself from, and how long it took to take.
///
/// The timing is the point as much as the values are: the bar refreshes when a
/// turn ends, and a read that takes a second in a large repository would be
/// felt. See §8 of project-details.md.
/// </summary>
internal static class GitHarness
{
    internal static async Task<int> RunAsync(string[] args)
    {
        var path = args.Length > 0 ? Path.GetFullPath(args[0]) : Environment.CurrentDirectory;

        if (!Directory.Exists(path))
        {
            System.Console.Error.WriteLine($"Directory does not exist: {path}");
            return 1;
        }

        var service = new GitRepositoryService(path);

        var sw = Stopwatch.StartNew();
        var info = await service.ReadAsync().ConfigureAwait(false);
        sw.Stop();

        System.Console.WriteLine($"working directory : {path}");
        System.Console.WriteLine($"read took         : {sw.ElapsedMilliseconds} ms");
        System.Console.WriteLine($"is repository     : {info.IsRepository}");

        if (!info.IsRepository)
        {
            System.Console.WriteLine();
            System.Console.WriteLine("The bar would be collapsed here.");
            return 0;
        }

        System.Console.WriteLine($"branch            : {info.Branch ?? "(detached)"}");
        System.Console.WriteLine($"head              : {info.Head}");
        System.Console.WriteLine($"default branch    : {info.DefaultBranch ?? "(unknown)"}");
        System.Console.WriteLine($"has upstream      : {info.HasUpstream}");
        System.Console.WriteLine($"files changed     : {info.FilesChanged}");
        System.Console.WriteLine($"insertions        : {info.Insertions}");
        System.Console.WriteLine($"deletions         : {info.Deletions}");
        System.Console.WriteLine($"untracked         : {info.Untracked}");
        System.Console.WriteLine();
        System.Console.WriteLine($"bar reads         : {info.Branch ?? info.Head} · {info.DiffSummary}");
        System.Console.WriteLine($"pull request url  : {info.PullRequestUrl ?? "(none)"}");

        if (info.PullRequestBlockedReason is not null)
            System.Console.WriteLine($"blocked because   : {info.PullRequestBlockedReason}");

        return 0;
    }
}
