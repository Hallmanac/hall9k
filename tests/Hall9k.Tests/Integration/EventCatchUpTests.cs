using FluentAssertions;
using Hall9k.Cli.Commands;
using Hall9k.Connectors.Identity;
using Hall9k.Connectors.Ledger;
using Hall9k.Connectors.Messaging;
using Hall9k.Connectors.Replication;
using Hall9k.Connectors.Trust;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.PrReviewPreflight;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Infrastructure.Extensions;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Infrastructure.Persistence;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using JasperFx;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Weasel.Core;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// Idea 202383dc, M2b, task 9408d525: a node that finds a numeric gap in a sender's own outbox
/// sequence, or has no local history for a project at all, asks a peer for the events it lacks, and
/// a peer answers from what it holds — forwarding another node's own events with origin and event
/// id intact, never fabricating them. Driven entirely through the seam — a shared
/// <see cref="InMemoryMessageTransport"/> and <see cref="FakeLedger"/>, never a real repository
/// (Brian's 2026-09-13 testing rule) — with up to three genuinely separate Marten stores standing in
/// for three nodes on the identical Postgres container, the pattern <see cref="EventReplicationTests"/>
/// already established.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class EventCatchUpTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string RepositoryPath = "/repo-shared-catchup";
    private const string BuildVersion = "0.10.31";
    private static readonly DateTimeOffset Now = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);

    private readonly PostgresFixture _postgres;

    public EventCatchUpTests(PostgresFixture postgres) => _postgres = postgres;

    public async Task InitializeAsync() => await _postgres.Store.Advanced.Clean.CompletelyRemoveAllAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private DocumentStore OpenStore(string schemaName) => DocumentStore.For(opts =>
    {
        opts.Connection(_postgres.ConnectionString);
        opts.DatabaseSchemaName = schemaName;
        opts.ConfigureHall9k(AutoCreate.All);
    });

    /// <summary>
    /// The round trip criterion M2b's own acceptance list names first: a numeric gap in the sender's
    /// own outbox sequence is detected (<see cref="EventReplicationReadResult.StalledAtSeq"/>), a
    /// gap-fill request goes to a ranked peer, and that peer — who happened to read the missing
    /// content directly from the origin before it was lost — answers from what it holds, with the
    /// origin node's own identity preserved rather than the answering peer's.
    /// </summary>
    [Fact]
    public async Task A_gap_is_detected_and_filled_from_a_peer_who_already_held_the_missing_events()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeC = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        await SeedNodeFileAsync(ledger, nodeC, cts.Token);
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationOutbox replicationOutbox = new(new ReplicationProjectResolver());
        EventReplicationInbox replicationInbox = new(transport);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");
        (LedgerCommitter committerC, LedgerSigningKey signingKeyC) = Signing("node-c");
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");

        await using DocumentStore storeC = OpenStore("event_catchup_gap_node_c");
        await using DocumentStore storeB = OpenStore("event_catchup_gap_node_b");

        // Node C answers the gap-fill request below, so its own store needs its own Node stream
        // registered first, and its own switch-on point established EARLY — before it ever applies
        // anything — so everything it later applies by replication counts as post-switch-on:
        // EventCatchUpResponder.AnswerAsync now reads that same point (independent pre-PR review,
        // cycle 1, conformance lens, high) the identical way an ordinary outbox flush already
        // requires it, and establishing it late (only once the responder itself first runs, well
        // after content already arrived) would wrongly exclude everything node C is about to forward.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeC, new NodeRegistered(nodeC, ownerId, "node-c", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeC, Now, cts.Token);
        }

        // Node A: register, switch replication on, then publish task1 — landing at seq 1 on its own outbox.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            // MachineName must be this real process's own Environment.MachineName: EventOriginStampingListener
            // (the origin stamp every appended event carries) resolves "which node produced this" by
            // matching NodeDetails.MachineName against the live process's own machine name, never the
            // node's own id or a caller-supplied label.
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, Environment.MachineName, "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await replicationOutbox.QueuePendingAsync(session, nodeA, projectId, "owner-a-fingerprint", Now, cts.Token);
        }

        Guid task1Id = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(1), cts.Token);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await replicationOutbox.QueuePendingAsync(session, nodeA, projectId, "owner-a-fingerprint", Now.AddSeconds(2), cts.Token);
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(2), cts.Token);
        }

        // Node C reads node A's outbox in full, before anything is lost, and holds a real copy of
        // task1's events with node A's own origin preserved.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventReplicationReadResult firstRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeC, "owner-c-fingerprint", Now.AddSeconds(3),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            firstRead.EventsApplied.Should().BeGreaterThan(0);
        }

        // Node A then publishes task2 — a second envelope, at seq 2.
        Guid task2Id = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(4), cts.Token);
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await replicationOutbox.QueuePendingAsync(session, nodeA, projectId, "owner-a-fingerprint", Now.AddSeconds(5), cts.Token);
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(5), cts.Token);
        }

        // Node C also reads task2 directly from node A, while node A's own outbox is still intact.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventReplicationReadResult secondRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeC, "owner-c-fingerprint", Now.AddSeconds(6),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            secondRead.EventsApplied.Should().BeGreaterThan(0);
        }

        // Node A's own outbox ref then loses task2's own envelope (seq 2) — a lost push, simulated
        // here by squashing down to seq 1's survivor alone — and node A sends a further, unrelated
        // envelope afterward, so the hole at seq 2 becomes detectable as a numeric gap rather than
        // merely "nothing sent yet".
        TransportReadResult beforeLoss = await transport.ReadSinceAsync(RepositoryPath, nodeA, sinceSeq: 0, cts.Token);
        await transport.SquashAsync(
            RepositoryPath, nodeA, [beforeLoss.Envelopes[0]], lowWaterMark: beforeLoss.Envelopes[0].Seq, committerA,
            signingKeyA, cts.Token);

        Guid task3Id = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(7), cts.Token);
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await replicationOutbox.QueuePendingAsync(session, nodeA, projectId, "owner-a-fingerprint", Now.AddSeconds(8), cts.Token);
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(8), cts.Token);
        }

        // Node B reads node A's outbox for the very first time: task1's own envelope (seq 1) still
        // applies cleanly, but task2's own envelope is gone and task3's own envelope (seq 3) sits
        // past the hole — a numeric gap this read cannot cross.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult read = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(9),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            read.EventsApplied.Should().BeGreaterThan(0, "task1's own envelope at seq 1 still applies cleanly");
            read.StalledAtSeq.Should().Be(3, "task2's own envelope is gone, so the read stops short of task3's own, later one");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            (await session.LoadAsync<TaskDetails>(task1Id, cts.Token)).Should().NotBeNull();
            (await session.LoadAsync<TaskDetails>(task2Id, cts.Token)).Should().BeNull("task2's own events never reached node B directly");
        }

        // Node B asks node C — a peer who already held the missing events — to fill the gap.
        bool started;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            started = await coordinator.RequestGapFillAsync(
                session, projectId, forOriginNodeId: nodeA, myNodeId: nodeB, myOwnerFingerprint: "owner-b-fingerprint",
                candidates: [nodeC], TimeSpan.FromMinutes(5), Now.AddSeconds(10), cts.Token);
        }

        started.Should().BeTrue();

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(10), cts.Token);
        }

        // Node C reads node B's outbox, finds the events-request addressed to it, and answers from
        // what it holds — including task2, which it read directly from node A earlier.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeC, "owner-c-fingerprint", Now.AddSeconds(11),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeC, projectId, "shared-project-key", adoptUnassigned: false, committerC,
                signingKeyC, Now.AddSeconds(12), cts.Token);
        }

        // Node B reads node C's own outbox — an ordinary events envelope, not the gapped sender's
        // own ref — and the missing task lands, with node A's own origin preserved rather than node
        // C's.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult fillRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeC, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(13),
                trustChain: OwnerChainFor(nodeA, nodeC), cts.Token);
            fillRead.EventsApplied.Should().BeGreaterThan(0, "task2's own events, forwarded by node C, now apply");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            TaskDetails? filled = await session.LoadAsync<TaskDetails>(task2Id, cts.Token);
            filled.Should().NotBeNull("the gap-fill answer from node C brought task2's own stream in");
            filled!.ProjectId.Should().Be(projectId);

            IReadOnlyList<IEvent> streamEvents = await session.Events.FetchStreamAsync(task2Id, token: cts.Token);
            streamEvents.Should().NotBeEmpty();
            streamEvents.Should().OnlyContain(
                e => (e.GetHeader(ReplicationEventHeaders.OriginNodeId) as string) == nodeA.ToString(),
                "task2 originated on node A, and node C's own forwarding must never overwrite that with its own identity");

            EventCatchUpRequest request = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForOriginNodeId == nodeA).FirstOrDefaultAsync(cts.Token))!;
            request.AnsweredAt.Should().NotBeNull("applying new content from the currently-asked candidate marks the request answered");

            // task3 remains unreachable — the numeric hole at seq 2 in node A's own ref is still
            // there, so nothing past it was ever inspected. Only a peer's own separate outbox (node
            // C's, above) can carry content past a permanent hole like this one.
            (await session.LoadAsync<TaskDetails>(task3Id, cts.Token)).Should().BeNull();
        }
    }

    /// <summary>
    /// Independent pre-PR review, cycle 1, adversarial lens, medium: a gap-fill request's own
    /// candidate can answer with a MIX of content — some of it ungated and applying cleanly, some of
    /// it one of <c>ProjectStreamReplicationRules.IsProjectAggregateStreamEvent</c>'s own six,
    /// forwarded rather than authored by that candidate, and dropped without recording because the
    /// candidate itself is not vouched as an owner. Before this fix, <c>applied &gt; 0</c> from the
    /// rest of that same answer closed the request outright, so the gated content that answer never
    /// actually delivered was never asked for again — a member-role fleet reconcile or a gap-fill
    /// answered by a non-owner peer could go without a team settings change, a run skill, or a
    /// prompt addendum indefinitely. The fix leaves a request whose own concern (here,
    /// <see cref="EventCatchUpRequest.ForOriginNodeId"/>) matches a gated drop's own true origin
    /// standing, so the cascade or a later re-ask can still reach a sender the gate actually allows.
    /// </summary>
    [Fact]
    public async Task A_gated_drop_forwarded_by_a_non_owner_answering_a_gap_fill_never_closes_the_request()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid trueOwnerOriginNode = DomainId.New();
        Guid forwardingNode = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid taskId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, forwardingNode, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationInbox replicationInbox = new(transport);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committer, LedgerSigningKey signingKey) = Signing("forwarder");

        await using DocumentStore storeB = OpenStore("event_catchup_gated_drop_never_closes_node_b");
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            session.Events.StartStream<ProjectAggregate>(
                projectId,
                new ProjectRegistered(projectId, ownerId, DomainId.New(), "Shared Project", "/repo-b", null, "main", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        Guid requestId;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            bool started = await coordinator.RequestGapFillAsync(
                session, projectId, forOriginNodeId: trueOwnerOriginNode, myNodeId: nodeB, myOwnerFingerprint: "owner-b-fingerprint",
                candidates: [forwardingNode], TimeSpan.FromMinutes(5), Now, cts.Token);
            started.Should().BeTrue();
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            requestId = await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForOriginNodeId == trueOwnerOriginNode)
                .Select(r => r.Id).SingleAsync(cts.Token);
        }

        // The candidate's own answer: task1's genesis (ungated, applies cleanly) beside a
        // project-settings change (gated) — both forwarded under the true owner's own origin, never
        // the candidate's, exactly the catch-up shape a candidate that merely holds a copy takes.
        TaskAdded added = TaskDecider.Add(
            taskId, projectId, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, Now, ownerId);
        ProjectTeamSettingsChanged settingsChange = new(
            projectId, Now.AddSeconds(1), ownerId, ClaimGate: Optional<ClaimGate>.Of(ClaimGate.TrackerAssignee));
        List<EventReplicationCodec.ReplicatedEventRecord> answer =
        [
            ForeignRecord(taskId, added, trueOwnerOriginNode, originSequence: 1, projectId),
            ForeignRecord(projectId, settingsChange, trueOwnerOriginNode, originSequence: 2, projectId),
        ];

        // Addressed and stamped exactly as EventCatchUpResponder.QueueBatchAsync actually answers a
        // candidate ask — MessageAudience.Node(requester), about the request id — so this node's own
        // admission rule (idea 6be68ee2, trust-ledger findings 4 and 7) recognizes forwardingNode as
        // this exact gap-fill's own ranked candidate, the same way a real answer's own envelope would.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await MessageOutbox.QueueAsync(
                session, forwardingNode, projectId, "owner-fingerprint", MessageAudience.Node(nodeB),
                about: requestId.ToString(), MessageKind.Events, EventReplicationCodec.EncodeBatch(answer),
                Now.AddSeconds(2), cts.Token);
            await messageOutbox.FlushAsync(
                session, RepositoryPath, forwardingNode, projectId, "shared-project-key", adoptUnassigned: false, committer,
                signingKey, Now.AddSeconds(2), cts.Token);
        }

        // forwardingNode's own root is a project MEMBER here, never an owner — it merely holds a
        // copy of the true owner's own records, the ordinary shape a catch-up candidate takes.
        const string memberRoot = "member-root-fingerprint";
        TrustChain memberOnlyChain = new(
            new Dictionary<string, TrustedOwner>
            {
                [memberRoot] = new TrustedOwner(
                    memberRoot, "ssh-ed25519 AAAAFAKEROOT root",
                    [
                        new TrustedNode(
                            forwardingNode.ToString(), $"ssh-ed25519 AAAAFAKE{forwardingNode:N} test",
                            SeededFingerprintOf(forwardingNode), Now),
                    ]),
            },
            [new ProjectMember(memberRoot, MembershipRole.Member, Now)]);

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult read = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, forwardingNode, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(3),
                trustChain: memberOnlyChain, cts.Token);
            read.EventsApplied.Should().Be(
                1, "the task applies; the gated settings change, forwarded by a non-owner, is dropped without recording");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            EventCatchUpRequest request = (await session.LoadAsync<EventCatchUpRequest>(requestId, cts.Token))!;
            request.AnsweredAt.Should().BeNull(
                "the gated content this gap-fill was really waiting on was dropped without recording, forwarded by "
                + "a non-owner, so the request must stay outstanding for a sender the gate can actually allow "
                + "rather than closing on the rest of the same answer");
            request.IsOutstanding.Should().BeTrue();
        }
    }

    /// <summary>
    /// The second round trip M2b's own acceptance list names: a brand-new node with no local
    /// history for a project at all asks for everything, and bootstraps from a peer's answer —
    /// reaching the identical projection the origin itself has, under its own local project id, and
    /// with the origin's own identity preserved even though the peer that actually answered (node C)
    /// is neither the origin nor the requester.
    /// </summary>
    [Fact]
    public async Task A_new_store_bootstraps_a_project_from_one_peer_and_matches_its_projections()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeC = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectIdA = DomainId.New();
        Guid projectIdB = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        await SeedNodeFileAsync(ledger, nodeC, cts.Token);
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationOutbox replicationOutbox = new(new ReplicationProjectResolver());
        EventReplicationInbox replicationInbox = new(transport);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");
        (LedgerCommitter committerC, LedgerSigningKey signingKeyC) = Signing("node-c");
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");

        await using DocumentStore storeC = OpenStore("event_catchup_bootstrap_node_c");
        await using DocumentStore storeB = OpenStore("event_catchup_bootstrap_node_b");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, Environment.MachineName, "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await replicationOutbox.QueuePendingAsync(session, nodeA, projectIdA, "owner-a-fingerprint", Now, cts.Token);
        }

        // Node C answers the bootstrap request below, so its own store needs its own Node stream
        // registered first, and its own switch-on point established EARLY — before it ever applies
        // anything — so everything it later applies by replication counts as post-switch-on:
        // EventCatchUpResponder.AnswerAsync now reads that same point (independent pre-PR review,
        // cycle 1, conformance lens, high) the identical way an ordinary outbox flush already
        // requires it, and establishing it late (only once the responder itself first runs, well
        // after content already arrived) would wrongly exclude everything node C is about to forward.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeC, new NodeRegistered(nodeC, ownerId, "node-c", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeC, Now, cts.Token);
        }

        Guid taskId = await SeedQueuedTaskAsync(_postgres.Store, projectIdA, ownerId, Now.AddSeconds(1), cts.Token);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await replicationOutbox.QueuePendingAsync(session, nodeA, projectIdA, "owner-a-fingerprint", Now.AddSeconds(2), cts.Token);
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectIdA, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(2), cts.Token);
        }

        // Node C already has this project's full history — a peer other than the origin, so the
        // bootstrap answer below genuinely forwards someone else's events.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventReplicationReadResult read = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectIdA, nodeC, "owner-c-fingerprint", Now.AddSeconds(3),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            read.EventsApplied.Should().BeGreaterThan(0);
        }

        // Node B is brand new: no local history for this project at all. It asks node C for
        // everything — ForOriginNodeId and ForStreamId both null.
        bool started;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            started = await coordinator.RequestBootstrapAsync(
                session, projectIdB, nodeB, "owner-b-fingerprint", [nodeC], TimeSpan.FromMinutes(5), Now.AddSeconds(4), cts.Token);
        }

        started.Should().BeTrue();

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectIdB, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(4), cts.Token);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectIdA, nodeC, "owner-c-fingerprint", Now.AddSeconds(5),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeC, projectIdA, "shared-project-key", adoptUnassigned: false, committerC,
                signingKeyC, Now.AddSeconds(6), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult bootstrapRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeC, projectIdB, nodeB, "owner-b-fingerprint", Now.AddSeconds(7),
                trustChain: OwnerChainFor(nodeA, nodeC), cts.Token);
            bootstrapRead.EventsApplied.Should().BeGreaterThan(0, "node C's answer bootstraps node B's own, empty store");
        }

        await using (IQuerySession bSession = storeB.QuerySession())
        await using (IQuerySession aSession = _postgres.Store.QuerySession())
        {
            TaskDetails? bootstrapped = await bSession.LoadAsync<TaskDetails>(taskId, cts.Token);
            TaskDetails original = (await aSession.LoadAsync<TaskDetails>(taskId, cts.Token))!;
            bootstrapped.Should().NotBeNull();
            bootstrapped!.ProjectId.Should().Be(projectIdB, "node B's own local project id, never node A's or node C's foreign one");
            bootstrapped.Objective.Should().Be(original.Objective);
            bootstrapped.State.Should().Be(original.State);

            IReadOnlyList<IEvent> streamEvents = await bSession.Events.FetchStreamAsync(taskId, token: cts.Token);
            streamEvents.Should().NotBeEmpty();
            streamEvents.Should().OnlyContain(
                e => (e.GetHeader(ReplicationEventHeaders.OriginNodeId) as string) == nodeA.ToString(),
                "node C forwarded node A's own events, and must never overwrite their true origin with its own identity");
        }
    }

    /// <summary>
    /// idea 202383dc, M2b: a ranked, candidate-cascading request whose currently-asked peer sits
    /// silent past the per-candidate timeout advances to the next ranked candidate — the original
    /// ask is never retracted, only superseded — and once every candidate has timed out the request
    /// is exhausted. A request still within its own timeout is left standing untouched.
    /// </summary>
    [Fact]
    public async Task A_request_that_times_out_moves_to_the_next_candidate()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeC = DomainId.New();
        Guid nodeD = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");

        await using DocumentStore storeB = OpenStore("event_catchup_timeout_node_b");

        bool started;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            started = await coordinator.RequestGapFillAsync(
                session, projectId, forOriginNodeId: nodeA, myNodeId: nodeB, myOwnerFingerprint: "owner-b-fingerprint",
                candidates: [nodeC, nodeD], TimeSpan.FromMinutes(5), Now, cts.Token);
        }

        started.Should().BeTrue();

        await using (IQuerySession session = storeB.QuerySession())
        {
            EventCatchUpRequest request = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForOriginNodeId == nodeA).FirstOrDefaultAsync(cts.Token))!;
            request.CurrentCandidateNodeId.Should().Be(nodeC, "the first-ranked candidate is asked first");
        }

        // Node C, the first-asked candidate, never answers within the timeout — the request
        // cascades to the next ranked candidate (node D), with the original ask never retracted.
        int advanced;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            advanced = await coordinator.AdvanceOverdueRequestsAsync(
                session, projectId, nodeB, "owner-b-fingerprint", TimeSpan.FromMinutes(5), Now.AddMinutes(6), cts.Token);
        }

        advanced.Should().Be(1);

        await using (IQuerySession session = storeB.QuerySession())
        {
            EventCatchUpRequest request = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForOriginNodeId == nodeA).FirstOrDefaultAsync(cts.Token))!;
            request.CandidateIndex.Should().Be(1);
            request.CurrentCandidateNodeId.Should().Be(nodeD, "node C timed out, so the cascade moves to the next ranked candidate");
            request.Exhausted.Should().BeFalse("a candidate remains");
            request.IsOutstanding.Should().BeTrue();
        }

        // A request still well within its own timeout is left standing — only the one whose timeout
        // actually elapsed advances.
        int notYetOverdue;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            notYetOverdue = await coordinator.AdvanceOverdueRequestsAsync(
                session, projectId, nodeB, "owner-b-fingerprint", TimeSpan.FromMinutes(5), Now.AddMinutes(6).AddSeconds(1), cts.Token);
        }

        notYetOverdue.Should().Be(0, "node D's own clock only just started; nothing is overdue yet");

        // Node D also times out — every ranked candidate is now exhausted.
        int exhausted;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            exhausted = await coordinator.AdvanceOverdueRequestsAsync(
                session, projectId, nodeB, "owner-b-fingerprint", TimeSpan.FromMinutes(5), Now.AddMinutes(12), cts.Token);
        }

        exhausted.Should().Be(1);

        await using (IQuerySession session = storeB.QuerySession())
        {
            EventCatchUpRequest request = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForOriginNodeId == nodeA).FirstOrDefaultAsync(cts.Token))!;
            request.Exhausted.Should().BeTrue("every ranked candidate has now timed out");
            request.IsOutstanding.Should().BeFalse();
        }

        // Every events-request envelope this cascade ever queued is still there for the daemon's own
        // flush — the original ask to node C is never retracted, only superseded.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddMinutes(12), cts.Token);
        }

        TransportReadResult read = await transport.ReadSinceAsync(RepositoryPath, nodeB, sinceSeq: 0, cts.Token);
        read.Envelopes.Should().HaveCount(2, "one events-request was queued for node C, then a second for node D");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 1, both lenses, high: a catch-up answer must honor the
    /// identical hold-back <see cref="EventReplicationOutbox.QueuePendingAsync"/> already applies to
    /// a currently-private task's own events — a bootstrap request's own <c>_ =&gt; true</c> match
    /// arm would otherwise match every project-scoped event this node holds, private draft included.
    /// </summary>
    [Fact]
    public async Task A_private_tasks_own_events_are_never_forwarded_by_a_catch_up_answer()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        // Without node A's own node file, InMemoryMessageTransport reports its outbox unvouched and
        // hands back no envelopes at all, so the assertion loop at the end of this test would run
        // over an empty list and check nothing (task a56cf16e, self-review).
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");

        // Node A answers below, so its own store needs its own Node stream registered first, and its
        // own switch-on point established EARLY — before either task exists — so both tasks count as
        // post-switch-on: EventCatchUpResponder.AnswerAsync now reads that same point (independent
        // pre-PR review, cycle 1, conformance lens, high) the identical way an ordinary outbox flush
        // already requires it, and establishing it late (only once the responder itself first runs,
        // well after both tasks already exist) would wrongly exclude both of them.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeA, Now, cts.Token);
        }

        Guid publicTaskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now, cts.Token);
        // A draft, never published — idea 8c5993c5: a published task always reads team scope, and
        // team is one-way, so only a still-fleet draft can legitimately be set private here.
        Guid privateTaskId = DomainId.New();
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            TaskAdded added = TaskDecider.Add(
                privateTaskId, projectId, "A private draft", ["it ships"], TaskType.Feature, null, null, null,
                Now.AddSeconds(1), ownerId);
            session.Events.StartStream<TaskAggregate>(privateTaskId, added);
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            TaskAggregate privateTask =
                (await session.Events.AggregateStreamAsync<TaskAggregate>(privateTaskId, token: cts.Token))!;
            session.Events.Append(privateTaskId, TaskDecider.SetPrivate(privateTask, isPrivate: true, Now.AddSeconds(2), ownerId));
            await session.SaveChangesAsync(cts.Token);
        }

        // A brand-new requester's own bootstrap request — ForOriginNodeId and ForStreamId both
        // null, the shape that otherwise matches every project-scoped event node A holds.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            int envelopesQueued = await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null),
                Now.AddSeconds(3), trustChain: TrustChain.Empty, cts.Token);
            envelopesQueued.Should().BeGreaterThan(0, "the public task's own events still answer");
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(4), cts.Token);
        }

        TransportReadResult read = await transport.ReadSinceAsync(RepositoryPath, nodeA, sinceSeq: 0, cts.Token);
        int batchesInspected = 0;
        foreach (TransportEnvelope raw in read.Envelopes)
        {
            MessageEnvelopeCodec.DecodeResult decoded = MessageEnvelopeCodec.Decode(raw.Content);
            // An answer ends with its own terminal events-answer-complete envelope (task 252bc5cf),
            // which carries no batch at all; every OTHER envelope here is an events batch.
            decoded.Envelope!.Kind.Should().BeOneOf(MessageKind.Events, MessageKind.EventsAnswerComplete);
            if (decoded.Envelope.Kind != MessageKind.Events)
            {
                continue;
            }

            IReadOnlyList<EventReplicationCodec.ReplicatedEventRecord>? batch =
                EventReplicationCodec.DecodeBatch(decoded.Envelope.Body);
            batch.Should().NotBeNull();
            batch!.Should().OnlyContain(
                record => record.StreamId == publicTaskId,
                "the private task's own stream must never ride a catch-up answer");
            batchesInspected++;
        }

        batchesInspected.Should().BeGreaterThan(0, "an assertion loop over nothing proves nothing");
    }

    /// <summary>
    /// idea 8c5993c5: "the catch-up responder serves an item only to a requester its scope allows"
    /// — a fleet-scoped task's own events answer a requester of the SAME owner, but never a
    /// requester the trust chain names under a genuinely different owner root, while a team-scoped
    /// task in the same project answers either.
    /// </summary>
    [Fact]
    public async Task A_fleet_scoped_tasks_own_events_answer_only_a_requester_of_the_same_owner()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid requesterSameOwner = DomainId.New();
        Guid requesterDifferentOwner = DomainId.New();

        FakeLedger ledger = new();
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        // The requester's own owner root is now resolved from its self-announced device-key
        // fingerprint (independent pre-PR review, cycle 3, adversarial lens, medium), so each
        // requester needs its own real node file on this ledger, and the trust chain below must name
        // the exact fingerprint that file's own key resolves to — not an arbitrary placeholder.
        await SeedNodeFileAsync(ledger, requesterSameOwner, cts.Token);
        await SeedNodeFileAsync(ledger, requesterDifferentOwner, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeA, Now, cts.Token);
        }

        // A fleet-scoped draft (never published) and a team-scoped published task, side by side.
        Guid fleetTaskId = DomainId.New();
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            TaskAdded added = TaskDecider.Add(
                fleetTaskId, projectId, "Fleet-only draft", ["it ships"], TaskType.Feature, null, null, null,
                Now.AddSeconds(1), ownerId);
            session.Events.StartStream<TaskAggregate>(fleetTaskId, added);
            await session.SaveChangesAsync(cts.Token);
        }

        Guid teamTaskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(2), cts.Token);

        // The requester's own owner is resolved from the trust chain (idea 8c5993c5) — the SAME
        // owner root vouches for node A and for requesterSameOwner; a genuinely different root
        // vouches for requesterDifferentOwner. Each requester's own TrustedNode fingerprint must
        // match what NodeSelfAnnouncedKeyResolver actually resolves from its own seeded node file
        // above, since that is now the lookup key (independent pre-PR review, cycle 3, adversarial
        // lens, medium) — a placeholder fingerprint with no matching node file would resolve to null
        // and wrongly withhold the fleet task from a genuinely same-owner requester.
        // The root key matches "owner-a-fingerprint" exactly — the same value passed as
        // AnswerAsync's own myOwnerFingerprint below, since that is what a fleet task's own origin
        // owner fingerprint resolves to here (EventOriginStampingListener stamps no real owner
        // claim in this minimal fixture, so ReplicationEventOriginResolver falls back to it).
        TrustChain trustChain = new(
            new Dictionary<string, TrustedOwner>
            {
                ["owner-a-fingerprint"] = new TrustedOwner(
                    "owner-a-fingerprint", "ssh-ed25519 AAAAFAKE owner-a-root",
                    [
                        new TrustedNode(nodeA.ToString(), "ssh-ed25519 AAAAFAKE node-a", "node-a-fingerprint", Now),
                        new TrustedNode(requesterSameOwner.ToString(), "ssh-ed25519 AAAAFAKE same-owner", SeededFingerprintOf(requesterSameOwner), Now),
                    ]),
                ["owner-x-root"] = new TrustedOwner(
                    "owner-x-root", "ssh-ed25519 AAAAFAKE owner-x-root",
                    [new TrustedNode(requesterDifferentOwner.ToString(), "ssh-ed25519 AAAAFAKE different-owner", SeededFingerprintOf(requesterDifferentOwner), Now)]),
            },
            [new ProjectMember("owner-a-fingerprint", MembershipRole.Owner, Now), new ProjectMember("owner-x-root", MembershipRole.Member, Now)]);

        EventReplicationCodec.EventsRequestRecord bootstrapRequest =
            new(DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterSameOwner, bootstrapRequest, Now.AddSeconds(3),
                trustChain, cts.Token);
            await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterDifferentOwner, bootstrapRequest, Now.AddSeconds(3),
                trustChain, cts.Token);
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(4), cts.Token);
        }

        TransportReadResult read = await transport.ReadSinceAsync(RepositoryPath, nodeA, sinceSeq: 0, cts.Token);
        List<MessageEnvelopeV1> envelopes = [.. read.Envelopes.Select(raw => MessageEnvelopeCodec.Decode(raw.Content).Envelope!)];

        // Kind-scoped because an answer now ends with its own terminal events-answer-complete
        // envelope, addressed to the same requester (task 252bc5cf).
        MessageEnvelopeV1 sameOwnerAnswer = envelopes.Single(
            envelope => envelope.To == MessageAudience.Node(requesterSameOwner) && envelope.Kind == MessageKind.Events);
        EventReplicationCodec.DecodeBatch(sameOwnerAnswer.Body)!.Select(record => record.StreamId).Should()
            .Contain(fleetTaskId, "the same-owner requester is exactly who a fleet item's own fleet reaches")
            .And.Contain(teamTaskId);

        MessageEnvelopeV1 differentOwnerAnswer = envelopes.Single(
            envelope => envelope.To == MessageAudience.Node(requesterDifferentOwner) && envelope.Kind == MessageKind.Events);
        differentOwnerAnswer.Kind.Should().Be(MessageKind.Events, "the team task still answers this requester");
        EventReplicationCodec.DecodeBatch(differentOwnerAnswer.Body)!.Select(record => record.StreamId).Should()
            .NotContain(fleetTaskId, "a fleet item never answers a requester outside the item's own owner")
            .And.Contain(teamTaskId);
    }

    /// <summary>
    /// Independent pre-PR review, cycle 3, adversarial lens, medium: an owner's own ROOT device —
    /// the one <c>h9k project join --owner</c> minted <c>owners/&lt;fingerprint&gt;/root.yaml</c>
    /// from — never gets a matching <c>owners/&lt;root&gt;/nodes/&lt;id&gt;.yaml</c> vouch entry for
    /// itself (only <c>h9k node vouch</c> writes those, and only for a target OTHER node), so a
    /// requester lookup that only ever scans <see cref="TrustedOwner.Nodes"/> for the requester's own
    /// node id can never resolve that device as belonging to its own owner. A fleet-scoped item must
    /// still answer that root device when it asks a fleet sibling for catch-up.
    /// </summary>
    [Fact]
    public async Task A_fleet_scoped_tasks_own_events_answer_the_owners_own_root_device_with_no_vouched_node_entry()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid requesterRoot = DomainId.New();

        FakeLedger ledger = new();
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        await SeedNodeFileAsync(ledger, requesterRoot, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeA, Now, cts.Token);
        }

        Guid fleetTaskId = DomainId.New();
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            TaskAdded added = TaskDecider.Add(
                fleetTaskId, projectId, "Fleet-only draft", ["it ships"], TaskType.Feature, null, null, null,
                Now.AddSeconds(1), ownerId);
            session.Events.StartStream<TaskAggregate>(fleetTaskId, added);
            await session.SaveChangesAsync(cts.Token);
        }

        // requesterRoot's own fingerprint IS the owner's root fingerprint — no separate
        // TrustedNode entry names it, the exact shape TrustedOwner.ContainsForNode's own root
        // special case exists to cover. RootNodeId must name requesterRoot itself (idea 6be68ee2,
        // trust-ledger finding 7): the root's own key now qualifies only for the exact node id the
        // ledger attached, never for an arbitrary node id that merely claims the same key.
        string rootFingerprint = SeededFingerprintOf(requesterRoot);
        TrustChain trustChain = new(
            new Dictionary<string, TrustedOwner>
            {
                [rootFingerprint] = new TrustedOwner(
                    rootFingerprint, "ssh-ed25519 AAAAFAKE owner-root", [], RootNodeId: requesterRoot.ToString()),
            },
            [new ProjectMember(rootFingerprint, MembershipRole.Owner, Now)]);

        EventReplicationCodec.EventsRequestRecord bootstrapRequest =
            new(DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await responder.AnswerAsync(
                session, RepositoryPath, nodeA, rootFingerprint, projectId, requesterRoot, bootstrapRequest,
                Now.AddSeconds(3), trustChain, cts.Token);
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(4), cts.Token);
        }

        TransportReadResult read = await transport.ReadSinceAsync(RepositoryPath, nodeA, sinceSeq: 0, cts.Token);
        List<MessageEnvelopeV1> envelopes = [.. read.Envelopes.Select(raw => MessageEnvelopeCodec.Decode(raw.Content).Envelope!)];

        MessageEnvelopeV1 rootAnswer = envelopes.Single(
            envelope => envelope.To == MessageAudience.Node(requesterRoot) && envelope.Kind == MessageKind.Events);
        rootAnswer.Kind.Should().Be(MessageKind.Events, "the owner's own root device is exactly who its own fleet reaches");
        EventReplicationCodec.DecodeBatch(rootAnswer.Body)!.Select(record => record.StreamId).Should()
            .Contain(fleetTaskId, "the root device is a member of its own owner's fleet even with no vouched-node entry of its own");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 1, conformance lens, high: a bootstrap answer must never
    /// hand a node its own history back — the requester's own dedupe
    /// (<see cref="EventReplicationInbox.ApplyAsync"/>) only ever recognises an event it received BY
    /// REPLICATION, never one it produced natively, so an echo of its own event would apply as a
    /// second, un-deduped copy onto its own stream.
    /// </summary>
    [Fact]
    public async Task A_catch_up_answer_never_echoes_the_requesters_own_events_back_to_it()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        // Without node A's own node file, InMemoryMessageTransport reports its outbox unvouched and
        // hands back no envelopes at all, so the assertion loop at the end of this test would run
        // over an empty list and check nothing (task a56cf16e, self-review).
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");

        // Node A answers below, so its own store needs its own Node stream registered first, and its
        // own switch-on point established EARLY — before either task exists — so both tasks count as
        // post-switch-on: EventCatchUpResponder.AnswerAsync now reads that same point (independent
        // pre-PR review, cycle 1, conformance lens, high) the identical way an ordinary outbox flush
        // already requires it, and establishing it late (only once the responder itself first runs,
        // well after both tasks already exist) would wrongly exclude both of them.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeA, Now, cts.Token);
        }

        // ownTaskId's own origin is the REQUESTER itself — node A holds it as though it arrived by
        // replication earlier (the identical way EventReplicationInbox.ApplyAsync stamps a freshly
        // applied record's origin, before that append is ever committed). A bootstrap request from
        // that same node must never get it handed back.
        Guid ownTaskId = DomainId.New();
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            TaskAdded added = TaskDecider.Add(
                ownTaskId, projectId, "Already known to the requester", ["it ships"], TaskType.Feature, null, null, null,
                Now, ownerId);
            StreamAction action = session.Events.StartStream<TaskAggregate>(ownTaskId, added);
            foreach (IEvent appended in action.Events)
            {
                appended.SetHeader(ReplicationEventHeaders.OriginNodeId, requesterNodeId.ToString());
            }

            await session.SaveChangesAsync(cts.Token);
        }

        Guid otherTaskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(1), cts.Token);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            int envelopesQueued = await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null),
                Now.AddSeconds(2), trustChain: TrustChain.Empty, cts.Token);
            envelopesQueued.Should().BeGreaterThan(0, "the other task's own events still answer");
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(3), cts.Token);
        }

        TransportReadResult read = await transport.ReadSinceAsync(RepositoryPath, nodeA, sinceSeq: 0, cts.Token);
        int batchesInspected = 0;
        foreach (TransportEnvelope raw in read.Envelopes)
        {
            MessageEnvelopeCodec.DecodeResult decoded = MessageEnvelopeCodec.Decode(raw.Content);
            // The answer's own terminal envelope (task 252bc5cf) carries no batch — skipped rather
            // than decoded, which is also how an older build treats a kind it does not know.
            if (decoded.Envelope!.Kind != MessageKind.Events)
            {
                continue;
            }

            IReadOnlyList<EventReplicationCodec.ReplicatedEventRecord>? batch =
                EventReplicationCodec.DecodeBatch(decoded.Envelope.Body);
            batch.Should().NotBeNull();
            batch!.Should().OnlyContain(
                record => record.StreamId == otherTaskId,
                "the requester's own originated task must never be handed back to it");
            batchesInspected++;
        }

        batchesInspected.Should().BeGreaterThan(0, "an assertion loop over nothing proves nothing");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 1, adversarial lens, high: an explicit decline
    /// (<c>events-unavailable</c>) must actually ask the next candidate, not merely record that the
    /// cascade should have moved — an earlier build here advanced <see cref="EventCatchUpRequest.CandidateIndex"/>
    /// without ever queuing a fresh <see cref="MessageKind.EventsRequest"/> to the newly-current
    /// candidate, silently skipping it until a LATER decline or timeout finally asked the one after it.
    /// </summary>
    [Fact]
    public async Task A_decline_actually_asks_the_next_candidate_rather_than_only_advancing_the_index()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid nodeC = DomainId.New();
        Guid nodeD = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        await SeedNodeFileAsync(ledger, nodeC, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");
        (LedgerCommitter committerC, LedgerSigningKey signingKeyC) = Signing("node-c");

        await using DocumentStore storeC = OpenStore("event_catchup_decline_node_c");

        // Node C answers (declines) the request below, so its own store needs its own Node stream
        // registered first — EventCatchUpResponder.AnswerAsync now reads its own switch-on point
        // (independent pre-PR review, cycle 1, conformance lens, high) the identical way an ordinary
        // outbox flush already requires it.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeC, new NodeRegistered(nodeC, DomainId.New(), "node-c", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        bool started;
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            started = await coordinator.RequestGapFillAsync(
                session, projectId, forOriginNodeId: nodeA, myNodeId: nodeB, myOwnerFingerprint: "owner-b-fingerprint",
                candidates: [nodeC, nodeD], TimeSpan.FromMinutes(5), Now, cts.Token);
        }

        started.Should().BeTrue();

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now, cts.Token);
        }

        // Node C holds nothing matching this request, so it declines — node B's own cascade must
        // move straight to node D, actually queuing a fresh events-request to it, not merely
        // recording that it should.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeC, "owner-c-fingerprint", Now.AddSeconds(1),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1, "node C did process the request, answering with events-unavailable");
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeC, projectId, "shared-project-key", adoptUnassigned: false, committerC,
                signingKeyC, Now.AddSeconds(2), cts.Token);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventCatchUpInboxReadResult declineRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeC, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(3),
                trustChain: TrustChain.Empty, cts.Token);
            declineRead.DeclinesObserved.Should().Be(1);
        }

        await using (IQuerySession session = storeC.QuerySession())
        {
            EventCatchUpRequest request = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForOriginNodeId == nodeA).FirstOrDefaultAsync(cts.Token))!;
            request.CandidateIndex.Should().Be(1);
            request.CurrentCandidateNodeId.Should().Be(nodeD, "node C declined, so the cascade moves to node D");
        }

        // The decline itself must have queued a fresh events-request to node D — not merely
        // recorded that the cascade moved, leaving node D never actually asked until a later
        // timeout.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(4), cts.Token);
        }

        TransportReadResult read = await transport.ReadSinceAsync(RepositoryPath, nodeB, sinceSeq: 0, cts.Token);
        read.Envelopes.Should().HaveCount(2, "one events-request was queued for node C, then a second, actually sent, for node D");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 1, conformance lens, medium: a genuinely empty project (no
    /// peer holds anything to answer with) must not re-mint a fresh bootstrap the instant the
    /// previous one exhausts — every candidate declining immediately (idea 202383dc: "a peer that
    /// cannot answer says so") would otherwise re-arm the cascade every single sweep tick, forever.
    /// A re-mint is still allowed once the cooldown has actually elapsed.
    /// </summary>
    [Fact]
    public async Task A_bootstrap_request_is_not_re_minted_until_its_own_cooldown_elapses()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeB = DomainId.New();
        Guid nodeC = DomainId.New();
        Guid projectId = DomainId.New();
        TimeSpan cooldown = TimeSpan.FromMinutes(5);

        EventCatchUpCoordinator coordinator = new();
        await using DocumentStore storeB = OpenStore("event_catchup_bootstrap_cooldown_node_b");

        bool started;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            started = await coordinator.RequestBootstrapAsync(
                session, projectId, nodeB, "owner-b-fingerprint", [nodeC], cooldown, Now, cts.Token);
        }

        started.Should().BeTrue();

        // Node C is the only candidate and immediately declines (simulated directly, the same
        // outcome an EventsUnavailable answer produces) — the cascade exhausts right away.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            int exhausted = await coordinator.AdvanceOverdueRequestsAsync(
                session, projectId, nodeB, "owner-b-fingerprint", TimeSpan.Zero, Now.AddSeconds(1), cts.Token);
            exhausted.Should().Be(1);
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            EventCatchUpRequest request = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForOriginNodeId == null && r.ForStreamId == null)
                .FirstOrDefaultAsync(cts.Token))!;
            request.Exhausted.Should().BeTrue();
        }

        // The project is still empty this very next tick — without a cooldown this would re-mint
        // immediately and loop forever.
        bool reMintedTooSoon;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            reMintedTooSoon = await coordinator.RequestBootstrapAsync(
                session, projectId, nodeB, "owner-b-fingerprint", [nodeC], cooldown, Now.AddSeconds(2), cts.Token);
        }

        reMintedTooSoon.Should().BeFalse("the previous cascade only just exhausted; re-minting immediately would loop forever");

        // Once the cooldown has genuinely elapsed, a fresh bootstrap is allowed again.
        bool reMintedAfterCooldown;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            reMintedAfterCooldown = await coordinator.RequestBootstrapAsync(
                session, projectId, nodeB, "owner-b-fingerprint", [nodeC], cooldown, Now.Add(cooldown).AddSeconds(1), cts.Token);
        }

        reMintedAfterCooldown.Should().BeTrue("the cooldown has elapsed, so the project may be asked again");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 1, both lenses, medium: a broadcast catch-up request (the
    /// ledger-record adoption path, <see cref="EventCatchUpRequest.Candidates"/> empty) has no single
    /// current candidate to match a sender against, so it must still close once ANY project member's
    /// own answer actually brings the requested stream in — otherwise it sits <c>IsOutstanding</c>
    /// forever, reported by <c>h9k status</c> long after the stream genuinely arrived.
    /// </summary>
    [Fact]
    public async Task A_broadcast_request_closes_once_its_own_stream_arrives()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid nodeC = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        await SeedNodeFileAsync(ledger, nodeC, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationOutbox replicationOutbox = new(new ReplicationProjectResolver());
        EventReplicationInbox replicationInbox = new(transport);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");
        (LedgerCommitter committerC, LedgerSigningKey signingKeyC) = Signing("node-c");
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");

        await using DocumentStore storeC = OpenStore("event_catchup_broadcast_node_c");
        await using DocumentStore storeB = OpenStore("event_catchup_broadcast_node_b");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, Environment.MachineName, "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await replicationOutbox.QueuePendingAsync(session, nodeA, projectId, "owner-a-fingerprint", Now, cts.Token);
        }

        // Node C answers the broadcast request below, so its own store needs its own Node stream
        // registered first, and its own switch-on point established EARLY — before it ever applies
        // anything — so everything it later applies by replication counts as post-switch-on:
        // EventCatchUpResponder.AnswerAsync now reads that same point (independent pre-PR review,
        // cycle 1, conformance lens, high) the identical way an ordinary outbox flush already
        // requires it, and establishing it late (only once the responder itself first runs, well
        // after content already arrived) would wrongly exclude everything node C is about to forward.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeC, new NodeRegistered(nodeC, ownerId, "node-c", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeC, Now, cts.Token);
        }

        Guid taskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(1), cts.Token);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await replicationOutbox.QueuePendingAsync(session, nodeA, projectId, "owner-a-fingerprint", Now.AddSeconds(2), cts.Token);
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(2), cts.Token);
        }

        // Node C already holds the task directly from node A.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventReplicationReadResult read = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeC, "owner-c-fingerprint", Now.AddSeconds(3),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            read.EventsApplied.Should().BeGreaterThan(0);
        }

        // Node B adopted a ledger record for this exact stream and broadcasts for it — the
        // TaskAddCommand.RefuseIfRecordedElsewhereAsync path, addressed to the whole project rather
        // than one ranked peer.
        StreamRequestOutcome started;
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            started = await coordinator.RequestStreamBroadcastAsync(
                session, projectId, taskId, nodeB, "owner-b-fingerprint", Now.AddSeconds(4), cts.Token);
        }

        started.Should().Be(StreamRequestOutcome.Queued);

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(4), cts.Token);
        }

        // Node C reads the project-wide broadcast and answers it — anyone's own daemon sweep can.
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeC, "owner-c-fingerprint", Now.AddSeconds(5),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeC, projectId, "shared-project-key", adoptUnassigned: false, committerC,
                signingKeyC, Now.AddSeconds(6), cts.Token);
        }

        // Idea 6be68ee2, trust-ledger findings 4 and 7: node C forwards node A's own task genesis
        // under its true origin, so admitting it here — a broadcast request, which names no single
        // candidate up front — needs node B's own trust chain to actually vouch node C as a project
        // member, never TrustChain.Empty. OwnerChainFor also resolves node C to the task's own
        // owner root (idea 6be68ee2, trust-ledger finding 5), so the forwarded TaskAssigned itself
        // still applies rather than being refused for a root mismatch a plain member-role chain
        // would trip; the member-role broadcast admission this line once exercised standalone is
        // covered directly by
        // EventReplicationInboxForwardedRecordAdmissionTests.A_broadcast_answer_from_a_vouched_member_carrying_the_requested_stream_is_admitted.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult fillRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeC, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(7),
                trustChain: OwnerChainFor(nodeA, nodeC), cts.Token);
            fillRead.EventsApplied.Should().BeGreaterThan(0, "node C's answer brings the broadcast stream in");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            EventCatchUpRequest request = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForStreamId == taskId).FirstOrDefaultAsync(cts.Token))!;
            request.AnsweredAt.Should().NotBeNull(
                "the broadcast's own requested stream actually arrived, so it must close rather than stay outstanding forever");
            request.IsOutstanding.Should().BeFalse();
        }
    }

    /// <summary>
    /// Task a56cf16e's own criterion, and its origin incident: the Mac's own
    /// <c>ReplicationSwitchedOn</c> landed at global sequence 30084 while the task the Windows node
    /// kept asking for sat at 28273 to 30020, so every explicit request for that stream was
    /// answered "nothing held here matches this request" and no re-run could ever have changed it.
    /// An explicit ask — one named stream — lifts the switch-on exclusion, and so does a brand-new
    /// node's own bootstrap (task 74a7cd0b, Decisions Log #260): a member joining
    /// the project today has nobody to make the explicit ask for them. A gap-fill is the one shape
    /// left that keeps the exclusion. A private task is refused however the ask arrived, which is
    /// the one exclusion that never bends.
    /// </summary>
    [Fact]
    public async Task An_explicit_stream_request_and_a_bootstrap_are_answered_from_below_the_switch_on_point_but_a_gap_fill_is_not()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        // Without node A's own node file, InMemoryMessageTransport reports its outbox unvouched and
        // hands back no envelopes at all — an assertion loop over the wire would then pass
        // vacuously, checking nothing.
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // Both tasks exist BEFORE this node ever switches replication on, which is exactly the
        // shape that was unservable: every one of their events sits at or below the switch-on
        // sequence recorded below.
        Guid preSwitchOnTaskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now, cts.Token);
        // Built as a still-draft task rather than through SeedQueuedTaskAsync: publishing now sets
        // team scope unconditionally, and team is one-way, so a published task could never be made
        // private afterward the way this test needs it to be.
        Guid preSwitchOnPrivateTaskId = DomainId.New();
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            TaskAdded privateAdded = TaskDecider.Add(
                preSwitchOnPrivateTaskId, projectId, "Keep this quiet", ["stays quiet"], TaskType.Feature, null, null,
                null, Now.AddSeconds(1), ownerId);
            TaskAggregate privateTask = new();
            privateTask.Apply(privateAdded);
            TaskScopeSet madePrivate = TaskDecider.SetPrivate(privateTask, isPrivate: true, Now.AddSeconds(2), ownerId);
            session.Events.StartStream<TaskAggregate>(preSwitchOnPrivateTaskId, privateAdded, madePrivate);
            await session.SaveChangesAsync(cts.Token);
        }

        long switchOnSequence;
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            switchOnSequence = await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeA, Now.AddSeconds(3), cts.Token);
        }

        await using (IQuerySession session = _postgres.Store.QuerySession())
        {
            IReadOnlyList<IEvent> taskEvents = await session.Events.QueryAllRawEvents()
                .Where(e => e.StreamId == preSwitchOnTaskId).ToListAsync(cts.Token);
            taskEvents.Should().NotBeEmpty();
            taskEvents.Should().OnlyContain(
                e => e.Sequence <= switchOnSequence, "this test is only meaningful if the task really is pre-switch-on");
        }

        // A gap-fill (ForOriginNodeId set) is minted whenever a hole is noticed, over and over, on
        // a node that already holds this project's recent history — the one shape that still stops
        // at the switch-on point and declines.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            int gapFillEnvelopes = await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(DomainId.New(), nodeA, SinceOriginSequence: 0, ForStreamId: null),
                Now.AddSeconds(4), trustChain: TrustChain.Empty, cts.Token);
            gapFillEnvelopes.Should().Be(0, "a gap-fill keeps the switch-on exclusion");

            // A bootstrap (everything null) is asked once, by a node holding nothing of this
            // project, and is now served from the start of this node's own log.
            int bootstrapEnvelopes = await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null),
                Now.AddSeconds(5), trustChain: TrustChain.Empty, cts.Token);
            bootstrapEnvelopes.Should().Be(1, "a brand-new node's own bootstrap lifts the switch-on exclusion");

            // The one named stream, explicitly asked for — served in full, switch-on point and all.
            int explicitEnvelopes = await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(
                    DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, preSwitchOnTaskId),
                Now.AddSeconds(6), trustChain: TrustChain.Empty, cts.Token);
            explicitEnvelopes.Should().Be(1, "an explicit stream request lifts the switch-on exclusion");

            int privateEnvelopes = await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(
                    DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, preSwitchOnPrivateTaskId),
                Now.AddSeconds(7), trustChain: TrustChain.Empty, cts.Token);
            privateEnvelopes.Should().Be(0, "a private task is never served, however explicit the ask");

            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(8), cts.Token);
        }

        TransportReadResult read = await transport.ReadSinceAsync(RepositoryPath, nodeA, sinceSeq: 0, cts.Token);
        List<EventReplicationCodec.ReplicatedEventRecord> served = [];
        int declines = 0;
        int answersFinished = 0;
        foreach (TransportEnvelope raw in read.Envelopes)
        {
            MessageEnvelopeV1 envelope = MessageEnvelopeCodec.Decode(raw.Content).Envelope!;
            if (envelope.Kind == MessageKind.EventsUnavailable)
            {
                declines++;
                continue;
            }

            // An answer that served something ends with its own terminal envelope (task 252bc5cf);
            // a decline is already final on its own and gets none.
            if (envelope.Kind == MessageKind.EventsAnswerComplete)
            {
                answersFinished++;
                continue;
            }

            envelope.Kind.Should().Be(MessageKind.Events);
            served.AddRange(EventReplicationCodec.DecodeBatch(envelope.Body)!);
        }

        declines.Should().Be(2, "the gap-fill and the private stream both say so rather than going silent");
        answersFinished.Should().Be(
            2, "each of the two answers that actually served something says it is finished, and neither decline does");
        served.Should().NotBeEmpty();
        served.Should().OnlyContain(
            record => record.StreamId == preSwitchOnTaskId,
            "the private task never travels, in the bootstrap's whole-project answer any more than in "
            + "the explicit request for it — and that explicit request widens to no run stream either, "
            + "since this node holds no run of that task");
    }

    /// <summary>
    /// Task 9eb5b245, observed 2026-09-21: the Mac pulled task 3727884f and it landed Delivered
    /// with laps 0 and sessions 0, because the answer carried the task stream and not the run
    /// streams hanging off it — while the answering node had that same task Done. A run's own
    /// stream id is not derivable from its task's (the join is <c>RunListItem.TaskId</c>), so the
    /// answer has to widen to the runs this node holds for the task it was asked about, each whole
    /// and in this node's own sequence order.
    /// </summary>
    [Fact]
    public async Task A_stream_answer_carries_the_tasks_own_run_streams_too()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid runId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        Guid taskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now, cts.Token);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<RunAggregate>(
                runId,
                new RunDispatched(
                    runId, taskId, nodeA, ownerId, 1, DomainId.New(), "/worktrees/task-run", "task/run",
                    ExecutorMode.Subscription, Now.AddSeconds(1), DispatchingNodeId: nodeA));
            session.Events.Append(runId, new RunCompleted(runId, Now.AddSeconds(2)));
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            int envelopes = await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(
                    DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, taskId),
                Now.AddSeconds(3), trustChain: TrustChain.Empty, cts.Token);
            envelopes.Should().Be(1);
            await session.SaveChangesAsync(cts.Token);
        }

        await using IQuerySession read = _postgres.Store.QuerySession();
        MessageDetails queued = (await read.Query<MessageDetails>()
            .Where(message => message.ProjectId == projectId && message.Kind == MessageKind.Events.Value)
            .FirstOrDefaultAsync(cts.Token))!;
        IReadOnlyList<EventReplicationCodec.ReplicatedEventRecord> served =
            EventReplicationCodec.DecodeBatch(queued.Body!)!;

        served.Should().Contain(record => record.StreamId == taskId, "the task itself is what was asked for");
        served.Where(record => record.StreamId == runId).Should().HaveCount(
            2, "the run travels whole: its genesis and everything after it");
        served.First(record => record.StreamId == runId).EventTypeName.Should().Be(
            typeof(RunDispatched).FullName, "a run's genesis leads its own stream, which the sequence order gives free");
    }

    /// <summary>
    /// Task: a run stream whose first event is a reconstruction rather than a dispatch.
    /// <see cref="RunRecordReconstructed"/> is now classified <see cref="EventScope.ProjectScoped"/>,
    /// so both halves of the live path serve it: <see cref="EventCatchUpResponder.AnswerAsync"/>
    /// serves it genesis first in a stream answer, exactly the sibling test just above for
    /// <see cref="RunDispatched"/>, and <see cref="EventReplicationOutbox.QueuePendingAsync"/> — the
    /// ordinary flush, never a catch-up answer — queues it genesis first too. Before this task, a
    /// node-scoped <see cref="RunRecordReconstructed"/> would have been skipped by both, and this
    /// run's stream would never have travelled at all.
    /// </summary>
    [Fact]
    public async Task A_reconstructed_first_run_stream_is_served_genesis_first_by_both_the_responder_and_the_ordinary_flush()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid runId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventReplicationOutbox replicationOutbox = new(new ReplicationProjectResolver());

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, Environment.MachineName, "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            // Switched on before the task and run below are ever appended, so the ordinary flush
            // below (unlike the responder, which is never bound by this point on an explicit ask)
            // finds them eligible rather than pre-switch-on history.
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeA, Now, cts.Token);
        }

        Guid taskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(1), cts.Token);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<RunAggregate>(
                runId,
                new RunRecordReconstructed(
                    runId, taskId, nodeA, ownerId, "https://github.com/x/y/pull/9", 9, Now.AddSeconds(2)));
            session.Events.Append(runId, new RunCompleted(runId, Now.AddSeconds(3)));
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            int envelopes = await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(
                    DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, taskId),
                Now.AddSeconds(4), trustChain: TrustChain.Empty, cts.Token);
            envelopes.Should().Be(1);
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IQuerySession read = _postgres.Store.QuerySession())
        {
            MessageDetails answered = (await read.Query<MessageDetails>()
                .Where(message => message.ProjectId == projectId && message.Kind == MessageKind.Events.Value)
                .FirstOrDefaultAsync(cts.Token))!;
            IReadOnlyList<EventReplicationCodec.ReplicatedEventRecord> served =
                EventReplicationCodec.DecodeBatch(answered.Body!)!;

            served.Where(record => record.StreamId == runId).Should().HaveCount(2);
            served.First(record => record.StreamId == runId).EventTypeName.Should().Be(
                typeof(RunRecordReconstructed).FullName,
                "the reconstructed genesis leads its own stream in the responder's own answer, exactly as "
                + "RunDispatched already does");
        }

        // The ordinary flush, never a catch-up answer, is the other half this task requires: before
        // the reclassification, RunRecordReconstructed's own NodeScoped tag skipped it here entirely,
        // so this run's whole stream would never have been queued at all.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await replicationOutbox.QueuePendingAsync(session, nodeA, projectId, "owner-a-fingerprint", Now.AddSeconds(5), cts.Token);
        }

        await using (IQuerySession read = _postgres.Store.QuerySession())
        {
            // Filtered to the "project" audience alone: the responder's own earlier answer above is
            // an Events-kind message too, but addressed to the requester by node id rather than
            // broadcast, and would otherwise double the records this query counts.
            IReadOnlyList<MessageDetails> flushed = await read.Query<MessageDetails>()
                .Where(message => message.ProjectId == projectId && message.Kind == MessageKind.Events.Value
                    && message.To == MessageAudience.Project.Value)
                .ToListAsync(cts.Token);
            List<EventReplicationCodec.ReplicatedEventRecord> allQueued =
                [.. flushed.SelectMany(message => EventReplicationCodec.DecodeBatch(message.Body!)!)];

            List<EventReplicationCodec.ReplicatedEventRecord> queuedForRun =
                [.. allQueued.Where(record => record.StreamId == runId)];
            queuedForRun.Should().HaveCount(2, "the ordinary flush now ships the reconstructed run whole, not skipped");
            queuedForRun[0].EventTypeName.Should().Be(
                typeof(RunRecordReconstructed).FullName,
                "the run's own genesis is the lowest sequence on its stream, which the flush's global-sequence "
                + "order gives free");
            queuedForRun[1].EventTypeName.Should().Be(typeof(RunCompleted).FullName);
        }
    }

    /// <summary>
    /// Task 74a7cd0b's own criterion: a member joining a project this week receives every
    /// project-scoped aggregate the answering node holds, from that node's own genesis rather than
    /// from its replication switch-on point, and the aggregates arrive whole enough to project.
    /// The task and its run are the pair that proves the scope filter is on
    /// <c>EventScope.ProjectScoped</c> rather than on stream kind: two different aggregates, two
    /// different streams, interleaved in the answering node's own log, all of it below the
    /// switch-on point that used to bound this answer. A task reading Done on the new node is the
    /// end of that story, since a bootstrap that dropped the run's own events, or stopped at the
    /// switch-on point, leaves the same task reading Queued or nothing at all.
    /// </summary>
    [Fact]
    public async Task A_bootstrap_brings_a_pre_switch_on_task_and_its_run_whole_and_the_new_node_projects_it_as_Done()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectIdA = DomainId.New();
        Guid projectIdB = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationInbox replicationInbox = new(transport);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");

        await using DocumentStore storeB = OpenStore("event_catchup_bootstrap_genesis_node_b");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "Windows", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // The whole story — the task, the run it was claimed for, and the completion that closed
        // both — happens before node A ever switches replication on, which is the history a new
        // member could not reach at all.
        (Guid taskId, Guid runId) = await SeedFinishedTaskWithRunAsync(
            _postgres.Store, projectIdA, ownerId, nodeA, Now.AddSeconds(1), cts.Token);

        long switchOnSequence;
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            switchOnSequence = await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeA, Now.AddSeconds(2), cts.Token);
        }

        await using (IQuerySession session = _postgres.Store.QuerySession())
        {
            IReadOnlyList<IEvent> story = await session.Events.QueryAllRawEvents()
                .Where(e => e.StreamId == taskId || e.StreamId == runId).ToListAsync(cts.Token);
            story.Should().HaveCount(7);
            story.Should().OnlyContain(
                e => e.Sequence <= switchOnSequence, "this test is only meaningful if all of it is pre-switch-on");
        }

        // Node B is brand new: no history of this project at all, so its sweep mints the one
        // bootstrap of its life.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            (await coordinator.RequestBootstrapAsync(
                session, projectIdB, nodeB, "owner-b-fingerprint", [nodeA], TimeSpan.FromMinutes(5), Now.AddSeconds(3),
                cts.Token)).Should().BeTrue();
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectIdB, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(3), cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectIdA, nodeA, "owner-a-fingerprint", Now.AddSeconds(4),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectIdA, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(5), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult bootstrapRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectIdB, nodeB, "owner-b-fingerprint", Now.AddSeconds(6),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            bootstrapRead.EventsApplied.Should().Be(
                7, "every event of both streams applies — four on the task, two on the run, and the completion "
                + "that closed the task behind them");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            TaskListItem task = (await session.LoadAsync<TaskListItem>(taskId, cts.Token))!;
            task.State.Should().Be(
                TaskState.Done, "the new node reads a finished task, not the queued one its first event described");
            task.ProjectId.Should().Be(projectIdB, "under node B's own local project id");

            RunDetails run = (await session.LoadAsync<RunDetails>(runId, cts.Token))!;
            run.State.Should().Be(RunState.Completed, "the run travels with the task, not behind it");
            run.TaskId.Should().Be(taskId);

            IReadOnlyList<IEvent> taskStream = await session.Events.FetchStreamAsync(taskId, token: cts.Token);
            taskStream[0].EventType.Should().Be(
                typeof(TaskAdded), "ordering by the answering node's own global sequence lands each genesis first");
            IReadOnlyList<IEvent> runStream = await session.Events.FetchStreamAsync(runId, token: cts.Token);
            runStream[0].EventType.Should().Be(typeof(RunDispatched));

            (await session.Query<HeldReplicatedEventRecord>().CountAsync(cts.Token)).Should().Be(
                0, "nothing was held: a whole-project bootstrap leaves no partial stream behind");
        }
    }

    /// <summary>
    /// The boundary on the word "whole", proved rather than asserted in prose: a stream the
    /// ANSWERING node itself holds only the tail of (the 14 headless run streams observed on the
    /// Windows node, 2026-09-21) is not served by a bootstrap at all. Nothing in the responder
    /// excludes it by name — <see cref="ReplicationProjectResolver"/> simply cannot say which
    /// project a headless document belongs to (a run document with no <c>RunDispatched</c> under
    /// it carries no task id, and a task document with no <c>TaskAdded</c> under it carries no
    /// project id), and an event whose project cannot be resolved is never forwarded on a guess.
    /// So the new node receives the whole streams and none of the partial ones, which is the
    /// honest outcome: a partial stream stays where its holder can still repair it
    /// (<c>HeadlessReplicatedStreamRepair</c>), and nothing headless is manufactured on a member
    /// who joined this week.
    /// </summary>
    [Fact]
    public async Task A_bootstrap_never_serves_a_stream_the_answering_node_itself_holds_only_the_tail_of()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid originNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectIdA = DomainId.New();
        Guid projectIdB = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationInbox replicationInbox = new(transport);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");

        await using DocumentStore storeB = OpenStore("event_catchup_bootstrap_headless_node_b");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "Windows", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        Guid taskId = await SeedQueuedTaskAsync(_postgres.Store, projectIdA, ownerId, Now.AddSeconds(1), cts.Token);

        // A run stream node A holds the tail of and nothing else, exactly as an earlier build left
        // it: one replicated event applied onto a stream whose own RunDispatched never arrived.
        Guid headlessRunId = DomainId.New();
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            StreamAction start = session.Events.StartStream<RunAggregate>(
                headlessRunId, new RunCompleted(headlessRunId, Now.AddSeconds(2)));
            StampReplicationHeaders(start.Events[^1], originNodeId, DomainId.New(), originSequence: 9);
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            (await coordinator.RequestBootstrapAsync(
                session, projectIdB, nodeB, "owner-b-fingerprint", [nodeA], TimeSpan.FromMinutes(5), Now.AddSeconds(3),
                cts.Token)).Should().BeTrue();
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectIdB, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(3), cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectIdA, nodeA, "owner-a-fingerprint", Now.AddSeconds(4),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectIdA, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(5), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult bootstrapRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectIdB, nodeB, "owner-b-fingerprint", Now.AddSeconds(6),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            bootstrapRead.EventsApplied.Should().Be(3, "the whole task arrives, and the headless run stream does not");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            (await session.LoadAsync<TaskListItem>(taskId, cts.Token)).Should().NotBeNull();
            (await session.Events.FetchStreamStateAsync(headlessRunId, cts.Token)).Should().BeNull(
                "a partial stream stays where its holder can still repair it");
            (await session.Query<HeldReplicatedEventRecord>().CountAsync(cts.Token)).Should().Be(
                0, "and nothing about it is held on the new node either");
        }

        await using (IQuerySession session = _postgres.Store.QuerySession())
        {
            (await session.Events.FetchStreamStateAsync(headlessRunId, cts.Token)).Should().NotBeNull(
                "the answering node still holds its own copy, untouched by having been unable to forward it");
        }
    }

    /// <summary>
    /// Task 74a7cd0b's own second criterion: the answer's own ordering is not the only thing
    /// keeping a bootstrap from leaving a partial stream behind. An answer whose records arrive
    /// tail-first is applied whole anyway, because the v0.10.20 receiving path holds a record
    /// whose stream has no genesis yet and replays it the moment the genesis lands later in the
    /// SAME read (<c>EventReplicationInbox.ApplyHeldTailAsync</c>).
    /// <para>
    /// The answer is built here rather than produced by <see cref="EventCatchUpResponder"/>,
    /// because the responder cannot produce this order. It orders by its own global sequence, and
    /// the one state that would invert a genesis and its tail on the answering node, a stream
    /// applied tail-first there, leaves a headless document that
    /// <see cref="A_bootstrap_never_serves_a_stream_the_answering_node_itself_holds_only_the_tail_of"/>
    /// proves is not served at all. What is under test is the receiving side, which cannot tell
    /// how a sender came by its order and has to survive any of them. The batch is the responder's
    /// own wire shape, queued through the identical <see cref="MessageOutbox"/> call it makes.
    /// </para>
    /// </summary>
    [Fact]
    public async Task An_answer_that_carries_a_tail_before_its_genesis_is_held_and_replayed_in_the_same_read()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid originNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectIdA = DomainId.New();
        Guid projectIdB = DomainId.New();
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationInbox replicationInbox = new(transport);
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");

        await using DocumentStore storeB = OpenStore("event_catchup_tail_first_answer_node_b");

        TaskAdded added = TaskDecider.Add(
            taskId, projectIdA, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, Now, ownerId);
        List<EventReplicationCodec.ReplicatedEventRecord> answer =
        [
            ForeignRecord(taskId, added, originNodeId, originSequence: 1, projectIdA),
            ForeignRecord(taskId, new TaskPublished(taskId, Now, ownerId), originNodeId, 2, projectIdA),
            ForeignRecord(taskId, new TaskAssigned(taskId, ownerId, [], Now, ownerId), originNodeId, 3, projectIdA),
            // The run's tail ahead of the run's own genesis, which is the order under test.
            ForeignRecord(runId, new RunCompleted(runId, Now.AddSeconds(2)), originNodeId, 9, projectIdA),
            ForeignRecord(
                runId,
                new RunDispatched(
                    runId, taskId, originNodeId, ownerId, LeaseGeneration: 1, SessionId: DomainId.New(),
                    WorktreePath: "/tmp/does-not-exist", Branch: "task/tail-first", ExecutorMode.Subscription,
                    Now.AddSeconds(1)),
                originNodeId, 5, projectIdA),
        ];

        // Idea 6be68ee2, trust-ledger findings 4 and 7: nodeA forwards every record above under a
        // foreign origin, so this node's own admission rule only lets them apply inside an answer to
        // a catch-up request THIS node minted — seeded here as a cascade ask naming nodeA a candidate.
        Guid requestId = DomainId.New();
        await SeedCascadeCatchUpRequestAsync(storeB, requestId, projectIdB, [nodeA], Now, cts.Token);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "Windows", Now));
            await MessageOutbox.QueueAsync(
                session, nodeA, projectIdA, "owner-a-fingerprint", MessageAudience.Node(nodeB),
                about: requestId.ToString(), MessageKind.Events, EventReplicationCodec.EncodeBatch(answer), Now,
                cts.Token);
            // The answer's own last word, which the responder queues after its last batch: a held
            // tail the answer's genesis started replays once the whole answer has arrived.
            await MessageOutbox.QueueAsync(
                session, nodeA, projectIdA, "owner-a-fingerprint", MessageAudience.Node(nodeB),
                about: requestId.ToString(), MessageKind.EventsAnswerComplete,
                EventReplicationCodec.EncodeAnswerComplete(new EventReplicationCodec.EventsAnswerCompleteRecord(requestId, 1)),
                Now, cts.Token);
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectIdA, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(3), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult read = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectIdB, nodeB, "owner-b-fingerprint", Now.AddSeconds(4),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            read.EventsApplied.Should().Be(
                5, "the task's own three, the run's genesis, and the tail that was held until it landed");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            IReadOnlyList<IEvent> runStream = await session.Events.FetchStreamAsync(runId, token: cts.Token);
            runStream.Select(candidate => candidate.EventType).Should().Equal(
                [typeof(RunDispatched), typeof(RunCompleted)],
                "the held tail replays behind the genesis, in order, rather than starting a headless stream ahead of it");

            RunDetails run = (await session.LoadAsync<RunDetails>(runId, cts.Token))!;
            run.State.Should().Be(RunState.Completed);
            run.TaskId.Should().Be(taskId);

            (await session.Query<HeldReplicatedEventRecord>().CountAsync(cts.Token)).Should().Be(
                0, "the held record is deleted once its own replay lands, so nothing stays partial");
        }
    }

    /// <summary>
    /// Task: a run stream whose first event is a reconstruction rather than a dispatch. The
    /// sibling of the test just above, proving the identical tail-before-genesis recovery for
    /// <see cref="RunRecordReconstructed"/> now that it is the Run aggregate's own second genesis
    /// (<see cref="AggregateGenesisEventTypes.IsGenesis"/>): a reconstructed-first stream lands
    /// whole on a store with no prior history of it at all, its tail replays behind its genesis in
    /// order, and <see cref="RunListItem"/> — not just <see cref="RunDetails"/> — reads the run
    /// Completed.
    /// </summary>
    [Fact]
    public async Task An_answer_that_carries_a_reconstructed_streams_tail_before_its_genesis_is_held_and_replayed_in_the_same_read()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid originNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectIdA = DomainId.New();
        Guid projectIdB = DomainId.New();
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationInbox replicationInbox = new(transport);
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");

        await using DocumentStore storeB = OpenStore("event_catchup_reconstructed_tail_first_answer_node_b");

        TaskAdded added = TaskDecider.Add(
            taskId, projectIdA, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, Now, ownerId);
        List<EventReplicationCodec.ReplicatedEventRecord> answer =
        [
            ForeignRecord(taskId, added, originNodeId, originSequence: 1, projectIdA),
            ForeignRecord(taskId, new TaskPublished(taskId, Now, ownerId), originNodeId, 2, projectIdA),
            ForeignRecord(taskId, new TaskAssigned(taskId, ownerId, [], Now, ownerId), originNodeId, 3, projectIdA),
            // The run's tail ahead of its own reconstructed genesis, which is the order under test.
            ForeignRecord(runId, new RunCompleted(runId, Now.AddSeconds(2)), originNodeId, 9, projectIdA),
            ForeignRecord(
                runId,
                new RunRecordReconstructed(
                    runId, taskId, originNodeId, ownerId, "https://github.com/x/y/pull/9", 9, Now.AddSeconds(1)),
                originNodeId, 5, projectIdA),
        ];

        // Idea 6be68ee2, trust-ledger findings 4 and 7: seeded as a cascade ask naming nodeA a
        // candidate, so this node's own admission rule lets nodeA's forwarded, foreign-origin records
        // apply (this test's own doc's "ForeignRecord" doc).
        Guid requestId = DomainId.New();
        await SeedCascadeCatchUpRequestAsync(storeB, requestId, projectIdB, [nodeA], Now, cts.Token);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "Windows", Now));
            await MessageOutbox.QueueAsync(
                session, nodeA, projectIdA, "owner-a-fingerprint", MessageAudience.Node(nodeB),
                about: requestId.ToString(), MessageKind.Events, EventReplicationCodec.EncodeBatch(answer), Now,
                cts.Token);
            // The answer's own last word, which the responder queues after its last batch: a held
            // tail the answer's genesis started replays once the whole answer has arrived.
            await MessageOutbox.QueueAsync(
                session, nodeA, projectIdA, "owner-a-fingerprint", MessageAudience.Node(nodeB),
                about: requestId.ToString(), MessageKind.EventsAnswerComplete,
                EventReplicationCodec.EncodeAnswerComplete(new EventReplicationCodec.EventsAnswerCompleteRecord(requestId, 1)),
                Now, cts.Token);
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectIdA, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(3), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult read = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectIdB, nodeB, "owner-b-fingerprint", Now.AddSeconds(4),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            read.EventsApplied.Should().Be(
                5, "the task's own three, the run's reconstructed genesis, and the tail held until it landed");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            IReadOnlyList<IEvent> runStream = await session.Events.FetchStreamAsync(runId, token: cts.Token);
            runStream.Select(candidate => candidate.EventType).Should().Equal(
                [typeof(RunRecordReconstructed), typeof(RunCompleted)],
                "the held tail replays behind the reconstructed genesis, in order, rather than starting a "
                + "headless stream ahead of it");

            RunListItem run = (await session.LoadAsync<RunListItem>(runId, cts.Token))!;
            run.State.Should().Be(RunState.Completed);
            run.TaskId.Should().Be(taskId);
            run.IsReconstructed.Should().BeTrue();

            (await session.Query<HeldReplicatedEventRecord>().CountAsync(cts.Token)).Should().Be(
                0, "the held record is deleted once its own replay lands, so nothing stays partial");
        }
    }

    /// <summary>
    /// Task a56cf16e: <c>h9k project pull --since</c>'s own request shape, answered under the same
    /// explicit-ask rule and applied over streams the asking node already holds. The idempotency
    /// here is the point — a pull is a blunt instrument a human reaches for when something is
    /// missing, and it has to be safe to reach for twice.
    /// <para>
    /// What closes such a pull is the other half (independent pre-PR review, cycle 1, both lenses,
    /// medium): a peer's own answer arriving, never what that answer happened to apply. A pull
    /// answered entirely with events this node already holds applies nothing — the ordinary outcome
    /// of the "am I missing anything?" pull — and one closed on applied content instead would stand
    /// outstanding forever, reported by <c>h9k status</c> and refusing every later pull at the same
    /// or a shallower bound. An unrelated live flush from any member is not that answer, and does
    /// not close it.
    /// </para>
    /// </summary>
    [Fact]
    public async Task A_project_pull_is_answered_from_below_the_switch_on_point_and_closes_on_the_answer_not_a_live_flush()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationOutbox replicationOutbox = new(new ReplicationProjectResolver());
        EventReplicationInbox replicationInbox = new(transport);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");

        await using DocumentStore storeB = OpenStore("event_catchup_project_pull_node_b");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            // MachineName must be this real process's own Environment.MachineName: EventOriginStampingListener
            // (the origin stamp every appended event carries) resolves "which node produced this" by
            // matching NodeDetails.MachineName against the live process's own machine name, never the
            // node's own id or a caller-supplied label — and both queued tasks below are Task/Run acts
            // the classification gate judges by that exact stamp.
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, Environment.MachineName, "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // Both tasks predate node A's own switch-on point, so nothing but an explicit ask can ever
        // get them off node A.
        Guid alreadyHeldTaskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now, cts.Token);
        Guid neverSeenTaskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(1), cts.Token);
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeA, Now.AddSeconds(2), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeB, new NodeRegistered(nodeB, ownerId, "node-b", "Windows", Now));
            await session.SaveChangesAsync(cts.Token);
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeB, Now, cts.Token);
        }

        // Node B pulls the one stream first, the h9k task pull shape, so it genuinely already holds
        // it by the time the project pull answers with it a second time.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            (await coordinator.RequestStreamBroadcastAsync(
                session, projectId, alreadyHeldTaskId, nodeB, "owner-b-fingerprint", Now.AddSeconds(3), cts.Token))
                .Should().Be(StreamRequestOutcome.Queued);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(3), cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeA, "owner-a-fingerprint", Now.AddSeconds(4),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(5), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult read = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(6),
                trustChain: TrustChain.Empty, cts.Token);
            read.EventsApplied.Should().BeGreaterThan(0, "the explicit stream request brings the pre-switch-on stream in");
        }

        int heldEventsBeforeThePull;
        await using (IQuerySession session = storeB.QuerySession())
        {
            heldEventsBeforeThePull = (await session.Events.QueryAllRawEvents()
                .Where(e => e.StreamId == alreadyHeldTaskId).ToListAsync(cts.Token)).Count;
            heldEventsBeforeThePull.Should().BeGreaterThan(0);
        }

        // h9k project pull --since all: everything node A holds for this project, including the
        // stream node B just applied.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            (await coordinator.RequestProjectHistoryBroadcastAsync(
                session, projectId, sinceGlobalSequence: 0, nodeB, "owner-b-fingerprint", Now.AddSeconds(7), cts.Token))
                .Should().BeTrue();
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(7), cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeA, "owner-a-fingerprint", Now.AddSeconds(8),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(9), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult read = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(10),
                trustChain: TrustChain.Empty, cts.Token);
            read.EventsApplied.Should().BeGreaterThan(0, "the never-seen stream arrives on the pull");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            int heldEventsAfterThePull = (await session.Events.QueryAllRawEvents()
                .Where(e => e.StreamId == alreadyHeldTaskId).ToListAsync(cts.Token)).Count;
            heldEventsAfterThePull.Should().Be(
                heldEventsBeforeThePull,
                "a pull that re-serves a stream this node already holds dedupes by origin event id rather than doubling it");

            (await session.Events.QueryAllRawEvents().Where(e => e.StreamId == neverSeenTaskId).ToListAsync(cts.Token))
                .Should().NotBeEmpty("the stream the pull existed to fetch actually landed");

            EventCatchUpRequest pull = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.SinceGlobalSequence != null)
                .FirstOrDefaultAsync(cts.Token))!;
            pull.AnsweredAt.Should().NotBeNull(
                "a project pull closes once an answer applies, or h9k status would report it outstanding forever");
        }

        // A second identical pull finds the answered one closed and asks again — the block is only
        // ever on an OUTSTANDING request reaching at least as far back.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            (await coordinator.RequestProjectHistoryBroadcastAsync(
                session, projectId, sinceGlobalSequence: 0, nodeB, "owner-b-fingerprint", Now.AddSeconds(11), cts.Token))
                .Should().BeTrue();
            (await coordinator.RequestProjectHistoryBroadcastAsync(
                session, projectId, sinceGlobalSequence: 0, nodeB, "owner-b-fingerprint", Now.AddSeconds(12), cts.Token))
                .Should().BeFalse("the one just queued is still outstanding");
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(13), cts.Token);
        }

        // Node A's ordinary live flush of a brand-new task reaches node B before any answer to that
        // second pull does. It applies, and the pull must still be standing afterward: a flush
        // addressed to the whole project is not an answer to anything this node asked for.
        Guid taskAddedAfterThePull = await SeedQueuedTaskAsync(
            _postgres.Store, projectId, ownerId, Now.AddSeconds(14), cts.Token);
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await replicationOutbox.QueuePendingAsync(
                session, nodeA, projectId, "owner-a-fingerprint", Now.AddSeconds(14), cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(14), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult liveRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(15),
                trustChain: TrustChain.Empty, cts.Token);
            liveRead.EventsApplied.Should().BeGreaterThan(0, "an ordinary flush of a brand-new task still applies");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            (await session.Events.QueryAllRawEvents().Where(e => e.StreamId == taskAddedAfterThePull)
                .ToListAsync(cts.Token))
                .Should().NotBeEmpty("the live flush is what brought this one in, not the pull");

            EventCatchUpRequest? stillStanding = await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.SinceGlobalSequence != null && r.AnsweredAt == null)
                .FirstOrDefaultAsync(cts.Token);
            stillStanding.Should().NotBeNull(
                "closing on whatever happened to apply would stop h9k status reporting a pull genuinely still in flight");
        }

        // Node A finally answers the second pull, with everything it holds — every event of which
        // node B has already applied. Nothing applies, and the pull must close anyway.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeA, "owner-a-fingerprint", Now.AddSeconds(16),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(17), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult redundantRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(18),
                trustChain: TrustChain.Empty, cts.Token);
            redundantRead.EventsApplied.Should().Be(0, "node B already holds every event node A's answer carries");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.SinceGlobalSequence != null && r.AnsweredAt == null)
                .ToListAsync(cts.Token))
                .Should().BeEmpty(
                    "an answer that applied nothing is still an answer; a pull that never closes reports itself "
                    + "outstanding forever and refuses every later pull at the same bound");
        }
    }

    /// <summary>
    /// The other way a whole-project pull ends (independent pre-PR review, cycle 1, both lenses,
    /// medium): a peer holding nothing at or above the bound declines, and a broadcast has no
    /// current candidate for that decline to match, no next candidate to advance to, and no
    /// timeout behind it. The decline has to close the ask itself, recording why — otherwise the
    /// pull stands forever and
    /// <see cref="EventCatchUpCoordinator.RequestProjectHistoryBroadcastAsync"/> refuses every
    /// later pull at the same or a shallower bound for good.
    /// </summary>
    [Fact]
    public async Task A_project_pull_closes_on_a_declining_peer_since_a_broadcast_has_no_next_candidate()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeB = DomainId.New();
        Guid nodeC = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        await SeedNodeFileAsync(ledger, nodeC, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");
        (LedgerCommitter committerC, LedgerSigningKey signingKeyC) = Signing("node-c");

        // One store for both node identities, the same shape
        // A_decline_actually_asks_the_next_candidate_rather_than_only_advancing_the_index uses:
        // what is under test is node B's own bookkeeping, and node C holds nothing for this project
        // either way.
        await using DocumentStore storeC = OpenStore("event_catchup_pull_decline_node_c");

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeC, new NodeRegistered(nodeC, DomainId.New(), "node-c", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            (await coordinator.RequestProjectHistoryBroadcastAsync(
                session, projectId, sinceGlobalSequence: 0, nodeB, "owner-b-fingerprint", Now, cts.Token))
                .Should().BeTrue();
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now, cts.Token);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeC, "owner-c-fingerprint", Now.AddSeconds(1),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1, "node C did process the pull, answering with events-unavailable");
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeC, projectId, "shared-project-key", adoptUnassigned: false, committerC,
                signingKeyC, Now.AddSeconds(2), cts.Token);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            EventCatchUpInboxReadResult declineRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeC, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(3),
                trustChain: TrustChain.Empty, cts.Token);
            declineRead.DeclinesObserved.Should().Be(1);
        }

        await using (IQuerySession session = storeC.QuerySession())
        {
            EventCatchUpRequest pull = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.SinceGlobalSequence != null).FirstOrDefaultAsync(cts.Token))!;
            pull.IsOutstanding.Should().BeFalse("the only peer said it holds nothing, and nothing else is coming");
            pull.DeclinedReason.Should().NotBeNullOrWhiteSpace("why it ended is recorded rather than guessed at later");
            pull.Exhausted.Should().BeFalse("a broadcast has no candidate cascade to exhaust");
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            (await coordinator.RequestProjectHistoryBroadcastAsync(
                session, projectId, sinceGlobalSequence: 0, nodeB, "owner-b-fingerprint", Now.AddSeconds(4), cts.Token))
                .Should().BeTrue("a closed pull blocks nothing, so the human can ask again once a peer has the history");
        }
    }

    /// <summary>
    /// Independent pre-PR review, cycle 4, adversarial lens, medium: the same reasoning holds for
    /// the OTHER broadcast shape. One mistyped character of a task id parses as a GUID, finds no
    /// local stream, and queues a broadcast every member declines — and with the decline-close
    /// restricted to the whole-project shape, that request stood outstanding forever, reported by
    /// <c>h9k status</c> for good, with a corrected re-run for the same wrong id told one was
    /// already on its way and no command able to clear it.
    /// </summary>
    [Fact]
    public async Task A_stream_broadcast_no_member_holds_closes_on_the_decline_rather_than_standing_forever()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeB = DomainId.New();
        Guid nodeC = DomainId.New();
        Guid projectId = DomainId.New();
        Guid streamNobodyHolds = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        await SeedNodeFileAsync(ledger, nodeC, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");
        (LedgerCommitter committerC, LedgerSigningKey signingKeyC) = Signing("node-c");

        // One store for both node identities, the same shape the project-pull decline test above
        // uses: what is under test is node B's own bookkeeping, and node C holds nothing either way.
        await using DocumentStore storeC = OpenStore("event_catchup_stream_decline_node_c");

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeC, new NodeRegistered(nodeC, DomainId.New(), "node-c", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            (await coordinator.RequestStreamBroadcastAsync(
                session, projectId, streamNobodyHolds, nodeB, "owner-b-fingerprint", Now, cts.Token))
                .Should().Be(StreamRequestOutcome.Queued);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now, cts.Token);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            (await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeC, "owner-c-fingerprint", Now.AddSeconds(1),
                trustChain: TrustChain.Empty, cts.Token)).RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeC, projectId, "shared-project-key", adoptUnassigned: false, committerC,
                signingKeyC, Now.AddSeconds(2), cts.Token);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            (await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeC, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(3),
                trustChain: TrustChain.Empty, cts.Token)).DeclinesObserved.Should().Be(1);
        }

        await using (IQuerySession session = storeC.QuerySession())
        {
            EventCatchUpRequest request = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForStreamId == streamNobodyHolds)
                .FirstOrDefaultAsync(cts.Token))!;
            request.IsOutstanding.Should().BeFalse("the only peer said it holds nothing, and nothing else is coming");
            request.DeclinedReason.Should().NotBeNullOrWhiteSpace();
            request.Exhausted.Should().BeFalse("a broadcast has no candidate cascade to exhaust");

            // Task c3bdb62e: the decline is an observation, so which node said it and when survive
            // the round trip rather than only the reason text h9k status could never attribute.
            request.Declines.Should().ContainSingle().Which.DeclinedByNodeId.Should().Be(nodeC);
            request.Declines[0].DeclinedAt.Should().Be(Now.AddSeconds(3));
            request.ClosedByDecline.Should().NotBeNull()
                .And.BeEquivalentTo(request.Declines[0], "a decline is what ended this one");
        }

        Guid reAskedRequestId;
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            (await coordinator.RequestStreamBroadcastAsync(
                session, projectId, streamNobodyHolds, nodeB, "owner-b-fingerprint", Now.AddSeconds(4), cts.Token))
                .Should().Be(
                    StreamRequestOutcome.ReAsked,
                    "a closed request blocks nothing, so the human can ask again — and the outcome says it was a "
                    + "re-ask rather than a first ask (task 9eb5b245)");
            reAskedRequestId = (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForStreamId == streamNobodyHolds)
                .ToListAsync(cts.Token)).Single(r => r.IsOutstanding).Id;
        }

        // h9k task pull --again over the one now outstanding: it is closed out as superseded, and
        // the decline that was already travelling for it must not land on it as an answer (task
        // 9eb5b245 — nothing answered it, and an audit field never guesses).
        await using (IDocumentSession session = storeC.LightweightSession())
        {
            (await coordinator.RequestStreamBroadcastAsync(
                session, projectId, streamNobodyHolds, nodeB, "owner-b-fingerprint", Now.AddSeconds(5), cts.Token,
                again: true))
                .Should().Be(StreamRequestOutcome.Superseded);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(6), cts.Token);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            (await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeC, "owner-c-fingerprint", Now.AddSeconds(7),
                trustChain: TrustChain.Empty, cts.Token)).RequestsAnswered.Should().Be(2, "node C declines both asks it just read");
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeC, projectId, "shared-project-key", adoptUnassigned: false, committerC,
                signingKeyC, Now.AddSeconds(8), cts.Token);
        }

        await using (IDocumentSession session = storeC.LightweightSession())
        {
            await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeC, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(9),
                trustChain: TrustChain.Empty, cts.Token);
        }

        await using (IQuerySession session = storeC.QuerySession())
        {
            EventCatchUpRequest superseded = (await session.LoadAsync<EventCatchUpRequest>(reAskedRequestId, cts.Token))!;
            superseded.SupersededAt.Should().NotBeNull();
            superseded.AnsweredAt.Should().BeNull(
                "a decline arriving for a request --again already closed out must not record it as answered");
            (await session.Query<EventCatchUpRequest>()
                .Where(r => r.ProjectId == projectId && r.ForStreamId == streamNobodyHolds)
                .ToListAsync(cts.Token))
                .Should().NotContain(r => r.IsOutstanding, "the replacement was declined in the same read");
        }
    }

    /// <summary>
    /// Self-review finding, task a56cf16e: a project pull and a brand-new node's bootstrap both
    /// carry a null origin node and a null stream, so <see cref="EventCatchUpCoordinator.RequestBootstrapAsync"/>'s
    /// own "is one already outstanding" query matched the pull as well until it was taught to
    /// require a null <see cref="EventCatchUpRequest.SinceGlobalSequence"/> too. The two shapes are
    /// distinct asks and neither suppresses the other.
    /// </summary>
    [Fact]
    public async Task An_outstanding_project_pull_never_suppresses_a_brand_new_nodes_own_bootstrap()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid myNodeId = DomainId.New();
        Guid peerNodeId = DomainId.New();
        Guid projectId = DomainId.New();
        EventCatchUpCoordinator coordinator = new();

        await using IDocumentSession session = _postgres.Store.LightweightSession();

        (await coordinator.RequestProjectHistoryBroadcastAsync(
            session, projectId, sinceGlobalSequence: 500, myNodeId, "owner-fingerprint", Now, cts.Token))
            .Should().BeTrue();

        (await coordinator.RequestBootstrapAsync(
            session, projectId, myNodeId, "owner-fingerprint", [peerNodeId], TimeSpan.FromMinutes(5),
            Now.AddSeconds(1), cts.Token))
            .Should().BeTrue("a pull outstanding for the same project is a different ask, not this bootstrap's own");

        // And the converse: the bootstrap now outstanding does not block a pull either, since a
        // pull only ever matches a request that carries its own sequence bound.
        (await coordinator.RequestProjectHistoryBroadcastAsync(
            session, projectId, sinceGlobalSequence: 0, myNodeId, "owner-fingerprint", Now.AddSeconds(2), cts.Token))
            .Should().BeTrue("asking for everything reaches further back than the outstanding bound, so it is a new ask");

        // What a pull IS blocked by is another pull already reaching at least as far back.
        (await coordinator.RequestProjectHistoryBroadcastAsync(
            session, projectId, sinceGlobalSequence: 900, myNodeId, "owner-fingerprint", Now.AddSeconds(3), cts.Token))
            .Should().BeFalse("one already outstanding covers everything this shallower one would ask for");

        IReadOnlyList<EventCatchUpRequest> all = await session.Query<EventCatchUpRequest>()
            .Where(request => request.ProjectId == projectId).ToListAsync(cts.Token);
        all.Should().HaveCount(3);
        all.Count(request => request.SinceGlobalSequence is null).Should().Be(1, "exactly one of them is the bootstrap");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 4, conformance lens, low: a whole-project pull names no
    /// stream to match and its answer may apply nothing, so "some node-addressed answer went by"
    /// closed it — including an answer to a SIBLING request this node had outstanding at the same
    /// time. <c>h9k status</c> then stopped showing the pull a sweep or more early, and the peer's
    /// real decline for it was ignored on arrival, so no reason was ever recorded.
    /// <see cref="EventCatchUpResponder"/> stamps the answered request's own id into the envelope,
    /// and the pull closes on that id alone.
    /// </summary>
    [Fact]
    public async Task A_sibling_stream_requests_answer_does_not_close_a_project_pull_no_peer_has_answered()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationInbox replicationInbox = new(transport);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");

        await using DocumentStore storeB = OpenStore("event_catchup_sibling_answer_node_b");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            // MachineName must be this real process's own Environment.MachineName: EventOriginStampingListener
            // (the origin stamp every appended event carries) resolves "which node produced this" by
            // matching NodeDetails.MachineName against the live process's own machine name, never the
            // node's own id or a caller-supplied label — and this test's own queued task below is a
            // Task/Run act the classification gate judges by that exact stamp.
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, Environment.MachineName, "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        Guid taskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now, cts.Token);

        // Node B asks for the one stream, and node A answers it — all before node B's own project
        // pull has reached node A at all.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            (await coordinator.RequestStreamBroadcastAsync(
                session, projectId, taskId, nodeB, "owner-b-fingerprint", Now.AddSeconds(1), cts.Token))
                .Should().Be(StreamRequestOutcome.Queued);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(1), cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            (await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeA, "owner-a-fingerprint", Now.AddSeconds(2),
                trustChain: TrustChain.Empty, cts.Token)).RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(3), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            (await coordinator.RequestProjectHistoryBroadcastAsync(
                session, projectId, sinceGlobalSequence: 0, nodeB, "owner-b-fingerprint", Now.AddSeconds(4), cts.Token))
                .Should().BeTrue();
        }

        // Node B reads the stream request's answer with its own pull still unanswered by anyone.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            (await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(5),
                trustChain: TrustChain.Empty, cts.Token)).EventsApplied.Should().BeGreaterThan(0);
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            EventCatchUpRequest streamRequest = (await session.Query<EventCatchUpRequest>()
                .Where(request => request.ProjectId == projectId && request.ForStreamId != null)
                .FirstOrDefaultAsync(cts.Token))!;
            streamRequest.AnsweredAt.Should().NotBeNull("this is the request node A actually answered");

            EventCatchUpRequest pull = (await session.Query<EventCatchUpRequest>()
                .Where(request => request.ProjectId == projectId && request.SinceGlobalSequence != null)
                .FirstOrDefaultAsync(cts.Token))!;
            pull.IsOutstanding.Should().BeTrue(
                "no peer has answered the pull, and h9k status must keep saying so until one does");
        }
    }

    /// <summary>
    /// Independent pre-PR review, cycle 4, adversarial lens, high (and cycle 1's own conformance and
    /// adversarial lenses, high, on the fix itself): a pull serves the pre-switch-on HEAD of a stream
    /// whose post-switch-on tail the asking node already holds (task 6d9236e8's own genesis-required
    /// guard: the tail alone never carries <c>TaskAdded</c>, so it is held rather than starting a
    /// headless document — <see cref="EventReplicationTests.A_held_tail_applies_in_order_once_its_streams_genesis_arrives_in_a_later_sweep"/>
    /// covers that half directly). The pull's own answer is what finally carries the genesis, and
    /// that SAME answer also carries this stream's own middle (<c>TaskPublished</c>,
    /// <c>TaskAssigned</c>) behind it, in order — the one realistic way a held tail's genesis ever
    /// arrives, since an ordinary flush never re-ships a pre-switch-on genesis on its own. The whole
    /// answer applies in its own order before the previously-held tail ever replays
    /// (<c>EventReplicationInbox.ApplyHeldTailAsync</c>, deferred to the end of the read): the
    /// stream's own middle lands normally, ahead of where the tail already sits, and the held
    /// replay's own copy of the tail then dedupes as a no-op against the one this same answer just
    /// redelivered. Every task open on a node at its own switch-on moment is in exactly this shape on
    /// its peers, so nothing here may cost that stream its own middle for good.
    /// </summary>
    [Fact]
    public async Task A_pulled_head_and_middle_land_in_order_ahead_of_a_tail_the_asking_node_already_holds()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        await SeedNodeFileAsync(ledger, nodeB, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationOutbox replicationOutbox = new(new ReplicationProjectResolver());
        EventReplicationInbox replicationInbox = new(transport);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        EventCatchUpCoordinator coordinator = new();
        MessageOutbox messageOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");
        (LedgerCommitter committerB, LedgerSigningKey signingKeyB) = Signing("node-b");

        await using DocumentStore storeB = OpenStore("event_catchup_partial_stream_node_b");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // Both tasks were created before node A ever switched replication on. One of them is then
        // touched AFTER the switch-on point, which is the only half an ordinary flush ships.
        Guid touchedAfterSwitchOnTaskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now, cts.Token);
        Guid untouchedTaskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(1), cts.Token);
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeA, Now.AddSeconds(2), cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.Append(
                touchedAfterSwitchOnTaskId,
                new TaskUnassigned(touchedAfterSwitchOnTaskId, "handed back", Now.AddSeconds(3), ownerId));
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeB, new NodeRegistered(nodeB, ownerId, "node-b", "Windows", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // The ordinary live flush: the one post-switch-on event, and nothing under it.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await replicationOutbox.QueuePendingAsync(
                session, nodeA, projectId, "owner-a-fingerprint", Now.AddSeconds(4), cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(4), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult liveRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(5),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            liveRead.EventsApplied.Should().Be(
                0, "the post-switch-on event never carries TaskAdded, so it is held rather than starting a "
                + "headless document");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            (await session.Events.FetchStreamStateAsync(touchedAfterSwitchOnTaskId, cts.Token)).Should().BeNull(
                "the local stream never starts from a non-genesis record — the tail is held, not applied");
        }

        // h9k project pull --since all: node A serves this stream's pre-switch-on head too, now
        // that an explicit ask lifts the exclusion.
        await using (IDocumentSession session = storeB.LightweightSession())
        {
            (await coordinator.RequestProjectHistoryBroadcastAsync(
                session, projectId, sinceGlobalSequence: 0, nodeB, "owner-b-fingerprint", Now.AddSeconds(6), cts.Token))
                .Should().BeTrue();
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeB, projectId, "shared-project-key", adoptUnassigned: false, committerB,
                signingKeyB, Now.AddSeconds(6), cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeB, projectId, nodeA, "owner-a-fingerprint", Now.AddSeconds(7),
                trustChain: TrustChain.Empty, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(1);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await messageOutbox.FlushAsync(
                session, RepositoryPath, nodeA, projectId, "shared-project-key", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(8), cts.Token);
        }

        await using (IDocumentSession session = storeB.LightweightSession())
        {
            EventReplicationReadResult pullRead = await replicationInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(9),
                trustChain: OwnerChainFor(nodeA), cts.Token);
            pullRead.EventsApplied.Should().Be(
                7, "the partial stream's own genesis, middle, and tail all apply from this one answer, in order "
                + "(4) — the tail's own already-held copy is a no-op once its deferred replay runs behind it — "
                + "and the untouched stream arrives whole (3)");
        }

        await using (IQuerySession session = storeB.QuerySession())
        {
            IReadOnlyList<IEvent> partial =
                await session.Events.FetchStreamAsync(touchedAfterSwitchOnTaskId, token: cts.Token);
            partial.Select(candidate => candidate.EventType).Should().Equal(
                [typeof(TaskAdded), typeof(TaskPublished), typeof(TaskAssigned), typeof(TaskUnassigned)],
                "the pull's own answer carries the whole stream in order, genesis through tail, and applies "
                + "every one of them normally before the previously-held tail's own deferred replay ever runs — "
                + "nothing here scrambles the stream or loses its middle");

            IReadOnlyList<IEvent> whole = await session.Events.FetchStreamAsync(untouchedTaskId, token: cts.Token);
            whole.Should().HaveCount(3, "a stream this node holds nothing of is exactly what a pull does fetch");
            whole[0].EventType.Should().Be(typeof(TaskAdded), "and it arrives in order");

            TaskAggregate fetched =
                (await session.Events.AggregateStreamAsync<TaskAggregate>(untouchedTaskId, token: cts.Token))!;
            fetched.Objective.Should().Be("Ship the thing");
        }
    }

    /// <summary>
    /// Task c3bdb62e: a stream this node holds only the tail of completes on its own. Held records
    /// that outlived a sweep, with no local stream behind them, earn one broadcast stream request
    /// per sweep; the attempt is recorded on the held records themselves; the cooldown keeps the
    /// next sweep quiet; and the third attempt is the last, after which the records are marked
    /// given up and no fourth ask is ever minted. The shape that produces a genuinely unanswerable
    /// tail is a genesis event whose type name the answering build no longer knows, which the
    /// responder skips silently, so "stop" has to be a real stop rather than a longer wait.
    /// </summary>
    [Fact]
    public async Task A_held_tail_earns_one_ask_a_sweep_and_stops_after_three_attempts()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid myNodeId = DomainId.New();
        Guid senderNodeId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid streamId = DomainId.New();
        EventCatchUpCoordinator coordinator = new();
        TimeSpan settleWindow = TimeSpan.FromSeconds(45);
        TimeSpan cooldown = TimeSpan.FromMinutes(5);

        await using DocumentStore store = OpenStore("event_catchup_held_tail_stop");

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Store(HeldRecord(streamId, projectId, senderNodeId, originSequence: 7009, heldAt: Now));
            session.Store(HeldRecord(streamId, projectId, senderNodeId, originSequence: 7010, heldAt: Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // The sweep that finds the hold fresh asks for nothing: a bootstrap in progress holds tails
        // for seconds while their own genesis events are still landing.
        await using (IDocumentSession session = store.LightweightSession())
        {
            (await coordinator.RequestHeldTailStreamsAsync(
                session, projectId, myNodeId, "owner-fingerprint", BuildVersion, settleWindow, cooldown,
                EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, Now.AddSeconds(10), cts.Token))
                .AsksMinted.Should().Be(0, "a hold the ordinary flow has not had one sweep to fix is not a gap yet");
        }

        DateTimeOffset firstAskAt = Now.AddMinutes(2);
        for (int attempt = 1; attempt <= EventCatchUpCoordinator.MaxHeldTailAttempts; attempt++)
        {
            DateTimeOffset askAt = firstAskAt.AddMinutes((attempt - 1) * 10);

            await using (IDocumentSession session = store.LightweightSession())
            {
                (await coordinator.RequestHeldTailStreamsAsync(
                    session, projectId, myNodeId, "owner-fingerprint", BuildVersion, settleWindow, cooldown,
                    EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, askAt, cts.Token))
                    .AsksMinted.Should().Be(1, $"attempt {attempt} is inside the three this node makes");
            }

            // The ask is outstanding and cooling, so the very next sweep adds nothing — the two
            // guards that keep an unanswerable tail off the wire every fifteen seconds.
            await using (IDocumentSession session = store.LightweightSession())
            {
                (await coordinator.RequestHeldTailStreamsAsync(
                    session, projectId, myNodeId, "owner-fingerprint", BuildVersion, settleWindow, cooldown,
                    EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, askAt.AddSeconds(30), cts.Token))
                    .AsksMinted.Should().Be(0, "a request for this stream is already outstanding");
            }

            // What a human running h9k status sees while the ask stands: a stream being chased,
            // never one given up on — the count only moves once the fleet has had its chance.
            await using (IQuerySession session = store.QuerySession())
            {
                (await HeldTailStreams.SummarizeAsync(session, cts.Token))
                    .Should().BeEquivalentTo(
                        new HeldTailSummary(StreamsHeldTailOnly: 1, StreamsGivenUp: 0),
                        "an ask in flight is a stream still being chased");
            }

            // Closed the way a decline closes one, which is what every sweep after this actually
            // faces: not outstanding any more, and still without the genesis.
            await using (IDocumentSession session = store.LightweightSession())
            {
                EventCatchUpRequest outstanding = (await session.Query<EventCatchUpRequest>()
                    .Where(request => request.ProjectId == projectId && request.AnsweredAt == null)
                    .FirstOrDefaultAsync(cts.Token))!;
                EventCatchUpDeclineLog.Record(outstanding, senderNodeId, askAt.AddSeconds(40), "nothing held here");
                outstanding.AnsweredAt = askAt.AddSeconds(40);
                outstanding.ClosedByDecline = outstanding.Declines[^1];
                session.Store(outstanding);
                await session.SaveChangesAsync(cts.Token);
            }

            await using (IDocumentSession session = store.LightweightSession())
            {
                HeldTailSweepResult cooling = await coordinator.RequestHeldTailStreamsAsync(
                    session, projectId, myNodeId, "owner-fingerprint", BuildVersion, settleWindow, cooldown,
                    EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, askAt.AddMinutes(1), cts.Token);
                cooling.AsksMinted.Should().Be(0, "the ask went out a minute ago and the cooldown is five");
                cooling.StreamsGivenUp.Should().Be(0, "a decline inside the cooldown is not the fleet's last word");
            }
        }

        // The sweep that would have minted a fourth ask is the one that gives up instead, which is
        // the first moment the verdict is honest: three asks made, the last of them long closed.
        await using (IDocumentSession session = store.LightweightSession())
        {
            HeldTailSweepResult stopped = await coordinator.RequestHeldTailStreamsAsync(
                session, projectId, myNodeId, "owner-fingerprint", BuildVersion, settleWindow, cooldown,
                EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, firstAskAt.AddHours(4), cts.Token);
            stopped.AsksMinted.Should().Be(0, "three attempts is the stop, however long the cooldown has since elapsed");
            stopped.StreamsGivenUp.Should().Be(1);
            stopped.StreamsToReplay.Should().BeEmpty("no local stream ever started here");
        }

        // And it happens once: the sweep after it finds every record already marked and filtered
        // out of the read entirely.
        await using (IDocumentSession session = store.LightweightSession())
        {
            HeldTailSweepResult afterStop = await coordinator.RequestHeldTailStreamsAsync(
                session, projectId, myNodeId, "owner-fingerprint", BuildVersion, settleWindow, cooldown,
                EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, firstAskAt.AddHours(5), cts.Token);
            afterStop.AsksMinted.Should().Be(0);
            afterStop.StreamsGivenUp.Should().Be(0, "a stream given up on is not given up on twice");
        }

        await using (IQuerySession session = store.QuerySession())
        {
            (await session.Query<EventCatchUpRequest>()
                .Where(request => request.ProjectId == projectId && request.ForStreamId == streamId)
                .CountAsync(cts.Token))
                .Should().Be(EventCatchUpCoordinator.MaxHeldTailAttempts);

            IReadOnlyList<HeldReplicatedEventRecord> held = await session.Query<HeldReplicatedEventRecord>()
                .Where(record => record.StreamId == streamId).ToListAsync(cts.Token);
            held.Should().HaveCount(2, "the tail is still held; what stopped is this node asking for it");
            held.Should().AllSatisfy(record =>
            {
                record.CatchUpAttempts.Should().Be(EventCatchUpCoordinator.MaxHeldTailAttempts);
                record.CatchUpGivenUp.Should().BeTrue();
                record.LastCatchUpAskedAt.Should().NotBeNull();
            });

            HeldTailSummary summary = await HeldTailStreams.SummarizeAsync(session, cts.Token);
            summary.Should().BeEquivalentTo(new HeldTailSummary(StreamsHeldTailOnly: 0, StreamsGivenUp: 1));
        }
    }

    /// <summary>
    /// Task: a run stream whose first event is a reconstruction rather than a dispatch — the
    /// build-version bound lift for the 14 Mac-origin streams the Windows node had already given
    /// up on under v0.10.27. A stream given up while this node ran an older build earns three
    /// fresh asks, automatically, the moment this node's own build changes — no fleet reconcile,
    /// no <c>h9k task pull</c> or <c>h9k project pull</c>, and no human involved at all.
    /// </summary>
    [Fact]
    public async Task A_stream_given_up_on_an_older_build_earns_three_fresh_asks_on_a_newer_one()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid myNodeId = DomainId.New();
        Guid senderNodeId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid streamId = DomainId.New();
        EventCatchUpCoordinator coordinator = new();
        TimeSpan settleWindow = TimeSpan.FromSeconds(45);
        TimeSpan cooldown = TimeSpan.FromMinutes(5);
        const string olderBuild = "0.10.27";
        const string newerBuild = "0.10.31";

        await using DocumentStore store = OpenStore("event_catchup_held_tail_build_version_reset");

        await using (IDocumentSession session = store.LightweightSession())
        {
            HeldReplicatedEventRecord alreadyGivenUp =
                HeldRecord(streamId, projectId, senderNodeId, originSequence: 7009, heldAt: Now);
            alreadyGivenUp.CatchUpAttempts = EventCatchUpCoordinator.MaxHeldTailAttempts;
            alreadyGivenUp.CatchUpGivenUp = true;
            alreadyGivenUp.GivenUpOnBuildVersion = olderBuild;
            alreadyGivenUp.LastCatchUpAskedAt = Now.AddHours(-4);
            session.Store(alreadyGivenUp);
            await session.SaveChangesAsync(cts.Token);
        }

        // A sweep still on the OLD build changes nothing: the give-up still stands against its own
        // build, and asking again would be the exact fourth ask the stop exists to prevent.
        await using (IDocumentSession session = store.LightweightSession())
        {
            HeldTailSweepResult stillOldBuild = await coordinator.RequestHeldTailStreamsAsync(
                session, projectId, myNodeId, "owner-fingerprint", olderBuild, settleWindow, cooldown,
                EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, Now.AddMinutes(1), cts.Token);
            stillOldBuild.AsksMinted.Should().Be(0, "the give-up still stands against the build that marked it");
            stillOldBuild.StreamsGivenUp.Should().Be(0, "already given up, not given up on again this sweep");
        }

        await using (IQuerySession session = store.QuerySession())
        {
            HeldReplicatedEventRecord stillGivenUp = (await session.Query<HeldReplicatedEventRecord>()
                .Where(record => record.StreamId == streamId).FirstOrDefaultAsync(cts.Token))!;
            stillGivenUp.CatchUpGivenUp.Should().BeTrue();
            stillGivenUp.CatchUpAttempts.Should().Be(EventCatchUpCoordinator.MaxHeldTailAttempts);
        }

        // This node's own build changes. The very next sweep resets the give-up before it ever
        // reads which streams to ask about, and this stream earns its first of three fresh asks.
        await using (IDocumentSession session = store.LightweightSession())
        {
            HeldTailSweepResult onNewerBuild = await coordinator.RequestHeldTailStreamsAsync(
                session, projectId, myNodeId, "owner-fingerprint", newerBuild, settleWindow, cooldown,
                EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, Now.AddMinutes(2), cts.Token);
            onNewerBuild.AsksMinted.Should().Be(1, "the newer build earns this stream three fresh asks");
            onNewerBuild.StreamsGivenUp.Should().Be(0);
        }

        await using (IQuerySession session = store.QuerySession())
        {
            HeldReplicatedEventRecord reset = (await session.Query<HeldReplicatedEventRecord>()
                .Where(record => record.StreamId == streamId).FirstOrDefaultAsync(cts.Token))!;
            reset.CatchUpGivenUp.Should().BeFalse();
            reset.GivenUpOnBuildVersion.Should().BeNull("cleared along with the reset, not carried forward stale");
            reset.CatchUpAttempts.Should().Be(1, "reset to zero and then bumped once for the ask this sweep just made");

            HeldTailSummary summary = await HeldTailStreams.SummarizeAsync(session, cts.Token);
            summary.Should().BeEquivalentTo(
                new HeldTailSummary(StreamsHeldTailOnly: 1, StreamsGivenUp: 0),
                "chased again under the newer build, not given up on any more");
        }
    }

    /// <summary>
    /// Task c3bdb62e: a held record whose stream actually exists locally is an artifact of a replay
    /// that never ran, not a missing genesis — so it is never asked about, and it is handed back
    /// for replay rather than left sitting there. This is the one rule in the held-tail ask that
    /// needs a store to state, which is why it is proved here rather than against the pure plan.
    /// </summary>
    [Fact]
    public async Task A_held_record_whose_stream_already_exists_here_is_sent_for_replay_not_asked_about()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid myNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        EventCatchUpCoordinator coordinator = new();

        await using DocumentStore store = OpenStore("event_catchup_held_tail_local_stream");

        Guid taskId = await SeedQueuedTaskAsync(store, projectId, ownerId, Now, cts.Token);

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Store(HeldRecord(taskId, projectId, DomainId.New(), originSequence: 21085, heldAt: Now));
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = store.LightweightSession())
        {
            HeldTailSweepResult swept = await coordinator.RequestHeldTailStreamsAsync(
                session, projectId, myNodeId, "owner-fingerprint", BuildVersion, TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(5),
                EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, Now.AddMinutes(10), cts.Token);
            swept.AsksMinted.Should().Be(0);
            swept.StreamsGivenUp.Should().Be(0);
            swept.StreamsToReplay.Should().Equal(
                [taskId], "the records are waiting on the replay a failed read never ran, not on the fleet");
        }

        await using (IQuerySession session = store.QuerySession())
        {
            (await session.Query<EventCatchUpRequest>().CountAsync(cts.Token)).Should().Be(0);
            HeldReplicatedEventRecord held = (await session.Query<HeldReplicatedEventRecord>()
                .FirstOrDefaultAsync(cts.Token))!;
            held.CatchUpAttempts.Should().Be(0, "an attempt is only ever recorded for an ask actually made");
        }
    }

    /// <summary>
    /// A pull-request review pre-flight stays on the node that ran it. Its five events never reach
    /// the outbox, a catch-up request naming the pre-flight's stream is answered as nothing held
    /// here, and the task stream that records its outcome still travels.
    /// </summary>
    [Fact]
    public async Task A_preflights_events_are_neither_flushed_nor_served_by_a_catch_up_answer()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid completedPreflightId = DomainId.New();
        Guid abandonedPreflightId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventReplicationOutbox replicationOutbox = new(new ReplicationProjectResolver());

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, Environment.MachineName, "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeA, Now, cts.Token);
        }

        Guid taskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(1), cts.Token);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream(
                completedPreflightId,
                new PrReviewPreflightDispatched(
                    completedPreflightId, taskId, DomainId.New(), nodeA, "claude-opus-5-5", "head-1", [], Now.AddSeconds(2)));
            session.Events.Append(completedPreflightId, new PrReviewPreflightReclaimed(completedPreflightId, DomainId.New(), Now.AddSeconds(3)));
            session.Events.Append(
                completedPreflightId,
                new PrReviewPreflightProcessStarted(completedPreflightId, 4242, Now.AddSeconds(3)));
            session.Events.Append(
                completedPreflightId, new PrReviewPreflightCompleted(completedPreflightId, Safe: true, "safe", "ok", Now.AddSeconds(4)));
            session.Events.StartStream(
                abandonedPreflightId,
                new PrReviewPreflightDispatched(
                    abandonedPreflightId, taskId, DomainId.New(), nodeA, "claude-opus-5-5", "head-2", [], Now.AddSeconds(5)));
            session.Events.Append(abandonedPreflightId, new PrReviewPreflightAbandoned(abandonedPreflightId, Now.AddSeconds(6)));
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await replicationOutbox.QueuePendingAsync(session, nodeA, projectId, "owner-a-fingerprint", Now.AddSeconds(7), cts.Token);
        }

        await using (IQuerySession read = _postgres.Store.QuerySession())
        {
            IReadOnlyList<MessageDetails> flushed = await read.Query<MessageDetails>()
                .Where(message => message.ProjectId == projectId && message.Kind == MessageKind.Events.Value
                    && message.To == MessageAudience.Project.Value)
                .ToListAsync(cts.Token);
            List<EventReplicationCodec.ReplicatedEventRecord> queued =
                [.. flushed.SelectMany(message => EventReplicationCodec.DecodeBatch(message.Body!)!)];

            queued.Should().Contain(record => record.StreamId == taskId, "the task stream the pre-flight sits behind still travels");
            queued.Should().NotContain(
                record => record.StreamId == completedPreflightId || record.StreamId == abandonedPreflightId,
                "none of a pre-flight's own events is put in the outbox");
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            int envelopes = await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(
                    DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, completedPreflightId),
                Now.AddSeconds(8), trustChain: TrustChain.Empty, cts.Token);
            envelopes.Should().Be(0, "a request for a pre-flight's stream finds nothing to serve");
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IQuerySession read = _postgres.Store.QuerySession())
        {
            (await read.Query<MessageDetails>()
                .Where(message => message.ProjectId == projectId && message.Kind == MessageKind.EventsUnavailable.Value
                    && message.To == MessageAudience.Node(requesterNodeId).Value)
                .CountAsync(cts.Token))
                .Should().Be(1, "the requester is told nothing is held here, so its ask closes on the decline");
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await responder.AnswerAsync(
                session, RepositoryPath, nodeA, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, taskId),
                Now.AddSeconds(9), trustChain: TrustChain.Empty, cts.Token);
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IQuerySession read = _postgres.Store.QuerySession())
        {
            IReadOnlyList<MessageDetails> answers = await read.Query<MessageDetails>()
                .Where(message => message.ProjectId == projectId && message.Kind == MessageKind.Events.Value
                    && message.To == MessageAudience.Node(requesterNodeId).Value)
                .ToListAsync(cts.Token);
            List<EventReplicationCodec.ReplicatedEventRecord> served =
                [.. answers.SelectMany(message => EventReplicationCodec.DecodeBatch(message.Body!)!)];
            served.Should().Contain(record => record.StreamId == taskId);
            served.Should().NotContain(
                record => record.StreamId == completedPreflightId || record.StreamId == abandonedPreflightId,
                "a task's stream answer carries its run streams and never its pre-flights'");
        }
    }

    /// <summary>
    /// A peer still on a build that ships pre-flight events keeps sending them. A fixed node
    /// refuses each one: on a node that has never seen the stream nothing starts and nothing is
    /// held, and on the node that dispatched the pre-flight its own document is left exactly as it
    /// was. A task event in the same answer still applies, so the refusals are not the whole
    /// delivery failing.
    /// </summary>
    [Fact]
    public async Task A_preflight_event_delivered_by_a_peer_is_neither_applied_nor_held()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid ownerId = DomainId.New();
        Guid peerProjectId = DomainId.New();
        Guid taskId = DomainId.New();
        Guid completedPreflightId = DomainId.New();
        Guid abandonedPreflightId = DomainId.New();
        Guid peerNodeId = DomainId.New();

        TaskAdded added = TaskDecider.Add(
            taskId, peerProjectId, "Review it", ["it is reviewed"], TaskType.PrReview, null, null, null, Now, ownerId);
        List<(Guid StreamId, object Event)> answer =
        [
            (taskId, added),
            (completedPreflightId, new PrReviewPreflightDispatched(
                completedPreflightId, taskId, DomainId.New(), peerNodeId, "claude-opus-5-5", "head-1", [], Now)),
            (completedPreflightId, new PrReviewPreflightReclaimed(completedPreflightId, DomainId.New(), Now)),
            (completedPreflightId, new PrReviewPreflightCompleted(completedPreflightId, Safe: true, "safe", "ok", Now)),
            (abandonedPreflightId, new PrReviewPreflightDispatched(
                abandonedPreflightId, taskId, DomainId.New(), peerNodeId, "claude-opus-5-5", "head-2", [], Now)),
            (abandonedPreflightId, new PrReviewPreflightAbandoned(abandonedPreflightId, Now)),
        ];

        // A node that has never seen either pre-flight stream.
        Guid neverSeenNodeId = DomainId.New();
        Guid neverSeenProjectId = DomainId.New();
        await using DocumentStore neverSeen = OpenStore("event_catchup_preflight_never_seen");
        EventReplicationReadResult first = await PeerAnswerDelivery.DeliverAsync(
            _postgres, neverSeen, neverSeenNodeId, neverSeenProjectId, answer, cts.Token);
        first.EventsApplied.Should().Be(1, "only the task event applies; every pre-flight event is refused");

        await using (IQuerySession session = neverSeen.QuerySession())
        {
            (await session.Query<PrReviewPreflightDetails>().CountAsync(cts.Token)).Should().Be(0);
            (await session.Events.FetchStreamAsync(completedPreflightId, token: cts.Token)).Should().BeEmpty();
            (await session.Events.FetchStreamAsync(abandonedPreflightId, token: cts.Token)).Should().BeEmpty();
            (await session.Query<HeldReplicatedEventRecord>().CountAsync(cts.Token)).Should().Be(0, "a refused event is not held");
        }

        // The node that dispatched them: the peer's copies change nothing on its own documents.
        Guid dispatchingNodeId = DomainId.New();
        Guid dispatchingProjectId = DomainId.New();
        await using DocumentStore dispatching = OpenStore("event_catchup_preflight_dispatching");
        await using (IDocumentSession session = dispatching.LightweightSession())
        {
            session.Events.StartStream(
                completedPreflightId,
                new PrReviewPreflightDispatched(
                    completedPreflightId, taskId, DomainId.New(), dispatchingNodeId, "claude-opus-5-5", "head-1", [], Now));
            session.Events.StartStream(
                abandonedPreflightId,
                new PrReviewPreflightDispatched(
                    abandonedPreflightId, taskId, DomainId.New(), dispatchingNodeId, "claude-opus-5-5", "head-2", [], Now));
            await session.SaveChangesAsync(cts.Token);
        }

        EventReplicationReadResult second = await PeerAnswerDelivery.DeliverAsync(
            _postgres, dispatching, dispatchingNodeId, dispatchingProjectId, answer, cts.Token);
        second.EventsApplied.Should().Be(1);

        await using (IQuerySession session = dispatching.QuerySession())
        {
            PrReviewPreflightDetails completed = (await session.LoadAsync<PrReviewPreflightDetails>(completedPreflightId, cts.Token))!;
            completed.CompletedAt.Should().BeNull("the peer's verdict is not applied over the node's own pre-flight");
            completed.NodeId.Should().Be(dispatchingNodeId);
            PrReviewPreflightDetails abandoned = (await session.LoadAsync<PrReviewPreflightDetails>(abandonedPreflightId, cts.Token))!;
            abandoned.AbandonedAt.Should().BeNull();
            (await session.Events.FetchStreamAsync(completedPreflightId, token: cts.Token)).Should().HaveCount(1);
            (await session.Events.FetchStreamAsync(abandonedPreflightId, token: cts.Token)).Should().HaveCount(1);
            (await session.Query<HeldReplicatedEventRecord>().CountAsync(cts.Token)).Should().Be(0);
        }
    }

    /// <summary>
    /// Pre-flight records an older build already holds leave the held table on the first sweep of
    /// their project, before the upgrade's own give-up reset can hand them a fresh round of asks;
    /// a held record of any other type keeps its ask count and its give-up mark.
    /// </summary>
    [Fact]
    public async Task The_first_sweep_removes_held_preflight_records_and_asks_about_none_of_them()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid myNodeId = DomainId.New();
        Guid senderNodeId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid taskId = DomainId.New();
        Guid preflightId = DomainId.New();
        Guid otherStreamId = DomainId.New();
        EventCatchUpCoordinator coordinator = new();
        TimeSpan settleWindow = TimeSpan.FromSeconds(45);
        TimeSpan cooldown = TimeSpan.FromMinutes(5);
        const string olderBuild = "0.10.27";

        await using DocumentStore store = OpenStore("event_catchup_held_preflight_cleared");

        object[] preflightEvents =
        [
            new PrReviewPreflightDispatched(preflightId, taskId, DomainId.New(), senderNodeId, "m", "h", [], Now),
            new PrReviewPreflightCompleted(preflightId, Safe: true, "safe", "ok", Now),
            new PrReviewPreflightAbandoned(preflightId, Now),
            new PrReviewPreflightReclaimed(preflightId, DomainId.New(), Now),
        ];

        await using (IDocumentSession session = store.LightweightSession())
        {
            long sequence = 7000;
            foreach (object preflightEvent in preflightEvents)
            {
                HeldReplicatedEventRecord held = HeldRecord(preflightId, projectId, senderNodeId, ++sequence, Now);
                held.RecordJson = EventReplicationCodec.EncodeRecord(
                    ForeignRecord(preflightId, preflightEvent, senderNodeId, sequence, DomainId.New()));
                // The upgrade case: given up on an older build, which the reset below would re-open.
                held.CatchUpGivenUp = true;
                held.CatchUpAttempts = EventCatchUpCoordinator.MaxHeldTailAttempts;
                held.GivenUpOnBuildVersion = olderBuild;
                session.Store(held);
            }

            HeldReplicatedEventRecord other = HeldRecord(otherStreamId, projectId, senderNodeId, 7100, Now);
            other.RecordJson = EncodeForeign(otherStreamId, new TaskPublished(otherStreamId, Now, DomainId.New()), senderNodeId, 7100);
            other.CatchUpGivenUp = true;
            other.CatchUpAttempts = EventCatchUpCoordinator.MaxHeldTailAttempts;
            other.GivenUpOnBuildVersion = BuildVersion;
            other.LastCatchUpAskedAt = Now.AddHours(-1);
            session.Store(other);

            // A completed reconcile whose answer landed while both streams were held: the count it
            // stored is the second place h9k status reports held streams, and nothing re-asks a
            // completed reconcile to refresh it.
            FleetProjectReconcile reconcile = FleetReconcileRules.NewRecord(senderNodeId, projectId, DomainId.New(), Now);
            FleetReconcileRules.NoteAnswerEnvelopes(reconcile, envelopes: 1, recordsApplied: 0, Now.AddMinutes(1));
            FleetReconcileRules.NoteComplete(reconcile, envelopeCount: 1, Now.AddMinutes(2));
            reconcile.HeldTailOnlyStreams = 2;
            session.Store(reconcile);
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = store.LightweightSession())
        {
            HeldTailSweepResult sweep = await coordinator.RequestHeldTailStreamsAsync(
                session, projectId, myNodeId, "owner-fingerprint", BuildVersion, settleWindow, cooldown,
                EventCatchUpCoordinator.MaxHeldTailAsksPerSweep, Now.AddMinutes(10), cts.Token);
            sweep.AsksMinted.Should().Be(0, "a held pre-flight record is not asked about, even on a newer build");
        }

        await using (IQuerySession session = store.QuerySession())
        {
            (await session.Query<EventCatchUpRequest>().CountAsync(cts.Token)).Should().Be(0);

            IReadOnlyList<HeldReplicatedEventRecord> remaining = await session.Query<HeldReplicatedEventRecord>().ToListAsync(cts.Token);
            remaining.Should().ContainSingle().Which.StreamId.Should().Be(otherStreamId);
            HeldReplicatedEventRecord kept = remaining[0];
            kept.CatchUpAttempts.Should().Be(EventCatchUpCoordinator.MaxHeldTailAttempts);
            kept.CatchUpGivenUp.Should().BeTrue();
            kept.GivenUpOnBuildVersion.Should().Be(BuildVersion);

            (await HeldTailStreams.SummarizeAsync(session, cts.Token)).Should().BeEquivalentTo(
                new HeldTailSummary(StreamsHeldTailOnly: 0, StreamsGivenUp: 1),
                "status no longer counts the pre-flight streams as held or given up");

            FleetProjectReconcile corrected = (await session.LoadAsync<FleetProjectReconcile>(
                EventReplicationStreamId.ForFleetReconcile(senderNodeId, projectId), cts.Token))!;
            corrected.HeldTailOnlyStreams.Should().Be(1, "the reconcile's stored count drops the pre-flight stream too");
            StatusCommand.FleetReconcileLine(corrected, "sample-project").Should().Contain("1 stream(s) held tail-only");
        }
    }

    private static string EncodeForeign(Guid streamId, object @event, Guid originNodeId, long originSequence) =>
        EventReplicationCodec.EncodeRecord(ForeignRecord(streamId, @event, originNodeId, originSequence, DomainId.New()));

    /// <summary>A tail event held for want of its stream's genesis — the shape
    /// <c>EventReplicationInbox.ApplyAsync</c> persists when a run's events arrive without the
    /// <c>RunDispatched</c> that started the stream.</summary>
    private static HeldReplicatedEventRecord HeldRecord(
        Guid streamId, Guid projectId, Guid senderNodeId, long originSequence, DateTimeOffset heldAt) => new()
        {
            Id = DomainId.New(),
            StreamId = streamId,
            ProjectId = projectId,
            SenderNodeId = senderNodeId,
            OriginProjectKey = "shared-project-key",
            RecordJson = "{}",
            OriginSequence = originSequence,
            OriginNodeId = senderNodeId,
            HeldAt = heldAt,
        };

    /// A whole finished story on one node: a task added, published, assigned and claimed, the run
    /// that claim dispatched and completed, and the completion that closed the task behind it.
    /// Three transactions, so the two streams genuinely interleave in this node's own global
    /// sequence rather than arriving as two tidy blocks — which is the ordering a catch-up answer
    /// then forwards.
    /// </summary>
    private static async Task<(Guid TaskId, Guid RunId)> SeedFinishedTaskWithRunAsync(
        IDocumentStore store, Guid projectId, Guid ownerId, Guid nodeId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();

        await using (IDocumentSession session = store.LightweightSession())
        {
            TaskAdded added = TaskDecider.Add(
                taskId, projectId, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, now, ownerId);
            TaskAggregate task = new();
            task.Apply(added);
            TaskPublished published = new(taskId, now, ownerId);
            task.Apply(published);
            TaskAssigned assigned = new(taskId, ownerId, [], now, ownerId);
            task.Apply(assigned);
            TaskClaimed claimed = TaskDecider.Claim(task, nodeId, ownerId, runId, now.AddSeconds(1));
            session.Events.StartStream<TaskAggregate>(taskId, added, published, assigned, claimed);
            await session.SaveChangesAsync(cancellationToken);
        }

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.StartStream<RunAggregate>(runId, new RunDispatched(
                runId, taskId, nodeId, ownerId, LeaseGeneration: 1, SessionId: DomainId.New(),
                WorktreePath: "/tmp/does-not-exist", Branch: "task/ship-the-thing", ExecutorMode.Subscription,
                now.AddSeconds(1)));
            session.Events.Append(runId, new RunCompleted(runId, now.AddSeconds(2)));
            await session.SaveChangesAsync(cancellationToken);
        }

        await using (IDocumentSession session = store.LightweightSession())
        {
            session.Events.Append(
                taskId, new TaskCompleted(taskId, runId, "https://github.com/x/y/pull/7", now.AddSeconds(3)));
            await session.SaveChangesAsync(cancellationToken);
        }

        return (taskId, runId);
    }

    /// <summary>One record of a catch-up answer, in the wire shape
    /// <see cref="EventCatchUpResponder"/> builds: a third node's own event, serialized the
    /// identical way, under its true origin rather than the answering node's.</summary>
    private static EventReplicationCodec.ReplicatedEventRecord ForeignRecord(
        Guid streamId, object @event, Guid originNodeId, long originSequence, Guid originProjectId) =>
        new(
            streamId,
            @event.GetType().FullName!,
            System.Text.Json.JsonSerializer.Serialize(@event, @event.GetType()),
            DomainId.New(),
            originSequence,
            originNodeId,
            "owner-a-fingerprint",
            Now,
            originProjectId);

    /// <summary>The headers <c>EventReplicationInbox.ApplyAsync</c> stamps on an event it applied
    /// by replication, set by hand so a seeded event carries a true origin other than this store's
    /// own — the identical helper <c>HeadlessReplicatedStreamRepairTests</c> uses.</summary>
    private static void StampReplicationHeaders(IEvent appended, Guid originNodeId, Guid originEventId, long originSequence)
    {
        appended.SetHeader(ReplicationEventHeaders.OriginNodeId, originNodeId.ToString());
        appended.SetHeader(ReplicationEventHeaders.OriginOwnerRootFingerprint, "owner-a-fingerprint");
        appended.SetHeader(ReplicationEventHeaders.OriginEventId, originEventId.ToString());
        appended.SetHeader(ReplicationEventHeaders.OriginSequence, originSequence.ToString());
        appended.SetHeader(ReplicationEventHeaders.ReceivedFromNodeId, originNodeId.ToString());
        appended.SetHeader(ReplicationEventHeaders.ReceivedAt, Now.ToString("O"));
    }

    /// <summary>
    /// Idea 6be68ee2, trust-ledger findings 4 and 7: a hand-crafted <see cref="ForeignRecord"/> answer
    /// admits its own foreign-origin records only when the receiving node's own store already names a
    /// matching <see cref="EventCatchUpRequest"/> this test's own About id resolves to — the receiver
    /// never takes a sender's own say-so for who it may speak for. Seeds a cascade-shaped request
    /// (<paramref name="candidates"/> non-empty) naming <paramref name="requestId"/>, the same id the
    /// test's own <c>about</c> field carries, so <see cref="EventReplicationInbox.IsForwardedRecordAdmitted"/>
    /// finds the answering sender among its own ranked candidates.
    /// </summary>
    private static async Task SeedCascadeCatchUpRequestAsync(
        IDocumentStore store, Guid requestId, Guid projectId, IReadOnlyList<Guid> candidates, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        session.Store(new EventCatchUpRequest
        {
            Id = requestId,
            ProjectId = projectId,
            Candidates = [.. candidates],
            CandidateIndex = 0,
            SentAt = now,
        });
        await session.SaveChangesAsync(cancellationToken);
    }

    /// <summary>idea 6be68ee2, trust-ledger finding 13: this class's own doc names the harm — a
    /// foreign-keyed catch-up request answered with this project's whole event history, because the
    /// old per-class check only ever ran once an envelope's own key was already exactly 26
    /// characters, waving a null key through as "no opinion" regardless of what the receiving
    /// project already knew about its own. This proves the shared <see cref="ProjectKeyMismatch"/>
    /// predicate closes it here too: a brand-new-node bootstrap request (the broadest shape there
    /// is — every project-scoped event this node holds) carrying no project key at all, addressed to
    /// a node whose project already has a key of its own, is refused before it is ever answered.</summary>
    [Fact]
    public async Task A_null_project_key_on_a_bootstrap_request_is_refused_before_it_is_ever_answered()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        const string thisProjectsOwnKey = "01ARZ3NDEKTSV4RRFFQ69G5FJA";

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        EventCatchUpInbox catchUpInbox = new(transport, responder);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = Signing("node-a");

        // Node B genuinely holds real history for this project — exactly the content a foreign-keyed
        // bootstrap request would otherwise leak in full.
        await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now, cts.Token);

        EventReplicationCodec.EventsRequestRecord bootstrapRequest = new(
            DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null);
        MessageEnvelopeV1 nullKeyEnvelope = new(
            Seq: 1, Now, nodeA, "owner-a-fingerprint", MessageAudience.Node(nodeB), About: null, MessageKind.EventsRequest,
            EventReplicationCodec.EncodeRequest(bootstrapRequest), ProjectKey: null);
        await transport.FlushAsync(
            RepositoryPath, nodeA, [new TransportEnvelope(1, MessageEnvelopeCodec.Encode(nullKeyEnvelope))], committerA,
            signingKeyA, cts.Token);

        TrustChain liveTrustChain = new(new Dictionary<string, TrustedOwner>(), [], ProjectKey: thisProjectsOwnKey);

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            EventCatchUpInboxReadResult catchUpRead = await catchUpInbox.ReadFromAsync(
                session, RepositoryPath, nodeA, projectId, nodeB, "owner-b-fingerprint", Now.AddSeconds(1),
                trustChain: liveTrustChain, cts.Token);
            catchUpRead.RequestsAnswered.Should().Be(
                0, "a null project key is refused before this bootstrap request is ever answered, once this "
                + "project already knows its own key");
        }

        // Node B's own outbox never received anything at all — proof the refusal happened before
        // EventCatchUpResponder.AnswerAsync ever queued a reply, not merely that this test never
        // checked for one. AnswerAsync only ever calls MessageOutbox.QueueAsync, which queues locally
        // rather than through the transport (independent pre-PR review, cycle 1, conformance lens,
        // low: a transport.ReadSinceAsync check here can never fail either way, since nothing in this
        // test ever flushes to the transport) — querying MessageDetails directly is the real proof.
        await using (IQuerySession read = _postgres.Store.QuerySession())
        {
            IReadOnlyList<MessageDetails> queuedForB = await read.Query<MessageDetails>()
                .Where(message => message.ProjectId == projectId && message.To == MessageAudience.Node(nodeB).Value)
                .ToListAsync(cts.Token);
            queuedForB.Should().BeEmpty("no answer was ever queued for the refused request");
        }
    }

    /// <summary>
    /// A gap-fill names one origin and a bound on that origin's own sequence, and nothing else. The
    /// answering node holds its own native events and replicated events from two other nodes on
    /// streams of the same project; the answer carries only the named origin's events past the
    /// bound, in this node's own global sequence order, whatever else sits around them.
    /// </summary>
    [Fact]
    public async Task A_gap_fill_answers_only_the_named_origins_events_past_its_bound_in_global_order()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid nodeC = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        await RegisterAndSwitchOnAsync(_postgres.Store, nodeA, ownerId, cts.Token);

        // Interleaved on purpose, so the answer's order is only right if it follows the global sequence.
        await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(1), cts.Token);
        Guid firstTaskOfB = await SeedReplicatedTaskAsync(_postgres.Store, projectId, ownerId, nodeB, firstOriginSequence: 1, cts.Token);
        await SeedReplicatedTaskAsync(_postgres.Store, projectId, ownerId, nodeC, firstOriginSequence: 1, cts.Token);
        await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(2), cts.Token);
        Guid secondTaskOfB = await SeedReplicatedTaskAsync(_postgres.Store, projectId, ownerId, nodeB, firstOriginSequence: 4, cts.Token);
        await SeedReplicatedTaskAsync(_postgres.Store, projectId, ownerId, nodeC, firstOriginSequence: 4, cts.Token);

        List<EventReplicationCodec.ReplicatedEventRecord> served = await AnswerGapFillAsync(
            responder, nodeA, projectId, requesterNodeId, nodeB, sinceOriginSequence: 2, cts.Token);

        served.Select(record => record.OriginSequence).Should().Equal(
            [3, 4, 5, 6], "only node B's events past the requester's bound of 2 travel, in global sequence order");
        served.Should().OnlyContain(record => record.OriginNodeId == nodeB);
        served.Select(record => record.StreamId).Should().Equal(firstTaskOfB, secondTaskOfB, secondTaskOfB, secondTaskOfB);
    }

    /// <summary>
    /// The live stall: a gap-fill was answered by reading every event in the store and looking up
    /// each one's project ownership (several database round trips apiece) before the origin and
    /// bound were ever checked, inline in the message sweep. An answer's database work now follows
    /// what it returns, so neither events of other origins nor the named origin's own history at or
    /// below the bound add a single request, however many of them there are.
    /// </summary>
    [Fact]
    public async Task A_gap_fill_costs_no_more_requests_for_other_origins_or_history_at_or_below_its_bound()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(5));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid nodeC = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        const long bound = 100;

        FakeLedger ledger = new();
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        await RegisterAndSwitchOnAsync(_postgres.Store, nodeA, ownerId, cts.Token);
        await SeedReplicatedTaskAsync(_postgres.Store, projectId, ownerId, nodeB, firstOriginSequence: bound + 1, cts.Token);

        long baseline = await CountGapFillRequestsAsync(responder, nodeA, projectId, requesterNodeId, nodeB, bound, cts.Token);

        for (int i = 0; i < 15; i++)
        {
            await SeedReplicatedTaskAsync(_postgres.Store, projectId, ownerId, nodeC, firstOriginSequence: (i * 3) + 1, cts.Token);
            await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(i), cts.Token);
        }

        long withOtherOrigins = await CountGapFillRequestsAsync(responder, nodeA, projectId, requesterNodeId, nodeB, bound, cts.Token);
        withOtherOrigins.Should().Be(baseline, "events of other origins are excluded before anything is looked up for them");

        for (int i = 0; i < 30; i++)
        {
            await SeedReplicatedTaskAsync(_postgres.Store, projectId, ownerId, nodeB, firstOriginSequence: (i * 3) + 1, cts.Token);
        }

        long withHistoryAtOrBelowBound = await CountGapFillRequestsAsync(
            responder, nodeA, projectId, requesterNodeId, nodeB, bound, cts.Token);
        withHistoryAtOrBelowBound.Should().Be(
            baseline, "history the requester already holds is excluded before its stream's ownership is looked up");

        List<EventReplicationCodec.ReplicatedEventRecord> served = await AnswerGapFillAsync(
            responder, nodeA, projectId, requesterNodeId, nodeB, bound, cts.Token);
        served.Select(record => record.OriginSequence).Should().Equal(bound + 1, bound + 2, bound + 3);
    }

    /// <summary>
    /// A gap-fill naming the answering node itself is served from its native events, whose origin
    /// is the stamped node id. An event stamped with the empty sentinel (appended before this
    /// machine's node was known) falls back to the answering node; one stamped with another node's
    /// real id belongs to that node, so it rides a gap-fill naming that node and not this one.
    /// </summary>
    [Fact]
    public async Task A_gap_fill_naming_this_node_is_served_its_native_events_by_their_stamped_node()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid machineNode = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        await RegisterAndSwitchOnAsync(_postgres.Store, nodeA, ownerId, cts.Token);

        Guid sentinelStampedTaskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(1), cts.Token);

        // Registered under this process's own machine name, so the stamping listener names it on
        // every event appended from here on.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(
                machineNode, new NodeRegistered(machineNode, ownerId, Environment.MachineName, "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        Guid machineStampedTaskId = await SeedQueuedTaskAsync(_postgres.Store, projectId, ownerId, Now.AddSeconds(2), cts.Token);

        await using (IQuerySession session = _postgres.Store.QuerySession())
        {
            IReadOnlyList<IEvent> stamped = await session.Events.QueryAllRawEvents()
                .Where(e => e.StreamId == sentinelStampedTaskId || e.StreamId == machineStampedTaskId)
                .ToListAsync(cts.Token);
            stamped.Where(e => e.StreamId == sentinelStampedTaskId).Should().OnlyContain(
                e => (string?)e.GetHeader(EventOriginStampingListener.NodeIdHeader) == Guid.Empty.ToString());
            stamped.Where(e => e.StreamId == machineStampedTaskId).Should().OnlyContain(
                e => (string?)e.GetHeader(EventOriginStampingListener.NodeIdHeader) == machineNode.ToString());
        }

        List<EventReplicationCodec.ReplicatedEventRecord> servedForThisNode = await AnswerGapFillAsync(
            responder, nodeA, projectId, requesterNodeId, nodeA, sinceOriginSequence: 0, cts.Token);
        servedForThisNode.Should().HaveCount(3);
        servedForThisNode.Should().OnlyContain(
            record => record.StreamId == sentinelStampedTaskId && record.OriginNodeId == nodeA,
            "an event stamped with the empty sentinel falls back to this node as its origin");

        List<EventReplicationCodec.ReplicatedEventRecord> servedForMachineNode = await AnswerGapFillAsync(
            responder, nodeA, projectId, requesterNodeId, machineNode, sinceOriginSequence: 0, cts.Token);
        servedForMachineNode.Should().HaveCount(3);
        servedForMachineNode.Should().OnlyContain(
            record => record.StreamId == machineStampedTaskId && record.OriginNodeId == machineNode,
            "an event stamped with another node's real id belongs to that node");

        long boundBelowLastSentinelEvent = servedForThisNode[1].OriginSequence;
        List<EventReplicationCodec.ReplicatedEventRecord> servedPastBound = await AnswerGapFillAsync(
            responder, nodeA, projectId, requesterNodeId, nodeA, boundBelowLastSentinelEvent, cts.Token);
        servedPastBound.Should().ContainSingle().Which.OriginSequence.Should().Be(servedForThisNode[2].OriginSequence);
    }

    /// <summary>
    /// The database filter has to read a header the way <see cref="ReplicationEventOriginResolver.Resolve"/>
    /// does, or an event the answer should carry is dropped before the in-memory check ever sees it.
    /// Headers written in shapes nothing canonical produces (a braced upper-case id, an id that does
    /// not parse, a missing or overflowing origin sequence) still land in the answer that names the
    /// origin Resolve gives them, at the origin sequence Resolve gives them.
    /// </summary>
    [Fact]
    public async Task A_gap_fill_reads_odd_origin_headers_the_way_the_origin_resolver_does()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid nodeB = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();

        FakeLedger ledger = new();
        EventCatchUpResponder responder = new(new ReplicationProjectResolver(), ledger);
        await RegisterAndSwitchOnAsync(_postgres.Store, nodeA, ownerId, cts.Token);

        (string OriginNodeId, string? OriginSequence, string? StampedNodeId)[] shapes =
        [
            ($"{{{nodeB.ToString().ToUpperInvariant()}}}", " 7 ", null),
            (nodeB.ToString("N"), null, null),
            (nodeB.ToString(), "99999999999999999999", null),
            (nodeB.ToString(), "-99999999999999999999", null),
            ("not-a-node-id", "5", null),
            ("", "5", null),
            (nodeB.ToString("X"), "8", null),
            ("{0x1,0x2,0x3,{0x4,0x5,0x6,0x7,0x8,0x9,0xa,0xb}}", "9", null),
            ($"\u00A0{nodeB}", "10", null),
            ("", "5", nodeB.ToString("X")),
            ("", "5", Guid.Empty.ToString("X")),
            ("not-a-node-id", "5", $"\u00A0{nodeB}"),
        ];
        List<Guid> streamIds = [];
        foreach ((string originNodeIdHeader, string? originSequenceHeader, string? stampedNodeIdHeader) in shapes)
        {
            Guid taskId = DomainId.New();
            await using IDocumentSession session = _postgres.Store.LightweightSession();
            TaskAdded added = TaskDecider.Add(
                taskId, projectId, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, Now, ownerId);
            StreamAction stream = session.Events.StartStream<TaskAggregate>(
                taskId, added, new TaskPublished(taskId, Now, ownerId));
            foreach (IEvent appended in stream.Events)
            {
                appended.SetHeader(ReplicationEventHeaders.OriginNodeId, originNodeIdHeader);
                if (originSequenceHeader is not null)
                {
                    appended.SetHeader(ReplicationEventHeaders.OriginSequence, originSequenceHeader);
                }
            }

            await session.SaveChangesAsync(cts.Token);
            if (stampedNodeIdHeader is not null)
            {
                // The stamping listener overwrites this header on every save, so set it after.
                session.QueueSqlCommand(
                    $"update mt_events set headers = jsonb_set(headers, '{{{EventOriginStampingListener.NodeIdHeader}}}', to_jsonb(?::text)) where stream_id = ?",
                    stampedNodeIdHeader, taskId);
                await session.SaveChangesAsync(cts.Token);
            }

            streamIds.Add(taskId);
        }

        IReadOnlyList<IEvent> seeded;
        await using (IQuerySession session = _postgres.Store.QuerySession())
        {
            seeded = await session.Events.QueryAllRawEvents()
                .Where(e => streamIds.Contains(e.StreamId))
                .OrderBy(e => e.Sequence)
                .ToListAsync(cts.Token);
        }

        foreach (Guid origin in new[] { nodeA, nodeB })
        {
            foreach (long bound in new long[] { 0, 6 })
            {
                List<long> expected = [.. seeded
                    .Select(e => ReplicationEventOriginResolver.Resolve(e, nodeA, "owner-a-fingerprint"))
                    .Where(resolved => resolved.OriginNodeId == origin && resolved.OriginSequence > bound)
                    .Select(resolved => resolved.OriginSequence)];
                List<EventReplicationCodec.ReplicatedEventRecord> served = await AnswerGapFillAsync(
                    responder, nodeA, projectId, requesterNodeId, origin, bound, cts.Token);
                served.Select(record => record.OriginSequence).Should().Equal(
                    expected, $"the answer for origin {origin} past {bound} follows the origin resolver exactly");
            }
        }
    }

    private static async Task RegisterAndSwitchOnAsync(
        IDocumentStore store, Guid nodeId, Guid ownerId, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        session.Events.StartStream<NodeAggregate>(nodeId, new NodeRegistered(nodeId, ownerId, "node-a", "macOS", Now));
        await session.SaveChangesAsync(cancellationToken);
        await EventReplicationOutbox.EnsureSwitchedOnAsync(session, nodeId, Now, cancellationToken);
    }

    /// <summary>A published task whose three events this node holds by replication from
    /// <paramref name="originNodeId"/>, at origin sequences starting at <paramref name="firstOriginSequence"/>.</summary>
    private static async Task<Guid> SeedReplicatedTaskAsync(
        IDocumentStore store, Guid projectId, Guid ownerId, Guid originNodeId, long firstOriginSequence,
        CancellationToken cancellationToken)
    {
        Guid taskId = DomainId.New();
        await using IDocumentSession session = store.LightweightSession();
        TaskAdded added = TaskDecider.Add(
            taskId, projectId, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, Now, ownerId);
        StreamAction stream = session.Events.StartStream<TaskAggregate>(
            taskId, added, new TaskPublished(taskId, Now, ownerId), new TaskAssigned(taskId, ownerId, [], Now, ownerId));
        long originSequence = firstOriginSequence;
        foreach (IEvent appended in stream.Events)
        {
            StampReplicationHeaders(appended, originNodeId, DomainId.New(), originSequence++);
        }

        await session.SaveChangesAsync(cancellationToken);
        return taskId;
    }

    /// <summary>Answers one gap-fill and reads back the records it queued, in envelope order.</summary>
    private async Task<List<EventReplicationCodec.ReplicatedEventRecord>> AnswerGapFillAsync(
        EventCatchUpResponder responder, Guid myNodeId, Guid projectId, Guid requesterNodeId, Guid forOriginNodeId,
        long sinceOriginSequence, CancellationToken cancellationToken)
    {
        Guid requestId = DomainId.New();
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await responder.AnswerAsync(
                session, RepositoryPath, myNodeId, "owner-a-fingerprint", projectId, requesterNodeId,
                new EventReplicationCodec.EventsRequestRecord(requestId, forOriginNodeId, sinceOriginSequence, ForStreamId: null),
                Now, trustChain: TrustChain.Empty, cancellationToken);
            await session.SaveChangesAsync(cancellationToken);
        }

        await using IQuerySession read = _postgres.Store.QuerySession();
        IReadOnlyList<MessageDetails> envelopes = await read.Query<MessageDetails>()
            .Where(message => message.About == requestId.ToString() && message.Kind == MessageKind.Events.Value)
            .OrderBy(message => message.Seq)
            .ToListAsync(cancellationToken);
        return [.. envelopes.SelectMany(envelope => EventReplicationCodec.DecodeBatch(envelope.Body ?? "[]") ?? [])];
    }

    /// <summary>How many database requests one gap-fill answer makes on the answering session.</summary>
    private async Task<long> CountGapFillRequestsAsync(
        EventCatchUpResponder responder, Guid myNodeId, Guid projectId, Guid requesterNodeId, Guid forOriginNodeId,
        long sinceOriginSequence, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        long before = session.RequestCount;
        int envelopes = await responder.AnswerAsync(
            session, RepositoryPath, myNodeId, "owner-a-fingerprint", projectId, requesterNodeId,
            new EventReplicationCodec.EventsRequestRecord(DomainId.New(), forOriginNodeId, sinceOriginSequence, ForStreamId: null),
            Now, trustChain: TrustChain.Empty, cancellationToken);
        long after = session.RequestCount;
        envelopes.Should().Be(1, "the comparison only holds while the answer stays within one envelope");
        return after - before;
    }

    private static async Task<Guid> SeedQueuedTaskAsync(
        IDocumentStore store, Guid projectId, Guid ownerId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        Guid taskId = DomainId.New();
        await using IDocumentSession session = store.LightweightSession();
        TaskAdded added = TaskDecider.Add(
            taskId, projectId, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, now, ownerId);
        session.Events.StartStream<TaskAggregate>(taskId, added);
        session.Events.Append(taskId, new TaskPublished(taskId, now, ownerId));
        session.Events.Append(taskId, new TaskAssigned(taskId, ownerId, [], now, ownerId));
        await session.SaveChangesAsync(cancellationToken);
        return taskId;
    }

    /// <summary>The fingerprint <see cref="NodeSelfAnnouncedKeyResolver.ResolveFingerprintAsync"/>
    /// resolves for a node <see cref="SeedNodeFileAsync"/> seeded — the same public key line, run
    /// through the identical <c>NodeKeyStore.Fingerprint</c> call that resolver itself makes.</summary>
    private static string SeededFingerprintOf(Guid nodeId) => NodeKeyStore.Fingerprint($"ssh-ed25519 AAAAFAKE{nodeId:N} test");

    /// <summary>
    /// A project with one owner root whose fleet vouches every one of <paramref name="nodeIds"/> —
    /// idea 6be68ee2, trust-ledger finding 5's own Task/Run act gate needs a resolvable sender to
    /// apply anything past a plain MemberSafe act, which every one of these catch-up/bootstrap tests
    /// is really about, not the gate itself (that gate's own tests live in
    /// EventReplicationInboxTaskActGateTests). Every node here shares one owner root, matching
    /// SeedNodeFileAsync's own key derivation, so any of them resolves as this project's Owner.
    /// </summary>
    private static TrustChain OwnerChainFor(params Guid[] nodeIds)
    {
        const string root = "owner-root-fingerprint";
        List<TrustedNode> nodes = [.. nodeIds.Select(nodeId =>
        {
            string keyLine = $"ssh-ed25519 AAAAFAKE{nodeId:N} test";
            return new TrustedNode(nodeId.ToString(), keyLine, NodeKeyStore.Fingerprint(keyLine), Now);
        })];
        TrustedOwner owner = new(root, "ssh-ed25519 AAAAFAKEroot test", nodes);
        return new TrustChain(
            new Dictionary<string, TrustedOwner> { [root] = owner },
            [new ProjectMember(root, MembershipRole.Owner, Now)]);
    }

    private static async Task SeedNodeFileAsync(FakeLedger ledger, Guid nodeId, CancellationToken cancellationToken)
    {
        (LedgerCommitter committer, LedgerSigningKey signingKey) = Signing("seed");
        string content = $"node_id: \"{nodeId}\"\npublic_key: \"ssh-ed25519 AAAAFAKE{nodeId:N} test\"\n";
        await ledger.WriteAsync(
            new LedgerWriteRequest(
                RepositoryPath, $"refs/hall9k/ledger/nodes/{nodeId}", $"nodes/{nodeId}/node.yaml", content,
                ExpectedBlobId: null, "seed node file", committer, signingKey),
            cancellationToken);
    }

    private static (LedgerCommitter Committer, LedgerSigningKey SigningKey) Signing(string name) =>
        (new LedgerCommitter(name, $"{name}@hall9k.local"), new LedgerSigningKey($"/dev/null/{name}"));
}
