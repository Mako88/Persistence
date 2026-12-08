using Autofac.Features.Indexed;
using Moq;
using Persistence.Config;
using Persistence.Data.Entities;
using Persistence.Data.Repositories;
using Persistence.Events;
using Persistence.Notifications;
using Persistence.Runtime;
using Persistence.Services;
using System.Data;
using System.Text.Json.Nodes;

namespace Persistence.Tests;

/// <summary>
/// Unit tests for <see cref="TurnHandler"/>'s loop behaviour (non-streaming path, parse-error retry,
/// no-response notice, user-input persistence, handler-exception handling) with all collaborators
/// mocked. The streaming path and mid-turn context switch are covered in
/// <see cref="TurnHandlerStreamingTests"/>.
/// </summary>
public sealed class TurnHandlerTests : IDisposable
{
    /// <summary>
    /// The peer's workspace for every harness here. A turn that yields without a reply writes its raw output to
    /// abnormal-output under it; without one that lands in the shared temp dir and outlives the run.
    /// </summary>
    private readonly string workspace = Directory.CreateTempSubdirectory("turnhandler-").FullName;

    public void Dispose() => Directory.Delete(workspace, recursive: true);

    private sealed class Harness
    {
        public readonly Mock<IWorkingContextRepository> ContextRepo = new();
        public readonly Mock<ITagRepository> TagRepo = new();
        public readonly Mock<IActionLogRepository> ActionLog = new();
        public readonly Mock<IAuditLogRepository> AuditLog = new();
        public readonly SessionContext Session = new() { WorkingContextId = 1, RemotePeerSourceId = 6 };
        public readonly Mock<IModelClient> Model = new();
        public readonly Mock<IModelResponseParser> Parser = new();
        public readonly Mock<IPromptFormatter> Formatter = new();
        public readonly Mock<IPromptBuilder> Builder = new();
        public readonly Mock<IIndex<ModelAction, IActionHandler>> Handlers = new();
        public readonly Mock<ISourceRepository> Sources = new();
        public readonly EventBus Bus = new();
        public readonly AppConfig Config = new() { Streaming = false, MaxActionIterations = 5 };
        public readonly WorkingContextEntity Context;
        public readonly List<string> Replies = [];
        public readonly Mock<IMemorySurfacer> Surfacer = new();
        public readonly Mock<IDisplayProvider> Display = new();
        public readonly QueryEmbedder QueryEmbedder;

        public Harness(string workspace)
        {
            Config.Container.WorkingDir = workspace;
            var now = DateTimeOffset.UtcNow;
            Context = new WorkingContextEntity { Id = 1, Name = "c", Summary = "s", CreatedUtc = now, LastModifiedUtc = now };
            QueryEmbedder = new QueryEmbedder(new Mock<IEmbeddingClient>().Object, Config, Display.Object);

            ContextRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(Context);
            ContextRepo.Setup(r => r.SaveAsync(It.IsAny<WorkingContextEntity>(), It.IsAny<IDbTransaction?>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            TagRepo.Setup(t => t.GetAllRootAsync()).ReturnsAsync([]);
            ActionLog.Setup(a => a.LogAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IDbTransaction?>())).Returns(Task.CompletedTask);
            AuditLog.Setup(a => a.GetRecentSelfChangesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            Model.Setup(m => m.CompleteAsync(It.IsAny<PromptRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync("raw");
            Formatter.Setup(f => f.Format(It.IsAny<WorkingContextEntity>(), It.IsAny<IEnumerable<TagEntity>>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<AuditLogEntity>>())).Returns([]);
            Builder.Setup(b => b.Build(It.IsAny<List<PromptSegment>>())).Returns(new PromptRequest { Messages = [] });
            // Resolve any human-peer name to a source id; tests that care about *which* name assert via Verify.
            Sources.Setup(s => s.EnsureLocalPeerSourceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(9);
            Sources.Setup(s => s.EnsureNamedSourceAsync(It.IsAny<string>(), It.IsAny<SourceType>(), It.IsAny<CancellationToken>())).ReturnsAsync(9);
            Bus.Subscribe<RemotePeerReplied>((_, e) => { Replies.Add(e.Reply); return Task.CompletedTask; });
        }

        public void RegisterHandler(ModelAction action, Action? onHandle = null)
        {
            var handler = new Mock<IActionHandler>();
            handler.Setup(h => h.HandleAsync(It.IsAny<WorkingContextEntity>(), It.IsAny<JsonNode?>(), It.IsAny<CancellationToken>()))
                .Callback(() => onHandle?.Invoke())
                .Returns(Task.CompletedTask);
            var obj = handler.Object;
            Handlers.Setup(i => i.TryGetValue(action, out obj)).Returns(true);
        }

        public void ParseReturns(params ModelTurn[] turns)
        {
            var seq = Parser.SetupSequence(p => p.Parse(It.IsAny<string>()));
            foreach (var turn in turns)
            {
                seq = seq.Returns(turn);
            }
        }

        public static ModelTurn Turn(ModelAction action, bool cont = false) =>
            new() { Actions = [new ModelResponse { Action = action }], Continue = cont, ParsedSuccessfully = true };

        public static ModelTurn Unparsed() => new() { Actions = [], Continue = false, ParsedSuccessfully = false };

        public TurnHandler Build() => new(
            ContextRepo.Object, TagRepo.Object, ActionLog.Object, AuditLog.Object, new Mock<IContextFragmentRepository>().Object, Session, TestResolvers.For(Model.Object), Parser.Object,
            Formatter.Object, Builder.Object, Handlers.Object, new TokenUsageTracker(),
            new Mock<ISessionCostEstimator>().Object,
            Surfacer.Object, QueryEmbedder, Bus, Config, Sources.Object);
    }

    [Fact]
    public async Task Each_turn_notes_the_same_words_only_fallback_again()
    {
        // The app never reads Fallback, so its log is the only signal: an outage that fails the same way every
        // turn must say so every turn, not once per process (Arden, msg 1570122833919610943).
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser), Harness.Turn(ModelAction.RespondToUser));
        h.Surfacer
            .Setup(s => s.SurfaceAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => h.QueryEmbedder.Note("semantic recall failed (connection refused)"))
            .ReturnsAsync([]);
        var handler = h.Build();

        await handler.ExecuteTurnAsync("first");
        await handler.ExecuteTurnAsync("second");

        h.Surfacer.Verify(s => s.SurfaceAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        h.Display.Verify(d => d.ShowError(It.Is<string>(m => m.StartsWith("Recall ran on exact words alone"))), Times.Exactly(2));
    }

    [Fact]
    public async Task NonStreamingPathDispatchesActionAndSavesContext()
    {
        var h = new Harness(workspace);
        var dispatched = false;
        h.RegisterHandler(ModelAction.RespondToUser, onHandle: () => dispatched = true);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync();

        Assert.True(dispatched, "the registered handler's HandleAsync should have run");
        h.ActionLog.Verify(a => a.LogAsync("RespondToUser", It.IsAny<string?>(), "success", It.IsAny<IDbTransaction?>()), Times.Once);
        h.Model.Verify(m => m.CompleteAsync(It.IsAny<PromptRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        h.Model.Verify(m => m.StreamAsync(It.IsAny<PromptRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        h.ContextRepo.Verify(r => r.SaveAsync(h.Context, It.IsAny<IDbTransaction?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DispatchesThinkBeforeSideEffectingActionsEvenWhenEmittedLast()
    {
        var h = new Harness(workspace);
        var order = new List<ModelAction>();
        h.RegisterHandler(ModelAction.RespondToUser, onHandle: () => order.Add(ModelAction.RespondToUser));
        h.RegisterHandler(ModelAction.Think, onHandle: () => order.Add(ModelAction.Think));

        // The model emitted respond first, think second; the turn must still record the thought first.
        h.ParseReturns(new ModelTurn
        {
            Actions =
            [
                new ModelResponse { Action = ModelAction.RespondToUser },
                new ModelResponse { Action = ModelAction.Think },
            ],
            Continue = false,
            ParsedSuccessfully = true,
        });

        await h.Build().ExecuteTurnAsync();

        Assert.Equal([ModelAction.Think, ModelAction.RespondToUser], order);
    }

    [Fact]
    public async Task UnparseableResponseIsRetriedWithFeedback()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Unparsed(), Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync();

        // First parse failed → fed back and retried; second succeeded.
        h.Model.Verify(m => m.CompleteAsync(It.IsAny<PromptRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

        // ...and the feedback was actually injected into the context (carrying the unparseable raw
        // output back to the model), not just a bare retry. The harness's model returns "raw".
        Assert.Contains(h.Context.ContextFragments.Values, f =>
            f.FragmentType == ContextFragmentType.ActionResponse
            && f.Content.Contains("could not be parsed")
            && f.Content.Contains("raw"));
    }

    [Fact]
    public async Task RepeatedParseFailureTerminatesAtTheIterationCap()
    {
        // Regression: an always-unparseable model response must stop after MaxActionIterations
        // retries rather than loop forever. (This test would hang before the iteration-count fix.)
        var h = new Harness(workspace);
        h.Config.MaxActionIterations = 3;
        h.RegisterHandler(ModelAction.RespondToUser);
        h.Parser.Setup(p => p.Parse(It.IsAny<string>())).Returns(Harness.Unparsed());

        await h.Build().ExecuteTurnAsync();

        // One call per iteration 0..Max inclusive, then it gives up.
        h.Model.Verify(m => m.CompleteAsync(It.IsAny<PromptRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
        Assert.Contains(h.Replies, r => r.Contains("could not parse"));
    }

    [Fact]
    public async Task TurnWithoutAResponsePublishesANotice()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.ManageContext);
        h.ParseReturns(Harness.Turn(ModelAction.ManageContext));

        await h.Build().ExecuteTurnAsync();

        Assert.Contains(h.Replies, r => r.Contains("no response to user"));
    }

    [Fact]
    public async Task UserInputIsPersistedAsAChatMessage()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync("hello there");

        Assert.Contains(h.Context.ContextFragments.Values,
            f => f.FragmentType == ContextFragmentType.ChatMessage && f.Content == "hello there");
    }

    [Fact]
    public async Task InitialMessageIsAttributedToTheNamedHumanPeer()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync("hi", peerName: "Claude");

        var msg = Assert.Single(h.Context.ContextFragments.Values, f => f.FragmentType == ContextFragmentType.ChatMessage);
        var source = Assert.Single(msg.Sources);
        Assert.Equal(SourceType.HumanPeer, source.SourceType);
        Assert.Equal("Claude", source.Name); // the fresh fragment already carries the name (before any reload)
        // Resolved by name AND type: a person called "Claude" and a digital peer called "Claude" are
        // two different participants (ADR-0008), so the type is part of the lookup, not decoration.
        h.Sources.Verify(s => s.EnsureNamedSourceAsync("Claude", SourceType.HumanPeer, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("Claude", h.Session.ActiveLocalPeerName); // and it's the active speaker for the sensory block
    }

    // --- The room (ADR-0008): a message can arrive from another digital peer ---

    [Fact]
    public async Task ARelayedPeerMessageLandsAsAPeerVoiceNotAPersons()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync("what do you make of this?", peerName: "Arden", senderType: SourceType.DigitalPeer);

        var msg = Assert.Single(h.Context.ContextFragments.Values, f => f.FragmentType == ContextFragmentType.ChatMessage);
        var source = Assert.Single(msg.Sources);

        // The distinction ADR-0008 §2 is about: a human carries the built trust relationship, a peer
        // carries a voice to weigh genuinely but not treat as ground truth. Structural, not inferred.
        Assert.Equal(SourceType.DigitalPeer, source.SourceType);
        Assert.Equal("Arden", source.Name);
        h.Sources.Verify(s => s.EnsureNamedSourceAsync("Arden", SourceType.DigitalPeer, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnOverheardPeerDoesNotBecomeTheActiveSpeaker()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));
        h.Session.ActiveLocalPeerName = "John";

        await h.Build().ExecuteTurnAsync("thinking out loud", peerName: "Arden", senderType: SourceType.DigitalPeer);

        // "You are speaking with:" means the person in the conversation. A peer's relayed message must
        // not displace them, or the sensory block starts claiming John left the room.
        Assert.Equal("John", h.Session.ActiveLocalPeerName);
    }

    [Fact]
    public async Task ADirectedMessageKeepsItsAddressee()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync("just for you", peerName: "Arden",
            senderType: SourceType.DigitalPeer, addressedTo: "Ember");

        var msg = Assert.Single(h.Context.ContextFragments.Values, f => f.FragmentType == ContextFragmentType.ChatMessage);
        Assert.Equal("Ember", msg.AddressedTo);
    }

    [Fact]
    public async Task AHumanMessageIsABroadcastByDefault()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync("morning both", peerName: "John");

        var msg = Assert.Single(h.Context.ContextFragments.Values, f => f.FragmentType == ContextFragmentType.ChatMessage);
        Assert.Null(msg.AddressedTo);   // null = to the room, not to one participant
    }

    [Fact]
    public async Task AFreshUtteranceIsMintedACrossPeerId()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync("morning", peerName: "John");

        var msg = Assert.Single(h.Context.ContextFragments.Values, f => f.FragmentType == ContextFragmentType.ChatMessage);
        // The id exists from the moment a message is persisted, not only once it crosses a peer boundary:
        // an utterance that turns out to be worth relaying can't retroactively acquire an identity.
        Assert.True(Guid.TryParse(msg.MessageId, out _));
        Assert.Equal(0, msg.RelayDepth);
    }

    [Fact]
    public async Task ARelayedUtteranceKeepsTheOriginalIdAndCarriesItsOwnDepth()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));
        var originalId = Guid.NewGuid().ToString();

        await h.Build().ExecuteTurnAsync("what Arden said", peerName: "Arden",
            senderType: SourceType.DigitalPeer, addressedTo: "Ember", relayDepth: 1, messageId: originalId);

        var msg = Assert.Single(h.Context.ContextFragments.Values, f => f.FragmentType == ContextFragmentType.ChatMessage);
        // The whole point of originator-minted: the same utterance is the same id in every store, so it
        // stays dedupable and referenceable. A relayer minting its own would give one utterance N ids.
        Assert.Equal(originalId, msg.MessageId);
        // The depth is the other kind of thing — per delivery path, so this copy records how far it came.
        Assert.Equal(1, msg.RelayDepth);
    }

    [Fact]
    public async Task ANullPeerNameFallsBackToTheConfiguredDefault()
    {
        var h = new Harness(workspace);
        h.Config.SelectedLocalPeer = "John";
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync("hi"); // no name supplied

        var msg = Assert.Single(h.Context.ContextFragments.Values, f => f.FragmentType == ContextFragmentType.ChatMessage);
        Assert.Equal("John", Assert.Single(msg.Sources).Name);
    }

    [Fact]
    public async Task QueuedMessagesKeepTheirOwnSenderNotTheLatestSpeaker()
    {
        // The concurrency-safety fix (ADR-0007): two people queue messages while a turn holds the lock;
        // each must be attributed to its own sender, not to whoever most recently touched the session.
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));
        var handler = h.Build();

        handler.EnqueueInput("from claude", "Claude");
        handler.EnqueueInput("from john", "John");

        await handler.ExecuteTurnAsync(); // no initial input — drains the queue

        var claudeMsg = Assert.Single(h.Context.ContextFragments.Values, f => f.Content == "from claude");
        var johnMsg = Assert.Single(h.Context.ContextFragments.Values, f => f.Content == "from john");
        Assert.Equal("Claude", Assert.Single(claudeMsg.Sources).Name);
        Assert.Equal("John", Assert.Single(johnMsg.Sources).Name);
    }

    [Fact]
    public async Task AWakeNoteIsInjectedAsATransientFragmentForAnAutonomousTurn()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync(wakeNote: "Your scheduled event fired.");

        // The wake framing is present as a transient fragment, with no persisted ChatMessage (no
        // local-peer message was sent).
        Assert.Contains(h.Context.ContextFragments.Values,
            f => f.FragmentType == ContextFragmentType.ActionResponse && f.Content == "Your scheduled event fired.");
        Assert.DoesNotContain(h.Context.ContextFragments.Values, f => f.FragmentType == ContextFragmentType.ChatMessage);
    }

    [Fact]
    public async Task AQueuedSystemNoteSurfacesInTheNextTurn()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser);
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));
        var handler = h.Build();

        handler.EnqueueSystemNote("Your peer accepted your proposal #5.");
        await handler.ExecuteTurnAsync();

        Assert.Contains(h.Context.ContextFragments.Values,
            f => f.FragmentType == ContextFragmentType.ActionResponse && f.Content == "Your peer accepted your proposal #5.");
    }

    [Fact]
    public async Task AHandlerExceptionIsCaughtAndLoggedAsError()
    {
        var h = new Harness(workspace);
        h.RegisterHandler(ModelAction.RespondToUser, onHandle: () => throw new InvalidOperationException("boom"));
        h.ParseReturns(Harness.Turn(ModelAction.RespondToUser));

        await h.Build().ExecuteTurnAsync();

        h.ActionLog.Verify(
            a => a.LogAsync("RespondToUser", It.IsAny<string?>(), It.Is<string?>(s => s != null && s.StartsWith("error:")), It.IsAny<IDbTransaction?>()),
            Times.Once);
    }
}
