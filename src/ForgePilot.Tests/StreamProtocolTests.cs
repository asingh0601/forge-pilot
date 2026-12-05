using System.Text.Json;
using ForgePilot.Services.Abstractions;
using ForgePilot.Services.ClaudeCli;
using ForgePilot.Services.ClaudeCli.Permissions;
using ForgePilot.Services.ClaudeCli.Questions;
using ForgePilot.Services.Configuration;
using ForgePilot.Services.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ForgePilot.Tests;

/// <summary>
/// The stream-json protocol: what the CLI sends and what we make of it.
///
/// Most of §4 of project-details.md lives here. These are failures that cost
/// real time to find precisely because none of them throws — a wrong key
/// reports zero, a summed cache read reports a number that is merely too
/// large, and both look like plausible output.
/// </summary>
public class StreamProtocolTests
{
    /// <summary>
    /// A chat service with nothing started. The constructor only stores its
    /// arguments; the CLI process is not launched until a message is sent, so
    /// this is safe to build in a unit test and nothing here will spawn one.
    /// </summary>
    private static ClaudeCliChatService NewService()
    {
        var options = Options.Create(new ForgePilotOptions { WorkingDirectory = "C:/nowhere" });
        var permissions = new PermissionBroker(NullLogger<PermissionBroker>.Instance);
        var questions = new UserQuestionBroker(NullLogger<UserQuestionBroker>.Instance);

        var host = new ClaudeCliProcessHost(
            options, permissions, questions, NullLogger<ClaudeCliProcessHost>.Instance);

        return new ClaudeCliChatService(
            options, new NullOutputListener(), host, NullLogger<ClaudeCliChatService>.Instance);
    }

    private sealed class NullOutputListener : IOutputListener
    {
        public void OnStepStarted(OutputItem item) { }
        public void OnStepUpdated(OutputItem item) { }
        public void OnStepCompleted(OutputItem item) { }
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static string ResultEvent(long input, long output, long cacheWrite, long cacheRead) => $$"""
        {
          "type": "result",
          "subtype": "success",
          "usage": {
            "input_tokens": {{input}},
            "output_tokens": {{output}},
            "cache_creation_input_tokens": {{cacheWrite}},
            "cache_read_input_tokens": {{cacheRead}}
          }
        }
        """;

    // ── §4: cache reads are a size, not a total ────────────────────────────

    [Fact]
    public void CacheReadsAreNotSummedAcrossTurns()
    {
        // Every turn re-reads the whole conversation prefix from cache, so the
        // same tokens are reported again on each exchange. Summing them counted
        // a short chat as 168k.
        var service = NewService();

        service.AccumulateUsage(Json(ResultEvent(input: 10, output: 20, cacheWrite: 0, cacheRead: 1000)));
        service.AccumulateUsage(Json(ResultEvent(input: 10, output: 20, cacheWrite: 0, cacheRead: 1200)));
        service.AccumulateUsage(Json(ResultEvent(input: 10, output: 20, cacheWrite: 0, cacheRead: 1400)));

        var usage = service.GetUsage();

        Assert.Equal(1400, usage.CacheReadTokens);
        Assert.NotEqual(3600, usage.CacheReadTokens);
    }

    [Fact]
    public void InputOutputAndCacheWritesDoAccumulate()
    {
        var service = NewService();

        service.AccumulateUsage(Json(ResultEvent(input: 10, output: 20, cacheWrite: 5, cacheRead: 100)));
        service.AccumulateUsage(Json(ResultEvent(input: 30, output: 40, cacheWrite: 7, cacheRead: 200)));

        var usage = service.GetUsage();

        Assert.Equal(40, usage.InputTokens);
        Assert.Equal(60, usage.OutputTokens);
        Assert.Equal(12, usage.CacheWriteTokens);
        Assert.Equal(2, usage.Turns);
    }

    [Fact]
    public void ContextIsWhatTheLastTurnCarried()
    {
        // "Context" is the size of the conversation as of the last turn, not a
        // running total of everything ever sent. Labelling a size as a total is
        // what made 168k look plausible.
        var service = NewService();

        service.AccumulateUsage(Json(ResultEvent(input: 10, output: 20, cacheWrite: 5, cacheRead: 1000)));
        service.AccumulateUsage(Json(ResultEvent(input: 11, output: 22, cacheWrite: 6, cacheRead: 2000)));

        Assert.Equal(11 + 2000 + 6 + 22, service.GetUsage().ContextTokens);
        Assert.Equal(11 + 2000 + 6 + 22, service.GetSessionTokens());
    }

    [Fact]
    public void AResultEventWithNoUsageObjectIsIgnored()
    {
        // The usage shape has changed before; a missing key must not throw
        // mid-turn, and must not count as a turn either.
        var service = NewService();

        service.AccumulateUsage(Json("""{"type":"result","subtype":"success"}"""));

        Assert.False(service.GetUsage().HasData);
        Assert.Null(service.GetSessionTokens());
    }

    [Fact]
    public void UnknownAndNegativeUsageFieldsAreIgnored()
    {
        var service = NewService();

        service.AccumulateUsage(Json("""
            {"usage":{"input_tokens":5,"something_new":42,"output_tokens":-3}}
            """));

        var usage = service.GetUsage();
        Assert.Equal(5, usage.InputTokens);
        Assert.Equal(0, usage.OutputTokens);
    }

    // ── §4: the result event's cost field is total_cost_usd ────────────────

    [Fact]
    public void ReadResultCost_ReadsTotalCostUsd()
    {
        var cost = ClaudeCliChatService.ReadResultCost(
            Json("""{"type":"result","total_cost_usd":0.0432}"""));

        Assert.Equal(0.0432m, cost);
    }

    [Fact]
    public void ReadResultCost_DoesNotFallBackToCostUsd()
    {
        // "cost_usd" is not a field the CLI sends. Accepting it would hide the
        // day it stops sending "total_cost_usd" too, which is the failure this
        // whole function exists to make loud.
        var cost = ClaudeCliChatService.ReadResultCost(
            Json("""{"type":"result","cost_usd":0.0432}"""));

        Assert.Null(cost);
    }

    [Fact]
    public void ReadResultCost_IsNullWhenTheFieldIsAbsentOrNotANumber()
    {
        Assert.Null(ClaudeCliChatService.ReadResultCost(Json("""{"type":"result"}""")));
        Assert.Null(ClaudeCliChatService.ReadResultCost(Json("""{"total_cost_usd":"0.04"}""")));
        Assert.Null(ClaudeCliChatService.ReadResultCost(Json("""{"total_cost_usd":null}""")));
    }

    // ── §4: a model that names itself is not evidence ──────────────────────

    [Theory]
    [InlineData("Please run /login", true)]
    [InlineData("You are not logged in", true)]
    [InlineData("Invalid API key", true)]
    [InlineData("OAuth token has expired", true)]
    [InlineData("API Error: 401 Unauthorized", true)]
    [InlineData("Error: file not found", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LooksLikeAuthError_MatchesTheDocumentedMessages(string? text, bool expected)
        => Assert.Equal(expected, ClaudeCliChatService.LooksLikeAuthError(text));

    // ── The init event ─────────────────────────────────────────────────────

    [Fact]
    public void ParseEnvironment_ReadsServersCommandsAndTools()
    {
        var environment = ClaudeCliChatService.ParseEnvironment(Json("""
            {
              "type": "system",
              "subtype": "init",
              "permissionMode": "manual",
              "tools": ["Read", "Write", "Bash"],
              "slash_commands": ["clear", "compact", "cost"],
              "mcp_servers": [
                {"name": "ForgePilot", "status": "connected"},
                {"name": "sentry", "status": "failed"}
              ]
            }
            """), "claude-sonnet-5", "sess-1");

        Assert.True(environment.IsKnown);
        Assert.Equal("claude-sonnet-5", environment.Model);
        Assert.Equal("sess-1", environment.CliSessionId);
        Assert.Equal("manual", environment.PermissionMode);
        Assert.Equal(3, environment.Tools.Count);
        Assert.Equal(3, environment.SlashCommands.Count);
        Assert.Equal(2, environment.McpServers.Count);
    }

    [Fact]
    public void ParseEnvironment_HidesForgePilotsOwnPermissionServer()
    {
        // It is an implementation detail, not one of the user's connectors.
        var environment = ClaudeCliChatService.ParseEnvironment(Json("""
            {"mcp_servers":[{"name":"ForgePilot","status":"connected"},
                            {"name":"sentry","status":"connected"}]}
            """), null, null);

        var user = environment.UserMcpServers.ToList();

        Assert.Single(user);
        Assert.Equal("sentry", user[0].Name);
    }

    [Fact]
    public void ParseEnvironment_AcceptsToolsAsObjects()
    {
        // The CLI has reported tools both ways.
        var environment = ClaudeCliChatService.ParseEnvironment(Json("""
            {"tools":[{"name":"Read"},{"name":"Bash"}]}
            """), null, null);

        Assert.Equal(new[] { "Read", "Bash" }, environment.Tools);
    }

    [Fact]
    public void ParseEnvironment_SurvivesAnInitEventWithNothingInIt()
    {
        var environment = ClaudeCliChatService.ParseEnvironment(Json("""{"type":"system"}"""), null, null);

        Assert.True(environment.IsKnown);
        Assert.Empty(environment.Tools);
        Assert.Empty(environment.SlashCommands);
        Assert.Empty(environment.McpServers);
    }

    [Theory]
    [InlineData("connected", true)]
    [InlineData("Connected", true)]
    [InlineData("failed", false)]
    [InlineData("needs-auth", false)]
    [InlineData("unknown", false)]
    public void McpServerHealth_FollowsTheCliSpelling(string status, bool healthy)
        => Assert.Equal(healthy, new McpServerInfo { Name = "x", Status = status }.IsHealthy);
}
