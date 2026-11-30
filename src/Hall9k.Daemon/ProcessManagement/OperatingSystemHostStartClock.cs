using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Hall9k.Daemon.ProcessManagement;

/// <summary>
/// Reads the host's boot time from the record each supported operating system keeps:
/// <c>kern.boottime</c> on macOS, the <c>btime</c> line of <c>/proc/stat</c> on Linux, and the
/// kernel's boot time from <c>NtQuerySystemInformation</c> on Windows. Any failure reads as null,
/// which adoption treats as "could not tell", never as "did not restart".
/// </summary>
public sealed class OperatingSystemHostStartClock : IHostStartClock
{
    private readonly Lazy<DateTimeOffset> _daemonStartedAt = new(ReadOwnProcessStart);

    public DateTimeOffset DaemonStartedAt => _daemonStartedAt.Value;

    public DateTimeOffset? ReadHostStartedAt()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                return ReadMacOs();
            }

            if (OperatingSystem.IsLinux())
            {
                return ReadLinux(File.ReadLines("/proc/stat"));
            }

            return OperatingSystem.IsWindows()
                ? ReadWindows()
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The <c>btime</c> line of <c>/proc/stat</c>: seconds since the epoch at boot.</summary>
    internal static DateTimeOffset? ReadLinux(IEnumerable<string> procStatLines)
    {
        foreach (string line in procStatLines)
        {
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields is ["btime", string seconds]
                && long.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out long epochSeconds))
            {
                return DateTimeOffset.FromUnixTimeSeconds(epochSeconds);
            }
        }

        return null;
    }

    private static DateTimeOffset? ReadMacOs()
    {
        Timeval bootTime = default;
        nint size = Marshal.SizeOf<Timeval>();
        return sysctlbyname("kern.boottime", ref bootTime, ref size, 0, 0) == 0 && bootTime.Seconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(bootTime.Seconds).AddTicks(bootTime.Microseconds * 10L)
            : null;
    }

    private static DateTimeOffset? ReadWindows()
    {
        SystemTimeOfDayInformation information = default;
        int status = NtQuerySystemInformation(
            SystemTimeOfDayInformationClass, ref information, Marshal.SizeOf<SystemTimeOfDayInformation>(), out int _);
        return status == 0 && information.BootTime > 0
            ? DateTimeOffset.FromFileTime(information.BootTime).ToUniversalTime()
            : null;
    }

    private static DateTimeOffset ReadOwnProcessStart()
    {
        using Process current = Process.GetCurrentProcess();
        return new DateTimeOffset(current.StartTime.ToUniversalTime(), TimeSpan.Zero);
    }

    private const int SystemTimeOfDayInformationClass = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct Timeval
    {
        public long Seconds;
        public int Microseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTimeOfDayInformation
    {
        public long BootTime;
        public long CurrentTime;
        public long TimeZoneBias;
        public uint TimeZoneId;
        public uint Reserved;
        public ulong BootTimeBias;
        public ulong SleepTimeBias;
    }

    [DllImport("libc", EntryPoint = "sysctlbyname", SetLastError = true)]
    private static extern int sysctlbyname(string name, ref Timeval oldValue, ref nint oldLength, nint newValue, nint newLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int informationClass, ref SystemTimeOfDayInformation information, int informationLength, out int returnLength);
}
