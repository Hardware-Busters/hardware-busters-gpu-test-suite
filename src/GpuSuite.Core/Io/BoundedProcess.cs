using System.Diagnostics;
using System.Text;

namespace GpuSuite.Core.Io;

/// <summary>Result of a bounded hidden subprocess execution.</summary>
public sealed record BoundedProcessResult(
    bool Started,
    bool TimedOut,
    int ExitCode,
    string StandardOutput,
    string StandardError);

/// <summary>
/// Runs a short-lived external tool hidden (<c>CreateNoWindow = true</c>, <c>UseShellExecute = false</c>)
/// while draining stdout and stderr concurrently to avoid pipe-buffer deadlocks, enforcing a hard timeout,
/// terminating the entire process tree on timeout/cancellation, and propagating caller cancellation.
/// </summary>
public static class BoundedProcess
{
    public static async Task<BoundedProcessResult> RunAsync(
        ProcessStartInfo startInfo,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        using var proc = new Process { StartInfo = startInfo };
        if (!proc.Start())
            return new BoundedProcessResult(false, false, -1, "", "");

        var stdoutTask = ReadStreamSafeAsync(proc.StandardOutput);
        var stderrTask = ReadStreamSafeAsync(proc.StandardError);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            linked.CancelAfter(timeout);

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            await DrainAfterKillAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);
            timedOut = true;
        }

        string stdout;
        string stderr;
        if (timedOut)
        {
            stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "";
            stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";
            return new BoundedProcessResult(true, true, -1, stdout, stderr);
        }

        // Wait briefly for inherited stdout/stderr writers to flush; if a grandchild kept the pipes open,
        // stop waiting rather than hanging forever.
        var drain = Task.WhenAll(stdoutTask, stderrTask);
        using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await drain.WaitAsync(drainCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { TryKillTree(proc); }

        stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "";
        stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";
        int exitCode = -1;
        try { exitCode = proc.ExitCode; } catch { }
        return new BoundedProcessResult(true, false, exitCode, stdout, stderr);
    }

    /// <summary>Synchronous wrapper safe to call from UI or worker threads without deadlocking a sync context.</summary>
    public static BoundedProcessResult Run(ProcessStartInfo startInfo, TimeSpan timeout)
        => Task.Run(() => RunAsync(startInfo, timeout)).GetAwaiter().GetResult();

    private static async Task<string> ReadStreamSafeAsync(StreamReader reader)
    {
        try { return await reader.ReadToEndAsync().ConfigureAwait(false); }
        catch { return ""; }
    }

    private static async Task DrainAfterKillAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        try
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(grace.Token).ConfigureAwait(false);
        }
        catch { /* best-effort drain after kill */ }
    }

    private static void TryKillTree(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
        catch { /* process already exited or inaccessible */ }
    }
}
