using FluentAssertions;
using Hall9k.Connectors.Trust;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using Marten;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// A holder release that reaches a node after another node has claimed the task leaves the new
/// holder in place (origin incident, 2026-10-12: Windows' release replicated after the Mac's
/// claim and wiped the Mac's holder, so two tasks closed out with the ledger record still naming
/// the Mac). Two real stores exchange events through the replication seam, nothing else.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class LateHolderReleaseReplicationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    private Task<ReplicatedFleet> StartFleetAsync(CancellationToken cancellationToken) =>
        ReplicatedFleet.StartAsync(postgres, "late_holder_release_node_b", cleanPrimary: true, cancellationToken);

    [Fact]
    public async Task A_release_replicated_after_another_nodes_claim_leaves_the_new_holder_in_place()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        await using ReplicatedFleet fleet = await StartFleetAsync(cts.Token);
        Guid taskId = DomainId.New();
        await fleet.SeedReviewAsync(fleet.A, taskId, Now, cts.Token, autoCreated: false);
        await fleet.ExchangeAsync(fleet.A, fleet.B, cts.Token);

        // A claims and requeues, as a failure leaves it, without giving the holder back yet.
        await fleet.ClaimAsync(fleet.A, taskId, cts.Token);
        await AppendAsync(fleet.A, taskId, task => TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now), cts.Token);
        await fleet.ExchangeAsync(fleet.A, fleet.B, cts.Token);
        (await TaskOnAsync(fleet.B, taskId, cts.Token)).HolderNodeId.Should().Be(fleet.A.Node.NodeId);

        // B claims the queued task, then A's release finally arrives.
        await fleet.ClaimAsync(fleet.B, taskId, cts.Token);
        await AppendAsync(fleet.A, taskId, task => TaskDecider.ReleaseHolder(task, Now), cts.Token);
        await fleet.ExchangeAsync(fleet.A, fleet.B, cts.Token);

        TaskAggregate onB = await TaskOnAsync(fleet.B, taskId, cts.Token);
        onB.HolderNodeId.Should().Be(fleet.B.Node.NodeId, "A's release was written for A's own holder, not B's");
        onB.State.Should().Be(TaskState.Claimed);
    }

    [Fact]
    public async Task A_release_from_the_current_holder_still_clears_it_on_a_peer()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        await using ReplicatedFleet fleet = await StartFleetAsync(cts.Token);
        Guid taskId = DomainId.New();
        await fleet.SeedReviewAsync(fleet.A, taskId, Now, cts.Token, autoCreated: false);
        await fleet.ExchangeAsync(fleet.A, fleet.B, cts.Token);

        await fleet.ClaimAsync(fleet.A, taskId, cts.Token);
        await AppendAsync(fleet.A, taskId, task => TaskDecider.Requeue(task, RequeueReason.LeaseExpired, Now), cts.Token);
        await AppendAsync(fleet.A, taskId, task => TaskDecider.ReleaseHolder(task, Now), cts.Token);
        await fleet.ExchangeAsync(fleet.A, fleet.B, cts.Token);

        (await TaskOnAsync(fleet.B, taskId, cts.Token)).HolderNodeId.Should().BeNull(
            "the node that held the task gave it back, which is the ordinary release");
    }

    [Fact]
    public async Task A_member_owners_grant_of_a_now_speed_review_to_its_own_other_node_lands_on_that_node()
    {
        // A now-speed review carries the sentinel claim and no ledger holder, so the release a grant
        // writes has no holder root to match. Judged by the holder rule alone, a Member-role owner's
        // grant was held on the asking node, which went on reading the review as claimed elsewhere.
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        await using ReplicatedFleet fleet = await ReplicatedFleet.StartAsync(
            postgres, "late_holder_release_node_b", cleanPrimary: true, cts.Token, MembershipRole.Member);
        Guid taskId = DomainId.New();
        await SeedNowSpeedReviewAsync(fleet.A, fleet.ProjectId, taskId, cts.Token);
        await fleet.ExchangeAsync(fleet.A, fleet.B, cts.Token);
        (await TaskOnAsync(fleet.B, taskId, cts.Token)).State.Should().Be(TaskState.Claimed);

        Guid askerOwnerId = fleet.B.Node.OwnerId;
        Guid askerNodeId = fleet.B.Node.NodeId;
        await AppendAsync(
            fleet.A, taskId,
            task => TaskDecider.RequestTake(
                task, askerNodeId, askerOwnerId, ReplicatedFleet.OwnerRoot, "Room on this node.", Now,
                currentRunNodeId: fleet.A.Node.NodeId),
            cts.Token);
        await AppendAsync(fleet.A, taskId, task => TaskDecider.GrantTake(task, askerNodeId, askerOwnerId, Now), cts.Token);
        await fleet.ExchangeAsync(fleet.A, fleet.B, cts.Token);

        TaskAggregate onB = await TaskOnAsync(fleet.B, taskId, cts.Token);
        onB.State.Should().Be(TaskState.Queued, "the grant released the review for this node");
        onB.PlacedOnNodeId.Should().Be(askerNodeId);
    }

    /// <summary>A review the minting node launched at the now speed: assigned to the owner's root, placed there, sentinel-claimed.</summary>
    private static async Task SeedNowSpeedReviewAsync(
        ReplicatedPeer peer, Guid projectId, Guid taskId, CancellationToken cancellationToken)
    {
        Guid ownerId = peer.Node.OwnerId;
        TaskAggregate task = new();
        TaskAdded added = TaskDecider.Add(
            taskId, projectId, "Review pull request acme/widgets#42", ["every finding is directed"],
            TaskType.PrReview, null, null, new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/widgets#42"),
            Now, ownerId);
        task.Apply(added);
        TaskPublished published = TaskDecider.Publish(task, TaskDependencyGraph.Empty, Now, ownerId);
        task.Apply(published);
        TaskAssigned assigned = TaskDecider.Assign(
            task, ownerId, dependencies: [], Now, ownerId, ReplicatedFleet.OwnerRoot,
            placedOnNodeId: Optional<Guid?>.Of(peer.Node.NodeId));
        task.Apply(assigned);
        TaskClaimed claimed = TaskDecider.ClaimInteractively(
            task, ownerId, DomainId.New(), Now, ownerRootFingerprint: ReplicatedFleet.OwnerRoot);

        await using IDocumentSession session = peer.Store.LightweightSession();
        session.Events.StartStream<TaskAggregate>(taskId, added, published, assigned, claimed);
        await session.SaveChangesAsync(cancellationToken);
    }

    private static async Task AppendAsync(
        ReplicatedPeer peer, Guid taskId, Func<TaskAggregate, object> decide, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = peer.Store.LightweightSession();
        TaskAggregate task = (await session.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cancellationToken))!;
        session.Events.Append(taskId, decide(task));
        await session.SaveChangesAsync(cancellationToken);
    }

    private static async Task<TaskAggregate> TaskOnAsync(ReplicatedPeer peer, Guid taskId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = peer.Store.QuerySession();
        return (await query.Events.AggregateStreamAsync<TaskAggregate>(taskId, token: cancellationToken))!;
    }
}
