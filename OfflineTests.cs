using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Text.Json;

namespace ComputerUpdater;

public partial class MainWindow
{
    static List<Entry> Samples()
    {
        var rows = new List<Entry>();
        foreach (var (name, current, latest) in new[] {
            ("Blender","4.2.0","4.3.0"), ("Git","2.48.0","2.49.0"), ("PowerToys","0.89","0.90"),
            ("VLC media player","3.0.20","3.0.21"), ("Visual Studio Code","1.95","1.96") })
            rows.Add(new Entry { Group = "Applications", Name = name, Current = current, Target = latest, State = "Update" });
        rows.Add(new Entry { Group = "Applications", Name = "Microsoft.GamingApp", Current = "1.2.3" });
        rows.Add(new Entry { Group = "Applications", Name = "Ubisoft Connect", Current = "2.0" });
        rows.Add(new Entry { Group = "Windows", Name = "Windows cumulative update", State = "Update", Target = "KB00001", UpdateId = "sample.1" });
        rows.Add(new Entry { Group = "Hardware", Name = "Example board", State = "Review" });
        rows.Add(new Entry { Group = "Drivers", Name = "Display adapter", State = "Checked" });
        foreach (var store in new[] { "Steam", "Epic" })
            rows.Add(new Entry
            {
                Group = "Games",
                Store = store,
                StoreDetected = true,
                IsClient = true,
                Maker = store + " • Client",
                Name = store + " Client",
                Current = store == "Steam" ? "1797911173" : "20.3.13",
                LastCheck = DateTime.Now,
                State = store == "Epic" ? "Upgrade offered" : "Checked",
                EpicUpgradeOffered = store == "Epic",
                LauncherUpdate = store == "Epic"
            });
        foreach (var (name, store, state) in new[] { ("Alpine Crossing","Steam","Pending"), ("Coastal Rally","Steam","Paused"),
            ("Moon Harbor","Epic","Pending"), ("Ocean Drift","Epic","Check Epic"), ("Pioneer Valley","Steam","No update flagged"),
            ("City Garden","Epic","Different build"), ("Space Trail","Steam","Needs repair") })
        {
            bool pending = state is "Pending" or "Paused";
            rows.Add(new Entry
            {
                Name = name,
                Key = store == "Steam" ? $"Steam App {rows.Count}" : "example",
                EpicProductId = store == "Epic" ? "test:sample:example" : "",
                Group = "Games",
                Store = store,
                Maker = store + " • Library",
                State = state,
                StoreDetected = true,
                LauncherUpdate = pending,
                Policy = store == "Steam" ? "On launch" : "",
                Current = store == "Steam" ? "27305688" : "1.2.0",
                PublisherVersion = pending || state == "Different build" ? store == "Steam" ? "27435392" : "1.3.0" : ""
            });
        }
        return rows;
    }

    static void TestEpicV2(string root, Action<bool, string> check)
    {
        var now = DateTime.Now;
        var cache = Directory.CreateDirectory(Path.Combine(root, "cache", "prod"));
        var logs = Directory.CreateDirectory(Path.Combine(root, "logs"));
        File.WriteAllText(Path.Combine(cache.FullName, "catalog-cache.json"), """{"items":{"sku":{"item":{"title":"Fixture game"}}}}""");
        var index = Path.Combine(root, "installations.jsonl");
        const string entry = """{"complete":true,"namespace":"shop","itemId":"sku","artifactId":"product","version":"1.0","platform":"Windows","dir":"C:\\Game","launchExecutable":"Fallback.exe"}""";
        File.WriteAllText(index, "{\"version\":1,\"entries\":2}\n" + entry + "\n" + entry);
        var log = Path.Combine(logs.FullName, "EpicGamesLauncher_test.log");
        var stamp = now.ToUniversalTime().AddMinutes(-5).ToString("O");
        string self = stamp + """ INFO category=SelfUpdate.DecisionChanged available_version="0.139.0+hash" installed_version="0.139.0+hash" mode="forced" result="none" """;
        string current = stamp + " DEBUG category=Download.UpdateCheckUpToDate app_id=shop:sku:product installed_version=1.0 available_version=1.0 build_label=Live";
        (Entry client, Entry game) Scan(string signals, DateTime at)
        {
            var games = GameStores.EpicV2Rows(root);
            var game = games.Single();
            var client = new Entry { Group = "Games", Store = "Epic", IsClient = true, Current = "0.139.0+hash" };
            games.Add(client);
            File.WriteAllText(log, signals);
            GameStores.EpicV2Checks(root, client, games, at);
            return (client, game);
        }
        var (client, game) = Scan(self + "\n" + current, now);
        check(client.State == "Checked" && !client.EpicUpgradeOffered && !client.LauncherUpdate &&
            game is { Name: "Fixture game", State: "Checked", Latest: "1.0", InstallDir: @"C:\Game" }, "EGLv2 current client and game");
        var pending = Scan(self.Replace("available_version=\"0.139.0", "available_version=\"0.140.0") + "\n" +
            current.Replace("UpToDate", "Available").Replace("available_version=1.0", "available_version=2.0"), now);
        check(pending.client.LauncherUpdate && pending.game.LauncherUpdate && pending.game.Latest == "2.0", "EGLv2 pending");
        var mismatch = Scan(self.Replace("installed_version=\"0.139", "installed_version=\"0.138") + "\n" +
            current.Replace("shop:sku", "other:sku") + "\n" + current.Replace("installed_version=1.0", "installed_version=0.9"), now);
        check(mismatch.client.State == "Check Epic" && mismatch.game.State == "Check Epic", "EGLv2 identity and version");
        var stale = Scan(self + "\n" + current, now.AddDays(2));
        check(stale.client.State == "Stale check" && stale.game.State == "Stale check", "EGLv2 expiry");
        // Epic can stay open for days without logging its own version again.
        string Completed(DateTime at, string result = "completed", int count = 1) => at.ToUniversalTime().AddMinutes(-5).ToString("O") +
            $" EVENT event UpdateCheck.Completed category=UpdateCheck.Completed game_count={count} result=\"{result}\"";
        var later = now.AddDays(5);
        var open = Scan(self + "\n" + Completed(later), later);
        check(open.client.State == "Checked" && open.client.LastCheck > later.AddHours(-1), "EGLv2 long session");
        var offered = Scan(self.Replace("available_version=\"0.139.0", "available_version=\"0.140.0") + "\n" + Completed(later), later);
        check(offered.client is { LauncherUpdate: true, State: "Pending" }, "EGLv2 long session update");
        check(Scan(self + "\n" + Completed(later, "failed"), later).client.State == "Stale check" &&
            Scan(self + "\n" + Completed(later) + " failure_count=1", later).client.State == "Stale check" &&
            Scan(self + "\n" + Completed(later, count: 0), later).client.State == "Stale check" &&
            Scan(self + "\n" + self.Replace("forced", "disabled") + "\n" + Completed(later), later).client.State == "Check Epic" &&
            Scan(Completed(later), later).client.State == "Check Epic", "EGLv2 session without a current decision");
        // A full log is renamed and later deleted, taking the version decision with it. Epic's settings file still has the version.
        var relay = Path.Combine(Directory.CreateDirectory(Path.Combine(cache.FullName, "launchdarkly")).FullName, "relay-flags.json");
        (Entry client, Entry game) Target(string version, DateTime written, string signals, string mode = "forced")
        {
            File.WriteAllText(relay, $$"""{"version":2,"flags":{"self-update-mode":"{{mode}}","self-update-target-version":"{{version}}"} }""");
            File.SetLastWriteTime(relay, written);
            return Scan(signals, later);
        }
        var recent = later.AddMinutes(-10);
        check(Target("0.139.0+hash", recent, Completed(later)).client is { State: "Checked", LauncherUpdate: false } rolled && rolled.LastCheck > later.AddHours(-1), "EGLv2 replaced log");
        check(Target("0.140.0+next", recent, self + "\n" + Completed(later)).client is { State: "Pending", LauncherUpdate: true, PublisherVersion: "0.140.0+next" }, "EGLv2 target update");
        check(Target("0.138.0+old", recent, "").client is { State: "Different build", LauncherUpdate: false }, "EGLv2 older target");
        check(Target("0.139.0+hash", later.AddDays(-2), "").client.State == "Stale check" && Target("0.139.0+hash", later.AddHours(1), "").client.State == "Check Epic" &&
            Target("0.139.0+hash", recent, "", "disabled").client.State == "Check Epic" && Target("", recent, "").client.State == "Check Epic", "EGLv2 unusable target");
        // The running session's own decision counts first, and neither source may hide an update found by the other.
        string Decision(DateTime at, string available, string mode = "forced") => at.ToUniversalTime().ToString("O") +
            $" INFO category=SelfUpdate.DecisionChanged available_version=\"{available}\" installed_version=\"0.139.0+hash\" mode=\"{mode}\"";
        check(Target("0.139.0+hash", recent, Decision(recent.AddMinutes(5), "0.140.0+next")).client.State == "Pending" &&
            Target("0.139.0+hash", recent, Decision(recent.AddMinutes(-60), "0.140.0+next")).client.State == "Pending" &&
            Target("0.140.0+next", recent, Decision(recent.AddMinutes(-60), "0.139.0+hash")).client.State == "Pending" &&
            Target("0.140.0+next", recent, Decision(recent.AddMinutes(5), "0.139.0+hash")).client.State == "Checked", "EGLv2 sources disagree");
        check(Target("0.140.0+next", recent, Decision(recent.AddMinutes(-60), "0.140.0+next") + "\n" + Decision(recent, "", "disabled"), "disabled").client is { State: "Check Epic", LauncherUpdate: false } &&
            Target("0.140.0+next", recent, Decision(recent.AddMinutes(-60), "", "disabled")).client.State == "Check Epic", "EGLv2 withdrawn update");
        check(Target("0.140.0+next", recent, Decision(recent.AddMinutes(-60), "0.140.0+next"), "disabled").client is { State: "Check Epic", LauncherUpdate: false } &&
            Target("0.140.0+next", recent, Decision(recent.AddMinutes(5), "0.140.0+next"), "disabled").client.State == "Pending", "EGLv2 update withdrawn in settings");
        check(Target("0.141.0+last", recent, Decision(recent.AddDays(-2), "0.140.0+next")).client is { State: "Pending", PublisherVersion: "0.141.0+last" } &&
            Target("0.140.0+next", recent, Decision(recent.AddMinutes(-60), "0.141.0+last")).client.PublisherVersion == "0.141.0+last", "EGLv2 second update");
        foreach (var pin in new[] { "category=SelfUpdate.StableTarget.Read emergency_override=true", "{\"devOverride\":true} category=SelfUpdate.FlagsForwarded" })
        {
            string pinned = recent.AddMinutes(-61).ToUniversalTime().ToString("O") + " INFO " + pin + "\n" + Decision(recent.AddMinutes(-60), "0.139.0+hash");
            check(Target("0.140.0+next", recent, pinned).client.State == "Checked" && Target("0.140.0+next", recent, pinned, "disabled").client.State == "Checked" &&
                Target("0.140.0+next", recent, pinned.Replace("=true", "=false").Replace(":true", ":false")).client.State == "Pending", "EGLv2 override");
            string marker = pinned.Split('\n')[0];
            check(Target("0.140.0+next", recent, marker).client is { State: "Check Epic", LauncherUpdate: false } &&
                Target("0.140.0+next", recent, marker.Replace("=true", "=false").Replace(":true", ":false")).client.State == "Pending", "EGLv2 override without a decision");
        }
        check(Target("0.139.0+hash", recent, current.Replace("Download.UpdateCheckUpToDate", "UpdateCheck.CompletedGame")).game.State == "Check Epic", "EGLv2 unrelated event");
        check(Target("0.139.0+hash", recent, Decision(recent.AddMinutes(5), "", "disabled") + " {\"ldReady\":false}").client.State == "Checked", "EGLv2 settings not loaded yet");
        check(Target("0.139.0+hash", later.AddDays(-2), self + "\n" + Completed(later)).client.State == "Checked", "EGLv2 old target with a current log");
        var older = Path.Combine(logs.FullName, "EpicGamesLauncher_2026-12-25_08-04-52.log");
        File.Move(log, older);
        File.WriteAllText(older, self);
        log = Path.Combine(logs.FullName, "EpicGamesLauncher_2026-12-25_08-06-32.log");
        File.WriteAllText(log + ".1", Completed(later.AddHours(-20)));
        check(Target("0.139.0+hash", recent, Completed(later)).client is { State: "Checked", LastCheck: var seen } && seen > later.AddHours(-1), "EGLv2 long session after its log start was deleted");
        File.Delete(relay);
        check(Scan(Completed(later), later).client.State == "Stale check", "EGLv2 earlier session without settings");
        File.WriteAllText(log + ".1", self);
        check(Scan(Completed(later), later).client.State == "Checked", "EGLv2 decision in the older part");
        using (File.Open(log + ".1", FileMode.Open, FileAccess.Read, FileShare.None))
            check(Target("0.139.0+hash", recent, "").client.State == "Checked", "EGLv2 log being replaced");
        File.Delete(log + ".1");
        File.Delete(older);
        File.WriteAllText(relay, "{");
        check(Scan(self + "\n" + Completed(later), later).client.State == "Checked", "EGLv2 unreadable target");
        File.Delete(relay);
        File.WriteAllText(log + ".1", current);
        check(Scan("", now).game.State == "Checked", "EGLv2 game check in the older log");
        File.Delete(log + ".1");
        File.WriteAllText(Path.Combine(cache.FullName, "catalog-cache.json"),
            """{"items":{"sku":{"item":{"title":"Fixture game","categories":[{"path":"applications"},{"path":"Games/edition"}]}},"addon":{"item":{"title":"Plugin","categories":[{"path":"addons"}]}}}}""");
        File.WriteAllText(index, "{\"version\":1,\"entries\":3}\n" + entry + "\n" + entry.Replace("sku", "engine").Replace("product", "UE_5.8").Replace("shop", "ue") + "\n" +
            entry.Replace("sku", "addon").Replace("product", "Plugin"));
        check(GameStores.EpicV2Rows(root).Single().Name == "Fixture game", "EGLv2 lists only games");
        // Epic appends changes and removals below the entries counted in the header.
        string Record(string id, string version, bool complete = true) => entry.Replace("{", $"{{\"installationId\":\"{id}\",").Replace("product", "app-" + id)
            .Replace("\"1.0\"", $"\"{version}\"").Replace("true", complete ? "true" : "false");
        File.WriteAllText(index, "{\"version\":1,\"entries\":1}\n" + string.Join("\n", Record("A", "", false), Record("B", "1.0"), Record("A", "2.0"),
            "{\"installationId\":\"B\",\"writtenAt\":\"2026-12-30T00:00:00Z\",\"deleted\":true}", "{\"installationId\":\"A\",\"vers"));
        check(GameStores.EpicV2Rows(root).Single() is { Current: "2.0", State: "Check Epic", Key: "app-A" }, "EGLv2 appended changes");
        List<Entry> Library(int entries, params string[] lines)
        {
            File.WriteAllText(index, $"{{\"version\":1,\"entries\":{entries}}}\n" + string.Join("\n", lines));
            return GameStores.EpicV2Rows(root);
        }
        check(Library(1, Record("A", "1.0"), "{\"installationId\":\"A\",\"writtenAt\":\"2026-12-30T00:00:00Z\"}").Count == 0, "EGLv2 bare removal");
        string Dated(string id, string version, int day) => Record("A", version).Replace("\"installationId\":\"A\"", $"\"installationId\":\"{id}\",\"writtenAt\":\"2026-12-{day}T00:00:00Z\"");
        check(Library(2, Dated("old", "1.0", 10), Dated("new", "2.0", 20)).Single().Current == "2.0" &&
            Library(2, Dated("new", "2.0", 20), Dated("old", "1.0", 10)).Single().Current == "2.0", "EGLv2 reinstall");
        string Undated(string id, string version) => Record("A", version).Replace("\"installationId\":\"A\"", $"\"installationId\":\"{id}\"");
        check(Library(2, Undated("old", "1.0"), Undated("new", "2.0")).Single().Current == "2.0" &&
            Library(2, Dated("old", "1.0", 20), Dated("new", "2.0", 20)).Single().Current == "2.0" &&
            Library(2, Dated("old", "1.0", 20), Dated("new", "2.0", 20).Replace("00Z", "00.500Z")).Single().Current == "2.0", "EGLv2 reinstall order");
        check(Library(1, Record("A", "1.0"), "{}", Record("B", "1.0")).Count(x => x.Group == "Warning") == 1 &&
            Library(1, Record("A", "1.0"), "{}\n").Count(x => x.Group == "Warning") == 1 &&
            Library(1, Record("A", "1.0"), "{").Count(x => x.Group == "Warning") == 0, "EGLv2 unreadable record");
        check(Library(2, Record("A", "1.0")).Any(x => x.Current.Contains("changed while reading")), "EGLv2 missing records");
        string Driver(string name, string version, string group = "Drivers") => new Entry { Group = group, Name = name, Key = group == "Hardware" ? "GPU" : "", Current = version }.Installed;
        check(Driver("NVIDIA GeForce RTX 5090", "32.0.16.2101") == "621.01" && Driver("NVIDIA GeForce RTX 5090", "32.0.16.2101", "Hardware") == "621.01" &&
            Driver("NVIDIA GeForce RTX 3080", "32.0.15.6094") == "560.94" && Driver("NVIDIA GeForce GTX 970", "30.0.15.123") == "501.23", "NVIDIA driver number");
        check(Driver("AMD Radeon(TM) Graphics", "32.0.21045.35002") == "32.0.21045.35002" && Driver("NVIDIA High Definition Audio", "1.4.5.7") == "1.4.5.7" &&
            Driver("NVIDIA GeForce RTX 5090", "") == "—" && Driver("NVIDIA GeForce RTX 5090", "621.01") == "621.01", "Other driver versions");
        var offer = new Entry { Group = "Drivers", Name = "NVIDIA - Display - 32.0.16.2205", Current = "32.0.16.2101", Target = "32.0.16.2205", UpdateId = "x" };
        check(offer is { Ready: true, Installed: "621.01", Latest: "622.05", Target: "32.0.16.2205" }, "NVIDIA Windows Update offer");
        offer.Target = "NVIDIA Display Driver Update (32.0.16.2205)";
        check(offer.Latest == "622.05", "NVIDIA version inside a title");
        offer.Target = "32.0.16.2205";
        Scanner.Unconfirmed(offer, "Unconfirmed.");
        check(offer.Source.Contains("Last known version: 621.01. Requested: 622.05."), "Unconfirmed NVIDIA driver");
        Entry Offered(string id) => new() { Group = "Windows", Name = id, UpdateId = id, Target = "KB1", State = "Update" };
        var windows = WindowsUpdates.Combine([Offered("a.1")], filter =>
            filter == " and DeploymentAction='OptionalInstallation'" ? [Offered("a.1"), Offered("b.1")] : throw new Exception(filter));
        check(windows is { OptionalProblem: "", Updates: [{ UpdateId: "a.1", Automatic: true, NeedsReview: false }, { UpdateId: "b.1", Ready: true, Automatic: false, NeedsReview: true, DisplayState: "Optional" }] },
            "Optional Windows updates");
        check(WindowsUpdates.Combine([Offered("a.1")], _ => throw new Exception("offline")) is { OptionalProblem: "offline", Updates.Count: 1 } &&
            WindowsUpdates.Combine([], _ => throw new Exception("")).OptionalProblem != "",
            "A failed optional search keeps the other updates");
        var lookups = new List<string>();
        int Lookup(bool optional) => WindowsUpdates.Find(filter => { lookups.Add(filter); return filter.Contains("OptionalInstallation") == optional ? 1 : 0; }, x => x, Guid.Empty, 7);
        check(Lookup(false) == 1 && lookups.Count == 1 && Lookup(true) == 1 && lookups.Count == 3 &&
            lookups.All(x => x.StartsWith($" and UpdateID='{Guid.Empty:D}' and RevisionNumber=7")), "Find an optional update before installing");
        List<Entry> Machine() => [new() { Key = "Board", Maker = "ASRock", Name = "X1 Sample" }, new() { Key = "BIOS", Current = "P1.10" }, new() { Key = "CPU", Maker = "AuthenticAMD" }];
        string Bios(params string[] pages)
        {
            var machine = Machine();
            int request = 0;
            try { Task.Run(() => Asrock.Check(machine, _ => pages[request++] is var page && page == "offline" ? Task.FromException<string>(new System.Net.Http.HttpRequestException(page)) : Task.FromResult(page), TimeSpan.Zero)).GetAwaiter().GetResult(); }
            catch (Exception ex) when (request == 2) { return ex.Message; }
            return $"{machine[1].PublisherVersion} {machine[1].State} {request}";
        }
        const string biosPage = "<meta content=\"ASRock X1 Sample\">Latest BIOS: 1.20<br";
        check(Bios(biosPage) == "1.20 Review 1" && Bios("partial", biosPage) == "1.20 Review 2" && Bios("offline", biosPage) == "1.20 Review 2" &&
            Bios("partial", "partial").StartsWith("Could not verify"), "ASRock retry");
        check(KbArticles.Readable("December 11, 2026 &#x2014; KB5143899 (OS Builds 26300.10253, 26200.10253 and 26100.10253) Out-of-band | Microsoft Support", "KB5143899") == "Windows out-of-band update • December 11, 2026" &&
            KbArticles.Readable("December 8, 2026-KB5137299 Cumulative Update for .NET Framework 3.5 and 4.8.1 | Microsoft Support", "KB5137299") == "Cumulative Update for .NET Framework 3.5 and 4.8.1 • December 8, 2026" &&
            KbArticles.Readable("KB5121794: Feature update to Windows 11, version 26H2 | Microsoft Support", "KB5121794") == "Feature update to Windows 11, version 26H2" &&
            KbArticles.Readable("June 9, 2026—KB5000001 (OS Build 26100.1)", "KB5000001") == "Windows cumulative update • June 9, 2026" &&
            KbArticles.Readable("Error - Office.com", "KB5143899") == "", "KB article names");
        Entry Patch(string kb) => new() { Group = "Windows", Name = kb, Current = kb, Maker = "Security Update" };
        Entry Kb(string title, string kb) => new() { Group = "Windows", Name = title, UpdateId = kb, Target = kb, State = "Update" };
        List<Entry> patches = [Patch("KB5000001"), Patch("KB5000002"), Patch("KB5000003"), Patch("KB5000004"), Kb("2026-12 Update (KB5000001) (26300.1)", "KB5000001"),
            Kb("2026-12 Cumulative Update for .NET Framework (KB5000001)", "KB5000001"), new() { Group = "Windows", Name = "Windows 11", Current = "10.0" }, new() { Group = "Applications", Name = "KB5000001", Current = "KB5000001" }];
        Task.Run(() => KbArticles.Describe(patches, Task.FromResult<Dictionary<string, string>>(new() { ["KB5000002"] = "2026-11 Update for Windows 11 (KB5000002)" }), default, (kb, _) => kb switch
        {
            "KB5000001" => Task.FromResult<KbArticles.Article?>(new(true, "KB5000001: Feature update")),
            "KB5000003" => Task.FromResult<KbArticles.Article?>(new(false, "")),
            _ => Task.FromException<KbArticles.Article?>(new System.Net.Http.HttpRequestException("offline"))
        })).GetAwaiter().GetResult();
        check(patches.Select(x => x.Name).SequenceEqual(["Feature update", "2026-11 Update for Windows 11", "Security Update (KB5000003)", "Security Update (KB5000004)", "Feature update",
            "2026-12 Cumulative Update for .NET Framework (KB5000001)", "Windows 11", "KB5000001"]), "Readable patch names");
        check(patches.Select(x => x.HasArticle).SequenceEqual([true, true, false, true, true, true, false, false]) && patches[0].Help == "https://support.microsoft.com/help/5000001" &&
            patches[4].Source.Contains("2026-12 Update (KB5000001)"), "KB links");
        // Neither a stuck request nor a stuck history call may hold up the scan.
        List<Entry> stuck = [.. Enumerable.Range(0, 30).Select(i => Patch("KB60000" + i.ToString("00")))];
        using (var stop = new CancellationTokenSource(300))
            check(Task.Run(() => KbArticles.Describe(stuck, new TaskCompletionSource<Dictionary<string, string>>().Task, stop.Token, (_, _) => new TaskCompletionSource<KbArticles.Article?>().Task)).Wait(5000) &&
                stuck.All(x => x.Name.StartsWith("Security Update (KB6") && x.HasArticle), "Stuck patch names");
        check(Task.Run(() => KbArticles.Within(new TaskCompletionSource<bool>().Task, true, TimeSpan.FromMilliseconds(50), default)).Result &&
            Task.Run(() => KbArticles.Within(new TaskCompletionSource<bool>().Task, true, TimeSpan.FromMinutes(1), new CancellationToken(true))).Result &&
            Task.Run(() => KbArticles.Within(Task.FromException<bool>(new Exception()), true, TimeSpan.FromMinutes(1), default)).Result, "Stuck Windows calls");
        KbArticles.Article? Page(System.Net.HttpStatusCode status, string host, Stream body)
        {
            using var client = new System.Net.Http.HttpClient(new PageHandler(status, host, body));
            using var stop = new CancellationTokenSource(5000);
            return Task.Run(() => KbArticles.Fetch(client, "KB5000001", stop.Token)).GetAwaiter().GetResult();
        }
        Stream Html(string text) => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        const string support = "support.microsoft.com";
        check(Page(System.Net.HttpStatusCode.OK, support, new StalledStream("<html><TITLE data-x=\"1\">KB5000001: Fix</TITLE>")) == new KbArticles.Article(true, "KB5000001: Fix") &&
            Page(System.Net.HttpStatusCode.NotFound, support, Html("")) == new KbArticles.Article(false, "") &&
            Page(System.Net.HttpStatusCode.NotFound, "proxy.example", Html("")) == null && Page(System.Net.HttpStatusCode.OK, support, Html("<title>MS16-062: Kernel drivers</title>")) == new KbArticles.Article(false, "") &&
            Page(System.Net.HttpStatusCode.OK, support, Html("<title>KB50000012: Other</title>")) == new KbArticles.Article(false, "") &&
            Page(System.Net.HttpStatusCode.OK, support, Html("<title>Windows Security app update | Microsoft Support</title><meta name=\"awa-kb_id\" content=\"5000001\" />")) is { Found: true } unnumbered &&
            KbArticles.Readable(unnumbered.Title, "KB5000001") == "Windows Security app update" &&
            Page(System.Net.HttpStatusCode.OK, support, Html("<title>MS16-062</title><meta name=\"awa-kb_id\" content=\"3158222\" />")) == new KbArticles.Article(false, "") &&
            Page(System.Net.HttpStatusCode.OK, "proxy.example", Html("<title>KB5000001</title>")) == null &&
            Page(System.Net.HttpStatusCode.OK, support, Html(string.Concat(Enumerable.Repeat("<title>", 20000)))) == null && Page(System.Net.HttpStatusCode.ServiceUnavailable, support, Html("")) == null, "KB pages");
        string Device(string name, string key, string version, string group = "Drivers") => new Entry { Group = group, Name = name, Key = key, Current = version }.Installed;
        check(Device("NVIDIA T1000", @"PCI\VEN_10DE&DEV_1FB0", "32.0.16.2101") == "621.01" && Device("NVIDIA A100", "GPU", "32.0.16.2101", "Hardware") == "621.01" &&
            Device("NVIDIA USB Type-C Port Policy Controller", @"PCI\VEN_10DE&DEV_1AD9", "1.52.831.832") == "1.52.831.832" &&
            Device("NVIDIA Platform Controllers and Framework", @"ACPI\NVDA0820", "32.0.15.6094") == "32.0.15.6094", "NVIDIA device types");
        SteamProgressState State(string phase) => new(phase, "", Attention: true);
        check(State("Not confirmed").Issue && State("Needs attention").Issue && !State("Paused").Issue && !State("Checking Steam").Issue, "Steam issues in Activity");
        File.WriteAllText(index, "{\"version\":1,\"entries\":2}\n" + entry.Replace("true", "false") + "\n{");
        var partial = GameStores.EpicV2Rows(root);
        check(partial.Any(x => x.State == "Incomplete") && partial.Any(x => x.Group == "Warning"), "EGLv2 partial library");
    }

    static Entry SteamService(int flags = 6, string target = "27226597")
    {
        var service = GameStores.SteamItem($$"""
            "appid" "4099820" "name" "Ubisoft Connect Services" "buildid" "27226597"
            "TargetBuildID" "{{target}}" "StateFlags" "{{flags}}" "AutoUpdateBehavior" "0"
            """)!;
        service.StoreDetected = true;
        return service;
    }

    void SampleLauncherVersions()
    {
        var xbox = items.Single(x => x.Name == "Microsoft.GamingApp");
        xbox.Key = LauncherVersions.XboxFamily;
        var ubisoft = items.Single(x => x.Name == "Ubisoft Connect");
        var patch = new Version("175.4.13459");
        ApplyLauncherReleases([
            (xbox, "2701.1001.48.0", LauncherVersions.Compare(true, "2701.1001.48.0", new Version("2701.1001.45.0"), null)),
            (ubisoft, "175.4.13459", LauncherVersions.Compare(false, "175.4.13459", patch, null))
        ]);
        items.Add(SteamService());
    }

    void OfflineTests()
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("Offline check failed • " + name);
        }
        static Entry? Steam(int flags, int policy = 0) => GameStores.SteamItem($$"""
            "AppState"
            {
                "appid" "42"
                "Nested" { "name" "Other" }
                "name" "Game \"Deluxe\""
                "StateFlags" "{{flags}}"
                "buildid" "123"
                "TargetBuildID" "456"
                "AutoUpdateBehavior" "{{policy}}"
            }
            """);
        var wide = new List<Entry>();
        Scanner.Merge(wide, "-\r\\\rName".PadRight(24) + "Id".PadRight(24) + "Version".PadRight(16) + "Available\r\n---\r\n" +
            "编辑器 🚀".PadRight(17) + "Wide.Editor".PadRight(24) + "1.0".PadRight(16) + "2.0\r\n" +
            "Cafe\u0301".PadRight(21) + "Test.App".PadRight(24) + "1.2".PadRight(16) + "1.3");
        Check(wide.Count == 2 && wide[0].Package == "Wide.Editor" && wide[1].Current == "1.2" && wide.All(x => x.Ready),
            "Unicode WinGet column alignment");
        Check(new Entry { Group = "Applications", Name = "EA app" } is { NeedsReview: true, Ink: "#A45209" } &&
            IsLauncherUpdate(new Entry { Group = "Applications", Name = "GOG Galaxy", Target = "2" }), "Other launcher review and offers");
        Check(Steam(1542) is { State: "Paused", LauncherUpdate: true, Latest: "Build 456", Ready: false }, "Steam paused");
        Check(Steam(6, 1) is { State: "Pending", Name: "Game \"Deluxe\"", Policy: "On launch" }, "Steam quoted fields");
        Check(Steam(4, 2) is { State: "No update flagged", Policy: "High priority" }, "Steam preferences");
        Check(Steam(2) is { State: "Installing", LauncherUpdate: false } && Steam(260)!.State == "Updating", "Install vs update");
        Check(Steam(132)!.State == "Needs repair" && Steam(36)!.NeedsReview && Steam(2052) == null && Steam(20) is { State: "Optional", NeedsReview: false }, "Steam flags");
        Check(Steam(12)!.State == "Queued" && !Steam(516)!.Ready, "Steam queue");

        var service = SteamService();
        Check(service.Latest == "Build 27226597" && service.Installed == service.Latest &&
            service.DisplayState == "Content update" && IsLauncherUpdate(service) && !IsGameUpdate(service) &&
            GameUpdates.SteamId(service) == 4099820, "Steam same-build launcher content update");
        Check(SteamService(target: "0").Latest == "Not reported" && SteamService(target: "").Latest == "Not reported" &&
            SteamConfirmation(service, service) == null && SteamConfirmation(service, SteamService(4)) != null,
            "Steam missing target and completed content update");

        const string store = """
            {"Product":{"DisplaySkuAvailabilities":[{"Sku":{"Properties":{"Packages":[
              {"PackageFamilyName":"Microsoft.GamingApp_8wekyb3d8bbwe","PlatformDependencies":[{"PlatformName":"Windows.Desktop"}],
               "Architectures":["x64"],"PackageFullName":"Microsoft.GamingApp_2701.1001.45.0_neutral_~_8wekyb3d8bbwe"}
            ]}}}]}}
            """;
        var listed = LauncherVersions.XboxPackage(store, "X64");
        Check(listed == new Version("2701.1001.45.0") && LauncherVersions.XboxPackage(store, "Arm64") == null &&
            LauncherVersions.XboxPackage(store.Replace("Windows.Desktop", "Windows.Xbox"), "X64") == null &&
            LauncherVersions.XboxPackage(store.Replace("Microsoft.GamingApp", "Microsoft.Other"), "X64") == null, "Xbox desktop identity");
        Check(LauncherVersions.Compare(true, "2701.1001.48.0", listed, null) is { Newer: false, Status: "Ahead of Store" } &&
            LauncherVersions.Compare(true, "2701.1001.45.0", listed, null).Status == "Checked" &&
            LauncherVersions.Compare(true, "2701.1001.4.0", listed, null).Newer &&
            !LauncherVersions.Compare(true, "", listed, null).Newer &&
            LauncherVersions.Compare(true, "1.0", null, null).Status == "Check failed", "Xbox release comparison");
        var patch = LauncherVersions.InstallerRelease(System.Text.Encoding.Unicode.GetBytes("ProductName\0\0Ubisoft Connect 175.4.13459 installer\0"));
        Check(patch == new Version("175.4.13459") && LauncherVersions.InstallerRelease([0, 0]) == null &&
            LauncherVersions.Compare(false, "175.0.13393", null, patch) is { Label: "Downloaded", Status: "Patch ready" } &&
            !LauncherVersions.Compare(false, "175.4.13459", null, patch).Newer, "Ubisoft staged and published client versions");
        var ubi = new Entry { Group = "Applications", Name = "Ubisoft Connect", Key = "Uplay" };
        void ApplyUbisoft(string installed) => ApplyLauncherReleases([(ubi, installed, LauncherVersions.Compare(false, installed, patch, patch))]);
        ApplyUbisoft("175.0.13393");
        Check(ubi.ClientUpdate && IsLauncherUpdate(ubi) && ubi.CanOpenStore && !ubi.Ready && ubi.DisplayState == "Patch ready", "Native launcher update");
        ubi.Package = "Ubisoft.Connect";
        ubi.Target = "175.4.0.13459";
        ApplyUbisoft("175.0.13393");
        Check(ubi.Ready && IsLauncherUpdate(ubi) && !ubi.CanOpenStore && ubi.Latest == "175.4.13459" &&
            ubi.Target == "175.4.0.13459", "WinGet installer and publisher versions");
        ApplyUbisoft("175.4.13459");
        Check(!ubi.HasUpdate && !IsLauncherUpdate(ubi) && ubi.DisplayState == "Client current", "Refresh clears stale installer after launcher self-update");
        var xbox = new Entry { Group = "Applications", Name = "Microsoft.GamingApp", Key = LauncherVersions.XboxFamily };
        void CheckXbox(string installed, string expected)
        {
            ApplyLauncherReleases([(xbox, installed, LauncherVersions.Compare(true, installed, listed, null))]);
            Check(xbox.DisplayState == expected, "Xbox status " + expected);
        }
        CheckXbox("2701.1001.45.0", "Client current");
        CheckXbox("2701.1001.48.0", "Ahead of Store");
        CheckXbox("2701.1001.44.0", "Update available");
        var otherClient = new Entry { Group = "Applications", Name = "GOG Galaxy", Current = "2.0", State = "Checked" };
        Check(otherClient.DisplayState == "Client current", "WinGet launcher label");
        otherClient.Target = "2.1";
        Check(otherClient.DisplayState == "Update available" && new Entry { Name = "Editor", Group = "Applications", State = "Checked" }.DisplayState == "Checked",
            "Launcher labels stay separate from ordinary apps");
        Check(new Entry { IsClient = true, State = "Check Epic" }.DisplayState == "Check in app" &&
            new Entry { IsClient = true, State = "Check failed" }.DisplayState == "Check failed" &&
            new Entry { IsClient = true, State = "Stale check" }.DisplayState == "Stale check", "Unconfirmed client checks");
        static string? Chrome(string releases)
        {
            using var json = JsonDocument.Parse("{\"releases\":[" + releases + "]}");
            return Scanner.ChromeRelease(json.RootElement);
        }
        const string early = """{"version":"160.0.8195.45","fraction":0},{"version":"160.0.8195.44","fraction":0.005},{"version":"158.0.8127.110"},""";
        Check(Chrome(early + """{"version":"159.0.8154.113","fraction":0.99},{"version":"159.0.8154.109","fraction":1}""") == "159.0.8154.113" &&
            Chrome("""{"version":"9.0.0.1","fraction":0.5},{"version":"10.0.0.1","fraction":0.5}""") == "10.0.0.1" &&
            Chrome("""{"version":"2.0.0.1","fraction":0.2},{"version":"1.0.0.1","fraction":0.4}""") == "1.0.0.1" &&
            Chrome("""{"version":"bad","fraction":1},{"fraction":1},{"version":"3.0.0.1","fraction":null},{"version":"2.0.0.1","fraction":1}""") == "2.0.0.1", "Chrome staged rollouts");
        try { Chrome("""{"version":"1.0.0.1","fraction":0}"""); throw new Exception("Inactive Chrome release accepted"); }
        catch (InvalidDataException) { }
        Note("Launcher version tests passed");

        const string game = """{"AppName":"sample","DisplayName":"Sample","AppVersionString":"1.0","InstallLocation":"C:\\Test"}""";
        const string asset = """[{"app_name":"sample","asset_infos":{"Windows":{"build_version":"1.0"}}}]""";
        const string incomplete = """{"AppName":"sample","DisplayName":"Sample","AppVersionString":"2.0","CompleteVersion":"1.0","bIsIncompleteInstall":true}""";
        var epic = GameStores.EpicItem(game)!;
        var other = GameStores.EpicItem(game.Replace("sample", "second"))!;
        Check(epic.State == "Check Epic" && GameStores.MatchEpic([epic, other], asset) == 1 &&
              epic.State == "Checked" && other.State == "No match", "Epic partial match");
        var different = GameStores.EpicItem(game)!;
        GameStores.MatchEpic([different], asset.Replace("1.0", "0.9"));
        Check(different.State == "Different build" && !different.HasUpdate && different.NeedsReview, "Unordered builds");
        var installingGame = GameStores.EpicItem(incomplete)!;
        GameStores.MatchEpic([installingGame], asset);
        Check(installingGame is { LauncherUpdate: true, Latest: "2.0", State: "Pending" }, "Epic pending preserved");
        var repair = GameStores.EpicItem(game.Replace("{", "{\"bNeedsValidation\":true,"))!;
        GameStores.MatchEpic([repair], asset);
        Check(repair.State == "Needs repair" && repair.Source.Contains("validation"), "Epic warning preserved");
        Check(GameStores.EpicItem(game.Replace("{", "{\"MainGameAppName\":\"parent\",")) == null &&
            GameStores.EpicItem(game.Replace("{", "{\"AppCategories\":[\"engine\"],")) == null, "Epic DLC and non-games");
        var now = new DateTime(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc);
        var epicNow = now.ToLocalTime(); // Epic log times are UTC and shown in local time.
        var direct = Steam(6)!;
        direct.StoreDetected = true;
        Check(GameUpdates.PlayUri(direct) == "steam://rungameid/42" && direct.GameButton == "Update", "Steam request");
        direct.Key = "Steam App 42/foo";
        Check(GameUpdates.PlayUri(direct) == null, "Steam invalid ID");
        foreach (var flags in new[] { 4, 260, 36, 132, 2 })
        {
            var blocked = Steam(flags)!;
            blocked.StoreDetected = true;
            Check(!GameUpdates.Eligible(blocked), "Block non-pending games");
        }
        var legacy = GameStores.EpicItem(incomplete.Replace("{", """{"CatalogNamespace":"shop","CatalogItemId":"sku","""))!;
        legacy.StoreDetected = true;
        Check(GameUpdates.PlayUri(legacy) == "com.epicgames.launcher://apps/shop%3Asku%3Asample?action=launch&silent=false", "Epic game URI");
        legacy.EpicProductId = "shop:sku:sample?other";
        Check(GameUpdates.PlayUri(legacy) == null, "Epic invalid ID");
        var before = Steam(6)!;
        Check(SteamConfirmation(before, Steam(6)) == null && SteamConfirmation(before, Steam(516)) == null &&
            SteamConfirmation(before, Steam(12)) == "Queued" && SteamConfirmation(before, Steam(260)) == "Updating", "Steam queue confirmation");
        var completed = Steam(4)!;
        Check(SteamConfirmation(before, completed) == null, "Wrong target build is not verified");
        completed.Current = before.PublisherVersion;
        Check(SteamConfirmation(before, completed)?.StartsWith("Updated") == true, "Steam target build confirmed");
        foreach (var build in new[] { "789", "100" })
        {
            completed.Current = build;
            Check(SteamProgressState.Describe(before, completed, null, null, TimeSpan.Zero) is { Done: true, Phase: "Updated" },
                "Steam newer or rolled-back build confirmed");
        }
        completed.Current = "0";
        Check(SteamConfirmation(before, completed) == null, "Missing build does not confirm an update");
        completed.Current = "789";
        var unknown = Steam(6)!;
        unknown.Current = "";
        Check(SteamConfirmation(unknown, completed) == null, "Unknown starting build needs the target");
        var rollback = Steam(6)!;
        rollback.PublisherVersion = "100";
        Check(SteamConfirmation(rollback, Steam(4)) == null, "Unchanged build does not confirm a rollback");
        completed.Key = "Steam App 999";
        Check(SteamConfirmation(before, completed) == null, "Other game cannot confirm download");
        var paused = Steam(516)!;
        Check(SteamProgressState.Describe(paused, paused, null, null, TimeSpan.FromSeconds(3)) is { Attention: false, Phase: "Resuming" } &&
            SteamProgressState.Describe(paused, paused, null, null, TimeSpan.FromSeconds(61)).Attention,
            "Steam resume waits for a refreshed manifest");
        var transfer = new SteamTransfer(42, 90, 100, 15, 50, NetworkRate: 102400, SecondsLeft: 5);
        SteamProgressState State(SteamTransfer sample, string? phase = null) =>
            SteamProgressState.Describe(before, Steam(260), sample, phase, TimeSpan.Zero);
        Check(State(transfer) is { Phase: "Downloading", Fraction: 0.9, Done: false } &&
            State(transfer).Detail.Contains("5 s") && State(transfer).Detail.Contains("/s"), "Live download speed and ETA");
        Check(State(transfer with { Received = 100 }) is { Phase: "Installing", Fraction: 0.3, Done: false }, "Downloaded is not installed");
        Check(State(transfer with { AppId = 43 }).Fraction == null && State(transfer with { Paused = true }).Attention, "Foreign and paused transfer");
        Check(State(transfer, "Verifying").Phase == "Verifying" && State(transfer, "Error").Attention, "Steam log phases");
        var daily = new SteamOptions(true, 12);
        Check(!new SteamOptions().Due(now) && daily.Due(now) && !daily.Due(now.AddHours(1)) &&
            !(daily with { LastRun = DateOnly.FromDateTime(now) }).Due(now), "Daily opt-in and rollover");
        foreach (var pair in new[] { (6, 0, true), (6, 2, true), (6, 1, false), (516, 0, false), (260, 2, false), (12, 0, false) })
        {
            var candidate = Steam(pair.Item1, pair.Item2)!;
            candidate.StoreDetected = true;
            Check(ScheduledGame(candidate) == pair.Item3, "Daily policy filter");
        }
        Check(GameUpdates.SteamId(direct) == null && GameUpdates.SteamId(legacy) == null, "Reject invalid or foreign IDs");
        const string context = """[{"type":"page","title":"SharedJSContext","url":"https://steamloopback.host/index.html","id":"ABC-123"}]""";
        Check(SteamQueue.Target(context) == "ABC-123" && SteamQueue.Target(context.Replace("host/", "host.invalid/")) == null &&
            SteamQueue.Target(context.Replace("ABC-123", "../unsafe")) == null &&
            SteamQueue.Target(context[..^1] + "," + context[1..]) == null, "Require a unique Steam UI context");
        Check(SteamQueue.Response("""{"id":2,"result":{"result":{"value":true}}}"""u8.ToArray(), 2) == true &&
            SteamQueue.Response("""{"id":1,"result":{}}"""u8.ToArray(), 2) == null &&
            SteamQueue.Response("""{"id":2,"result":{"exceptionDetails":{}}}"""u8.ToArray(), 2) == false, "Steam reply validation");
        var table = new byte[28];
        table[0] = 1; table[8] = 127; table[11] = 1; table[12] = 31; table[13] = 144; table[24] = 123;
        var listener = SteamSession.Listeners(table, false).Single();
        Check(listener.Address.Equals(System.Net.IPAddress.Loopback) && listener.Pid == 123, "Local Steam listener");
        table[13] = 145;
        Check(!SteamSession.Listeners(table, false).Any(), "Reject unrelated port");
        var bytes = GameStores.SteamItem(""" "appid" "42" "name" "Example" "StateFlags" "260" "BytesDownloaded" "50" "BytesToDownload" "100" """);
        Check(bytes!.DownloadProgress.Contains("50"), "Steam byte progress");
        Check(LauncherVersions.NameFor("Uplay") == LauncherVersions.NameFor("Ubisoft Connect") && LauncherVersions.NameFor("Origin") == "Origin" &&
            LauncherVersions.NameFor("Original Game") == null && LauncherVersions.NameFor("Ubisoft Adventure") == null, "Exact launcher matching");
        var steamClient = new Entry { Current = "123", Group = "Games", IsClient = true };
        GameStores.CompareSteamClient(steamClient, "123", now);
        Check(steamClient.State == "Checked" && steamClient.DisplayState == "Client current" && steamClient.LastCheck == now && !steamClient.LauncherUpdate, "Steam stable check");
        GameStores.CompareSteamClient(steamClient, "124", now);
        Check(steamClient.LauncherUpdate && steamClient.DisplayState == "Update available" && steamClient.Latest == "124" && !steamClient.Ready, "Steam newer client");
        const string response = "[2026.10.05-11.00.00:000][  1]LogSelfUpdateService: Launcher build response EpicGamesLauncher:EpicGamesLauncher:EpicGamesLauncher:20.1.2-567+++UE5";
        var client = new Entry { Current = "20.1.2.0", IsClient = true };
        GameStores.EpicClientStatus(client, response + "\nLauncher is up-to-date with the latest available version.", epicNow);
        Check(client.State == "Checked" && client.DisplayState == "Client current", "Epic equivalent versions");
        const string current = response + "\n[2026.10.05-11.00.00:132][732]LogSelfUpdateService: Launcher is up-to-date with the latest available version.";
        const string offered = "\n[2026.10.05-11.00.00:864][768]LogEGLv2Upgrade: Rollout: re-checked after a config change, upgrade offered (was withdrawn, state Idle, inCohort=1 fraction=1.0000).";
        const string prompt = "\n[2026.10.05-11.00.08:107][966]LogEGLv2UpgradePrompt: Showing the EGLv2 upgrade prompt.";
        const string declined = "\n[2026.10.05-11.10.00:391][494]LogEGLv2Upgrade: DeclineUpgrade: declined from Modal.";
        const string withdrawn = "\n[2026.10.05-11.15.00:998][723]LogEGLv2Upgrade: Rollout: re-checked after a config change, upgrade withdrawn (was offered, state Idle, inCohort=0 fraction=0.0000).";
        GameStores.EpicClientStatus(client, current + offered + prompt + declined, epicNow);
        Check(client is { LauncherUpdate: true, State: "Upgrade offered", DisplayState: "Update available", Latest: "EGLv2", Ready: false } &&
            client.Source.Contains("dismissed"), "Epic migration survives dismissal and current patch");
        GameStores.EpicClientStatus(client, offered + "\n" + current, epicNow);
        Check(client.EpicUpgradeOffered, "Epic current patch does not supersede a rollout");
        GameStores.EpicClientStatus(client, current + offered + withdrawn, epicNow);
        Check(!client.EpicUpgradeOffered && !client.LauncherUpdate && client.State == "Checked", "Epic withdrawal");
        GameStores.EpicClientStatus(client, prompt, epicNow);
        Check(client.LauncherUpdate, "Epic standalone prompt");
        GameStores.EpicClientStatus(client, current + offered, epicNow.AddDays(2));
        Check(!client.LauncherUpdate && client.State == "Stale check", "Epic expired upgrade");
        GameStores.EpicClientStatus(client, "LogInit: Build: 19.1.2-123\n" + current + offered, epicNow);
        Check(!client.LauncherUpdate && client.State == "Check Epic", "Offer from replaced launcher");
        GameStores.EpicClientStatus(client, response, epicNow.AddDays(2));
        Check(client.State == "Stale check", "Epic stale check");
        var dir = Directory.CreateTempSubdirectory("ComputerUpdater-tests-");
        try
        {
            string FileIn(string name) => Path.Combine(dir.FullName, name);
            File.WriteAllText(FileIn("beta"), "  ");
            Check(!GameStores.BetaSelected(FileIn("beta")), "Empty beta");
            File.WriteAllText(FileIn("beta"), "publicbeta");
            Check(GameStores.BetaSelected(FileIn("beta")), "Beta client");
            File.WriteAllText(FileIn("client.log"), "LogInit: Build: 20.1.2-123\n" + new string('.', 2_100_000) + "\n" + response);
            GameStores.EpicClientStatus(client, GameStores.ClientLog(FileIn("client.log")), epicNow);
            Check(client.LauncherUpdate && client.Source.Contains("123 → 567"), "Long log changelist");
            File.WriteAllText(FileIn("client.log"), current + offered + "\n" + new string('.', 2_100_000) + declined);
            GameStores.EpicClientStatus(client, GameStores.ClientLog(FileIn("client.log")), epicNow);
            Check(client.EpicUpgradeOffered, "Long log upgrade offer");
            Directory.CreateDirectory(FileIn("Pending"));
            File.WriteAllText(FileIn("game.item"), game);
            File.WriteAllText(FileIn("copy.item"), game);
            File.WriteAllText(FileIn("Pending/other.item"), game.Replace("1.0", "2.0"));
            File.WriteAllText(FileIn("bad.item"), "{");
            var rows = GameStores.EpicLibraryRows(dir.FullName);
            Check(rows.Count == 2 && rows.Single(x => x.Group == "Games").Latest == "2.0" && rows.Any(x => x.Group == "Warning"), "Staged manifest dedup and malformed row");
            TestEpicV2(dir.FullName, Check);
            var connection = new LegendaryConnection(FileIn("beta"), LegendaryConnection.Digest(FileIn("beta")));
            File.WriteAllText(FileIn("beta"), "changed");
            bool blocked = false;
            try { connection.VerifiedPath(); } catch (IOException) { blocked = true; }
            Check(blocked, "Changed binary");
        }
        finally { dir.Delete(true); }
        Check(GameStores.LegendaryFailure(new TimeoutException()).Contains("timed out") &&
            !GameStores.LegendaryFailure(new JsonException("private details")).Contains("private details"), "Safe errors");

        static string Line(string name, string id, string version, string available) =>
            name.PadRight(32) + id.PadRight(35) + version.PadRight(14) + available;
        var catalog = new List<Entry> { new() { Group = "Applications", Name = "Very long application", Current = "1.0" } };
        Scanner.Merge(catalog, string.Join('\n', Line("Name", "Id", "Version", "Available"), new string('-', 95),
            Line("Very long…", "Vendor.App", "1.0", "2.0"), Line("Steam", "Valve.Steam", "1", "2"),
            Line("Epic Games Launcher", "EpicGames.EpicGamesLauncher", "1", "2"), Line("Other", "Vendor.Other", "1", "2…")));
        Check(catalog.Count == 4 && catalog.Single(x => x.Ready).Name == "Very long application" &&
            catalog.Count(x => x.LauncherInstaller && !x.Ready) == 2 && catalog.Last().NeedsReview, "Package eligibility");
        var inventory = new List<Entry> { new() { Group = "Applications", Key = "Steam App 42" }, new() { Group = "Applications", Name = "Sample", InstallDir = @"C:\Test" } };
        MergeGames(inventory, [Steam(6)!, epic]);
        Check(inventory.Count == 2, "Registry duplicates");

        group = 0; tab = 0; items = []; problems.Clear();
        var pendingLauncher = new Entry { Group = "Games", Store = "Steam", IsClient = true, LauncherUpdate = true, Name = "Steam Client" };
        ReplaceGames([pendingLauncher]);
        Check(Equals(Action.Content, "View launcher updates"), "Launcher-only shortcut label");
        ActionClick(Action, new RoutedEventArgs());
        Check(group == 0 && tab == LauncherTab && visible.SequenceEqual([pendingLauncher]), "Launcher-only shortcut destination");
        tab = 0;
        ReplaceGames([Steam(6)!]);
        Check(Action.Content.ToString() == "View game updates", "Pending games without automatic updates");
        ActionClick(Action, new RoutedEventArgs());
        Check(GamesView && visible.Count == 1, "Games shortcut");
        gameTime = DateTime.MinValue;
        ReplaceGames([new Entry { Group = "Warning", Store = "Epic", Current = "offline" }]);
        Check(GameProblemCount == 1 && gameTime.Year > 2000 && Stamp.Text.Contains("issue") && GameHint.Text.Contains("Incomplete"), "Refresh failure");
        ReplaceGames(Samples().Where(x => x.Group == "Games").ToList());
        Check(GameProblemCount == 0 && !Stamp.Text.Contains("issue"), "Refresh recovery");
        ((Button)Stores.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(visible.Count > 0 && visible.All(x => x.Store == "Steam"), "Store filter");
        storeFilter = ""; group = 1; tab = 0; items = Samples(); ShowSummary();
        Check(Action.Content.ToString() == "Update Applications (5)", "Scoped updates");
        group = 0; ShowSummary();
        Note("Offline parser, eligibility and refresh tests passed");
    }
}

sealed class PageHandler(System.Net.HttpStatusCode status, string host, Stream body) : System.Net.Http.HttpMessageHandler
{
    protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken token) => Task.FromResult(
        new System.Net.Http.HttpResponseMessage(status) { Content = new System.Net.Http.StreamContent(body), RequestMessage = new(System.Net.Http.HttpMethod.Get, $"https://{host}/") });
}

// Sends the text, then nothing until the reader gives up.
sealed class StalledStream(string text) : MemoryStream(System.Text.Encoding.UTF8.GetBytes(text))
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (Position == Length) await Task.Delay(Timeout.Infinite, token);
        return Read(buffer.Span);
    }
}
