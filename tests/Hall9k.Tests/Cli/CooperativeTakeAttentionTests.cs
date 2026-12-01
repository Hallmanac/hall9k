using FluentAssertions;
using Hall9k.Cli.Commands;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.ValueObjects;
using Hall9k.Tests.Fakes;
using Xunit;

namespace Hall9k.Tests.Cli;

/// <summary>
/// Idea 202383dc, item 5's own timeout wording: no answer within the project's own take-timeout
/// names <c>--force</c> as the way on. Pure and database-free, the same
/// <c>TaskShowCommand.ComposePassageLines</c> idiom this file's own sibling tests already follow.
/// </summary>
public sealed class CooperativeTakeAttentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void IsOverdue_is_false_within_the_timeout()
    {
        DateTimeOffset requestedAt = Now - TimeSpan.FromMinutes(29);

        CooperativeTakeAttention.IsOverdue(requestedAt, timeoutMinutes: 30, Now).Should().BeFalse();
    }

    [Fact]
    public void IsOverdue_is_true_past_the_timeout()
    {
        DateTimeOffset requestedAt = Now - TimeSpan.FromMinutes(31);

        CooperativeTakeAttention.IsOverdue(requestedAt, timeoutMinutes: 30, Now).Should().BeTrue();
    }

    [Fact]
    public void ComposeStatusLine_names_force_once_overdue_for_the_requester()
    {
        string line = CooperativeTakeAttention.ComposeStatusLine(
            "28b19893", "Add rate limiting", "node abcd1234", "Picking this back up.", isHolder: false,
            overdue: true, timeoutMinutes: 30, forceApplies: true);

        line.Should().Contain("--force");
        line.Should().Contain("no answer");
        line.Should().Contain("28b19893");
        line.Should().NotContain("h9k task grant");
    }

    [Fact]
    public void ComposeStatusLine_never_offers_force_to_the_requester_before_the_timeout()
    {
        string line = CooperativeTakeAttention.ComposeStatusLine(
            "28b19893", "Add rate limiting", "node abcd1234", "Picking this back up.", isHolder: false,
            overdue: false, timeoutMinutes: 30, forceApplies: true);

        line.Should().NotContain("--force");
        line.Should().NotContain("h9k task grant");
        line.Should().NotContain("h9k task refuse");
    }

    [Fact]
    public void ComposeStatusLine_names_grant_and_refuse_levers_for_the_holder()
    {
        string line = CooperativeTakeAttention.ComposeStatusLine(
            "28b19893", "Add rate limiting", "node abcd1234", "Picking this back up.", isHolder: true,
            overdue: false, timeoutMinutes: 30, forceApplies: true);

        line.Should().NotContain("--force");
        line.Should().Contain("h9k task grant 28b19893");
        line.Should().Contain("h9k task refuse 28b19893");
    }

    [Fact]
    public void ComposeStatusLine_never_offers_force_to_the_holder_once_overdue()
    {
        string line = CooperativeTakeAttention.ComposeStatusLine(
            "28b19893", "Add rate limiting", "node abcd1234", "Picking this back up.", isHolder: true,
            overdue: true, timeoutMinutes: 30, forceApplies: true);

        line.Should().NotContain("--force");
        line.Should().Contain("h9k task grant 28b19893");
        line.Should().Contain("h9k task refuse 28b19893");
    }

    [Fact]
    public void ComposeTaskShowLine_names_force_once_overdue()
    {
        string line = CooperativeTakeAttention.ComposeTaskShowLine("28b19893", overdue: true, timeoutMinutes: 30, forceApplies: true);

        line.Should().Contain("--force");
    }

    [Fact]
    public void ComposeTaskShowLine_names_grant_and_refuse_before_the_timeout()
    {
        string line = CooperativeTakeAttention.ComposeTaskShowLine("28b19893", overdue: false, timeoutMinutes: 30, forceApplies: true);

        line.Should().NotContain("--force");
        line.Should().Contain("h9k task grant 28b19893");
    }

    [Fact]
    public void Neither_line_offers_force_once_overdue_when_the_task_names_no_ledger_holder_to_override()
    {
        string status = CooperativeTakeAttention.ComposeStatusLine(
            "28b19893", "Review acme/web#42", "the node asked", "Room on this node.", isHolder: false,
            overdue: true, timeoutMinutes: 30, forceApplies: false);
        string show = CooperativeTakeAttention.ComposeTaskShowLine("28b19893", overdue: true, timeoutMinutes: 30, forceApplies: false);

        status.Should().NotContain("--force --reason").And.Contain("h9k task take 28b19893 --reason");
        show.Should().NotContain("--force --reason").And.Contain("h9k task take 28b19893 --reason");
    }

    [Fact]
    public void ForceApplies_reads_the_ledger_holder_not_the_claim()
    {
        Guid holder = DomainId.New();
        TaskAggregate held = QueuedReview();
        TaskClaimed claimed = TaskDecider.Claim(held, holder, held.AssignedOwnerId!.Value, DomainId.New(), Now);
        held.Apply(claimed);

        CooperativeTakeAttention.ForceApplies(held).Should().BeTrue("a queue-dispatched claim names a ledger holder");

        // A now-speed follow-up's sentinel claim on that same review: the claim reads as the
        // all-zero node, but the ledger holder it never cleared is still there for --force.
        held.Apply(claimed with { NodeId = Guid.Empty });
        held.ClaimedByNodeId.Should().Be(Guid.Empty);
        CooperativeTakeAttention.ForceApplies(held).Should().BeTrue(
            "h9k task take --force overrides HolderNodeId, which the sentinel claim leaves in place");

        TaskAggregate nowSpeed = QueuedReview();
        nowSpeed.Apply(TaskDecider.ClaimDeliberately(nowSpeed, nowSpeed.AssignedOwnerId!.Value, DomainId.New(), Now, false));
        CooperativeTakeAttention.ForceApplies(nowSpeed).Should().BeFalse("a now-speed claim never writes a ledger holder");

        CooperativeTakeAttention.ForceApplies(QueuedReview()).Should().BeFalse("a queued task has no holder to override");
    }

    private static TaskAggregate QueuedReview()
    {
        Guid owner = DomainId.New();
        (TaskAggregate task, _) = TaskSeed.Start(
            TaskDecider.Add(
                DomainId.New(), DomainId.New(), "Review it", ["done"], TaskType.PrReview, null, null,
                new ExternalReference(WorkItemProvider.GitHubPullRequest, "acme/web#42"), Now, owner),
            owner, Now);
        return task;
    }
}
