using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ForgePilot.Services.Abstractions;
using ForgePilot.Services.Models;

namespace ForgePilot.UI.ViewModels;

public partial class SessionInfo : ObservableObject
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// The persisted session ID from the store. Null for sessions not yet saved.
    /// </summary>
    public int? PersistedId { get; set; }

    [ObservableProperty]
    private string _name = "New Session";

    [ObservableProperty]
    private DateTime _lastActivity = DateTime.Now;

    /// <summary>
    /// Friendly relative representation of <see cref="LastActivity"/>
    /// (e.g. "today at 12:45", "yesterday", "3 days ago", "2 months ago").
    /// </summary>
    public string LastActivityDisplay => FormatLastActivity(LastActivity);

    private static string FormatLastActivity(DateTime when)
    {
        var now = DateTime.Now;
        var days = (now.Date - when.Date).Days;

        if (days <= 0)
            return $"today at {when.ToString("t", System.Globalization.CultureInfo.CurrentCulture)}";
        if (days == 1)
            return "yesterday";
        if (days < 7)
            return $"{days} days ago";
        if (days < 14)
            return "1 week ago";
        if (days < 30)
            return $"{days / 7} weeks ago";
        if (days < 60)
            return "1 month ago";
        if (days < 365)
            return $"{days / 30} months ago";
        if (days < 730)
            return "1 year ago";
        return $"{days / 365} years ago";
    }

    partial void OnLastActivityChanged(DateTime value)
        => OnPropertyChanged(nameof(LastActivityDisplay));

    [ObservableProperty]
    private bool _isActive;

    /// <summary>
    /// Cumulative USD cost for this session. Null until the first message is sent.
    /// </summary>
    [ObservableProperty]
    private decimal? _sessionCost;

    /// <summary>
    /// Formatted cost string shown in the session list (e.g. "$0.0042").
    /// Empty string when cost is not yet available.
    /// </summary>
    public string SessionCostDisplay => SessionCost.HasValue
        ? $"${SessionCost.Value:F2}"
        : string.Empty;

    partial void OnSessionCostChanged(decimal? value)
        => OnPropertyChanged(nameof(SessionCostDisplay));

    /// <summary>
    /// Context size as of this session's last completed turn, restored from the
    /// index. Null for a session that has never completed a turn.
    /// </summary>
    [ObservableProperty]
    private long? _contextTokens;

    /// <summary>Completed turns, restored from the index.</summary>
    [ObservableProperty]
    private int? _turnCount;

    /// <summary>
    /// The second line of a list entry: turns and context, when known. Cost is
    /// shown separately — it already has its own column.
    /// </summary>
    public string UsageDisplay
    {
        get
        {
            if (!TurnCount.HasValue || TurnCount.Value <= 0)
                return string.Empty;

            var turns = TurnCount.Value == 1 ? "1 turn" : $"{TurnCount.Value} turns";

            return ContextTokens.HasValue && ContextTokens.Value > 0
                ? $"{turns} · {FormatTokens(ContextTokens.Value)} context"
                : turns;
        }
    }

    partial void OnContextTokensChanged(long? value) => OnPropertyChanged(nameof(UsageDisplay));
    partial void OnTurnCountChanged(int? value) => OnPropertyChanged(nameof(UsageDisplay));

    private static string FormatTokens(long tokens)
        => tokens >= 1000 ? $"{tokens / 1000.0:0.#}k" : tokens.ToString();

    /// <summary>
    /// Why this session matched the current search, when it matched on
    /// transcript content rather than on its title. Empty otherwise, which is
    /// what collapses the snippet row.
    /// </summary>
    [ObservableProperty]
    private string _matchSnippet = "";
}

public partial class SessionListViewModel : ObservableObject
{
    private ISessionStore? _sessionStore;
    private string? _folderPath;

    public ObservableCollection<SessionInfo> Sessions { get; } = new();

    public ICollectionView FilteredSessions { get; }

    [ObservableProperty]
    private SessionInfo? _selectedSession;

    [ObservableProperty]
    private string _searchText = string.Empty;

    public event Action<SessionInfo>? SessionOpenRequested;

    /// <summary>
    /// Raised after a session is deleted, with the entry that should take its
    /// place. The replacement is never null — deleting the last session creates
    /// a fresh one rather than leaving the list empty.
    /// </summary>
    public event Action<SessionInfo, SessionInfo?>? SessionRemoved;

    /// <summary>
    /// Session ids whose transcript matched the current query. Empty when the
    /// query is blank or the scan has not finished yet — the title filter is
    /// applied immediately and this widens it a moment later, so typing never
    /// waits on disk.
    /// </summary>
    private readonly Dictionary<int, string> _transcriptMatches = new();

    private readonly System.Windows.Threading.DispatcherTimer _searchDebounce;
    private CancellationTokenSource? _searchCts;

    public SessionListViewModel()
    {
        FilteredSessions = CollectionViewSource.GetDefaultView(Sessions);
        FilteredSessions.Filter = obj =>
        {
            if (obj is not SessionInfo s) return false;
            if (string.IsNullOrWhiteSpace(SearchText)) return true;

            if (s.Name.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            return s.PersistedId.HasValue && _transcriptMatches.ContainsKey(s.PersistedId.Value);
        };

        _searchDebounce = new System.Windows.Threading.DispatcherTimer
        {
            // Long enough that a typed word costs one scan rather than one per
            // letter, short enough to feel like part of the keystroke.
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            _ = RunTranscriptSearchAsync(SearchText);
        };
    }

    partial void OnSearchTextChanged(string value)
    {
        // Title matches are in memory, so they are applied on the keystroke.
        // Content matches follow when the scan returns.
        FilteredSessions.Refresh();

        _searchCts?.Cancel();
        _searchDebounce.Stop();

        if (string.IsNullOrWhiteSpace(value))
        {
            ClearTranscriptMatches();
            return;
        }

        // One character matches almost everything, and scanning every
        // transcript to prove it is wasted work.
        if (value.Trim().Length < 2)
        {
            ClearTranscriptMatches();
            return;
        }

        _searchDebounce.Start();
    }

    private void ClearTranscriptMatches()
    {
        if (_transcriptMatches.Count == 0) return;

        _transcriptMatches.Clear();
        foreach (var session in Sessions)
            session.MatchSnippet = "";

        FilteredSessions.Refresh();
    }

    private async Task RunTranscriptSearchAsync(string query)
    {
        if (_sessionStore is null || _folderPath is null) return;

        var cts = new CancellationTokenSource();
        _searchCts?.Cancel();
        _searchCts = cts;

        try
        {
            var matches = await _sessionStore
                .SearchTranscriptsAsync(_folderPath, query.Trim(), cts.Token)
                .ConfigureAwait(true);

            // The query moved on while we were reading: this result is for text
            // the user has already changed, so dropping it is correct.
            if (cts.IsCancellationRequested || !string.Equals(query, SearchText, StringComparison.Ordinal))
                return;

            _transcriptMatches.Clear();
            foreach (var match in matches)
                _transcriptMatches[match.SessionId] = match.Snippet;

            foreach (var session in Sessions)
            {
                session.MatchSnippet =
                    session.PersistedId.HasValue &&
                    _transcriptMatches.TryGetValue(session.PersistedId.Value, out var snippet) &&
                    session.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0
                        ? snippet
                        : "";
            }

            FilteredSessions.Refresh();
        }
        catch (OperationCanceledException)
        {
            // Superseded by a later keystroke.
        }
        catch
        {
            // Search is an aid, not a feature the panel depends on. A failed
            // scan leaves the title filter in place.
        }
    }

    /// <summary>
    /// Initializes the view model with a session store and folder path for persistence.
    /// </summary>
    public void Initialize(ISessionStore sessionStore, string folderPath)
    {
        _sessionStore = sessionStore;
        _folderPath = folderPath;
    }

    /// <summary>
    /// Loads previously saved sessions from the store into the Sessions collection.
    /// </summary>
    public async Task LoadSessionsAsync()
    {
        if (_sessionStore is null || _folderPath is null) return;

        var entries = await _sessionStore.GetSessionIndexAsync(_folderPath);
        Sessions.Clear();

        foreach (var entry in entries.OrderByDescending(e => e.LastActivityUtc))
        {
            var info = new SessionInfo
            {
                PersistedId = entry.Id,
                Name = entry.Title,
                LastActivity = entry.LastActivityUtc.ToLocalTime(),
                IsActive = false,

                // Restored from the index rather than left blank. These were
                // tracked per-session all along but only ever lived in memory,
                // so the list showed a figure for the conversation you had open
                // and nothing for the rest — which read as "the others cost
                // nothing".
                SessionCost = entry.TotalCostUsd,
                ContextTokens = entry.ContextTokens,
                TurnCount = entry.TurnCount,
            };

            Sessions.Add(info);
        }
    }

    [RelayCommand]
    public async Task NewSessionAsync()
    {
        var session = await CreateSessionAsync();
        SessionOpenRequested?.Invoke(session);
    }

    /// <summary>
    /// Creates and persists a session and adds it to the list, without asking
    /// for it to be opened. Split out so deleting the last session can replace
    /// it without the open request racing the package's own decision about
    /// which session the window should show.
    /// </summary>
    private async Task<SessionInfo> CreateSessionAsync()
    {
        var session = new SessionInfo
        {
            Name = $"Chat {Sessions.Count + 1}",
            IsActive = true
        };

        if (_sessionStore is not null && _folderPath is not null)
        {
            try
            {
                var entry = await _sessionStore.CreateSessionAsync(_folderPath, session.Name);
                session.PersistedId = entry.Id;
            }
            catch { /* best effort — session works in-memory even if persistence fails */ }
        }

        Sessions.Insert(0, session);
        SelectedSession = session;
        return session;
    }

    [RelayCommand]
    private void OpenSession(SessionInfo? session)
    {
        if (session is null) return;
        SelectedSession = session;
        SessionOpenRequested?.Invoke(session);
    }

    [RelayCommand]
    private async Task RemoveSessionAsync(SessionInfo? session)
    {
        if (session is null) return;

        var wasLoaded = SelectedSession == session;
        var index = Sessions.IndexOf(session);

        session.IsActive = false;
        Sessions.Remove(session);

        if (session.PersistedId.HasValue && _sessionStore is not null && _folderPath is not null)
        {
            try
            {
                await _sessionStore.DeleteSessionAsync(_folderPath, session.PersistedId.Value);
            }
            catch { /* best effort */ }
        }

        // Always somewhere to go: the row that slid into the deleted one's
        // place, else the last remaining one, else a brand new session — the
        // panel must never be left with nothing to show.
        var replacement = Sessions.ElementAtOrDefault(index)
            ?? Sessions.LastOrDefault()
            ?? await CreateSessionAsync();

        if (wasLoaded || SelectedSession is null)
            SelectedSession = replacement;

        // Whether the window switches is the package's decision, not this
        // view model's: only the package knows which session is actually on
        // screen. Deciding it here from SelectedSession was the bug — the two
        // can point at different sessions, so deleting the open conversation
        // took the "not loaded" path and closed the whole panel.
        SessionRemoved?.Invoke(session, replacement);
    }
}
