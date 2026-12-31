using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;

namespace ComputerUpdater;

internal sealed class InstallProgress
{
    public int ProcessId;
    (string Stage, CompetingInstaller? Other, TimeSpan Until)? revealFailure;
    internal CompetingInstaller? Other;
    internal void RevealFailed() => revealFailure = (Stage, Other, Elapsed.Elapsed + TimeSpan.FromSeconds(10));
    internal string WithRevealHint(string hint, bool consent)
    {
        if (revealFailure is not { } failure) return hint;
        if (consent || Stage != failure.Stage || Other != failure.Other || Elapsed.Elapsed >= failure.Until)
        {
            revealFailure = null;
            return hint;
        }
        return (hint.Length == 0 ? "" : hint + "\n") + "Use Alt+Tab or the taskbar to switch to the installer.";
    }
    internal sealed record Reading(string Stage, double? Fraction = null, string Amount = "", Uri? Url = null,
        double Received = 0, double Total = 0, bool Minimized = false)
    {
        internal string Label => Fraction is double ratio ? $"{Stage} {Percentage(ratio)}%" : Stage;
        internal static int Percentage(double ratio) => ratio >= 1 ? 100 : Math.Min(99, (int)Math.Floor(ratio * 100 + 1e-9));
    }
    volatile Reading reading = new("Preparing update");
    public string Stage { get => reading.Stage; set => reading = new(value); }
    internal Reading Latest => reading;
    internal void Receive(Reading update) => reading = update;
    public readonly Stopwatch Elapsed = Stopwatch.StartNew();
    internal readonly InstallActivity Activity = new();
    static readonly Regex sizes = new(@"(?<a>\d+(?:\.\d+)?)\s*(?<unitA>[KMGT]?i?B)\s*/\s*(?<b>\d+(?:\.\d+)?)\s*(?<unitB>[KMGT]?i?B)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex percent = new(@"(?:^|\s)(\d{1,3})\s*%\s*$", RegexOptions.NonBacktracking);

    public void Observe(string line)
    {
        line = line.Trim();
        if (line.StartsWith("Downloading ", StringComparison.OrdinalIgnoreCase))
        {
            var address = line["Downloading ".Length..].Trim();
            reading = new("Downloading", Url: Uri.TryCreate(address, UriKind.Absolute, out var url) &&
                url.Scheme is "http" or "https" ? url : null);
        }
        else if (line.Contains("verified installer hash", StringComparison.OrdinalIgnoreCase)) Stage = "Preparing installer";
        else if (line.Contains("uninstalling previous", StringComparison.OrdinalIgnoreCase)
            || line.Contains("removing previous", StringComparison.OrdinalIgnoreCase)
            || line.Contains("starting package uninstall", StringComparison.OrdinalIgnoreCase)) Stage = "Removing old version";
        else if (line.Contains("Starting package install", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Starting package upgrade", StringComparison.OrdinalIgnoreCase)) Stage = "Installing";
        else if (line.Contains("waiting for another", StringComparison.OrdinalIgnoreCase)) Stage = "Waiting for another installer";
        else if (line.Contains("Successfully installed", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("Successfully upgraded", StringComparison.OrdinalIgnoreCase)) Stage = "Finishing";
        else if (Stage is "Downloading" or "Installing" or "Removing old version")
        {
            var size = sizes.Match(line);
            if (Stage == "Downloading" && size.Success)
            {
                double Bytes(string value, string unit)
                {
                    if (!double.TryParse(size.Groups[value].Value, CultureInfo.InvariantCulture, out var n)) return double.NaN;
                    int power = "BKMGT".IndexOf(char.ToUpperInvariant(size.Groups[unit].Value[0]));
                    return n * Math.Pow(1024, power);
                }
                var received = Bytes("a", "unitA");
                var total = Bytes("b", "unitB");
                var ratio = received / total;
                if (ratio is >= 0 and <= 1 && double.IsFinite(total))
                    reading = new("Downloading", ratio, Regex.Replace(size.Value.Trim(), @"([KMGT])B", "$1iB", RegexOptions.IgnoreCase), reading.Url, received, total);
            }
            else if (percent.Match(line) is { Success: true } match && int.TryParse(match.Groups[1].Value, out var number) && number <= 100)
                reading = new(Stage, number / 100d);
        }
    }

    public (string Heading, string Hint, bool Alert) Describe(InstallerWindows windows, Reading? snapshot = null,
        Func<AppConflict?>? detect = null, bool monitorInstaller = true)
    {
        var reading = snapshot ?? Latest;
        var phase = reading.Stage;
        var competing = Other != null && CanBeWaiting(reading, windows);
        var result = Activity.Describe(reading, Elapsed.Elapsed, windows.Consent || windows.Minimized ||
            reading.Minimized || phase == "Review Windows terms", detect, monitorInstaller,
            competing || phase == "Waiting for another installer");
        if (windows.Consent) return ("Check Windows approval", "Check the request and file path. Decline if you’re unsure.", true);
        if (windows.Minimized || reading.Minimized) return ("Installer minimized", "Open the installer to check for prompts.", true);
        if (phase == "Review Windows terms") return (phase, "Switch to the Windows license terms to continue.", true);
        if (competing && Other is { } other)
        {
            if (result.Alert) return (result.Heading, result.Hint + "\n" + other.Hint, true);
            return (other.Heading(phase == "Waiting for another installer"), other.Hint, true);
        }
        if (result.Hint != "") return result;
        if (phase == "Preparing update" && Elapsed.Elapsed.TotalSeconds >= 3)
            return (phase, "Waiting for WinGet to report progress…", false);
        return (phase, "", false);
    }

    internal static bool CanBeWaiting(Reading reading, InstallerWindows windows) =>
        reading.Stage is "Preparing installer" or "Waiting for another installer" &&
        !reading.Minimized && !windows.Minimized && !windows.Consent && windows.Window == 0;
}

public partial class MainWindow
{
    InstallProgress? current;
    InstallProgressView? installView;
    bool stopAfterCurrent;
    CancellationTokenSource? tracking;
    internal static string Duration(TimeSpan time) => time.TotalHours >= 1
        ? $"{(int)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}" : $"{time.Minutes:D2}:{time.Seconds:D2}";

    static async Task<T> WaitForOperation<T>(Task<T> task, CancellationToken token)
    {
        await WaitForOperation((Task)task, token);
        return await task;
    }

    static async Task WaitForOperation(Task task, CancellationToken token)
    {
        try { await task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    void RevealInstaller(object sender, RoutedEventArgs e)
    {
        if (current == null) return;
        if (current.Other is { } other)
        {
            if (!other.Reveal()) current.RevealFailed();
            return;
        }
        var windows = InstallerWindows.Inspect(current.ProcessId);
        if (!windows.Consent && !windows.Reveal())
            current.RevealFailed();
    }

    async Task<bool> InstallOne(Entry entry, InstallProgressView view, Func<Entry, InstallProgress, Task<bool>> install)
    {
        var progress = new InstallProgress();
        var meter = new InstallMeter();
        var rate = new DownloadRate();
        current = progress;
        string? lastAlert = null, lastConflict = null;
        string oldStamp = Stamp.Text;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        var competition = new InstallerCheck();
        TaskbarItemInfo = new TaskbarItemInfo();
        void Update()
        {
            var root = progress.ProcessId;
            bool app = entry.Package != "" && entry.UpdateId == "";
            var windows = capture ? default : InstallerWindows.Inspect(root,
                !app || entry.NeedsAdmin ? null : progress.Activity.Probe(progress.Elapsed.Elapsed));
            var reading = capture || entry.NeedsAdmin ? progress.Latest : meter.Sample(progress.Latest, windows);
            progress.Other = competition.Sample(root, progress.Elapsed.Elapsed,
                !capture && app && InstallProgress.CanBeWaiting(reading, windows));
            var (heading, hint, alert) = progress.Describe(windows, reading,
                capture || !app ? null : () => RunningApplications.Conflict(entry, ignoreRoot: root), monitorInstaller: app);
            var elapsed = progress.Elapsed.Elapsed;
            hint = progress.WithRevealHint(hint, windows.Consent);
            if (hint.Length == 0) hint = rate.Describe(reading, elapsed.TotalSeconds);
            if (alert && lastAlert != heading)
            {
                InstallerWindows.Flash(new WindowInteropHelper(this).Handle);
                if (alert) System.Media.SystemSounds.Exclamation.Play();
                Note($"{entry.Name} • {heading} • {hint}");
            }
            lastAlert = alert ? heading : null;
            if (progress.Activity.Conflict is { } detail && detail != lastConflict) Note($"Possible conflict • {detail}");
            lastConflict = progress.Activity.Conflict;
            TaskbarItemInfo.ProgressState = alert ? TaskbarItemProgressState.Paused :
                reading.Fraction != null ? TaskbarItemProgressState.Normal : TaskbarItemProgressState.Indeterminate;
            TaskbarItemInfo.ProgressValue = reading.Fraction ?? 0;
            var label = alert ? heading : reading.Label;
            Title = $"{label} • {entry.Name} — {UpdaterRelease.WindowTitle}";
            Summary.Text = label;
            Progress.IsIndeterminate = reading.Fraction == null || alert;
            Progress.Value = (reading.Fraction ?? 0) * Progress.Maximum;
            Description.Text = hint.Length == 0 ? entry.Name : hint;
            Description.ToolTip = entry.Name + " • " + label + (hint.Length == 0 ? "" : "\n" + hint);
            Stamp.Text = $"{view.Position}   ·   {Duration(elapsed)}   ·   {entry.Name}";
            bool reveal = progress.Other?.CanReveal ?? (windows.Window != 0 && !windows.Consent);
            var revealLabel = progress.Other == null ? "Show installer" : "Show other installer";
            ShowInstaller.Content = revealLabel;
            ShowInstaller.Visibility = reveal ? Visibility.Visible : Visibility.Collapsed;
            view.Report(entry, reading, heading, hint, alert, reveal, revealLabel);
        }
        Status("Preparing update", entry.Name, "View progress", true);
        timer.Tick += (_, _) => Update();
        try
        {
            Update();
            timer.Start();
            return await WaitForOperation(install(entry, progress), tracking!.Token);
        }
        finally
        {
            timer.Stop();
            Progress.IsIndeterminate = true;
            Progress.Value = 0;
            Note($"{entry.Name} • {progress.Elapsed.Elapsed.TotalSeconds:N0}s elapsed");
            current = null;
            Title = UpdaterRelease.WindowTitle;
            Stamp.Text = oldStamp;
            TaskbarItemInfo = null;
            ShowInstaller.Visibility = Visibility.Collapsed;
            Action.IsEnabled = false;
        }
    }
}
