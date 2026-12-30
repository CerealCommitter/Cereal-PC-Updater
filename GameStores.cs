using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

internal static partial class GameStores
{
    internal const string Steam = "Steam", Epic = "Epic";
    internal const string SteamDownloads = "steam://open/downloads", EpicLibrary = "com.epicgames.launcher://store/library";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    static string ReadShared(string path, int limit = 2_000_000)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > limit) file.Seek(-limit, SeekOrigin.End);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    static Dictionary<string, string> ReadFields(string text)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int depth = 0, target = text.Contains('{') ? 1 : 0;
        string? key = null;
        foreach (Match token in Regex.Matches(text, @"//[^\r\n]*|""((?:\\.|[^""\\])*)""|[{}]", RegexOptions.NonBacktracking))
        {
            if (token.Value[0] == '/') continue;
            if (token.Value[0] == '{') { depth++; key = null; continue; }
            if (token.Value[0] == '}') { depth--; key = null; continue; }
            if (depth != target) continue;
            var value = token.Groups[1].Value.Replace("\\\"", "\"").Replace(@"\\", @"\");
            if (key == null) key = value;
            else { fields[key] = value; key = null; }
        }
        return fields;
    }

    static string Value(string text, string field) => ReadFields(text).GetValueOrDefault(field, "");
    internal static bool Numeric(string id) => ulong.TryParse(id, out var number) && number != 0;
    static Entry Warning(string store, string detail) => new() { Group = "Warning", Name = store, Store = store, Current = detail };
    static Entry Row(string store, string name, string id, string version, bool client = false) => new()
    {
        Group = "Games",
        Store = store,
        Name = name,
        Key = id,
        Current = version,
        IsClient = client,
        Maker = store + (client ? " • Client" : " • Library")
    };

    [Flags]
    enum AppState : uint
    {
        Removed = 1, Required = 2, Installed = 4, Queued = 8, Optional = 16,
        Missing = 32, Corrupt = 128, Running = 256, Paused = 512, Started = 1024, Removing = 2048
    }

    internal static Entry? SteamItem(string text)
    {
        var data = ReadFields(text);
        string Field(string key) => data.GetValueOrDefault(key, "");
        var id = Field("appid");
        var name = Field("name");
        if (!Numeric(id) || name == "" || !uint.TryParse(Field("StateFlags"), out uint flags))
            throw new InvalidDataException("Incomplete Steam manifest");
        bool Has(AppState bits) => ((AppState)flags & bits) != 0;
        if (Has(AppState.Removed | AppState.Removing)) return null;
        var build = Field("buildid");
        var target = Field("TargetBuildID");
        var item = Row(Steam, name, "Steam App " + id, build);
        bool installed = Has(AppState.Installed);
        bool active = Has(AppState.Started | AppState.Running);
        bool repair = Has(AppState.Missing | AppState.Corrupt);
        item.LauncherUpdate = installed && !repair && Has(AppState.Required | AppState.Queued | AppState.Started | AppState.Paused | AppState.Running);
        if (item.LauncherUpdate && Numeric(target)) item.PublisherVersion = target;
        item.State = repair ? "Needs repair" : Has(AppState.Paused) ? "Paused" :
            !installed ? flags == 0 ? "Review" : "Installing" : active ? "Updating" :
            Has(AppState.Queued) ? "Queued" : item.LauncherUpdate ? "Pending" :
            Has(AppState.Optional) ? "Optional" : "No update flagged";
        item.Policy = Field("AutoUpdateBehavior") switch
        {
            "0" => "Steam default",
            "1" => "On launch",
            "2" => "High priority",
            _ => "Preference unknown"
        };
        if (item.State is "Updating" or "Paused" or "Queued" && uint.TryParse(id, out var appId))
        {
            long Bytes(string key) => long.TryParse(Field(key), out var size) && size > 0 ? size : 0;
            item.Transfer = new SteamTransfer(appId, Bytes("BytesDownloaded"), Bytes("BytesToDownload"),
                Bytes("BytesStaged"), Bytes("BytesToStage"));
            item.DownloadProgress = SteamProgressState.Summary(item.Transfer);
        }
        item.Source = "Steam • local manifest\nUpdate preference: " + item.Policy +
            "\nSteam may schedule downloads according to your global settings. Open Steam online before refreshing." +
            "\nBuild IDs follow the installed branch. Content updates may keep the same ID.";
        if (item.SameBuildUpdate)
            item.Source += "\nSteam reports the same installed and target build. Content or configuration can change without a new build number.";
        else if (item.LauncherUpdate && item.PublisherVersion == "")
            item.Source += "\nSteam hasn’t supplied a target build yet.";
        return item;
    }

    internal static bool BetaSelected(string path) => File.Exists(path) && !string.IsNullOrWhiteSpace(ReadShared(path));
    internal static void CompareSteamClient(Entry client, string version, DateTime now)
    {
        if (!Numeric(version) || !Numeric(client.Current)) throw new InvalidDataException("Missing Steam build number.");
        client.LastCheck = now;
        client.PublisherVersion = version;
        client.LauncherUpdate = ulong.Parse(version) > ulong.Parse(client.Current);
        client.State = client.LauncherUpdate ? "Pending" : version == client.Current ? "Checked" : "Review";
        client.Source += $"\nValve stable Windows build {version} • checked {now:G}.";
    }

    internal static Entry? ReadSteamFile(string path)
    {
        var row = SteamItem(ReadShared(path));
        if (row == null) return null;
        if (!Path.GetFileName(path).Equals($"appmanifest_{row.Key[10..]}.acf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Steam manifest ID mismatch");
        row.SteamManifest = path;
        return row;
    }

    internal static List<Entry> SteamLibrary(out string root)
    {
        List<Entry> rows = [];
        root = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string ??
            Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string ?? "";
        if (string.IsNullOrWhiteSpace(root)) return rows;
        if (!Directory.Exists(root)) return [Warning(Steam, "The Steam installation folder is unavailable.")];
        string folder = Path.Combine(root, "steamapps");
        string config = Path.Combine(folder, "libraryfolders.vdf");
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(folder) };
        try
        {
            if (!File.Exists(config)) rows.Add(Warning(Steam, "Library list missing. Only the main folder was scanned."));
            else
                foreach (Match m in Regex.Matches(ReadShared(config), @"(?im)^\s*""path""\s+""([^""]+)"""))
                {
                    var path = m.Groups[1].Value.Replace(@"\\", @"\");
                    if (Path.IsPathFullyQualified(path)) folders.Add(Path.GetFullPath(Path.Combine(path, "steamapps")));
                }

        }
        catch (Exception ex) { rows.Add(Warning(Steam, "Library list • " + ex.Message)); }
        var seen = new HashSet<string>();
        foreach (string dir in folders)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "appmanifest_*.acf"))
                {
                    try
                    {
                        var item = ReadSteamFile(file);
                        if (item != null && seen.Add(item.Key)) rows.Add(item);
                    }
                    catch (Exception ex) { rows.Add(Warning(Steam, Path.GetFileName(file) + " • " + ex.Message)); }
                }
            }
            catch (Exception ex) { rows.Add(Warning(Steam, ex.Message)); }
        }

        return rows;
    }

    static async Task<List<Entry>> ReadSteam()
    {
        var rows = SteamLibrary(out string root);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return rows;
        var package = Path.Combine(root, "package");
        string channel = File.Exists(Path.Combine(package, "steam_client_win64.manifest")) ? "steam_client_win64" : "steam_client_win32";
        var manifest = Path.Combine(package, channel + ".manifest");
        var client = Row(Steam, "Steam Client", "Steam client build", "", true);
        rows.Add(client);
        client.Icon = Path.Combine(root, "steam.exe");
        client.StoreDetected = File.Exists(client.Icon) && Registry.GetValue(@"HKEY_CLASSES_ROOT\steam\shell\open\command", "", null) is string;
        foreach (var row in rows) row.StoreDetected = client.StoreDetected;
        client.Source = "Steam client package • Steam menu → Check for Steam Client Updates";
        if (!File.Exists(client.Icon))
        {
            client.State = "Check failed";
            rows.Add(Warning(Steam, "Steam client executable is unavailable."));
            return rows;
        }
        if (!client.StoreDetected) rows.Add(Warning(Steam, "Steam links unavailable. Open the Steam client manually."));
        try
        {
            if (File.Exists(manifest)) client.Current = Value(ReadShared(manifest), "version");
            if (!Numeric(client.Current)) throw new InvalidDataException("Cannot read the installed Steam build.");
            if (BetaSelected(Path.Combine(package, "beta")))
            {
                client.State = "Check Steam";
                client.Source += "\nBeta channel selected. Use Steam to check this channel.";
                return rows;
            }
            // The stable manifest is public. Check it at startup without account access.
            var version = Value(await Http.GetStringAsync("https://client-update.akamai.steamstatic.com/" + channel), "version");
            CompareSteamClient(client, version, DateTime.Now);
        }
        catch (Exception ex) { client.State = "Check failed"; rows.Add(Warning(Steam, "Client check • " + ex.Message)); }
        return rows;
    }

    internal static Entry? EpicItem(string json, string? pendingVersion = null)
    {
        using var data = JsonDocument.Parse(json);
        var root = data.RootElement;
        string Field(string key) => root.TryGetProperty(key, out var value) ? value.GetString()?.Trim() ?? "" : "";
        bool Flag(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
        string id = Field("AppName"), name = Field("DisplayName");
        if (name == "" || id == "" || (Field("MainGameAppName") is { Length: > 0 } parent && parent != id)) return null;
        if (root.TryGetProperty("AppCategories", out var categories) && categories.ValueKind == JsonValueKind.Array &&
            categories.GetArrayLength() > 0 && !categories.EnumerateArray().Any(x => x.GetString() == "games")) return null;
        string complete = Field("CompleteVersion"), offered = Field("AppVersionString");
        bool incomplete = Flag("bIsIncompleteInstall");
        string installed = complete != "" || incomplete ? complete : offered;
        var item = Row(Epic, name, id, installed);
        item.InstallDir = Field("InstallLocation");
        item.EpicProductId = $"{Field("CatalogNamespace")}:{Field("CatalogItemId")}:{id}";
        var target = !string.IsNullOrWhiteSpace(pendingVersion) ? pendingVersion : incomplete ? offered : "";
        item.LauncherUpdate = installed != "" && target != "" && installed != target;
        if (item.LauncherUpdate) item.PublisherVersion = target;
        item.State = Flag("bNeedsValidation") ? "Needs repair" : item.LauncherUpdate ? "Pending" :
            incomplete || pendingVersion != null ? "Incomplete" : "Check Epic";
        item.Source = "Epic Games • local installation manifest";
        if (Flag("bNeedsValidation")) item.Source += "\nEpic requests file validation.";
        if (item.LauncherUpdate || incomplete || pendingVersion != null) item.Source += "\nInstallation or patch in progress. Check Epic downloads.";
        return item;
    }

    internal static List<Entry> EpicLibraryRows(string directory)
    {
        List<Entry> rows = [];
        var staged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byId = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        string[] Files(string folder)
        {
            if (!Directory.Exists(folder)) return [];
            try { return Directory.GetFiles(folder, "*.item").OrderByDescending(File.GetLastWriteTimeUtc).ToArray(); }
            catch (Exception ex) { rows.Add(Warning(Epic, ex.Message)); return []; }
        }
        foreach (var file in Files(Path.Combine(directory, "Pending")))
        {
            try
            {
                using var doc = JsonDocument.Parse(ReadShared(file));
                var root = doc.RootElement;
                var id = root.GetProperty("AppName").GetString();
                if (!string.IsNullOrWhiteSpace(id))
                    staged.TryAdd(id, root.TryGetProperty("AppVersionString", out var version) ? version.GetString()?.Trim() ?? "" : "");
            }
            catch { rows.Add(Warning(Epic, "Unreadable pending manifest.")); }
        }
        foreach (var file in Files(directory))
        {
            try
            {
                var text = ReadShared(file);
                using var doc = JsonDocument.Parse(text);
                var id = doc.RootElement.GetProperty("AppName").GetString() ?? "";
                var game = EpicItem(text, staged.GetValueOrDefault(id));
                if (game != null) byId.TryAdd(game.Key, game);
            }
            catch { rows.Add(Warning(Epic, "Unreadable Epic installation manifest.")); }
        }
        rows.AddRange(byId.Values);
        return rows;
    }

    internal static int MatchEpic(IEnumerable<Entry> games, string json)
    {
        using var data = JsonDocument.Parse(json);
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in data.RootElement.EnumerateArray())
            if (asset.TryGetProperty("app_name", out var name) && name.GetString() is { Length: > 0 } id &&
                asset.TryGetProperty("asset_infos", out var platforms) && platforms.TryGetProperty("Windows", out var windows) &&
                windows.TryGetProperty("build_version", out var build) && !string.IsNullOrWhiteSpace(build.GetString()))
                versions[id] = build.GetString()!.Trim();
        int matches = 0;
        foreach (var game in games.Where(x => x.Store == Epic && x.Group == "Games" && !x.IsClient))
        {
            if (!versions.TryGetValue(game.Key, out var latest) || game.Current == "")
            {
                if (game.State == "Check Epic") game.State = "No match";
                game.Source += "\nNo comparable Windows build for this account.";
                continue;
            }
            matches++;
            bool different = game.Current != latest;
            if (!game.LauncherUpdate) game.PublisherVersion = latest;
            if (game.State is "Check Epic" or "Stale check") game.State = different ? "Different build" : "Checked";
            game.Source += "\nLegendary • Windows build " + latest +
                (different ? ". Confirm the difference in Epic. Build names do not establish release order." : ". Installed build matches.");
        }
        return matches;
    }

    static Version? Release(string value) => Version.TryParse(value, out var v) ?
        new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision)) : null;

    // Epic can offer a migration independently of patches to the installed launcher.
    // Dismissing the modal does not withdraw the offer. A subsequent rollout decision does.
    static readonly Regex EpicRollout = new(
        @"(?m)^\[(?<time>\d{4}\.\d\d\.\d\d-\d\d\.\d\d\.\d\d):\d+\]\s*\[\s*\d+\]\s*LogEGLv2(?:" +
        @"Upgrade: Rollout:[^\r\n]*?\bupgrade (?<decision>offered|withdrawn)\b" +
        @"|UpgradePrompt: Showing the EGLv2 upgrade prompt\b|Toast: Queueing upgrade toast\b)",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    internal static void EpicClientStatus(Entry client, string log, DateTime now)
    {
        client.State = "Check Epic";
        client.EpicUpgradeOffered = false;
        client.LauncherUpdate = false;
        client.LastCheck = null;
        client.PublisherVersion = "";
        client.Source = "Epic Games Launcher • local self-check and upgrade notices.";
        var session = log.LastIndexOf("LogInit: Build:", StringComparison.Ordinal);
        if (session > 0) log = log[session..];
        var running = Regex.Match(log, @"LogInit: Build: (\d+\.\d+\.\d+)-");
        if (running.Success && Release(running.Groups[1].Value) != Release(client.Current))
        {
            client.Source += "\nThe log is from another installed version. Open Epic and refresh.";
            return;
        }
        EpicPatchStatus(client, log, now);
        var rollout = EpicRollout.Matches(log).LastOrDefault();
        if (rollout == null || rollout.Groups["decision"].Value.Equals("withdrawn", StringComparison.OrdinalIgnoreCase))
            return;
        if (!DateTime.TryParseExact(rollout.Groups["time"].Value, "yyyy.MM.dd-HH.mm.ss",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
            || at < now.AddDays(-1) || at > now.AddMinutes(5))
        {
            if (!client.LauncherUpdate) client.State = "Stale check";
            client.Source += "\nAn older EGLv2 notice could not be confirmed. Check Epic.";
            return;
        }
        client.Source += $"\nEpic offered the EGLv2 launcher upgrade • {at:g}. Open Epic to review the offer.";
        if (log[rollout.Index..].Contains("LogEGLv2Upgrade: DeclineUpgrade:", StringComparison.OrdinalIgnoreCase))
            client.Source += "\nThe previous prompt was dismissed. Epic controls when it appears again.";
        if (!client.LauncherUpdate) client.PublisherVersion = "";
        client.EpicUpgradeOffered = true;
        client.LauncherUpdate = true;
        client.State = "Upgrade offered";
        client.LastCheck = at;
    }

    static void EpicPatchStatus(Entry client, string log, DateTime now)
    {
        var latest = Regex.Matches(log, @"\[(\d{4}\.\d\d\.\d\d-\d\d\.\d\d\.\d\d):\d+\].{0,24}LogSelfUpdateService: Launcher build response EpicGamesLauncher:[^\r\n]*?:(\d+\.\d+\.\d+)-(\d+)").LastOrDefault();
        if (latest == null || !DateTime.TryParseExact(latest.Groups[1].Value, "yyyy.MM.dd-HH.mm.ss",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var stamp)) return;
        client.LastCheck = stamp;
        client.Source += $"\nLauncher self-check • {stamp:g}";
        if (stamp < now.AddDays(-1) || stamp > now.AddMinutes(5)) { client.State = "Stale check"; return; }
        client.PublisherVersion = latest.Groups[2].Value;
        var local = Regex.Match(log, @"LogInit: Build: (\d+\.\d+\.\d+)-(\d+)");
        var installed = Release(client.Current);
        var published = Release(client.PublisherVersion);
        if (installed == null || published == null) return;
        bool newerBuild = local.Success && Release(local.Groups[1].Value) == installed &&
            long.TryParse(latest.Groups[3].Value, out var offered) && long.TryParse(local.Groups[2].Value, out var build) && offered > build;
        client.LauncherUpdate = published > installed || (published == installed && newerBuild);
        if (client.LauncherUpdate)
        {
            client.State = "Pending";
            client.Source += "\nFor client patches, check Epic Settings for Restart and Update.";
            if (published == installed) client.Source += $"\nBuild {local.Groups[2].Value} → {latest.Groups[3].Value}";
        }
        else if (published == installed && log[latest.Index..].Contains("Launcher is up-to-date with the latest available version."))
            client.State = "Checked";
    }

    internal static string ClientLog(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        // Preserve upgrade notices even when they fall outside the log's first and last blocks.
        var signals = new System.Text.StringBuilder();
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("LogInit: Build:", StringComparison.Ordinal) ||
                line.Contains("]LogEGLv2", StringComparison.Ordinal) ||
                line.Contains("]LogSelfUpdateService: Launcher ", StringComparison.Ordinal))
                signals.AppendLine(line);
        }
        return signals.ToString();
    }

    internal static string LegendaryFailure(Exception e) => e switch
    {
        TimeoutException => "Legendary timed out. Retry when the connection is stable.",
        JsonException or InvalidOperationException => "Legendary returned an unsupported library format.",
        System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException => "Cannot run Legendary. Check the selected file and permissions.",
        _ when Regex.IsMatch(e.Message, "login failed|not logged in|authentication failed|invalid_grant", RegexOptions.IgnoreCase) =>
            "Legendary sign-in expired or failed. Sign in under Accounts.",
        _ => "Legendary could not load this account. Check your connection or run Legendary directly for details."
    };

    static async Task<List<Entry>> ReadEpic(LegendaryConnection? legendary)
    {
        string manifests = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"Epic\EpicGamesLauncher\Data\Manifests");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = Path.Combine(local, "com.epicgames.eglv2");
        List<Entry> rows = [];
        Entry? client = null;
        try
        {
            var command = Registry.GetValue(@"HKEY_CLASSES_ROOT\com.epicgames.launcher\shell\open\command", "", null) as string;
            var path = command == null ? "" : Regex.Match(command, @"(?i)[A-Z]:\\[^""]+?EpicGamesLauncher\.exe").Value;
            var v2 = path.StartsWith(Path.Combine(local, @"Epic Games\Launcher\"), StringComparison.OrdinalIgnoreCase)
                || (File.Exists(Path.Combine(root, "installations.jsonl")) && !path.Contains(@"\Portal\", StringComparison.OrdinalIgnoreCase));
            rows = v2 ? EpicV2Rows(root) : EpicLibraryRows(manifests);
            if (File.Exists(path))
            {
                client = Row(Epic, "Epic Games Launcher", "Epic launcher runtime", "", true);
                rows.Add(client);
                foreach (var row in rows) row.StoreDetected = true;
                client.Icon = path;
                client.State = "Check Epic";
                client.Source = "Epic launcher runtime • Settings → Restart and Update if offered.";
                var version = FileVersionInfo.GetVersionInfo(path).FileVersion ?? "";
                client.Current = v2 ? version : version.Split('-')[0];
                string logFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"EpicGamesLauncher\Saved\Logs\EpicGamesLauncher.log");
                if (v2) EpicV2Checks(root, client, rows, DateTime.Now);
                else if (File.Exists(logFile)) EpicClientStatus(client, ClientLog(logFile), DateTime.Now);
                if (client.State is "Check Epic" or "Stale check") rows.Add(Warning(Epic, "No current launcher self-check. Open Epic and refresh."));
            }
        }
        catch
        {
            if (client != null) client.State = "Check failed";
            rows.Add(Warning(Epic, "Cannot read the launcher's version or self-check log."));
        }
        var games = rows.Where(x => x.Group == "Games" && !x.IsClient && (x.LastCheck == null || x.State == "Stale check")).ToList();
        if (legendary != null && games.Count > 0)
        {
            try
            {
                string json = await Scanner.Run(legendary.VerifiedPath(), 90, "list", "--platform", "Windows", "--json", "--force-refresh");
                int matches = MatchEpic(games, json);
                if (matches != games.Count) rows.Add(Warning(Epic, $"Legendary matched {matches} of {games.Count} installed games."));
            }
            catch (Exception ex)
            {
                rows.Add(Warning(Epic, LegendaryFailure(ex)));
                foreach (var game in games.Where(x => x.State == "Check Epic")) game.State = "Check failed";
            }
        }
        else foreach (var game in games.Where(x => x.State == "Check Epic"))
            game.Source += "\nNo account comparison. Check Epic or connect Legendary in Accounts.";
        return rows;
    }

    public static async Task<List<Entry>> Scan(LegendaryConnection? legendary)
    {
        async Task<List<Entry>> Safe(string store, Func<Task<List<Entry>>> operation)
        {
            try { return await operation(); }
            catch (Exception ex) { return [Warning(store, ex.Message)]; }
        }
        var steam = Task.Run(() => Safe(Steam, ReadSteam));
        var epic = Safe(Epic, () => ReadEpic(legendary));
        return [.. await steam, .. await epic];
    }
}
