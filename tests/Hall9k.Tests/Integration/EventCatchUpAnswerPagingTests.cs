using FluentAssertions;
using Hall9k.Connectors.Ledger;
using Hall9k.Connectors.Messaging;
using Hall9k.Connectors.Replication;
using Hall9k.Connectors.Trust;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Services;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// A catch-up answer read in bounded pages, with its progress committed beside every envelope it
/// queues: paging changes nothing about what is queued, an interrupted answer resumes after its last
/// queued batch, and a request whose terminal envelope is queued is not answered again.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class EventCatchUpAnswerPagingTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string RepositoryPath = "/repo-catchup-paging";
    private const string OwnerFingerprint = "owner-a-fingerprint";
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private readonly PostgresFixture _postgres;

    public EventCatchUpAnswerPagingTests(PostgresFixture postgres) => _postgres = postgres;

    public async Task InitializeAsync() => await _postgres.Store.Advanced.Clean.CompletelyRemoveAllAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_full_history_and_a_bootstrap_answer_queue_the_same_envelopes_whatever_the_page_size()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(4));
        Seeded seeded = await SeedAsync(matchingTasks: 80, cts.Token);
        long storeSize = await CountEventsAsync(cts.Token);
        const int smallPage = 7;
        storeSize.Should().BeGreaterThan(5 * smallPage, "the small page size must spread the store over at least five pages");

        EventsRequestShape[] shapes =
        [
            requestId => new EventReplicationCodec.EventsRequestRecord(
                requestId, ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null, SinceGlobalSequence: 0),
            requestId => new EventReplicationCodec.EventsRequestRecord(
                requestId, ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null),
        ];

        foreach (EventsRequestShape shape in shapes)
        {
            Answer paged = await AnswerAsync(seeded, shape(DomainId.New()), smallPage, cts.Token);
            Answer whole = await AnswerAsync(seeded, shape(DomainId.New()), (int)storeSize + 100, cts.Token);

            paged.Batches.Should().HaveCountGreaterThan(1, "the matches span more than one envelope");
            paged.Batches.Should().Equal(whole.Batches, "paging adds, drops and reorders nothing");
            paged.CompleteCount.Should().Be(whole.CompleteCount).And.Be(paged.Batches.Count);
            paged.UnavailableCount.Should().Be(0);

            List<EventReplicationCodec.ReplicatedEventRecord> records = paged.Records;
            records.Select(record => record.StreamId).Should().OnlyContain(
                streamId => seeded.MatchingStreamIds.Contains(streamId),
                "every exclusion still holds: private, fleet, project identity, the requester's own, and other projects");
            records.Should().HaveCount(seeded.MatchingStreamIds.Count * 3);
        }
    }

    [Fact]
    public async Task An_interrupted_answer_resumes_after_its_last_queued_batch()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(4));
        Seeded seeded = await SeedAsync(matchingTasks: 140, cts.Token);
        const int pageSize = 50;

        Answer reference = await AnswerAsync(seeded, BootstrapRequest(DomainId.New()), pageSize, cts.Token);
        reference.Batches.Should().HaveCountGreaterThan(2, "the interruption needs batches both before and after it");

        EventReplicationCodec.EventsRequestRecord request = BootstrapRequest(DomainId.New());
        EventCatchUpResponder responder = Responder(pageSize);
        using CancellationTokenSource interrupt = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        CancelAfterCommits listener = new(interrupt, commits: 1);
        SessionOptions options = new();
        options.Listeners.Add(listener);
        await using (IDocumentSession session = _postgres.Store.OpenSession(options))
        {
            Func<Task> answer = () => responder.AnswerAsync(
                session, RepositoryPath, seeded.NodeA, OwnerFingerprint, seeded.ProjectId, seeded.RequesterNodeId, request,
                Now, TrustChain.Empty, interrupt.Token);
            await answer.Should().ThrowAsync<OperationCanceledException>();
        }

        (await ReadAnswerAsync(request.RequestId, cts.Token)).Batches.Should().HaveCount(
            1, "the interruption lands after the first batch committed and before the second");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            int resumed = await responder.AnswerAsync(
                session, RepositoryPath, seeded.NodeA, OwnerFingerprint, seeded.ProjectId, seeded.RequesterNodeId, request,
                Now, TrustChain.Empty, cts.Token);
            resumed.Should().Be(reference.Batches.Count - 1);
        }

        Answer interrupted = await ReadAnswerAsync(request.RequestId, cts.Token);
        interrupted.Records.Select(record => record.OriginEventId).Should().Equal(
            reference.Records.Select(record => record.OriginEventId),
            "every matching event is queued once across both attempts, in ascending global sequence order");
        interrupted.CompleteCount.Should().Be(reference.Batches.Count, "the count covers the batches of both attempts");
        interrupted.CompleteEnvelopes.Should().Be(1);
        interrupted.UnavailableCount.Should().Be(0);
    }

    [Fact]
    public async Task A_request_matching_nothing_over_several_pages_is_declined_once()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(4));
        Seeded seeded = await SeedAsync(matchingTasks: 0, cts.Token);
        const int pageSize = 3;
        (await CountEventsAsync(cts.Token)).Should().BeGreaterThan(3 * pageSize);

        EventReplicationCodec.EventsRequestRecord request = BootstrapRequest(DomainId.New());
        Answer answer = await AnswerAsync(seeded, request, pageSize, cts.Token);
        answer.Batches.Should().BeEmpty();
        answer.CompleteEnvelopes.Should().Be(0);
        answer.UnavailableCount.Should().Be(1, "nothing on any page matched");

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await Responder(pageSize).AnswerAsync(
                session, RepositoryPath, seeded.NodeA, OwnerFingerprint, seeded.ProjectId, seeded.RequesterNodeId, request,
                Now, TrustChain.Empty, cts.Token);
        }

        (await ReadAnswerAsync(request.RequestId, cts.Token)).UnavailableCount.Should().Be(
            1, "a request whose terminal envelope is queued is not answered again");
    }

    [Fact]
    public async Task Reading_a_senders_requests_again_resumes_the_interrupted_one_and_skips_the_finished_one()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(4));
        Seeded seeded = await SeedAsync(matchingTasks: 140, cts.Token);
        const int pageSize = 50;
        Guid streamOnlyTaskId = seeded.MatchingStreamIds[0];

        Answer reference = await AnswerAsync(seeded, BootstrapRequest(DomainId.New()), pageSize, cts.Token);
        reference.Batches.Should().HaveCountGreaterThan(2);

        FakeLedger ledger = new();
        await SeedNodeFileAsync(ledger, seeded.RequesterNodeId, cts.Token);
        InMemoryMessageTransport transport = new(ledger);

        EventReplicationCodec.EventsRequestRecord first = new(
            DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, streamOnlyTaskId);
        EventReplicationCodec.EventsRequestRecord second = BootstrapRequest(DomainId.New());
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            foreach (EventReplicationCodec.EventsRequestRecord request in new[] { first, second })
            {
                await MessageOutbox.QueueAsync(
                    session, seeded.RequesterNodeId, seeded.ProjectId, "owner-b-fingerprint",
                    MessageAudience.Node(seeded.NodeA), about: null, MessageKind.EventsRequest,
                    EventReplicationCodec.EncodeRequest(request), Now, cts.Token);
            }

            (LedgerCommitter committer, LedgerSigningKey signingKey) = Signing("node-b");
            await new MessageOutbox(transport).FlushAsync(
                session, RepositoryPath, seeded.RequesterNodeId, seeded.ProjectId, "shared-project-key",
                adoptUnassigned: false, committer, signingKey, Now, cts.Token);
        }

        EventCatchUpInbox inbox = new(transport, Responder(pageSize));

        // The first answer is one batch and its completion, so the third commit is the second
        // answer's first batch.
        using CancellationTokenSource interrupt = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        SessionOptions options = new();
        options.Listeners.Add(new CancelAfterCommits(interrupt, commits: 3));
        await using (IDocumentSession session = _postgres.Store.OpenSession(options))
        {
            Func<Task> read = () => inbox.ReadFromAsync(
                session, RepositoryPath, seeded.RequesterNodeId, seeded.ProjectId, seeded.NodeA, OwnerFingerprint, Now,
                trustChain: null, interrupt.Token);
            await read.Should().ThrowAsync<OperationCanceledException>();
        }

        (await ReadAnswerAsync(first.RequestId, cts.Token)).CompleteEnvelopes.Should().Be(1);
        (await ReadAnswerAsync(second.RequestId, cts.Token)).Batches.Should().HaveCount(1);
        await using (IQuerySession query = _postgres.Store.QuerySession())
        {
            (await query.Query<EventCatchUpAnswerProgress>()
                .CountAsync(progress => progress.RequestId == first.RequestId || progress.RequestId == second.RequestId, cts.Token)).Should().Be(
                2, "both answers' progress stands while the cursor has not moved past them");
        }

        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            EventCatchUpInboxReadResult result = await inbox.ReadFromAsync(
                session, RepositoryPath, seeded.RequesterNodeId, seeded.ProjectId, seeded.NodeA, OwnerFingerprint, Now,
                trustChain: null, cts.Token);
            result.RequestsAnswered.Should().Be(1, "the finished request is not answered again");
        }

        Answer firstAnswer = await ReadAnswerAsync(first.RequestId, cts.Token);
        firstAnswer.Batches.Should().HaveCount(1);
        firstAnswer.CompleteEnvelopes.Should().Be(1);

        Answer secondAnswer = await ReadAnswerAsync(second.RequestId, cts.Token);
        secondAnswer.Records.Select(record => record.OriginEventId).Should().Equal(
            reference.Records.Select(record => record.OriginEventId));
        secondAnswer.CompleteEnvelopes.Should().Be(1);
        secondAnswer.CompleteCount.Should().Be(reference.Batches.Count);

        await using (IQuerySession query = _postgres.Store.QuerySession())
        {
            (await query.Query<EventCatchUpAnswerProgress>()
                .CountAsync(progress => progress.RequestId == first.RequestId || progress.RequestId == second.RequestId, cts.Token)).Should().Be(
                0, "the cursor commit that moves past both requests removes their progress");
        }
    }

    private delegate EventReplicationCodec.EventsRequestRecord EventsRequestShape(Guid requestId);

    private static EventReplicationCodec.EventsRequestRecord BootstrapRequest(Guid requestId) =>
        new(requestId, ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null);

    private EventCatchUpResponder Responder(int pageSize) =>
        new(new ReplicationProjectResolver(), new FakeLedger(), pageSize);

    private async Task<Answer> AnswerAsync(
        Seeded seeded, EventReplicationCodec.EventsRequestRecord request, int pageSize, CancellationToken cancellationToken)
    {
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            await Responder(pageSize).AnswerAsync(
                session, RepositoryPath, seeded.NodeA, OwnerFingerprint, seeded.ProjectId, seeded.RequesterNodeId, request,
                Now, TrustChain.Empty, cancellationToken);
        }

        return await ReadAnswerAsync(request.RequestId, cancellationToken);
    }

    private async Task<Answer> ReadAnswerAsync(Guid requestId, CancellationToken cancellationToken)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        IReadOnlyList<MessageDetails> messages = await session.Query<MessageDetails>()
            .OrderBy(message => message.Seq)
            .ToListAsync(cancellationToken);

        List<string> batches = [.. messages
            .Where(message => message.Kind == MessageKind.Events.Value && message.About == requestId.ToString())
            .Select(message => message.Body ?? "")];
        List<EventReplicationCodec.EventsAnswerCompleteRecord> completes = [.. messages
            .Where(message => message.Kind == MessageKind.EventsAnswerComplete.Value)
            .Select(message => EventReplicationCodec.DecodeAnswerComplete(message.Body ?? ""))
            .OfType<EventReplicationCodec.EventsAnswerCompleteRecord>()
            .Where(complete => complete.RequestId == requestId)];
        int unavailable = messages
            .Where(message => message.Kind == MessageKind.EventsUnavailable.Value)
            .Select(message => EventReplicationCodec.DecodeUnavailable(message.Body ?? ""))
            .Count(record => record?.RequestId == requestId);
        return new Answer(batches, completes.Count, completes.Sum(complete => complete.EnvelopeCount), unavailable);
    }

    private async Task<long> CountEventsAsync(CancellationToken cancellationToken)
    {
        await using IQuerySession session = _postgres.Store.QuerySession();
        return await session.Events.QueryAllRawEvents().CountAsync(cancellationToken);
    }

    /// <summary>
    /// Node A's store, holding <paramref name="matchingTasks"/> published tasks a requester may be
    /// sent, interleaved with what every exclusion keeps back: whole pages of another project's
    /// tasks, private and fleet-scoped drafts, the project's own registration, and a task the
    /// requester itself produced.
    /// </summary>
    private async Task<Seeded> SeedAsync(int matchingTasks, CancellationToken cancellationToken)
    {
        Guid nodeA = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid otherProjectId = DomainId.New();
        Guid requesterNodeId = DomainId.New();
        List<Guid> matching = [];

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "macOS", Now));
        session.Events.StartStream<ProjectAggregate>(
            projectId, new ProjectRegistered(projectId, ownerId, DomainId.New(), "Shared Project", "/repo-a", null, "main", Now));
        await session.SaveChangesAsync(cancellationToken);

        for (int i = 0; i < Math.Max(matchingTasks, 1) + 4; i++)
        {
            if (i % 20 == 0)
            {
                for (int other = 0; other < 6; other++)
                {
                    StartPublishedTask(session, otherProjectId, ownerId);
                }
            }

            switch (i % 25)
            {
                case 3:
                    StartPrivateTask(session, projectId, ownerId);
                    break;
                case 7:
                    StartDraftTask(session, projectId, ownerId);
                    break;
                case 11:
                    StartRequesterOwnTask(session, projectId, ownerId, requesterNodeId);
                    break;
            }

            if (i < matchingTasks)
            {
                matching.Add(StartPublishedTask(session, projectId, ownerId));
            }

            await session.SaveChangesAsync(cancellationToken);
        }

        return new Seeded(nodeA, projectId, requesterNodeId, matching);
    }

    private static Guid StartPublishedTask(IDocumentSession session, Guid projectId, Guid ownerId)
    {
        Guid taskId = DomainId.New();
        session.Events.StartStream<TaskAggregate>(
            taskId,
            TaskDecider.Add(taskId, projectId, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, Now, ownerId),
            new TaskPublished(taskId, Now, ownerId),
            new TaskAssigned(taskId, ownerId, [], Now, ownerId));
        return taskId;
    }

    /// <summary>A never-published draft, which is fleet-scoped and so withheld from a requester
    /// whose owner the empty trust chain cannot place.</summary>
    private static void StartDraftTask(IDocumentSession session, Guid projectId, Guid ownerId)
    {
        Guid taskId = DomainId.New();
        session.Events.StartStream<TaskAggregate>(
            taskId,
            TaskDecider.Add(taskId, projectId, "Fleet draft", ["it ships"], TaskType.Feature, null, null, null, Now, ownerId));
    }

    private static void StartPrivateTask(IDocumentSession session, Guid projectId, Guid ownerId)
    {
        Guid taskId = DomainId.New();
        TaskAdded added = TaskDecider.Add(
            taskId, projectId, "Keep this quiet", ["stays quiet"], TaskType.Feature, null, null, null, Now, ownerId);
        TaskAggregate task = new();
        task.Apply(added);
        session.Events.StartStream<TaskAggregate>(
            taskId, added, TaskDecider.SetPrivate(task, isPrivate: true, Now, ownerId));
    }

    private static void StartRequesterOwnTask(IDocumentSession session, Guid projectId, Guid ownerId, Guid requesterNodeId)
    {
        Guid taskId = DomainId.New();
        StreamAction stream = session.Events.StartStream<TaskAggregate>(
            taskId,
            TaskDecider.Add(taskId, projectId, "The requester's own", ["it ships"], TaskType.Feature, null, null, null, Now, ownerId),
            new TaskPublished(taskId, Now, ownerId));
        long originSequence = 1;
        foreach (IEvent appended in stream.Events)
        {
            appended.SetHeader(ReplicationEventHeaders.OriginNodeId, requesterNodeId.ToString());
            appended.SetHeader(ReplicationEventHeaders.OriginOwnerRootFingerprint, OwnerFingerprint);
            appended.SetHeader(ReplicationEventHeaders.OriginEventId, DomainId.New().ToString());
            appended.SetHeader(ReplicationEventHeaders.OriginSequence, (originSequence++).ToString());
            appended.SetHeader(ReplicationEventHeaders.ReceivedFromNodeId, requesterNodeId.ToString());
            appended.SetHeader(ReplicationEventHeaders.ReceivedAt, Now.ToString("O"));
        }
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

    private sealed record Seeded(Guid NodeA, Guid ProjectId, Guid RequesterNodeId, List<Guid> MatchingStreamIds);

    private sealed record Answer(List<string> Batches, int CompleteEnvelopes, int CompleteCount, int UnavailableCount)
    {
        public List<EventReplicationCodec.ReplicatedEventRecord> Records =>
            [.. Batches.SelectMany(body => EventReplicationCodec.DecodeBatch(body) ?? [])];
    }

    /// <summary>Stands in for a restart: cancels the answer's token once the session has committed
    /// <paramref name="commits"/> times, so everything after that commit is lost.</summary>
    private sealed class CancelAfterCommits(CancellationTokenSource source, int commits) : DocumentSessionListenerBase
    {
        private int _committed;

        public override Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
        {
            if (++_committed == commits)
            {
                source.Cancel();
            }

            return Task.CompletedTask;
        }
    }
}
