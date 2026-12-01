using FluentAssertions;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using Xunit;

namespace Hall9k.Tests.Domain;

/// <summary>
/// The decider half of a take between two nodes of one owner: which node a take request is
/// addressed to, the placement a grant within one owner records beside its release, and the
/// placement a node hands over for a queued task it is placed on that no node holds.
/// </summary>
public sealed class FleetTakeDeciderTests
{
    private const string OwnerRoot = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string OtherRoot = "2222222222222222222222222222222222222222222222222222222222222222";
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_held_task_is_addressed_to_its_holder()
    {
        Guid holder = DomainId.New();
        TaskAggregate task = Queued(TaskType.Chore);
        task.Apply(TaskDecider.Claim(task, holder, task.AssignedOwnerId!.Value, DomainId.New(), Now));

        TaskDecider.TakeRequestAddressee(task, DomainId.New()).Should().Be(holder);
    }

    [Fact]
    public void A_now_speed_review_with_no_holder_is_addressed_to_the_node_its_run_is_on_not_where_it_is_placed()
    {
        Guid placed = DomainId.New();
        Guid runNode = DomainId.New();
        TaskAggregate task = NowSpeedReview(placed);

        task.HolderNodeId.Should().BeNull("a now-speed claim carries the sentinel and never writes a holder");
        TaskDecider.TakeRequestAddressee(task, runNode).Should().Be(
            runNode, "h9k pr review can claim a review placed on one node from a sibling without moving it");
        TaskDecider.TakeRequestAddressee(task, null).Should().BeNull(
            "a run this node cannot place yet leaves no one to ask, rather than a guess");
    }

    [Fact]
    public void A_sentinel_claim_that_is_not_a_review_has_no_one_to_ask()
    {
        TaskAggregate chore = Queued(TaskType.Chore);
        chore.Apply(TaskDecider.SetPlacement(chore, DomainId.New(), Now, chore.AssignedOwnerId!.Value));
        chore.Apply(TaskDecider.ClaimDeliberately(chore, chore.AssignedOwnerId.Value, DomainId.New(), Now, false));

        TaskDecider.IsUnheldSentinelReviewClaim(chore).Should().BeFalse();
        TaskDecider.TakeRequestAddressee(chore, DomainId.New()).Should().BeNull(
            "only a review's now-speed claim is answered by the node its run is on");
    }

    [Fact]
    public void A_queued_task_placed_on_a_sibling_has_no_one_to_ask()
    {
        TaskAggregate task = Queued(TaskType.Chore);
        task.Apply(TaskDecider.SetPlacement(task, DomainId.New(), Now, task.AssignedOwnerId!.Value));

        TaskDecider.TakeRequestAddressee(task, null).Should().BeNull(
            "nothing holds it, so no take request is recorded: the take moves it, or the placed node hands it over");
        Action request = () => TaskDecider.RequestTake(task, DomainId.New(), DomainId.New(), OwnerRoot, "why", Now);
        request.Should().Throw<DomainConflictException>();
    }

    [Fact]
    public void The_placed_node_hands_a_queued_unheld_task_to_a_sibling_of_its_own_owner_and_to_no_one_else()
    {
        Guid placed = DomainId.New();
        Guid sibling = DomainId.New();
        Guid siblingOwner = DomainId.New();
        TaskAggregate task = Queued(TaskType.PrReview);
        task.Apply(TaskDecider.SetPlacement(task, placed, Now, task.AssignedOwnerId!.Value));

        TaskDecider.IsUnheldQueuedPlacement(task, placed).Should().BeTrue();
        TaskDecider.IsUnheldQueuedPlacement(task, sibling).Should().BeFalse("only the placed node can hand it over");
        Action fromOtherOwner = () => TaskDecider.HandOverQueuedPlacement(
            task, placed, OwnerRoot, sibling, siblingOwner, OtherRoot, Now);
        fromOtherOwner.Should().Throw<DomainConflictException>().WithMessage("*another owner*");
        Action fromItself = () => TaskDecider.HandOverQueuedPlacement(
            task, placed, OwnerRoot, placed, siblingOwner, OwnerRoot, Now);
        fromItself.Should().Throw<DomainConflictException>();

        TaskPlacementChanged handedOver = TaskDecider.HandOverQueuedPlacement(
            task, placed, OwnerRoot, sibling, siblingOwner, OwnerRoot, Now);
        task.Apply(handedOver);

        task.PlacedOnNodeId.Should().Be(sibling);
        task.State.Should().Be(TaskState.Queued);
        Action again = () => TaskDecider.HandOverQueuedPlacement(
            task, placed, OwnerRoot, sibling, siblingOwner, OwnerRoot, Now);
        again.Should().Throw<DomainConflictException>("the placement is no longer this node's to hand over");
    }

    [Fact]
    public void A_take_request_for_a_now_speed_review_is_recorded_and_one_from_its_run_node_itself_is_refused()
    {
        Guid runNode = DomainId.New();
        Guid requester = DomainId.New();
        TaskAggregate task = NowSpeedReview(runNode);

        TaskTakeRequested requested = TaskDecider.RequestTake(
            task, requester, DomainId.New(), OwnerRoot, "  room here  ", Now, currentRunNodeId: runNode);
        requested.RequesterNodeId.Should().Be(requester);
        requested.Reason.Should().Be("room here");

        Action self = () => TaskDecider.RequestTake(
            task, runNode, DomainId.New(), OwnerRoot, "why", Now, currentRunNodeId: runNode);
        self.Should().Throw<DomainConflictException>().WithMessage("*already held by this node*");
    }

    [Fact]
    public void A_grant_within_one_owner_places_an_unplaced_task_on_the_grantee()
    {
        Guid holder = DomainId.New();
        Guid grantee = DomainId.New();
        Guid granteeOwner = DomainId.New();
        TaskAggregate task = HeldWithRequest(holder, grantee, granteeOwner, OwnerRoot);

        TaskHolderReleased granted = TaskDecider.GrantTake(task, grantee, granteeOwner, Now);
        TaskPlacementChanged? placed = TaskDecider.PlaceGrantWithinOwner(task, granted, OwnerRoot);

        placed.Should().NotBeNull();
        placed!.PlacedOnNodeId.Should().Be(grantee);
        task.Apply(granted);
        task.Apply(placed);
        task.PlacedOnNodeId.Should().Be(grantee);
        Action reclaim = () => TaskDecider.Claim(task, holder, granteeOwner, DomainId.New(), Now, OwnerRoot);
        reclaim.Should().Throw<DomainConflictException>("the granting node never claims a granted task back");
    }

    [Fact]
    public void A_grant_to_another_owner_or_of_an_already_placed_task_records_no_placement_of_its_own()
    {
        Guid holder = DomainId.New();
        Guid grantee = DomainId.New();
        Guid granteeOwner = DomainId.New();

        TaskAggregate crossOwner = HeldWithRequest(holder, grantee, granteeOwner, OtherRoot);
        TaskHolderReleased crossGrant = TaskDecider.GrantTake(crossOwner, grantee, granteeOwner, Now);
        TaskDecider.PlaceGrantWithinOwner(crossOwner, crossGrant, OwnerRoot).Should().BeNull(
            "a never-placed task granted to another owner stays unplaced, as before");
        crossOwner.Apply(crossGrant);
        crossOwner.PlacedOnNodeId.Should().BeNull();

        TaskAggregate placed = HeldWithRequest(holder, grantee, granteeOwner, OwnerRoot);
        placed.Apply(TaskDecider.SetPlacement(placed, holder, Now, granteeOwner));
        TaskHolderReleased placedGrant = TaskDecider.GrantTake(placed, grantee, granteeOwner, Now);
        TaskDecider.PlaceGrantWithinOwner(placed, placedGrant, OwnerRoot).Should().BeNull(
            "the release already retargets an existing placement");
        placed.Apply(placedGrant);
        placed.PlacedOnNodeId.Should().Be(grantee);
    }

    private static TaskAggregate Queued(TaskType type)
    {
        Guid owner = DomainId.New();
        ExternalReference? reference = type == TaskType.PrReview
            ? new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#42")
            : null;
        (TaskAggregate task, _) = TaskSeed.Start(
            TaskDecider.Add(DomainId.New(), DomainId.New(), "Review it", ["done"], type, null, null, reference, Now, owner),
            owner, Now);
        return task;
    }

    private static TaskAggregate NowSpeedReview(Guid placedOnNodeId)
    {
        TaskAggregate task = Queued(TaskType.PrReview);
        task.Apply(TaskDecider.SetPlacement(task, placedOnNodeId, Now, task.AssignedOwnerId!.Value));
        task.Apply(TaskDecider.ClaimDeliberately(task, task.AssignedOwnerId.Value, DomainId.New(), Now, false));
        return task;
    }

    private static TaskAggregate HeldWithRequest(Guid holder, Guid requester, Guid requesterOwner, string requesterRoot)
    {
        TaskAggregate task = Queued(TaskType.PrReview);
        task.Apply(TaskDecider.Claim(task, holder, task.AssignedOwnerId!.Value, DomainId.New(), Now));
        task.Apply(TaskDecider.RequestTake(task, requester, requesterOwner, requesterRoot, "room here", Now));
        return task;
    }
}
