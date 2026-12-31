using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace ComputerUpdater;

// A quiet installer can be waiting for a prompt or working in a service we
// cannot inspect. This is a diagnostic signal, never permission to kill or retry.
internal sealed class InstallActivity
{
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
    }
    [DllImport("kernel32.dll")] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeProcessHandle process, out long created,
        out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(SafeProcessHandle process, out IoCounters counters);

    readonly Dictionary<int, (long Start, long Cpu, ulong Bytes)> samples = [];
    InstallProgress.Reading? previous;
    TimeSpan lastProgress, lastActivity, nextSample, nextCheck;
    Task<AppConflict?>? checking;
    internal string? Conflict { get; private set; }
    int pendingActivity;
    internal void Signal() => Interlocked.Exchange(ref pendingActivity, 1);
    internal bool TakeActivity() => Interlocked.Exchange(ref pendingActivity, 0) != 0;
    bool observed;
    bool paused;
    string? stallHint;

    // Track descendants, not WinGet's own spinner, pipe traffic or the updater.
    internal Action<int>? Probe(TimeSpan elapsed)
    {
        if (elapsed < nextSample) return null;
        nextSample = elapsed + TimeSpan.FromSeconds(3);
        return pid =>
        {
            using var handle = OpenProcess(0x1000, false, pid);
            if (handle.IsInvalid || !GetProcessTimes(handle, out var start, out _, out var kernel, out var user)) return;
            GetProcessIoCounters(handle, out var io);
            Record(pid, start, kernel + user, io.ReadBytes + io.WriteBytes);
        };
    }

    internal void Record(int pid, long start, long cpu, ulong bytes)
    {
        // Compare consecutive samples. A slow trickle of timer callbacks or
        // log writes must not accumulate into activity across the entire wait.
        bool known = samples.TryGetValue(pid, out var old) && old.Start == start;
        samples[pid] = (start, cpu, bytes);
        if (known && cpu - old.Cpu < TimeSpan.TicksPerMillisecond * 200 && bytes < old.Bytes + 16384) return;
        Signal();
    }

    internal (string Heading, string Hint, bool Alert) Describe(InstallProgress.Reading reading, TimeSpan now,
        bool prompt, Func<AppConflict?>? detect = null, bool monitorInstaller = true, bool competing = false)
    {
        var phase = reading.Stage;
        bool changed = prompt || previous == null || previous.Stage != phase || previous.Fraction != reading.Fraction ||
            previous.Received != reading.Received || previous.Url != reading.Url;
        if (changed || paused || competing)
            lastProgress = lastActivity = now;
        paused = competing;
        previous = reading;
        bool active = TakeActivity();
        if (active) { observed = true; lastActivity = now; }
        // Preserve a warning already shown, but don't count the competing
        // installer's time or start new conflict probes while waiting.
        if (competing && !changed && !active && stallHint != null)
            return ("Possible stall", stallHint, true);
        stallHint = null;
        if (lastActivity == now)
        {
            Conflict = null;
            checking = null;
            nextCheck = now;
        }

        if (prompt || competing || now - lastProgress < TimeSpan.FromSeconds(20)) return (phase, "", false);
        var quiet = now - lastActivity;
        // An incomplete, measured transfer is its own signal. Unmeasured
        // downloads cannot be diagnosed from a console process.
        if (phase == "Downloading" && monitorInstaller && reading.Fraction is >= 0 and < 1 &&
            now - lastProgress >= TimeSpan.FromSeconds(90))
            return ("Possible stall", $"Download progress hasn’t changed for {MainWindow.Duration(now - lastProgress)}. Check your connection.", true);
        var stalled = monitorInstaller && phase != "Downloading" && observed && quiet >= TimeSpan.FromSeconds(90);
        if (stalled && detect != null && phase is "Installing" or "Removing old version" or "Setup" or "Preparing installer")
        {
            if (checking is { IsCompleted: true })
            {
                Conflict = checking.IsCompletedSuccessfully ? checking.Result?.Message : null;
                checking = null;
            }
            if (checking == null && now >= nextCheck)
            {
                nextCheck = now + TimeSpan.FromSeconds(15);
                checking = Task.Run(detect);
            }
        }
        if (stalled)
        {
            stallHint = $"No progress or installer activity detected for {MainWindow.Duration(quiet)}. " +
                (Conflict ?? "Check for a hidden prompt. Setup may still be running.");
            return ("Possible stall", stallHint, true);
        }
        if (lastActivity > lastProgress && quiet < TimeSpan.FromSeconds(15))
            return (phase, "Installer activity detected. Waiting for a progress report.", false);
        return (phase, $"No new progress reported for {MainWindow.Duration(now - lastProgress)}.", false);
    }
}
