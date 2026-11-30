using FluentAssertions;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Infrastructure.Storage;
using Hall9k.Tests.Fakes;
using Hall9k.Tests.TestSupport;
using Xunit;

namespace Hall9k.Tests.Domain;

/// <summary>
/// The closeout walk (Decisions Log #18/#22) through the run read models: a PR-open run
/// observes failing checks, review feedback, a park, and finally the merge that gives
/// RunCompleted its reserved meaning.
/// </summary>
public sealed class RunCloseoutProjectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 17, 12, 0, 0, TimeSpan.Zero);

    private const string PullRequestUrl = "https://github.com/x/y/pull/7";

    [Fact]
    public void Run_details_walks_checks_failing_review_pending_and_completes_on_merge()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        projection.Apply(new FakeEvent<PullRequestConflictObserved>(
            new PullRequestConflictObserved(id, Now.AddMinutes(-5))), view);
        view.State.Should().Be(RunState.Conflicting, "a conflicting branch is its own obstruction, distinct from checks and threads (backlog 44)");
        view.LastConflictWasReplay.Should().BeFalse("an event recorded without the fact reads as GitHub's CONFLICTING read");

        projection.Apply(new FakeEvent<PullRequestConflictObserved>(
            new PullRequestConflictObserved(id, Now.AddMinutes(-4), ReplayConflict: true)), view);
        view.LastConflictWasReplay.Should().BeTrue();

        projection.Apply(new FakeEvent<PullRequestChecksFailed>(
            new PullRequestChecksFailed(id, ["build (ubuntu-latest)", "test (windows-latest)"], Now)), view);
        view.State.Should().Be(RunState.ChecksFailing);
        view.FailingChecks.Should().Equal("build (ubuntu-latest)", "test (windows-latest)");

        projection.Apply(new FakeEvent<ReviewFeedbackReceived>(
            new ReviewFeedbackReceived(id, 3, Now.AddMinutes(10), UnresolvedHumanThreadCount: 1)), view);
        view.State.Should().Be(RunState.ReviewPending);
        view.UnresolvedReviewThreads.Should().Be(3);
        view.UnresolvedHumanReviewThreads.Should().Be(1, "a person waiting on an answer is part of the observation");

        projection.Apply(new FakeEvent<ReviewErrored>(new ReviewErrored(
            id, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", Now.AddMinutes(20))), view);
        view.State.Should().Be(RunState.ReviewPending, "an errored review is pending review, never review-clean");
        view.ErroredReviewUrl.Should().Be($"{PullRequestUrl}#pullrequestreview-1");

        projection.Apply(new FakeEvent<ReviewRerequested>(new ReviewRerequested(
            id, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", Now.AddMinutes(20))), view);
        view.State.Should().Be(RunState.ReviewPending);
        view.ReviewRerequestCount.Should().Be(1);

        DateTimeOffset mergedAt = Now.AddHours(1);
        projection.Apply(new FakeEvent<PullRequestMerged>(
            new PullRequestMerged(id, mergedAt, Now.AddHours(1).AddMinutes(3))), view);
        projection.Apply(new FakeEvent<RunCompleted>(new RunCompleted(id, mergedAt)), view);

        view.State.Should().Be(RunState.Completed, "the observed merge is what completes the run");
        view.PullRequestMergedAt.Should().Be(mergedAt);
        view.FinishedAt.Should().Be(mergedAt);
    }

    /// <summary>
    /// A follow-up's own triage (task: every review thread on a pull request gets a triage
    /// disposition before any fix work) lands on <see cref="RunDetails.ReviewThreadOutcomes"/>
    /// without moving <see cref="RunDetails.State"/> — it is informational, the same way
    /// <see cref="RunDetails.ChangesRequestedDisagreements"/> already is. A second triage on the
    /// same run keeps appending to <see cref="RunDetails.ReviewThreadOutcomes"/> (the full
    /// history, kept for measurement) but *replaces* <see cref="RunDetails.LastReviewThreadOutcomes"/>
    /// — the field <c>h9k task show</c> actually renders as "last triage" — proving the phase line
    /// cannot regress into reporting a running total under a "last" label.
    /// </summary>
    [Fact]
    public void Review_threads_triaged_records_each_outcome_without_moving_state()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        projection.Apply(new FakeEvent<ReviewFeedbackReceived>(
            new ReviewFeedbackReceived(id, 2, Now, UnresolvedHumanThreadCount: 1)), view);

        projection.Apply(new FakeEvent<ReviewThreadsTriaged>(new ReviewThreadsTriaged(
            id,
            [
                new ReviewThreadOutcome("PRRC_1", ReviewThreadDisposition.Decline, "scratch-repo evidence", "copilot"),
                new ReviewThreadOutcome("PRRC_2", ReviewThreadDisposition.Route, "filed as idea abc123", "brianhallmanac", IsHuman: true),
            ],
            Now.AddMinutes(5))), view);

        view.State.Should().Be(RunState.ReviewPending, "a triage record answers what happened, not whether the run advanced");
        view.ReviewThreadOutcomes.Should().HaveCount(2);
        view.ReviewThreadOutcomes[0].Disposition.Should().Be(ReviewThreadDisposition.Decline);
        view.ReviewThreadOutcomes[1].IsHuman.Should().BeTrue();
        view.LastReviewThreadOutcomes.Should().HaveCount(2);

        projection.Apply(new FakeEvent<ReviewThreadsTriaged>(new ReviewThreadsTriaged(
            id,
            [new ReviewThreadOutcome("PRRC_3", ReviewThreadDisposition.Fix, "applied the suggested fix")],
            Now.AddMinutes(10))), view);

        view.ReviewThreadOutcomes.Should().HaveCount(3, "the full history keeps every follow-up's own entries");
        view.LastReviewThreadOutcomes.Should().ContainSingle()
            .Which.ThreadId.Should().Be("PRRC_3", "the latest triage replaces the previous one rather than accumulating");
    }

    /// <summary>
    /// A quota refusal (task: a Copilot review refused for quota is treated as review
    /// unavailable; Brian's ruling, 2026-09-16 morning) is state-free, unlike
    /// <see cref="ReviewErrored"/>: the run stays exactly where it was rather than moving to
    /// ReviewPending, so the remaining gates decide the closeout as they would with a landed
    /// review.
    /// </summary>
    [Fact]
    public void Copilot_review_unavailable_records_the_refusal_without_moving_state()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        const string reason =
            "Copilot was unable to review this pull request because the user who requested the "
            + "review has reached their quota limit.";
        projection.Apply(new FakeEvent<CopilotReviewUnavailable>(new CopilotReviewUnavailable(
            id, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", reason, Now)), view);

        view.State.Should().Be(RunState.AwaitingReview, "a quota refusal is accepted, not an obstruction that holds the run");
        view.CopilotReviewUnavailableUrl.Should().Be($"{PullRequestUrl}#pullrequestreview-1");
        view.CopilotReviewUnavailableReason.Should().Be(reason);
        view.CopilotReviewUnavailableAt.Should().Be(Now);
    }

    /// <summary>
    /// An observation written before reviewers other than Copilot were counted never looked at
    /// authorship, so it replays as unknown rather than as "no humans" (Decisions Log #62, and
    /// the never-guess rule).
    /// </summary>
    [Fact]
    public void A_thread_observation_from_before_authorship_was_counted_replays_as_unknown()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        projection.Apply(new FakeEvent<ReviewFeedbackReceived>(new ReviewFeedbackReceived(id, 2, Now)), view);

        view.UnresolvedReviewThreads.Should().Be(2);
        view.UnresolvedHumanReviewThreads.Should().BeNull("zero would claim an observation that never happened");
    }

    /// <summary>
    /// The countersign asks a question; it does not receive a finding, so the run keeps
    /// awaiting review and the monitor keeps watching (Decisions Log #62).
    /// </summary>
    [Fact]
    public void A_countersign_rerequest_counts_without_moving_the_run()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        projection.Apply(new FakeEvent<ReviewRerequestedAfterFixes>(
            new ReviewRerequestedAfterFixes(id, ["copilot-pull-request-reviewer", "teammate"], 1, Now)), view);

        view.ReviewRerequestsAfterFixes.Should().Be(1);
        view.ReviewRerequestCount.Should().Be(0, "the errored-review counter is a different question");
        view.State.Should().Be(RunState.AwaitingReview);
    }

    /// <summary>
    /// Closeout's mechanical rebase fast path (recommendation 3, idea fc85f609): a clean apply
    /// records the four fields on the read model, informational only exactly like the sibling
    /// PullRequestConflictObserved handler two lines above it in RunDetails.cs — that one is what
    /// actually moves State to Conflicting, and only on a fallback, never on a clean apply.
    /// </summary>
    [Fact]
    public void A_mechanical_rebase_attempt_records_the_outcome_without_moving_the_run()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        projection.Apply(new FakeEvent<PullRequestMechanicalRebaseAttempted>(new PullRequestMechanicalRebaseAttempted(
            id, Succeeded: true, "Rebased onto origin/main and force-pushed cleanly (new head abc123).",
            PushedCommit: "abc123", Now)), view);

        view.State.Should().Be(RunState.AwaitingReview, "a clean mechanical rebase is never reopened for");
        view.LastMechanicalRebaseSucceeded.Should().BeTrue();
        view.LastMechanicalRebaseDetail.Should().Be(
            "Rebased onto origin/main and force-pushed cleanly (new head abc123).");
        view.LastMechanicalRebasePushedCommit.Should().Be("abc123");
        view.LastMechanicalRebaseAt.Should().Be(Now);
    }

    [Fact]
    public void A_behind_base_rebase_fallback_records_what_followed_it()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        projection.Apply(new FakeEvent<PullRequestMechanicalRebaseAttempted>(new PullRequestMechanicalRebaseAttempted(
            id, Succeeded: false, "the run's retained worktree is missing", PushedCommit: null, Now,
            MechanicalRebaseFallback.Parked)), view);

        view.LastMechanicalRebaseSucceeded.Should().BeFalse();
        view.LastMechanicalRebaseFallback.Should().Be(MechanicalRebaseFallback.Parked);
    }

    [Fact]
    public void Run_details_parks_with_the_reason_when_the_automatic_budget_is_spent()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        projection.Apply(new FakeEvent<PullRequestChecksFailed>(
            new PullRequestChecksFailed(id, ["build"], Now)), view);
        projection.Apply(new FakeEvent<CloseoutParked>(
            new CloseoutParked(id, "CI checks failing. Automatic follow-up budget spent (2 run(s)).", Now)), view);

        view.State.Should().Be(RunState.CloseoutParked);
        view.State.IsTerminal.Should().BeFalse("a parked run still awaits the merge the monitor watches for");
        view.ParkedReason.Should().Contain("budget spent");
        view.FailureReason.Should().BeNull("parked is a waiting state, not a failure");
    }

    [Fact]
    public void Run_details_fails_honestly_when_the_pull_request_closes_without_merge()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        projection.Apply(new FakeEvent<PullRequestClosed>(
            new PullRequestClosed(id, Now.AddHours(2), Now.AddHours(2).AddMinutes(1))), view);

        view.State.Should().Be(RunState.Failed);
        view.FailureReason.Should().Contain("closed without merge");
        view.FinishedAt.Should().NotBeNull();
    }

    /// <summary>
    /// The run-side counterpart to h9k task resolve --pr (backlog: a pull request recorded by
    /// h9k task resolve --pr is observed to merge like every other pull request the platform
    /// knows about). The LOAD-BEARING TRAP this guards: recording the pull request must never
    /// move the run out of Failed the way PullRequestOpened/PullRequestUpdated would — that
    /// would pull it into CloseoutEngine's WATCHED sweep instead of the orphan sweep, which is
    /// specifically not this event's job (a dead run gets no follow-up dispatched onto it).
    /// </summary>
    [Fact]
    public void Run_details_records_a_pull_request_on_a_failed_run_without_leaving_failed()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = projection.Create(new FakeEvent<RunDispatched>(new RunDispatched(
            id, DomainId.New(), DomainId.New(), DomainId.New(), 1, DomainId.New(),
            "/tmp/wt", "task/abc", ExecutorMode.Subscription, Now)));
        projection.Apply(new FakeEvent<RunFailed>(
            new RunFailed(id, "Push rejected: branch was rebased.", Now)), view);
        view.State.Should().Be(RunState.Failed);
        view.PullRequestNumber.Should().BeNull("nothing was ever recorded before the resolution");

        projection.Apply(new FakeEvent<PullRequestRecordedOnFailedRun>(
            new PullRequestRecordedOnFailedRun(id, PullRequestUrl, 7, Now.AddHours(1))), view);

        view.State.Should().Be(RunState.Failed,
            "the run must stay Failed so the orphan sweep, not the watched one, finds it");
        view.PullRequestUrl.Should().Be(PullRequestUrl);
        view.PullRequestNumber.Should().Be(7);

        RunAggregate run = new();
        run.Apply(new RunDispatched(
            id, DomainId.New(), DomainId.New(), DomainId.New(), 1, DomainId.New(),
            "/tmp/wt", "task/abc", ExecutorMode.Subscription, Now));
        run.Apply(new RunFailed(id, "Push rejected: branch was rebased.", Now));
        run.Apply(new PullRequestRecordedOnFailedRun(id, PullRequestUrl, 7, Now.AddHours(1)));

        run.State.Should().Be(RunState.Failed);
        run.PullRequestUrl.Should().Be(PullRequestUrl);
        run.PullRequestNumber.Should().Be(7);

        // h9k task show's "Runs" table reads RunListItem.PullRequestUrl for its PR column —
        // without this handler that column keeps showing "-" for a run resolve --pr just
        // recorded a pull request on.
        RunListItemProjection listProjection = new();
        RunListItem listView = listProjection.Create(new FakeEvent<RunDispatched>(new RunDispatched(
            id, DomainId.New(), DomainId.New(), DomainId.New(), 1, DomainId.New(),
            "/tmp/wt", "task/abc", ExecutorMode.Subscription, Now)));
        listProjection.Apply(new FakeEvent<RunFailed>(
            new RunFailed(id, "Push rejected: branch was rebased.", Now)), listView);
        listProjection.Apply(new FakeEvent<PullRequestRecordedOnFailedRun>(
            new PullRequestRecordedOnFailedRun(id, PullRequestUrl, 7, Now.AddHours(1))), listView);

        listView.State.Should().Be(RunState.Failed);
        listView.PullRequestUrl.Should().Be(PullRequestUrl);
    }

    [Fact]
    public void Run_list_item_mirrors_the_closeout_states()
    {
        RunListItemProjection projection = new();
        Guid id = DomainId.New();
        RunListItem view = projection.Create(new FakeEvent<RunDispatched>(new RunDispatched(
            id, DomainId.New(), DomainId.New(), DomainId.New(), 1, DomainId.New(),
            "/tmp/wt", "task/abc", ExecutorMode.Subscription, Now)));
        view.IsReconstructed.Should().BeFalse("a genuinely dispatched run wrote its own transcript");
        projection.Apply(new FakeEvent<PullRequestOpened>(new PullRequestOpened(id, PullRequestUrl, 7, Now)), view);

        projection.Apply(new FakeEvent<PullRequestChecksFailed>(new PullRequestChecksFailed(id, ["build"], Now)), view);
        view.State.Should().Be(RunState.ChecksFailing);

        projection.Apply(new FakeEvent<ReviewErrored>(new ReviewErrored(
            id, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", Now)), view);
        view.State.Should().Be(RunState.ReviewPending);

        projection.Apply(new FakeEvent<CloseoutParked>(new CloseoutParked(id, "budget spent", Now)), view);
        view.State.Should().Be(RunState.CloseoutParked);

        projection.Apply(new FakeEvent<RunCompleted>(new RunCompleted(id, Now.AddHours(1))), view);
        view.State.Should().Be(RunState.Completed);
        view.FinishedAt.Should().Be(Now.AddHours(1));
    }

    /// <summary>
    /// A run reconstructed by CloseoutEngine's missing-run sweep (a Done task naming a run that
    /// never actually dispatched) still needs a resolvable RunDirectory: LogsCommand orders a
    /// task's runs by DispatchedAt and picks the newest one, and a blank directory resolves to a
    /// bare relative path nothing on disk answers to (independent pre-PR review, cycle 1).
    /// RunDetailsProjection's own creator for the same event already carries this fallback; this
    /// locks the sibling view to the same fact. IsReconstructed is what then lets LogsCommand's own
    /// pick skip this stub in favor of a run that actually wrote a transcript (independent pre-PR
    /// review, cycle 1, conformance; see LogsCommandRunSelectionTests).
    /// </summary>
    [Fact]
    public void Run_list_item_reconstructed_from_a_missing_run_record_still_has_a_resolvable_directory()
    {
        // view.RunDirectory and the RunPaths.GlobalDirectory(id) below are two independent
        // PlatformPaths.Home-derived reads, so this scope keeps them consistent with each other
        // regardless of what any other test's own literal HALL9K_HOME write is doing concurrently
        // (independent pre-PR review, cycle 1, both lenses; same shape as RunPathsTests).
        using ScopedTestHome scope = new();
        RunListItemProjection projection = new();
        Guid id = DomainId.New();
        RunListItem view = projection.Create(new FakeEvent<RunRecordReconstructed>(new RunRecordReconstructed(
            id, DomainId.New(), DomainId.New(), DomainId.New(), PullRequestUrl, 7, Now)));

        view.State.Should().Be(RunState.Dispatched);
        view.PullRequestUrl.Should().Be(PullRequestUrl);
        view.RunDirectory.Should().Be(RunPaths.GlobalDirectory(id),
            "a blank directory resolves to a bare relative path, sending h9k logs looking on this machine for a file that was never here");
        view.IsReconstructed.Should().BeTrue(
            "LogsCommand's own pick needs to tell this stub apart from a run that actually dispatched");
    }

    [Fact]
    public void Run_aggregate_replays_the_same_closeout_walk()
    {
        Guid id = DomainId.New();
        RunAggregate run = new();
        run.Apply(new RunDispatched(
            id, DomainId.New(), DomainId.New(), DomainId.New(), 1, DomainId.New(),
            "/tmp/wt", "task/abc", ExecutorMode.Subscription, Now));
        run.Apply(new PullRequestOpened(id, PullRequestUrl, 7, Now));

        run.Apply(new PullRequestChecksFailed(id, ["build"], Now));
        run.State.Should().Be(RunState.ChecksFailing);
        run.FailingChecks.Should().Equal("build");

        run.Apply(new ReviewFeedbackReceived(id, 2, Now));
        run.State.Should().Be(RunState.ReviewPending);

        run.Apply(new ReviewErrored(id, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", Now));
        run.State.Should().Be(RunState.ReviewPending);
        run.ErroredReviewUrl.Should().Be($"{PullRequestUrl}#pullrequestreview-1");

        run.Apply(new ReviewRerequested(id, "copilot-pull-request-reviewer", $"{PullRequestUrl}#pullrequestreview-1", Now));
        run.ReviewRerequestCount.Should().Be(1);

        run.Apply(new CloseoutParked(id, "budget spent", Now));
        run.State.Should().Be(RunState.CloseoutParked);

        DateTimeOffset mergedAt = Now.AddDays(1);
        run.Apply(new PullRequestMerged(id, mergedAt, mergedAt.AddMinutes(2)));
        run.Apply(new RunCompleted(id, mergedAt));
        run.State.Should().Be(RunState.Completed);
        run.PullRequestMergedAt.Should().Be(mergedAt);
    }

    /// <summary>
    /// h9k pr resolve's budget reset is recorded twice (Decisions Log #80, backlog 45): the
    /// reset itself lands on the task stream as TaskReopened(Automatic: false), and this event
    /// records the same grant on the run the human resolved, so the run's own history shows a
    /// human touched it.
    /// </summary>
    [Fact]
    public void A_human_grant_is_recorded_on_the_run()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        projection.Apply(new FakeEvent<CloseoutBudgetGranted>(
            new CloseoutBudgetGranted(id, "Unresolved review comments on the pull request.", Now.AddHours(1))), view);

        view.HumanGrantedAt.Should().Be(Now.AddHours(1));

        RunAggregate run = new();
        run.Apply(new RunDispatched(
            id, DomainId.New(), DomainId.New(), DomainId.New(), 1, DomainId.New(),
            "/tmp/wt", "task/abc", ExecutorMode.Subscription, Now));
        run.Apply(new CloseoutBudgetGranted(id, "CI checks failing on the pull request.", Now.AddHours(1)));
        run.HumanGrantedAt.Should().Be(Now.AddHours(1));
    }

    /// <summary>
    /// The post-PR review watcher's observation (origin: PR #50 sat Delivered for 23 minutes
    /// with a landed Copilot review nobody had read before the merge) replays onto both read
    /// models without moving the run's own state — it is read only by the Delivered phase line.
    /// </summary>
    [Fact]
    public void An_external_review_observation_replays_without_moving_the_run_state()
    {
        RunDetailsProjection projection = new();
        Guid id = DomainId.New();
        RunDetails view = AwaitingReviewRun(projection, id);

        projection.Apply(new FakeEvent<ExternalReviewObserved>(
            new ExternalReviewObserved(id, ExternalReviewState.Landed, 3, ChecksPending: false, Now.AddMinutes(5))), view);

        view.ExternalReviewState.Should().Be(ExternalReviewState.Landed);
        view.ExternalReviewThreadCount.Should().Be(3);
        view.ExternalReviewChecksPending.Should().BeFalse();
        view.State.Should().Be(RunState.AwaitingReview, "the observation is informational only");

        RunAggregate run = new();
        run.Apply(new RunDispatched(
            id, DomainId.New(), DomainId.New(), DomainId.New(), 1, DomainId.New(),
            "/tmp/wt", "task/abc", ExecutorMode.Subscription, Now));
        run.Apply(new PullRequestOpened(id, PullRequestUrl, 7, Now));
        run.Apply(new ExternalReviewObserved(id, ExternalReviewState.RequestedPending, 0, ChecksPending: true, Now.AddMinutes(5)));

        run.ExternalReviewState.Should().Be(ExternalReviewState.RequestedPending);
        run.ExternalReviewThreadCount.Should().Be(0);
        run.ExternalReviewChecksPending.Should().BeTrue();
        run.State.Should().Be(RunState.AwaitingReview);
    }

    private static RunDetails AwaitingReviewRun(RunDetailsProjection projection, Guid id)
    {
        RunDetails view = projection.Create(new FakeEvent<RunDispatched>(new RunDispatched(
            id, DomainId.New(), DomainId.New(), DomainId.New(), 1, DomainId.New(),
            "/tmp/wt", "task/abc", ExecutorMode.Subscription, Now)));
        projection.Apply(new FakeEvent<PullRequestOpened>(new PullRequestOpened(id, PullRequestUrl, 7, Now)), view);
        view.State.Should().Be(RunState.AwaitingReview);
        return view;
    }
}
