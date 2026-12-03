using FluentAssertions;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Infrastructure.Ids;
using Xunit;

namespace Hall9k.Tests.Domain;

/// <summary>
/// What a dependent is told when its blocker's pull request closed without merging. A bare h9k pr resolve would only
/// push to that closed pull request, so the dependent is told to reopen it first, and abandoning the blocker clears its
/// own row without releasing the dependent. The neighbouring Done shapes that never recorded the closure are pinned
/// verbatim, as they read before this change, so the exception cannot leak into a shape it was never meant for; the
/// other dead shapes are pinned by <see cref="TaskDependencyClosureTests"/>.
/// </summary>
public sealed class ClosedUnmergedBlockerDeathTests
{
    private const string PullRequest = "https://github.com/x/y/pull/7";
    private const string Objective = "Rotate the payment gateway credentials";
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("Chore")]
    [InlineData("Feature")]
    public void A_blocker_whose_pull_request_closed_unmerged_names_reopening_it_before_pr_resolve(string type)
    {
        TaskDependency blocker = ClosedUnmerged(Guid.Empty, TaskType.Parse(type));

        blocker.IsDead.Should().BeTrue();
        blocker.DescribeDeath().Should().Be(
            $"Dependency {blocker.Describe()} reads Done, but its pull request closed without merging, so the merge "
            + "observation true closeout waits on will never arrive. If it should still land, reopen that pull request "
            + $"first and then run h9k pr resolve {ShortId(blocker)}: the follow-up run rejoins the closeout monitor's "
            + $"watch set, and its merge is observed. h9k task abandon {ShortId(blocker)} clears its own row but does "
            + "not release this task, because an abandoned blocker still holds its dependents. Otherwise revise this "
            + "task's dependencies");
    }

    /// <summary>
    /// The decider refuses to reopen a pr-review task, whose pull request is the one it reviewed, so its dependent is
    /// offered only its own dependencies.
    /// </summary>
    [Fact]
    public void A_pr_review_blocker_whose_pull_request_closed_unmerged_points_the_dependent_at_its_own_dependencies()
    {
        TaskDependency blocker = ClosedUnmerged(Guid.Empty, TaskType.PrReview);

        blocker.IsDead.Should().BeTrue();
        string death = blocker.DescribeDeath();

        death.Should().Be(
            $"Dependency {blocker.Describe()} reads Done, but its pull request closed without merging, so the merge "
            + $"observation true closeout waits on will never arrive. h9k task abandon {ShortId(blocker)} clears its own "
            + "row but does not release this task, because an abandoned blocker still holds its dependents, so the "
            + "only lever is on this side: revise this task's dependencies");
        death.Should().NotContain("h9k pr resolve", "the decider refuses to reopen a pull-request review");
    }

    [Fact]
    public void The_recorded_reason_for_a_closed_unmerged_blocker_names_its_levers()
    {
        TaskDependency blocker = ClosedUnmerged(DomainId.New(), TaskType.Chore);
        TaskAggregate dependent = DependentIn(DomainId.New());

        string reason = TaskDependencyResolver.DeathReason(dependent, blocker);

        reason.Should().StartWith($"Dependency {ShortId(blocker)} (Done) reads Done, but its pull request closed without merging")
            .And.Contain($"reopen that pull request first and then run h9k pr resolve {ShortId(blocker)}")
            .And.Contain("revise this task's dependencies")
            .And.NotContain(Objective);
    }

    [Fact]
    public void An_abandoned_blocker_whose_pull_request_had_closed_reads_as_abandoned_as_before()
    {
        TaskDependency blocker = ClosedUnmerged(Guid.Empty, TaskType.Chore) with { State = TaskState.Abandoned };

        blocker.DescribeDeath().Should().Be(
            $"Dependency {blocker.Describe()} was abandoned and will never close out on its own; abandoned is a dead "
            + "end by design, so revise this task's dependencies");
    }

    [Theory]
    [InlineData("Failed", null)]
    [InlineData("Killed", null)]
    [InlineData("Superseded", null)]
    [InlineData("Failed", "Verification failed")]
    public void A_done_blocker_whose_run_ended_without_the_recorded_closure_reads_as_before(string run, string? failure)
    {
        TaskDependency blocker = Blocker(TaskState.Done, (RunState)run, PullRequest, runFailureReason: failure);

        blocker.IsDead.Should().BeTrue();
        blocker.DescribeDeath().Should().Be(ResolvableDeathAsBefore(blocker.Describe(), ShortId(blocker), run));
    }

    /// <summary>
    /// A node still on the earlier version records the h9k pr resolve wording for this blocker, in the current naming
    /// form or in the older one that always quotes the objective; the two differ only for a blocker in another project.
    /// Reading either as a different observation would have the two nodes overwrite each other's record every pass.
    /// </summary>
    [Fact]
    public void A_closed_unmerged_death_recorded_in_the_earlier_wording_is_the_same_observation_in_either_naming_form()
    {
        TaskDependency blocker = ClosedUnmerged(DomainId.New(), TaskType.Chore);
        TaskAggregate dependent = DependentIn(DomainId.New());
        string withoutObjective = ResolvableDeathAsBefore($"{ShortId(blocker)} (Done)", ShortId(blocker), "Failed")
                                  + Remedy(dependent);
        string withObjective = ResolvableDeathAsBefore(blocker.Describe(), ShortId(blocker), "Failed") + Remedy(dependent);

        withoutObjective.Should().NotBe(withObjective, "the forms differ for a blocker in another project");
        TaskDependencyResolver.DeathReason(dependent, blocker).Should().NotBe(withoutObjective);
        TaskDependencyResolver.RecordsDeath(withoutObjective, dependent, blocker).Should().BeTrue();
        TaskDependencyResolver.RecordsDeath(withObjective, dependent, blocker).Should().BeTrue();
        TaskDependencyResolver.RecordsDeath(TaskDependencyResolver.DeathReason(dependent, blocker), dependent, blocker)
            .Should().BeTrue();
    }

    [Fact]
    public void A_closed_unmerged_pr_review_death_recorded_in_the_earlier_wording_is_the_same_observation()
    {
        TaskDependency blocker = ClosedUnmerged(DomainId.New(), TaskType.PrReview);
        TaskAggregate dependent = DependentIn(DomainId.New());

        TaskDependencyResolver.RecordsDeath(
                PrReviewDeathAsBefore($"{ShortId(blocker)} (Done)") + Remedy(dependent), dependent, blocker)
            .Should().BeTrue();
        TaskDependencyResolver.RecordsDeath(PrReviewDeathAsBefore(blocker.Describe()) + Remedy(dependent), dependent, blocker)
            .Should().BeTrue();
    }

    [Fact]
    public void The_earlier_closed_unmerged_wording_is_not_accepted_for_a_blocker_that_died_another_way()
    {
        TaskDependency closed = ClosedUnmerged(DomainId.New(), TaskType.Chore);
        TaskDependency abandoned = closed with { State = TaskState.Abandoned };
        TaskAggregate dependent = DependentIn(DomainId.New());
        string earlier = ResolvableDeathAsBefore(closed.Describe(), ShortId(closed), "Failed") + Remedy(dependent);

        TaskDependencyResolver.RecordsDeath(earlier, dependent, abandoned).Should().BeFalse();
    }

    private static string ResolvableDeathAsBefore(string described, string shortId, string run) =>
        $"Dependency {described} reads Done, but its run ended {run} rather than Completed, so the merge observation "
        + $"true closeout waits on will never arrive. Put it back under watch with h9k pr resolve {shortId} — the "
        + "follow-up run that dispatches rejoins the closeout monitor's watch set, and its merge is observed — or "
        + "revise this task's dependencies";

    private static string PrReviewDeathAsBefore(string described) =>
        $"Dependency {described} reads Done, but its run ended Failed rather than Completed, so the merge observation "
        + "true closeout waits on will never arrive. It is a pull-request review with no pull request of its own to "
        + "put back under watch, so the only lever is on this side: revise this task's dependencies";

    private static string Remedy(TaskAggregate dependent) =>
        $" (h9k task dequeue {dependent.Id}, then h9k task draft {dependent.Id}).";

    private static TaskDependency ClosedUnmerged(Guid projectId, TaskType type) =>
        Blocker(TaskState.Done, RunState.Failed, PullRequest, type, RunDetails.PullRequestClosedWithoutMerge, projectId, 7);

    private static TaskDependency Blocker(
        TaskState state, RunState? run, string? pullRequestUrl, TaskType? type = null, string? runFailureReason = null,
        Guid projectId = default, int? runPullRequestNumber = null) =>
        new(DomainId.New(), Objective, state, IsClosedOut: false, run, pullRequestUrl, type ?? TaskType.Chore, [],
            runPullRequestNumber, runFailureReason, projectId);

    private static TaskAggregate DependentIn(Guid projectId)
    {
        TaskAggregate task = new();
        task.Apply(new TaskAdded(
            DomainId.New(), projectId, "Ship the thing", ["it ships"], TaskType.Feature, null, null, null, Now, DomainId.New()));
        return task;
    }

    private static string ShortId(TaskDependency dependency) => dependency.Id.ToString("N")[^8..];
}
