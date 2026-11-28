using System.Text.Json;
using FluentAssertions;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Events;
using Xunit;

namespace Hall9k.Tests.Domain;

public sealed class MechanicalRebaseFallbackTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Every_value_round_trips_through_the_event()
    {
        foreach (MechanicalRebaseFallback fallback in MechanicalRebaseFallback.All)
        {
            PullRequestMechanicalRebaseAttempted attempted = new(Guid.Empty, false, "detail", null, Now, fallback);

            PullRequestMechanicalRebaseAttempted? read = JsonSerializer.Deserialize<PullRequestMechanicalRebaseAttempted>(
                JsonSerializer.Serialize(attempted));

            read!.Fallback.Should().Be(fallback);
        }
    }

    [Fact]
    public void An_attempt_recorded_before_the_field_existed_reads_no_fallback()
    {
        PullRequestMechanicalRebaseAttempted? read = JsonSerializer.Deserialize<PullRequestMechanicalRebaseAttempted>(
            """{"Id":"00000000-0000-0000-0000-000000000000","Succeeded":false,"Detail":"x","PushedCommit":null,"AttemptedAt":"2026-09-04T12:00:00+00:00"}""");

        read!.Fallback.Should().BeNull();
    }

    [Fact]
    public void An_unrecognized_value_reads_as_unknown() =>
        MechanicalRebaseFallback.FromInput("retried-later").Should().Be(MechanicalRebaseFallback.Unknown);
}
