using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ForgePilot.Services.ClaudeCli.Permissions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ForgePilot.Tests;

/// <summary>
/// The broker decides what the agent is allowed to do, so its edges are the
/// ones worth pinning down: a request that is auto-allowed when it should have
/// prompted is a security problem, and one that hangs is a dead session.
/// </summary>
public class PermissionBrokerTests
{
    private static PermissionBroker NewBroker()
        => new(NullLogger<PermissionBroker>.Instance);

    private static PermissionRequest Request(string id, string tool, string inputJson = "{\"a\":1}")
        => new(id, tool, JsonDocument.Parse(inputJson).RootElement);

    [Fact]
    public async Task ARememberedToolIsAllowedWithoutPrompting()
    {
        var broker = NewBroker();
        var prompted = false;
        broker.PermissionRequested += _ => prompted = true;

        broker.AlwaysAllowTool("Read");

        var decision = await broker.SubmitAsync(Request("1", "Read"), CancellationToken.None);

        Assert.Equal(PermissionBehavior.Allow, decision.Behavior);
        Assert.False(prompted);
    }

    [Fact]
    public async Task RememberingIsCaseInsensitive()
    {
        // The CLI's casing for a tool name is not something to depend on.
        var broker = NewBroker();
        broker.AlwaysAllowTool("read");

        var decision = await broker.SubmitAsync(Request("1", "Read"), CancellationToken.None);

        Assert.Equal(PermissionBehavior.Allow, decision.Behavior);
    }

    [Fact]
    public async Task RememberingOneToolDoesNotAllowAnother()
    {
        var broker = NewBroker();
        broker.AlwaysAllowTool("Read");

        PermissionRequest? seen = null;
        broker.PermissionRequested += r => seen = r;

        var pending = broker.SubmitAsync(Request("1", "Bash"), CancellationToken.None);

        Assert.NotNull(seen);
        Assert.Equal("Bash", seen!.ToolName);
        Assert.False(pending.IsCompleted);

        broker.Resolve("1", PermissionDecision.Deny("no"));
        Assert.Equal(PermissionBehavior.Deny, (await pending).Behavior);
    }

    [Fact]
    public async Task AnAutoAllowedRequestCarriesTheOriginalInputBack()
    {
        // The MCP protocol wants the (possibly edited) input echoed with an
        // allow; dropping it would hand the CLI an empty tool call.
        var broker = NewBroker();
        broker.AlwaysAllowTool("Read");

        var decision = await broker.SubmitAsync(
            Request("1", "Read", "{\"file_path\":\"a.cs\"}"), CancellationToken.None);

        Assert.Contains("a.cs", decision.UpdatedInputJson);
    }

    [Fact]
    public async Task ADuplicateRequestIdIsDenied()
    {
        // Two live requests under one id would make Resolve ambiguous, and the
        // loser would wait forever.
        var broker = NewBroker();

        var first = broker.SubmitAsync(Request("same", "Bash"), CancellationToken.None);
        var second = await broker.SubmitAsync(Request("same", "Bash"), CancellationToken.None);

        Assert.Equal(PermissionBehavior.Deny, second.Behavior);
        Assert.False(first.IsCompleted);

        broker.Resolve("same", PermissionDecision.Allow("{}"));
        Assert.Equal(PermissionBehavior.Allow, (await first).Behavior);
    }

    [Fact]
    public async Task CancellingTheTokenDeniesRatherThanHanging()
    {
        // The MCP child blocks on this call. If the CLI is torn down before the
        // user answers, something has to complete the task or the helper waits
        // for the rest of the process's life.
        var broker = NewBroker();
        using var cts = new CancellationTokenSource();

        var pending = broker.SubmitAsync(Request("1", "Bash"), cts.Token);
        cts.Cancel();

        var decision = await pending;
        Assert.Equal(PermissionBehavior.Deny, decision.Behavior);
    }

    [Fact]
    public async Task CancelAllPendingDeniesEverythingInFlight()
    {
        var broker = NewBroker();

        var a = broker.SubmitAsync(Request("a", "Bash"), CancellationToken.None);
        var b = broker.SubmitAsync(Request("b", "Write"), CancellationToken.None);

        broker.CancelAllPending();

        Assert.Equal(PermissionBehavior.Deny, (await a).Behavior);
        Assert.Equal(PermissionBehavior.Deny, (await b).Behavior);
    }

    [Fact]
    public async Task StoppingForgetsRememberedTools()
    {
        // Stop is the user pulling the handbrake. Keeping tools pre-approved
        // across it would be the opposite of what they asked for.
        var broker = NewBroker();
        broker.AlwaysAllowTool("Bash");

        broker.CancelAllPending();

        var prompted = false;
        broker.PermissionRequested += _ => prompted = true;

        var pending = broker.SubmitAsync(Request("1", "Bash"), CancellationToken.None);

        Assert.True(prompted);
        Assert.False(pending.IsCompleted);

        broker.Resolve("1", PermissionDecision.Deny("no"));
        await pending;
    }

    [Fact]
    public void ResolvingAnUnknownIdIsIgnored()
    {
        // The MCP helper can retry after a timeout; a stray resolve must not
        // bring the session down.
        var broker = NewBroker();
        broker.Resolve("never-seen", PermissionDecision.Allow("{}"));
    }

    [Fact]
    public async Task AThrowingPromptHandlerDoesNotFailTheRequest()
    {
        // The handler is UI code. A binding error in a banner must not take
        // the permission pipeline with it.
        var broker = NewBroker();
        broker.PermissionRequested += _ => throw new InvalidOperationException("banner blew up");

        var pending = broker.SubmitAsync(Request("1", "Bash"), CancellationToken.None);

        Assert.False(pending.IsFaulted);

        broker.Resolve("1", PermissionDecision.Allow("{}"));
        Assert.Equal(PermissionBehavior.Allow, (await pending).Behavior);
    }
}
