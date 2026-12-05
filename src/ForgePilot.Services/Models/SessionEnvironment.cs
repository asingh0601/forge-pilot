namespace ForgePilot.Services.Models;

/// <summary>
/// One MCP server the CLI loaded, as it reported it on the <c>init</c> event.
/// </summary>
public sealed class McpServerInfo
{
    public string Name { get; set; } = "";

    /// <summary>
    /// The CLI's own word for it — "connected", "failed", "needs-auth". Shown
    /// verbatim rather than mapped to our own vocabulary: when a connector will
    /// not come up, the string the CLI uses is the one worth searching for.
    /// </summary>
    public string Status { get; set; } = "";

    /// <summary>
    /// True for Forge Pilot's own permission helper, which is an implementation
    /// detail rather than one of the user's connectors.
    /// </summary>
    public bool IsForgePilotInternal =>
        string.Equals(Name, "ForgePilot", StringComparison.OrdinalIgnoreCase);

    public bool IsHealthy =>
        Status.IndexOf("connect", StringComparison.OrdinalIgnoreCase) >= 0;
}

/// <summary>
/// What the CLI said it had available when the session started: connectors,
/// commands, tools, and the mode it is running under.
///
/// All of it comes from the <c>init</c> event, which the service was already
/// receiving and mostly throwing away — the model was read out of it and the
/// tool list went to the log. That event is the only authoritative answer to
/// "did my MCP server load?" and "which commands does this project have?", and
/// without somewhere to put it the answer was a log file.
///
/// Empty until the first turn starts the CLI. That is a real limitation and the
/// UI says so rather than showing an empty list as though it were an answer.
/// </summary>
public sealed class SessionEnvironment
{
    public IReadOnlyList<McpServerInfo> McpServers { get; set; } = Array.Empty<McpServerInfo>();

    /// <summary>
    /// Slash commands the CLI knows about: its own built-ins plus everything
    /// from <c>.claude/commands</c>, the user's command directory, and any
    /// installed plugin. The CLI enumerates all of them, so this is a better
    /// list than anything the extension could assemble by walking folders.
    /// </summary>
    public IReadOnlyList<string> SlashCommands { get; set; } = Array.Empty<string>();

    /// <summary>Tool names available to the model this session.</summary>
    public IReadOnlyList<string> Tools { get; set; } = Array.Empty<string>();

    /// <summary>The model the CLI resolved, which may differ from what was asked for.</summary>
    public string? Model { get; set; }

    /// <summary>The permission mode the CLI reported, in its own spelling.</summary>
    public string? PermissionMode { get; set; }

    /// <summary>The CLI's session id, which is what <c>--resume</c> is passed.</summary>
    public string? CliSessionId { get; set; }

    /// <summary>False before the CLI has started and reported anything.</summary>
    public bool IsKnown { get; set; }

    /// <summary>The user's connectors, with our own permission helper filtered out.</summary>
    public IEnumerable<McpServerInfo> UserMcpServers
        => McpServers.Where(s => !s.IsForgePilotInternal);
}
