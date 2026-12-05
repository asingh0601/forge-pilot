using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ForgePilot.Services.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgePilot.UI.ViewModels;

/// <summary>
/// Drives the thin bar above the composer: which branch the conversation is
/// working on, how far the tree has drifted, and a link that opens a pull
/// request in a browser.
///
/// Refresh policy — deliberately not a poll. A full read is eight git
/// invocations, and <c>git diff --shortstat</c> is the slow one in a large
/// repository, so running it on a timer would spend real work on a bar nobody
/// is looking at. Instead it refreshes on the three events that can actually
/// change what it shows:
///   * the control loading,
///   * a turn finishing (<see cref="Refresh"/> is called by the host when the
///     session stops being busy) — the agent has just edited files, which is
///     the overwhelmingly common source of change,
///   * a write inside <c>.git</c> (HEAD for a branch switch, index for a
///     stage), watched and debounced,
///   * the user clicking the bar.
/// A hand edit in another editor is the one case that goes stale, and the next
/// turn or a click picks it up.
/// </summary>
public partial class RepoBarViewModel : ObservableObject, IDisposable
{
    private readonly IGitRepositoryService? _git;
    private readonly ILogger _logger;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer? _debounce;
    private FileSystemWatcher? _watcher;
    private int _readInFlight;
    private bool _disposed;

    /// <summary>Design-time / no-repository constructor.</summary>
    public RepoBarViewModel()
    {
        _logger = NullLogger.Instance;
        _dispatcher = Dispatcher.CurrentDispatcher;
    }

    public RepoBarViewModel(string workingDirectory, ILogger? logger = null)
        : this(string.IsNullOrWhiteSpace(workingDirectory) ? null : new GitRepositoryService(workingDirectory),
               workingDirectory,
               logger)
    {
    }

    public RepoBarViewModel(IGitRepositoryService? git, string workingDirectory, ILogger? logger = null)
    {
        _git = git;
        _logger = logger ?? NullLogger.Instance;
        _dispatcher = Dispatcher.CurrentDispatcher;
        WorkingDirectory = workingDirectory ?? "";

        if (_git is null)
            return;

        _debounce = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(750)
        };
        _debounce.Tick += (_, _) =>
        {
            _debounce!.Stop();
            Refresh();
        };

        TryStartWatcher();
    }

    public string WorkingDirectory { get; } = "";

    /// <summary>False until a read confirms the working directory is a git work tree.</summary>
    [ObservableProperty]
    private bool _isRepository;

    /// <summary>"main", or "abc1234 (detached)" when HEAD is not on a branch.</summary>
    [ObservableProperty]
    private string _branchDisplay = "";

    /// <summary>"7 files  +128 −14 · 2 untracked", or "no changes".</summary>
    [ObservableProperty]
    private string _diffSummary = "";

    /// <summary>What the bar says when hovered: the full path and the commit.</summary>
    [ObservableProperty]
    private string _repoTooltip = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreatePullRequestCommand))]
    private bool _canCreatePullRequest;

    /// <summary>
    /// Why the Create PR action is unavailable, for the tooltip. The action is
    /// shown greyed rather than hidden: a disappearing control reads as a bug,
    /// whereas "no 'origin' remote" tells the user what to fix.
    /// </summary>
    [ObservableProperty]
    private string _pullRequestTooltip = "";

    /// <summary>
    /// The button's text, in the host's own wording: "Create pull request" on
    /// GitHub and Azure DevOps, "Create merge request" on GitLab.
    /// </summary>
    [ObservableProperty]
    private string _pullRequestLabel = "Create pull request";

    private string? _pullRequestUrl;

    /// <summary>
    /// Kicks off a read. Fire-and-forget on purpose: nothing waits on the bar,
    /// and a read that fails leaves the previous reading on screen rather than
    /// blanking it.
    /// </summary>
    public void Refresh()
    {
        if (_git is null || _disposed)
            return;

        // One read at a time. Overlapping reads would race on the properties
        // and would double the process count on a burst of .git writes.
        if (System.Threading.Interlocked.CompareExchange(ref _readInFlight, 1, 0) != 0)
            return;

        _ = RefreshCoreAsync();
    }

    [RelayCommand]
    private void RefreshNow() => Refresh();

    private async Task RefreshCoreAsync()
    {
        try
        {
            var info = await _git!.ReadAsync().ConfigureAwait(false);

            if (_dispatcher.CheckAccess())
                Apply(info);
            else
                _dispatcher.Invoke(() => Apply(info));
        }
        catch (Exception ex)
        {
            // GitRepositoryService resolves its own failures to "no
            // information", so reaching here means something unexpected.
            // The bar is decoration; it must never take the tool window down.
            _logger.LogDebug(ex, "Repo bar refresh failed.");
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _readInFlight, 0);
        }
    }

    private void Apply(GitRepositoryInfo info)
    {
        if (_disposed)
            return;

        IsRepository = info.IsRepository;

        if (!info.IsRepository)
        {
            BranchDisplay = "";
            DiffSummary = "";
            RepoTooltip = "";
            CanCreatePullRequest = false;
            PullRequestTooltip = "";
            PullRequestLabel = "Create pull request";
            _pullRequestUrl = null;
            return;
        }

        BranchDisplay = !string.IsNullOrEmpty(info.Branch)
            ? info.Branch!
            : $"{info.Head} (detached)";

        DiffSummary = info.DiffSummary;

        var head = string.IsNullOrEmpty(info.Head) ? "" : $"\nHEAD is at {info.Head}";
        var upstream = info.HasUpstream ? "" : "\nThis branch has no upstream.";
        RepoTooltip = $"{WorkingDirectory}{head}{upstream}\n\nClick to re-read git.";

        _pullRequestUrl = info.PullRequestUrl;
        CanCreatePullRequest = !string.IsNullOrEmpty(info.PullRequestUrl);

        // The host's own word. A button reading "pull request" that opens a
        // page headed "New merge request" is a small lie told to every GitLab
        // user every time they look at it.
        var noun = info.PullRequestNoun;
        PullRequestLabel = "Create " + noun;

        PullRequestTooltip = CanCreatePullRequest
            ? $"Opens a new {noun} for {BranchDisplay}" +
              (string.IsNullOrEmpty(info.DefaultBranch) ? "" : $" into {info.DefaultBranch}") +
              " in your browser. Nothing is pushed."
            : info.PullRequestBlockedReason ?? $"No {noun} URL can be built for this remote.";
    }

    /// <summary>
    /// Opens the host's "new pull request" page in the user's default browser.
    ///
    /// A browser URL rather than <c>gh pr create</c>: see the note on
    /// <see cref="GitRepositoryService"/>. The short of it is that the useful
    /// form of <c>gh</c> here is <c>gh pr create --web</c>, which lands in the
    /// same browser page — so taking the dependency buys nothing but a second
    /// code path to maintain for the machines that do not have it.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCreatePullRequest))]
    private void CreatePullRequest()
    {
        var url = _pullRequestUrl;
        if (string.IsNullOrEmpty(url))
            return;

        try
        {
            // UseShellExecute is what hands the URL to the default browser;
            // without it net472 tries to execute the string as a program.
            Process.Start(new ProcessStartInfo(url!) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open the pull request URL.");
            PullRequestTooltip = "Windows could not open a browser for this URL.";
            CanCreatePullRequest = false;
        }
    }

    /// <summary>
    /// Watches <c>.git</c> for the writes that change the branch or the index.
    /// Worktrees and submodules keep a <c>.git</c> <em>file</em> pointing
    /// elsewhere; there we simply do not watch, and the turn-complete refresh
    /// carries the bar.
    /// </summary>
    private void TryStartWatcher()
    {
        try
        {
            var gitDir = Path.Combine(WorkingDirectory, ".git");
            if (!Directory.Exists(gitDir))
                return;

            _watcher = new FileSystemWatcher(gitDir)
            {
                // HEAD moves on a branch switch; index moves on a stage.
                // Watching the whole directory tree would fire on every
                // loose object a commit writes.
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                IncludeSubdirectories = false,
            };
            _watcher.Changed += OnGitDirChanged;
            _watcher.Created += OnGitDirChanged;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            // A path too long, a permission problem, a network share that does
            // not support notifications: all fine, the bar just refreshes less.
            _logger.LogDebug(ex, "Could not watch .git for changes.");
            _watcher = null;
        }
    }

    private void OnGitDirChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed)
            return;

        var name = e.Name;
        if (name is null)
            return;

        // "index.lock" fires on every git invocation, our own reads included.
        if (!name.Equals("HEAD", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("index", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Watcher callbacks arrive on a thread-pool thread; the timer lives on
        // the UI dispatcher.
        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed || _debounce is null)
                return;

            // Restarting a running timer is the debounce: git writes HEAD and
            // index several times during one checkout.
            _debounce.Stop();
            _debounce.Start();
        }));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnGitDirChanged;
            _watcher.Created -= OnGitDirChanged;
            _watcher.Dispose();
            _watcher = null;
        }

        _debounce?.Stop();
    }
}
