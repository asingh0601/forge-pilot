namespace ForgePilot.Services.Models;

public class SessionEntry
{
    public int Id { get; set; }
    public string Title { get; set; } = "New Session";
    public int Ordinal { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime LastActivityUtc { get; set; }

    // ── Usage, persisted after each completed turn ─────────────────────────
    // All three are nullable and all three are new: an index written before
    // these fields existed deserializes them as null, and the session list
    // simply shows no figure, exactly as it did before. Nothing reads them
    // for logic, only for display, so a null is never a problem.

    /// <summary>
    /// Cumulative USD the CLI reported for this session. Null for a session
    /// that has never completed a turn, and for every session saved before
    /// this field existed.
    ///
    /// Written on every turn so the number survives a reload. Without it the
    /// session list showed a cost for the session you had open and blanks for
    /// the rest, which read as "the others were free".
    /// </summary>
    public decimal? TotalCostUsd { get; set; }

    /// <summary>
    /// Context size as of the last completed turn — what that turn actually
    /// carried, not a sum over the conversation. See the note on
    /// <c>AccumulateUsage</c>: cache reads repeat the prefix every turn, so
    /// adding them up is wrong by an order of magnitude.
    /// </summary>
    public long? ContextTokens { get; set; }

    /// <summary>Completed turns, for the "n turns" part of the list entry.</summary>
    public int? TurnCount { get; set; }
}
