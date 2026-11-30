namespace Hall9k.Daemon.ProcessManagement;

/// <summary>
/// When the host last started and when this daemon process started: the two times startup adoption
/// compares a run's stage against to tell a host restart from a daemon-only restart.
/// </summary>
public interface IHostStartClock
{
    /// <summary>
    /// The host's last boot, read from the record the operating system keeps, or null when it cannot
    /// be read. Never derived from a monotonic uptime counter, which stops during sleep on macOS and
    /// Linux and would make a laptop that slept read as rebooted.
    /// </summary>
    DateTimeOffset? ReadHostStartedAt();

    /// <summary>When this daemon process started.</summary>
    DateTimeOffset DaemonStartedAt { get; }
}
