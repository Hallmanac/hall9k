using FluentAssertions;
using Hall9k.Daemon;
using Hall9k.Daemon.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hall9k.Tests.Daemon;

/// <summary>When the message sweep loop starts its next round: at once after this node's own push or
/// while a peer's catch-up answer is unfinished, otherwise after the jittered poll interval.</summary>
public sealed class MessageSweepLoopDelayTests
{
    private static readonly NullLogger<MessageSweepLoop> Logger = NullLogger<MessageSweepLoop>.Instance;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_push_or_an_unfinished_answer_starts_the_next_round_without_waiting(bool justPushed, bool answerInProgress)
    {
        MessageSweepResult sweep = new(ActiveCadence: false, justPushed, answerInProgress);

        MessageSweepLoop.DelayAfter(sweep, new DaemonOptions(), Logger).Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_round_with_neither_waits_the_poll_interval(bool activeCadence)
    {
        DaemonOptions options = new();
        MessageSweepResult sweep = new(activeCadence, JustPushed: false, AnswerInProgress: false);

        TimeSpan delay = MessageSweepLoop.DelayAfter(sweep, options, Logger);

        int minimum = activeCadence ? options.MessageActivePollMinSeconds : options.MessageIdlePollMinSeconds;
        delay.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(minimum));
    }
}
