using FluentAssertions;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Features.Tasks.Queries;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using Microsoft.CSharp.RuntimeBinder;
using Xunit;

namespace Hall9k.Tests.Domain;

/// <summary>
/// An offer of a pr-review task to one named teammate (<see cref="TaskOffered"/>): what the decider
/// refuses, whose root it is honoured for, and every act that ends it, read the same on the
/// aggregate and on the list projection a teammate's <c>h9k status</c> reads it from.
/// </summary>
public sealed class TaskOfferTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string GiverRoot = new('1', 64);
    private static readonly string TeammateRoot = new('2', 64);
    private static readonly string ThirdRoot = new('3', 64);

    [Fact]
    public void An_offer_is_honoured_for_the_root_it_names_alone()
    {
        (TaskAggregate task, _) = HeldReview(TaskType.PrReview);
        task.Apply(Offer(task, TeammateRoot));

        TaskDecider.IsOfferHonoured(task, TeammateRoot).Should().BeTrue();
        TaskDecider.IsOfferHonoured(task, ThirdRoot).Should().BeFalse();
        TaskDecider.IsOfferHonoured(task, null).Should().BeFalse();
    }

    [Fact]
    public void The_decider_refuses_an_offer_of_a_task_that_is_not_a_review_or_to_the_offering_member()
    {
        (TaskAggregate chore, _) = HeldReview(TaskType.Chore);
        (TaskAggregate review, _) = HeldReview(TaskType.PrReview);

        Action notAReview = () => Offer(chore, TeammateRoot);
        Action toSelf = () => Offer(review, GiverRoot);
        Action noNode = () => TaskDecider.Offer(review, TeammateRoot, DomainId.New(), GiverRoot, null, "why", Now);

        notAReview.Should().Throw<DomainException>();
        toSelf.Should().Throw<DomainException>();
        noNode.Should().Throw<DomainException>();
    }

    [Fact]
    public void A_grant_to_the_teammate_ends_the_offer_and_records_who_handed_the_review_over()
    {
        ReviewStream stream = OfferedReview();
        Guid teammateNode = DomainId.New();

        stream.Apply(new TaskHolderReleased(stream.Task.Id, Now, teammateNode, DomainId.New(), TeammateRoot));

        stream.Task.HasOpenOffer.Should().BeFalse();
        stream.List.HasOpenOffer.Should().BeFalse();
        stream.List.OfferedToOwnerFingerprint.Should().BeNull();
        stream.List.HandedFromOwnerFingerprints.Should().Equal(GiverRoot);
        stream.Task.AssigneeOwnerFingerprint.Should().Be(TeammateRoot);
    }

    [Fact]
    public void A_forced_takeover_ends_the_offer()
    {
        ReviewStream stream = OfferedReview();

        stream.Apply(new TaskHolderTakenOver(
            stream.Task.Id, stream.Task.HolderNodeId, DomainId.New(), DomainId.New(), ThirdRoot, "Taking it.",
            DomainId.New(), Now));

        stream.Task.HasOpenOffer.Should().BeFalse();
        stream.List.HasOpenOffer.Should().BeFalse();
    }

    [Fact]
    public void Abandoning_the_review_ends_the_offer()
    {
        ReviewStream stream = OfferedReview();

        stream.Apply(new TaskAbandoned(stream.Task.Id, "Not needed.", Now, DomainId.New()));

        stream.Task.HasOpenOffer.Should().BeFalse();
        stream.List.HasOpenOffer.Should().BeFalse();
    }

    [Fact]
    public void A_later_offer_replaces_the_earlier_one()
    {
        ReviewStream stream = OfferedReview();

        stream.Apply(Offer(stream.Task, ThirdRoot, "Casey has the context."));

        stream.Task.OfferedToOwnerFingerprint.Should().Be(ThirdRoot);
        stream.List.OfferedToOwnerFingerprint.Should().Be(ThirdRoot);
        stream.List.OfferReason.Should().Be("Casey has the context.");
    }

    [Fact]
    public void Taking_the_review_out_of_the_queue_ends_the_offer_unless_it_keeps_its_assignee()
    {
        ReviewStream released = OfferedReview(held: false);
        ReviewStream kept = OfferedReview(held: false);

        released.Apply(new TaskUnassigned(released.Task.Id, "Not now.", Now, DomainId.New()));
        kept.Apply(new TaskUnassigned(kept.Task.Id, "Not now.", Now, DomainId.New(), KeepsAssignee: true));

        released.Task.HasOpenOffer.Should().BeFalse();
        released.List.HasOpenOffer.Should().BeFalse();
        kept.Task.HasOpenOffer.Should().BeTrue("the review is still the offering member's");
        kept.List.HasOpenOffer.Should().BeTrue();
    }

    private static TaskOffered Offer(TaskAggregate task, string toRoot, string reason = "Jordan knows this code.") =>
        TaskDecider.Offer(task, toRoot, DomainId.New(), GiverRoot, task.HolderNodeId ?? DomainId.New(), reason, Now);

    private static ReviewStream OfferedReview(bool held = true)
    {
        (_, object[] events) = HeldReview(TaskType.PrReview, held);
        ReviewStream stream = new();
        foreach (object @event in events)
        {
            stream.Apply(@event);
        }

        stream.Apply(Offer(stream.Task, TeammateRoot));
        stream.Task.HasOpenOffer.Should().BeTrue();
        stream.List.HasOpenOffer.Should().BeTrue();
        return stream;
    }

    private static (TaskAggregate Task, object[] Events) HeldReview(TaskType type, bool held = true)
    {
        Guid taskId = DomainId.New();
        Guid ownerId = DomainId.New();
        ExternalReference? reference = type == TaskType.PrReview
            ? new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#7")
            : null;
        TaskAggregate task = new();
        TaskAdded added = TaskDecider.Add(
            taskId, DomainId.New(), "Review acme/web#7", ["done"], type, null, null, reference, Now, ownerId);
        task.Apply(added);
        TaskPublished published = TaskDecider.Publish(task, TaskDependencyGraph.Empty, Now, ownerId);
        task.Apply(published);
        TaskAssigned assigned = TaskDecider.Assign(task, ownerId, [], Now, ownerId, GiverRoot);
        task.Apply(assigned);
        if (!held)
        {
            return (task, [added, published, assigned]);
        }

        TaskClaimed claimed = TaskDecider.Claim(task, DomainId.New(), ownerId, DomainId.New(), Now, GiverRoot);
        task.Apply(claimed);
        return (task, [added, published, assigned, claimed]);
    }

    /// <summary>One task's stream, applied to the aggregate and the list projection side by side.</summary>
    private sealed class ReviewStream
    {
        private readonly TaskListItemProjection _projection = new();

        public TaskAggregate Task { get; } = new();

        public TaskListItem List { get; private set; } = new();

        public void Apply(object @event)
        {
            Task.Apply((dynamic)@event);
            if (@event is TaskAdded added)
            {
                List = _projection.Create(new FakeEvent<TaskAdded>(added));
                return;
            }

            Type fake = typeof(FakeEvent<>).MakeGenericType(@event.GetType());
            dynamic wrapped = Activator.CreateInstance(fake, @event)!;
            try
            {
                ((dynamic)_projection).Apply(wrapped, List);
            }
            catch (RuntimeBinderException)
            {
                // An event the list projection does not read changes nothing on it.
            }
        }
    }
}
