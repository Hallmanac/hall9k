using Hall9k.Daemon.ProcessManagement;

namespace Hall9k.Tests.Fakes;

/// <summary>
/// A host start time and daemon start time a test chooses. <see cref="NeverRestarted"/> reads as a
/// host that booted long before anything a test seeds, so startup adoption behaves as it does for a
/// daemon-only restart; a null host start time reads as an unreadable one.
/// </summary>
public sealed class FakeHostStartClock(DateTimeOffset? hostStartedAt, DateTimeOffset daemonStartedAt) : IHostStartClock
{
    public static FakeHostStartClock NeverRestarted() =>
        new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(10));

    public DateTimeOffset? ReadHostStartedAt() => hostStartedAt;

    public DateTimeOffset DaemonStartedAt => daemonStartedAt;
}
