using FluentAssertions;
using Hall9k.Cli.Commands;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Xunit;

namespace Hall9k.Tests.Cli;

/// <summary>
/// The <b>Mechanical rebase</b> line's label reads what followed a fallback off the recorded fact:
/// a semi-linear behind-base park or abandonment must not claim the review lap only the conflict path takes.
/// </summary>
public sealed class TaskShowMechanicalRebaseLabelTests
{
    [Fact]
    public void A_clean_push_reads_as_clean_pushed() =>
        TaskShowCommand.MechanicalRebaseOutcomeLabel(new RunDetails { LastMechanicalRebaseSucceeded = true })
            .Should().Contain("clean-pushed");

    [Fact]
    public void A_fallback_recorded_before_the_fact_existed_reads_as_the_review_lap() =>
        TaskShowCommand.MechanicalRebaseOutcomeLabel(new RunDetails { LastMechanicalRebaseSucceeded = false })
            .Should().Contain("fell back to the full review lap");

    [Fact]
    public void A_conflict_path_fallback_reads_as_the_review_lap() =>
        TaskShowCommand.MechanicalRebaseOutcomeLabel(new RunDetails
        {
            LastMechanicalRebaseSucceeded = false,
            LastMechanicalRebaseFallback = MechanicalRebaseFallback.ReviewLap,
        }).Should().Contain("fell back to the full review lap");

    [Fact]
    public void A_behind_base_park_reads_as_a_park_and_never_as_a_review_lap()
    {
        string label = TaskShowCommand.MechanicalRebaseOutcomeLabel(new RunDetails
        {
            LastMechanicalRebaseSucceeded = false,
            LastMechanicalRebaseFallback = MechanicalRebaseFallback.Parked,
        });

        label.Should().Contain("parked for a hand rebase");
        label.Should().NotContain("review lap");
    }

    [Fact]
    public void An_abandoned_attempt_reads_as_untouched_and_never_as_a_review_lap()
    {
        string label = TaskShowCommand.MechanicalRebaseOutcomeLabel(new RunDetails
        {
            LastMechanicalRebaseSucceeded = false,
            LastMechanicalRebaseFallback = MechanicalRebaseFallback.Abandoned,
        });

        label.Should().Contain("abandoned untouched");
        label.Should().NotContain("review lap");
    }
}
