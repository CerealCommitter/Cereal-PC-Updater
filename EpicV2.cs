using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

internal static partial class GameStores
{
    static string FieldText(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? "" : "";

    static Dictionary<string, (string Name, bool Game)> EpicTitles(string root)
    {
        var titles = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var file = File.Open(Path.Combine(root, @"cache\prod\catalog-cache.json"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(file);
            foreach (var pair in doc.RootElement.GetProperty("items").EnumerateObject())
                if (pair.Value.TryGetProperty("item", out var item) && FieldText(item, "title") is { Length: > 0 } name)
                {
                    var paths = item.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array
                        ? categories.EnumerateArray().Select(x => FieldText(x, "path")).Where(x => x != "").ToList() : [];
                    titles[pair.Name] = (name, paths.Count == 0 || paths.Any(x => (x + "/").StartsWith("games/", StringComparison.OrdinalIgnoreCase)));
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // The catalog is an optional cache of names and categories, never the source of installed titles.
        }
        return titles;
    }

    internal static List<Entry> EpicV2Rows(string root)
    {
        var rows = new List<Entry>();
        var titles = EpicTitles(root);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var file = File.Open(Path.Combine(root, "installations.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // Read one snapshot, so a line Epic adds meanwhile is left for the next refresh.
            var bytes = new byte[file.Length];
            int length = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            bool finished = length > 0 && bytes[length - 1] == '\n';
            using var reader = new StreamReader(new MemoryStream(bytes, 0, length));
            using var header = JsonDocument.Parse(reader.ReadLine() ?? "");
            // The header counts the entries at Epic's last cleanup. Epic then appends changes, so the last line for an installation wins.
            var expected = header.RootElement.GetProperty("entries").GetInt32();
            var current = new Dictionary<string, (JsonElement Item, int Line)>(StringComparer.OrdinalIgnoreCase);
            int count = 0;
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var data = JsonDocument.Parse(line);
                    var item = data.RootElement;
                    var key = FieldText(item, "installationId");
                    if (key == "") key = FieldText(item, "artifactId");
                    if (key == "") throw new JsonException();
                    count++;
                    // A removal names the installation without describing it.
                    bool removed = item.TryGetProperty("deleted", out var deleted) ? deleted.ValueKind is not (JsonValueKind.False or JsonValueKind.Null) :
                        current.ContainsKey(key) && FieldText(item, "artifactId") == "" && !item.TryGetProperty("complete", out _);
                    if (removed) current.Remove(key);
                    else current[key] = (item.Clone(), count);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // An unfinished last line means Epic is still writing it. The earlier entry stands until then.
                    if (!reader.EndOfStream || finished) rows.Add(Warning(Epic, "Unreadable EGLv2 installation record."));
                }
            }
            if (count < expected) rows.Add(Warning(Epic, "Epic's library changed while reading. Refresh games."));
            // A reinstall can leave an older record for the same game. The newest one describes what is installed.
            static DateTimeOffset Written(JsonElement item) => DateTimeOffset.TryParse(FieldText(item, "writtenAt"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var time) ? time : default;
            foreach (var (item, _) in current.Values.OrderByDescending(x => Written(x.Item)).ThenByDescending(x => x.Line))
            {
                string Field(string key) => FieldText(item, key);
                bool Flag(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
                var id = Field("artifactId");
                if (id == "" || !item.TryGetProperty("complete", out _))
                {
                    rows.Add(Warning(Epic, "Unreadable EGLv2 installation record."));
                    continue;
                }
                if (Field("platform") is not ("" or "Windows") || !seen.Add(id)) continue;
                var known = titles.GetValueOrDefault(Field("itemId"), ("", true));
                // Unreal Engine, its plugins and add-ons share this index. The classic launcher check skips them too.
                if (!known.Item2 || Flag("isFab") || Field("namespace").Equals("ue", StringComparison.OrdinalIgnoreCase)) continue;
                string name = known.Item1;
                if (name == "") name = Path.GetFileNameWithoutExtension(Field("launchExecutable"));
                if (name == "") name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Field("dir")));
                var game = Row(Epic, name == "" ? id : name, id, Field("version"));
                game.EpicProductId = $"{Field("namespace")}:{Field("itemId")}:{id}";
                game.InstallDir = Field("dir");
                game.State = Flag("complete") ? "Check Epic" : "Incomplete";
                game.Source = "Epic Games • EGLv2 installation record";
                rows.Add(game);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            rows.Add(Warning(Epic, "EGLv2 library unavailable. Open Epic and refresh games."));
        }
        return rows;
    }

    static readonly Regex EpicSignal = new("""(?:^|\s)(category|app_id|installed_version|available_version|mode|result|game_count|failure_count)=(?:"([^"]*)"|(\S+))""", RegexOptions.NonBacktracking);

    internal static void EpicV2Checks(string root, Entry client, List<Entry> rows, DateTime now)
    {
        client.EpicV2 = true;
        client.Source = "Epic Games • EGLv2 self-check";
        client.State = "Check Epic";
        var games = rows.Where(x => x.EpicProductId != "" && x.State == "Check Epic")
            .ToDictionary(x => x.EpicProductId, StringComparer.OrdinalIgnoreCase);
        var target = EpicTarget(root, now);
        bool settled = client.Current == "";
        foreach (var session in EpicLogs(Path.Combine(root, "logs")).GroupBy(x => x.Session).OrderByDescending(x => x.Key).Take(5))
        {
            // Epic logs its own version decision only at startup and when it changes. A null version means updates are switched off.
            (string? Version, DateTime At)? decision = null;
            var made = DateTime.MinValue; // Later checks confirm a decision without making it newer than Epic's settings.
            (bool Emergency, bool Developer) pinned = default; // An override in Epic outranks its settings.
            foreach (var (path, _, _) in session.OrderByDescending(x => x.Part)) // Oldest part first.
            {
                try
                {
                    using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(file);
                    while (reader.ReadLine() is { } line) Read(line, ref decision, ref made, ref pinned);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // Epic is replacing this part.
            }
            if (settled) continue;
            bool overridden = pinned.Emergency || pinned.Developer;
            if (decision == null)
            {
                // With an override, neither the settings nor an older session say which version Epic wants.
                if (overridden) { settled = true; continue; }
                // The log of a long session loses its start. Older sessions count only when Epic's settings are missing too.
                if (target == null) continue;
                decision = target;
            }
            else if (decision is { Version: { } decided, At: var confirmed } && target is { At: var polled } wanted && polled > made)
            {
                // Epic logs a decision when its settings change, so both should agree. If not, newer settings can switch updates off
                // or name a newer version, but they never hide an update that the log reported.
                if (decided == wanted.Version ? polled > confirmed : !overridden && (wanted.Version == null || Newer(wanted.Version, decided))) decision = target;
            }
            Settle(decision.Value);
        }
        if (!settled && target != null) Settle(target.Value);
        foreach (var row in rows.Where(x => x.LastCheck != null))
            row.Source += $"\nEpic launcher check • {row.LastCheck:g}. Open Epic online and refresh games to pick up newer results.";

        static bool Newer(string version, string installed) => Release(version.Split('+')[0]) > Release(installed.Split('+')[0]);

        void Settle((string? Version, DateTime At) decision)
        {
            settled = true;
            if (decision.Version != null) Decide(client, decision.Version, "", decision.At);
        }

        void Read(string line, ref (string? Version, DateTime At)? decision, ref DateTime made, ref (bool Emergency, bool Developer) pinned)
        {
            int start = line.IndexOf("category=", StringComparison.Ordinal);
            if (start < 1 || !(line.AsSpan(start).StartsWith("category=SelfUpdate.") ||
                line.AsSpan(start).StartsWith("category=Download.UpdateCheck") ||
                line.AsSpan(start).StartsWith("category=UpdateCheck.Completed"))) return;
            int end = line.IndexOf(' ');
            if (end < 1 || !DateTimeOffset.TryParse(line.AsSpan(0, end), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return;
            var at = time.LocalDateTime;
            if (at > now.AddMinutes(5)) return;
            var fields = new Dictionary<string, string>();
            foreach (Match m in EpicSignal.Matches(line[start..]))
                fields[m.Groups[1].Value] = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            string Get(string key) => fields.GetValueOrDefault(key, "");
            var category = Get("category");
            var available = Get("available_version");
            if (category == "SelfUpdate.StableTarget.Read") pinned.Emergency = line.Contains("emergency_override=true", StringComparison.Ordinal);
            else if (category == "SelfUpdate.FlagsForwarded") pinned.Developer = line.Contains("\"devOverride\":true", StringComparison.Ordinal);
            else if (category == "SelfUpdate.DecisionChanged")
            {
                // Before its settings load, Epic reports updates as off for a moment.
                if (Get("installed_version") != client.Current || line.Contains("\"ldReady\":false", StringComparison.Ordinal)) return;
                if (Get("mode") != "disabled" && available == "") return;
                decision = (Get("mode") == "disabled" ? null : available, at);
                made = at;
            }
            else if (category == "UpdateCheck.Completed")
            {
                // A later online check in the same session means the decision still stands.
                if (decision is { Version: not null } && Get("result") == "completed" && Get("game_count") is not ("" or "0") && Get("failure_count") is "" or "0")
                    decision = (decision.Value.Version, at);
            }
            else if (category.StartsWith("Download.UpdateCheck", StringComparison.Ordinal) && games.GetValueOrDefault(Get("app_id")) is { } row && row.Current != "" && Get("installed_version") == row.Current && !(row.LastCheck >= at) && available != "")
                Decide(row, available, category, at);
        }

        void Decide(Entry row, string available, string category, DateTime at)
        {
            row.LastCheck = at;
            row.LauncherUpdate = false;
            row.PublisherVersion = "";
            if (at < now.AddDays(-1)) { row.State = "Stale check"; return; }
            row.PublisherVersion = available;
            if (available == row.Current)
                row.State = row.IsClient || category == "Download.UpdateCheckUpToDate" ? "Checked" : "Review";
            else
            {
                row.LauncherUpdate = row.IsClient ? Newer(available, row.Current) :
                    category is "Download.UpdateCheckAvailable" or "Download.UpdateCheckUpdateAvailable" or "Download.UpdateCheckUpdateRequired" or "Download.UpdateCheckFound";
                row.State = row.LauncherUpdate ? "Pending" : "Different build";
            }
        }
    }

    // Epic downloads its settings about every 15 minutes and rewrites this file each time, even when nothing changed.
    // The version Epic wants to run is one of them, so the file's time is when Epic last confirmed it.
    static (string? Version, DateTime At)? EpicTarget(string root, DateTime now)
    {
        try
        {
            var path = Path.Combine(root, @"cache\prod\launchdarkly\relay-flags.json");
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var at = File.GetLastWriteTime(file.SafeFileHandle);
            using var doc = JsonDocument.Parse(file);
            var flags = doc.RootElement.GetProperty("flags");
            var version = FieldText(flags, "self-update-target-version");
            var mode = FieldText(flags, "self-update-mode");
            if (mode == "" || at > now.AddMinutes(5)) return null;
            if (mode == "disabled") return (null, at);
            return Release(version.Split('+')[0]) == null ? null : (version, at);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null; // Fall back to the launcher's log.
        }
    }

    // Each name holds the session's start time in UTC. When a log is full, Epic renames it to .log.1 and continues in a new .log.
    internal static List<(string Path, DateTime Session, int Part)> EpicLogs(string folder)
    {
        var found = new List<(string, DateTime, int)>();
        if (!Directory.Exists(folder)) return found;
        foreach (var path in Directory.EnumerateFiles(folder, "EpicGamesLauncher_*"))
        {
            var name = Regex.Match(Path.GetFileName(path), @"^EpicGamesLauncher_(.+)\.log(?:\.(\d{1,3}))?$", RegexOptions.IgnoreCase);
            if (!name.Success) continue;
            DateTime.TryParseExact(name.Groups[1].Value, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var session);
            found.Add((path, session, name.Groups[2].Success ? int.Parse(name.Groups[2].Value, CultureInfo.InvariantCulture) : 0));
        }
        return found;
    }
}
