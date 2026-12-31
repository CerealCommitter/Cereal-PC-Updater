using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace ComputerUpdater;

internal enum AppDecision { Proceed, Skip, Cancel }
internal enum RunningChoice { Close, Check, TryOpen, Skip, Cancel }

internal static partial class RunningApplications
{
    internal sealed record Instance(int Pid, long Started, string Image, int Windows, nint Window, bool Elevated);
    internal static bool Greenshot(Entry item) => item.Package.Equals("Greenshot.Greenshot", StringComparison.OrdinalIgnoreCase);

    static string LocalPath(string value)
    {
        try
        {
            var path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
            if (!Regex.IsMatch(path, @"^[A-Za-z]:\\") || !Path.IsPathFullyQualified(path)) return "";
            path = Path.GetFullPath(path);
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (path.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase) ||
                path.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return "";
            return path;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return ""; }
    }

    static bool SharedImage(string name) => Regex.IsMatch(name,
        @"^(unins.*|setup|install|update|updater|launcher|dotnet|msiexec|rundll32|explorer|cmd|powershell|pwsh|winget|computerupdater|cerealpcupdater)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string? Image(Entry item)
    {
        if (item.Group != "Applications" || !item.Ready || item.Package == "" || item.UpdateId != "") return null;
        var icon = LocalPath(Scanner.IconPath(item.Icon));
        var folder = LocalPath(item.InstallDir);
        string name = Path.GetFileNameWithoutExtension(icon);
        if (icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !SharedImage(name) &&
            (folder == "" ? item.Package.EndsWith("." + name, StringComparison.OrdinalIgnoreCase) ||
                item.Name.Equals(name, StringComparison.OrdinalIgnoreCase) :
                icon.StartsWith(Path.TrimEndingDirectorySeparator(folder) + "\\", StringComparison.OrdinalIgnoreCase)) &&
            (!Greenshot(item) || name.Equals("Greenshot", StringComparison.OrdinalIgnoreCase)))
            return icon;

        // No process-name-only matches. Require the installed directory and a known or exact executable.
        if (folder == "") return null;
        var stem = item.Package.Split('.').Last();
        if (item.Package.Equals("Microsoft.VisualStudioCode", StringComparison.OrdinalIgnoreCase)) stem = "Code";
        else if (!Greenshot(item) && !stem.Equals(item.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (!Regex.IsMatch(stem, @"^[a-zA-Z0-9_-]+$") || SharedImage(stem)) return null;
        return LocalPath(Path.Combine(folder, stem + ".exe")) is { Length: > 0 } path ? path : null;
    }

    static readonly int sessionId = CurrentSession();
    static int CurrentSession() { using var self = Process.GetCurrentProcess(); return self.SessionId; }

    [DllImport("kernel32.dll")] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(
        SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeProcessHandle process, out long created,
        out long exited, out long kernel, out long user);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")] static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int size, out int used);

    static bool Elevated(SafeProcessHandle handle)
    {
        if (!OpenProcessToken(handle, 8, out var token)) return true; // TOKEN_QUERY
        using (token) return !GetTokenInformation(token, 20, out int elevated, sizeof(int), out _) || elevated != 0;
    }

    static Instance? Inspect(Process process, string image)
    {
        if (process.Id == Environment.ProcessId || process.SessionId != sessionId) return null;
        using var handle = OpenProcess(0x1000, false, process.Id); // PROCESS_QUERY_LIMITED_INFORMATION
        int size = 32768;
        var path = new StringBuilder(size);
        if (handle.IsInvalid || !QueryFullProcessImageName(handle, 0, path, ref size) ||
            !string.Equals(path.ToString(), image, StringComparison.OrdinalIgnoreCase) ||
            !GetProcessTimes(handle, out var created, out _, out _, out _)) return null;
        var (count, window) = InstallerWindows.AppWindows(process.Id);
        return new(process.Id, created, image, count, window, Elevated(handle));
    }

    internal static string ManualReason(Entry item, List<Instance> matches)
    {
        if (matches.Any(x => x.Elevated)) return "The app has higher or unknown permissions. Close it manually.";
        if (matches.Any(x => x.Windows < 0)) return "Close the app manually. Its windows could not be checked.";
        int count = matches.Sum(x => x.Windows);
        if (count > 1) return "Several windows are open. Save your work and close all of them manually.";
        if (Greenshot(item) && matches.Count == 1 && count == 0) return "";
        return matches.Any(x => x.Window != 0) ? "" : "Exit the app manually, then check again.";
    }

    internal static List<Instance> Find(string image)
    {
        var matches = new List<Instance>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(image)))
        {
            using (process)
            {
                try { if (Inspect(process, image) is { } match) matches.Add(match); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException) { }
            }
        }
        return matches;
    }

    // Greenshot 1.3 runs in the notification area. Its documented /exit goes through
    // the normal shutdown path. Never execute a registry-provided command or run this as admin.
    internal static async Task<bool> TrustedGreenshot(string image, CancellationToken token)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
            !Path.GetFileName(image).Equals("Greenshot.exe", StringComparison.OrdinalIgnoreCase)) return false;
        var version = FileVersionInfo.GetVersionInfo(image);
        if (version.ProductName != "Greenshot" || version.OriginalFilename != "Greenshot.exe") return false;
        var script = "$env:PSModulePath=\"$PSHOME\\Modules\"; Import-Module \"$PSHOME\\Modules\\Microsoft.PowerShell.Security\\Microsoft.PowerShell.Security.psd1\" -ErrorAction Stop; " +
            "$file=[Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('" +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(image)) + "')); " +
            "$s=Get-AuthenticodeSignature -LiteralPath $file; if ($s.Status -eq 'Valid' -and $s.SignerCertificate.Subject -match '^CN=Thomas Braun,') { 'Trusted' }";
        var result = await Scanner.Run(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), 8, token,
            "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        return result.Trim() == "Trusted";
    }

    internal static async Task<bool> RequestClose(Entry item, List<Instance> matches, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (matches.Count == 0 || ManualReason(item, matches) != "") return false;
        var target = matches.FirstOrDefault(x => x.Window != 0) ?? matches[0];
        try
        {
            using var process = Process.GetProcessById(target.Pid);
            // Reject any changed target, new window or prompt that appeared during confirmation.
            var current = Find(target.Image);
            if (!current.Contains(target) || ManualReason(item, current) != "") return false;
            token.ThrowIfCancellationRequested();
            if (target.Window != 0)
                return InstallerWindows.RequestWindowClose(target.Window, target.Pid);
            if (!Greenshot(item)) return false;
            using var locked = File.Open(target.Image, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!await TrustedGreenshot(target.Image, token) || Inspect(process, target.Image) != target) return false;
            token.ThrowIfCancellationRequested();
            var v = FileVersionInfo.GetVersionInfo(target.Image);
            var exit = v.FileMajorPart == 1 && v.FileMinorPart <= 3 ? "/exit" : "--exit";
            using var request = Process.Start(new ProcessStartInfo(target.Image)
            {
                WorkingDirectory = Path.GetDirectoryName(target.Image)!,
                UseShellExecute = false,
                ArgumentList = { exit }
            });
            return request != null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        { return false; }
    }
}

public partial class MainWindow
{
    RunningChoice AskRunning(Entry item, string image, int count, string manual, Window owner, bool batch)
    {
        var choice = RunningChoice.Cancel;
        var panel = new StackPanel();
        panel.Children.Add(PanelText($"{item.Name} is still running. Save your work before continuing."));
        var hint = RunningApplications.Greenshot(item)
            ? "To exit manually, right-click Greenshot in the system tray and choose Exit."
            : "Check for save prompts or exit the app from the system tray.";
        panel.Children.Add(PanelText((manual != "" ? manual :
            "Close and update requests a normal exit and waits for the app to close.") + " " + hint));
        var path = PanelText($"{count} running process{(count == 1 ? "" : "es")}   ·   {image}");
        path.FontSize = 12;
        panel.Children.Add(path);
        void Choose(RunningChoice selected)
        {
            choice = selected;
            Window.GetWindow(panel).DialogResult = false;
        }
        var bypass = Btn("Try without closing", () => Choose(RunningChoice.TryOpen));
        bypass.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(bypass);
        var warning = PanelText("The installer may close the app itself or fail while it’s open.");
        warning.Margin = new Thickness(0, 4, 0, 10);
        panel.Children.Add(warning);
        if (batch) panel.Children.Add(PanelText("Skip leaves this app for later. Cancel, Esc or closing this dialog stops the queue."));
        var skip = batch ? Btn("Skip and continue", () => Choose(RunningChoice.Skip)) : null;
        var proceed = Dialog("Application running", panel, manual != "" ? "Check again" : "Close and update",
            owner: owner, alternate: skip, cancelLabel: batch ? "Cancel remaining updates" : "Cancel");
        return proceed ? (manual == "" ? RunningChoice.Close : RunningChoice.Check) : choice;
    }

    async Task<AppDecision> PrepareApplication(Entry item, InstallProgressView view, CancellationToken token,
        Func<string, List<RunningApplications.Instance>>? detect = null,
        Func<Entry, List<RunningApplications.Instance>, CancellationToken, Task<bool>>? close = null,
        Func<AppConflict?>? helpers = null)
    {
        view.Checking(item, "Checking running apps");
        var image = RunningApplications.Image(item);
        bool wasRunning = false;
        // A helper process, shell or parent application is evidence only. Never
        // turn that match into a target for a close request.
        if (detect == null || helpers != null)
        {
            helpers ??= () => RunningApplications.Conflict(item, helpersOnly: true);
            while (await Task.Run(helpers, token) is { } conflict)
            {
                await view.Decision;
                token.ThrowIfCancellationRequested();
                view.Checking(item, "Waiting for your decision");
                view.Notify(prompt: true);
                var choice = AskRunning(item, conflict.Location, conflict.Count, conflict.Message, view.Window, view.Batch);
                token.ThrowIfCancellationRequested();
                if (choice == RunningChoice.Cancel) return AppDecision.Cancel;
                if (choice == RunningChoice.Skip) return AppDecision.Skip;
                if (choice == RunningChoice.TryOpen)
                {
                    Note($"Trying update with app open • {item.Name}");
                    return AppDecision.Proceed;
                }
                wasRunning = true;
                view.Checking(item, "Checking running apps");
            }
        }
        if (image == null)
        {
            view.ReopenReminder |= wasRunning;
            return AppDecision.Proceed;
        }
        detect ??= RunningApplications.Find;
        close ??= RunningApplications.RequestClose;
        Task<List<RunningApplications.Instance>> Matches() => Task.Run(() => detect(image), token);
        var matches = await Matches();
        wasRunning |= matches.Count > 0;
        var fallback = "";
        while (matches.Count > 0)
        {
            await view.Decision;
            token.ThrowIfCancellationRequested();
            var manual = fallback != "" ? fallback : RunningApplications.ManualReason(item, matches);
            view.Checking(item, "Waiting for your decision");
            view.Notify(prompt: true);
            var choice = AskRunning(item, image, matches.Count, manual, view.Window, view.Batch);
            token.ThrowIfCancellationRequested();
            if (choice == RunningChoice.Cancel) return AppDecision.Cancel;
            if (choice == RunningChoice.Skip) return AppDecision.Skip;
            if (choice == RunningChoice.TryOpen)
            {
                Note($"Trying update with app open • {item.Name}");
                return AppDecision.Proceed;
            }

            var sent = false;
            // Recheck the current windows after the user has handled a save prompt.
            if (choice == RunningChoice.Check) fallback = "";
            if (choice == RunningChoice.Close)
            {
                view.Checking(item, "Requesting app closure");
                try { sent = await Task.Run(() => close(item, matches, token), token); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Note("Close request • " + ex.Message, true); }
                fallback = sent ? "The app is still running. Close it manually, then check again." :
                    "Couldn’t request an exit. Close the app manually, then check again.";
                if (sent) view.Checking(item, "Waiting for the app to close");
            }
            var clock = Stopwatch.StartNew();
            while ((matches = await Matches()).Count > 0 && sent && clock.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(350, token);
        }
        if (wasRunning) view.ReopenReminder = true;
        return AppDecision.Proceed;
    }
}
