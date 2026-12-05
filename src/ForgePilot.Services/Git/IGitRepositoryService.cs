using System.Threading;
using System.Threading.Tasks;

namespace ForgePilot.Services.Git;

/// <summary>
/// Reads the working directory's git state for the repo bar above the composer.
///
/// Read-only by design. The bar reports where the conversation is working and
/// offers a link to open a pull request in a browser; it never commits,
/// pushes, checks out or stages anything. Every mutation of the repository
/// stays with the agent, where it goes through the permission banner like any
/// other tool call — a button on the chrome that quietly rewrote the user's
/// tree would sit outside that pipeline entirely.
/// </summary>
public interface IGitRepositoryService
{
    /// <summary>
    /// Takes a reading. Never throws: a working directory that is not a
    /// repository, a missing git, or a command that times out all come back as
    /// <see cref="GitRepositoryInfo.IsRepository"/> false or as zeroed counts.
    /// </summary>
    Task<GitRepositoryInfo> ReadAsync(CancellationToken cancellationToken = default);
}
