using System.Diagnostics;
using FluentAssertions;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.Worktrees;
using Hall9k.Daemon;
using Hall9k.Daemon.Closeout;
using Hall9k.Daemon.Review;
using Hall9k.Domain.Features.Connection;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Tests.Fakes;
using Hall9k.Tests.TestSupport;
using JasperFx.Events;
using Marten;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Hall9k.Tests.Integration;

/// <summary>
/// The stacked edge's two closeout halves (task: a stacked pull-request edge exists as an explicit
/// opt-in dependency; task: a stacked child can stand on a pull request another install owns),
/// against a real store and a real repository with the provider seam faked, sharing one container.
/// The two were separate classes for sixteen and twelve tests; they already shared one owner and
/// one database within themselves, and the second half's own doc comment (below
/// <c>_parentNumbers</c>) records why: <c>NodeBootstrap.EnsureAsync</c> reuses the owner an earlier
/// test created, so every test's child is visible to every other test's sweep, and every assertion
/// here is made per child rather than on a sweep's own totals. That is the discipline that makes
/// them safe beside each other too.
/// <para>
/// A parent on this install — three things are load-bearing and each is a one-directional hazard.
/// </para>
/// <list type="bullet">
/// <item>A child whose parent merged must be retargeted BEFORE anything replays it, or the pull
/// request is left aimed at a deleted branch with nothing coming to fix it.</item>
/// <item>The replay's upstream boundary must be the parent's own head, computed from git rather
/// than remembered: too low replays the parent's commits as duplicates, too high drops the child's
/// own work.</item>
/// <item>A child still stacked must never reach the merge bar, and must never spend the child's
/// review budget on its parent's activity.</item>
/// </list>
/// <para>
/// A parent on another install — the reviewer's node never holds the parent's run, so everything
/// the child knows about its parent comes from one read of that pull request on the closeout
/// watcher's cadence. Three more, each a one-directional hazard.
/// </para>
/// <list type="bullet">
/// <item>A child whose parent has not been observed OPEN must not dispatch: there is no branch on
/// origin to cut from, so it would land on the project's base carrying none of the parent's
/// work.</item>
/// <item>A merge observed on GitHub must produce exactly the retarget-and-replay a local parent's
/// closeout event produces — the same operation, a different trigger.</item>
/// <item>A parent that closed unmerged must park rather than keep the child chasing a branch
/// nothing further arrives on.</item>
/// </list>
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class StackedChildTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero);

    private const string ChildPullRequest = "https://github.com/x/y/pull/8";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hall9k-stacked-{Guid.NewGuid():N}");

    [Fact]
    public async Task A_child_whose_parent_still_has_its_branch_is_left_alone()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty("the parent has not merged");
        await using IQuerySession query = fixture.Store.QuerySession();
        TaskDetails child = (await query.LoadAsync<TaskDetails>(fixture.ChildTaskId, cts.Token))!;
        child.State.Should().Be(TaskState.Done, "no follow-up is owed while the parent's branch stands still");
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.AwaitingReview);
        run.StackedOnBranch.Should().Be(fixture.ParentBranch);
    }

    /// <summary>
    /// A stacked child is not at the merge bar, however green it reads: merging it would land its
    /// commits on its parent's branch, which is not a merge into anything the project ships from.
    /// </summary>
    [Fact]
    public async Task A_pre_approved_child_is_never_auto_merged_while_it_is_still_stacked()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, childPreApproved: true);

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.MergeAttempts.Should().Be(0,
            "the bar machinery treats an un-retargeted stacked pull request as not at the bar");
    }

    /// <summary>
    /// The retarget-and-replay lap. The parent's branch is deliberately left on origin here, which
    /// is the ordinary race — the parent's own closeout deletes it moments later, and the sibling
    /// test below covers that.
    /// </summary>
    [Fact]
    public async Task A_merged_parent_retargets_the_child_and_dispatches_a_mechanical_replay()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        await MergeTheParentAsync(fixture, cts.Token);

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().Equal(["main"], "the child's pull request moves onto the project's base");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.LastStackedRetargetSucceeded.Should().BeTrue();
        run.StackedOnBranch.Should().BeNull("a successful retarget clears the recorded base back to the project's");
        run.State.Should().Be(RunState.Superseded, "the reopen hands the pull request to the replay run");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.State.Should().Be(TaskState.Queued, "the replay flows through the standard dispatch pipeline");
        child.FollowUpKind.Should().Be(FollowUpKind.StackReplay);
        child.FollowUpBranch.Should().Be(fixture.ChildBranch);
        child.StackReplayUpstreamCommit.Should().Be(fixture.ParentHeadCommit,
            "the boundary is the parent's own head — the commit the replay drops the parent's work at");
        child.StackReplayOntoCommit.Should().NotBeNullOrEmpty(
            "the replay lands on the base branch's own observed tip, not on a ref that may have moved");
        child.StackReplaysDispatched.Should().Be(1);
        child.CloseoutAttempts.Should().Be(0,
            "a replay answers the parent moving, not an obstruction of the child's own");

        // The reopen's own audit field describes the obstruction it actually recorded. A kind with
        // no arm of its own in DescribeObstruction fell through to "the same 1 unresolved review
        // thread(s)" over an identity that is a commit — a guess written into an audit field
        // (conformance review, cycle 4).
        IReadOnlyList<IEvent> childEvents = await query.Events.FetchStreamAsync(fixture.ChildTaskId, token: cts.Token);
        TaskReopened reopen = childEvents.Select(recorded => recorded.Data).OfType<TaskReopened>().Last();
        reopen.ObstructionSummary.Should()
            .Contain("the parent branch having moved past what this branch was built on")
            .And.Contain(fixture.ParentHeadCommit,
                "the obstruction's mechanical identity IS the boundary commit, so its description names that "
                + "rather than a review-thread count it has nothing to do with");
    }

    /// <summary>
    /// The semi-linear merge method lands the parent with a real merge commit, so the parent's own
    /// commits keep their SHAs on the base. The replay's boundary is then the parent's own head and
    /// its onto commit the merge commit, and replaying the child with exactly those two leaves only
    /// the child's own commit on top of the merge commit.
    /// </summary>
    [Fact]
    public async Task A_parent_merged_with_a_merge_commit_replays_the_child_onto_that_merge_commit()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        string mergeCommit = await MergeTheParentWithAMergeCommitAsync(fixture, cts.Token);
        Git(fixture.RepoPath, $"merge-base --is-ancestor {fixture.ParentHeadCommit} {mergeCommit}");

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        await using IQuerySession query = fixture.Store.QuerySession();
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.FollowUpKind.Should().Be(FollowUpKind.StackReplay);
        child.StackReplayUpstreamCommit.Should().Be(fixture.ParentHeadCommit,
            "the parent's commits are on the base under their own SHAs, so its head is the boundary");
        child.StackReplayOntoCommit.Should().Be(mergeCommit);

        string childWorktree = fixture.ChildWorktreePath;
        Git(childWorktree, "fetch -q origin");
        Git(childWorktree,
            $"-c user.name=Test -c user.email=t@t rebase -q --onto {child.StackReplayOntoCommit} {child.StackReplayUpstreamCommit}");
        Git(childWorktree, $"rev-list --format=%s --no-commit-header {mergeCommit}..HEAD").Trim()
            .Should().Be("child slice", "only the child's own commit is replayed on top of the merge commit");
        Git(childWorktree, "rev-parse HEAD~1").Trim().Should().Be(mergeCommit);
    }

    /// <summary>
    /// The squash merge method lands a two-commit parent as one new commit on the base, so none of
    /// the parent's own SHAs is on the base. The replay's boundary is still the parent's own head
    /// and its onto commit the squashed commit, and replaying the child with exactly those two
    /// completes without a conflict and leaves only the child's own commit on top, none of the
    /// parent's commits re-applied.
    /// </summary>
    [Fact]
    public async Task A_parent_squash_merged_into_one_commit_replays_only_the_child_onto_that_commit()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, parentCommits: 2);
        Git(fixture.RepoPath, $"rev-list --count {fixture.BaseCommit}..{fixture.ParentHeadCommit}").Trim()
            .Should().Be("2", "a single parent commit cannot tell a squash from a rebase merge");
        string squashCommit = await SquashMergeTheParentAsync(fixture, cts.Token);
        Git(fixture.RepoPath, $"rev-list --count {fixture.BaseCommit}..{squashCommit}").Trim()
            .Should().Be("1", "the base holds one squashed commit for the whole parent");

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        await using IQuerySession query = fixture.Store.QuerySession();
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.FollowUpKind.Should().Be(FollowUpKind.StackReplay);
        child.StackReplayUpstreamCommit.Should().Be(fixture.ParentHeadCommit,
            "the child still holds the parent's head, so that head is the boundary however the parent landed");
        child.StackReplayOntoCommit.Should().Be(squashCommit);

        string childWorktree = fixture.ChildWorktreePath;
        Git(childWorktree, "fetch -q origin");
        Git(childWorktree,
            $"-c user.name=Test -c user.email=t@t rebase -q --onto {child.StackReplayOntoCommit} {child.StackReplayUpstreamCommit}");
        Git(childWorktree, $"rev-list --format=%s --no-commit-header {squashCommit}..HEAD").Trim()
            .Should().Be("child slice", "only the child's own commit is replayed on top of the squashed commit");
        Git(childWorktree, "rev-parse HEAD~1").Trim().Should().Be(squashCommit);
    }

    /// <summary>
    /// The parent's own closeout deletes its branch everywhere, so by the time the child's sweep
    /// runs there may be no <c>origin/&lt;parent&gt;</c> left. The pull request's own head ref is
    /// what GitHub keeps forever, and it is what this fallback reads — without it the child would
    /// be permanently unobservable and never retarget at all.
    /// </summary>
    [Fact]
    public async Task A_merged_parent_whose_branch_is_already_gone_is_still_observed_through_its_pull_request_head()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        await MergeTheParentAsync(fixture, cts.Token);

        // The parent's closeout, in the order it really happens: the merge lands on the base, then
        // the branch goes. refs/pull/<n>/head is faked the way GitHub keeps it — a real remote
        // exposes it automatically, and a bare test origin has to be told.
        Git(fixture.OriginPath, $"update-ref refs/pull/{FakeStackedInspector.ParentNumber}/head {fixture.ParentHeadCommit}");
        Git(fixture.OriginPath, $"update-ref -d refs/heads/{fixture.ParentBranch}");
        Git(fixture.RepoPath, "fetch --prune -q origin");

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().Equal(["main"]);
        await using IQuerySession query = fixture.Store.QuerySession();
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.StackReplayUpstreamCommit.Should().Be(fixture.ParentHeadCommit,
            "the pull request's own head ref names the same boundary the deleted branch did");
    }

    /// <summary>
    /// The shape a parent whose last review lap the merge ended before it pushed leaves behind: its
    /// current run is a follow-up that recorded no pull request number, and the merge deleted its
    /// branch. The parent task's own link is the pull request the review loop's merge check
    /// watched, so its head is still readable through it, and the child is carried onto the base.
    /// </summary>
    [Fact]
    public async Task A_merged_parent_whose_current_run_carries_no_number_is_observed_through_its_task_link()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, repositoryUrl: new Uri(ProjectRepository));
        await MergeTheParentThroughANumberlessFollowUpAsync(fixture, ParentPullRequestInProjectRepository, cts.Token);
        Git(fixture.OriginPath, $"update-ref refs/pull/{FakeStackedInspector.ParentNumber}/head {fixture.ParentHeadCommit}");
        DeleteTheParentBranchOnOrigin(fixture);

        StackedParentObservation observation = await ObserveDirectlyAsync(fixture, cts.Token);

        observation.Verdict.Should().BeOneOf(
            [StackedParentVerdict.ParentMerged, StackedParentVerdict.ParentMergedAligned],
            "the parent task's own link names the pull request whose head GitHub keeps after the deletion");
        observation.BoundaryCommit.Should().Be(fixture.ParentHeadCommit,
            "that head is the boundary the deleted branch would have named");

        StackedCheckpointVerdict decision = StackedCheckpointPolicy.Decide(
            observation, StackedCheckpoint.BeforeFirstReviewCycle, rebasesSpent: 0, rebaseBudget: 12);
        decision.Action.Should().BeOneOf(StackedCheckpointAction.Replay, StackedCheckpointAction.Proceed);
    }

    /// <summary>
    /// The same merged parent with no head left to read anywhere: the verdict stays unresolvable,
    /// but the observation says the parent merged, and the park does not send anyone to wait for a
    /// push that is never coming.
    /// </summary>
    [Fact]
    public async Task A_merged_parent_whose_head_cannot_be_read_anywhere_is_unresolvable_and_says_it_merged()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, repositoryUrl: new Uri(ProjectRepository));
        await MergeTheParentThroughANumberlessFollowUpAsync(fixture, ParentPullRequestInProjectRepository, cts.Token);
        DeleteTheParentBranchOnOrigin(fixture);

        StackedParentObservation observation = await ObserveDirectlyAsync(fixture, cts.Token);

        observation.Verdict.Should().Be(StackedParentVerdict.ParentUnresolvable);
        observation.ParentHasMerged.Should().BeTrue();
        observation.Detail.Should().Contain("the parent's pull request merged and its head could not be read");

        StackedCheckpointVerdict decision = StackedCheckpointPolicy.Decide(
            observation, StackedCheckpoint.BeforeFirstReviewCycle, rebasesSpent: 0, rebaseBudget: 12);
        decision.Action.Should().Be(StackedCheckpointAction.Park);
        decision.Reason.Should().ContainEquivalentOf("without that head there is no boundary to replay this branch from");
        decision.Reason.Should().NotContain("has not pushed");
        decision.Reason.Should().Contain("continues as a fresh task");
    }

    /// <summary>
    /// A parent task link naming another repository is never read as the parent's head, so the
    /// shape above with a foreign link answers exactly as it did before the link was consulted.
    /// </summary>
    [Fact]
    public async Task A_parent_task_link_naming_another_repository_is_not_used()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, repositoryUrl: new Uri(ProjectRepository));
        await MergeTheParentThroughANumberlessFollowUpAsync(
            fixture, $"https://github.com/someone-else/elsewhere/pull/{FakeStackedInspector.ParentNumber}", cts.Token);
        Git(fixture.OriginPath, $"update-ref refs/pull/{FakeStackedInspector.ParentNumber}/head {fixture.ParentHeadCommit}");
        DeleteTheParentBranchOnOrigin(fixture);

        StackedParentObservation observation = await ObserveDirectlyAsync(fixture, cts.Token);

        observation.Verdict.Should().Be(StackedParentVerdict.ParentUnresolvable,
            "a pull request in another repository says nothing about this project's parent branch");
    }

    /// <summary>
    /// A project that recorded no repository URL has its host observed through the GitHub seam,
    /// as the review loop's own merge check observes it, and the link is checked against that.
    /// Here the observed host is another repository, so the link is refused.
    /// </summary>
    [Fact]
    public async Task A_parent_task_link_is_checked_against_the_observed_host_when_no_repository_url_is_recorded()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        await MergeTheParentThroughANumberlessFollowUpAsync(fixture, ParentPullRequestInProjectRepository, cts.Token);
        Git(fixture.OriginPath, $"update-ref refs/pull/{FakeStackedInspector.ParentNumber}/head {fixture.ParentHeadCommit}");
        DeleteTheParentBranchOnOrigin(fixture);
        RecordingProcessRunner gitHub =
            RecordingProcessRunner.Succeeding("{\"url\":\"https://github.com/someone-else/elsewhere\"}");

        StackedParentObservation observation = await ObserveDirectlyAsync(fixture, cts.Token, gitHub.Runner);

        gitHub.Calls.Should().ContainSingle().Which.Arguments.Should().Equal(["repo", "view", "--json", "url"]);
        observation.Verdict.Should().Be(StackedParentVerdict.ParentUnresolvable,
            "the link names x/y while the observed host is another repository");
    }

    /// <summary>
    /// The other half of that ordinary path, and the arm a repository with automatic head-branch
    /// deletion turned on actually takes: GitHub took the parent's branch off origin at the merge
    /// and moved this child's base onto the project's own before any sweep here looked, so the
    /// retarget is not attempted a second time and the record says plainly that nothing on this
    /// platform moved it (Decisions Log #186). The replay behind it is owed either
    /// way — the parent's commits are duplicated on this branch whoever moved the base.
    /// </summary>
    [Fact]
    public async Task A_child_github_already_retargeted_is_not_moved_again_and_still_replays()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        await MergeTheParentAsync(fixture, cts.Token);

        // GitHub's own post-merge cleanup, in the order it really happens: the branch goes, every
        // open child's base moves onto the base branch, and only then does a sweep here look.
        Git(fixture.OriginPath, $"update-ref refs/pull/{FakeStackedInspector.ParentNumber}/head {fixture.ParentHeadCommit}");
        Git(fixture.OriginPath, $"update-ref -d refs/heads/{fixture.ParentBranch}");
        Git(fixture.RepoPath, "fetch --prune -q origin");

        FakeStackedInspector inspector = new()
        {
            Snapshot = FakeStackedInspector.Quiet() with { BaseRefName = "main" },
        };
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty(
            "the base GitHub reports is already the project's own, so there is nothing left to move");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.LastStackedRetargetSucceeded.Should().BeTrue(
            "the base is where a retarget would have put it, so the replay behind it proceeds");
        run.LastStackedRetargetDetail.Should().Contain("nothing here moved it",
            "the record must not claim this platform performed a retarget GitHub performed");
        run.StackedOnBranch.Should().BeNull("the recorded base goes back to the project's, retarget or none");
        run.State.Should().Be(RunState.Superseded, "the reopen hands the pull request to the replay run");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.State.Should().Be(TaskState.Queued);
        child.FollowUpKind.Should().Be(FollowUpKind.StackReplay);
        child.StackReplaysDispatched.Should().Be(1, "the duplicated parent commits still have to be dropped");
        child.StackReplayUpstreamCommit.Should().Be(fixture.ParentHeadCommit,
            "the boundary is the parent's own head, read from the ref GitHub keeps after the deletion");
    }

    /// <summary>
    /// The retarget comes first and nothing replays without it: replaying onto the project's base
    /// while the pull request is still aimed at a deleted branch would leave a pull request nobody
    /// can merge and no dispatch coming to fix it.
    /// </summary>
    [Fact]
    public async Task A_failed_retarget_dispatches_no_replay_and_records_why()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        await MergeTheParentAsync(fixture, cts.Token);

        FakeStackedInspector inspector = new() { RetargetFailureMessage = "gh: HTTP 403" };
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.LastStackedRetargetSucceeded.Should().BeFalse();
        run.LastStackedRetargetDetail.Should().Contain("HTTP 403");
        run.StackedOnBranch.Should().Be(fixture.ParentBranch, "the pull request is still aimed at the parent");
        run.State.Should().Be(RunState.AwaitingReview, "nothing superseded this run, so the next sweep retries");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.State.Should().Be(TaskState.Done);
        child.StackReplaysDispatched.Should().Be(0, "a failed retarget spends no budget either");
    }

    /// <summary>
    /// The parent force-push arm (the sixth acceptance criterion): the base stays where it is and
    /// only the replay is owed, onto the parent's new head — the same mechanical operation with a
    /// different <c>--onto</c>, which is why it shares one follow-up kind and one budget.
    /// </summary>
    [Fact]
    public async Task A_force_pushed_parent_dispatches_the_same_replay_without_retargeting()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        string rewrittenParentHead = ForcePushTheParent(fixture);

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty("the parent has not merged, so the child's base is unchanged");

        await using IQuerySession query = fixture.Store.QuerySession();
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.FollowUpKind.Should().Be(FollowUpKind.StackReplay);
        child.StackReplaysDispatched.Should().Be(1);

        // The whole point of recording the fork point rather than computing it. A force-push
        // rewrites the parent's commit, so `git merge-base` between the child and the parent's NEW
        // head collapses to the BASE commit — and a replay from there re-applies the child's copy
        // of the parent's old commit against its new one, which conflicts on the parent's own
        // content (verified in a scratch repository while this was built). The boundary has to be
        // the parent head the child was actually built on, which only the record still knows.
        child.StackReplayUpstreamCommit.Should().Be(fixture.ParentHeadCommit,
            "the boundary is the parent head this branch was built on, from the run's own record");
        child.StackReplayUpstreamCommit.Should().NotBe(fixture.BaseCommit,
            "the merge base of the child and the rewritten parent IS the base commit — the wrong answer");
        child.StackReplayOntoCommit.Should().Be(rewrittenParentHead,
            "the replay lands on the parent's freshly observed new head, as a commit rather than a ref");
    }

    /// <summary>
    /// The recorded fork point is trusted only once git confirms the branch actually contains it
    /// (adversarial review, cycle 4). For a replay run that field is a dispatch-time PREDICTION:
    /// <c>RunLauncher</c> records the commit the replay was told to land on before the session has
    /// performed the rebase, so a replay that ends without landing — its own prompt sanctions
    /// <c>git rebase --abort</c> on a conflict it cannot honestly resolve, and the no-op push then
    /// succeeds — leaves a fork point the branch never reached. Replaying from it would tell the
    /// next mechanical session that the parent's own commits are this task's work, which is the
    /// exact duplication the boundary exists to prevent, in a session no reviewer reads.
    /// </summary>
    [Fact]
    public async Task A_recorded_fork_point_the_branch_never_landed_on_is_unobservable_rather_than_replayed()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        string rewrittenParentHead = ForcePushTheParent(fixture);

        // The shape a replay that never landed leaves behind: the run's recorded fork point names
        // the parent's new head, which the child's branch does not contain at all.
        RunDetails predicted = new()
        {
            Id = fixture.ChildRunId,
            TaskId = fixture.ChildTaskId,
            Branch = fixture.ChildBranch,
            BaseBranch = fixture.ParentBranch,
            BaseCommit = rewrittenParentHead,
        };

        await using IQuerySession query = fixture.Store.QuerySession();
        ProjectDetails project = (await query.LoadAsync<ProjectDetails>(fixture.ProjectId, cts.Token))!;
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;

        StackedParentObservation observation = await new StackedParentWatch(
                fixture.Worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance)
            .ObserveAsync(query, project, StackedParentDeclaration.From(child), predicted, cts.Token);

        observation.Verdict.Should().Be(StackedParentVerdict.Unobservable,
            "a boundary the branch never landed on is not an observation, and replaying from it would "
            + "carry the parent's own work as this task's");
        observation.Detail.Should().Contain("does not contain the fork point");
        observation.BoundaryCommit.Should().BeEmpty("nothing was observed, so nothing is claimed");
    }

    /// <summary>
    /// The sibling of the check above: a fork point the branch really does hold is still trusted,
    /// so the containment check refuses a bad record without refusing every record.
    /// </summary>
    [Fact]
    public async Task A_recorded_fork_point_the_branch_does_hold_is_still_the_replays_boundary()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        string rewrittenParentHead = ForcePushTheParent(fixture);

        await using IQuerySession query = fixture.Store.QuerySession();
        ProjectDetails project = (await query.LoadAsync<ProjectDetails>(fixture.ProjectId, cts.Token))!;
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;

        StackedParentObservation observation = await new StackedParentWatch(
                fixture.Worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance)
            .ObserveAsync(query, project, StackedParentDeclaration.From(child), run, cts.Token);

        observation.Verdict.Should().Be(StackedParentVerdict.ParentMoved);
        observation.BoundaryCommit.Should().Be(fixture.ParentHeadCommit);
        observation.OntoCommit.Should().Be(rewrittenParentHead);
    }

    /// <summary>
    /// A read that FAILED is not the same fact as a ref that does not EXIST, and only the second
    /// one is a claim about the parent (independent pre-PR review, cycle 1, conformance lens: both
    /// arrived here as ParentUnresolvable, which parks a stacked child's checkpoint on the
    /// assertion that its parent has no head at all — an unobserved claim on what may have been a
    /// network blip, and AGENTS.md's never-guess rule forbids exactly that). Origin unreachable is
    /// this test's stand-in for the blip: git cannot answer, so nothing was observed, and the next
    /// look asks again.
    /// </summary>
    [Fact]
    public async Task A_parent_head_that_could_not_be_read_at_all_is_unobservable_rather_than_unresolvable()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);

        // Origin unreachable — the shape a network blip, an expired credential or a killed
        // transfer all produce: every fetch fails, and none of them says the ref is missing.
        Git(fixture.RepoPath, $"remote set-url origin \"{Path.Combine(_root, "gone-away.git")}\"");

        await using IQuerySession query = fixture.Store.QuerySession();
        ProjectDetails project = (await query.LoadAsync<ProjectDetails>(fixture.ProjectId, cts.Token))!;
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;

        StackedParentObservation observation = await new StackedParentWatch(
                fixture.Worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance)
            .ObserveAsync(query, project, StackedParentDeclaration.From(child), run, cts.Token);

        observation.Verdict.Should().Be(StackedParentVerdict.Unobservable,
            "a fetch that could not be made says nothing about whether the parent's head exists — and a "
            + "checkpoint parks on ParentUnresolvable, so misreading this one parks a run for a transient");
        observation.Detail.Should().Contain("could not be fetched")
            .And.Contain("nothing was observed",
                "the account names the failed read rather than asserting there is no parent head");
    }

    /// <summary>
    /// The other side of the same line: origin answering "no such ref" — git's own
    /// <c>couldn't find remote ref</c> — for both the parent's branch and its pull-request head IS
    /// an observation, and the stable one a checkpoint is entitled to park on. Asserted against
    /// real git rather than a fake runner precisely because the distinction is drawn from git's own
    /// wording.
    /// </summary>
    [Fact]
    public async Task A_parent_branch_origin_does_not_have_at_all_is_an_unresolvable_parent()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);

        // The parent's own closeout deleting its branch, against an origin that — being a plain
        // bare repository rather than GitHub — keeps no refs/pull/<n>/head to fall back to either.
        Git(fixture.RepoPath, $"push -q origin --delete {fixture.ParentBranch}");

        await using IQuerySession query = fixture.Store.QuerySession();
        ProjectDetails project = (await query.LoadAsync<ProjectDetails>(fixture.ProjectId, cts.Token))!;
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;

        StackedParentObservation observation = await new StackedParentWatch(
                fixture.Worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance)
            .ObserveAsync(query, project, StackedParentDeclaration.From(child), run, cts.Token);

        observation.Verdict.Should().Be(StackedParentVerdict.ParentUnresolvable,
            "every look answered, and what they answered is that there is no such ref");
        observation.ParentBranch.Should().Be(fixture.ParentBranch, "the park this feeds names the stack");
        observation.Detail.Should().Contain("no parent head for this branch to be brought onto");
    }

    /// <summary>
    /// The rebase budget's cap: a parent that keeps moving faster than the child can follow is not
    /// converging on its own, so the child parks for a human rather than replaying forever.
    /// </summary>
    [Fact]
    public async Task A_child_past_its_rebase_budget_parks_without_retargeting_or_replaying()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, priorStackReplays: 2);
        await MergeTheParentAsync(fixture, cts.Token);

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector, maxStackReplayRuns: 2).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty(
            "parking with the base untouched leaves a coherent stack for the human to finish by hand");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("rebase budget is spent")
            .And.Contain("2/2")
            .And.Contain("h9k pr resolve");
    }

    /// <summary>
    /// The combined shape the budget check above and the exact-tip alignment further below each
    /// guard on their own, proven together: a child that already sits on its merged parent's base
    /// tip — <see cref="StackedParentVerdict.ParentMergedAligned"/>, nothing left to replay — but
    /// whose rebase budget is ALSO already spent from the churn that got it there. The retarget
    /// this verdict ordinarily owes moves the pull request's base regardless of whether a replay
    /// runs behind it, so answering it without checking the budget first would let a child past its
    /// cap keep having its base moved automatically forever, with no dispatch left to answer any
    /// further churn once a human's own manual fix runs out too — the same runaway the plain
    /// ParentMerged budget check exists to stop, reached through the one arm that used to skip it
    /// (conformance review, cycle 2, of the fix for task 450b9d84's reparking loop).
    /// </summary>
    [Fact]
    public async Task A_child_past_its_rebase_budget_and_already_aligned_with_the_merged_base_still_parks()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, priorStackReplays: 2);

        Git(fixture.RepoPath, "checkout -q main");
        Git(fixture.RepoPath, $"merge -q --ff-only {fixture.ParentBranch}");
        Git(fixture.RepoPath, "push -q origin main");

        // Another task's merge lands after the parent's, so the base tip is a commit the child's
        // recorded fork point (the parent's head) does not already name. Without it the fast-forward
        // makes the two the same commit, which is the shape closeout settles with no replay at all.
        File.WriteAllText(Path.Combine(fixture.RepoPath, "OTHER-TASK.md"), "another task's own merge\n");
        Git(fixture.RepoPath, "add -A");
        Git(fixture.RepoPath, "-c user.name=Test -c user.email=t@t commit -qm \"another task merged\"");
        Git(fixture.RepoPath, "push -q origin main");
        string baseTip = Git(fixture.RepoPath, "rev-parse HEAD").Trim();

        await using (IDocumentSession session = fixture.Store.LightweightSession())
        {
            session.Events.Append(fixture.ParentRunId, new PullRequestMerged(fixture.ParentRunId, Now, Now));
            session.Events.Append(fixture.ParentRunId, new RunCompleted(fixture.ParentRunId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // The fix session's own rebase, exactly as the plain ParentMergedAligned test performs it —
        // the child now holds both its merged parent's head and the base's own tip, so there is
        // nothing left to replay. What differs here is the budget seeded into the fixture above:
        // this child has none left.
        Git(fixture.ChildWorktreePath, $"rebase -q {baseTip}");

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector, maxStackReplayRuns: 2).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty(
            "the rebase budget gates the retarget here exactly as it gates a plain replay — a child past its "
            + "cap parks with the base untouched rather than having it moved automatically");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.StackedOnBranch.Should().Be(fixture.ParentBranch,
            "nothing was moved, so the record still names the stack the human inherits");
        run.ParkedReason.Should().Contain("rebase budget is spent")
            .And.Contain("2/2")
            .And.Contain("h9k pr resolve")
            .And.NotContain("Rebase and retarget",
                "nothing here would ever have rebased — only the retarget is owed — so the park must not send "
                + "a human to do a rebase this verdict never needed (independent pre-PR review, cycle 1, "
                + "adversarial lens)");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.StackReplaysDispatched.Should().Be(2, "the park spends nothing further — the budget was already spent");
    }

    /// <summary>
    /// The sibling shape one step further on (independent pre-PR review, cycle 1, adversarial
    /// lens): GitHub has already retargeted this pull request for itself — it deletes the merged
    /// parent's head branch, which moves every open child's base onto the project's base before any
    /// sweep here observes the merge (Decisions Log #186) — so there is no provider
    /// write left for a spent rebase budget to gate. This sweep still parks, though (independent
    /// pre-PR review, cycle 1, conformance and adversarial lenses): once the run stops reading as a
    /// stacked child, nothing else ever prompts the h9k pr resolve that moves this run's own
    /// recorded fork point onto the base it now targets, so the park is what tells a human to grant
    /// that lap rather than letting the run sit on a stale fork point with no attention flag.
    /// </summary>
    [Fact]
    public async Task A_child_past_its_rebase_budget_and_already_retargeted_by_github_still_parks_for_the_fork_point()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, priorStackReplays: 2);

        Git(fixture.RepoPath, "checkout -q main");
        Git(fixture.RepoPath, $"merge -q --ff-only {fixture.ParentBranch}");
        Git(fixture.RepoPath, "push -q origin main");

        // Another task's merge lands after the parent's, so the base tip is a commit the child's
        // recorded fork point (the parent's head) does not already name. Without it the fast-forward
        // makes the two the same commit, which is the shape closeout settles with no replay at all.
        File.WriteAllText(Path.Combine(fixture.RepoPath, "OTHER-TASK.md"), "another task's own merge\n");
        Git(fixture.RepoPath, "add -A");
        Git(fixture.RepoPath, "-c user.name=Test -c user.email=t@t commit -qm \"another task merged\"");
        Git(fixture.RepoPath, "push -q origin main");
        string baseTip = Git(fixture.RepoPath, "rev-parse HEAD").Trim();

        await using (IDocumentSession session = fixture.Store.LightweightSession())
        {
            session.Events.Append(fixture.ParentRunId, new PullRequestMerged(fixture.ParentRunId, Now, Now));
            session.Events.Append(fixture.ParentRunId, new RunCompleted(fixture.ParentRunId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // The same ParentMergedAligned shape the sibling park test seeds, but this time GitHub's own
        // read already shows the pull request retargeted onto the project's base.
        Git(fixture.ChildWorktreePath, $"rebase -q {baseTip}");
        FakeStackedInspector inspector = new();
        inspector.Snapshot = inspector.Snapshot with { BaseRefName = "main" };
        await NewEngine(fixture, inspector, maxStackReplayRuns: 2).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty(
            "the base was already main when this sweep looked, so nothing here calls the provider again");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked,
            "the retarget already landed and nothing else will ever prompt the h9k pr resolve that moves "
            + "this run's own recorded fork point onto the new base, so this sweep parks to ask for it directly");
        run.ParkedReason.Should().Contain("rebase budget is spent")
            .And.Contain("2/2")
            .And.Contain("h9k pr resolve")
            .And.Contain("retargeted");
        run.LastStackedRetargetSucceeded.Should().BeTrue(
            "the record still needs to say the base moved off the parent's branch, even though the provider "
            + "was not called again to do it");
        run.StackedOnBranch.Should().BeNull("the retarget clears the recorded parent base");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.StackReplaysDispatched.Should().Be(2, "no replay ran, so the already-spent budget is untouched");
    }

    /// <summary>
    /// A parent that merged somewhere other than the project's base — a mid-stack parent, itself
    /// stacked, merged while still aimed at ITS parent's branch. The child's correct base is one
    /// level up, and mechanically moving it onto the project's base would take it off a branch
    /// holding the grandparent's work and replay its commits without it, in a session no reviewer
    /// reads. This platform's own merge bar never merges an un-retargeted stacked pull request, so
    /// nothing automatic produced this state and nothing automatic answers it: the child parks with
    /// its stack intact (independent pre-PR review, 2026-09-07, adversarial lens; ordering across
    /// three or more levels is out of this slice by design, docs/scope.md).
    /// <para>
    /// A recorded mismatch alone no longer reaches this park directly (task eec9096d, 2026-09-15) —
    /// <c>StackedParentWatch</c> asks a live source before trusting it. This is the proof that a
    /// GENUINE mismatch still reaches the same park with the same message once that source is asked
    /// and honestly answers "nowhere else": the reader here observes nothing (<see cref="NoOpRemoteParentReader"/>),
    /// and the parent's own branch on origin still points at its real, un-rewritten head — a commit
    /// that plainly is not on the project's base's own line, since only a cherry-picked COPY of it
    /// landed there — so the git-reachability fallback answers honestly too, and the recorded base
    /// stands. See <see cref="A_parent_githubs_own_retarget_already_moved_onto_the_base_retargets_and_replays_rather_than_parking"/>
    /// for the sibling shape where a live answer corrects the same recorded mismatch instead.
    /// </para>
    /// </summary>
    [Fact]
    public async Task A_parent_that_merged_into_its_own_parents_branch_parks_the_child_untouched()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, parentBaseBranch: "task/grandparent-slice");
        await MergeTheParentAsync(fixture, cts.Token);

        FakeStackedInspector inspector = new();
        NoOpRemoteParentReader remoteParents = new();
        await NewEngine(fixture, inspector, remoteParents: remoteParents).PollOnceAsync(cts.Token);

        remoteParents.Reads.Should().Contain(FakeStackedInspector.ParentNumber,
            "the recorded base names something other than the project's own, so the checkpoint asks "
            + "a live source about the parent's own pull request before trusting that mismatch — this "
            + "fake simply has nothing to answer with, which is what proves the fallback below still "
            + "reaches the same honest park");
        inspector.Retargets.Should().BeEmpty(
            "there is no base this child can be moved onto mechanically without dropping work");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.StackedOnBranch.Should().Be(fixture.ParentBranch,
            "nothing was moved, so the record still names the stack the human inherits");
        run.ParkedReason.Should().Contain("task/grandparent-slice")
            .And.Contain("h9k pr resolve");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.StackReplaysDispatched.Should().Be(0, "no replay was dispatched, so no budget was spent");
    }

    /// <summary>
    /// The sibling shape to the test just above, with the live source actually answering rather than
    /// staying silent: <c>gh pr view</c> positively reports the parent's own pull request merged into
    /// the grandparent's branch, not the project's base. This is the test the conformance lens's own
    /// coverage finding named (independent pre-PR review, cycle 1): every other merged-elsewhere test
    /// on this branch used <see cref="NoOpRemoteParentReader"/>, so nothing exercised a local parent's
    /// live read actually confirming a genuine mismatch — only the read failing and the git fallback
    /// picking it up. It also exercises <c>StackedParentWatch.ResolveActualMergedIntoAsync</c>'s own
    /// reordering (the same review's adversarial-lens finding): the live read is tried FIRST now, ahead of any
    /// locally recorded base, and this fixture's parent never hit
    /// <c>PullRequestOpener.ResolveOpenBaseAsync</c>'s fallback, so there is no local record to race it
    /// — the live read alone has to be what reaches the park.
    /// </summary>
    [Fact]
    public async Task A_live_read_that_positively_confirms_the_parents_own_branch_still_parks_the_child()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, parentBaseBranch: "task/grandparent-slice");
        await MergeTheParentAsync(fixture, cts.Token);

        FakeStackedInspector inspector = new();
        FakeRemoteParentReader remoteParents = new(new RemoteParentRead(
            RemoteParentState.Merged, fixture.ParentBranch, fixture.ParentHeadCommit, "task/grandparent-slice",
            "https://github.com/x/y/pull/7", null,
            "gh pr view reports the parent's own pull request merged into task/grandparent-slice, not the "
            + "project's own main — a genuine mid-stack merge, not a stale local record"));
        await NewEngine(fixture, inspector, remoteParents: remoteParents).PollOnceAsync(cts.Token);

        remoteParents.Reads.Should().Contain(FakeStackedInspector.ParentNumber,
            "the recorded base names something other than the project's own, so the checkpoint asks "
            + "a live source about the parent's own pull request before trusting that mismatch");
        inspector.Retargets.Should().BeEmpty(
            "there is no base this child can be moved onto mechanically without dropping work");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.StackedOnBranch.Should().Be(fixture.ParentBranch,
            "nothing was moved, so the record still names the stack the human inherits");
        run.ParkedReason.Should().Contain("task/grandparent-slice")
            .And.Contain("h9k pr resolve");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.StackReplaysDispatched.Should().Be(0, "no replay was dispatched, so no budget was spent");
    }

    /// <summary>
    /// The 2026-09-15 07:01 shape (task eec9096d, PR #379): a parent stacked on a grandparent whose
    /// branch is already gone from origin records the grandparent's branch as its own base, and
    /// nothing rewrites that record when the parent later merges — but GitHub retargeted the
    /// parent's OWN pull request onto the project's base the moment the grandparent's branch was
    /// deleted (Decisions Log #186, one level up the stack from the shape that log entry names), and
    /// it merged there. Reading the recorded field alone — what this method's own git operations
    /// simulate by cherry-picking the parent's head onto the base, exactly as
    /// <see cref="A_parent_that_merged_into_its_own_parents_branch_parks_the_child_untouched"/> does —
    /// used to reach <see cref="StackedParentVerdict.ParentMergedElsewhere"/> regardless of what
    /// actually happened, which is the defect this fix answers. Told, through the same
    /// <see cref="IRemoteParentReader"/> seam a remote parent's own sweep already uses, that the
    /// parent's pull request itself reports the project's own base, the checkpoint retargets and
    /// replays instead of parking.
    /// </summary>
    [Fact]
    public async Task A_parent_githubs_own_retarget_already_moved_onto_the_base_retargets_and_replays_rather_than_parking()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token, parentBaseBranch: "task/grandparent-slice");
        await MergeTheParentAsync(fixture, cts.Token);

        FakeRemoteParentReader remoteParents = new(new RemoteParentRead(
            RemoteParentState.Merged, fixture.ParentBranch, fixture.ParentHeadCommit, "main",
            "https://github.com/x/y/pull/7", null,
            "gh pr view reports the parent's own pull request merged into main, the project's base — "
            + "GitHub's own retarget once the grandparent's branch left origin, not this run's stale "
            + "record of the grandparent's own branch"));

        await using (IQuerySession directQuery = fixture.Store.QuerySession())
        {
            ProjectDetails directProject = (await directQuery.LoadAsync<ProjectDetails>(fixture.ProjectId, cts.Token))!;
            TaskAggregate directChild = (await directQuery.Events.AggregateStreamAsync<TaskAggregate>(
                fixture.ChildTaskId, token: cts.Token))!;
            RunDetails directRun = (await directQuery.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;

            StackedParentObservation observation = await new StackedParentWatch(
                    fixture.Worktrees, remoteParents, NullLogger<StackedParentWatch>.Instance)
                .ObserveAsync(directQuery, directProject, StackedParentDeclaration.From(directChild), directRun, cts.Token);

            observation.Verdict.Should().NotBe(StackedParentVerdict.ParentMergedElsewhere,
                "the parent's own pull request reports it actually merged into the project's base, so the "
                + "stale recorded mismatch alone must not park this child");
            observation.Verdict.Should().Be(StackedParentVerdict.ParentMerged,
                "the child still holds the parent's real, un-rewritten head, so a replay is owed exactly as "
                + "the ordinary ParentMerged path already covers");
        }

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector, remoteParents: remoteParents).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().Equal(["main"],
            "the parent's pull request actually merged into the project's own base, so this child's own "
            + "pull request retargets onto it rather than parking");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().NotBe(RunState.CloseoutParked,
            "the live read resolved the stale mismatch, so nothing here parks for a human");
    }

    /// <summary>
    /// Task: a stacked child absorbs its parent's post-delivery churn safely. A parent whose own
    /// pull request was closed without merging stays Done forever, carrying the URL it always had,
    /// and can no longer reach even Delivered — so its branch is one nothing further arrives on.
    /// The child parks with the situation named rather than being retargeted or replayed onto it,
    /// and the rule is <c>TaskDependency.IsDeadForStackedChild</c> asked through
    /// <c>StackedEdgeRules</c>: the same rule assignment and the dependency resolver ask, so a dead
    /// parent cannot mean one thing before the child dispatches and another after.
    /// </summary>
    [Fact]
    public async Task A_parent_that_can_no_longer_deliver_parks_the_child_untouched()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        ForcePushTheParent(fixture);

        // The parent's own pull request, observed closed rather than merged — the one observation
        // that unmakes a Delivered reading.
        await using (IDocumentSession session = fixture.Store.LightweightSession())
        {
            session.Events.Append(fixture.ParentRunId, new PullRequestClosed(fixture.ParentRunId, Now, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty("there is nothing to retarget onto and nothing coming that changes that");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("can no longer reach even Delivered")
            .And.Contain("never delivered a pull request that can merge")
            .And.Contain("and then hand this one back with h9k pr resolve.");
        run.ParkedReason.Should().NotContain("h9k pr resolve for one whose own pull request closed unmerged",
            "a bare follow-up only pushes to the pull request that closed, so reopening it comes first");
        run.ParkedReason.Should().Contain("reopen that pull request first");
        run.ParkedReason.Should().Contain("does not move it onto another base",
            "a follow-up carries the base its previous run recorded, so handing this back after a hand "
            + "retarget brings this same park straight back — the park says so rather than naming a lever "
            + "that cannot clear it (independent pre-PR review, cycle 1, adversarial lens, by class sweep)");
        run.StackedOnBranch.Should().Be(fixture.ParentBranch,
            "nothing was moved, so the record still names the stack the human inherits");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.StackReplaysDispatched.Should().Be(0, "a dead parent is not something to spend rebase budget on");
    }

    /// <summary>
    /// The boundary is what git can see NOW, not only what dispatch recorded. A parent that
    /// advanced past the child's cut point, and a child that has since been brought onto that new
    /// head, leaves the recorded fork point naming a commit that is no longer the highest parent
    /// commit on the child's line — and a replay from there re-applies the parent's later commit
    /// onto the base, which is the duplication the boundary exists to prevent (independent pre-PR
    /// review, cycle 1, adversarial lens).
    /// </summary>
    [Fact]
    public async Task A_parent_that_advanced_before_merging_replays_from_its_own_head_not_the_stale_record()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);

        // The parent adds a second commit and pushes; the child is brought onto it, which is the
        // state that makes the recorded fork point stale rather than merely old.
        string advancedParentHead = AdvanceTheParent(fixture);
        RebaseChildOntoParent(fixture, advancedParentHead);

        // Both parent commits land on the base, as a rebase merge would put them there.
        Git(fixture.RepoPath, "checkout -q main");
        Git(fixture.RepoPath, $"-c user.name=Test -c user.email=t@t cherry-pick {fixture.ParentHeadCommit}");
        Git(fixture.RepoPath, $"-c user.name=Test -c user.email=t@t cherry-pick {advancedParentHead}");
        Git(fixture.RepoPath, "push -q origin main");
        await using (IDocumentSession session = fixture.Store.LightweightSession())
        {
            session.Events.Append(fixture.ParentRunId, new PullRequestMerged(fixture.ParentRunId, Now, Now));
            session.Events.Append(fixture.ParentRunId, new RunCompleted(fixture.ParentRunId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        await using IQuerySession query = fixture.Store.QuerySession();
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.StackReplayUpstreamCommit.Should().Be(advancedParentHead,
            "the parent's head is still contained in the child's branch, so it is the boundary — observed "
            + "directly rather than taken from a record that predates the parent's second commit");
        child.StackReplayUpstreamCommit.Should().NotBe(fixture.ParentHeadCommit,
            "replaying from the stale record would carry the parent's second commit onto the base as well");
    }

    /// <summary>
    /// The 2026-09-14 shape (task 450b9d84, origin of this feature's own fix): a merged parent whose
    /// exact head landed on the base branch (a fast-forward, or an ordinary merge commit — either
    /// preserves the parent's own SHA on the base, unlike GitHub's own "rebase and merge", which
    /// always gives the parent's commits new ones even when the branch was already current), the
    /// base branch then advancing PAST that head with a later, unrelated commit — another chain
    /// task's own merge, in the real incident —
    /// and the child already rebased onto that later tip, exactly as a fix session resolving an
    /// earlier park would leave it. The child's branch therefore contains both the parent's head AND
    /// the base's later tip, and nothing is left to REPLAY: choosing the parent's head as the
    /// boundary and replaying onto the base's tip would re-apply the base's own later commit back
    /// onto a branch that already has it, conflicting by construction rather than over anything this
    /// branch's own work actually disagrees with — the identical park PLAN.md kept reproducing every
    /// cycle before this fix.
    /// <para>
    /// The verdict is <see cref="StackedParentVerdict.ParentMergedAligned"/>, not plain
    /// <see cref="StackedParentVerdict.Aligned"/> (independent pre-PR review, cycle 1, conformance
    /// and adversarial lenses): the pull request's base still names the parent's branch, which is
    /// going away, and a plain Aligned here left nothing that ever retargeted it — this test
    /// originally asserted <c>inspector.Retargets.Should().BeEmpty()</c>, which encoded that defect
    /// rather than catching it.
    /// </para>
    /// </summary>
    [Fact]
    public async Task A_child_already_holding_its_merged_parents_head_and_the_bases_later_tip_is_retargeted_without_replaying()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);

        // The parent merges as a fast-forward, which is what preserves its head's exact commit
        // identity on the base — the shape that makes the parent's head reachable from the base's
        // own later history rather than only from a cherry-picked copy of it.
        Git(fixture.RepoPath, "checkout -q main");
        Git(fixture.RepoPath, $"merge -q --ff-only {fixture.ParentBranch}");
        Git(fixture.RepoPath, "push -q origin main");

        // The base moves further still — another task's own merge landing after this one, the same
        // shape #371 was in the real incident.
        File.WriteAllText(Path.Combine(fixture.RepoPath, "OTHER-TASK.md"), "another task's own merge\n");
        Git(fixture.RepoPath, "add -A");
        Git(fixture.RepoPath, "-c user.name=Test -c user.email=t@t commit -qm \"another task merged\"");
        Git(fixture.RepoPath, "push -q origin main");
        string baseTip = Git(fixture.RepoPath, "rev-parse HEAD").Trim();

        await using (IDocumentSession session = fixture.Store.LightweightSession())
        {
            session.Events.Append(fixture.ParentRunId, new PullRequestMerged(fixture.ParentRunId, Now, Now));
            session.Events.Append(fixture.ParentRunId, new RunCompleted(fixture.ParentRunId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // The fix session's own rebase: a plain rebase onto the base's tip, exactly what resolves an
        // earlier replay park by hand. Since the parent's head is a real ancestor of both the child's
        // branch and the base's tip now, git's own fork-point math lands this identically to
        // `rebase --onto baseTip parentHeadCommit` — the child keeps only its own commit, replayed
        // onto the base's later tip.
        Git(fixture.ChildWorktreePath, $"rebase -q {baseTip}");

        await using IQuerySession query = fixture.Store.QuerySession();
        ProjectDetails project = (await query.LoadAsync<ProjectDetails>(fixture.ProjectId, cts.Token))!;
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;

        StackedParentObservation observation = await new StackedParentWatch(
                fixture.Worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance)
            .ObserveAsync(query, project, StackedParentDeclaration.From(child), run, cts.Token);

        observation.Verdict.Should().Be(StackedParentVerdict.ParentMergedAligned,
            "the branch already sits on the base's own tip, so replaying the parent's head onto that same "
            + "tip would only re-apply a commit the branch already has, onto itself — but the pull request "
            + "still names the parent's branch, which is going away, so a retarget is still owed");
        observation.Detail.Should().Contain("already sits on").And.Contain("nothing to replay");
        observation.BoundaryCommit.Should().Be(baseTip,
            "everything up to and including the base's own tip already belongs to the parent's line, which "
            + "is what the retarget this verdict still owes records as its boundary");
        observation.OntoCommit.Should().BeEmpty("nothing was observed to replay, so no onto commit is named");

        // The same shape through the actual dispatch path: no replay is attempted, but the pull
        // request's base still moves off the parent's branch.
        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().Equal(["main"],
            "nothing here replays, but the pull request's base still names the parent's branch and has to "
            + "move off it, exactly as the ordinary ParentMerged path does");
        await using IQuerySession afterSweep = fixture.Store.QuerySession();
        RunDetails runAfterSweep = (await afterSweep.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        runAfterSweep.LastStackedRetargetSucceeded.Should().BeTrue();
        runAfterSweep.StackedOnBranch.Should().BeNull("the retarget clears the recorded parent base");
        runAfterSweep.State.Should().Be(RunState.Superseded,
            "the reopen hands the pull request to a no-op follow-up run — the only path left that ever "
            + "moves this run's own recorded fork point onto the base, now that the retarget has "
            + "moved it off the parent's branch (independent pre-PR review, cycle 1, adversarial lens)");

        TaskAggregate childAfterSweep =
            (await afterSweep.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        childAfterSweep.State.Should().Be(TaskState.Queued, "the no-op replay flows through the standard dispatch pipeline");
        childAfterSweep.FollowUpKind.Should().Be(FollowUpKind.StackReplay);
        childAfterSweep.StackReplayUpstreamCommit.Should().Be(baseTip,
            "there is nothing to replay, so upstream and onto both name the base tip this child already holds");
        childAfterSweep.StackReplayOntoCommit.Should().Be(baseTip);
        childAfterSweep.StackReplaysDispatched.Should().Be(1,
            "the retarget alone would leave this run's recorded fork point at the parent's old head forever, "
            + "so the no-op follow-up that moves it does spend one unit of the rebase budget, even though "
            + "nothing here was owed to replay");
    }

    /// <summary>
    /// The sibling shape one base commit further on (independent pre-PR review, cycle 1, conformance
    /// and adversarial lenses): a fix session rebases the child onto the base's tip at time T, and
    /// before the next look, the base moves again to T+1. The child no longer holds the base's
    /// CURRENT tip, so the exact-tip check above does not fire — but the boundary still must not fall
    /// back to the parent's own head, because the child's line, by way of the base commit it was
    /// rebased onto, already carries the base's own commit between the parent's head and T. Replaying
    /// from the parent's head onto T+1 would re-apply that commit right back onto itself — the same
    /// conflict-by-construction the exact-tip check exists to rule out, reproduced in a throwaway
    /// repository under /tmp by both review lenses before this fix. The correct boundary is T, the
    /// furthest point on the base's own line this branch already contains.
    /// </summary>
    [Fact]
    public async Task A_child_rebased_onto_an_earlier_base_tip_replays_from_that_tip_not_the_parents_head()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);

        // The parent merges as a fast-forward, so its head becomes reachable from the base's own
        // later history rather than only from a cherry-picked copy of it.
        Git(fixture.RepoPath, "checkout -q main");
        Git(fixture.RepoPath, $"merge -q --ff-only {fixture.ParentBranch}");
        Git(fixture.RepoPath, "push -q origin main");

        // The base gains one commit, and the child — a fix session resolving an earlier park, or an
        // earlier replay that already landed — is rebased onto it.
        File.WriteAllText(Path.Combine(fixture.RepoPath, "FIRST-OTHER-TASK.md"), "the first other task's merge\n");
        Git(fixture.RepoPath, "add -A");
        Git(fixture.RepoPath, "-c user.name=Test -c user.email=t@t commit -qm \"the first other task merged\"");
        Git(fixture.RepoPath, "push -q origin main");
        string earlierBaseTip = Git(fixture.RepoPath, "rev-parse HEAD").Trim();
        Git(fixture.ChildWorktreePath, $"rebase -q {earlierBaseTip}");

        // The base gains a SECOND commit after that rebase — the shape one cycle further on than the
        // sibling test above, where the base does not move again once the child is rebased onto it.
        File.WriteAllText(Path.Combine(fixture.RepoPath, "SECOND-OTHER-TASK.md"), "a second other task's merge\n");
        Git(fixture.RepoPath, "add -A");
        Git(fixture.RepoPath, "-c user.name=Test -c user.email=t@t commit -qm \"a second other task merged\"");
        Git(fixture.RepoPath, "push -q origin main");
        string laterBaseTip = Git(fixture.RepoPath, "rev-parse HEAD").Trim();

        await using (IDocumentSession session = fixture.Store.LightweightSession())
        {
            session.Events.Append(fixture.ParentRunId, new PullRequestMerged(fixture.ParentRunId, Now, Now));
            session.Events.Append(fixture.ParentRunId, new RunCompleted(fixture.ParentRunId, Now));
            await session.SaveChangesAsync(cts.Token);
        }

        await using IQuerySession query = fixture.Store.QuerySession();
        ProjectDetails project = (await query.LoadAsync<ProjectDetails>(fixture.ProjectId, cts.Token))!;
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;

        StackedParentObservation observation = await new StackedParentWatch(
                fixture.Worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance)
            .ObserveAsync(query, project, StackedParentDeclaration.From(child), run, cts.Token);

        observation.Verdict.Should().Be(StackedParentVerdict.ParentMerged,
            "the child does not hold the base's current tip, so a replay is still owed");
        observation.BoundaryCommit.Should().Be(earlierBaseTip,
            "the child already carries the base's own commits up to the tip it was rebased onto — falling "
            + "back to the parent's own head would replay that base commit right back onto itself");
        observation.BoundaryCommit.Should().NotBe(fixture.ParentHeadCommit,
            "the parent's own head is no longer the highest parent-line commit this branch holds");
        observation.OntoCommit.Should().Be(laterBaseTip, "the replay lands on the base's freshly observed tip");

        // The same shape through the actual dispatch path: the replay's own recorded boundary has to
        // agree, or the mechanical rebase it drives repeats the identical conflict.
        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        await using IQuerySession afterSweep = fixture.Store.QuerySession();
        TaskAggregate childAfterSweep =
            (await afterSweep.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        childAfterSweep.StackReplayUpstreamCommit.Should().Be(earlierBaseTip);
        childAfterSweep.StackReplayOntoCommit.Should().Be(laterBaseTip);
    }

    /// <summary>
    /// The sibling shape the sibling test above cannot reach: there, the parent merges as a
    /// fast-forward, so its exact head stays reachable from the base's own later history and
    /// <c>childHoldsParentHead</c> is true throughout. GitHub's own "rebase and merge" — the
    /// platform's own merge method (<c>GitHubPullRequestInspector.cs</c>) — never does that: it
    /// always gives the parent's commits new SHAs on the base, even when the branch was already
    /// current, so the parent's own head is never again reachable from the base at all once it
    /// merges, and git's own already-applied-patch detection drops the child's copy of the parent's
    /// commit the moment the child is rebased past it. A child already carried past that first base
    /// tip therefore has no exact-SHA copy of the parent's head left to vouch for a further advance
    /// when the base moves again — only this run's own recorded fork point does, once it is moved
    /// to that first tip exactly as a landed replay (ReviewEngine's own stacked checkpoint, or a
    /// closeout-dispatched follow-up run) always records it. Gated on <c>childHoldsParentHead</c>
    /// alone, every sweep after the second base move fell back to a stale, no-longer-contained
    /// record and answered Unobservable forever: no retarget, no park, a pull request stuck off the
    /// merge bar with nothing but an Information log to show for it (independent pre-PR review,
    /// cycle 1, adversarial lens).
    /// </summary>
    [Fact]
    public async Task A_child_carried_past_a_rebase_merged_parent_replays_from_the_advanced_tip_when_the_base_moves_again()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);

        // The parent merges exactly as GitHub's own "rebase and merge" lands it — replayed onto
        // main under a brand-new SHA (MergeTheParentAsync's own doc) — so the parent's original
        // head is never reachable from main at all, unlike a fast-forward or an ordinary merge
        // commit.
        await MergeTheParentAsync(fixture, cts.Token);
        string firstBaseTip = Git(fixture.RepoPath, "rev-parse HEAD").Trim();

        // The child already carried past it once — a landed replay, recorded on this run's own
        // stream exactly as ReviewEngine's own stacked checkpoint records it. Git's own
        // already-applied-patch detection drops the child's copy of the parent's commit in the same
        // rebase, since the cherry-picked one on main is patch-identical to it — the child keeps
        // only its own commit, on top of the base's first tip.
        Git(fixture.ChildWorktreePath, $"rebase -q {firstBaseTip}");
        await using (IDocumentSession session = fixture.Store.LightweightSession())
        {
            session.Events.Append(fixture.ChildRunId, new RunRebasedOntoBase(
                fixture.ChildRunId, fixture.ParentHeadCommit, firstBaseTip, false, false,
                "test setup: carried past the rebase-merged parent's first base tip", Now));
            await session.SaveChangesAsync(cts.Token);
        }

        // The base advances again — another task's own merge, landing after the child was already
        // carried onto the first tip. The child does not hold this later tip, so a replay is still
        // owed — the same shape the fast-forward sibling test above proves, just without an
        // exact-SHA copy of the parent's head left anywhere to fall back on.
        Git(fixture.RepoPath, "checkout -q main");
        File.WriteAllText(Path.Combine(fixture.RepoPath, "OTHER-TASK.md"), "another task's own merge\n");
        Git(fixture.RepoPath, "add -A");
        Git(fixture.RepoPath, "-c user.name=Test -c user.email=t@t commit -qm \"another task merged\"");
        Git(fixture.RepoPath, "push -q origin main");
        string secondBaseTip = Git(fixture.RepoPath, "rev-parse HEAD").Trim();

        await using IQuerySession query = fixture.Store.QuerySession();
        ProjectDetails project = (await query.LoadAsync<ProjectDetails>(fixture.ProjectId, cts.Token))!;
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.BaseCommit.Should().Be(firstBaseTip, "the setup above recorded the landed replay's own onto commit");

        StackedParentObservation observation = await new StackedParentWatch(
                fixture.Worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance)
            .ObserveAsync(query, project, StackedParentDeclaration.From(child), run, cts.Token);

        observation.Verdict.Should().Be(StackedParentVerdict.ParentMerged,
            "the child does not hold the base's current tip, so a replay is still owed");
        observation.BoundaryCommit.Should().Be(firstBaseTip,
            "the child already carries the base's own commits up to the tip it was rebased onto — this run's "
            + "own recorded fork point, since no exact-SHA copy of the parent's (rewritten) head survives to "
            + "vouch for it instead — falling back to the parent's own stale head would replay that base "
            + "commit right back onto itself");
        observation.BoundaryCommit.Should().NotBe(fixture.ParentHeadCommit,
            "the parent's own head was never reachable from the base at all once a rebase merge landed it "
            + "under a new SHA, so it must never be chosen as the boundary here");
        observation.OntoCommit.Should().Be(secondBaseTip, "the replay lands on the base's freshly observed tip");

        // The same shape through the actual dispatch path: before this fix, the fallback to a
        // stale, no-longer-contained record answered Unobservable forever — no retarget, no park,
        // and a pull request stuck off the merge bar with nothing but an Information log to show
        // for it.
        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().Equal(["main"]);
        await using IQuerySession afterSweep = fixture.Store.QuerySession();
        TaskAggregate childAfterSweep =
            (await afterSweep.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        childAfterSweep.StackReplayUpstreamCommit.Should().Be(firstBaseTip);
        childAfterSweep.StackReplayOntoCommit.Should().Be(secondBaseTip);
    }

    /// <summary>
    /// The sibling shape one step further on from the test above (independent pre-PR review, cycle
    /// 1, conformance lens): there, ReviewEngine's own checkpoint recorded the landed replay's onto
    /// commit as this run's own fork point, and the advance-boundary check trusts that record. Here
    /// nothing ever updates it — a fix session's own hand rebase onto the rebase-merged parent's base
    /// tip (the <c>rebase-onto-main</c> skill, or a human) moves the branch without appending a
    /// <see cref="RunRebasedOntoBase"/> of its own, so <c>RunDetails.BaseCommit</c> stays exactly what
    /// <c>RunDispatched</c> recorded at cut time — the parent's own original head, which the
    /// rebase-merged base's own already-applied-patch detection just dropped from this branch
    /// entirely. Falling back to that stale record fails the boundary-held check outright: neither it
    /// nor the parent's own (never reachable) head is something this branch still holds, so the
    /// sweep before this fix answered Unobservable forever, the pull request never retargeted, and no
    /// park ever told a human either — task 6189c968's own reparking-once-a-fix-lands corner.
    /// </summary>
    [Fact]
    public async Task A_child_hand_rebased_onto_a_rebase_merged_parent_without_a_recorded_fork_point_still_advances_when_the_base_moves_again()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);

        // The parent merges exactly as GitHub's own "rebase and merge" lands it, so its original head
        // is never again reachable from main at all.
        await MergeTheParentAsync(fixture, cts.Token);
        string firstBaseTip = Git(fixture.RepoPath, "rev-parse HEAD").Trim();

        // The fix session's own hand rebase onto that tip — no RunRebasedOntoBase of its own, so this
        // run's recorded fork point stays exactly what RunDispatched wrote at cut time: the parent's
        // own original head, which git's already-applied-patch detection just dropped from this
        // branch in the same rebase (MergeTheParentAsync's own doc).
        Git(fixture.ChildWorktreePath, $"rebase -q {firstBaseTip}");

        await using IQuerySession preSweepQuery = fixture.Store.QuerySession();
        RunDetails preSweepRun = (await preSweepQuery.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        preSweepRun.BaseCommit.Should().Be(fixture.ParentHeadCommit,
            "nothing on this run's own stream ever recorded the hand rebase — the gap this test is about");

        // The base advances again — another task's own merge, landing after the hand rebase above.
        Git(fixture.RepoPath, "checkout -q main");
        File.WriteAllText(Path.Combine(fixture.RepoPath, "OTHER-TASK.md"), "another task's own merge\n");
        Git(fixture.RepoPath, "add -A");
        Git(fixture.RepoPath, "-c user.name=Test -c user.email=t@t commit -qm \"another task merged\"");
        Git(fixture.RepoPath, "push -q origin main");
        string secondBaseTip = Git(fixture.RepoPath, "rev-parse HEAD").Trim();

        await using IQuerySession query = fixture.Store.QuerySession();
        ProjectDetails project = (await query.LoadAsync<ProjectDetails>(fixture.ProjectId, cts.Token))!;
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;

        StackedParentObservation observation = await new StackedParentWatch(
                fixture.Worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance)
            .ObserveAsync(query, project, StackedParentDeclaration.From(child), run, cts.Token);

        observation.Verdict.Should().Be(StackedParentVerdict.ParentMerged,
            "the child does not hold the base's current tip, so a replay is still owed");
        observation.BoundaryCommit.Should().Be(firstBaseTip,
            "the child's own history still proves it was carried onto the base's own line, even with no "
            + "record to trust — a point strictly past where the parent's branch itself forked from the "
            + "base can only have been reached by an actual rebase onto it");
        observation.OntoCommit.Should().Be(secondBaseTip, "the replay lands on the base's freshly observed tip");

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().Equal(["main"],
            "the fix this test is about is exactly what lets this sweep answer at all, rather than "
            + "Unobservable forever with no retarget and no park");
        await using IQuerySession afterSweep = fixture.Store.QuerySession();
        TaskAggregate childAfterSweep =
            (await afterSweep.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        childAfterSweep.StackReplayUpstreamCommit.Should().Be(firstBaseTip);
        childAfterSweep.StackReplayOntoCommit.Should().Be(secondBaseTip);
    }

    /// <summary>
    /// Nothing moves the pull request's base unless the replay is actually going to be dispatched.
    /// The lifetime automatic-closeout ceiling still applies to a stacked child (it is the runaway
    /// backstop only h9k pr resolve lifts), and a park landing AFTER the retarget would leave a
    /// human a pull request aimed at the project's base still carrying the parent's duplicated
    /// commits, with no dispatch coming (independent pre-PR review, cycle 1, adversarial lens).
    /// </summary>
    [Fact]
    public async Task A_child_past_its_lifetime_ceiling_parks_without_retargeting()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);
        await MergeTheParentAsync(fixture, cts.Token);

        FakeStackedInspector inspector = new();
        await NewEngine(fixture, inspector, maxAutomaticCloseoutRuns: 0).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty(
            "the park verdict is asked before the provider write, so the base is never moved for a replay "
            + "that is not going to be dispatched");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("lifetime automatic closeout budget spent");
        run.StackedOnBranch.Should().Be(fixture.ParentBranch, "the stack is left coherent for a human");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.StackReplaysDispatched.Should().Be(0, "nothing was dispatched, so nothing was spent");
    }

    /// <summary>
    /// A stacked child with an ordinary obstruction of its own is unaffected: the stacked check is a
    /// no-op unless the parent actually moved, so failing checks still take the ordinary lap.
    /// </summary>
    [Fact]
    public async Task A_stacked_child_with_failing_checks_still_takes_its_ordinary_lap()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        StackedFixture fixture = await SeedAsync(cts.Token);

        FakeStackedInspector inspector = new()
        {
            Snapshot = FakeStackedInspector.Quiet() with { FailingChecks = ["build (windows-latest)"] },
        };
        await NewEngine(fixture, inspector).PollOnceAsync(cts.Token);

        await using IQuerySession query = fixture.Store.QuerySession();
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.FollowUpKind.Should().Be(FollowUpKind.FailingChecks);
        child.CloseoutAttempts.Should().Be(1, "this obstruction IS the child's own");
        child.StackReplaysDispatched.Should().Be(0);
    }

    /// <summary>Everything one stacked pair needs: a real repository, both branches pushed, both tasks seeded.</summary>
    private sealed record StackedFixture(
        DocumentStore Store,
        NodeContext Node,
        GitWorktreeManager Worktrees,
        string OriginPath,
        string RepoPath,
        Guid ProjectId,
        Guid ParentTaskId,
        Guid ParentRunId,
        string ParentBranch,
        string ParentWorktreePath,
        string ParentHeadCommit,
        string BaseCommit,
        Guid ChildTaskId,
        Guid ChildRunId,
        string ChildBranch,
        string ChildWorktreePath);

    private CloseoutEngine NewEngine(
        StackedFixture fixture, FakeStackedInspector inspector, int maxStackReplayRuns = 12,
        int maxAutomaticCloseoutRuns = 6, IRemoteParentReader? remoteParents = null) =>
        new(fixture.Store, fixture.Node, new DaemonConnection(postgres.ConnectionString), inspector,
            fixture.Worktrees,
            new StackedParentWatch(
                fixture.Worktrees, remoteParents ?? new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance),
            RecordingProcessRunner.Succeeding(string.Empty).Runner,
            FakeJiraRequester.NeverInvoked(),
            Options.Create(new DaemonOptions
            {
                MaxStackReplayRuns = maxStackReplayRuns,
                // Zero in one test, which is how the ordering of the retarget against the park is
                // proved: the ceiling is a knob, and a spent one has to stop the sweep before the
                // provider write rather than after it.
                MaxAutomaticCloseoutRuns = maxAutomaticCloseoutRuns,
            }),
            NullLogger<CloseoutEngine>.Instance);

    /// <summary>
    /// The parent's merge, as a rebase merge lands it: its commit is replayed onto the base under a
    /// NEW sha, which is exactly why the child's replay has to drop the parent's own copies rather
    /// than rebase plainly onto the base. Cherry-picked with <c>-x</c> rather than plainly, so the
    /// landed commit's message carries a trailer the original does not: a plain cherry-pick run this
    /// fast keeps every other field identical to the original (same tree, same parent, same author
    /// date), and git hashes a commit from its content — a committer timestamp landing in the same
    /// wall-clock second as the original reproduces its EXACT sha rather than a new one, silently
    /// defeating the whole scenario this fixture exists to set up (observed on PR #380's own CI run,
    /// ubuntu-latest, 2026-09-15: fast enough there for the two to collide, not on every host).
    /// </summary>
    private async Task MergeTheParentAsync(StackedFixture fixture, CancellationToken cancellationToken)
    {
        Git(fixture.RepoPath, "checkout -q main");
        Git(fixture.RepoPath, $"-c user.name=Test -c user.email=t@t cherry-pick -x {fixture.ParentHeadCommit}");
        Git(fixture.RepoPath, "push -q origin main");

        await using IDocumentSession session = fixture.Store.LightweightSession();
        session.Events.Append(fixture.ParentRunId, new PullRequestMerged(fixture.ParentRunId, Now, Now));
        session.Events.Append(fixture.ParentRunId, new RunCompleted(fixture.ParentRunId, Now));
        await session.SaveChangesAsync(cancellationToken);
    }

    private const string ProjectRepository = "https://github.com/x/y";

    private const string ParentPullRequestInProjectRepository = "https://github.com/x/y/pull/7";

    /// <summary>
    /// The parent's merge as a review lap the merge ended before it pushed leaves it: the merge
    /// lands on the base as <see cref="MergeTheParentAsync"/> lands it, but the parent's current run
    /// is a follow-up with no pull request event of its own, and the parent task's link is
    /// <paramref name="parentTaskLink"/>.
    /// </summary>
    private async Task MergeTheParentThroughANumberlessFollowUpAsync(
        StackedFixture fixture, string parentTaskLink, CancellationToken cancellationToken)
    {
        Git(fixture.RepoPath, "checkout -q main");
        Git(fixture.RepoPath, $"-c user.name=Test -c user.email=t@t cherry-pick -x {fixture.ParentHeadCommit}");
        Git(fixture.RepoPath, "push -q origin main");

        await using IDocumentSession session = fixture.Store.LightweightSession();
        TaskAggregate parent =
            (await session.Events.AggregateStreamAsync<TaskAggregate>(fixture.ParentTaskId, token: cancellationToken))!;
        TaskReopened reopened = TaskDecider.Reopen(
            parent, fixture.ParentRunId, fixture.ParentBranch, "review feedback", FollowUpKind.ReviewFeedback,
            automatic: true, Now, fixture.Node.OwnerId);
        parent.Apply(reopened);
        TaskClaimed claimed = TaskDecider.Claim(parent, fixture.Node.NodeId, fixture.Node.OwnerId, DomainId.New(), Now);
        parent.Apply(claimed);
        Guid followUpRunId = parent.CurrentRunId!.Value;
        TaskCompleted completed = TaskDecider.Complete(parent, followUpRunId, parentTaskLink, Now);
        session.Events.Append(fixture.ParentTaskId, reopened, claimed, completed);

        session.Events.Append(fixture.ParentRunId, new RunSuperseded(fixture.ParentRunId, 2, Now));
        session.Events.StartStream<RunAggregate>(followUpRunId,
            new RunDispatched(followUpRunId, fixture.ParentTaskId, fixture.Node.NodeId, fixture.Node.OwnerId,
                parent.LeaseGeneration, DomainId.New(), Path.GetTempPath(), fixture.ParentBranch,
                ExecutorMode.Subscription, Now, BaseBranch: string.Empty, BaseCommit: fixture.BaseCommit),
            new AgentSessionCompleted(followUpRunId, Now),
            new VerificationPassed(followUpRunId, Now),
            new PullRequestMerged(followUpRunId, Now, Now),
            new RunCompleted(followUpRunId, Now));
        await session.SaveChangesAsync(cancellationToken);
    }

    private static void DeleteTheParentBranchOnOrigin(StackedFixture fixture)
    {
        Git(fixture.OriginPath, $"update-ref -d refs/heads/{fixture.ParentBranch}");
        Git(fixture.RepoPath, "fetch --prune -q origin");
    }

    private static async Task<StackedParentObservation> ObserveDirectlyAsync(
        StackedFixture fixture, CancellationToken cancellationToken, ProcessRunner? gitHubProcessRunner = null)
    {
        await using IQuerySession query = fixture.Store.QuerySession();
        ProjectDetails project = (await query.LoadAsync<ProjectDetails>(fixture.ProjectId, cancellationToken))!;
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cancellationToken))!;
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cancellationToken))!;
        TaskListItem parentTask = (await query.LoadAsync<TaskListItem>(fixture.ParentTaskId, cancellationToken))!;
        RunDetails parentRun = (await query.LoadAsync<RunDetails>(parentTask.CurrentRunId!.Value, cancellationToken))!;
        parentRun.PullRequestNumber.Should().BeNull("the parent's current run carries no number of its own in this shape");

        return await new StackedParentWatch(
                fixture.Worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance,
                gitHubProcessRunner: gitHubProcessRunner)
            .ObserveAsync(query, project, StackedParentDeclaration.From(child), run, cancellationToken);
    }

    /// <summary>
    /// The parent's merge as the semi-linear method lands it: a real merge commit on the base, so
    /// the parent's own commit keeps its SHA there. Returns the merge commit.
    /// </summary>
    private async Task<string> MergeTheParentWithAMergeCommitAsync(StackedFixture fixture, CancellationToken cancellationToken)
    {
        Git(fixture.RepoPath, "checkout -q main");
        Git(fixture.RepoPath,
            $"-c user.name=Test -c user.email=t@t merge -q --no-ff {fixture.ParentHeadCommit} -m \"Parent slice (#7)\"");
        Git(fixture.RepoPath, "push -q origin main");
        string mergeCommit = Git(fixture.RepoPath, "rev-parse HEAD").Trim();

        await using IDocumentSession session = fixture.Store.LightweightSession();
        session.Events.Append(fixture.ParentRunId, new PullRequestMerged(fixture.ParentRunId, Now, Now));
        session.Events.Append(fixture.ParentRunId, new RunCompleted(fixture.ParentRunId, Now));
        await session.SaveChangesAsync(cancellationToken);
        return mergeCommit;
    }

    /// <summary>
    /// The parent's merge as the squash method lands it: every parent commit collapsed into one
    /// new commit on the base, so none of the parent's own SHAs is reachable from it. Returns the
    /// squashed commit.
    /// </summary>
    private async Task<string> SquashMergeTheParentAsync(StackedFixture fixture, CancellationToken cancellationToken)
    {
        Git(fixture.RepoPath, "checkout -q main");
        Git(fixture.RepoPath, $"merge -q --squash {fixture.ParentHeadCommit}");
        Git(fixture.RepoPath, "-c user.name=Test -c user.email=t@t commit -qm \"Parent slice (#7)\"");
        Git(fixture.RepoPath, "push -q origin main");
        string squashCommit = Git(fixture.RepoPath, "rev-parse HEAD").Trim();

        await using IDocumentSession session = fixture.Store.LightweightSession();
        session.Events.Append(fixture.ParentRunId, new PullRequestMerged(fixture.ParentRunId, Now, Now));
        session.Events.Append(fixture.ParentRunId, new RunCompleted(fixture.ParentRunId, Now));
        await session.SaveChangesAsync(cancellationToken);
        return squashCommit;
    }

    /// <summary>
    /// The parent adds a second commit on top of the one the child was cut from and pushes it —
    /// an ordinary follow-up landing new work, no rewrite, so the child's own copy of the parent's
    /// first commit is untouched. The counterpart to <see cref="ForcePushTheParent"/>, and the
    /// reason ParentMoved's own account never claims a force-push it did not observe: an appended
    /// commit reaches that verdict identically. Done in the parent run's own retained worktree,
    /// which is where the real thing happens too and, incidentally, the only place git will check
    /// that branch out (it is already checked out there).
    /// </summary>
    private static string AdvanceTheParent(StackedFixture fixture)
    {
        string parentWorktree = fixture.ParentWorktreePath;
        File.WriteAllText(Path.Combine(parentWorktree, "PARENT-MORE.md"), "parent slice, second commit\n");
        Git(parentWorktree, "add -A");
        Git(parentWorktree, "-c user.name=Test -c user.email=t@t commit -qm \"parent slice, continued\"");
        Git(parentWorktree, $"push -q origin {fixture.ParentBranch}");
        return Git(parentWorktree, "rev-parse HEAD").Trim();
    }

    /// <summary>
    /// The child brought onto its parent's new head — which is what makes its dispatch-time fork
    /// point stale: the branch now contains a parent commit later than the one recorded.
    /// </summary>
    private static void RebaseChildOntoParent(StackedFixture fixture, string parentHead)
    {
        string childWorktree = fixture.ChildWorktreePath;
        Git(childWorktree, "fetch -q origin");
        Git(childWorktree, $"rebase -q {parentHead}");
        Git(childWorktree, $"push -q --force origin {fixture.ChildBranch}");
    }

    private static string ForcePushTheParent(StackedFixture fixture)
    {
        string parentWorktree = fixture.ParentWorktreePath;
        Git(parentWorktree, $"reset --hard {fixture.BaseCommit}");
        File.WriteAllText(Path.Combine(parentWorktree, "PARENT.md"), "parent slice, with review fixes folded in\n");
        Git(parentWorktree, "add -A");
        Git(parentWorktree, "-c user.name=Test -c user.email=t@t commit -qm \"parent slice\"");
        Git(parentWorktree, $"push -q --force origin {fixture.ParentBranch}");
        return Git(parentWorktree, "rev-parse HEAD").Trim();
    }

    /// <summary>
    /// <paramref name="parentBaseBranch"/> is what the PARENT's own run records as its base, blank
    /// (the project's own) for every test but the mid-stack one: a parent that is itself stacked
    /// merges into its own parent's branch rather than into the project's base, and the child's
    /// retarget cannot be aimed at the project's base from there. <paramref name="parentCommits"/>
    /// past the first each rewrite PARENT.md, so re-applying an earlier parent commit onto a base
    /// that already holds the final file conflicts rather than passing silently.
    /// </summary>
    private async Task<StackedFixture> SeedAsync(
        CancellationToken cancellationToken, bool childPreApproved = false, int priorStackReplays = 0,
        string parentBaseBranch = "", int parentCommits = 1, Uri? repositoryUrl = null)
    {
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cancellationToken);
        GitWorktreeManager worktrees = new(NullLogger<GitWorktreeManager>.Instance);

        Directory.CreateDirectory(_root);
        string originPath = Path.Combine(_root, $"origin-{Guid.NewGuid():N}.git");
        string repoPath = Path.Combine(_root, $"repo-{Guid.NewGuid():N}");
        Git(_root, $"init --bare -b main \"{originPath}\"");
        Git(_root, $"clone \"{originPath}\" \"{repoPath}\"");
        File.WriteAllText(Path.Combine(repoPath, "README.md"), "# stacked test\n");
        Git(repoPath, "add -A");
        Git(repoPath, "-c user.name=Test -c user.email=t@t commit -qm init");
        Git(repoPath, "push -q origin main");
        string baseCommit = Git(repoPath, "rev-parse HEAD").Trim();

        Guid projectId = DomainId.New();
        Guid ownerId = node.OwnerId;
        Guid parentTaskId = DomainId.New();
        Guid childTaskId = DomainId.New();

        // The parent branch, cut from main and pushed — Delivered.
        Worktree parent = await worktrees.CreateAsync(
            new WorktreeRequest(
                repoPath, "main", parentTaskId, DomainId.New(), "Parent slice",
                BranchNameTemplate.Default, ExternalReference: null),
            cancellationToken);
        File.WriteAllText(Path.Combine(parent.Path, "PARENT.md"), "parent slice\n");
        Git(parent.Path, "add -A");
        Git(parent.Path, "-c user.name=Test -c user.email=t@t commit -qm \"parent slice\"");
        for (int part = 2; part <= parentCommits; part++)
        {
            File.WriteAllText(Path.Combine(parent.Path, "PARENT.md"), $"parent slice, part {part}\n");
            Git(parent.Path, "add -A");
            Git(parent.Path, $"-c user.name=Test -c user.email=t@t commit -qm \"parent slice, part {part}\"");
        }

        Git(parent.Path, $"push -q origin {parent.Branch}");
        string parentHeadCommit = Git(parent.Path, "rev-parse HEAD").Trim();

        // The child branch, cut from the PARENT's branch rather than main — which is the whole
        // point: its own commit sits on top of the parent's.
        Worktree child = await worktrees.CreateAsync(
            new WorktreeRequest(
                repoPath, parent.Branch, childTaskId, DomainId.New(), "Child slice",
                BranchNameTemplate.Default, ExternalReference: null),
            cancellationToken);
        File.WriteAllText(Path.Combine(child.Path, "CHILD.md"), "child slice\n");
        Git(child.Path, "add -A");
        Git(child.Path, "-c user.name=Test -c user.email=t@t commit -qm \"child slice\"");
        Git(child.Path, $"push -q origin {child.Branch}");

        await using IDocumentSession session = store.LightweightSession();

        Guid parentRunId = SeedDeliveredTask(
            session, node, projectId, parentTaskId, "Parent slice", parent.Branch,
            "https://github.com/x/y/pull/7", FakeStackedInspector.ParentNumber, stackedOn: null,
            preApproved: false, baseBranch: parentBaseBranch, baseCommit: baseCommit, priorStackReplays: 0);

        // The child's own recorded fork point IS the parent's head at the cut — which is what
        // GitWorktreeManager.CreateAsync observes and RunDispatched freezes, and what the replay
        // needs as its boundary. Seeded rather than left blank precisely because a blank one is
        // (correctly) unobservable, and this fixture is about the observable case.
        Guid childRunId = SeedDeliveredTask(
            session, node, projectId, childTaskId, "Child slice", child.Branch,
            ChildPullRequest, FakeStackedInspector.ChildNumber, stackedOn: parentTaskId,
            preApproved: childPreApproved, baseBranch: parent.Branch, baseCommit: parentHeadCommit,
            priorStackReplays: priorStackReplays);

        var registered = Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Register(
            projectId, ownerId, DomainId.New(), $"stacked-{childTaskId:N}", repoPath, repositoryUrl, "main", Now);
        session.Events.StartStream<ProjectAggregate>(registered.Id, registered);

        await session.SaveChangesAsync(cancellationToken);

        return new StackedFixture(
            store, node, worktrees, originPath, repoPath, projectId,
            parentTaskId, parentRunId, parent.Branch, parent.Path, parentHeadCommit, baseCommit,
            childTaskId, childRunId, child.Branch, child.Path);
    }

    /// <summary>
    /// One task at the top of the closeout phase: added, published, assigned, claimed, completed
    /// onto a pull request, with its run AwaitingReview and its recorded base branch set.
    /// <paramref name="priorStackReplays"/> seeds already-spent rebase budget as real reopen →
    /// claim → complete cycles, the same way the ordinary closeout seed spends the lifetime one.
    /// </summary>
    private static Guid SeedDeliveredTask(
        IDocumentSession session,
        NodeContext node,
        Guid projectId,
        Guid taskId,
        string objective,
        string branch,
        string pullRequestUrl,
        int pullRequestNumber,
        Guid? stackedOn,
        bool preApproved,
        string baseBranch,
        string baseCommit,
        int priorStackReplays)
    {
        Guid ownerId = node.OwnerId;
        // A stacked child's parent is also a blocked-by edge (the invariant the decider enforces),
        // and it is already Delivered here, so the assignment lands the child Queued.
        TaskDependencyGraph graph = stackedOn is { } parentId
            ? new([new TaskDependency(
                parentId, "Parent slice", TaskState.Done, IsClosedOut: false, RunState.AwaitingReview,
                "https://github.com/x/y/pull/7", TaskType.Feature, [])])
            : TaskDependencyGraph.Empty;

        (TaskAggregate task, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(
                taskId, projectId, objective, ["it works"], TaskType.Feature, null, null, null, Now, ownerId,
                blockedBy: stackedOn is { } id ? [id] : [], stackedOnTaskId: stackedOn),
            ownerId, Now, graph);
        List<object> taskEvents = [.. lifecycle];

        if (preApproved)
        {
            TaskPreApprovedSet set = TaskDecider.SetPreApproved(
                task, PreApprovalMode.On, Now, ownerId, taskClosedOut: false);
            task.Apply(set);
            taskEvents.Add(set);
        }

        TaskClaimed claimed = TaskDecider.Claim(task, node.NodeId, ownerId, DomainId.New(), Now);
        task.Apply(claimed);
        taskEvents.Add(claimed);
        TaskCompleted completed = TaskDecider.Complete(task, task.CurrentRunId!.Value, pullRequestUrl, Now);
        task.Apply(completed);
        taskEvents.Add(completed);

        List<Guid> superseded = [];
        for (int i = 0; i < priorStackReplays; i++)
        {
            superseded.Add(task.CurrentRunId!.Value);
            TaskReopened reopened = TaskDecider.Reopen(
                task, task.CurrentRunId!.Value, branch, "the parent moved", FollowUpKind.StackReplay,
                automatic: true, Now, ownerId,
                stackReplayUpstreamCommit: $"deadbee{i}", stackReplayOntoCommit: $"cafe111{i}");
            task.Apply(reopened);
            taskEvents.Add(reopened);
            TaskClaimed reclaimed = TaskDecider.Claim(task, node.NodeId, ownerId, DomainId.New(), Now);
            task.Apply(reclaimed);
            taskEvents.Add(reclaimed);
            TaskCompleted recompleted = TaskDecider.Complete(task, task.CurrentRunId!.Value, pullRequestUrl, Now);
            task.Apply(recompleted);
            taskEvents.Add(recompleted);
        }

        Guid runId = task.CurrentRunId!.Value;
        session.Events.StartStream<TaskAggregate>(taskId, [.. taskEvents]);

        for (int i = 0; i < superseded.Count; i++)
        {
            DateTimeOffset dispatchedAt = Now.AddMinutes(-10 * (superseded.Count - i));
            session.Events.StartStream<RunAggregate>(superseded[i],
                new RunDispatched(superseded[i], taskId, node.NodeId, ownerId, i + 1, DomainId.New(),
                    Path.GetTempPath(), branch, ExecutorMode.Subscription, dispatchedAt, BaseBranch: baseBranch, BaseCommit: baseCommit),
                new AgentSessionCompleted(superseded[i], dispatchedAt),
                new VerificationPassed(superseded[i], dispatchedAt),
                new PullRequestOpened(superseded[i], pullRequestUrl, pullRequestNumber, dispatchedAt),
                new RunSuperseded(superseded[i], i + 2, dispatchedAt));
        }

        session.Events.StartStream<RunAggregate>(runId,
            new RunDispatched(runId, taskId, node.NodeId, ownerId, task.LeaseGeneration, DomainId.New(),
                Path.GetTempPath(), branch, ExecutorMode.Subscription, Now, BaseBranch: baseBranch, BaseCommit: baseCommit),
            new AgentSessionCompleted(runId, Now),
            new VerificationPassed(runId, Now),
            new PullRequestOpened(runId, pullRequestUrl, pullRequestNumber, Now));

        return runId;
    }

    /// <summary>
    /// Answers for the CHILD's pull request only — the parent's own run is never watched by these
    /// sweeps (its merge is seeded directly), so a call naming any other number is a bug in the
    /// test rather than something to answer quietly.
    /// </summary>
    private sealed class FakeStackedInspector : IPullRequestInspector
    {
        internal const int ParentNumber = 7;
        internal const int ChildNumber = 8;

        public PullRequestSnapshot Snapshot { get; set; } = Quiet();

        public List<string> Retargets { get; } = [];

        public string? RetargetFailureMessage { get; set; }

        public int MergeAttempts { get; private set; }

        public Task<PullRequestSnapshot> InspectAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber,
            CancellationToken cancellationToken) => Task.FromResult(Snapshot);

        public Task<PullRequestStateSnapshot> InspectStateAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber,
            CancellationToken cancellationToken) =>
            Task.FromResult(new PullRequestStateSnapshot(
                IsMerged: false, IsClosed: false, MergedAt: null, ClosedAt: null));

        public Task RerequestReviewAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, PullRequestReviewer reviewer,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> HeadContainsBaseTipAsync(
            string repositoryPath, string pullRequestUrl, string baseBranch, string headCommit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("the semi-linear merge method is not exercised by these tests");

        public Task MergeWithMergeCommitAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string expectedHeadCommit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("the semi-linear merge method is not exercised by these tests");

        public Task SquashMergeAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string expectedHeadCommit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("the squash merge method is not exercised by these tests");

        public Task MergeAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string? expectedHeadCommit,
            CancellationToken cancellationToken)
        {
            MergeAttempts++;
            return Task.CompletedTask;
        }

        public Task<bool> DeletesHeadBranchOnMergeAsync(
            string repositoryPath, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<IReadOnlyList<OpenPullRequestOnBranch>> ListOpenPullRequestsBasedOnAsync(
            string repositoryPath, string baseBranch, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OpenPullRequestOnBranch>>([]);

        public Task RetargetAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string baseBranch,
            CancellationToken cancellationToken)
        {
            if (RetargetFailureMessage is { } message)
            {
                return Task.FromException(new InvalidOperationException(message));
            }

            Retargets.Add(baseBranch);
            return Task.CompletedTask;
        }

        public static PullRequestSnapshot Quiet() => new(
            IsMerged: false, IsClosed: false, MergedAt: null, ClosedAt: null,
            FailingChecks: [], HasPendingChecks: false, UnresolvedReviewThreadCount: 0,
            UnresolvedHumanThreadCount: 0, Reviewers: [], ErroredReview: null,
            CopilotReviewState: ExternalReviewState.None, CopilotReviewThreadCount: 0);
    }

    private static string Git(string workingDirectory, string arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        // Both pipes drained concurrently rather than one after the other — see
        // SeededGitOriginFixture.Git for the deadlock this shape avoids.
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
        Task<string> standardError = process.StandardError.ReadToEndAsync();
        string output = standardOutput.GetAwaiter().GetResult();
        string error = standardError.GetAwaiter().GetResult();
        process.WaitForExit();
        return process.ExitCode == 0
            ? output
            : throw new InvalidOperationException($"git {arguments} failed in {workingDirectory}: {error}");
    }

    // Through TemporaryTree: git marks its objects read-only, which a bare Directory.Delete
    // refuses outright on Windows, and Windows can hold a pack file open past the process's own
    // exit. A leftover temp directory is not worth failing a green run over, and the helper's
    // swallow is narrow enough that it can never swallow a real assertion failure.
    public void Dispose() => TemporaryTree.TryDelete(_root);

    // ── a parent on another install, watched through GitHub ──
    private static readonly DateTimeOffset RemoteNow = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Hands each test a parent pull request number of its own. The whole class shares one Postgres
    /// database AND one owner — <c>NodeBootstrap.EnsureAsync</c> returns the owner an earlier test
    /// created rather than minting a fresh one — so every test's child is visible to every other
    /// test's sweep. That is the shape the sweep is scoped for in production (one owner, several
    /// stacked children), so it is left alone here and the assertions are made per child instead of
    /// on the sweep's own totals.
    /// <para>
    /// One of the two mutable statics in this test project (<c>PreApprovedOptionTests</c>'
    /// <c>CaptureCommand.Captured</c> is the other), and safe where the console and culture statics
    /// are not, for the same reason that one is: it is private to this file, so nothing outside can
    /// reach it to race it, and xUnit never runs two tests of one class concurrently — a test class
    /// is its own collection, and a collection runs serially within itself. The increment is
    /// interlocked regardless, because a test of this class may take its number from a flow of its
    /// own. PLAN.md §16 #220's sweep of process-wide state names both and leaves
    /// both as they are, for exactly that reason.
    /// </para>
    /// </summary>
    private static int _parentNumbers = 1000;

    private const int ChildNumber = 8;

    // ---------------------------------------------------------------------------------------
    // Before the child dispatches: the pull request's own state is the whole of the hold.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// The gap this whole feature closes: a reviewer's node never sees the parent reach Delivered
    /// locally, so without a read of the pull request itself the child waits forever.
    /// </summary>
    [Fact]
    public async Task An_open_parent_pull_request_releases_the_blocked_child_to_the_dispatcher()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token);

        FakeRemoteParentReader reader = new(Open(fixture, fixture.ParentHeadCommit));
        await NewSweep(fixture, reader).SweepOnceAsync(cts.Token);

        reader.Reads.Should().Contain(fixture.ParentNumber);

        await using IQuerySession query = fixture.Store.QuerySession();
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.State.Should().Be(TaskState.Queued,
            "an open pull request is the remote parent's Delivered, and Delivered is what releases a child");
        child.RemoteStackedParentHeadBranch.Should().Be(fixture.ParentBranch);
        child.RemoteStackedParentState.Should().Be(RemoteParentState.Open);

        TaskDetails details = (await query.LoadAsync<TaskDetails>(fixture.ChildTaskId, cts.Token))!;
        details.State.Should().Be(TaskState.Queued, "the projection and the aggregate read one rule");
        details.RemoteStackedParentHeadBranch.Should().Be(fixture.ParentBranch);
    }

    /// <summary>
    /// A second look that says the same thing appends nothing: the stream is a record of
    /// observations, and re-recording an unchanged one every few minutes would bury the moment the
    /// parent actually moved.
    /// </summary>
    [Fact]
    public async Task An_unchanged_parent_records_nothing_on_the_second_look()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token);

        FakeRemoteParentReader reader = new(Open(fixture, fixture.ParentHeadCommit));
        await NewSweep(fixture, reader).SweepOnceAsync(cts.Token);
        await NewSweep(fixture, reader).SweepOnceAsync(cts.Token);

        reader.Reads.Should().HaveCountGreaterThanOrEqualTo(2,
            "the child is still watched — it is Queued, not dispatched, so it is looked at twice");
        await using IQuerySession query = fixture.Store.QuerySession();
        (await ObservationsOnAsync(query, fixture.ChildTaskId, cts.Token)).Should().Be(1,
            "the second look said nothing new, so nothing was appended");
    }

    [Theory]
    [InlineData("ClosedUnmerged")]
    [InlineData("Absent")]
    public async Task A_parent_that_is_closed_or_absent_holds_the_child(string state)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token);

        FakeRemoteParentReader reader = new(new RemoteParentRead(
            state, string.Empty, string.Empty, string.Empty, string.Empty, null, $"observed {state}"));
        await NewSweep(fixture, reader).SweepOnceAsync(cts.Token);

        await using IQuerySession query = fixture.Store.QuerySession();
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.State.Should().Be(TaskState.Blocked, "there is no open pull request to cut a branch from");
        child.AwaitsRemoteStackedParent.Should().BeTrue();
    }

    /// <summary>
    /// Only the closed-unmerged case asks for a human — slice two's dead-parent rule, one pull
    /// request over. A number declared before the teammate opened the pull request is ordinary
    /// waiting and must not cry wolf.
    /// </summary>
    [Fact]
    public async Task A_parent_that_closed_unmerged_hands_the_undispatched_child_to_a_human()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token);

        FakeRemoteParentReader closed = new(new RemoteParentRead(
            RemoteParentState.ClosedUnmerged, string.Empty, string.Empty, string.Empty, string.Empty, null,
            "closed without merging"));
        await NewSweep(fixture, closed).SweepOnceAsync(cts.Token);

        await using IQuerySession query = fixture.Store.QuerySession();
        TaskListItem row = (await query.LoadAsync<TaskListItem>(fixture.ChildTaskId, cts.Token))!;
        row.BlockingHoldReason.Should().Contain("closed without merging",
            "this is what makes h9k status read the row as NeedsHuman");
        row.RemoteStackedParentHoldReason.Should().Contain($"#{fixture.ParentNumber}");
    }

    /// <summary>
    /// The same hold, one sweep later, in the window the queue actually keeps a child in: released
    /// to Queued by an open parent and still waiting for dispatch capacity when that parent closed.
    /// Nothing has cut a branch yet, so the release is taken back — otherwise the dispatcher's own
    /// Queued query hands this row out and the run lands on the project's base with none of the
    /// parent's work on it (independent pre-PR review, cycle 1, adversarial lens).
    /// </summary>
    [Fact]
    public async Task A_parent_that_closes_after_the_child_was_queued_takes_the_release_back()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token);

        FakeRemoteParentReader open = new(Open(fixture, fixture.ParentHeadCommit));
        await NewSweep(fixture, open).SweepOnceAsync(cts.Token);

        await using (IQuerySession queued = fixture.Store.QuerySession())
        {
            (await queued.LoadAsync<TaskListItem>(fixture.ChildTaskId, cts.Token))!
                .State.Should().Be(TaskState.Queued);
        }

        FakeRemoteParentReader closed = new(new RemoteParentRead(
            RemoteParentState.ClosedUnmerged, string.Empty, string.Empty, string.Empty, string.Empty, null,
            "closed without merging"));
        await NewSweep(fixture, closed).SweepOnceAsync(cts.Token);

        await using IQuerySession query = fixture.Store.QuerySession();
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.State.Should().Be(TaskState.Blocked, "there is no longer a pull request to cut a branch from");

        TaskListItem row = (await query.LoadAsync<TaskListItem>(fixture.ChildTaskId, cts.Token))!;
        row.State.Should().Be(TaskState.Blocked, "and this is the row the dispatcher asks for Queued work");
        row.BlockingHoldReason.Should().Contain("closed without merging");
    }

    /// <summary>
    /// A look that FAILED is not an observation. Recording one would put a guess in an audit field,
    /// and on an Open it would dispatch a child onto a branch nobody confirmed exists.
    /// </summary>
    [Fact]
    public async Task A_failed_look_records_nothing_and_leaves_the_hold_standing()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token);

        FakeRemoteParentReader unreadable = new(RemoteParentRead.Unobserved("gh exited 1: network unreachable"));
        RemoteParentSweepResult sweep = await NewSweep(fixture, unreadable).SweepOnceAsync(cts.Token);

        // Counted with the failures the next sweep retries rather than as a look: nothing was read,
        // and a summary reporting a clean look for an expired credential tells an operator the
        // opposite of what happened (independent pre-PR review, cycle 1, conformance lens). Asserted
        // on the totals, unusually for this class, because this reader answers Unobserved for EVERY
        // child in the shared database — so both numbers hold whichever other tests have run.
        sweep.ChildrenLooked.Should().Be(0);
        sweep.Failures.Should().BeGreaterThan(0);

        await using IQuerySession query = fixture.Store.QuerySession();
        (await ObservationsOnAsync(query, fixture.ChildTaskId, cts.Token)).Should().Be(0);
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.State.Should().Be(TaskState.Blocked);
        child.RemoteStackedParentState.Should().Be(RemoteParentState.Unknown);
        child.RemoteStackedParentObservedAt.Should().BeNull("nothing was observed, so nothing is claimed");
    }

    // ---------------------------------------------------------------------------------------
    // After the child is delivered: the same retarget and replay a local parent's closeout runs.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// The retarget-and-replay lap, driven by a merge observed on GitHub rather than by a local
    /// closeout event. The parent's branch is deliberately left on origin here, which is the
    /// ordinary race — a teammate's own closeout deletes it moments later.
    /// </summary>
    [Fact]
    public async Task A_parent_merge_observed_on_github_retargets_the_child_and_dispatches_a_replay()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token, delivered: true);
        MergeTheParentOnOrigin(fixture);

        FakeRemoteParentReader reader = new(new RemoteParentRead(
            RemoteParentState.Merged, fixture.ParentBranch, fixture.ParentHeadCommit, "main",
            $"https://github.com/x/y/pull/{fixture.ParentNumber}", null, "merged"));
        await NewSweep(fixture, reader).SweepOnceAsync(cts.Token);

        FakeStackedChildInspector inspector = new();
        await NewRemoteEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().Equal(["main"], "the child's pull request moves onto the project's base");

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.LastStackedRetargetSucceeded.Should().BeTrue();
        run.StackedOnBranch.Should().BeNull("a successful retarget clears the recorded base back to the project's");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.FollowUpKind.Should().Be(FollowUpKind.StackReplay);
        child.StackReplayUpstreamCommit.Should().Be(fixture.ParentHeadCommit,
            "the boundary is the parent's own head — the commit the replay drops the parent's work at");
        child.StackReplaysDispatched.Should().Be(1);
    }

    /// <summary>
    /// A parent that merged into somebody else's branch rather than the project's own — it was
    /// itself stacked. Retargeting onto main from there would drop work that branch does not have,
    /// so the child parks with the situation named rather than being moved mechanically.
    /// </summary>
    [Fact]
    public async Task A_parent_that_merged_somewhere_other_than_the_projects_base_parks_the_child()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token, delivered: true);

        FakeRemoteParentReader reader = new(new RemoteParentRead(
            RemoteParentState.Merged, fixture.ParentBranch, fixture.ParentHeadCommit, "feature/grandparent",
            $"https://github.com/x/y/pull/{fixture.ParentNumber}", null, "merged into feature/grandparent"));
        await NewSweep(fixture, reader).SweepOnceAsync(cts.Token);

        FakeStackedChildInspector inspector = new();
        await NewRemoteEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty("nothing is moved mechanically onto a base missing the grandparent");
        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("feature/grandparent");
    }

    [Fact]
    public async Task A_parent_that_closes_unmerged_parks_the_delivered_child()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token, delivered: true);

        FakeRemoteParentReader reader = new(new RemoteParentRead(
            RemoteParentState.ClosedUnmerged, fixture.ParentBranch, fixture.ParentHeadCommit, "main",
            $"https://github.com/x/y/pull/{fixture.ParentNumber}", null, "closed without merging"));
        await NewSweep(fixture, reader).SweepOnceAsync(cts.Token);

        FakeStackedChildInspector inspector = new();
        await NewRemoteEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty();
        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked, "matching slice two's dead-parent rule");
        run.ParkedReason.Should().Contain($"#{fixture.ParentNumber}");
        run.ParkedReason.Should().Contain("closed without merging");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.StackReplaysDispatched.Should().Be(0, "a dead parent is not replayed onto");
    }

    /// <summary>
    /// A force-push seen on GitHub while the child is Delivered. The pull request never changed
    /// state — only its head moved — so the replay is triggered by the branch, not by the state,
    /// and lands on the parent's new head rather than on the project's base.
    /// </summary>
    [Fact]
    public async Task A_parent_force_push_seen_on_github_dispatches_a_replay_onto_the_new_head()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token, delivered: true);
        string newHead = ForcePushTheRemoteParent(fixture);

        FakeRemoteParentReader reader = new(Open(fixture, newHead));
        await NewSweep(fixture, reader).SweepOnceAsync(cts.Token);

        FakeStackedChildInspector inspector = new();
        await NewRemoteEngine(fixture, inspector).PollOnceAsync(cts.Token);

        inspector.Retargets.Should().BeEmpty("the base stays the parent's branch; only the replay is owed");

        await using IQuerySession query = fixture.Store.QuerySession();
        (await ObservationsOnAsync(query, fixture.ChildTaskId, cts.Token)).Should().Be(2,
            "the head commit moved with the state unchanged, and that move is the whole signal — the "
            + "seed's own Open observation is the first");
        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.FollowUpKind.Should().Be(FollowUpKind.StackReplay);
        child.StackReplayOntoCommit.Should().Be(newHead);
        child.StackReplayUpstreamCommit.Should().Be(fixture.ParentHeadCommit,
            "the boundary is this run's own recorded fork point — the parent's head is no longer on this line");
        child.StackReplaysDispatched.Should().Be(1);

        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.Superseded);
    }

    /// <summary>
    /// The same rebase budget slice one bounds a local parent's churn with, and the same park past
    /// the cap: a parent that keeps moving faster than the child can follow is a human's problem,
    /// not an unbounded dispatch loop's.
    /// </summary>
    [Fact]
    public async Task A_force_push_past_the_rebase_budget_parks_the_child()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token, delivered: true, priorStackReplays: 2);
        string newHead = ForcePushTheRemoteParent(fixture);

        FakeRemoteParentReader reader = new(Open(fixture, newHead));
        await NewSweep(fixture, reader).SweepOnceAsync(cts.Token);

        FakeStackedChildInspector inspector = new();
        await NewRemoteEngine(fixture, inspector, maxStackReplayRuns: 2).PollOnceAsync(cts.Token);

        await using IQuerySession query = fixture.Store.QuerySession();
        RunDetails run = (await query.LoadAsync<RunDetails>(fixture.ChildRunId, cts.Token))!;
        run.State.Should().Be(RunState.CloseoutParked);
        run.ParkedReason.Should().Contain("rebase budget is spent");

        TaskAggregate child =
            (await query.Events.AggregateStreamAsync<TaskAggregate>(fixture.ChildTaskId, token: cts.Token))!;
        child.StackReplaysDispatched.Should().Be(2, "the park spends nothing further");
    }

    /// <summary>
    /// A child whose own run has closed out is past the point where an observation changes
    /// anything, so it costs no provider call at all. The sweep is a poll on a cadence; leaving
    /// finished stacks in it would spend a call per child forever.
    /// </summary>
    [Fact]
    public async Task A_child_whose_run_has_completed_is_not_looked_at_again()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        RemoteFixture fixture = await SeedRemoteParentAsync(cts.Token, delivered: true);
        await using (IDocumentSession session = fixture.Store.LightweightSession())
        {
            session.Events.Append(fixture.ChildRunId, new PullRequestMerged(fixture.ChildRunId, RemoteNow, RemoteNow));
            session.Events.Append(fixture.ChildRunId, new RunCompleted(fixture.ChildRunId, RemoteNow));
            await session.SaveChangesAsync(cts.Token);
        }

        FakeRemoteParentReader reader = new(Open(fixture, fixture.ParentHeadCommit));
        await NewSweep(fixture, reader).SweepOnceAsync(cts.Token);

        reader.Reads.Should().NotContain(fixture.ParentNumber,
            "nothing further arrives on a stack whose child has already merged");
    }

    // ---------------------------------------------------------------------------------------
    // Fixture
    // ---------------------------------------------------------------------------------------

    private static RemoteParentRead Open(RemoteFixture fixture, string headCommit) => new(
        RemoteParentState.Open, fixture.ParentBranch, headCommit, "main",
        $"https://github.com/x/y/pull/{fixture.ParentNumber}", null, "open");

    /// <summary>
    /// How many observations this child's own stream carries — the per-child answer the sweep's own
    /// totals cannot give, since every test's child is in every test's sweep (see
    /// <see cref="_parentNumbers"/>).
    /// </summary>
    private static async Task<int> ObservationsOnAsync(
        IQuerySession query, Guid taskId, CancellationToken cancellationToken) =>
        (await query.Events.FetchStreamAsync(taskId, token: cancellationToken))
            .Count(e => e.Data is RemoteStackedParentObserved);

    private sealed record RemoteFixture(
        DocumentStore Store,
        NodeContext Node,
        GitWorktreeManager Worktrees,
        string RepoPath,
        Guid ProjectId,
        int ParentNumber,
        string ParentBranch,
        string ParentWorktreePath,
        string ParentHeadCommit,
        string BaseCommit,
        Guid ChildTaskId,
        Guid ChildRunId,
        string ChildBranch);

    private RemoteStackedParentSweep NewSweep(RemoteFixture fixture, IRemoteParentReader reader) =>
        new(fixture.Store, fixture.Node, reader, NullLogger<RemoteStackedParentSweep>.Instance);

    private CloseoutEngine NewRemoteEngine(
        RemoteFixture fixture, IPullRequestInspector inspector, int maxStackReplayRuns = 3) =>
        new(fixture.Store, fixture.Node, new DaemonConnection(postgres.ConnectionString), inspector,
            fixture.Worktrees,
            new StackedParentWatch(fixture.Worktrees, new NoOpRemoteParentReader(), NullLogger<StackedParentWatch>.Instance),
            RecordingProcessRunner.Succeeding(string.Empty).Runner,
            FakeJiraRequester.NeverInvoked(),
            Options.Create(new DaemonOptions { MaxStackReplayRuns = maxStackReplayRuns }),
            NullLogger<CloseoutEngine>.Instance);

    /// <summary>
    /// The teammate's merge as a rebase merge lands it: their commit is replayed onto main under a
    /// NEW sha, which is exactly why the child's replay has to drop its own copy of the parent's
    /// work rather than rebase plainly onto the base. Cherry-picked with <c>-x</c> for the reason
    /// <see cref="MergeTheParentAsync"/> gives: without the trailer a fast run reproduces the
    /// original's exact sha, which the child's own branch then already holds.
    /// </summary>
    private static void MergeTheParentOnOrigin(RemoteFixture fixture)
    {
        Git(fixture.RepoPath, "checkout -q main");
        Git(fixture.RepoPath, $"-c user.name=Test -c user.email=t@t cherry-pick -x {fixture.ParentHeadCommit}");
        Git(fixture.RepoPath, "push -q origin main");
    }

    private static string ForcePushTheRemoteParent(RemoteFixture fixture)
    {
        string parentWorktree = fixture.ParentWorktreePath;
        Git(parentWorktree, $"reset --hard {fixture.BaseCommit}");
        File.WriteAllText(Path.Combine(parentWorktree, "PARENT.md"), "teammate slice, review fixes folded in\n");
        Git(parentWorktree, "add -A");
        Git(parentWorktree, "-c user.name=Test -c user.email=t@t commit -qm \"teammate slice\"");
        Git(parentWorktree, $"push -q --force origin {fixture.ParentBranch}");
        return Git(parentWorktree, "rev-parse HEAD").Trim();
    }

    /// <summary>
    /// A repository holding a teammate's branch — which is all a reviewer's node ever sees of a
    /// remote parent: there is no parent TASK here, no parent run, and nothing in the store that
    /// knows the branch belongs to a pull request. The child is declared stacked on the number
    /// alone, exactly as a human would declare it.
    /// </summary>
    private async Task<RemoteFixture> SeedRemoteParentAsync(
        CancellationToken cancellationToken, bool delivered = false, int priorStackReplays = 0)
    {
        DocumentStore store = postgres.Store;
        NodeContext node = await NodeBootstrapSeed.NewNodeAsync(store, cancellationToken);
        GitWorktreeManager worktrees = new(NullLogger<GitWorktreeManager>.Instance);

        Directory.CreateDirectory(_root);
        string originPath = Path.Combine(_root, $"origin-{Guid.NewGuid():N}.git");
        string repoPath = Path.Combine(_root, $"repo-{Guid.NewGuid():N}");
        Git(_root, $"init --bare -b main \"{originPath}\"");
        Git(_root, $"clone \"{originPath}\" \"{repoPath}\"");
        File.WriteAllText(Path.Combine(repoPath, "README.md"), "# remote stacked test\n");
        Git(repoPath, "add -A");
        Git(repoPath, "-c user.name=Test -c user.email=t@t commit -qm init");
        Git(repoPath, "push -q origin main");
        string baseCommit = Git(repoPath, "rev-parse HEAD").Trim();

        Guid projectId = DomainId.New();
        Guid ownerId = node.OwnerId;
        Guid childTaskId = DomainId.New();
        int parentNumber = Interlocked.Increment(ref _parentNumbers);

        // The teammate's branch, pushed by their own install. Cut through the worktree manager only
        // because that is the shortest way to a real branch with a worktree to force-push from.
        Worktree parent = await worktrees.CreateAsync(
            new WorktreeRequest(
                repoPath, "main", DomainId.New(), DomainId.New(), "Teammate slice",
                BranchNameTemplate.Default, ExternalReference: null),
            cancellationToken);
        File.WriteAllText(Path.Combine(parent.Path, "PARENT.md"), "teammate slice\n");
        Git(parent.Path, "add -A");
        Git(parent.Path, "-c user.name=Test -c user.email=t@t commit -qm \"teammate slice\"");
        Git(parent.Path, $"push -q origin {parent.Branch}");
        string parentHeadCommit = Git(parent.Path, "rev-parse HEAD").Trim();

        var registered = Hall9k.Domain.Features.Project.Handlers.ProjectDecider.Register(
            projectId, ownerId, DomainId.New(), $"remote-stacked-{childTaskId:N}", repoPath, null, "main", RemoteNow);

        await using IDocumentSession session = store.LightweightSession();
        session.Events.StartStream<ProjectAggregate>(registered.Id, registered);

        // The child, declared stacked on the pull request number and nothing else — no blocked-by,
        // because there is no local task to name.
        (TaskAggregate child, object[] lifecycle) = TaskSeed.Start(
            TaskDecider.Add(
                childTaskId, projectId, "Playwright coverage for the teammate's slice", ["it works"],
                TaskType.Feature, null, null, null, RemoteNow, ownerId,
                stackedOnPullRequestNumber: parentNumber),
            ownerId, RemoteNow);
        List<object> childEvents = [.. lifecycle];

        string childBranch = string.Empty;
        Guid childRunId = Guid.Empty;
        if (delivered)
        {
            // The observation that released it, then the branch it cut, then delivery. Recorded in
            // that order because that is the order it happens in: nothing dispatches before the
            // sweep has seen the pull request open.
            RemoteStackedParentObserved observed = new(
                childTaskId, parentNumber, RemoteParentState.Open, parent.Branch, parentHeadCommit, "main",
                $"https://github.com/x/y/pull/{parentNumber}", null, "open", RemoteNow);
            child.Apply(observed);
            childEvents.Add(observed);

            Worktree childWorktree = await worktrees.CreateAsync(
                new WorktreeRequest(
                    repoPath, parent.Branch, childTaskId, DomainId.New(), "Child slice",
                    BranchNameTemplate.Default, ExternalReference: null),
                cancellationToken);
            File.WriteAllText(Path.Combine(childWorktree.Path, "CHILD.md"), "reviewer's tests\n");
            Git(childWorktree.Path, "add -A");
            Git(childWorktree.Path, "-c user.name=Test -c user.email=t@t commit -qm \"reviewer's tests\"");
            Git(childWorktree.Path, $"push -q origin {childWorktree.Branch}");
            childBranch = childWorktree.Branch;

            TaskClaimed claimed = TaskDecider.Claim(child, node.NodeId, ownerId, DomainId.New(), RemoteNow);
            child.Apply(claimed);
            childEvents.Add(claimed);
            TaskCompleted completed = TaskDecider.Complete(child, child.CurrentRunId!.Value, ChildPullRequest, RemoteNow);
            child.Apply(completed);
            childEvents.Add(completed);

            List<Guid> superseded = [];
            for (int i = 0; i < priorStackReplays; i++)
            {
                superseded.Add(child.CurrentRunId!.Value);
                TaskReopened reopened = TaskDecider.Reopen(
                    child, child.CurrentRunId!.Value, childBranch, "the parent moved", FollowUpKind.StackReplay,
                    automatic: true, RemoteNow, ownerId,
                    stackReplayUpstreamCommit: $"deadbee{i}", stackReplayOntoCommit: $"cafe111{i}");
                child.Apply(reopened);
                childEvents.Add(reopened);
                TaskClaimed reclaimed = TaskDecider.Claim(child, node.NodeId, ownerId, DomainId.New(), RemoteNow);
                child.Apply(reclaimed);
                childEvents.Add(reclaimed);
                TaskCompleted recompleted = TaskDecider.Complete(
                    child, child.CurrentRunId!.Value, ChildPullRequest, RemoteNow);
                child.Apply(recompleted);
                childEvents.Add(recompleted);
            }

            childRunId = child.CurrentRunId!.Value;
            foreach (Guid retired in superseded)
            {
                session.Events.StartStream<RunAggregate>(retired,
                    new RunDispatched(retired, childTaskId, node.NodeId, ownerId, 1, DomainId.New(),
                        Path.GetTempPath(), childBranch, ExecutorMode.Subscription, RemoteNow.AddMinutes(-10),
                        BaseBranch: parent.Branch, BaseCommit: parentHeadCommit),
                    new AgentSessionCompleted(retired, RemoteNow.AddMinutes(-10)),
                    new VerificationPassed(retired, RemoteNow.AddMinutes(-10)),
                    new PullRequestOpened(retired, ChildPullRequest, ChildNumber, RemoteNow.AddMinutes(-10)),
                    new RunSuperseded(retired, 2, RemoteNow.AddMinutes(-10)));
            }

            // The child's own recorded fork point IS the parent's head at the cut — what
            // GitWorktreeManager.CreateAsync observes and RunDispatched freezes, and what a replay
            // needs as its boundary once the parent's head is no longer on this branch's line.
            session.Events.StartStream<RunAggregate>(childRunId,
                new RunDispatched(childRunId, childTaskId, node.NodeId, ownerId, child.LeaseGeneration,
                    DomainId.New(), Path.GetTempPath(), childBranch, ExecutorMode.Subscription, RemoteNow,
                    BaseBranch: parent.Branch, BaseCommit: parentHeadCommit),
                new AgentSessionCompleted(childRunId, RemoteNow),
                new VerificationPassed(childRunId, RemoteNow),
                new PullRequestOpened(childRunId, ChildPullRequest, ChildNumber, RemoteNow));
        }

        session.Events.StartStream<TaskAggregate>(childTaskId, [.. childEvents]);
        await session.SaveChangesAsync(cancellationToken);

        return new RemoteFixture(
            store, node, worktrees, repoPath, projectId, parentNumber, parent.Branch, parent.Path,
            parentHeadCommit, baseCommit, childTaskId, childRunId, childBranch);
    }

    private sealed class FakeRemoteParentReader(RemoteParentRead read) : IRemoteParentReader
    {
        public List<int> Reads { get; } = [];

        public Task<RemoteParentRead> ReadAsync(
            string repositoryPath, int pullRequestNumber, CancellationToken cancellationToken)
        {
            Reads.Add(pullRequestNumber);
            return Task.FromResult(read);
        }
    }

    /// <summary>
    /// Answers for the CHILD's own pull request, which is the only one this seam is ever asked
    /// about: the parent is read through <see cref="IRemoteParentReader"/> instead, which is the
    /// whole point of the two being separate seams.
    /// </summary>
    private sealed class FakeStackedChildInspector : IPullRequestInspector
    {
        public List<string> Retargets { get; } = [];

        public Task<PullRequestSnapshot> InspectAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber,
            CancellationToken cancellationToken) =>
            Task.FromResult(new PullRequestSnapshot(
                IsMerged: false, IsClosed: false, MergedAt: null, ClosedAt: null,
                FailingChecks: [], HasPendingChecks: false, UnresolvedReviewThreadCount: 0,
                UnresolvedHumanThreadCount: 0, Reviewers: [], ErroredReview: null,
                CopilotReviewState: ExternalReviewState.None, CopilotReviewThreadCount: 0));

        public Task<PullRequestStateSnapshot> InspectStateAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber,
            CancellationToken cancellationToken) =>
            Task.FromResult(new PullRequestStateSnapshot(false, false, null, null));

        public Task RerequestReviewAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, PullRequestReviewer reviewer,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> HeadContainsBaseTipAsync(
            string repositoryPath, string pullRequestUrl, string baseBranch, string headCommit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("the semi-linear merge method is not exercised by these tests");

        public Task MergeWithMergeCommitAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string expectedHeadCommit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("the semi-linear merge method is not exercised by these tests");

        public Task SquashMergeAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string expectedHeadCommit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("the squash merge method is not exercised by these tests");

        public Task MergeAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string? expectedHeadCommit,
            CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException("a stacked child is never at the merge bar"));

        public Task<bool> DeletesHeadBranchOnMergeAsync(
            string repositoryPath, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<IReadOnlyList<OpenPullRequestOnBranch>> ListOpenPullRequestsBasedOnAsync(
            string repositoryPath, string baseBranch, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OpenPullRequestOnBranch>>([]);

        public Task RetargetAsync(
            string repositoryPath, string pullRequestUrl, int pullRequestNumber, string baseBranch,
            CancellationToken cancellationToken)
        {
            Retargets.Add(baseBranch);
            return Task.CompletedTask;
        }
    }
}
