using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Runtime.InteropServices;

namespace ComputerUpdater;

public sealed class Entry : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    internal Entry Copy()
    {
        var copy = (Entry)MemberwiseClone();
        copy.PropertyChanged = null;
        return copy;
    }

    internal bool ApplySteamRecord(Entry fresh)
    {
        if (Store != "Steam" || IsClient || Key != fresh.Key || Name != fresh.Name || SteamManifest != fresh.SteamManifest) return false;
        bool changed = (State, Current, PublisherVersion, Policy, LauncherUpdate) !=
            (fresh.State, fresh.Current, fresh.PublisherVersion, fresh.Policy, fresh.LauncherUpdate);
        bool progress = DownloadProgress != fresh.DownloadProgress;
        Transfer = fresh.Transfer;
        if (!changed && !progress) return false;
        State = fresh.State;
        Current = fresh.Current;
        PublisherVersion = fresh.PublisherVersion;
        LauncherUpdate = fresh.LauncherUpdate;
        Policy = fresh.Policy;
        Source = fresh.Source;
        DownloadProgress = fresh.DownloadProgress;
        PropertyChanged?.Invoke(this, new(changed ? "" : nameof(Subtitle)));
        return changed;
    }

    public string Group { get; set; } = "";
    public string Name { get; set; } = "";
    public string Current { get; set; } = "";
    public string Maker { get; set; } = "";
    public string Key { get; set; } = "";
    public string Help { get; set; } = "";
    // Registrations of the same package that were already there when this app was updated.
    internal string[] OtherCopies = [];
    public string Icon { get; set; } = "";
    public string Package { get; set; } = "";
    public string Target { get; set; } = "";
    internal string ManualVersion { get; set; } = "";
    public string PublisherVersion { get; set; } = "";
    public string UpdateId { get; set; } = "";
    // Offered by Windows as an optional update. It installs only when picked individually.
    public bool Optional { get; set; }
    internal string InstallScope { get; set; } = "";
    internal bool IsWsl => Group == "Applications" && UpdateId == "" && Package == "Microsoft.WSL";
    internal bool NeedsAdmin => UpdateId != "" || InstallScope == "machine" || IsWsl;
    public string Source { get; set; } = "Local inventory";
    public string State { get; set; } = "Inventory";
    public string Store { get; set; } = "";
    public bool IsClient { get; set; }
    public bool LauncherUpdate { get; set; }
    internal bool EpicV2 { get; set; }
    internal string EpicProductId { get; set; } = "";
    public bool EpicUpgradeOffered { get; set; }
    internal LauncherRelease? ClientRelease { get; set; }
    public bool ClientUpdate => !Ready && ClientRelease?.Newer == true;
    public bool SameBuildUpdate => Store == "Steam" && !IsClient && LauncherUpdate && Current != "" && Current == PublisherVersion;
    public string DisplayState => IsClient || ClientRelease != null || Group == "Applications" && LauncherVersions.NameFor(Name) != null
        ? LauncherVersions.DisplayState(this)
        : SameBuildUpdate && State == "Pending" ? "Content update" : State;
    public bool HasUpdate => Ready || LauncherUpdate || ClientUpdate;
    internal string SteamManifest { get; set; } = "";
    internal SteamTransfer? Transfer { get; set; }
    internal string DownloadProgress { get; set; } = "";
    public string Policy { get; set; } = "";
    public string InstallDir { get; set; } = "";
    public bool StoreDetected { get; set; }
    public DateTime? LastCheck { get; set; }
    public bool NeedsReview => Optional || State == Scanner.RestartRequired || DisplayState == "Check in app" || State is "Review" or "Check Epic" or "Different build" or "Needs repair"
        or "Check failed" or "Stale check" or "Incomplete" or "No match" or "Check Steam";
    public bool LauncherInstaller => Package.Equals("EpicGames.EpicGamesLauncher", StringComparison.OrdinalIgnoreCase)
        || Package.Equals("Valve.Steam", StringComparison.OrdinalIgnoreCase);
    public string StoreButton => ClientRelease != null ? LauncherVersions.Xbox(this) ? "Open Store" : "Open Ubisoft" : Store == "Steam" ? IsClient ? "Open Steam" : "View in Steam" : IsClient ? "Open Epic" : "Epic library";
    public bool SteamProgress => Store == "Steam" && !IsClient && State == "Updating";
    public string GameButton => SteamProgress ? "Progress" : GameUpdates.Eligible(this) ? State == "Paused" ? "Resume" : "Update" : StoreButton;
    public string ComponentAction => GameUpdates.Eligible(this) || SteamProgress ? GameButton : "Details";
    public bool HasArticle => Help != "" && KbArticles.Number(this) != "";
    public string ArticleName => "View " + KbArticles.Number(this) + " at Microsoft";
    public string StoreActionName => GameButton + " for " + Name;
    public string DetailsName => "View details for " + Name;
    public bool CanOpenStore => ClientUpdate || StoreDetected && (LauncherUpdate || NeedsReview || IsClient);
    internal bool AwaitingCheck { get; set; }
    public bool Ready => !AwaitingCheck && Target.Length > 0 && Group != "Games" && !LauncherInstaller;
    public bool Automatic => Ready && !Optional;
    public string VersionText(string version) => version.Length == 0 ? "—" : Store == "Steam" ? "Build " + version : Nvidia.DriverNumber(this, version) ?? version;
    public bool Chosen { get; set; }
    public string Installed => (AwaitingCheck && Current != "" ? "Last known " : "") + VersionText(Current);
    public string Latest => ManualVersion != "" ? ManualVersion : AwaitingCheck ? Nvidia.DriverNumber(this, Target) ?? Target : EpicUpgradeOffered ? "EGLv2" : Ready && (ClientRelease == null || PublisherVersion == "") ? VersionText(Target) : ClientRelease?.Version ??
        (Store == "Steam" && LauncherUpdate && PublisherVersion == "" ? "Not reported" : VersionText(PublisherVersion));
    public string Subtitle => DownloadProgress != "" ? $"Steam  ·  {DownloadProgress}" : Policy != "" ? Store + "  ·  " + Policy : string.IsNullOrWhiteSpace(Maker) ? Group : Maker;
    public string Glyph => Group switch { "Games" => "\uE7FC", "Windows" => "\uE950", "Hardware" => "\uE7F4", "Drivers" => "\uE950", _ => "\uECAA" };
    public string Ink => Automatic ? "#5341CC" : State == "Checked" && !NeedsReview ? "#097665" : NeedsReview ? "#A45209" : LauncherUpdate || ClientUpdate ? "#096879" : "#54647D";
    public string Fill => Automatic ? "#EFEBFF" : State == "Checked" && !NeedsReview ? "#DDF7F0" : NeedsReview ? "#FFF1DC" : LauncherUpdate || ClientUpdate ? "#DCF5F7" : "#EEF2F7";
    public string Tile => Store == "Steam" ? "#DDEEFF" : Store == "Epic" ? "#E6E9F1" : Group switch { "Windows" => "#DCF0FF", "Hardware" => "#FFEAD8", "Drivers" => "#D7F5F3", _ => "#ECEAFF" };
    public string TileInk => Store == "Steam" ? "#165B91" : Store == "Epic" ? "#1E293B" : Group switch { "Windows" => "#137ED2", "Hardware" => "#BE6217", "Drivers" => "#098781", _ => "#574DD1" };
    ImageSource? logo;
    bool tried;
    public ImageSource? Logo
    {
        get
        {
            if (tried) return logo;
            tried = true;
            try
            {
                var path = Scanner.IconPath(Icon);
                if (!Regex.IsMatch(path, @"^[a-zA-Z]:\\") || !File.Exists(path)) return null;
                if (ExtractIconEx(path, 0, out var handle, IntPtr.Zero, 1) > 0 && handle != 0)
                {
                    try { logo = Imaging.CreateBitmapSourceFromHIcon(handle, default, BitmapSizeOptions.FromEmptyOptions()); }
                    finally { DestroyIcon(handle); }
                }
            }
            catch { /* Invalid uninstall icons use the category glyph. */ }
            return logo;
        }
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconEx(string file, int index, out IntPtr large, IntPtr small, uint count);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
}

static class Scanner
{
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    internal static string Winget => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe");
    internal static string IconPath(string value) =>
        Regex.Replace(Environment.ExpandEnvironmentVariables(value).Trim().Trim('"'), @",\s*-?\d+\s*$", "").Trim('"', ' ');

    internal static Task<string> Run(string file, int seconds, params string[] args) =>
        Run(file, seconds, CancellationToken.None, args);

    internal static Task<string> Run(string file, int seconds, CancellationToken token, params string[] args)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return RunCaptured(info, seconds, token);
    }

    static async Task<string> RunCaptured(ProcessStartInfo info, int seconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var p = Process.Start(info)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (seconds > 0) timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        try
        {
            await p.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(output, error).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // A child may already be exiting or inaccessible. Cleanup must not replace
            // cancellation with a process error, or block a prompt indefinitely.
            try
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await p.WaitForExitAsync(grace.Token);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                or AggregateException or OperationCanceledException) { }
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("Scan timed out.");
        }
        token.ThrowIfCancellationRequested();
        var result = await output;
        if (p.ExitCode != 0) throw new Exception($"0x{p.ExitCode:X8} " + (await error + result).Trim().TakeLastText(450));
        return result;
    }
    static string TakeLastText(this string s, int count) => s.Length > count ? s[^count..] : s;
    public static async Task<List<Entry>> Local()
    {
        using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("ComputerUpdater.Inventory.ps1")!);
        var data = await Run(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), 120,
            "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(reader.ReadToEnd())));
        return JsonSerializer.Deserialize<List<Entry>>(data)!;
    }
    public static Task<string> Catalog() => Run(Winget, 150, "list", "--source", "winget", "--output-locale", "en-US", "--disable-interactivity");
    internal static async Task<List<Entry>> ScopedOffers(string scope, string? executable = null, CancellationToken token = default)
    {
        try { return await ReadOffers(scope, executable, token); }
        catch (Exception ex) when (ex is not (OperationCanceledException or UnauthorizedAccessException or System.ComponentModel.Win32Exception))
        {
            await Task.Delay(1500, token);
            return await ReadOffers(scope, executable, token);
        }
    }

    static async Task<List<Entry>> ReadOffers(string scope, string? executable, CancellationToken token)
    {
        string text;
        try
        {
            text = await Run(executable ?? Winget, 150, token, "list", "--scope", scope, "--source", "winget",
                "--output-locale", "en-US", "--disable-interactivity");
        }
        catch (Exception ex) when (ex.Message.StartsWith("0x8A150014 ")) { return []; } // No packages in this scope.
        var offers = new List<Entry>();
        Merge(offers, text);
        return offers.Where(x => x.Ready).ToList();
    }

    internal static void AssignScopes(IEnumerable<Entry> batch, List<Entry> machine, List<Entry> user)
    {
        foreach (var item in batch.Where(x => x.UpdateId == ""))
        {
            bool Match(Entry x) => x.Package == item.Package && x.Target == item.Target;
            var matchesUser = user.Any(Match);
            var matchesMachine = machine.Any(Match);
            item.InstallScope = matchesUser == matchesMachine ? "" : matchesUser ? "user" : "machine";
        }
    }

    internal static async Task CheckScopes(List<Entry> batch, CancellationToken token = default)
    {
        foreach (var item in batch) item.InstallScope = "";
        var machine = ScopedOffers("machine", token: token);
        var user = ScopedOffers("user", token: token);
        await Task.WhenAll(machine, user);
        token.ThrowIfCancellationRequested();
        AssignScopes(batch, await machine, await user);
    }

    internal static ProcessStartInfo UpgradeCommand(Entry e, string? executable = null)
    {
        if (!e.Ready || e.Package == "" || e.IsWsl) throw new InvalidOperationException("Not a WinGet application update.");
        var info = new ProcessStartInfo(executable ?? Winget)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "upgrade", "--source", "winget", "--id", e.Package, "--exact",
                "--version", e.Target, "--output-locale", "en-US", "--disable-interactivity" }
        };
        if (e.InstallScope is "machine" or "user")
        {
            info.ArgumentList.Add("--scope");
            info.ArgumentList.Add(e.InstallScope);
        }
        if (InstallerCompatibility.PhotoCraft(e))
        {
            if (e.InstallScope != "machine")
                throw new BatchSkippedException(InstallerCompatibility.PhotoCraftScopeAdvice(e));
            // This dual-purpose MSI defaults to the current user. --scope
            // filters WinGet's matches but doesn't set the MSI property.
            info.ArgumentList.Add("--installer-type");
            info.ArgumentList.Add("wix");
            info.ArgumentList.Add("--custom");
            info.ArgumentList.Add("ALLUSERS=1");
        }
        return info;
    }

    public static async Task<bool> Install(Entry e, InstallProgress progress, string? executable = null)
    {
        var info = UpgradeCommand(e, executable);
        using var process = Process.Start(info)!;
        progress.ProcessId = process.Id;
        using var done = new CancellationTokenSource();
        var output = Drain(process.StandardOutput, progress, done.Token);
        var error = Drain(process.StandardError, null, done.Token);
        await process.WaitForExitAsync();
        // A launched app can inherit a pipe. Its lifetime must not block the queue.
        done.CancelAfter(TimeSpan.FromSeconds(1));
        var messages = await Task.WhenAll(output, error);
        return InstallResult(process.ExitCode, string.Join(" ", messages).Trim().TakeLastText(3000));
    }

    internal static bool CanUpdateWsl(Entry item) =>
        item.IsWsl && !item.AwaitingCheck && (item.Ready || item.ManualVersion != "");

    internal static ProcessStartInfo WslCommand(BatchSession.Job job)
    {
        if (!job.IsWsl || !job.Valid)
            throw new InvalidOperationException("This is not a WSL update.");
        return WslProcess("--update");
    }

    static ProcessStartInfo WslProcess(string argument)
    {
        return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            Environment = { ["WSL_UTF8"] = "1" },
            ArgumentList = { argument }
        };
    }

    internal static async Task<bool> UpdateWsl(BatchSession.Job job, InstallProgress progress)
    {
        progress.Stage = "Updating WSL";
        using var process = new Process { StartInfo = WslCommand(job) };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new BatchSkippedException("WSL update canceled.", voluntary: true);
        }
        progress.ProcessId = process.Id;
        using var done = new CancellationTokenSource();
        var output = Drain(process.StandardOutput, null, done.Token);
        var error = Drain(process.StandardError, null, done.Token);
        await process.WaitForExitAsync();
        done.CancelAfter(TimeSpan.FromSeconds(1));
        var detail = string.Join(" ", await Task.WhenAll(output, error)).Replace("\0", "").Trim();
        return WslResult(process.ExitCode, detail);
    }

    internal static bool WslResult(int code, string detail) => unchecked((uint)code) switch
    {
        0 => false,
        3010 or 0x80070BC2 => true,
        1641 or 0x80070669 => throw new RestartInitiatedException(),
        1223 or 0x800704C7 or 1602 or 0x80070642 => throw new BatchSkippedException("WSL update canceled.", voluntary: true),
        _ => throw new InvalidOperationException($"wsl --update exited with code 0x{code:X8}. {detail}")
    };

    internal static Task<string> WslVersion() => RunCaptured(WslProcess("--version"), 15, CancellationToken.None);

    static Version FullVersion(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    static Version? InstalledWsl(string output)
    {
        // Only the first line describes WSL itself. Kernel and Windows versions
        // follow. Older WSL clients can write UTF-16 even on a redirected pipe.
        var line = output.Replace("\0", "").TrimStart().Split(['\r', '\n'], 2)[0];
        var match = Regex.Match(line, @"(?i)\bWSL\b[^0-9\r\n]*(\d+\.\d+\.\d+(?:\.\d+)?)\s*$");
        return Version.TryParse(match.Groups[1].Value, out var actual) ? actual : null;
    }

    internal static void CheckWslOffer(BatchSession.Job job, string output)
    {
        if (!job.IsWsl || !job.Valid || InstalledWsl(output) is not { } installed)
            throw new BatchSkippedException("Couldn’t confirm an installed WSL version. Check wsl --version in Windows Terminal.");
        if (FullVersion(installed) >= FullVersion(Version.Parse(job.Version)))
            throw new BatchSkippedException($"WSL {installed} already meets the listed version. Scan again.");
    }

    internal static bool VerifyWsl(Entry item, string output)
    {
        var offer = item.ManualVersion != "" ? item.ManualVersion : item.Target;
        if (!CanUpdateWsl(item) || InstalledWsl(output) is not { } actual ||
            !Version.TryParse(offer, out var expected) || !Version.TryParse(item.Current, out var previous) ||
            FullVersion(actual) < FullVersion(expected) || FullVersion(actual) <= FullVersion(previous)) return false;
        item.Current = actual.ToString();
        item.Target = item.ManualVersion = "";
        item.Chosen = false;
        item.State = "Checked";
        item.Source = "Verified with wsl --version";
        return true;
    }

    internal static bool InstallResult(int code, string detail) => unchecked((uint)code) switch
    {
        0 => false,
        3010 or 0x8A150109 => true,
        1641 or 0x8A15010B => throw new RestartInitiatedException(),
        0x8A15010A => throw new RestartBeforeInstallException(),
        _ => throw new InvalidOperationException($"0x{code:X8} {detail}")
    };

    static async Task<string> Drain(StreamReader reader, InstallProgress? progress, CancellationToken token)
    {
        string tail = "";
        try
        {
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                line = line.Trim();
                if (line.Length < 2) continue;
                progress?.Observe(line);
                tail = (tail + "\n" + line).TakeLastText(1500);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        return tail;
    }

    internal const string RestartRequired = "Restart required";

    internal static void AwaitRestart(Entry item)
    {
        Unconfirmed(item, "");
        item.Source = item.Source[..item.Source.LastIndexOf('\n')] + "\nInstalled. Restart Windows to finish, then scan again.";
        item.State = RestartRequired;
    }

    internal static void Unconfirmed(Entry item, string reason)
    {
        item.AwaitingCheck = true;
        item.Chosen = false;
        item.ClientRelease = null;
        if (item.ManualVersion != "" && item.Target == "")
        {
            item.Target = item.ManualVersion;
            item.ManualVersion = "";
        }
        var known = item.Current == "" ? "" : $" Last known version: {item.VersionText(item.Current)}.";
        var label = item.Package == "Microsoft.WSL" ? "WinGet offer" : "Requested";
        item.Source += $"\n{reason}{known} {label}: {item.VersionText(item.Target)}. Scan again to verify.";
        item.State = "Review";
    }

    public static int Verify(List<Entry> completed, List<Entry> catalog)
    {
        static bool SameRelease(string a, string b) => a == b ||
            (Version.TryParse(a.TrimStart('v'), out var x) && Version.TryParse(b.TrimStart('v'), out var y) &&
                x.Major == y.Major && x.Minor == y.Minor && Math.Max(0, x.Build) == Math.Max(0, y.Build)
                && Math.Max(0, x.Revision) == Math.Max(0, y.Revision));
        int verified = 0;
        foreach (var item in completed)
        {
            var match = catalog.FirstOrDefault(x => x.Package == item.Package && SameRelease(x.Current, item.Target));
            item.Chosen = false;
            if (match == null)
            {
                Unconfirmed(item, "Installer reported success.");
                continue;
            }
            item.AwaitingCheck = false;
            item.Name = match.Name;
            item.Current = match.Current;
            item.Target = match.Target;
            item.State = match.State;
            if (!item.Ready && Version.TryParse(item.PublisherVersion, out var published)
                && Version.TryParse(item.Current.TrimStart('v'), out var installed) && published > installed)
                item.State = "Review";
            verified++;
        }
        return verified;
    }

    // WinGet pads terminal cells. Map display offsets to UTF-16 before slicing the row.
    static int Column(string line, int end)
    {
        int index = 0, width = 0;
        while (index < line.Length && width < end)
        {
            int length = System.Globalization.StringInfo.GetNextTextElementLength(line.AsSpan(index));
            var element = line.AsSpan(index, length);
            int cp = Rune.GetRuneAt(line, index).Value;
            width += cp is >= 0x1100 and <= 0x115f or 0x2329 or 0x232a or >= 0x2e80 and <= 0xa4cf
                or >= 0xac00 and <= 0xd7a3 or >= 0xf900 and <= 0xfaff or >= 0xfe10 and <= 0xfe19
                or >= 0xfe30 and <= 0xfe6f or >= 0xff01 and <= 0xff60 or >= 0xffe0 and <= 0xffe6
                or >= 0x1f300 and <= 0x1faff or >= 0x20000 and <= 0x3fffd || element.Contains('\ufe0f') ? 2 : 1;
            index += length;
        }
        return width > end ? -1 : index;
    }

    public static void Merge(List<Entry> entries, string table)
    {
        var lines = table.ReplaceLineEndings("\n").Split('\n');
        var header = Array.FindIndex(lines, s => s.StartsWith("Name ") && s.Contains(" Id ") && s.Contains(" Version"));
        if (header < 0) throw new Exception("Unrecognized WinGet results. Run winget list -s winget to check the source.");
        int idColumn = lines[header].IndexOf(" Id ") + 1, verColumn = lines[header].IndexOf(" Version") + 1, availColumn = lines[header].IndexOf(" Available") + 1;
        var apps = entries.Where(e => e.Group == "Applications").ToList();
        var matched = new HashSet<string>();
        foreach (var line in lines.Skip(header + 2))
        {
            int id = Column(line, idColumn), ver = Column(line, verColumn);
            int avail = availColumn > verColumn ? Column(line, availColumn) : 0;
            if (id <= 0 || ver <= id || avail < 0 || (avail > 0 && avail < line.Length && line[avail - 1] != ' ')) continue;
            if (line.Length <= ver || line[id - 1] != ' ' || line[ver - 1] != ' ') continue;
            var name = line[..id].Trim();
            var package = line[id..ver].Trim();
            bool shortenedId = package.Contains('…');
            if (!shortenedId && !Regex.IsMatch(package, @"^[\w+.-]+\.[\w+.-]+$")) continue;
            var current = line[ver..(avail > ver ? Math.Min(avail, line.Length) : line.Length)].Trim();
            var target = avail > ver && line.Length > avail ? line[avail..].Trim() : "";
            if (current == "" || target.Any(char.IsWhiteSpace)) continue;
            var e = apps.Where(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && a.Package == "")
                .OrderByDescending(a => a.Current == current).FirstOrDefault();
            if (e == null && name.EndsWith('…'))
                e = apps.Where(a => a.Package == "" && a.Name.StartsWith(name[..^1], StringComparison.OrdinalIgnoreCase) && a.Current == current).Take(2).ToArray() is [var unique] ? unique : null;
            if (e == null)
            {
                e = new() { Group = "Applications", Name = name, Maker = package, Current = current };
                entries.Add(e);
            }
            if (shortenedId)
            {
                e.Source = "WinGet shortened this package ID. Verify the installed app before updating.";
                e.State = "Review";
                continue;
            }
            e.Package = package;
            if (e.Current == "") e.Current = current;
            e.Source = "WinGet • " + package;
            e.State = current == "Unknown" ? "Review" : "Checked";
            if (e.LauncherInstaller)
            {
                e.Name += " (installer)";
                e.State = "Installer only";
                e.Source += "\nInstaller package only. Check the actual launcher under the Games cards." +
                    (target == "" ? "" : "\nWinGet package offer: " + target);
                continue;
            }
            if (current.Contains('…') || target.Contains('…'))
            {
                e.State = "Review";
                e.Source += "\nWinGet shortened the version. Check it manually.";
                continue;
            }
            if (target != "" && !new BatchSession.Job(package, target, "").Valid)
            {
                e.State = "Review";
                e.Source += $"\nWinGet offered {target}. This identifier or version requires a manual update.";
                continue;
            }
            if (target != "" && current != "Unknown" && matched.Add(package))
            {
                e.Target = target;
                e.State = "Update";
            }
        }
    }

    // Direct stable-channel checks never supply executable URLs.
    static readonly (string Id, string Url, Func<JsonElement, string?> Read)[] feeds = [
        ("Google.Chrome","https://versionhistory.googleapis.com/v1/chrome/platforms/win64/channels/stable/versions/all/releases?filter=endtime=none",ChromeRelease),
        ("Mozilla.Firefox","https://product-details.mozilla.org/1.0/firefox_versions.json",j=>j.GetProperty("LATEST_FIREFOX_VERSION").GetString()),
        ("Microsoft.PowerShell","https://api.github.com/repos/PowerShell/PowerShell/releases/latest",j=>j.GetProperty("tag_name").GetString()),
        ("GitHub.cli","https://api.github.com/repos/cli/cli/releases/latest",j=>j.GetProperty("tag_name").GetString()),
        ("Microsoft.PowerToys","https://api.github.com/repos/microsoft/PowerToys/releases/latest",j=>j.GetProperty("tag_name").GetString()),
        ("astral-sh.uv","https://api.github.com/repos/astral-sh/uv/releases/latest",j=>j.GetProperty("tag_name").GetString()),
    ];
    // Chrome lists a fully published build beside staged rollouts, and each group has its own fractions.
    // Prefer the newest version at half or more of its group, which skips small early rollouts.
    // Google can take days to offer that build to every PC, so a match means Review, not a failed update.
    internal static string? ChromeRelease(JsonElement json) => (json.TryGetProperty("releases", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray() : Enumerable.Empty<JsonElement>())
        .Select(x => (
            Version: x.TryGetProperty("version", out var text) && text.ValueKind == JsonValueKind.String &&
                Version.TryParse(text.GetString(), out var version) ? version : null,
            Share: x.TryGetProperty("fraction", out var share) && share.ValueKind == JsonValueKind.Number ? share.GetDouble() : 0))
        .Where(x => x.Version != null && x.Share > 0)
        .OrderByDescending(x => Math.Min(x.Share, .5)).ThenByDescending(x => x.Version)
        .Select(x => x.Version!.ToString()).FirstOrDefault() ?? throw new InvalidDataException("Chrome has no active stable release.");

    public static async Task<List<string>> Publishers(List<Entry> list)
    {
        var compatibility = InstallerCompatibility.Check(list);
        var gpu = Nvidia.Check(list);
        var bios = Asrock.Check(list);
        var results = await Task.WhenAll(feeds.Select(async feed =>
        {
            var item = list.FirstOrDefault(x => x.Package == feed.Id || (feed.Id == "Google.Chrome" && x.Package == "Google.Chrome.EXE") ||
                (feed.Id == "Mozilla.Firefox" && x.Name.StartsWith("Mozilla Firefox (x64 ")));
            if (item == null) return null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, feed.Url);
                request.Headers.UserAgent.ParseAdd($"CerealPCUpdater/{UpdaterRelease.Current}");
                using var response = await http.SendAsync(request);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var version = feed.Read(json.RootElement)!.TrimStart('v');
                var remote = Version.Parse(version);
                item.PublisherVersion = version;
                item.Source += "\nPublisher • " + feed.Url;
                if (!item.Ready && item.ManualVersion == "" && Version.TryParse(item.Current.TrimStart('v'), out var installed))
                    item.State = remote > installed ? "Review" : "Checked";
                return null;
            }
            catch (Exception ex) { return feed.Id + " • " + ex.Message; }
        }));
        var errors = results.OfType<string>().ToList();
        foreach (var finding in await compatibility)
        {
            if (finding.Item == null) errors.Add(finding.Message);
            else InstallerCompatibility.Manual(finding.Item, finding.Message);
        }
        try { await gpu; } catch (Exception ex) { errors.Add("NVIDIA • " + ex.Message); }
        try { await bios; } catch (Exception ex) { errors.Add("ASRock • " + ex.Message); }
        return errors;
    }
}
