using System.IO;
using System.Text;

namespace ComputerUpdater;

internal sealed record AppConflict(string Location, int Count, string Message);

internal static partial class RunningApplications
{
    internal sealed record ProcessInfo(int Id, int Parent, long Started, string Path);

    internal static IEnumerable<ProcessInfo> SessionProcesses(int ignoreRoot)
    {
        var buffer = new StringBuilder(32768);
        var snapshot = InstallerWindows.Processes().ToList();
        // Keep the complete parent map here. An elevated setup may be unreadable
        // even when some of its descendants run in the interactive account.
        var excluded = InstallerWindows.Tree(ignoreRoot, snapshot.Select(p => (p.Id, p.Parent)));
        foreach (var (id, parent, _) in snapshot)
        {
            if (id == Environment.ProcessId || excluded.Contains(id) || !InstallerWindows.ProcessIdToSessionId((uint)id, out var session) ||
                session != sessionId) continue;
            using var handle = OpenProcess(0x1000, false, id);
            int size = buffer.Capacity;
            if (handle.IsInvalid || !QueryFullProcessImageName(handle, 0, buffer, ref size) ||
                !GetProcessTimes(handle, out var created, out _, out _, out _)) continue;
            yield return new(id, parent, created, buffer.ToString());
        }
    }

    // WinGet-only entries sometimes have no installation directory. Use known
    // product paths, never a basename match against all processes on the PC.
    static IEnumerable<string> Roots(Entry item, string? image)
    {
        var root = LocalPath(item.InstallDir);
        if (root != "" && SpecificDirectory(Path.TrimEndingDirectorySeparator(root))) { yield return root; yield break; }
        // Icon metadata can identify an application folder even when the display
        // name contains a version. This never authorizes a close request.
        var icon = image ?? LocalPath(Scanner.IconPath(item.Icon));
        if (icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !SharedImage(Path.GetFileNameWithoutExtension(icon)) && Path.GetDirectoryName(icon) is { } iconDir)
            yield return iconDir;
        var relative = item.Package.ToLowerInvariant() switch
        {
            "git.git" => "Git",
            "github.cli" => "GitHub CLI",
            "amazon.awscli" or "aws.awscli" => @"Amazon\AWSCLIV2",
            "google.chrome" or "google.chrome.exe" => @"Google\Chrome\Application",
            "microsoft.edge" => @"Microsoft\Edge\Application",
            "mozilla.firefox" => "Mozilla Firefox",
            "microsoft.visualstudiocode" => "Microsoft VS Code",
            "openjs.nodejs" or "openjs.nodejs.lts" => "nodejs",
            _ => ""
        };
        if (relative == "") yield break;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (item.InstallScope != "user")
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), relative);
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), relative);
        }
        if (item.InstallScope != "machine")
        {
            yield return Path.Combine(local, "Programs", relative);
            yield return Path.Combine(local, relative);
        }
    }

    static bool InstallerDirectory(string path) =>
        path.Split('\\').Any(x => x.ToLowerInvariant() is "package cache" or "installer" or "installers" or "temp");

    static bool SpecificDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetDirectoryName(path) == null) return false;
        if (InstallerDirectory(path)) return false;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (path.Equals(windows, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
        {
            var shared = Environment.GetFolderPath(folder);
            if (shared.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                shared.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return Path.GetFileName(path).ToLowerInvariant() is not ("programs" or "program files" or "program files (x86)"
            or "users" or "apps" or "tools" or "bin" or "desktop" or "downloads" or "temp");
    }

    static string[] Directories(Entry item, string? image) =>
        Roots(item, image).Select(Path.TrimEndingDirectorySeparator).Where(SpecificDirectory)
            .Select(x => x + "\\").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static bool NoLocation(Entry item) => item.Group == "Applications" && item.Ready &&
        item.Package != "" && item.UpdateId == "" && Image(item) == null && Directories(item, null).Length == 0;

    internal const string Unchecked = "Couldn’t locate the app to check if it’s running. Close it manually first.";

    internal static AppConflict? Conflict(Entry item, bool helpersOnly = false, IEnumerable<ProcessInfo>? snapshot = null,
        int ignoreRoot = 0)
    {
        if (item.Group != "Applications" || !item.Ready || item.Package == "" || item.UpdateId != "") return null;
        var image = Image(item);
        var roots = Directories(item, image);
        if (roots.Length == 0 && (image == null || helpersOnly)) return null;
        var processes = (snapshot ?? SessionProcesses(ignoreRoot)).ToDictionary(p => p.Id);
        if (snapshot != null && ignoreRoot > 0)
            foreach (var id in InstallerWindows.Tree(ignoreRoot, processes.Values.Select(p => (p.Id, p.Parent)))) processes.Remove(id);
        bool Direct(ProcessInfo p) => p.Path.Equals(image, StringComparison.OrdinalIgnoreCase);
        bool InProduct(ProcessInfo p) => Direct(p) || roots.Any(r => p.Path.StartsWith(r, StringComparison.OrdinalIgnoreCase));
        var matches = processes.Values.Where(p => InProduct(p) && (!helpersOnly || !Direct(p))).ToList();
        if (matches.Count == 0) return null;

        string? ParentName(ProcessInfo p)
        {
            // Do not attribute a shell to a process which reused its parent's PID.
            for (var depth = 0; depth < 16 && processes.TryGetValue(p.Parent, out var parent) &&
                parent.Started <= p.Started; depth++)
            {
                var name = Path.GetFileName(parent.Path);
                if (InProduct(parent) || name.ToLowerInvariant() is "cmd.exe" or "conhost.exe" or "openconsole.exe")
                {
                    p = parent;
                    continue;
                }
                return name.ToLowerInvariant() switch
                {
                    "explorer.exe" or "services.exe" or "svchost.exe" => null,
                    "claude.exe" when parent.Path.Contains(@"\.local\bin\", StringComparison.OrdinalIgnoreCase) ||
                        parent.Path.Contains(@"\claude-code\", StringComparison.OrdinalIgnoreCase) => "Claude Code (claude.exe)",
                    "claude.exe" => "Claude (claude.exe)",
                    "code.exe" => "Visual Studio Code (Code.exe)",
                    _ => name
                };
            }
            return null;
        }
        var names = matches.Select(p => Path.GetFileName(p.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Take(4);
        var parents = matches.Select(ParentName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
        var via = parents.Length == 0 ? "" : $" Started by {string.Join(", ", parents)}.";
        return new(matches[0].Path, matches.Count,
            $"{item.Name} is in use ({string.Join(", ", names)}).{via} Save your work and close the affected apps or terminal sessions.");
    }
}
