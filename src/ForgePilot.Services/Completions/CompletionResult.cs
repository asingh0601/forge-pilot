namespace ForgePilot.Services.Completions;

/// <summary>
/// How a completion request ended.
///
/// <para>Separating these is not cosmetic. A provider that reports only
/// <c>string?</c> collapses "the model looked and had nothing to add" into the
/// same value as "we gave up waiting", and two things downstream need to tell
/// them apart: the cache, which may remember a decline but must never remember
/// a timeout, and the status bar, which was telling users "no suggestion" when
/// the truth was that the request never finished.</para>
/// </summary>
public enum CompletionStatus
{
    /// <summary>Text came back and is worth showing.</summary>
    Suggested,

    /// <summary>
    /// The model answered and the answer was empty. A real result: the caret
    /// was somewhere with nothing to add, and asking again will say the same.
    /// </summary>
    Declined,

    /// <summary>
    /// The request ran out of time. Says nothing about the caret, so it must
    /// not be cached and must not be reported as "no suggestion".
    /// </summary>
    TimedOut,

    /// <summary>The CLI exited, could not start, or reported an error result.</summary>
    Failed,

    /// <summary>
    /// A request was already in flight. The caret has moved on, so queueing
    /// would only produce a stale suggestion late.
    /// </summary>
    Busy,

    /// <summary>The caller cancelled — the user kept typing.</summary>
    Cancelled,
}

/// <summary>
/// A completion, plus why it turned out the way it did.
/// </summary>
public readonly struct CompletionResult
{
    private CompletionResult(string? text, CompletionStatus status)
    {
        Text = text;
        Status = status;
    }

    /// <summary>The text to insert, non-empty only when <see cref="Status"/> is Suggested.</summary>
    public string? Text { get; }

    public CompletionStatus Status { get; }

    /// <summary>True when there is text worth showing.</summary>
    public bool HasText => Status == CompletionStatus.Suggested && !string.IsNullOrEmpty(Text);

    /// <summary>
    /// True when this outcome describes the caret rather than the plumbing, and
    /// so may be remembered for that caret.
    /// </summary>
    public bool IsCacheable =>
        Status is CompletionStatus.Suggested or CompletionStatus.Declined;

    public static CompletionResult Suggested(string text) =>
        new(text, CompletionStatus.Suggested);

    public static CompletionResult Declined() => new(null, CompletionStatus.Declined);
    public static CompletionResult TimedOut() => new(null, CompletionStatus.TimedOut);
    public static CompletionResult Failed() => new(null, CompletionStatus.Failed);
    public static CompletionResult Busy() => new(null, CompletionStatus.Busy);
    public static CompletionResult Cancelled() => new(null, CompletionStatus.Cancelled);

    /// <summary>
    /// Text when there is some, otherwise null — for callers that genuinely
    /// only care whether something came back.
    /// </summary>
    public string? TextOrNull => HasText ? Text : null;
}
