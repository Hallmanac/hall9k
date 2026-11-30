using FluentAssertions;
using Hall9k.Connectors.Processes;
using Hall9k.Daemon.Closeout;
using Hall9k.Domain.Features.Run;
using Xunit;

namespace Hall9k.Tests.Daemon;

/// <summary>
/// The pure decisions behind a replay conflict, a branch GitHub reads as mergeable that cannot be
/// replayed commit by commit onto its base: recognising GitHub's refusal, telling a rebase that
/// stopped on unmerged paths from any other git failure, and choosing the follow-up over a park.
/// </summary>
public sealed class ReplayConflictTests
{
    [Theory]
    [InlineData("gh pr merge exited 1: GraphQL: This branch can't be rebased (mergePullRequest)")]
    [InlineData("GraphQL: This branch can’t be rebased (mergePullRequest)")]
    [InlineData("this branch CAN'T BE REBASED")]
    public void GitHubs_rebase_refusal_is_recognised(string message)
    {
        ReplayConflict.IsRebaseRefusal(message).Should().BeTrue();
    }

    [Theory]
    [InlineData("gh pr merge exited 1: Pull Request is not mergeable")]
    [InlineData("HTTP 502: Bad Gateway")]
    [InlineData("")]
    [InlineData(null)]
    public void Any_other_merge_failure_is_not_a_rebase_refusal(string? message)
    {
        ReplayConflict.IsRebaseRefusal(message).Should().BeFalse();
    }

    [Fact]
    public void A_rebase_that_stopped_on_unmerged_paths_is_a_conflict()
    {
        ReplayConflict.StoppedOnUnmergedPaths(
                new ProcessResult(1, "", "error: could not apply 1a2b3c4... second commit"),
                new ProcessResult(0, "tests/Shared.cs\n", ""))
            .Should().BeTrue();
    }

    [Fact]
    public void A_rebase_that_failed_without_unmerged_paths_is_not_a_conflict()
    {
        ReplayConflict.StoppedOnUnmergedPaths(
                new ProcessResult(1, "", "error: cannot rebase: You have unstaged changes."),
                new ProcessResult(0, "\n", ""))
            .Should().BeFalse("a rebase that refused to start leaves nothing unmerged");
    }

    [Fact]
    public void An_unreadable_unmerged_listing_is_not_read_as_a_conflict()
    {
        ReplayConflict.StoppedOnUnmergedPaths(
                new ProcessResult(1, "", "error: could not apply"),
                new ProcessResult(128, "", "fatal: not a git repository"))
            .Should().BeFalse();
    }

    [Fact]
    public void A_rebase_that_succeeded_is_never_a_conflict()
    {
        ReplayConflict.StoppedOnUnmergedPaths(
                new ProcessResult(0, "", ""), new ProcessResult(0, "leftover.cs\n", ""))
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false, false, null)]
    [InlineData(false, true, false, "abandoned")]
    [InlineData(false, false, true, "review-lap")]
    [InlineData(false, false, false, "parked")]
    public void A_behind_base_rebase_takes_the_follow_up_only_when_it_stopped_on_a_conflict(
        bool succeeded, bool abandoned, bool conflicted, string? expected)
    {
        MechanicalRebaseFallback? fallback = ReplayConflict.BehindBaseFallback(succeeded, abandoned, conflicted);

        if (expected is null)
        {
            fallback.Should().BeNull();
        }
        else
        {
            fallback.Should().Be(MechanicalRebaseFallback.FromInput(expected));
        }
    }

    [Theory]
    [InlineData(true, "GitHub refused the rebase merge")]
    [InlineData(false, "the daemon's own behind-base rebase stopped on a conflict")]
    public void The_reason_names_the_replay_the_trigger_and_the_hand_rebase(bool gitHubRefusal, string seenBy)
    {
        ReplayConflictTrigger trigger = gitHubRefusal
            ? ReplayConflictTrigger.GitHubRebaseRefusal
            : ReplayConflictTrigger.BehindBaseRebase;
        string reason = ReplayConflict.Reason(trigger, "77d395fc", "git rebase onto origin/main did not apply cleanly");

        reason.Should().StartWith("The pull request's branch could not be replayed commit by commit onto its base, "
                + "although GitHub reports it mergeable")
            .And.Contain(seenBy)
            .And.Contain("did not apply cleanly")
            .And.Contain("h9k pr resolve 77d395fc --rebase")
            .And.NotContain("conflicts with its base");
    }
}
