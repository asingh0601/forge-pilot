using System.Globalization;

namespace ForgePilot.Services.Models;

/// <summary>
/// Everything the CLI has told us about what this session has consumed.
///
/// The service has tracked all of these since the usage work went in; until
/// now only two of them ever reached the user (context size on the composer
/// line, cost in the session list). This type is the shape <c>/cost</c>
/// renders, and it exists so the breakdown is assembled in one place rather
/// than by a view model reaching into private fields.
/// </summary>
public sealed class SessionUsage
{
    /// <summary>Completed turns. Zero means nothing has finished yet.</summary>
    public int Turns { get; set; }

    /// <summary>Fresh input tokens, summed across turns.</summary>
    public long InputTokens { get; set; }

    /// <summary>Reply tokens, summed across turns.</summary>
    public long OutputTokens { get; set; }

    /// <summary>Tokens written into the prompt cache, summed across turns.</summary>
    public long CacheWriteTokens { get; set; }

    /// <summary>
    /// Tokens read from the prompt cache on the <em>last</em> turn. Not a sum:
    /// each turn re-reads the whole prefix, so summing counts the same tokens
    /// once per exchange. This is the §4 trap that made a short chat report
    /// 168k.
    /// </summary>
    public long CacheReadTokens { get; set; }

    /// <summary>
    /// What the last turn carried in total — the number the composer line
    /// calls "context".
    /// </summary>
    public long ContextTokens { get; set; }

    /// <summary>
    /// What the CLI's result event reported as <c>total_cost_usd</c>. Null when
    /// the CLI reported no cost, which is normal on a subscription.
    /// </summary>
    public decimal? TotalCostUsd { get; set; }

    public bool HasData => Turns > 0;

    /// <summary>
    /// Renders the breakdown as the markdown <c>/cost</c> prints.
    ///
    /// Kept here rather than in the view model so it is testable without WPF,
    /// and so the Desktop harness and the tool window cannot drift apart.
    /// </summary>
    public string ToMarkdown()
    {
        if (!HasData)
            return "_No usage yet — send a message first._";

        var lines = new List<string>
        {
            "**Session usage**",
            "",
            "| | |",
            "|---|---|",
            $"| Turns | {Turns.ToString("N0", CultureInfo.CurrentCulture)} |",
            $"| Context (last turn) | {ContextTokens.ToString("N0", CultureInfo.CurrentCulture)} tokens |",
            $"| Input | {InputTokens.ToString("N0", CultureInfo.CurrentCulture)} |",
            $"| Output | {OutputTokens.ToString("N0", CultureInfo.CurrentCulture)} |",
            $"| Cache writes | {CacheWriteTokens.ToString("N0", CultureInfo.CurrentCulture)} |",
            $"| Cache reads (last turn) | {CacheReadTokens.ToString("N0", CultureInfo.CurrentCulture)} |",
        };

        if (TotalCostUsd.HasValue)
        {
            lines.Add($"| Cost | ${TotalCostUsd.Value.ToString("F4", CultureInfo.InvariantCulture)} |");
            lines.Add("");
            // Said plainly, because the number is misleading otherwise: on a
            // subscription the CLI still reports what the turn would have cost
            // on the API, and people read a running total beside a composer as
            // money leaving their account.
            lines.Add("_Cost is what the CLI reported for this conversation. " +
                      "On a Claude subscription it is an equivalent API price, not a charge._");
        }
        else
        {
            lines.Add("");
            lines.Add("_The CLI reported no cost for this session._");
        }

        lines.Add("");
        lines.Add("_Cache reads are the size of the cached prefix re-read on the last turn, " +
                  "not a running total — the same tokens are reported again every turn._");

        return string.Join("\n", lines);
    }
}
