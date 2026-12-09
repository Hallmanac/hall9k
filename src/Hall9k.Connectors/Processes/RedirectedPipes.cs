using System.Diagnostics;

namespace Hall9k.Connectors.Processes;

/// <summary>
/// Closes the parent's read ends of a child's redirected standard output and standard error, which
/// every site that reads those two properties must do itself.
/// <para>
/// <see cref="Process.Dispose()"/> closes a redirected stream only if the caller never touched the
/// <see cref="Process.StandardOutput"/> or <see cref="Process.StandardError"/> property, and a site
/// that reads the pipe has by definition touched it. On .NET 10 and earlier a stream nobody
/// disposed was eventually closed by its finalizer. On .NET 11 on Windows the parent's read end is
/// an overlapped <see cref="Microsoft.Win32.SafeHandles.SafeFileHandle"/> bound to the thread
/// pool, and its preallocated overlapped is held by a strong handle-table entry, so the handle
/// stays reachable and no finalizer ever runs: each child leaked two handles, plus the buffers
/// and cancellation sources hanging off them, until h9kd 0.22.5 held 90,000 handles and 1.4 GB
/// after 40 minutes of sweeps.
/// </para>
/// <para>
/// Call <see cref="Close"/> from a <c>finally</c> that encloses every read, so the deadline,
/// cancellation and drain-grace exits close the pipes as surely as the ordinary one does. Reads
/// still outstanding when the pipes are closed end with an exception on their own task; a caller
/// that is leaving without them never awaits those tasks, which is the point.
/// </para>
/// </summary>
public static class RedirectedPipes
{
    /// <summary>
    /// Disposes <paramref name="process"/>'s redirected standard output and standard error, each
    /// independently, and never throws: a pipe that was not redirected, a process that never
    /// started and a stream already closed all mean there is nothing left to release.
    /// </summary>
    public static void Close(Process process)
    {
        TryClose(() => process.StandardOutput.Dispose());
        TryClose(() => process.StandardError.Dispose());
    }

    private static void TryClose(Action close)
    {
        try
        {
            close();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or IOException)
        {
            // Not redirected, never started, or already closed: no handle is held through this stream.
        }
    }
}
