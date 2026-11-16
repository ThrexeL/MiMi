using MiMi.Agents;
using MiMi.AgentCli;
using MiMi.Bridge;
using System.Text.Json;
using Xunit;

namespace MiMi.Tests;

public class ExternalAgentRelayTests
{
    private static string Status(string json) => json;

    [Fact]
    public void Parse_CarriesTheBotNameInTheProviderKey()
    {
        var update = ExternalAgentRelay.Parse(Status("""
            {"bot":"WorkerA","state":"working","session":"thread-1","message":"Reviewing MiMi"}
            """));
        Assert.NotNull(update);
        Assert.Equal("externalagent:WorkerA", update!.Provider);
        Assert.Equal("thread-1", update.SessionId);
        Assert.Equal(AgentEventTypes.ToolStarted, update.Type);
    }

    [Theory]
    [InlineData("working", AgentEventTypes.ToolStarted)]
    [InlineData("waiting", AgentEventTypes.WaitingForInput)]
    [InlineData("finished", AgentEventTypes.TurnFinished)]
    [InlineData("failed", AgentEventTypes.Failed)]
    [InlineData("stopped", AgentEventTypes.Interrupted)]
    public void Parse_MapsEveryStateOntoAnExistingEventType(string state, string expected)
    {
        var update = ExternalAgentRelay.Parse($$"""{"bot":"Echo","state":"{{state}}"}""");
        Assert.Equal(expected, update!.Type);
    }

    [Fact]
    public void Parse_RejectsMalformedAndUnknownInput()
    {
        Assert.Null(ExternalAgentRelay.Parse(""));
        Assert.Null(ExternalAgentRelay.Parse("not json"));
        Assert.Null(ExternalAgentRelay.Parse("[]"));
        Assert.Null(ExternalAgentRelay.Parse("""{"bot":"WorkerA","state":"exploded"}"""));
        Assert.Null(ExternalAgentRelay.Parse("""{"state":"working"}"""));
        // An approval can never travel through the display-only channel.
        Assert.Null(ExternalAgentRelay.Parse("""{"bot":"WorkerA","state":"approval_requested"}"""));
    }

    [Fact]
    public void Parse_FlattensNamesSoALabelCannotBreak()
    {
        var update = ExternalAgentRelay.Parse("""{"bot":"Pa\ttch\nTeam","state":"working"}""");
        Assert.Equal("externalagent:Pa tch Team", update!.Provider);
        Assert.DoesNotContain('\n', update.Provider);
    }

    [Fact]
    public void Parse_ClampsALongBotNameToFitTheProviderField()
    {
        var update = ExternalAgentRelay.Parse(
            $$"""{"bot":"{{new string('x', 200)}}","state":"working"}""");
        // AgentEvent.Normalize caps provider at 40 characters.
        var ev = AgentEvent.Normalize(ExternalAgentRelay.ToEvent(update!), out var error);
        Assert.Null(error);
        Assert.NotNull(ev);
        Assert.True(ev!.Provider.Length <= 40);
    }

    [Fact]
    public void Parse_DefaultsAnUnnamedSessionToTheBot()
    {
        var update = ExternalAgentRelay.Parse("""{"bot":"Momo","state":"working"}""");
        Assert.Equal("Momo", update!.SessionId);
    }

    [Fact]
    public void Display_ShowsTheBotNameNotTheProviderKey()
    {
        Assert.Equal("WorkerA", ProviderNames.Display("externalagent:WorkerA"));
        Assert.Equal("External Agent", ProviderNames.Display("externalagent"));
        Assert.Equal("External Agent", ProviderNames.Display("externalagent:"));
        Assert.True(ProviderNames.IsExternalAgent("externalagent:WorkerA"));
        Assert.True(ProviderNames.IsExternalAgent("externalagent"));
        Assert.False(ProviderNames.IsExternalAgent("codex"));
        Assert.Equal("WorkerA", ProviderNames.BotName("externalagent:WorkerA"));
        Assert.Equal("", ProviderNames.BotName("thursday"));
    }

    [Fact]
    public void ToEvent_TitlesNameTheBot()
    {
        var update = ExternalAgentRelay.Parse("""{"bot":"WorkerF","state":"finished"}""")!;
        var ev = ExternalAgentRelay.ToEvent(update);
        Assert.Equal("WorkerF finished", ev.Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_SendsOneEventOverTheAuthenticatedPipe(bool requireAck)
    {
        var bus = new AgentEventBus();
        using var approvals = new ApprovalStore();
        var token = new string('b', 64);
        await using var server = new NamedPipeAgentBridge(bus, approvals, token,
            pipeName: "mimi-externalagent-test-" + Guid.NewGuid().ToString("N"));
        var received = new TaskCompletionSource<AgentEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.Subscribe(ev => received.TrySetResult(ev));
        server.Start();

        var input = new StringReader("""{"bot":"WorkerA","state":"working","session":"t1","message":"Reviewing","sequence":42,"timestamp":"2020-01-01T12:00:00Z"}""");
        var exit = await ExternalAgentRelay.RunAsync(input,
            () => BridgeClient.ConnectAsync(TimeSpan.FromSeconds(1), "test", server.PipeName, token),
                        requireAck: requireAck);

        Assert.Equal(0, exit);
        var ev = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("externalagent:WorkerA", ev.Provider);
        Assert.Equal(AgentEventTypes.ToolStarted, ev.Type);
        Assert.Equal("t1", ev.SessionId);
        Assert.Equal("42", ev.Metadata["sequence"]);
        Assert.Equal(new DateTimeOffset(2020, 1, 1, 12, 0, 0, TimeSpan.Zero), ev.TimestampUtc);
        Assert.Equal("2020-01-01T12:00:00.0000000+00:00", ev.Metadata["sender_timestamp"]);
        // Display-only: no approval may be created by a status update.
        Assert.Empty(approvals.Pending);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task RunAsync_DeliveryOutageFailsOnlyWhenAckRequired(bool requireAck, int expectedExit)
    {
        // No server: legacy callers stay non-failing; opt-in senders can retry.
        var exit = await ExternalAgentRelay.RunAsync(
            new StringReader("""{"bot":"WorkerA","state":"working"}"""),
            () => BridgeClient.ConnectAsync(TimeSpan.FromMilliseconds(200), "test",
                "mimi-absent-" + Guid.NewGuid().ToString("N"), new string('c', 64)),
            requireAck: requireAck);
        Assert.Equal(expectedExit, exit);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task RunAsync_MissingEventAckFailsOnlyWhenRequired(bool requireAck, int expectedExit)
    {
        var bus = new AgentEventBus();
        using var approvals = new ApprovalStore();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = bus.Subscribe(_ =>
        {
            entered.TrySetResult();
            try { release.Wait(TimeSpan.FromSeconds(10)); }
            finally { completed.TrySetResult(); }
        });
        var token = new string('d', 64);
        await using var server = new NamedPipeAgentBridge(bus, approvals, token,
            pipeName: "mimi-no-event-ack-" + Guid.NewGuid().ToString("N"));
        server.Start();
        var diagnostics = new StringWriter();
        try
        {
            var delivery = ExternalAgentRelay.RunAsync(
                new StringReader("""{"bot":"WorkerA","state":"finished"}"""),
                () => BridgeClient.ConnectAsync(TimeSpan.FromSeconds(1), "test", server.PipeName, token),
                requireAck: requireAck, diagnostics: diagnostics);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(expectedExit, await delivery.WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.Contains("status not shown (", diagnostics.ToString());
            Assert.DoesNotContain("WorkerA", diagnostics.ToString());
        }
        finally
        {
            release.Set();
            if (entered.Task.IsCompleted)
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task RunAsync_InvalidPayloadFailsOnlyWhenAckRequired(bool requireAck, int expectedExit)
    {
        var diagnostics = new StringWriter();
        var connected = false;
        var exit = await ExternalAgentRelay.RunAsync(
            new StringReader("""{"bot":"PRIVATE_BOT","state":"invalid","message":"PRIVATE_MESSAGE"}"""),
            () => { connected = true; throw new InvalidOperationException(); },
            requireAck: requireAck, diagnostics: diagnostics);
        Assert.Equal(expectedExit, exit);
        Assert.False(connected);
        Assert.Contains("status rejected (invalid_state)", diagnostics.ToString());
        Assert.DoesNotContain("PRIVATE", diagnostics.ToString());
    }

    [Fact]
    public void Session_AppearsAsAwaitingApprovalOnlyThroughRealApprovals()
    {
        using var manager = new AgentSessionManager();
        var update = ExternalAgentRelay.Parse("""{"bot":"WorkerA","state":"waiting","session":"t1"}""")!;
        manager.Apply(ExternalAgentRelay.ToEvent(update));
        var session = manager.Get("externalagent:WorkerA", "t1")!;
        // "waiting" is the bot asking for input, not a MiMi approval card.
        Assert.Equal(SessionActivity.WaitingForInput, session.State);
        Assert.Empty(session.PendingApprovalIds);
    }
}