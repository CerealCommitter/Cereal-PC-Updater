using System.IO;
using System.Text.RegularExpressions;
using ProcessInfo = ComputerUpdater.RunningApplications.ProcessInfo;

namespace ComputerUpdater;

// Look for live setup processes, including ones left behind after Stop waiting.
// A WinGet process alone might just be listing packages or downloading a file.
internal sealed record CompetingInstaller(ProcessInfo Setup, int? WinGetId, string Product, bool CanReveal = false, bool Multiple = false)
{
    internal string Heading(bool reportedWait)
    {
        if (!reportedWait) return Product == "" ? "Another installer is running" : $"{Product} installer is running";
        return Multiple || WinGetId == null || Product == "" ? "Waiting for another installer" : $"Waiting for {Product} installer to finish";
    }
    internal string Detail
    {
        get
        {
            var start = DateTime.FromFileTime(Setup.Started);
            var stamp = start.ToString(start.Date == DateTime.Today ? "t" : "g");
            return $"{Path.GetFileName(Setup.Path)} (PID {Setup.Id}) started at {stamp}" +
                (WinGetId is int id ? $" under WinGet (PID {id})." : ".");
        }
    }
    internal string Hint => $"Another setup may be delaying this update. {Detail} " +
        (CanReveal ? "Check its window for prompts." : "No installer window is available.");

    static bool IsWinGet(ProcessInfo p) => Path.GetFileName(p.Path).Equals("winget.exe", StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<CompetingInstaller> Find(Dictionary<int, ProcessInfo> processes)
    {
        var cache = Path.Combine(Path.GetTempPath(), "WinGet");
        foreach (var p in processes.Values)
        {
            var file = Path.GetFileName(p.Path);
            if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                file.ToLowerInvariant() is "conhost.exe" or "openconsole.exe" or "winget.exe" or "consent.exe") continue;
            bool child = processes.TryGetValue(p.Parent, out var parent) && parent.Started <= p.Started && IsWinGet(parent);
            // Recognize a detached bootstrapper only in the user's WinGet package cache.
            var folder = Path.GetDirectoryName(p.Path);
            var package = Path.GetFileName(folder) ?? "";
            var parentFolder = Path.GetDirectoryName(folder);
            bool inCache = string.Equals(parentFolder, cache, StringComparison.OrdinalIgnoreCase) ||
                child && string.Equals(Path.GetFileName(parentFolder), "WinGet", StringComparison.OrdinalIgnoreCase);
            var match = inCache ? Regex.Match(package, @"^[a-zA-Z0-9_+-]+\.([a-zA-Z0-9_.+-]+?)\.\d") : Match.Empty;
            if (!child && !match.Success) continue;
            bool git = Regex.IsMatch(file, @"^Git-\d[\d.]*-(?:32-bit|64-bit|arm64)\.exe$", RegexOptions.IgnoreCase);
            bool msi = file.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase);
            if (!match.Success && !git && !msi && !Regex.IsMatch(file,
                @"setup|install|^unins\d*\.exe$|^7z\d+(-[a-z0-9]+)?\.exe$|^vlc-\d[\d.]*-win(32|64)\.exe$", RegexOptions.IgnoreCase)) continue;
            string product = git ? "Git" : msi ? "MSI" : "";
            if (product == "" && match.Success && match.Groups[1].Length <= 20) product = match.Groups[1].Value;
            yield return new(p, child ? p.Parent : null, product);
        }
    }

    // Only follow live, time-ordered parent links. Never reuse a saved HWND or
    // reveal a process based on a PID cached before the user clicked the button.
    internal static HashSet<int> WindowOwners(ProcessInfo setup, Dictionary<int, ProcessInfo> processes)
    {
        if (!processes.TryGetValue(setup.Id, out var live) || live != setup) return [];
        return InstallerWindows.Tree(setup.Id, processes.Values.Where(p =>
            processes.TryGetValue(p.Parent, out var parent) && p.Started >= parent.Started &&
            Path.GetFileName(p.Path).ToLowerInvariant() is not ("conhost.exe" or "openconsole.exe" or "consent.exe"))
            .Select(p => (p.Id, p.Parent)));
    }

    internal static CompetingInstaller? Choose(IReadOnlyList<CompetingInstaller> candidates, Func<ProcessInfo, bool> hasWindow)
    {
        CompetingInstaller? first = null;
        foreach (var other in candidates.OrderBy(x => x.WinGetId == null).ThenBy(x => x.Setup.Started))
        {
            first ??= other;
            if (hasWindow(other.Setup)) return other with { CanReveal = true, Multiple = candidates.Count > 1 };
        }
        return first != null && candidates.Count > 1 ? first with { Multiple = true } : first;
    }

    internal static CompetingInstaller? Check(int ignoreRoot)
    {
        var processes = RunningApplications.SessionProcesses(ignoreRoot).ToDictionary(p => p.Id);
        var candidates = Find(processes).ToList();
        if (candidates.Count == 0) return null;
        var consent = InstallerWindows.ConsentPending(InstallerWindows.Processes());
        return Choose(candidates, setup => !consent &&
            InstallerWindows.InspectTree(WindowOwners(setup, processes), consent).Window != 0);
    }

    internal static Task<CompetingInstaller?> Probe(int ignoreRoot)
    {
        var task = Task.Run(() => Check(ignoreRoot));
        // A timeout, stage change or finished update can outlive the UI task
        // that would otherwise observe this optional probe's exception.
        _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        return task;
    }

    internal bool Reveal()
    {
        var processes = RunningApplications.SessionProcesses(0).ToDictionary(p => p.Id);
        var windows = InstallerWindows.InspectTree(WindowOwners(Setup, processes),
            InstallerWindows.ConsentPending(InstallerWindows.Processes()));
        return !windows.Consent && windows.Reveal();
    }
}

// One probe at a time. Discard an outstanding result on a stage or worker
// change, including when the helper switches to the actual WinGet PID.
internal sealed class InstallerCheck
{
    internal Func<int, Task<CompetingInstaller?>> Probe { get; init; } = CompetingInstaller.Probe;
    int root;
    TimeSpan next;
    Task<CompetingInstaller?>? pending;
    CompetingInstaller? latest;

    internal CompetingInstaller? Sample(int pid, TimeSpan now, bool waiting)
    {
        if (!waiting || pid <= 0 || pid != root)
        {
            root = 0;
            latest = null;
            if (pending is { IsCompleted: false }) return null;
            pending = null;
            if (!waiting || pid <= 0) return null;
            root = pid;
            next = now + TimeSpan.FromSeconds(2);
        }
        if (pending is { IsCompleted: true })
        {
            latest = pending.IsCompletedSuccessfully ? pending.Result : null;
            pending = null;
        }
        if (pending == null && now >= next)
        {
            next = now + TimeSpan.FromSeconds(3);
            pending = Probe(pid);
        }
        return latest;
    }
}
