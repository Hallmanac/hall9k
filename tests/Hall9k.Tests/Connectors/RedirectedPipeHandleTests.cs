using System.ComponentModel;
using System.Diagnostics;
using FluentAssertions;
using Hall9k.Connectors.Processes;
using Hall9k.Daemon.ProcessManagement;
using Xunit;

namespace Hall9k.Tests.Connectors;

/// <summary>
/// A test collection that runs alone: these tests count the whole test process's handles, so any
/// other test spawning a child or opening a file at the same moment would be read as a leak.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessHandleCountCollection
{
    public const string Name = "ProcessHandleCount";
}

/// <summary>
/// The parent's read end of a child's redirected stdout or stderr must not outlive the call that
/// read it. On .NET 11 on Windows that end is an overlapped <see cref="Microsoft.Win32.SafeHandles.SafeFileHandle"/>
/// bound to the thread pool, which its own preallocated overlapped roots, so the finalizer can
/// never close it; <see cref="Process.Dispose()"/> closes a redirected stream only if nothing ever
/// read the <c>StandardOutput</c> or <c>StandardError</c> property. A site that reads the property
/// and then relies on disposing the <see cref="Process"/> therefore leaked two handles per child
/// for the life of the daemon (h9kd 0.22.5 reached 90,000 handles and 1.4 GB in 40 minutes).
/// </summary>
[Collection(ProcessHandleCountCollection.Name)]
[Trait("Category", "RealProcessSpawn")]
public sealed class RedirectedPipeHandleTests
{
    private const int Iterations = 200;

    /// <summary>
    /// Far below what a leak shows (two handles per child is 400 over the loop) and far above the
    /// noise of a thread pool growing a thread or the runtime opening a lazily created handle.
    /// </summary>
    private const int AllowedGrowth = 50;

    /// <summary>
    /// The ended-at-the-deadline variants wait out a real timeout each lap, so they run fewer laps
    /// and hold the growth to a share of the range: a leak is two handles a lap, 60 over these.
    /// </summary>
    private const int TimeoutIterations = 30;

    private const int TimeoutAllowedGrowth = 20;

    [Fact]
    public async Task ExternalProcess_Runner_leaves_no_pipe_handle_behind()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string directory = Directory.GetCurrentDirectory();
        string[] arguments = ["/c", "echo", "hello"];

        int growth = await HandleGrowthAsync(async () =>
        {
            ProcessResult result = await ExternalProcess.Runner(
                CommandInterpreter(), arguments, directory, CancellationToken.None);
            result.ExitCode.Should().Be(0);
            result.StandardOutput.Should().Contain("hello");
        });

        growth.Should().BeLessThan(AllowedGrowth, "each run's two redirected pipe ends must be closed when it returns");
    }

    [Fact]
    public async Task ExternalProcess_Runner_leaves_no_pipe_handle_behind_when_the_deadline_ends_the_child()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string directory = Directory.GetCurrentDirectory();
        ProcessRunner runner = ExternalProcess.RunnerWithDeadline(TimeSpan.FromMilliseconds(300));

        int growth = await HandleGrowthAsync(
            async () =>
            {
                Func<Task> run = () => runner(
                    "ping", ["-n", "30", "127.0.0.1"], directory, CancellationToken.None);
                await run.Should().ThrowAsync<TimeoutException>();
            },
            iterations: TimeoutIterations);

        growth.Should().BeLessThan(TimeoutAllowedGrowth, "a child ended at the deadline must not strand its pipes either");
    }

    [Fact]
    public async Task ProcessManagerBase_ReadOutputWithBoundedWait_leaves_no_pipe_handle_behind()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        int growth = await HandleGrowthAsync(() =>
        {
            using Process process = new()
            {
                StartInfo = new ProcessStartInfo(CommandInterpreter())
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
            };
            process.StartInfo.ArgumentList.Add("/c");
            process.StartInfo.ArgumentList.Add("echo");
            process.StartInfo.ArgumentList.Add("hello");
            process.Start();

            ProcessManagerBase.ReadOutputWithBoundedWait(process, TimeSpan.FromSeconds(30))
                .Should().Contain("hello");
            return Task.CompletedTask;
        });

        growth.Should().BeLessThan(AllowedGrowth, "each bounded read's two redirected pipe ends must be closed when it returns");
    }

    [Fact]
    public async Task ProcessManagerBase_ReadOutputWithBoundedWait_leaves_no_pipe_handle_behind_when_it_times_out()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        int growth = await HandleGrowthAsync(
            () =>
            {
                using Process process = new()
                {
                    StartInfo = new ProcessStartInfo("ping")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                    },
                };
                process.StartInfo.ArgumentList.Add("-n");
                process.StartInfo.ArgumentList.Add("30");
                process.StartInfo.ArgumentList.Add("127.0.0.1");
                process.Start();

                ProcessManagerBase.ReadOutputWithBoundedWait(process, TimeSpan.FromMilliseconds(300))
                    .Should().BeEmpty();
                return Task.CompletedTask;
            },
            iterations: TimeoutIterations);

        growth.Should().BeLessThan(TimeoutAllowedGrowth, "a helper killed at the timeout must not strand its pipes either");
    }

    private static string CommandInterpreter() =>
        Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comSpec
            ? comSpec
            : throw new Win32Exception("ComSpec is not set, so there is no command interpreter to spawn.");

    /// <summary>
    /// How many handles the test process gained across <paramref name="iterations"/> runs of
    /// <paramref name="body"/>. One warm-up run goes first, and both counts are taken after a full
    /// collection, so what remains is rooted handles rather than ones a finalizer is about to close.
    /// </summary>
    private static async Task<int> HandleGrowthAsync(Func<Task> body, int iterations = Iterations)
    {
        await body();
        int before = SettledHandleCount();
        for (int i = 0; i < iterations; i++)
        {
            await body();
        }

        return SettledHandleCount() - before;
    }

    private static int SettledHandleCount()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using Process self = Process.GetCurrentProcess();
        return self.HandleCount;
    }
}
