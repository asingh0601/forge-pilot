using ForgePilot.Services.Models;

namespace ForgePilot.Services.Abstractions;

public interface ISessionStore
{
    // Workspace
    Task<bool> WorkspaceExistsAsync(string folderPath);
    Task EnsureWorkspaceAsync(string folderPath);
    string GetWorkspaceId(string folderPath);

    // Session index
    Task<IReadOnlyList<SessionEntry>> GetSessionIndexAsync(string folderPath);
    Task<SessionEntry> CreateSessionAsync(string folderPath, string title);
    Task UpdateSessionAsync(string folderPath, SessionEntry entry);
    Task DeleteSessionAsync(string folderPath, int sessionId);
    Task DeleteSessionsOlderThanAsync(string folderPath, int days);

    // Messages
    Task<IReadOnlyList<PersistedMessage>> GetMessagesAsync(string folderPath, int sessionId);
    Task SaveMessagesAsync(string folderPath, int sessionId, IReadOnlyList<PersistedMessage> messages);
    Task AppendMessageAsync(string folderPath, int sessionId, PersistedMessage message);

    /// <summary>
    /// Ids of the sessions in this workspace whose transcript contains
    /// <paramref name="query"/>, matched case-insensitively against message
    /// text — not against the raw JSON, which would match field names and
    /// report every session for a query like "type".
    ///
    /// Exists so a past session can be found by what was said in it. Titles are
    /// generated from the first message, so searching titles finds a session
    /// only if you remember how it opened.
    /// </summary>
    Task<IReadOnlyCollection<TranscriptMatch>> SearchTranscriptsAsync(
        string folderPath, string query, CancellationToken cancellationToken = default);

    // AI conversation history
    Task<string?> GetConversationHistoryAsync(string folderPath, int sessionId);
    Task SaveConversationHistoryAsync(string folderPath, int sessionId, string historyJson);
}
