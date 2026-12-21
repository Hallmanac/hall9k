using FluentAssertions;
using Hall9k.Connectors.Identity;
using Hall9k.Connectors.Ledger;
using Hall9k.Connectors.Messaging;
using Hall9k.Connectors.Replication;
using Hall9k.Connectors.Trust;
using Hall9k.Daemon;
using Hall9k.Daemon.AutoPrReview;
using Hall9k.Daemon.Messaging;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Project.Handlers;
using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Trust;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Tests.Fakes;
using Hall9k.Tests.TestSupport;
using Marten;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// <see cref="MessageSweepEngine.SweepOnceAsync"/> itself, through the real seam
/// (<see cref="InMemoryMessageTransport"/> over a real Marten/Postgres session, per Brian's
/// 2026-09-13 testing rule), never only the pure helpers <c>Hall9k.Tests.Daemon.MessageSweepEngineTests</c>
/// already covers: independent pre-PR review, cycle 1, conformance lens found that the probe's own
/// skip decision (idea 202383dc, M1b) was proven only against a hand-built dictionary, never against
/// a sweep that has actually read a sender once. <see cref="CountingMessageTransport"/> counts every
/// <see cref="IMessageTransport.ReadSinceAsync"/> call so this test can assert the second sweep never
/// calls it again for a sender whose tip has not moved, the same guarantee <see
/// cref="MessageSweepEngine.SendersToRead"/>'s own doc promises.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class MessageSweepEngineTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string RepositoryPath = "/does/not/matter/on/a/fake/ledger";
    private static readonly DateTimeOffset Now = new(2026, 9, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly PostgresFixture _postgres;
    private readonly ScopedTestHome _scopedHome = new();

    public MessageSweepEngineTests(PostgresFixture postgres) => _postgres = postgres;

    public async Task InitializeAsync() => await _postgres.Store.Advanced.Clean.CompletelyRemoveAllAsync();

    public Task DisposeAsync()
    {
        _scopedHome.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_second_sweep_never_rereads_a_sender_whose_tip_has_not_moved()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        CountingMessageTransport transport = new(new InMemoryMessageTransport(ledger));
        MessageOutbox senderOutbox = new(transport);
        Guid senderProjectId = DomainId.New();
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = (
            new LedgerCommitter("node-a", "node-a@hall9k.local"), new LedgerSigningKey("/dev/null/node-a"));

        // Node A queues and flushes one project-broadcast envelope directly against the shared
        // transport, standing in for a daemon sweep on node A's own machine — this test cares only
        // about node B's own sweep, reading it. senderProjectId is node A's OWN local project id,
        // used only to scope its own local queue/flush — never compared to node B's own local id
        // for the identical shared project (MessageStreamId's own doc).
        await using (IDocumentSession sendSession = _postgres.Store.LightweightSession())
        {
            await MessageOutbox.QueueAsync(
                sendSession, nodeA, senderProjectId, "owner-a-fingerprint", MessageAudience.Project, about: null,
                MessageKind.Note, "only once", Now, cts.Token);
            await senderOutbox.FlushAsync(
                sendSession, RepositoryPath, nodeA, senderProjectId, "01ARZ3NDEKTSV4RRFFQ69G5FEA", adoptUnassigned: false,
                committerA, signingKeyA, Now, cts.Token);
        }

        NodeContext nodeB = await NodeBootstrapSeed.NewNodeAsync(_postgres.Store, cts.Token);
        await using (IDocumentSession claimSession = _postgres.Store.LightweightSession())
        {
            OwnerAggregate owner =
                (await claimSession.Events.AggregateStreamAsync<OwnerAggregate>(nodeB.OwnerId, token: cts.Token))!;
            claimSession.Events.Append(
                nodeB.OwnerId, OwnerDecider.ClaimRoot(owner, "owner-b-root-fingerprint", verified: true, Now));

            Guid projectId = DomainId.New();
            claimSession.Events.StartStream<ProjectAggregate>(
                projectId,
                ProjectDecider.Register(
                    projectId, nodeB.OwnerId, DomainId.New(), "smoke", RepositoryPath, null, null, Now));
            await claimSession.SaveChangesAsync(cts.Token);
        }

        // Node A's own trust chain, vouching the exact device key SeedNodeFileAsync wrote for it
        // under "owner-a-fingerprint" — the identical string this test's own QueueAsync call above
        // stamped onto the envelope as its FromOwner — so MessageInbox.ReadFromAsync's own FromOwner
        // check (idea 6be68ee2, trust findings 10/12) actually verifies rather than refusing an
        // envelope this test otherwise has no opinion about.
        string nodeAFingerprint = NodeKeyStore.Fingerprint($"ssh-ed25519 AAAAFAKE{nodeA:N} test");
        TrustChain trustChain = new(
            new Dictionary<string, TrustedOwner>
            {
                ["owner-a-fingerprint"] = new TrustedOwner(
                    "owner-a-fingerprint", "ssh-ed25519 AAAAFAKE owner-a-root",
                    [new TrustedNode(nodeA.ToString(), $"ssh-ed25519 AAAAFAKE{nodeA:N} test", nodeAFingerprint, Now)]),
            },
            [],
            ProjectKey: "01ARZ3NDEKTSV4RRFFQ69G5FEA");

        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new FakeLedgerChainReader(trustChain),
            new MessageNodeIdentityResolver(new NodeKeyStore()),
            Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator());

        await engine.SweepOnceAsync(cts.Token);
        transport.ProbeCount.Should().Be(1, "the first sweep always probes once");
        // idea 202383dc, M2a/M2b: EventReplicationInbox and EventCatchUpInbox each read the
        // identical outbox ref independently of MessageInbox (a second and third, narrower reader
        // of the same ref, never folded into that class's own delicate, heavily-tested flow), so a
        // moved tip now costs three reads, not one.
        transport.ReadCount.Should().Be(
            3, "the sender's tip moved, so the first sweep reads it once for notes, once for replicated events, "
            + "and once for catch-up protocol envelopes");

        await using (IDocumentSession verifySession = _postgres.Store.LightweightSession())
        {
            // Filtered to ReceivedAt, never a bare document count: node A's own local queue/flush
            // above and node B's own receive below now land on genuinely distinct local streams
            // (idea 202383dc, M2 — each keyed by its own install's own local project id), so this
            // one shared Postgres schema standing in for two separate nodes' own separate databases
            // (this class's own doc) legitimately holds two rows for the identical envelope, one
            // per side, where the pre-M2 scheme happened to collapse them into one by sharing an
            // identical (sender, seq) stream id.
            int received = await verifySession.Query<MessageDetails>().Where(message => message.ReceivedAt != null).CountAsync(cts.Token);
            received.Should().Be(1, "the first sweep actually stored node A's envelope, not merely probed it");
        }

        await engine.SweepOnceAsync(cts.Token);
        transport.ProbeCount.Should().Be(2, "the second sweep still probes every tick");
        transport.ReadCount.Should().Be(
            3, "node A's tip has not moved since the first sweep cached it, so the second sweep must skip all three reads");
    }

    /// <summary>
    /// The chain this sweep already computes is what auto-pr-review ranks this node against: the
    /// sweep writes the owner's enrolled, unrevoked nodes into the shared snapshot, so the engine
    /// never fetches for itself. A revoked node is absent from it, and the root's own node, which has
    /// no vouch entry, is present.
    /// </summary>
    [Fact]
    public async Task The_sweep_hands_the_owners_enrolled_unrevoked_nodes_to_auto_pr_review_in_process()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        FakeLedger ledger = new();
        InMemoryMessageTransport transport = new(ledger);
        (NodeContext nodeB, Guid projectId) = await SeedOwnerAndProjectAsync(_postgres.Store, "snapshot", cts.Token);
        Guid vouched = DomainId.New();
        Guid revoked = DomainId.New();

        TrustChain trustChain = new(
            new Dictionary<string, TrustedOwner>
            {
                ["owner-b-root-fingerprint"] = new TrustedOwner(
                    "owner-b-root-fingerprint", "ssh-ed25519 AAAAFAKE owner-b-root",
                    [new TrustedNode(vouched.ToString(), "ssh-ed25519 AAAAFAKEvouched test", "vouched-fingerprint", Now)],
                    RootNodeId: nodeB.NodeId.ToString(),
                    RevokedNodeIds: new HashSet<string> { revoked.ToString() }),
            },
            [],
            ProjectKey: "shared-project-key");
        EnrolledNodeSnapshots snapshots = new();

        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new FakeLedgerChainReader(trustChain), new MessageNodeIdentityResolver(new NodeKeyStore()),
            Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator(),
            enrolledNodes: snapshots);

        snapshots.TryGet(projectId).Should().BeNull("no chain has been computed yet, which reads as leader");

        await engine.SweepOnceAsync(cts.Token);

        snapshots.TryGet(projectId)!.FleetNodeIds.Should().BeEquivalentTo([nodeB.NodeId, vouched]);
    }

    /// <summary>
    /// Independent pre-PR review, cycle 1, adversarial lens, high: before this fix,
    /// <c>MessageSweepEngine.AdvanceCatchUpAsync</c>'s own "has any local history at all" check ran
    /// AFTER this same tick's peer read loop had already applied node A's outbox — so on an active
    /// project's very first sweep, that check always found SOME history (whatever the read loop just
    /// supplied) and the brand-new bootstrap the check exists for never fired at all. This node is
    /// brand new (no local history for the project whatsoever) and node A's outbox already holds one
    /// real task when the first sweep runs, so this sweep both applies node A's task by replication
    /// AND must still mint a bootstrap request — proving the "no history" snapshot the gate reads is
    /// taken before this tick's own reads, not after.
    /// </summary>
    [Fact]
    public async Task A_brand_new_node_still_bootstraps_on_its_first_sweep_even_though_that_same_sweep_already_applied_some_peer_content()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();
        Guid ownerAId = DomainId.New();
        Guid senderProjectId = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        EventReplicationOutbox senderEventOutbox = new(new ReplicationProjectResolver());
        MessageOutbox senderOutbox = new(transport);
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = (
            new LedgerCommitter("node-a", "node-a@hall9k.local"), new LedgerSigningKey("/dev/null/node-a"));

        // Node A: register, switch replication on (before any task exists, so the task below counts
        // as post-switch-on), then produce one real task — landing on its own outbox by the time
        // node B's first sweep ever probes it.
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerAId, "node-a", "macOS", Now));
            await session.SaveChangesAsync(cts.Token);
            await senderEventOutbox.QueuePendingAsync(session, nodeA, senderProjectId, "owner-a-fingerprint", Now, cts.Token);
        }

        Guid taskId = DomainId.New();
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            TaskAdded added = TaskDecider.Add(
                taskId, senderProjectId, "Node A's own pre-existing task", ["it ships"], TaskType.Feature, null, null, null,
                Now.AddSeconds(1), ownerAId);
            session.Events.StartStream<TaskAggregate>(taskId, added);
            // Published, not left draft: idea 8c5993c5 has a fresh draft default to fleet scope,
            // which never crosses an owner boundary — node B below is a genuinely different owner,
            // and this test is about cross-owner replication bootstrapping, not fleet scoping, so
            // the task needs team scope to be the "some peer content" this test's own name promises.
            session.Events.Append(taskId, new TaskPublished(taskId, Now.AddSeconds(1), ownerAId));
            await session.SaveChangesAsync(cts.Token);
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await senderEventOutbox.QueuePendingAsync(session, nodeA, senderProjectId, "owner-a-fingerprint", Now.AddSeconds(2), cts.Token);
            await senderOutbox.FlushAsync(
                session, RepositoryPath, nodeA, senderProjectId, "01ARZ3NDEKTSV4RRFFQ69G5FEB", adoptUnassigned: false, committerA,
                signingKeyA, Now.AddSeconds(2), cts.Token);
        }

        // Node B: a genuinely brand-new node with no local history for this project at all, joining
        // the identical real-world project under its own, differently-minted local id.
        (NodeContext nodeB, Guid projectId) = await SeedOwnerAndProjectAsync(_postgres.Store, "brand-new", cts.Token);

        TrustChain trustChain = new(
            new Dictionary<string, TrustedOwner>
            {
                ["owner-a-root"] = new TrustedOwner(
                    "owner-a-root", "ssh-ed25519 AAAAFAKE owner-a-root",
                    [new TrustedNode(nodeA.ToString(), "ssh-ed25519 AAAAFAKEnodea test", "node-a-fingerprint", Now)]),
            },
            [new ProjectMember("owner-a-root", MembershipRole.Owner, Now)],
            ProjectKey: "01ARZ3NDEKTSV4RRFFQ69G5FEB");

        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new FakeLedgerChainReader(trustChain), new MessageNodeIdentityResolver(new NodeKeyStore()),
            Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator());

        await engine.SweepOnceAsync(cts.Token);

        await using (IDocumentSession verifySession = _postgres.Store.LightweightSession())
        {
            bool appliedSomethingThisTick = await verifySession.Query<ReplicatedEventRecord>()
                .Where(record => record.ProjectId == projectId).AnyAsync(cts.Token);
            appliedSomethingThisTick.Should().BeTrue(
                "node A's own task must already have applied by replication within this very first sweep — the "
                + "exact condition that used to suppress the bootstrap check below");

            EventCatchUpRequest? bootstrapRequest = await verifySession.Query<EventCatchUpRequest>()
                .Where(request => request.ProjectId == projectId && request.ForOriginNodeId == null && request.ForStreamId == null)
                .FirstOrDefaultAsync(cts.Token);
            bootstrapRequest.Should().NotBeNull(
                "this project showed zero local history at the START of this tick, so the brand-new bootstrap "
                + "must still fire even though this same tick's own peer read already applied some of node A's "
                + "history");
            bootstrapRequest!.Candidates.Should().Contain(nodeA, "node A is the only project member this tick's probe found");
        }
    }

    /// <summary>
    /// A sweep that reads a peer's events and applies some of them runs the duplicate pass right
    /// there, not on the auto-pr-review sweep's own later interval: the peer's older review of a
    /// pull request this node already holds a younger review of arrives in this read, and the
    /// younger one is abandoned before the same call returns.
    /// </summary>
    [Fact]
    public async Task A_sweep_that_applied_replicated_events_abandons_the_local_younger_duplicate_within_the_same_call()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        await using ReplicatedFleet fleet = await ReplicatedFleet.StartAsync(
            _postgres, "message_sweep_convergence_peer", cleanPrimary: true, cts.Token);
        Guid older = Guid.Parse("01997c00-0000-7000-8000-0000000000a1");
        Guid younger = Guid.Parse("01997c00-0001-7000-8000-0000000000b2");
        await fleet.SeedReviewAsync(fleet.A, younger, Now, cts.Token);
        await fleet.SeedReviewAsync(fleet.B, older, Now, cts.Token);
        await fleet.PublishAsync(fleet.B, cts.Token);

        Guid projectId = DomainId.New();
        await using (IDocumentSession session = fleet.A.Store.LightweightSession())
        {
            OwnerAggregate owner =
                (await session.Events.AggregateStreamAsync<OwnerAggregate>(fleet.A.Node.OwnerId, token: cts.Token))!;
            session.Events.Append(
                fleet.A.Node.OwnerId, OwnerDecider.ClaimRoot(owner, "owner-a-root-fingerprint", verified: true, Now));
            session.Events.StartStream<ProjectAggregate>(
                projectId,
                ProjectDecider.Register(
                    projectId, fleet.A.Node.OwnerId, DomainId.New(), "sweep-convergence", ReplicatedFleet.RepositoryPath, null, null, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // idea 6be68ee2, trust-ledger finding 5: the Task/Run act gate needs a sender fingerprint
        // that actually resolves against this node's own node file — the same key
        // SeedNodeFileAsync (ReplicatedFleet's own doc) wrote, never an arbitrary placeholder
        // string, or every one of fleet.B's task events (TaskAssigned included) is dropped rather
        // than applied.
        string nodeBKeyLine = $"ssh-ed25519 AAAAFAKE{fleet.B.Node.NodeId:N} test";
        TrustChain trustChain = new(
            new Dictionary<string, TrustedOwner>
            {
                ["owner-b-root"] = new TrustedOwner(
                    "owner-b-root", "ssh-ed25519 AAAAFAKE owner-b-root",
                    [new TrustedNode(fleet.B.Node.NodeId.ToString(), nodeBKeyLine, NodeKeyStore.Fingerprint(nodeBKeyLine), Now)]),
            },
            [new ProjectMember("owner-b-root", MembershipRole.Owner, Now)],
            ProjectKey: ReplicatedFleet.ProjectKey);
        InMemoryMessageTransport transport = fleet.Transport;
        MessageSweepEngine engine = new(
            fleet.A.Store, fleet.A.Node, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new FakeLedgerChainReader(trustChain), new MessageNodeIdentityResolver(new NodeKeyStore()),
            Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator(), fleet.A.Convergence);

        await engine.SweepOnceAsync(cts.Token);

        (await ReplicatedFleet.ItemAsync(fleet.A, older, cts.Token)).State.Should().Be(
            TaskState.Queued, "the peer's older review was applied by this very sweep");
        (await ReplicatedFleet.ItemAsync(fleet.A, younger, cts.Token)).State.Should().Be(
            TaskState.Abandoned, "the pass ran right after the read that applied events, not a poll interval later");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 4, conformance lens (low): <c>h9k message send --project</c>
    /// lets a message queue for a project not eligible for messaging (archived, or with no
    /// repository) with no eligibility check of its own, since queueing never touches git. Before
    /// this fix, <c>HasUnflushedOrUnreadAsync</c> counted that message regardless of which project
    /// it was pending for, so a node stuck with one never dropped out of the sweep's fast, active
    /// cadence even though nothing this node can do ever flushes it. This node has one genuinely
    /// eligible project (so the sweep does not take the early "no eligible projects" return, which
    /// would trivially read as inactive on its own) and one message pending for a DIFFERENT,
    /// archived (permanently ineligible) project — the sweep must still read as inactive.
    /// </summary>
    [Fact]
    public async Task A_message_pending_for_an_ineligible_project_never_forces_the_active_cadence()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        NodeContext nodeB = await NodeBootstrapSeed.NewNodeAsync(_postgres.Store, cts.Token);
        Guid eligibleProjectId = DomainId.New();
        Guid ineligibleProjectId = DomainId.New();
        await using (IDocumentSession claimSession = _postgres.Store.LightweightSession())
        {
            OwnerAggregate owner =
                (await claimSession.Events.AggregateStreamAsync<OwnerAggregate>(nodeB.OwnerId, token: cts.Token))!;
            claimSession.Events.Append(
                nodeB.OwnerId, OwnerDecider.ClaimRoot(owner, "owner-b-root-fingerprint", verified: true, Now));

            claimSession.Events.StartStream<ProjectAggregate>(
                eligibleProjectId,
                ProjectDecider.Register(
                    eligibleProjectId, nodeB.OwnerId, DomainId.New(), "eligible", RepositoryPath, null, null, Now));
            claimSession.Events.StartStream<ProjectAggregate>(
                ineligibleProjectId,
                ProjectDecider.Register(
                    ineligibleProjectId, nodeB.OwnerId, DomainId.New(), "archived", RepositoryPath, null, null, Now));
            claimSession.Events.Append(
                ineligibleProjectId, new ProjectArchived(ineligibleProjectId, "no longer needed", Now, nodeB.OwnerId));

            claimSession.Events.StartStream<MessageAggregate>(
                MessageStreamId.ForMessage(nodeB.NodeId, ineligibleProjectId, 1),
                new MessageQueued(
                    nodeB.NodeId, 1, "owner-b-root-fingerprint", MessageAudience.Project.Value, null, MessageKind.Note.Value,
                    "stuck forever — the sweep can never flush this project", Now, ineligibleProjectId));

            await claimSession.SaveChangesAsync(cts.Token);
        }

        InMemoryMessageTransport transport = new(new FakeLedger());
        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new FakeLedgerChainReader(new TrustChain(new Dictionary<string, TrustedOwner>(), [], ProjectKey: "shared-project-key")),
            new MessageNodeIdentityResolver(new NodeKeyStore()),
            Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator());

        MessageSweepResult result = await engine.SweepOnceAsync(cts.Token);

        result.ActiveCadence.Should().BeFalse(
            "the only pending message belongs to a project this node can never flush, so nothing here should "
            + "keep the sweep on its fast, active cadence");
    }

    /// <summary>
    /// The bounded fix for the human resolution ruled 2026-09-15: this sweep already computes the
    /// trust chain once per tick (commit bab68199) — this proves a dropped, unverifiable vouch that
    /// chain read observes is actually persisted (<see cref="MessageSweepEngine"/>'s own
    /// <c>PersistUnverifiedWritesAsync</c>) as the standing record <c>h9k status</c> reads instead
    /// of ever walking the ledger itself.
    /// </summary>
    [Fact]
    public async Task A_sweep_persists_a_dropped_unverifiable_vouch_its_trust_chain_observed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        Guid nodeA = DomainId.New();

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cts.Token);
        InMemoryMessageTransport transport = new(ledger);
        MessageOutbox senderOutbox = new(transport);
        Guid senderProjectId = DomainId.New();
        (LedgerCommitter committerA, LedgerSigningKey signingKeyA) = (
            new LedgerCommitter("node-a", "node-a@hall9k.local"), new LedgerSigningKey("/dev/null/node-a"));

        // Node A queues and flushes one project-broadcast envelope directly against the shared
        // transport — the same standing needed to move the tip node B's own probe sees, so this
        // sweep actually computes a trust chain at all (ProbeAndReadAsync only bothers when at
        // least one sender's tip moved).
        await using (IDocumentSession sendSession = _postgres.Store.LightweightSession())
        {
            await MessageOutbox.QueueAsync(
                sendSession, nodeA, senderProjectId, "owner-a-fingerprint", MessageAudience.Project, about: null,
                MessageKind.Note, "only once", Now, cts.Token);
            await senderOutbox.FlushAsync(
                sendSession, RepositoryPath, nodeA, senderProjectId, "shared-project-key", adoptUnassigned: false,
                committerA, signingKeyA, Now, cts.Token);
        }

        NodeContext nodeB = await NodeBootstrapSeed.NewNodeAsync(_postgres.Store, cts.Token);
        Guid projectId = DomainId.New();
        await using (IDocumentSession claimSession = _postgres.Store.LightweightSession())
        {
            OwnerAggregate owner =
                (await claimSession.Events.AggregateStreamAsync<OwnerAggregate>(nodeB.OwnerId, token: cts.Token))!;
            claimSession.Events.Append(
                nodeB.OwnerId, OwnerDecider.ClaimRoot(owner, "owner-b-root-fingerprint", verified: true, Now));

            claimSession.Events.StartStream<ProjectAggregate>(
                projectId,
                ProjectDecider.Register(
                    projectId, nodeB.OwnerId, DomainId.New(), "smoke-unverified", RepositoryPath, null, null, Now));
            await claimSession.SaveChangesAsync(cts.Token);
        }

        // Stands in for a chain read that found node A's own vouch signed by nobody this project
        // currently trusts — the exact shape GitLedgerChainReader.ComputeAsync itself would return
        // for a stranger's self-consistent, but unverifiable, node file (Hall9k.Connectors.Trust
        // .UnverifiedLedgerWrite's own doc: "recorded here rather than silently dropped").
        UnverifiedLedgerWrite droppedVouch = new(
            "vouch", nodeA.ToString(), "owner-a-fingerprint",
            "commit deadbeef is not signed by root owner-a-fingerprint or any node currently enrolled in it");
        TrustChain chainWithDroppedVouch = new(new Dictionary<string, TrustedOwner>(), [], [droppedVouch]);

        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new FakeLedgerChainReader(chainWithDroppedVouch), new MessageNodeIdentityResolver(new NodeKeyStore()),
            Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator());

        await engine.SweepOnceAsync(cts.Token);

        await using (IDocumentSession verifySession = _postgres.Store.LightweightSession())
        {
            IReadOnlyList<UnverifiedLedgerWriteDetails> observed =
                await verifySession.Query<UnverifiedLedgerWriteDetails>().ToListAsync(cts.Token);
            observed.Should().ContainSingle(write =>
                write.ProjectId == projectId
                && write.Kind == "vouch"
                && write.Identifier == nodeA.ToString()
                && write.RootFingerprint == "owner-a-fingerprint"
                && write.Reason == droppedVouch.Reason);
        }
    }

    /// <summary>
    /// Two commits touching the identical (kind, identifier, root) — a revoked node correcting its
    /// own earlier bad commit over the same node id, say — collapse to the same
    /// <see cref="UnverifiedLedgerWriteStreamId"/>. Before the fix, <c>PersistUnverifiedWritesAsync</c>
    /// called <c>AggregateStreamAsync</c> then <c>StartStream</c> per element with no
    /// de-duplication, so two entries sharing a stream id in one tick called <c>StartStream</c>
    /// twice for the same id in the same session and <c>SaveChangesAsync</c> failed the whole
    /// batch — silently dropping every writer that tick was supposed to persist, this one included
    /// (independent pre-PR review, cycle 1, adversarial lens, medium).
    /// </summary>
    [Fact]
    public async Task A_sweep_collapses_two_unverified_writes_sharing_a_stream_id_in_one_tick()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));

        FakeLedger ledger = new();
        InMemoryMessageTransport transport = new(ledger);

        (NodeContext nodeB, Guid projectId) = await SeedOwnerAndProjectAsync(_postgres.Store, "smoke-duplicate-unverified", cts.Token);
        Guid nodeA = DomainId.New();

        UnverifiedLedgerWrite firstCommit = new(
            "vouch", nodeA.ToString(), "owner-a-fingerprint", "commit aaaaaaa is not signed by anyone currently trusted");
        UnverifiedLedgerWrite secondCommit = new(
            "vouch", nodeA.ToString(), "owner-a-fingerprint", "commit bbbbbbb is not signed by anyone currently trusted");
        TrustChain chainWithDuplicateWrites = new(new Dictionary<string, TrustedOwner>(), [], [firstCommit, secondCommit]);

        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new FakeLedgerChainReader(chainWithDuplicateWrites), new MessageNodeIdentityResolver(new NodeKeyStore()),
            Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator());

        await engine.SweepOnceAsync(cts.Token);

        await using (IDocumentSession verifySession = _postgres.Store.LightweightSession())
        {
            IReadOnlyList<UnverifiedLedgerWriteDetails> observed =
                await verifySession.Query<UnverifiedLedgerWriteDetails>().ToListAsync(cts.Token);
            observed.Should().ContainSingle(write =>
                write.ProjectId == projectId && write.Kind == "vouch" && write.Identifier == nodeA.ToString());
            observed.Single().Reason.Should().Be(secondCommit.Reason, "the last-observed commit in this tick wins");
        }
    }

    /// <summary>
    /// The identical writer, still there, unchanged, across two ticks close enough together that
    /// neither sits past the refresh age — before the fix this appended a fresh, identical event on
    /// every single tick, forever, for as long as the offending ledger commit sat in the ref
    /// (independent pre-PR review, cycle 1, both lenses, medium).
    /// </summary>
    [Fact]
    public async Task A_second_sweep_with_an_unchanged_unverified_write_does_not_append_another_event()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));

        FakeLedger ledger = new();
        InMemoryMessageTransport transport = new(ledger);

        (NodeContext nodeB, Guid projectId) = await SeedOwnerAndProjectAsync(_postgres.Store, "smoke-repeat-unverified", cts.Token);
        Guid nodeA = DomainId.New();

        UnverifiedLedgerWrite standingWrite = new(
            "vouch", nodeA.ToString(), "owner-a-fingerprint", "commit ccccccc is not signed by anyone currently trusted");
        TrustChain chainWithStandingWrite = new(new Dictionary<string, TrustedOwner>(), [], [standingWrite]);

        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new FakeLedgerChainReader(chainWithStandingWrite), new MessageNodeIdentityResolver(new NodeKeyStore()),
            Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator());

        await engine.SweepOnceAsync(cts.Token);
        await engine.SweepOnceAsync(cts.Token);

        Guid streamId = UnverifiedLedgerWriteStreamId.For(projectId, "vouch", nodeA.ToString(), "owner-a-fingerprint");
        await using (IDocumentSession verifySession = _postgres.Store.LightweightSession())
        {
            IReadOnlyList<JasperFx.Events.IEvent> events = await verifySession.Events.FetchStreamAsync(streamId, token: cts.Token);
            events.Should().ContainSingle("the second sweep saw the identical, unchanged writer and must not append again");
        }
    }

    /// <summary>
    /// The resilience fix for the fixed-adopter bug (independent pre-PR review, cycle 1, both
    /// lenses, medium): before the fix, a pending legacy message (idea 202383dc, M2's migration
    /// rule — still carrying <see cref="Guid.Empty"/> as its own ProjectId) was only ever adopted by
    /// <c>eligibleProjects[0]</c>, and only on a tick where that SPECIFIC project's own trust chain
    /// read succeeded — if it never did, the message stayed pending forever even with a second,
    /// perfectly healthy eligible project sitting right behind it. This node registers two eligible
    /// projects, the lower-id one wired to a chain reader that always throws, and proves the legacy
    /// message still flushes — through the SECOND project's own repository, never the first's.
    /// </summary>
    [Fact]
    public async Task A_pending_legacy_message_still_flushes_through_a_second_project_when_the_lowest_id_ones_chain_read_keeps_failing()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        const string FailingRepositoryPath = "/does/not/matter/on/a/fake/ledger-failing";
        const string HealthyRepositoryPath = "/does/not/matter/on/a/fake/ledger-healthy";
        const string HealthyProjectKey = "healthy-project-key";

        FakeLedger ledger = new();
        InMemoryMessageTransport transport = new(ledger);

        NodeContext nodeB = await NodeBootstrapSeed.NewNodeAsync(_postgres.Store, cts.Token);

        // The healthy project's own repository needs node B's self-announced node file too — the
        // transport's own read-side vouch check (InMemoryMessageTransport.ReadSinceAsync), never
        // required for the flush this test actually cares about, only for this test's own
        // after-the-fact read verifying what landed on the wire.
        await ledger.WriteAsync(
            new LedgerWriteRequest(
                HealthyRepositoryPath, $"refs/hall9k/ledger/nodes/{nodeB.NodeId}", $"nodes/{nodeB.NodeId}/node.yaml",
                $"node_id: \"{nodeB.NodeId}\"\npublic_key: \"ssh-ed25519 AAAAFAKE{nodeB.NodeId:N} test\"\n",
                ExpectedBlobId: null, "seed node file", new LedgerCommitter("seed", "seed@hall9k.local"),
                new LedgerSigningKey("/dev/null/seed")),
            cts.Token);

        Guid failingProjectId = DomainId.New();
        Guid healthyProjectId = DomainId.New();
        await using (IDocumentSession claimSession = _postgres.Store.LightweightSession())
        {
            OwnerAggregate owner =
                (await claimSession.Events.AggregateStreamAsync<OwnerAggregate>(nodeB.OwnerId, token: cts.Token))!;
            claimSession.Events.Append(
                nodeB.OwnerId, OwnerDecider.ClaimRoot(owner, "owner-b-root-fingerprint", verified: true, Now));

            // Registered in this order so failingProjectId (UUIDv7, minted first) sorts lower —
            // exactly the "lowest eligible project id" LegacyMessageAdoption and the old, fixed
            // eligibleProjects[0] rule both pick by.
            claimSession.Events.StartStream<ProjectAggregate>(
                failingProjectId,
                ProjectDecider.Register(
                    failingProjectId, nodeB.OwnerId, DomainId.New(), "failing", FailingRepositoryPath, null, null, Now));
            claimSession.Events.StartStream<ProjectAggregate>(
                healthyProjectId,
                ProjectDecider.Register(
                    healthyProjectId, nodeB.OwnerId, DomainId.New(), "healthy", HealthyRepositoryPath, null, null, Now));

            // The pending legacy message: node B's own outbox item queued before idea 202383dc's M2
            // shipped, still carrying Guid.Empty as its own ProjectId (MessageQueued's own doc).
            claimSession.Events.StartStream<MessageAggregate>(
                MessageStreamId.ForMessage(nodeB.NodeId, Guid.Empty, 1),
                new MessageQueued(
                    nodeB.NodeId, 1, "owner-b-root-fingerprint", MessageAudience.Project.Value, null, MessageKind.Note.Value,
                    "legacy pending on node B", Now, Guid.Empty));

            await claimSession.SaveChangesAsync(cts.Token);
        }

        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new AlwaysThrowingForOneRepositoryChainReader(FailingRepositoryPath, HealthyRepositoryPath, HealthyProjectKey),
            new MessageNodeIdentityResolver(new NodeKeyStore()), Options.Create(new DaemonOptions()),
            NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator());

        await engine.SweepOnceAsync(cts.Token);

        await using (IDocumentSession verifySession = _postgres.Store.LightweightSession())
        {
            MessageDetails? legacy = await verifySession.LoadAsync<MessageDetails>(
                MessageStreamId.ForMessage(nodeB.NodeId, Guid.Empty, 1), cts.Token);
            legacy!.SentAt.Should().NotBeNull("the healthy project's own flush must adopt it even though the lowest-id project's chain read keeps failing");
            legacy.ProjectId.Should().Be(healthyProjectId, "the healthy project is the one that actually adopted it");

            // Independent pre-PR review, cycle 2, verify pass (medium, low): before this fix,
            // nothing durably recorded which project actually claimed the adoption, so
            // LegacyMessageAdoption.IsAdoptingProjectAsync kept recomputing the static "lowest
            // eligible project id" guess forever, permanently disagreeing with this sweep's own
            // real, dynamic choice for as long as the lowest-id project's chain read kept
            // failing. This is the persisted fact that closes that gap.
            LegacyMessageAdoptionDetails? adoption = await verifySession.LoadAsync<LegacyMessageAdoptionDetails>(
                MessageStreamId.ForLegacyAdoption(), cts.Token);
            adoption.Should().NotBeNull("the sweep's own successful adopting flush must permanently record who the real adopter is");
            adoption!.ProjectId.Should().Be(
                healthyProjectId,
                "the persisted decision must name the project that actually adopted, never the lowest-id project the static guess alone would have named");
        }

        TransportReadResult fromHealthy = await transport.ReadSinceAsync(HealthyRepositoryPath, nodeB.NodeId, sinceSeq: 0, cts.Token);
        fromHealthy.Envelopes.Should().ContainSingle(envelope => envelope.Content.Contains("legacy pending on node B"));
    }

    /// <summary>
    /// Independent pre-PR review, cycle 6, conformance and adversarial lenses (medium and high):
    /// before this fix, the sibling test above's own dynamic fallback applied even when this node had
    /// ALREADY sent a legacy envelope — physically, permanently — into the lowest-id project's own
    /// outbox ref before the lowest-id project ever started failing. Redirecting a still-pending
    /// legacy message to a second, healthier project in that case would have left the healthier
    /// project's own outbox starting mid-sequence (an unfillable gap
    /// <see cref="GitLedgerMessageTransport.ReadSinceAsync"/>'s own gap-stop rule stalls every reader
    /// on forever) while the lowest-id project's own next real send, no longer protected by
    /// <c>NextSeqAsync</c>'s legacy fold once adoption named a different project, could silently
    /// overwrite the already-landed envelope. This node registers the identical two eligible
    /// projects as the sibling test, seeds an already-sent legacy envelope (seq 1) alongside a
    /// still-pending one (seq 2), and proves the sweep leaves the pending one alone rather than
    /// routing it through the healthy project while the lowest-id one's chain read keeps failing.
    /// </summary>
    [Fact]
    public async Task A_pending_legacy_message_never_redirects_to_a_second_project_once_this_node_has_already_sent_legacy_history_elsewhere()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        const string FailingRepositoryPath = "/does/not/matter/on/a/fake/ledger-failing-3";
        const string HealthyRepositoryPath = "/does/not/matter/on/a/fake/ledger-healthy-3";
        const string HealthyProjectKey = "healthy-project-key-3";

        FakeLedger ledger = new();
        InMemoryMessageTransport transport = new(ledger);

        NodeContext nodeB = await NodeBootstrapSeed.NewNodeAsync(_postgres.Store, cts.Token);

        await ledger.WriteAsync(
            new LedgerWriteRequest(
                HealthyRepositoryPath, $"refs/hall9k/ledger/nodes/{nodeB.NodeId}", $"nodes/{nodeB.NodeId}/node.yaml",
                $"node_id: \"{nodeB.NodeId}\"\npublic_key: \"ssh-ed25519 AAAAFAKE{nodeB.NodeId:N} test\"\n",
                ExpectedBlobId: null, "seed node file", new LedgerCommitter("seed", "seed@hall9k.local"),
                new LedgerSigningKey("/dev/null/seed")),
            cts.Token);

        Guid failingProjectId = DomainId.New();
        Guid healthyProjectId = DomainId.New();
        await using (IDocumentSession claimSession = _postgres.Store.LightweightSession())
        {
            OwnerAggregate owner =
                (await claimSession.Events.AggregateStreamAsync<OwnerAggregate>(nodeB.OwnerId, token: cts.Token))!;
            claimSession.Events.Append(
                nodeB.OwnerId, OwnerDecider.ClaimRoot(owner, "owner-b-root-fingerprint", verified: true, Now));

            // Registered in this order so failingProjectId (UUIDv7, minted first) sorts lower, the
            // same ordering the sibling tests above rely on.
            claimSession.Events.StartStream<ProjectAggregate>(
                failingProjectId,
                ProjectDecider.Register(
                    failingProjectId, nodeB.OwnerId, DomainId.New(), "failing", FailingRepositoryPath, null, null, Now));
            claimSession.Events.StartStream<ProjectAggregate>(
                healthyProjectId,
                ProjectDecider.Register(
                    healthyProjectId, nodeB.OwnerId, DomainId.New(), "healthy", HealthyRepositoryPath, null, null, Now));

            // The already-sent legacy envelope (seq 1): queued AND sent before idea 202383dc's M2
            // ever shipped, under the pre-M2 event schema that never carried a ProjectId at all — its
            // MessageSent still deserializes ProjectId as Guid.Empty forever, exactly like MessageQueued's
            // own doc describes for the sentinel this feature resolves. Physically, this is the
            // envelope the old, single-project sweep already landed on the lowest-id project's own
            // outbox ref, before that project ever started failing.
            claimSession.Events.StartStream<MessageAggregate>(
                MessageStreamId.ForMessage(nodeB.NodeId, Guid.Empty, 1),
                new MessageQueued(
                    nodeB.NodeId, 1, "owner-b-root-fingerprint", MessageAudience.Project.Value, null, MessageKind.Note.Value,
                    "already-sent legacy on node B", Now, Guid.Empty));
            claimSession.Events.Append(
                MessageStreamId.ForMessage(nodeB.NodeId, Guid.Empty, 1),
                new MessageSent(nodeB.NodeId, 1, Now, Guid.Empty));

            // The still-pending legacy envelope (seq 2): queued before M2 shipped, never yet flushed.
            claimSession.Events.StartStream<MessageAggregate>(
                MessageStreamId.ForMessage(nodeB.NodeId, Guid.Empty, 2),
                new MessageQueued(
                    nodeB.NodeId, 2, "owner-b-root-fingerprint", MessageAudience.Project.Value, null, MessageKind.Note.Value,
                    "still-pending legacy on node B", Now, Guid.Empty));

            await claimSession.SaveChangesAsync(cts.Token);
        }

        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new AlwaysThrowingForOneRepositoryChainReader(FailingRepositoryPath, HealthyRepositoryPath, HealthyProjectKey),
            new MessageNodeIdentityResolver(new NodeKeyStore()), Options.Create(new DaemonOptions()),
            NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator());

        await engine.SweepOnceAsync(cts.Token);

        await using (IDocumentSession verifySession = _postgres.Store.LightweightSession())
        {
            MessageDetails? pending = await verifySession.LoadAsync<MessageDetails>(
                MessageStreamId.ForMessage(nodeB.NodeId, Guid.Empty, 2), cts.Token);
            pending!.SentAt.Should().BeNull(
                "the healthy project must never adopt this backlog while the lowest-id project — the one "
                + "already holding this node's earlier legacy history — is unavailable, since doing so would "
                + "leave the healthy project's own outbox starting mid-sequence");

            LegacyMessageAdoptionDetails? adoption = await verifySession.LoadAsync<LegacyMessageAdoptionDetails>(
                MessageStreamId.ForLegacyAdoption(), cts.Token);
            adoption.Should().BeNull(
                "no project may be recorded as the legacy adopter until the lowest-id project — the only "
                + "one that can safely adopt once already-sent legacy history exists — actually succeeds");

            // The already-sent envelope must stay exactly as it was: still Guid.Empty, never
            // re-stamped by a flush that never touched it.
            MessageDetails? alreadySent = await verifySession.LoadAsync<MessageDetails>(
                MessageStreamId.ForMessage(nodeB.NodeId, Guid.Empty, 1), cts.Token);
            alreadySent!.ProjectId.Should().Be(Guid.Empty, "a flush that never ran against this envelope must never touch it");
        }

        TransportReadResult fromHealthy = await transport.ReadSinceAsync(HealthyRepositoryPath, nodeB.NodeId, sinceSeq: 0, cts.Token);
        fromHealthy.Envelopes.Should().BeEmpty(
            "the healthy project's own outbox must never receive this node's legacy backlog while the "
            + "lowest-id project — the only safe adopter once already-sent history exists — is unavailable");
    }

    /// <summary>
    /// Independent pre-PR review, cycle 4, adversarial lens (high): before the fix, whichever
    /// eligible project's own <c>FlushAsync</c> ran with <c>adoptUnassigned: true</c> and merely
    /// succeeded got pinned as the permanent legacy adopter — even one that had nothing pending but
    /// its own, already-project-scoped mail, with no still-Guid.Empty envelope in its batch at all.
    /// This node registers two eligible projects, the lower-id one wired to a chain reader that
    /// always throws (so the healthy, higher-id project is the one whose flush runs with
    /// adoptUnassigned: true), and the healthy project has only its OWN new message pending — no
    /// legacy backlog anywhere. The sweep must never record a legacy adoption decision at all here:
    /// nothing in this tick's own batch was ever legacy content for it to adopt.
    /// </summary>
    [Fact]
    public async Task A_flush_with_nothing_but_its_own_mail_never_pins_itself_as_the_legacy_adopter()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        const string FailingRepositoryPath = "/does/not/matter/on/a/fake/ledger-failing-2";
        const string HealthyRepositoryPath = "/does/not/matter/on/a/fake/ledger-healthy-2";
        const string HealthyProjectKey = "healthy-project-key-2";

        FakeLedger ledger = new();
        InMemoryMessageTransport transport = new(ledger);

        NodeContext nodeB = await NodeBootstrapSeed.NewNodeAsync(_postgres.Store, cts.Token);

        await ledger.WriteAsync(
            new LedgerWriteRequest(
                HealthyRepositoryPath, $"refs/hall9k/ledger/nodes/{nodeB.NodeId}", $"nodes/{nodeB.NodeId}/node.yaml",
                $"node_id: \"{nodeB.NodeId}\"\npublic_key: \"ssh-ed25519 AAAAFAKE{nodeB.NodeId:N} test\"\n",
                ExpectedBlobId: null, "seed node file", new LedgerCommitter("seed", "seed@hall9k.local"),
                new LedgerSigningKey("/dev/null/seed")),
            cts.Token);

        Guid failingProjectId = DomainId.New();
        Guid healthyProjectId = DomainId.New();
        await using (IDocumentSession claimSession = _postgres.Store.LightweightSession())
        {
            OwnerAggregate owner =
                (await claimSession.Events.AggregateStreamAsync<OwnerAggregate>(nodeB.OwnerId, token: cts.Token))!;
            claimSession.Events.Append(
                nodeB.OwnerId, OwnerDecider.ClaimRoot(owner, "owner-b-root-fingerprint", verified: true, Now));

            // Registered in this order so failingProjectId (UUIDv7, minted first) sorts lower, the
            // same ordering the sibling test above relies on.
            claimSession.Events.StartStream<ProjectAggregate>(
                failingProjectId,
                ProjectDecider.Register(
                    failingProjectId, nodeB.OwnerId, DomainId.New(), "failing", FailingRepositoryPath, null, null, Now));
            claimSession.Events.StartStream<ProjectAggregate>(
                healthyProjectId,
                ProjectDecider.Register(
                    healthyProjectId, nodeB.OwnerId, DomainId.New(), "healthy", HealthyRepositoryPath, null, null, Now));

            await claimSession.SaveChangesAsync(cts.Token);

            // The healthy project's own, already-project-scoped message — never a legacy Guid.Empty
            // one. Queued through MessageOutbox.QueueAsync (the real seam), the same way this
            // project's own ordinary traffic would be.
            await MessageOutbox.QueueAsync(
                claimSession, nodeB.NodeId, healthyProjectId, "owner-b-root-fingerprint", MessageAudience.Project, null,
                MessageKind.Note, "just this project's own mail", Now, cts.Token);
        }

        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            new AlwaysThrowingForOneRepositoryChainReader(FailingRepositoryPath, HealthyRepositoryPath, HealthyProjectKey),
            new MessageNodeIdentityResolver(new NodeKeyStore()), Options.Create(new DaemonOptions()),
            NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator());

        await engine.SweepOnceAsync(cts.Token);

        await using (IDocumentSession verifySession = _postgres.Store.LightweightSession())
        {
            MessageDetails? own = await verifySession.LoadAsync<MessageDetails>(
                MessageStreamId.ForMessage(nodeB.NodeId, healthyProjectId, 1), cts.Token);
            own!.SentAt.Should().NotBeNull("the healthy project's own mail still flushes normally");

            LegacyMessageAdoptionDetails? adoption = await verifySession.LoadAsync<LegacyMessageAdoptionDetails>(
                MessageStreamId.ForLegacyAdoption(), cts.Token);
            adoption.Should().BeNull(
                "nothing in this tick's own batch was ever legacy content — a successful flush of only this "
                + "project's own mail must never pin it as the permanent legacy adopter");
        }
    }

    /// <summary>
    /// A standing rotation must not be reported as revoked merely because its own root left this
    /// project's membership: <c>PersistRootRotationsAsync</c> used to build its "live" set only
    /// from <see cref="TrustChain.Members"/>, so a member's departure alone made its own rotation
    /// disappear from that set exactly the way an earlier root key genuinely voiding it would —
    /// and the revoker it then named, read from <see cref="TrustChain.OwnerChains"/> (discovered
    /// independently of membership), was usually the very node the rotation itself promoted
    /// (independent pre-PR review, cycle 1, both lenses, medium). This proves the standing record
    /// survives an ordinary membership removal untouched.
    /// </summary>
    [Fact]
    public async Task A_standing_rotation_survives_its_own_roots_membership_being_removed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        FakeLedger ledger = new();
        InMemoryMessageTransport transport = new(ledger);
        (NodeContext nodeB, Guid projectId) = await SeedOwnerAndProjectAsync(_postgres.Store, "teammate-rotation", cts.Token);

        const string teammateRoot = "teammate-root-fingerprint";
        const string teammateRootPublicKeyLine = "ssh-ed25519 AAAAFAKE teammate-root";
        Guid promotedNodeId = DomainId.New();
        LiveRootKey promotedKey = new("ssh-ed25519 AAAAFAKE promoted-node", "promoted-node-fingerprint", promotedNodeId.ToString());
        TrustedOwner teammateOwner = new(
            teammateRoot, teammateRootPublicKeyLine, [],
            RootKeys: [new LiveRootKey(teammateRootPublicKeyLine, teammateRoot, null), promotedKey]);

        // The teammate root's own chain is unchanged across both ticks — GitLedgerChainReader
        // discovers every owner root the ledger has ever seen independently of project membership
        // — only whether it is still a current member of THIS project changes.
        bool teammateStillAMember = true;
        FakeLedgerChainReader chainReader = new(_ => new TrustChain(
            new Dictionary<string, TrustedOwner> { [teammateRoot] = teammateOwner },
            teammateStillAMember ? [new ProjectMember(teammateRoot, MembershipRole.Member, Now)] : [],
            ProjectKey: "01ARZ3NDEKTSV4RRFFQ69G5FEC"));

        MessageSweepEngine engine = new(
            _postgres.Store, nodeB, new MessageOutbox(transport), new MessageInbox(transport), transport,
            chainReader, new MessageNodeIdentityResolver(new NodeKeyStore()),
            Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
            new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
            new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
            new EventCatchUpCoordinator());

        await engine.SweepOnceAsync(cts.Token);

        await using (IDocumentSession firstVerifySession = _postgres.Store.LightweightSession())
        {
            RootRotationDetails? observed = (await firstVerifySession.Query<RootRotationDetails>()
                .Where(record => record.ProjectId == projectId && record.RootFingerprint == teammateRoot)
                .ToListAsync(cts.Token)).SingleOrDefault();
            observed.Should().NotBeNull("the first sweep must observe the teammate's own live rotation");
            observed!.Revoked.Should().BeFalse();
        }

        teammateStillAMember = false;
        await engine.SweepOnceAsync(cts.Token);

        await using (IDocumentSession secondVerifySession = _postgres.Store.LightweightSession())
        {
            RootRotationDetails observed = (await secondVerifySession.Query<RootRotationDetails>()
                .Where(record => record.ProjectId == projectId && record.RootFingerprint == teammateRoot)
                .ToListAsync(cts.Token)).Single();
            observed.Revoked.Should().BeFalse(
                "the teammate's own root simply left this project's membership — nothing in the ledger ever "
                + "revoked its rotation");
            observed.RevokedByNodeId.Should().BeNull();
        }
    }

    /// <summary>An <see cref="ILedgerChainReader"/> that throws for one specific repository path
    /// (standing in for a chain read that genuinely keeps failing, not merely an absent genesis) and
    /// returns a real, usable <see cref="TrustChain"/> for another.</summary>
    private sealed class AlwaysThrowingForOneRepositoryChainReader(
        string failingRepositoryPath, string healthyRepositoryPath, string healthyProjectKey) : ILedgerChainReader
    {
        public Task<TrustChain> ComputeAsync(string repositoryPath, CancellationToken cancellationToken) =>
            repositoryPath == failingRepositoryPath
                ? throw new InvalidOperationException("Simulated: this project's own trust chain read never succeeds.")
                : repositoryPath == healthyRepositoryPath
                    ? Task.FromResult(new TrustChain(new Dictionary<string, TrustedOwner>(), [], ProjectKey: healthyProjectKey))
                    : Task.FromResult(TrustChain.Empty);
    }

    /// <summary>
    /// A peer's events-request read during a project's visit is answered and pushed before that same
    /// sweep call returns: the answer's batches and its completion notice sit on the transport,
    /// marked sent, with no second sweep, and the visit pushes them in one flush call of its own.
    /// </summary>
    [Fact]
    public async Task A_catch_up_answer_queued_while_reading_a_peer_is_pushed_before_the_same_sweep_returns()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        (MessageSweepEngine engine, CountingMessageTransport transport, NodeContext nodeB, Guid requestId) =
            await SeedPeerAskingForHistoryAsync(slowPeerReads: null, cts.Token);

        await engine.SweepOnceAsync(cts.Token);

        IReadOnlyList<MessageDetails> answer = await AnswerToAsync(requestId, nodeB.NodeId, cts.Token);
        answer.Should().Contain(message => message.Kind == MessageKind.Events.Value, "the seeded task's events answer");
        answer.Should().Contain(message => message.Kind == MessageKind.EventsAnswerComplete.Value);
        answer.Should().OnlyContain(message => message.SentAt != null, "every envelope of the answer was pushed in this call");

        TransportReadResult onWire = await transport.ReadSinceAsync(RepositoryPath, nodeB.NodeId, sinceSeq: 0, cts.Token);
        onWire.Envelopes.Select(envelope => envelope.Seq).Should().Contain(answer.Select(message => message.Seq));
        transport.FlushCount.Should().Be(1, "nothing was pending before the read, so only the flush after it pushes");
    }

    /// <summary>
    /// The sentAt of a pushed answer is read when the flush that lands it is made, not when the round
    /// started: every read of the asking peer waits a known delay, so the answer is queued and pushed
    /// at least that long after the time captured before the sweep began.
    /// </summary>
    [Fact]
    public async Task A_pushed_answer_records_the_flush_calls_time_as_its_sent_at_rather_than_the_rounds_start()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        TimeSpan delay = TimeSpan.FromSeconds(1);
        (MessageSweepEngine engine, _, NodeContext nodeB, Guid requestId) =
            await SeedPeerAskingForHistoryAsync(slowPeerReads: delay, cts.Token);

        DateTimeOffset beforeSweep = DateTimeOffset.UtcNow;
        await engine.SweepOnceAsync(cts.Token);

        IReadOnlyList<MessageDetails> answer = await AnswerToAsync(requestId, nodeB.NodeId, cts.Token);
        answer.Should().NotBeEmpty();
        foreach (MessageDetails message in answer)
        {
            message.SentAt.Should().NotBeNull();
            message.SentAt!.Value.Should().BeOnOrAfter(beforeSweep + delay, "the peer read held the answer back by the delay");
            message.SentAt.Value.Should().BeOnOrAfter(message.QueuedAt);
        }
    }

    [Fact]
    public async Task A_visit_that_queues_nothing_after_its_first_flush_pushes_pending_mail_in_exactly_one_flush_call()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        (NodeContext nodeB, Guid projectId) = await SeedOwnerAndProjectAsync(_postgres.Store, "quiet", cts.Token);
        await QueueNoteAsync(nodeB.NodeId, projectId, cts.Token);
        CountingMessageTransport transport = new(new InMemoryMessageTransport(new FakeLedger()));

        await NewEngine(transport, nodeB, PeerlessChain()).SweepOnceAsync(cts.Token);

        transport.FlushCount.Should().Be(1);
        await AssertNothingPendingAsync(nodeB.NodeId, cts.Token);
    }

    [Fact]
    public async Task A_visit_with_nothing_pending_and_nothing_queued_makes_no_flush_call()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        (NodeContext nodeB, _) = await SeedOwnerAndProjectAsync(_postgres.Store, "idle", cts.Token);
        CountingMessageTransport transport = new(new InMemoryMessageTransport(new FakeLedger()));

        await NewEngine(transport, nodeB, PeerlessChain()).SweepOnceAsync(cts.Token);

        transport.FlushCount.Should().Be(0);
        await AssertNothingPendingAsync(nodeB.NodeId, cts.Token);
    }

    /// <summary>A failed batch stays pending, so a second flush after the read would push it again;
    /// during an outage that would double the failing pushes every round.</summary>
    [Fact]
    public async Task A_failed_push_is_not_retried_by_the_same_visit()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(2));
        (NodeContext nodeB, Guid projectId) = await SeedOwnerAndProjectAsync(_postgres.Store, "outage", cts.Token);
        await QueueNoteAsync(nodeB.NodeId, projectId, cts.Token);
        CountingMessageTransport transport = new(new InMemoryMessageTransport(new FakeLedger())) { FailFlushes = true };

        MessageSweepResult result = await NewEngine(transport, nodeB, PeerlessChain()).SweepOnceAsync(cts.Token);

        transport.FlushCount.Should().Be(1);
        result.JustPushed.Should().BeFalse();
    }

    private const string SweepProjectKey = "01ARZ3NDEKTSV4RRFFQ69G5FEA";

    private static TrustChain PeerlessChain() =>
        new(new Dictionary<string, TrustedOwner>(), [], ProjectKey: SweepProjectKey);

    private MessageSweepEngine NewEngine(IMessageTransport transport, NodeContext node, TrustChain trustChain) => new(
        _postgres.Store, node, new MessageOutbox(transport), new MessageInbox(transport), transport,
        new FakeLedgerChainReader(trustChain),
        new MessageNodeIdentityResolver(new NodeKeyStore()),
        Options.Create(new DaemonOptions()), NullLogger<MessageSweepEngine>.Instance,
        new EventReplicationOutbox(new ReplicationProjectResolver()), new EventReplicationInbox(transport),
        new EventCatchUpInbox(transport, new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger())),
        new EventCatchUpCoordinator());

    private async Task QueueNoteAsync(Guid nodeId, Guid projectId, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        await MessageOutbox.QueueAsync(
            session, nodeId, projectId, "owner-b-root-fingerprint", MessageAudience.Project, about: null,
            MessageKind.Note, "pending before the visit", Now, cancellationToken);
    }

    private async Task AssertNothingPendingAsync(Guid nodeId, CancellationToken cancellationToken)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        bool anyPending = await session.Query<MessageDetails>()
            .Where(message => message.FromNodeId == nodeId && message.SentAt == null)
            .AnyAsync(cancellationToken);
        anyPending.Should().BeFalse("the visit queued nothing that would still be waiting");
    }

    private async Task<IReadOnlyList<MessageDetails>> AnswerToAsync(
        Guid requestId, Guid answeringNodeId, CancellationToken cancellationToken)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        return await session.Query<MessageDetails>()
            .Where(message => message.FromNodeId == answeringNodeId && message.About == requestId.ToString())
            .OrderBy(message => message.Seq)
            .ToListAsync(cancellationToken);
    }

    /// <summary>Node B holds a published task in its project; node A, vouched under its own owner,
    /// has pushed a bootstrap events-request addressed to node B. Nothing of node B's is pending. Node B's
    /// node file is seeded too, so a test can read node B's outbox back off the wire.</summary>
    private async Task<(MessageSweepEngine Engine, CountingMessageTransport Transport, NodeContext NodeB, Guid RequestId)>
        SeedPeerAskingForHistoryAsync(TimeSpan? slowPeerReads, CancellationToken cancellationToken)
    {
        Guid nodeA = DomainId.New();
        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, nodeA, cancellationToken);
        InMemoryMessageTransport wire = new(ledger);

        (NodeContext nodeB, Guid projectId) = await SeedOwnerAndProjectAsync(_postgres.Store, "answering", cancellationToken);
        await SeedNodeFileAsync(ledger, nodeB.NodeId, cancellationToken);
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            Guid taskId = DomainId.New();
            session.Events.StartStream<TaskAggregate>(
                taskId,
                TaskDecider.Add(
                    taskId, projectId, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, Now, nodeB.OwnerId),
                new TaskPublished(taskId, Now, nodeB.OwnerId));
            await session.SaveChangesAsync(cancellationToken);
        }

        Guid requestId = DomainId.New();
        MessageEnvelopeV1 request = new(
            Seq: 1, Now, nodeA, "owner-a-fingerprint", MessageAudience.Node(nodeB.NodeId), About: null,
            MessageKind.EventsRequest,
            EventReplicationCodec.EncodeRequest(
                new EventReplicationCodec.EventsRequestRecord(requestId, ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null)),
            ProjectKey: SweepProjectKey);
        await wire.FlushAsync(
            RepositoryPath, nodeA, [new TransportEnvelope(1, MessageEnvelopeCodec.Encode(request))],
            new LedgerCommitter("node-a", "node-a@hall9k.local"), new LedgerSigningKey("/dev/null/node-a"), cancellationToken);

        string nodeAFingerprint = NodeKeyStore.Fingerprint($"ssh-ed25519 AAAAFAKE{nodeA:N} test");
        TrustChain trustChain = new(
            new Dictionary<string, TrustedOwner>
            {
                ["owner-a-fingerprint"] = new TrustedOwner(
                    "owner-a-fingerprint", "ssh-ed25519 AAAAFAKE owner-a-root",
                    [new TrustedNode(nodeA.ToString(), $"ssh-ed25519 AAAAFAKE{nodeA:N} test", nodeAFingerprint, Now)]),
            },
            [],
            ProjectKey: SweepProjectKey);

        CountingMessageTransport transport = new(wire)
        {
            SlowReads = slowPeerReads is { } delay ? (nodeA, delay) : null,
        };
        return (NewEngine(transport, nodeB, trustChain), transport, nodeB, requestId);
    }

    /// <summary>Shared setup <see cref="A_sweep_persists_a_dropped_unverifiable_vouch_its_trust_chain_observed"/>
    /// also inlines: a fresh node claims an owner root and registers one project, so a
    /// <see cref="MessageSweepEngine"/> built against it has somewhere to persist an unverified
    /// write.</summary>
    private static async Task<(NodeContext NodeB, Guid ProjectId)> SeedOwnerAndProjectAsync(
        IDocumentStore store, string projectName, CancellationToken cancellationToken)
    {
        NodeContext nodeB = await NodeBootstrapSeed.NewNodeAsync(store, cancellationToken);
        Guid projectId = DomainId.New();
        await using (IDocumentSession claimSession = store.LightweightSession())
        {
            OwnerAggregate owner =
                (await claimSession.Events.AggregateStreamAsync<OwnerAggregate>(nodeB.OwnerId, token: cancellationToken))!;
            claimSession.Events.Append(
                nodeB.OwnerId, OwnerDecider.ClaimRoot(owner, "owner-b-root-fingerprint", verified: true, Now));

            claimSession.Events.StartStream<ProjectAggregate>(
                projectId,
                ProjectDecider.Register(
                    projectId, nodeB.OwnerId, DomainId.New(), projectName, RepositoryPath, null, null, Now));
            await claimSession.SaveChangesAsync(cancellationToken);
        }

        return (nodeB, projectId);
    }

    private static async Task SeedNodeFileAsync(FakeLedger ledger, Guid nodeId, CancellationToken cancellationToken)
    {
        LedgerCommitter committer = new("seed", "seed@hall9k.local");
        LedgerSigningKey signingKey = new("/dev/null/seed");
        string content = $"node_id: \"{nodeId}\"\npublic_key: \"ssh-ed25519 AAAAFAKE{nodeId:N} test\"\n";
        await ledger.WriteAsync(
            new LedgerWriteRequest(
                RepositoryPath, $"refs/hall9k/ledger/nodes/{nodeId}", $"nodes/{nodeId}/node.yaml", content,
                ExpectedBlobId: null, "seed node file", committer, signingKey),
            cancellationToken);
    }

    /// <summary>Counts <see cref="IMessageTransport.ProbeAsync"/> and
    /// <see cref="IMessageTransport.ReadSinceAsync"/> calls against a real
    /// <see cref="InMemoryMessageTransport"/>, so a test can prove a second sweep skipped a read
    /// rather than merely inferring it from projection state that a skipped read and a read that
    /// found nothing new both leave identical.</summary>
    /// <para>Also counts <see cref="IMessageTransport.FlushAsync"/> calls, can make every flush fail
    /// the way a rejected push does, and can hold every read of one sender for a fixed delay.</para>
    private sealed class CountingMessageTransport(IMessageTransport inner) : IMessageTransport
    {
        public int ProbeCount { get; private set; }
        public int ReadCount { get; private set; }
        public int FlushCount { get; private set; }
        public bool FailFlushes { get; init; }
        public (Guid SenderNodeId, TimeSpan Delay)? SlowReads { get; init; }

        public Task SendAsync(
            string repositoryPath, Guid fromNodeId, long seq, string content, LedgerCommitter committer,
            LedgerSigningKey signingKey, CancellationToken cancellationToken) =>
            inner.SendAsync(repositoryPath, fromNodeId, seq, content, committer, signingKey, cancellationToken);

        public Task FlushAsync(
            string repositoryPath, Guid fromNodeId, IReadOnlyList<TransportEnvelope> envelopes,
            LedgerCommitter committer, LedgerSigningKey signingKey, CancellationToken cancellationToken)
        {
            FlushCount++;
            return FailFlushes
                ? throw new InvalidOperationException("push rejected for the test")
                : inner.FlushAsync(repositoryPath, fromNodeId, envelopes, committer, signingKey, cancellationToken);
        }

        public async Task<TransportReadResult> ReadSinceAsync(
            string repositoryPath, Guid senderNodeId, long sinceSeq, CancellationToken cancellationToken,
            TrustChain? trustChain = null)
        {
            ReadCount++;
            if (SlowReads is { } slow && slow.SenderNodeId == senderNodeId)
            {
                await Task.Delay(slow.Delay, cancellationToken);
            }

            return await inner.ReadSinceAsync(repositoryPath, senderNodeId, sinceSeq, cancellationToken, trustChain);
        }

        public Task<IReadOnlyList<MessageOutboxTip>> ProbeAsync(string repositoryPath, CancellationToken cancellationToken)
        {
            ProbeCount++;
            return inner.ProbeAsync(repositoryPath, cancellationToken);
        }

        public Task SquashAsync(
            string repositoryPath, Guid fromNodeId, IReadOnlyList<TransportEnvelope> survivors, long lowWaterMark,
            LedgerCommitter committer, LedgerSigningKey signingKey, CancellationToken cancellationToken) =>
            inner.SquashAsync(repositoryPath, fromNodeId, survivors, lowWaterMark, committer, signingKey, cancellationToken);
    }
}
