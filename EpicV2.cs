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
                    titles[pair.Name] = (name, paths.Count == 0 || paths.Contains("games"));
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
            using var reader = new StreamReader(file);
            using var header = JsonDocument.Parse(reader.ReadLine() ?? "");
            var expected = header.RootElement.GetProperty("entries").GetInt32();
            int count = 0;
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var data = JsonDocument.Parse(line);
                    var item = data.RootElement;
                    string Field(string key) => FieldText(item, key);
                    var id = Field("artifactId");
                    if (id == "" || !item.TryGetProperty("complete", out var complete)) throw new JsonException();
                    count++;
                    if (Field("platform") is not ("" or "Windows") || !seen.Add(id)) continue;
                    var known = titles.GetValueOrDefault(Field("itemId"), ("", true));
                    // Unreal Engine, its plugins and add-ons share this index. The classic launcher check skips them too.
                    if (!known.Item2 || Field("namespace").Equals("ue", StringComparison.OrdinalIgnoreCase)) continue;
                    string name = known.Item1;
                    if (name == "") name = Path.GetFileNameWithoutExtension(Field("launchExecutable"));
                    if (name == "") name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Field("dir")));
                    var game = Row(Epic, name == "" ? id : name, id, Field("version"));
                    game.EpicProductId = $"{Field("namespace")}:{Field("itemId")}:{id}";
                    game.InstallDir = Field("dir");
                    game.State = complete.ValueKind == JsonValueKind.True ? "Check Epic" : "Incomplete";
                    game.Source = "Epic Games • EGLv2 installation record";
                    rows.Add(game);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    rows.Add(Warning(Epic, "Unreadable EGLv2 installation record."));
                }
            }
            if (count != expected) rows.Add(Warning(Epic, "Epic's library changed while reading. Refresh games."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            rows.Add(Warning(Epic, "EGLv2 library unavailable. Open Epic and refresh games."));
        }
        return rows;
    }

    static readonly Regex EpicSignal = new("""(?:^|\s)(category|app_id|installed_version|available_version|mode|result|game_count)=(?:"([^"]*)"|(\S+))""", RegexOptions.NonBacktracking);

    internal static void EpicV2Checks(string root, Entry client, List<Entry> rows, DateTime now)
    {
        client.EpicV2 = true;
        client.Source = "Epic Games • EGLv2 self-check";
        client.State = "Check Epic";
        var games = rows.Where(x => x.EpicProductId != "" && x.State == "Check Epic")
            .ToDictionary(x => x.EpicProductId, StringComparer.OrdinalIgnoreCase);
        var logs = Path.Combine(root, "logs");
        if (!Directory.Exists(logs)) return;
        foreach (var path in Directory.EnumerateFiles(logs, "EpicGamesLauncher_*.log")
            .OrderByDescending(File.GetLastWriteTimeUtc).Take(5))
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            Dictionary<string, string>? decision = null;
            while (reader.ReadLine() is { } line)
            {
                int start = line.IndexOf("category=", StringComparison.Ordinal);
                if (start < 1 || !(line.AsSpan(start).StartsWith("category=SelfUpdate.DecisionChanged") ||
                    line.AsSpan(start).StartsWith("category=Download.UpdateCheck") ||
                    line.AsSpan(start).StartsWith("category=UpdateCheck.Completed"))) continue;
                int end = line.IndexOf(' ');
                if (end < 1 || !DateTimeOffset.TryParse(line.AsSpan(0, end), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;
                var at = time.LocalDateTime;
                var fields = new Dictionary<string, string>();
                foreach (Match m in EpicSignal.Matches(line[start..]))
                    fields[m.Groups[1].Value] = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
                string Get(string key) => fields.GetValueOrDefault(key, "");
                var category = Get("category");
                // Epic logs its own version decision only at startup and when it changes.
                // A later online check in the same session means that decision still stands.
                if (category == "SelfUpdate.DecisionChanged") decision = Get("mode") == "disabled" ? null : fields;
                else if (category == "UpdateCheck.Completed")
                {
                    if (decision == null || Get("result") != "completed" || Get("game_count") is "" or "0") continue;
                    fields = decision;
                    category = Get("category");
                }
                var row = category == "SelfUpdate.DecisionChanged" ? client : games.GetValueOrDefault(Get("app_id"));
                var available = Get("available_version");
                if (row == null || row.Current == "" || Get("installed_version") != row.Current ||
                    row.LastCheck >= at || at > now.AddMinutes(5)) continue;
                if (row.IsClient && Get("mode") == "disabled") continue;
                if (!row.IsClient && !category.StartsWith("Download.UpdateCheck", StringComparison.Ordinal)) continue;
                if (available.Length == 0) continue;
                row.LastCheck = at;
                row.LauncherUpdate = false;
                row.PublisherVersion = "";
                if (at < now.AddDays(-1)) { row.State = "Stale check"; continue; }
                row.PublisherVersion = available;
                if (available == row.Current)
                    row.State = row.IsClient || category == "Download.UpdateCheckUpToDate" ? "Checked" : "Review";
                else
                {
                    row.LauncherUpdate = row.IsClient ?
                        Release(available.Split('+')[0]) > Release(row.Current.Split('+')[0]) :
                        category is "Download.UpdateCheckAvailable" or "Download.UpdateCheckUpdateAvailable" or "Download.UpdateCheckUpdateRequired" or "Download.UpdateCheckFound";
                    row.State = row.LauncherUpdate ? "Pending" : "Different build";
                }
            }
        }
        foreach (var row in rows.Where(x => x.LastCheck != null))
            row.Source += $"\nEpic launcher check • {row.LastCheck:g}. Open Epic online and refresh games to pick up newer results.";
    }
}
