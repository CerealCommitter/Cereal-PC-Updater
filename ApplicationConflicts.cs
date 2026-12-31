using System.IO;
using System.Text;

namespace ComputerUpdater;

internal sealed record AppConflict(string Location, int Count, string Message);

internal static partial class RunningApplications
{
    internal sealed record ProcessInfo(int Id, int Parent, long Started, string Path);

    static IEnumerable<ProcessInfo> SessionProcesses()
    {
        var buffer = new StringBuilder(32768);
        foreach (var (id, parent, _) in InstallerWindows.Processes())
        {
            if (id == Environment.ProcessId || !InstallerWindows.ProcessIdToSessionId((uint)id, out var session) ||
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
    static IEnumerable<string> Roots(Entry item)
    {
        var root = LocalPath(item.InstallDir);
        if (root != "") { yield return root; yield break; }
        var relative = item.Package.ToLowerInvariant() switch
        {
            "git.git" => "Git",
            "google.chrome" => @"Google\Chrome\Application",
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

    static bool SpecificDirectory(string path)
    {
        if (Path.GetDirectoryName(path) is not { Length: > 3 }) return false;
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
        {
            var shared = Environment.GetFolderPath(folder);
            if (shared.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                shared.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return !Path.GetFileName(path).Equals("Programs", StringComparison.OrdinalIgnoreCase);
    }

    internal static AppConflict? Conflict(Entry item, bool helpersOnly = false, IEnumerable<ProcessInfo>? snapshot = null)
    {
        if (item.Group != "Applications" || !item.Ready || item.Package == "" || item.UpdateId != "") return null;
        var image = Image(item);
        var roots = Roots(item).Select(Path.TrimEndingDirectorySeparator).Where(SpecificDirectory)
            .Select(x => x + "\\").ToArray();
        if (roots.Length == 0 && (image == null || helpersOnly)) return null;
        var processes = (snapshot ?? SessionProcesses()).ToDictionary(p => p.Id);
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
                if (InProduct(parent)) { p = parent; continue; }
                var name = Path.GetFileName(parent.Path);
                return name.ToLowerInvariant() switch
                {
                    "explorer.exe" or "services.exe" or "svchost.exe" or "cmd.exe" => null,
                    "claude.exe" => "Claude Code (claude.exe)",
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
