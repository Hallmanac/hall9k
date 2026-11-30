using System.Diagnostics;
using FluentAssertions;
using Hall9k.Daemon.ProcessManagement;
using Xunit;

namespace Hall9k.Tests.Daemon;

/// <summary>
/// The real boot-time read, run on whichever OS executes the suite, so an unreadable start time is
/// never the normal outcome on a supported platform.
/// </summary>
public sealed class OperatingSystemHostStartClockTests
{
    [Fact]
    public void Reads_a_host_start_before_this_process_started_and_not_in_the_future()
    {
        OperatingSystemHostStartClock clock = new();

        DateTimeOffset? hostStartedAt = clock.ReadHostStartedAt();

        using Process current = Process.GetCurrentProcess();
        DateTimeOffset processStartedAt = new(current.StartTime.ToUniversalTime(), TimeSpan.Zero);
        hostStartedAt.Should().NotBeNull("every supported platform keeps a boot-time record");
        hostStartedAt!.Value.Should().BeBefore(processStartedAt);
        hostStartedAt.Value.Should().BeOnOrBefore(DateTimeOffset.UtcNow);
    }

    [Fact]
    public void The_daemon_start_is_this_process_start()
    {
        OperatingSystemHostStartClock clock = new();

        using Process current = Process.GetCurrentProcess();
        clock.DaemonStartedAt.Should().Be(new DateTimeOffset(current.StartTime.ToUniversalTime(), TimeSpan.Zero));
    }

    [Fact]
    public void The_linux_record_is_the_btime_line_of_proc_stat()
    {
        string[] procStat =
        [
            "cpu  2255 34 2290 22625563 6290 127 456 0 0 0",
            "intr 114930548 113199788 3 0 5 263 0 4 [... 50 more items]",
            "ctxt 1990473",
            "btime 1062191376",
            "processes 2915",
        ];

        OperatingSystemHostStartClock.ReadLinux(procStat)
            .Should().Be(DateTimeOffset.FromUnixTimeSeconds(1062191376));
        OperatingSystemHostStartClock.ReadLinux(["cpu  1 2 3"]).Should().BeNull();
    }
}
