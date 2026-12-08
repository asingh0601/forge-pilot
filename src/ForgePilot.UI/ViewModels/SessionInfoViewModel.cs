using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ForgePilot.Services.Abstractions;
using ForgePilot.Services.Models;
using ForgePilot.Services.Services;

namespace ForgePilot.UI.ViewModels;

/// <summary>One MCP server, as a row in the connectors list.</summary>
public sealed class ConnectorRow
{
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public bool IsHealthy { get; set; }

    /// <summary>"project" or "user" — where the server is configured.</summary>
    public string Scope { get; set; } = "";
}

/// <summary>One installed plugin, as a row in the plugins list.</summary>
public sealed class PluginRow
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsEnabled { get; set; }

    /// <summary>What the plugin contributes, e.g. "3 commands · 1 skill".</summary>
    public string Contributes { get; set; } = "";
}

/// <summary>One past session, as a row in the usage history.</summary>
public sealed class UsageHistoryRow
{
    public string Title { get; set; } = "";
    public string Turns { get; set; } = "";
    public string Context { get; set; } = "";
    public string Cost { get; set; } = "";
    public string When { get; set; } = "";
    public bool IsCurrent { get; set; }
}

/// <summary>
/// Backs the session-info flyout: the connectors the CLI loaded, the slash
/// commands available in this project, what this session has used, and the same
/// figures for every other session in the workspace.
///
/// All four answers already existed in the process and none of them had a
/// surface. Connectors and commands were logged; usage was tracked and shown
/// two numbers' worth; history was written to the session index and only ever
/// read back as a title and a date.
/// </summary>
public partial class SessionInfoViewModel : ObservableObject
{
    private IChatService? _chatService;
    private ISessionStore? _store;
    private IClaudeAssetService? _assetService;
    private string? _folderPath;
    private int? _currentSessionId;

    public ObservableCollection<ConnectorRow> Connectors { get; } = new();
    public ObservableCollection<PluginRow> Plugins { get; } = new();
    public ObservableCollection<string> Commands { get; } = new();
    public ObservableCollection<UsageHistoryRow> History { get; } = new();

    /// <summary>
    /// Shown instead of the connectors list before the CLI has started. The
    /// list is genuinely unknown until then, and an empty list would read as
    /// "you have no connectors".
    /// </summary>
    [ObservableProperty]
    private bool _isEnvironmentKnown;

    /// <summary>"Signed in as …", "Not signed in", or empty while unknown.</summary>
    [ObservableProperty]
    private string _accountDisplay = "";

    [ObservableProperty]
    private bool _isSignedIn;

    [ObservableProperty]
    private string _connectorSummary = "";

    [ObservableProperty]
    private string _commandSummary = "";

    [ObservableProperty]
    private string _modelDisplay = "";

    [ObservableProperty]
    private string _permissionModeDisplay = "";

    // ── This session ───────────────────────────────────────────────────────

    [ObservableProperty]
    private bool _hasUsage;

    [ObservableProperty]
    private string _turnsDisplay = "";

    [ObservableProperty]
    private string _contextDisplay = "";

    [ObservableProperty]
    private string _inputDisplay = "";

    [ObservableProperty]
    private string _outputDisplay = "";

    [ObservableProperty]
    private string _cacheWriteDisplay = "";

    [ObservableProperty]
    private string _cacheReadDisplay = "";

    [ObservableProperty]
    private string _costDisplay = "";

    // ── Workspace totals ───────────────────────────────────────────────────

    [ObservableProperty]
    private string _historySummary = "";

    [ObservableProperty]
    private bool _hasHistory;

    /// <summary>
    /// Points the flyout at a session. Cheap: nothing is read until
    /// <see cref="RefreshAsync"/>, which runs when the flyout opens rather than
    /// on every turn — nobody is looking at a closed popup.
    /// </summary>
    public void Attach(IChatService? chatService, ISessionStore? store, string? folderPath, int? sessionId)
    {
        _chatService = chatService;
        _store = store;
        _folderPath = folderPath;
        _currentSessionId = sessionId;

        // Disk discovery needs the workspace root, which arrives with the
        // store. Built here rather than injected: the service is a pure reader
        // over a handful of files and holds nothing worth sharing.
        _assetService = string.IsNullOrWhiteSpace(folderPath)
            ? null
            : new ClaudeAssetService(folderPath!);
    }

    /// <summary>
    /// Lets a host supply its own asset service — the VS package already builds
    /// one for the slash-command picker and knows the solution directory, which
    /// is not always the session's working directory.
    /// </summary>
    public void UseAssetService(IClaudeAssetService? assetService)
    {
        if (assetService is not null)
            _assetService = assetService;
    }

    /// <summary>
    /// Refresh without a task to await, for event handlers. Named rather than
    /// a discarded call at each site so the fire-and-forget is deliberate and
    /// the exception handling lives in one place.
    /// </summary>
    public void RefreshFireAndForget() => _ = RefreshAsync();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        // Disk first, the CLI's report second. The two answer different
        // questions — "what is configured" and "what actually loaded" — and
        // the flyout is most useful when a connector is in the first list and
        // not the second, which is exactly the case someone is trying to
        // diagnose when they open it.
        var assets = await DiscoverAssetsAsync().ConfigureAwait(true);

        if (_chatService is not null)
        {
            var account = await _chatService.GetAuthStatusAsync().ConfigureAwait(true);
            IsSignedIn = !string.IsNullOrEmpty(account);
            AccountDisplay = account is null ? "" : IsSignedIn ? "Signed in as " + account : "Not signed in";
        }

        ApplyEnvironment(_chatService?.GetEnvironment(), assets);
        ApplyPlugins(assets);
        ApplyUsage(_chatService?.GetUsage());
        await LoadHistoryAsync().ConfigureAwait(true);
    }

    private async Task<IReadOnlyList<ClaudeAsset>> DiscoverAssetsAsync()
    {
        if (_assetService is null)
            return Array.Empty<ClaudeAsset>();

        try
        {
            return await _assetService.DiscoverAsync().ConfigureAwait(true);
        }
        catch
        {
            // A malformed .claude config must not blank the whole flyout.
            return Array.Empty<ClaudeAsset>();
        }
    }

    private void ApplyPlugins(IReadOnlyList<ClaudeAsset> assets)
    {
        Plugins.Clear();

        var plugins = assets.Where(a => a.Kind == ClaudeAssetKind.Plugin).ToList();

        foreach (var plugin in plugins.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            // What the plugin contributes is counted from the other assets
            // rather than read from its manifest: the manifest lists what it
            // declares, and this lists what was actually found on disk.
            var commands = assets.Count(a => a.Kind == ClaudeAssetKind.Command
                                             && a.PluginName == plugin.Name);
            var skills = assets.Count(a => a.Kind == ClaudeAssetKind.Skill
                                           && a.PluginName == plugin.Name);

            var parts = new List<string>();
            if (commands > 0) parts.Add(commands == 1 ? "1 command" : $"{commands} commands");
            if (skills > 0) parts.Add(skills == 1 ? "1 skill" : $"{skills} skills");

            Plugins.Add(new PluginRow
            {
                Name = plugin.Name,
                Description = plugin.Description,
                IsEnabled = plugin.IsEnabled,
                Contributes = string.Join(" · ", parts),
            });
        }

        PluginSummary = Plugins.Count switch
        {
            0 => "No plugins installed under ~/.claude/plugins.",
            1 => "1 plugin",
            _ => $"{Plugins.Count} plugins",
        };
    }

    [ObservableProperty]
    private string _pluginSummary = "";

    private void ApplyEnvironment(SessionEnvironment? environment, IReadOnlyList<ClaudeAsset> assets)
    {
        Connectors.Clear();
        Commands.Clear();

        IsEnvironmentKnown = environment?.IsKnown == true;

        var configured = assets
            .Where(a => a.Kind == ClaudeAssetKind.Connector)
            .ToDictionary(a => a.Name, a => a, StringComparer.OrdinalIgnoreCase);

        // Live status where we have it, "configured" where we only know the
        // server exists on disk. A connector the CLI never mentioned after a
        // turn has run is the interesting case, and showing it as "not loaded"
        // is the whole point of listing both.
        var reported = environment?.IsKnown == true
            ? environment.UserMcpServers.ToDictionary(s => s.Name, s => s, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, McpServerInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in configured.Keys.Concat(reported.Keys)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            var hasConfig = configured.TryGetValue(name, out var asset);
            var hasReport = reported.TryGetValue(name, out var server);

            string status;
            bool healthy;

            if (hasReport)
            {
                status = server!.Status;
                healthy = server.IsHealthy;
            }
            else if (environment?.IsKnown == true)
            {
                status = "not loaded";
                healthy = false;
            }
            else
            {
                // The CLI has not run yet, so nothing is wrong — we simply do
                // not know. Amber would be a lie and green would be worse.
                status = "configured";
                healthy = true;
            }

            Connectors.Add(new ConnectorRow
            {
                Name = name,
                Status = status,
                IsHealthy = healthy,
                Scope = hasConfig
                    ? asset!.Scope == ClaudeAssetScope.Project ? "project" : "user"
                    : "",
            });
        }

        ConnectorSummary = Connectors.Count switch
        {
            0 => "No MCP servers configured. Add one to .mcp.json in the solution folder, " +
                 "or run 'claude mcp add'.",
            1 => "1 MCP server",
            _ => $"{Connectors.Count} MCP servers",
        };

        if (Connectors.Count > 0 && environment?.IsKnown != true)
            ConnectorSummary += " · send a message to see which of them load";

        // The CLI's list where we have it: it enumerates built-ins, project
        // commands, user commands and plugin commands in one go, and it is the
        // authority on what will actually run. Falling back to disk discovery
        // before the first turn, so the list is not empty on a fresh session.
        var commandNames = environment?.IsKnown == true && environment.SlashCommands.Count > 0
            ? environment.SlashCommands
            : assets.Where(a => a.Invocation is not null && a.IsEnabled)
                    .Select(a => a.Invocation!)
                    .ToList();

        foreach (var command in commandNames
                     .Select(c => c.StartsWith("/", StringComparison.Ordinal) ? c : "/" + c)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(c => c, StringComparer.OrdinalIgnoreCase))
        {
            Commands.Add(command);
        }

        CommandSummary = Commands.Count switch
        {
            0 => "None found yet. Send a message and the CLI reports the commands it has.",
            1 => "1 command",
            _ => $"{Commands.Count} commands",
        };

        ModelDisplay = environment?.Model ?? "";
        PermissionModeDisplay = environment?.PermissionMode ?? "";
    }

    private void ApplyUsage(SessionUsage? usage)
    {
        HasUsage = usage?.HasData == true;

        if (usage is null || !usage.HasData)
        {
            TurnsDisplay = ContextDisplay = InputDisplay = OutputDisplay =
                CacheWriteDisplay = CacheReadDisplay = CostDisplay = "";
            return;
        }

        TurnsDisplay = Number(usage.Turns);
        ContextDisplay = $"{Number(usage.ContextTokens)} tokens";
        InputDisplay = Number(usage.InputTokens);
        OutputDisplay = Number(usage.OutputTokens);
        CacheWriteDisplay = Number(usage.CacheWriteTokens);
        CacheReadDisplay = Number(usage.CacheReadTokens);
        CostDisplay = usage.TotalCostUsd.HasValue
            ? "$" + usage.TotalCostUsd.Value.ToString("F4", CultureInfo.InvariantCulture)
            : "not reported by the CLI";
    }

    private async Task LoadHistoryAsync()
    {
        History.Clear();
        HasHistory = false;
        HistorySummary = "";

        if (_store is null || _folderPath is null)
            return;

        IReadOnlyList<SessionEntry> entries;
        try
        {
            entries = await _store.GetSessionIndexAsync(_folderPath).ConfigureAwait(true);
        }
        catch
        {
            HistorySummary = "The session index could not be read.";
            return;
        }

        decimal costTotal = 0;
        var turnTotal = 0;
        var withFigures = 0;

        foreach (var entry in entries.OrderByDescending(e => e.LastActivityUtc))
        {
            var turns = entry.TurnCount ?? 0;
            turnTotal += turns;

            if (entry.TotalCostUsd.HasValue)
            {
                costTotal += entry.TotalCostUsd.Value;
                withFigures++;
            }

            History.Add(new UsageHistoryRow
            {
                Title = entry.Title,
                Turns = turns > 0 ? Number(turns) : "—",
                Context = entry.ContextTokens.HasValue && entry.ContextTokens.Value > 0
                    ? Tokens(entry.ContextTokens.Value)
                    : "—",
                Cost = entry.TotalCostUsd.HasValue
                    ? "$" + entry.TotalCostUsd.Value.ToString("F2", CultureInfo.InvariantCulture)
                    : "—",
                When = entry.LastActivityUtc.ToLocalTime()
                    .ToString("d MMM", CultureInfo.CurrentCulture),
                IsCurrent = _currentSessionId.HasValue && entry.Id == _currentSessionId.Value,
            });
        }

        HasHistory = History.Count > 0;

        if (!HasHistory)
        {
            HistorySummary = "No saved sessions in this workspace yet.";
            return;
        }

        var sessions = History.Count == 1 ? "1 session" : $"{History.Count} sessions";
        var turnsText = turnTotal == 1 ? "1 turn" : $"{Number(turnTotal)} turns";

        HistorySummary = costTotal > 0
            ? $"{sessions} · {turnsText} · ${costTotal.ToString("F2", CultureInfo.InvariantCulture)}"
            : $"{sessions} · {turnsText}";

        // Said rather than hidden: sessions that predate usage being persisted
        // carry no figures, and a total that quietly excludes them is worse
        // than a total that says what it covers.
        if (withFigures < History.Count)
        {
            var missing = History.Count - withFigures;
            HistorySummary += missing == 1
                ? " · 1 session has no recorded cost"
                : $" · {missing} sessions have no recorded cost";
        }
    }

    private static string Number(long value)
        => value.ToString("N0", CultureInfo.CurrentCulture);

    private static string Tokens(long value)
        => value >= 1000
            ? (value / 1000.0).ToString("0.#", CultureInfo.CurrentCulture) + "k"
            : value.ToString(CultureInfo.CurrentCulture);
}
