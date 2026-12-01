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
/// addressed to, and the placement a grant within one owner records beside its release.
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

        TaskDecider.TakeRequestAddressee(task).Should().Be(holder);
    }

    [Fact]
    public void A_now_speed_review_with_no_holder_is_addressed_to_the_node_it_is_placed_on()
    {
        Guid placed = DomainId.New();
        TaskAggregate task = NowSpeedReview(placed);

        task.HolderNodeId.Should().BeNull("a now-speed claim carries the sentinel and never writes a holder");
        TaskDecider.TakeRequestAddressee(task).Should().Be(placed);
    }

    [Fact]
    public void A_sentinel_claim_that_is_not_a_review_or_is_unplaced_has_no_one_to_ask()
    {
        TaskAggregate chore = Queued(TaskType.Chore);
        chore.Apply(TaskDecider.SetPlacement(chore, DomainId.New(), Now, chore.AssignedOwnerId!.Value));
        chore.Apply(TaskDecider.ClaimDeliberately(chore, chore.AssignedOwnerId.Value, DomainId.New(), Now, false));
        TaskDecider.TakeRequestAddressee(chore).Should().BeNull("only a review's now-speed claim is answered by its placed node");

        TaskAggregate unplacedReview = Queued(TaskType.PrReview);
        unplacedReview.Apply(TaskDecider.ClaimDeliberately(
            unplacedReview, unplacedReview.AssignedOwnerId!.Value, DomainId.New(), Now, false));
        TaskDecider.TakeRequestAddressee(unplacedReview).Should().BeNull();
    }

    [Fact]
    public void A_queued_task_placed_on_a_sibling_has_no_one_to_ask()
    {
        TaskAggregate task = Queued(TaskType.Chore);
        task.Apply(TaskDecider.SetPlacement(task, DomainId.New(), Now, task.AssignedOwnerId!.Value));

        TaskDecider.TakeRequestAddressee(task).Should().BeNull("nothing holds it, so the take moves it instead of asking");
        Action request = () => TaskDecider.RequestTake(task, DomainId.New(), DomainId.New(), OwnerRoot, "why", Now);
        request.Should().Throw<DomainConflictException>();
    }

    [Fact]
    public void A_take_request_for_a_now_speed_review_is_recorded_and_one_from_the_placed_node_itself_is_refused()
    {
        Guid placed = DomainId.New();
        Guid requester = DomainId.New();
        TaskAggregate task = NowSpeedReview(placed);

        TaskTakeRequested requested = TaskDecider.RequestTake(task, requester, DomainId.New(), OwnerRoot, "  room here  ", Now);
        requested.RequesterNodeId.Should().Be(requester);
        requested.Reason.Should().Be("room here");

        Action self = () => TaskDecider.RequestTake(task, placed, DomainId.New(), OwnerRoot, "why", Now);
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
