using System.IO;

namespace ForgePilot.Services.Configuration;

public class ForgePilotOptions
{
    /// <summary>
    /// Where <c>npm install -g @anthropic-ai/claude-code</c> puts the shim on
    /// Windows. Preferred over a bare "claude" because Visual Studio does not
    /// always inherit the PATH a terminal has — the npm global directory is a
    /// common casualty, and the failure looks like "Failed to start Claude CLI"
    /// even though the CLI is installed and works in a shell.
    /// </summary>
    public static string DefaultCliPath
    {
        get
        {
            try
            {
                var npmShim = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "npm", "claude.cmd");

                // Fall back to PATH resolution when npm installed elsewhere
                // (nvm, a custom prefix, or a non-npm install method).
                return File.Exists(npmShim) ? npmShim : "claude";
            }
            catch
            {
                return "claude";
            }
        }
    }

    public string WorkingDirectory { get; set; } = Environment.CurrentDirectory;

    /// <summary>
    /// Path to the Claude CLI executable. Defaults to the npm global shim at
    /// <c>%AppData%\npm\claude.cmd</c> when present, otherwise "claude" on PATH.
    /// </summary>
    public string ClaudeCliPath { get; set; } = DefaultCliPath;

    /// <summary>
    /// Permission mode for the Claude CLI. Controls how tool permissions are handled.
    /// Defaults to <see cref="CliPermissionMode.Default"/>: every gated tool call is
    /// surfaced to the user via the in-process MCP permission helper, and the user
    /// approves/denies it through the chat banner. Use <see cref="CliPermissionMode.AcceptEdits"/>
    /// or <see cref="CliPermissionMode.BypassPermissions"/> as escape hatches.
    /// </summary>
    public CliPermissionMode CliPermissionMode { get; set; } = CliPermissionMode.Default;

    /// <summary>
    /// Model passed to the CLI via <c>--model</c>: a full model id, or an alias
    /// (<c>sonnet</c>, <c>opus</c>, <c>haiku</c>) if set by hand. Empty omits
    /// the flag entirely and leaves the CLI on the account default.
    /// </summary>
    public string Model { get; set; } = "";

    /// <summary>
    /// Extended-thinking budget, passed to the CLI process as the
    /// <c>MAX_THINKING_TOKENS</c> environment variable. Zero leaves it unset so
    /// the CLI applies its own default.
    /// </summary>
    public int MaxThinkingTokens { get; set; }

    /// <summary>
    /// Whether the MCP servers the user has configured for Claude Code —
    /// <c>.mcp.json</c> in the solution folder, and the user- and project-scope
    /// entries in <c>~/.claude.json</c> — are loaded into Forge Pilot sessions.
    ///
    /// On by default, which is a behaviour change: the session used to pass
    /// <c>--strict-mcp-config</c>, so the only MCP server the CLI ever saw was
    /// Forge Pilot's own permission helper and every connector the user had set
    /// up was silently dropped. The original comment called that "preventing
    /// user-level config from polluting the session", which is the wrong frame:
    /// a connector someone configured for Claude Code is part of how they work,
    /// and an agent that cannot reach it is the poorer tool.
    ///
    /// The switch stays because an MCP server is third-party code that the CLI
    /// spawns at startup: one that hangs or prompts can stall a session before
    /// the first token, and turning it off is then the difference between a
    /// working window and a dead one. That is the bar for a setting here —
    /// not "someone might prefer it".
    /// </summary>
    public bool EnableUserMcpServers { get; set; } = true;

    /// <summary>
    /// Pass <c>--exclude-dynamic-system-prompt-sections</c>, which moves the
    /// per-machine parts of the system prompt (cwd, env info, memory paths and
    /// git status) into the first user message so the cached prefix stops
    /// changing.
    ///
    /// <para>On by default. Prompt caching itself is the CLI's own business and
    /// is already happening - every chat turn reports cache_creation and
    /// cache_read token counts. The problem this addresses is how little of
    /// that cache survives between sessions: git status is part of the system
    /// prompt and changes the instant a file is edited, so each new session
    /// starts from a prefix no earlier session ever cached.</para>
    ///
    /// <para>A setting rather than unconditional because it changes where the
    /// model is told the working directory and git state, and a turn that
    /// depends on that information now reads it from the conversation instead
    /// of its instructions. The CLI documents the flag as affecting cache reuse
    /// only, but behaviour that depends on prompt position is not something to
    /// take on trust with no way back.</para>
    /// </summary>
    public bool ExcludeDynamicSystemPromptSections { get; set; } = true;
}
