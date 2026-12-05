namespace ForgePilot.Services.Models;

/// <summary>
/// A session whose transcript contains the search query, with the piece of text
/// that matched.
///
/// The snippet is what makes content search usable rather than merely
/// functional: without it the list shows a session whose title has nothing to
/// do with what you typed, and you have to open it to find out why it is there.
/// </summary>
public sealed class TranscriptMatch
{
    public int SessionId { get; set; }

    /// <summary>
    /// A short span of the matching message with the surrounding words, already
    /// collapsed to one line. Never null; empty only if the match came from a
    /// field that turned out to be blank.
    /// </summary>
    public string Snippet { get; set; } = "";
}
