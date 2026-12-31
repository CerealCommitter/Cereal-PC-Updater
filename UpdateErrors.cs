using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

internal static class UpdateErrors
{
    // WinGet's scope filter can hide an otherwise applicable package or installer.
    internal static bool NoMatch(string output) =>
        Regex.IsMatch(output, @"^0x8A1500(?:10|14)\b", RegexOptions.IgnoreCase);

    internal static bool NeedsManualReview(string output) =>
        NoMatch(output) || Regex.IsMatch(output, @"^0x8A15011[34]\b", RegexOptions.IgnoreCase);

    // Only read the exact package/version log named by WinGet, under its local diagnostics folder.
    // Never follow an arbitrary installer-provided path or include log contents in the UI.
    internal static string LogEvidence(Entry entry, string output, string localRoot)
    {
        if (!new BatchSession.Job(entry.Package, entry.Target, "").Valid) return "";
        var folder = Path.Combine(localRoot, @"Packages\Microsoft.DesktopAppInstaller_8wekyb3d8bbwe\LocalState\DiagOutputDir");
        var prefix = Path.Combine(folder, $"{entry.Package}.{entry.Target}-");
        int start = output.LastIndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return "";
        var suffix = Regex.Match(output[(start + prefix.Length)..], @"^\d{2,4}(?:-\d{2}){5}\.log(?=\s|$|[""'])", RegexOptions.IgnoreCase);
        if (!suffix.Success) return "";
        try
        {
            var path = prefix + suffix.Value;
            for (var dir = new DirectoryInfo(folder); dir != null && !dir.FullName.Equals(localRoot, StringComparison.OrdinalIgnoreCase); dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return "";
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return "";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int limit = 65536;
            if (stream.Length > limit) stream.Seek(-limit, SeekOrigin.End);
            byte[] bytes = new byte[limit];
            var length = stream.ReadAtLeast(bytes, limit, throwOnEndOfStream: false);
            return (length > 1 && (bytes[1] == 0 || bytes[0] == 0xff) ? Encoding.Unicode : Encoding.UTF8)
                .GetString(bytes, 0, length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
    }

    internal static string Explain(Entry item, string output)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var log = Path.IsPathFullyQualified(root) ? LogEvidence(item, output, root) : "";
        return Describe(item, output, log);
    }

    internal static string Describe(Entry item, string output, string log)
    {
        var code = Regex.Match(output, @"\b0x[0-9a-fA-F]{8}\b").Value.ToUpperInvariant();
        var exit = Regex.Match(output, @"exit code:\s*(-?\d+)", RegexOptions.IgnoreCase).Groups[1].Value;
        var lines = output + "\n" + log;
        bool Has(string phrase) => lines.Contains(phrase, StringComparison.OrdinalIgnoreCase);
        if (code == "0X80073D28" || Has("exit code: 0x80073d28"))
            return item.IsWsl
                ? "Windows requires administrator privileges for WSL (0x80073D28). Save Linux and Docker work, then run wsl --update in Windows Terminal as administrator."
                : "Windows requires administrator privileges to install this package (0x80073D28). Ask an administrator to update it.";
        if (code is "0X8A150011" || Has("hash does not match"))
            return "The download failed its integrity check. Scan again for a verified installer.";
        if (exit == "1603" && Has("already installed for everyone") && Has("ALLUSERS=1"))
            return "Setup requires an all-users update. Keep the existing installation and choose Everyone in the publisher’s installer.";
        if (code is "0X8A150101" or "0X8A150103" or "0X8A150111" || exit == "32" ||
            Has("is currently running") || Has("is still running") || Has("close all instances") || Has("being used by another process"))
            return RunningApplications.Greenshot(item)
                ? "Greenshot was running. Right-click its system tray icon and choose Exit, or retry and choose Close and update."
                : "The app or one of its files was in use. Save your work, exit the app and retry.";
        if (code is "0X8A150102" or "0X80070652" || exit == "1618" || Has("another installation is in progress"))
            return "Another installation is running. Wait for it to finish, then retry.";
        if (code is "0X8A15010C" or "0X800704C7" or "0X80070642" || exit is "1602" or "1223")
            return "Setup was canceled. Retry when you’re ready to continue.";
        if (code is "0X8A150105" or "0X80070070" || exit == "112" || Has("not enough disk space"))
            return "There isn’t enough free disk space. Free up space and retry.";
        if (code is "0X8A150008" or "0X8A150107" or "0X80072EE7" or "0X80072EFD" || Has("download failed"))
            return "The download failed. Check your connection and retry.";
        if (code is "0X8A150019" or "0X80070005" || Has("access is denied") || Has("access denied"))
            return "Access was denied. Check installation permissions or ask your administrator.";
        if (code == "0X8A15010F" || exit == "1625")
            return "A Windows policy blocked setup. Contact your administrator.";
        if (code is "0X8A150041" or "0X8A150046" || Has("agreements were not"))
            return "WinGet needs an agreement reviewed. Open the app’s installer or review the terms in WinGet.";
        if (code is "0X8A150104" or "0X8A150110")
            return "Setup couldn’t install a required component. Check the publisher’s prerequisites.";
        if (code == "0X8A150014")
            return "WinGet couldn’t match the installed package. Scan again to verify the version. " + InstallerCompatibility.Advice(item.Package);
        if (code is "0X8A15002B" or "0X8A15010D" or "0X8A15010E" || Has("no longer applicable"))
            return "This update may already be installed. Scan again to check the current version.";
        if (code == "0X8A150113")
            return "This package doesn’t support your system. " + InstallerCompatibility.Advice(item.Package);
        if (code == "0X8A150114")
            return "This installer can’t upgrade an existing installation. " + InstallerCompatibility.Advice(item.Package);
        if (code == "0X8A150010")
            return "WinGet couldn’t find a compatible installer for this installation. " + InstallerCompatibility.Advice(item.Package);
        if (exit == "1603")
            return "Windows Installer reported error 1603. Check the installer log in Activity for the reason.";
        if (Has("administrator helper unavailable"))
            return "The administrator helper couldn’t start. Scan again and retry.";
        if (item.IsWsl)
            return "WSL’s update command failed. Run wsl --version in Windows Terminal to check the installed release. See Activity for details.";
        if (item.UpdateId != "")
            return "Windows couldn’t complete the update. Check Windows Update in Settings and scan again.";
        return "Setup didn’t finish. See Activity for the installer details, or try the app’s own updater.";
    }
}
