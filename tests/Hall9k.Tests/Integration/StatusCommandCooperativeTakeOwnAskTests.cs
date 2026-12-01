using JasperFx.Events;
using FluentAssertions;
using Hall9k.Cli.Commands;
using Hall9k.Connectors.Messaging;
using Hall9k.Domain.Features.Message;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Infrastructure.Bootstrap;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using Hall9k.Tests.TestSupport;
using Marten;
using Marten.Events;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// <c>h9k status</c>'s cooperative-take pane naming this node's own outstanding ask even when the
/// holder never received or processed the request at all, so <c>TaskListItem.PendingTakeRequestedByNodeId</c>
/// stays null forever — the case the take-timeout wording exists for hardest (independent pre-PR
/// review, cycle 5, adversarial lens, medium). <see cref="StatusCommand.WriteCooperativeTakeAsync"/>
/// now falls back to <see cref="PendingOwnAskLookup"/>, which reads only this node's own outbox.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class StatusCommandCooperativeTakeOwnAskTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 9, 19, 12, 0, 0, TimeSpan.Zero);
    private const string RepositoryPath = "/does/not/matter/on/a/fake/ledger";

    private readonly PostgresFixture _postgres;
    private readonly ScopedTestHome _scopedHome = new();

    public StatusCommandCooperativeTakeOwnAskTests(PostgresFixture postgres) => _postgres = postgres;

    public async Task InitializeAsync() => await _postgres.Store.Advanced.Clean.CompletelyRemoveAllAsync();

    public Task DisposeAsync()
    {
        _scopedHome.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task An_unreplicated_own_ask_still_shows_up_in_the_pane()
    {
        (Guid taskId, Guid myNodeId, Guid holderNodeId) = await SeedTaskHeldByAnotherNodeAsync();

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        ClaimEnvelopeCodec.ClaimRequestRecord request = new(
            taskId, myNodeId, DomainId.New(), "my-fingerprint", "Picking this back up.", null);
        await MessageOutbox.QueueAsync(
            session, myNodeId, DomainId.New(), "my-fingerprint", MessageAudience.Node(holderNodeId),
            taskId.ToString(), MessageKind.ClaimRequest, ClaimEnvelopeCodec.Encode(request), Now, CancellationToken.None);

        string output;
        await using (IQuerySession querySession = _postgres.Store.QuerySession())
        {
            output = await ScopedAnsiConsoleCapture.CaptureAsync(
                () => StatusCommand.WriteCooperativeTakeAsync(querySession, Now, CancellationToken.None));
        }

        output.Should().Contain("Take requested").And.Contain("Picking this back up.");
    }

    [Fact]
    public async Task A_grant_already_replicated_on_the_domain_stream_suppresses_the_fallback_even_without_a_reply_message()
    {
        // Regression guard (self-review, this branch): the fallback's own first draft skipped only
        // when TaskListItem.PendingTakeRequestedByNodeId was still set — but a grant clears that
        // same field the moment it replicates, which reads identically to "never asked". Without
        // also checking the domain stream's own LastGrantedAt/LastTakeRefusedAt, a request already
        // granted here would still print as waiting for as long as the separate ClaimGranted reply
        // message happened to lag behind the domain-stream replication that answered it.
        (Guid taskId, Guid myNodeId, Guid holderNodeId) = await SeedTaskHeldByAnotherNodeAsync();

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        Guid requesterOwnerId = DomainId.New();
        ClaimEnvelopeCodec.ClaimRequestRecord request = new(
            taskId, myNodeId, requesterOwnerId, "my-fingerprint", "Picking this back up.", null);
        await MessageOutbox.QueueAsync(
            session, myNodeId, DomainId.New(), "my-fingerprint", MessageAudience.Node(holderNodeId),
            taskId.ToString(), MessageKind.ClaimRequest, ClaimEnvelopeCodec.Encode(request), Now, CancellationToken.None);

        // The domain-stream side of the answer replicated onto this node (a TaskHolderReleased
        // recording the grant) with no ClaimGranted reply message ever separately arriving.
        StreamState fence = (await session.Events.FetchStreamStateAsync(taskId, CancellationToken.None))!;
        TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(
            taskId, version: fence.Version, token: CancellationToken.None))!;
        TaskHolderReleased granted = TaskDecider.GrantTake(task, myNodeId, requesterOwnerId, Now.AddMinutes(1));
        session.Events.Append(taskId, expectedVersion: fence.Version + 1, granted);
        await session.SaveChangesAsync(CancellationToken.None);

        string output;
        await using (IQuerySession querySession = _postgres.Store.QuerySession())
        {
            output = await ScopedAnsiConsoleCapture.CaptureAsync(
                () => StatusCommand.WriteCooperativeTakeAsync(querySession, Now.AddMinutes(2), CancellationToken.None));
        }

        output.Should().BeEmpty(
            "the grant already replicated onto this task's own domain stream, even though the ClaimGranted "
            + "reply message never separately arrived");
    }

    [Fact]
    public async Task The_node_a_parked_now_speed_review_is_placed_on_is_offered_grant_and_refuse()
    {
        (Guid taskId, BootstrapContext context) = await SeedParkedNowSpeedReviewAsync(placedOn: null);
        Guid requesterNodeId = DomainId.New();
        await RequestTakeAsync(taskId, requesterNodeId, context.OwnerId, currentRunNodeId: context.NodeId);

        string output = await CaptureStatusAsync();

        string id = TaskListCommand.ShortId(taskId);
        output.Should().Contain($"node {DomainId.Short(requesterNodeId)} asks")
            .And.Contain($"h9k task grant {id}").And.Contain($"h9k task refuse {id}");
    }

    [Fact]
    public async Task A_requester_whose_ask_replicated_waits_on_the_node_the_now_speed_review_is_placed_on()
    {
        Guid placedOn = DomainId.New();
        (Guid taskId, BootstrapContext context) = await SeedParkedNowSpeedReviewAsync(placedOn);
        await RequestTakeAsync(taskId, context.NodeId, context.OwnerId, currentRunNodeId: placedOn);

        string output = await CaptureStatusAsync();

        output.Should().Contain($"waiting on node {DomainId.Short(placedOn)}")
            .And.NotContain(DomainId.Short(Guid.Empty)).And.NotContain("h9k task grant");
    }

    [Fact]
    public async Task A_requester_reading_its_own_outbox_waits_on_the_node_the_now_speed_review_is_placed_on()
    {
        Guid placedOn = DomainId.New();
        (Guid taskId, BootstrapContext context) = await SeedParkedNowSpeedReviewAsync(placedOn);
        await using (IDocumentSession session = _postgres.Store.LightweightSession())
        {
            ClaimEnvelopeCodec.ClaimRequestRecord request = new(
                taskId, context.NodeId, context.OwnerId, "my-fingerprint", "Room on this node.", null);
            await MessageOutbox.QueueAsync(
                session, context.NodeId, context.OwnerId, "my-fingerprint", MessageAudience.Node(placedOn),
                taskId.ToString(), MessageKind.ClaimRequest, ClaimEnvelopeCodec.Encode(request), Now, CancellationToken.None);
        }

        string output = await CaptureStatusAsync();

        output.Should().Contain($"waiting on node {DomainId.Short(placedOn)}")
            .And.Contain("Room on this node.").And.NotContain(DomainId.Short(Guid.Empty));
    }

    [Fact]
    public async Task A_third_node_shows_nothing_for_a_take_request_on_a_now_speed_review()
    {
        Guid placedOn = DomainId.New();
        (Guid taskId, BootstrapContext context) = await SeedParkedNowSpeedReviewAsync(placedOn);
        await RequestTakeAsync(taskId, DomainId.New(), context.OwnerId, currentRunNodeId: placedOn);

        string output = await CaptureStatusAsync();

        output.Should().BeEmpty("this node neither answers the request nor asked for the review");
    }

    [Fact]
    public async Task A_dispatch_claimed_task_is_still_answered_by_its_holder_and_waited_on_by_its_requester()
    {
        (Guid taskId, Guid myNodeId, Guid holderNodeId) = await SeedTaskHeldByAnotherNodeAsync();
        await RequestTakeAsync(taskId, myNodeId, DomainId.New(), currentRunNodeId: null);

        string output = await CaptureStatusAsync();

        output.Should().Contain($"waiting on node {DomainId.Short(holderNodeId)}").And.NotContain("h9k task grant");
    }

    private async Task<(Guid TaskId, Guid MyNodeId, Guid HolderNodeId)> SeedTaskHeldByAnotherNodeAsync()
    {
        await using IDocumentSession bootstrapSession = _postgres.Store.LightweightSession();
        BootstrapContext context = await NodeBootstrap.EnsureAsync(bootstrapSession, CancellationToken.None);
        await bootstrapSession.SaveChangesAsync(CancellationToken.None);

        Guid projectId = DomainId.New();
        ProjectDetails project = new()
        {
            Id = projectId, Name = $"take-{projectId:N}"[..12], RepositoryPath = RepositoryPath, BaseBranch = "main",
            BranchNameTemplate = BranchNameTemplate.Default,
        };
        await using IDocumentSession projectSession = _postgres.Store.LightweightSession();
        projectSession.Store(project);
        await projectSession.SaveChangesAsync(CancellationToken.None);

        Guid taskId = DomainId.New();
        Guid holderNodeId = DomainId.New();
        await using IDocumentSession taskSession = _postgres.Store.LightweightSession();
        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(taskId, projectId, "Close me out", ["done"], TaskType.Chore, null, null, null, Now, context.OwnerId),
            context.OwnerId, Now);
        var claimed = TaskDecider.Claim(task, holderNodeId, context.OwnerId, DomainId.New(), Now.AddHours(-2));
        taskSession.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, claimed]);
        await taskSession.SaveChangesAsync(CancellationToken.None);

        return (taskId, context.NodeId, holderNodeId);
    }

    /// <summary>
    /// A review claimed at the now speed under the sentinel and placed on <paramref name="placedOn"/>
    /// (this node when null), whose run on that node has parked its findings report.
    /// </summary>
    private async Task<(Guid TaskId, BootstrapContext Context)> SeedParkedNowSpeedReviewAsync(Guid? placedOn)
    {
        await using IDocumentSession bootstrapSession = _postgres.Store.LightweightSession();
        BootstrapContext context = await NodeBootstrap.EnsureAsync(bootstrapSession, CancellationToken.None);
        await bootstrapSession.SaveChangesAsync(CancellationToken.None);
        Guid placedNodeId = placedOn ?? context.NodeId;

        Guid projectId = DomainId.New();
        Guid taskId = DomainId.New();
        Guid runId = DomainId.New();
        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(
                taskId, projectId, "Review acme/web#42", ["done"], TaskType.PrReview, null, null,
                new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#42"), Now, context.OwnerId),
            context.OwnerId, Now);
        TaskPlacementChanged placement = TaskDecider.SetPlacement(task, placedNodeId, Now, context.OwnerId);
        task.Apply(placement);
        TaskClaimed claimed = TaskDecider.ClaimDeliberately(
            task, context.OwnerId, runId, Now.AddHours(-1), dependencyOverrideAcknowledged: false);

        await using IDocumentSession session = _postgres.Store.LightweightSession();
        session.Store(new ProjectDetails
        {
            Id = projectId, Name = $"take-{projectId:N}"[..12], RepositoryPath = RepositoryPath, BaseBranch = "main",
            BranchNameTemplate = BranchNameTemplate.Default, TakePolicy = TakePolicy.Ask,
        });
        session.Events.StartStream<TaskAggregate>(taskId, [.. lifecycle, placement, claimed]);
        session.Store(new RunDetails
        {
            Id = runId, TaskId = taskId, NodeId = Guid.Empty, DispatchingNodeId = placedNodeId,
            State = RunState.ReviewParked, DispatchedAt = Now.AddHours(-1),
        });
        await session.SaveChangesAsync(CancellationToken.None);
        return (taskId, context);
    }

    private async Task RequestTakeAsync(Guid taskId, Guid requesterNodeId, Guid requesterOwnerId, Guid? currentRunNodeId)
    {
        await using IDocumentSession session = _postgres.Store.LightweightSession();
        StreamState fence = (await session.Events.FetchStreamStateAsync(taskId, CancellationToken.None))!;
        TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(
            taskId, version: fence.Version, token: CancellationToken.None))!;
        TaskTakeRequested requested = TaskDecider.RequestTake(
            task, requesterNodeId, requesterOwnerId, "requester-fingerprint", "Room on that node.", Now,
            currentRunNodeId: currentRunNodeId);
        session.Events.Append(taskId, expectedVersion: fence.Version + 1, requested);
        await session.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<string> CaptureStatusAsync()
    {
        await using IQuerySession querySession = _postgres.Store.QuerySession();
        return await ScopedAnsiConsoleCapture.CaptureAsync(
            () => StatusCommand.WriteCooperativeTakeAsync(querySession, Now, CancellationToken.None));
    }
}
