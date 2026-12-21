using FluentAssertions;
using Hall9k.Connectors.Identity;
using Hall9k.Connectors.Ledger;
using Hall9k.Connectors.Messaging;
using Hall9k.Connectors.Replication;
using Hall9k.Connectors.Trust;
using Hall9k.Daemon;
using Hall9k.Daemon.Messaging;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Handlers;
using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Tests.Fakes;
using Hall9k.Tests.TestSupport;
using Marten;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// A large catch-up answer spread over several message sweep rounds: each round reads at most the
/// responder's per-round page limit for it, so the rest of the round (later senders in the same
/// project, later projects) is not held behind the whole answer, and the loop starts the next round
/// at once while the answer is unfinished.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class MessageSweepAnswerRoundsTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string FirstRepositoryPath = "/repo-answer-rounds-first";
    private const string SecondRepositoryPath = "/repo-answer-rounds-second";
    private const string ProjectKey = "01ARZ3NDEKTSV4RRFFQ69G5FEA";
    private const string OwnerBFingerprint = "owner-b-root-fingerprint";
    private const int PageSize = 5;
    private const int MaxPagesPerRound = 2;
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private readonly PostgresFixture _postgres;
    private readonly ScopedTestHome _scopedHome = new();

    public MessageSweepAnswerRoundsTests(PostgresFixture postgres) => _postgres = postgres;

    public async Task InitializeAsync() => await _postgres.Store.Advanced.Clean.CompletelyRemoveAllAsync();

    public Task DisposeAsync()
    {
        _scopedHome.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task One_round_reads_a_later_sender_and_flushes_a_later_project_while_a_full_history_answer_is_unfinished()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(4));
        Scenario scenario = await SeedAsync(leadingUnmatchedTasks: 0, matchingTasks: 12, cts.Token);

        MessageSweepResult first = await scenario.Engine.SweepOnceAsync(cts.Token);

        await using (IQuerySession session = _postgres.Store.QuerySession())
        {
            (await session.Query<MessageDetails>()
                .AnyAsync(message => message.FromNodeId == scenario.SecondSender && message.ReceivedAt != null, cts.Token))
                .Should().BeTrue("the second sender is read in the same round, after the requester");

            MessageDetails laterProjectNote = await session.Query<MessageDetails>()
                .SingleAsync(message => message.Id == scenario.SecondProjectNoteId, cts.Token);
            laterProjectNote.SentAt.Should().NotBeNull("the later project is flushed in the same round");
            TransportReadResult onWire = await scenario.Wire.ReadSinceAsync(
                SecondRepositoryPath, scenario.NodeB, sinceSeq: 0, cts.Token);
            onWire.Envelopes.Select(envelope => envelope.Seq).Should().Contain(laterProjectNote.Seq);
        }

        Answer afterFirst = await ReadAnswerAsync(scenario, cts.Token);
        afterFirst.Batches.Should().NotBeEmpty("the round pushed the first slice of the answer");
        afterFirst.CompleteEnvelopes.Should().Be(0, "the answer is not finished after one round");
        first.AnswerInProgress.Should().BeTrue("a round that pushed part of an answer starts the next at once");
        first.JustPushed.Should().BeTrue();

        int rounds = 1;
        MessageSweepResult latest = first;
        while (latest.AnswerInProgress)
        {
            rounds.Should().BeLessThan(50, "the answer must advance every round and finish");
            latest = await scenario.Engine.SweepOnceAsync(cts.Token);
            rounds++;
        }

        rounds.Should().BeGreaterThan(2, "the lowered limits spread the answer over several rounds");
        Answer finished = await ReadAnswerAsync(scenario, cts.Token);
        finished.CompleteEnvelopes.Should().Be(1);
        finished.CompleteCount.Should().Be(finished.Batches.Count, "the count covers every round's batches");
        finished.UnavailableCount.Should().Be(0);
        finished.CompleteIsLast.Should().BeTrue("the completion is queued after the last batch");
        foreach (string body in finished.Batches)
        {
            (EventReplicationCodec.DecodeBatch(body) ?? []).Count.Should().BeLessThanOrEqualTo(EventReplicationOutbox.MaxEventsPerEnvelope);
            body.Length.Should().BeLessThanOrEqualTo(EventReplicationOutbox.MaxBytesPerEnvelope);
        }

        List<Guid> expected = await ReferenceAnswerAsync(scenario, cts.Token);
        expected.Should().NotBeEmpty();
        finished.Records.Select(record => record.OriginEventId).Should().Equal(
            expected, "every matching event is queued once, in global sequence order, across every round");

        int envelopesBefore = await CountAnswerEnvelopesAsync(scenario.RequestId, cts.Token);
        MessageSweepResult after = await scenario.Engine.SweepOnceAsync(cts.Token);
        after.AnswerInProgress.Should().BeFalse();
        (await CountAnswerEnvelopesAsync(scenario.RequestId, cts.Token)).Should().Be(
            envelopesBefore, "a finished request is answered no more");
    }

    [Fact]
    public async Task A_round_whose_pages_matched_nothing_still_starts_the_next_round_at_once()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(4));
        Scenario scenario = await SeedAsync(leadingUnmatchedTasks: 12, matchingTasks: 3, cts.Token);

        MessageSweepResult first = await scenario.Engine.SweepOnceAsync(cts.Token);

        Answer afterFirst = await ReadAnswerAsync(scenario, cts.Token);
        afterFirst.Batches.Should().BeEmpty("the round's pages hold only another project's history");
        afterFirst.UnavailableCount.Should().Be(0);
        first.AnswerInProgress.Should().BeTrue("a round that read pages of an unfinished answer starts the next at once");
    }

    [Fact]
    public async Task A_round_whose_push_failed_does_not_start_the_next_round_early_for_the_answer()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(4));
        Scenario scenario = await SeedAsync(leadingUnmatchedTasks: 0, matchingTasks: 12, cts.Token, failFlushes: true);

        MessageSweepResult first = await scenario.Engine.SweepOnceAsync(cts.Token);

        Answer afterFirst = await ReadAnswerAsync(scenario, cts.Token);
        afterFirst.Batches.Should().NotBeEmpty("the round queued a slice of the answer");
        afterFirst.CompleteEnvelopes.Should().Be(0, "the answer stopped at the per-round limit");
        first.JustPushed.Should().BeFalse();
        first.AnswerInProgress.Should().BeFalse("the push for the answer's project failed");
    }

    /// <summary>
    /// Node B holds <paramref name="leadingUnmatchedTasks"/> tasks of a project no peer shares,
    /// then <paramref name="matchingTasks"/> published tasks of the lower-id project. In that
    /// project node A has pushed a full-history request to node B and node C a note addressed to
    /// node B, and the probe lists node A first. In the higher-id project node B has a note queued
    /// and not yet sent.
    /// </summary>
    private async Task<Scenario> SeedAsync(
        int leadingUnmatchedTasks, int matchingTasks, CancellationToken cancellationToken, bool failFlushes = false)
    {
        Guid nodeA = DomainId.New();
        Guid nodeC = DomainId.New();
        FakeLedger ledger = new();
        InMemoryMessageTransport wire = new(ledger);

        NodeContext nodeB = await NodeBootstrapSeed.NewNodeAsync(_postgres.Store, cancellationToken);
        Guid[] projectIds = [DomainId.New(), DomainId.New()];
        Array.Sort(projectIds);
        (Guid firstProjectId, Guid secondProjectId) = (projectIds[0], projectIds[1]);

        foreach (Guid nodeId in new[] { nodeA, nodeC, nodeB.NodeId })
        {
            await SeedNodeFileAsync(ledger, FirstRepositoryPath, nodeId, cancellationToken);
        }

        await SeedNodeFileAsync(ledger, SecondRepositoryPath, nodeB.NodeId, cancellationToken);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            OwnerAggregate owner =
                (await session.Events.AggregateStreamAsync<OwnerAggregate>(nodeB.OwnerId, token: cancellationToken))!;
            session.Events.Append(nodeB.OwnerId, OwnerDecider.ClaimRoot(owner, OwnerBFingerprint, verified: true, Now));
            session.Events.StartStream<ProjectAggregate>(
                firstProjectId,
                ProjectDecider.Register(
                    firstProjectId, nodeB.OwnerId, DomainId.New(), "answering", FirstRepositoryPath, null, null, Now));
            session.Events.StartStream<ProjectAggregate>(
                secondProjectId,
                ProjectDecider.Register(
                    secondProjectId, nodeB.OwnerId, DomainId.New(), "later", SecondRepositoryPath, null, null, Now));
            await session.SaveChangesAsync(cancellationToken);

            Guid unsharedProjectId = DomainId.New();
            for (int i = 0; i < leadingUnmatchedTasks; i++)
            {
                StartPublishedTask(session, unsharedProjectId, nodeB.OwnerId);
                await session.SaveChangesAsync(cancellationToken);
            }

            for (int i = 0; i < matchingTasks; i++)
            {
                StartPublishedTask(session, firstProjectId, nodeB.OwnerId);
                await session.SaveChangesAsync(cancellationToken);
            }
        }

        Guid secondProjectNoteId;
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await MessageOutbox.QueueAsync(
                session, nodeB.NodeId, secondProjectId, OwnerBFingerprint, MessageAudience.Project, about: null,
                MessageKind.Note, "queued in the later project", Now, cancellationToken);
            secondProjectNoteId = (await session.Query<MessageDetails>()
                .SingleAsync(message => message.ProjectId == secondProjectId, cancellationToken)).Id;
        }

        Guid requestId = DomainId.New();
        await PushAsync(
            wire, nodeA, "owner-a-fingerprint", MessageAudience.Node(nodeB.NodeId), MessageKind.EventsRequest,
            EventReplicationCodec.EncodeRequest(new EventReplicationCodec.EventsRequestRecord(
                requestId, ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null, SinceGlobalSequence: 0)),
            cancellationToken);
        await PushAsync(
            wire, nodeC, "owner-c-fingerprint", MessageAudience.Node(nodeB.NodeId), MessageKind.Note,
            "read me in the same round", cancellationToken);

        TrustChain trustChain = new(
            new Dictionary<string, TrustedOwner>
            {
                ["owner-a-fingerprint"] = Owner("owner-a-fingerprint", nodeA),
                ["owner-c-fingerprint"] = Owner("owner-c-fingerprint", nodeC),
            },
            [],
            ProjectKey: ProjectKey);

        RequesterFirstTransport transport = new(wire, nodeA) { FailFlushes = failFlushes };
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger, PageSize, MaxPagesPerRound);
        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new FakeLedgerChainReader(trustChain),
            new MessageNodeIdentityResolver(new NodeKeyStore()),
            Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, responder),
            new EventCatchUpCoordinator());

        return new Scenario(engine, wire, nodeB.NodeId, nodeA, nodeC, firstProjectId, requestId, secondProjectNoteId);
    }

    private static TrustedOwner Owner(string fingerprint, Guid nodeId) => new(
        fingerprint, $"ssh-ed25519 AAAAFAKE {fingerprint}-root",
        [new TrustedNode(
            nodeId.ToString(), $"ssh-ed25519 AAAAFAKE{nodeId:N} test",
            NodeKeyStore.Fingerprint($"ssh-ed25519 AAAAFAKE{nodeId:N} test"), Now)]);

    private static async Task PushAsync(
        InMemoryMessageTransport wire, Guid fromNode, string fromOwner, MessageAudience to, MessageKind kind, string body,
        CancellationToken cancellationToken)
    {
        MessageEnvelopeV1 envelope = new(Seq: 1, Now, fromNode, fromOwner, to, About: null, kind, body, ProjectKey);
        await wire.FlushAsync(
            FirstRepositoryPath, fromNode, [new TransportEnvelope(1, MessageEnvelopeCodec.Encode(envelope))],
            new LedgerCommitter("peer", "peer@hall9k.local"), new LedgerSigningKey("/dev/null/peer"), cancellationToken);
    }

    private static void StartPublishedTask(IDocumentSession session, Guid projectId, Guid ownerId)
    {
        Guid taskId = DomainId.New();
        session.Events.StartStream<TaskAggregate>(
            taskId,
            TaskDecider.Add(taskId, projectId, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, Now, ownerId),
            new TaskPublished(taskId, Now, ownerId),
            new TaskAssigned(taskId, ownerId, [], Now, ownerId));
    }

    private static async Task SeedNodeFileAsync(
        FakeLedger ledger, string repositoryPath, Guid nodeId, CancellationToken cancellationToken)
    {
        string content = $"node_id: \"{nodeId}\"\npublic_key: \"ssh-ed25519 AAAAFAKE{nodeId:N} test\"\n";
        await ledger.WriteAsync(
            new LedgerWriteRequest(
                repositoryPath, $"refs/hall9k/ledger/nodes/{nodeId}", $"nodes/{nodeId}/node.yaml", content,
                ExpectedBlobId: null, "seed node file", new LedgerCommitter("seed", "seed@hall9k.local"),
                new LedgerSigningKey("/dev/null/seed")),
            cancellationToken);
    }

    /// <summary>The same request answered whole by a responder with no lowered limits, under a
    /// request id of its own, as the origin event ids it queues in order.</summary>
    private async Task<List<Guid>> ReferenceAnswerAsync(Scenario scenario, CancellationToken cancellationToken)
    {
        Guid referenceId = DomainId.New();
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger()).AnswerAsync(
                session, FirstRepositoryPath, scenario.NodeB, OwnerBFingerprint, scenario.FirstProjectId, scenario.Requester,
                new EventReplicationCodec.EventsRequestRecord(
                    referenceId, ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null, SinceGlobalSequence: 0),
                Now, trustChain: null, cancellationToken);
        }

        Answer reference = await ReadAnswerAsync(scenario with { RequestId = referenceId }, cancellationToken);
        return [.. reference.Records.Select(record => record.OriginEventId)];
    }

    private async Task<int> CountAnswerEnvelopesAsync(Guid requestId, CancellationToken cancellationToken)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        IReadOnlyList<MessageDetails> messages = await session.Query<MessageDetails>().ToListAsync(cancellationToken);
        return messages.Count(message => message.About == requestId.ToString()
            || (message.Kind == MessageKind.EventsUnavailable.Value
                && EventReplicationCodec.DecodeUnavailable(message.Body ?? "")?.RequestId == requestId));
    }

    private async Task<Answer> ReadAnswerAsync(Scenario scenario, CancellationToken cancellationToken)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        IReadOnlyList<MessageDetails> messages = await session.Query<MessageDetails>()
            .Where(message => message.FromNodeId == scenario.NodeB)
            .OrderBy(message => message.Seq)
            .ToListAsync(cancellationToken);
        string requestId = scenario.RequestId.ToString();

        List<MessageDetails> answering = [.. messages.Where(message => message.About == requestId)];
        List<string> batches = [.. answering
            .Where(message => message.Kind == MessageKind.Events.Value)
            .Select(message => message.Body ?? "")];
        List<EventReplicationCodec.EventsAnswerCompleteRecord> completes = [.. answering
            .Where(message => message.Kind == MessageKind.EventsAnswerComplete.Value)
            .Select(message => EventReplicationCodec.DecodeAnswerComplete(message.Body ?? ""))
            .OfType<EventReplicationCodec.EventsAnswerCompleteRecord>()];
        int unavailable = messages
            .Where(message => message.Kind == MessageKind.EventsUnavailable.Value)
            .Count(message => EventReplicationCodec.DecodeUnavailable(message.Body ?? "")?.RequestId == scenario.RequestId);
        bool completeIsLast = answering.Count > 0 && answering[^1].Kind == MessageKind.EventsAnswerComplete.Value;
        return new Answer(batches, completes.Count, completes.Sum(complete => complete.EnvelopeCount), unavailable, completeIsLast);
    }

    private sealed record Scenario(
        MessageSweepEngine Engine,
        InMemoryMessageTransport Wire,
        Guid NodeB,
        Guid Requester,
        Guid SecondSender,
        Guid FirstProjectId,
        Guid RequestId,
        Guid SecondProjectNoteId);

    private sealed record Answer(
        List<string> Batches, int CompleteEnvelopes, int CompleteCount, int UnavailableCount, bool CompleteIsLast)
    {
        public List<EventReplicationCodec.ReplicatedEventRecord> Records =>
            [.. Batches.SelectMany(body => EventReplicationCodec.DecodeBatch(body) ?? [])];
    }

    /// <summary>Lists the requester's outbox first in every probe, so the round reads it before any
    /// other sender whatever order the wire keeps; and can make every flush fail the way a rejected
    /// push does.</summary>
    private sealed class RequesterFirstTransport(IMessageTransport inner, Guid requester) : IMessageTransport
    {
        public bool FailFlushes { get; init; }

        public Task SendAsync(
            string repositoryPath, Guid fromNodeId, long seq, string content, LedgerCommitter committer,
            LedgerSigningKey signingKey, CancellationToken cancellationToken) =>
            inner.SendAsync(repositoryPath, fromNodeId, seq, content, committer, signingKey, cancellationToken);

        public Task FlushAsync(
            string repositoryPath, Guid fromNodeId, IReadOnlyList<TransportEnvelope> envelopes,
            LedgerCommitter committer, LedgerSigningKey signingKey, CancellationToken cancellationToken) =>
            FailFlushes
                ? throw new InvalidOperationException("push rejected for the test")
                : inner.FlushAsync(repositoryPath, fromNodeId, envelopes, committer, signingKey, cancellationToken);

        public Task<TransportReadResult> ReadSinceAsync(
            string repositoryPath, Guid senderNodeId, long sinceSeq, CancellationToken cancellationToken,
            TrustChain? trustChain = null) =>
            inner.ReadSinceAsync(repositoryPath, senderNodeId, sinceSeq, cancellationToken, trustChain);

        public async Task<IReadOnlyList<MessageOutboxTip>> ProbeAsync(
            string repositoryPath, CancellationToken cancellationToken)
        {
            IReadOnlyList<MessageOutboxTip> tips = await inner.ProbeAsync(repositoryPath, cancellationToken);
            return [.. tips.OrderBy(tip => tip.SenderNodeId == requester ? 0 : 1)];
        }

        public Task SquashAsync(
            string repositoryPath, Guid fromNodeId, IReadOnlyList<TransportEnvelope> survivors, long lowWaterMark,
            LedgerCommitter committer, LedgerSigningKey signingKey, CancellationToken cancellationToken) =>
            inner.SquashAsync(repositoryPath, fromNodeId, survivors, lowWaterMark, committer, signingKey, cancellationToken);
    }
}
