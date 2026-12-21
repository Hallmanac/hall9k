using FluentAssertions;
using Hall9k.Connectors.Replication;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Node;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Events;
using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Tests.Fakes;
using Marten;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// A catch-up answer read one round at a time, each round stopping at the responder's per-round page
/// limit: a history whose leading pages match nothing still ends in its events and a completion, and
/// a history matching nothing at all is declined once, on the round that finishes the scan.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class EventCatchUpAnswerRoundsTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string RepositoryPath = "/repo-catchup-rounds";
    private const string OwnerFingerprint = "owner-a-fingerprint";
    private const int PageSize = 4;
    private const int MaxPagesPerRound = 2;
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private readonly PostgresFixture _postgres;

    public EventCatchUpAnswerRoundsTests(PostgresFixture postgres) => _postgres = postgres;

    public async Task InitializeAsync() => await _postgres.Store.Advanced.Clean.CompletelyRemoveAllAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_history_whose_leading_pages_match_nothing_is_answered_with_its_events_and_a_completion()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(4));
        Seeded seeded = await SeedAsync(leadingUnmatchedTasks: 8, matchingTasks: 5, cts.Token);
        EventReplicationCodec.EventsRequestRecord request = FullHistoryRequest();

        List<EventCatchUpAnswerOutcome> rounds = await AnswerInRoundsAsync(seeded, request, cts.Token);

        rounds.Should().HaveCountGreaterThan(2);
        rounds[0].Should().Be(
            new EventCatchUpAnswerOutcome(0, AlreadyFinished: false, InProgress: true),
            "the first round's pages hold only another project's history");
        Answer answer = await ReadAnswerAsync(request.RequestId, cts.Token);
        answer.UnavailableCount.Should().Be(0, "the history did match, further in");
        answer.CompleteEnvelopes.Should().Be(1);
        answer.CompleteCount.Should().Be(answer.Batches.Count);
        answer.Records.Select(record => record.StreamId).Distinct().Should().BeEquivalentTo(seeded.MatchingStreamIds);
        answer.Records.Should().HaveCount(seeded.MatchingStreamIds.Count * 3);
    }

    [Fact]
    public async Task A_history_matching_nothing_over_more_pages_than_one_round_reads_is_declined_once_on_the_last_round()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(4));
        Seeded seeded = await SeedAsync(leadingUnmatchedTasks: 8, matchingTasks: 0, cts.Token);
        EventReplicationCodec.EventsRequestRecord request = FullHistoryRequest();
        EventCatchUpResponder responder = Responder();

        int rounds = 0;
        while (true)
        {
            rounds.Should().BeLessThan(50);
            EventCatchUpAnswerOutcome outcome = await AnswerOneRoundAsync(responder, seeded, request, cts.Token);
            rounds++;
            int unavailable = (await ReadAnswerAsync(request.RequestId, cts.Token)).UnavailableCount;
            if (!outcome.InProgress)
            {
                unavailable.Should().Be(1, "the round that finishes the scan declines");
                break;
            }

            unavailable.Should().Be(0, "no round before the last one has scanned the whole history");
        }

        rounds.Should().BeGreaterThan(1, "the history spans more pages than one round reads");
        EventCatchUpAnswerOutcome again = await AnswerOneRoundAsync(responder, seeded, request, cts.Token);
        again.AlreadyFinished.Should().BeTrue();
        Answer answer = await ReadAnswerAsync(request.RequestId, cts.Token);
        answer.UnavailableCount.Should().Be(1);
        answer.Batches.Should().BeEmpty();
        answer.CompleteEnvelopes.Should().Be(0);
    }

    /// <summary>Slicing is off unless a caller sets a per-round limit: until the asking side holds
    /// back live events for a stream an answer has only half delivered, an answer spread over rounds
    /// can lose that stream's middle, so the default answers in one round.</summary>
    [Fact]
    public async Task By_default_a_history_spanning_many_pages_is_answered_to_its_completion_in_one_round()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(4));
        Seeded seeded = await SeedAsync(leadingUnmatchedTasks: 8, matchingTasks: 5, cts.Token);
        EventReplicationCodec.EventsRequestRecord request = FullHistoryRequest();

        EventCatchUpAnswerOutcome outcome = await AnswerOneRoundAsync(
            new EventCatchUpResponder(new ReplicationProjectResolver(), new FakeLedger(), PageSize), seeded, request,
            cts.Token);

        outcome.InProgress.Should().BeFalse("no per-round page limit applies by default");
        Answer answer = await ReadAnswerAsync(request.RequestId, cts.Token);
        answer.CompleteEnvelopes.Should().Be(1, "the one round reaches the end of the history");
        answer.Records.Should().HaveCount(seeded.MatchingStreamIds.Count * 3);
    }

    private static EventReplicationCodec.EventsRequestRecord FullHistoryRequest() =>
        new(DomainId.New(), ForOriginNodeId: null, SinceOriginSequence: 0, ForStreamId: null, SinceGlobalSequence: 0);

    private static EventCatchUpResponder Responder() =>
        new(new ReplicationProjectResolver(), new FakeLedger(), PageSize, MaxPagesPerRound);

    private async Task<List<EventCatchUpAnswerOutcome>> AnswerInRoundsAsync(
        Seeded seeded, EventReplicationCodec.EventsRequestRecord request, CancellationToken cancellationToken)
    {
        EventCatchUpResponder responder = Responder();
        List<EventCatchUpAnswerOutcome> rounds = [];
        do
        {
            rounds.Count.Should().BeLessThan(50);
            rounds.Add(await AnswerOneRoundAsync(responder, seeded, request, cancellationToken));
        }
        while (rounds[^1].InProgress);

        return rounds;
    }

    /// <summary>One round, in a session of its own, the way each sweep round reads a request.</summary>
    private async Task<EventCatchUpAnswerOutcome> AnswerOneRoundAsync(
        EventCatchUpResponder responder, Seeded seeded, EventReplicationCodec.EventsRequestRecord request,
        CancellationToken cancellationToken)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        EventCatchUpAnswerOutcome outcome = await responder.AnswerRequestAsync(
            session, RepositoryPath, seeded.NodeA, OwnerFingerprint, seeded.ProjectId, seeded.RequesterNodeId, request,
            Now, trustChain: null, cancellationToken);
        await session.SaveChangesAsync(cancellationToken);
        return outcome;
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
            .Count(message => EventReplicationCodec.DecodeUnavailable(message.Body ?? "")?.RequestId == requestId);
        return new Answer(batches, completes.Count, completes.Sum(complete => complete.EnvelopeCount), unavailable);
    }

    /// <summary>Node A's store: <paramref name="leadingUnmatchedTasks"/> published tasks of a project
    /// the request is not about, then <paramref name="matchingTasks"/> published tasks of the one it
    /// is.</summary>
    private async Task<Seeded> SeedAsync(int leadingUnmatchedTasks, int matchingTasks, CancellationToken cancellationToken)
    {
        Guid nodeA = DomainId.New();
        Guid ownerId = DomainId.New();
        Guid projectId = DomainId.New();
        Guid otherProjectId = DomainId.New();
        List<Guid> matching = [];

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        session.Events.StartStream<NodeAggregate>(nodeA, new NodeRegistered(nodeA, ownerId, "node-a", "macOS", Now));
        session.Events.StartStream<ProjectAggregate>(
            projectId, new ProjectRegistered(projectId, ownerId, DomainId.New(), "Shared Project", "/repo-a", null, "main", Now));
        await session.SaveChangesAsync(cancellationToken);

        for (int i = 0; i < leadingUnmatchedTasks; i++)
        {
            StartPublishedTask(session, otherProjectId, ownerId);
            await session.SaveChangesAsync(cancellationToken);
        }

        for (int i = 0; i < matchingTasks; i++)
        {
            matching.Add(StartPublishedTask(session, projectId, ownerId));
            await session.SaveChangesAsync(cancellationToken);
        }

        return new Seeded(nodeA, projectId, DomainId.New(), matching);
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

    private sealed record Seeded(Guid NodeA, Guid ProjectId, Guid RequesterNodeId, List<Guid> MatchingStreamIds);

    private sealed record Answer(List<string> Batches, int CompleteEnvelopes, int CompleteCount, int UnavailableCount)
    {
        public List<EventReplicationCodec.ReplicatedEventRecord> Records =>
            [.. Batches.SelectMany(body => EventReplicationCodec.DecodeBatch(body) ?? [])];
    }
}
