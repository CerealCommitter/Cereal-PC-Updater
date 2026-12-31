using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ComputerUpdater;

internal sealed record SteamOptions(bool Enabled = false, int? DailyHour = null, DateOnly? LastRun = null)
{
    static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ComputerUpdater", "steam.json");

    internal bool Due(DateTime now) => Enabled && DailyHour == now.Hour && LastRun != DateOnly.FromDateTime(now);
    internal static SteamOptions Load() => File.Exists(FilePath) ?
        JsonSerializer.Deserialize<SteamOptions>(File.ReadAllText(FilePath)) ?? new() : new();
    internal void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string temp = FilePath + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, FilePath, true);
        }
        finally
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

public partial class MainWindow
{
    SteamOptions steamOptions = new();
    readonly DispatcherTimer steamTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    bool steamTick;
    string steamStatus = "Advanced Steam enabled";
    Entry? SteamClient => items.FirstOrDefault(x => x.IsClient && x.Store == GameStores.Steam);
    bool OtherDialogOpen => OwnedWindows.Cast<Window>().Any(w => w.Tag is not InstallProgressView && !steamWindows.ContainsValue(w));
    List<Entry> SteamCandidates() => items.Where(x => IsGameUpdate(x) && !steamWindows.ContainsKey(x.Key) && GameUpdates.SteamId(x) != null).OrderBy(x => x.Name).ToList();

    void InitializeSteam()
    {
        try { steamOptions = SteamOptions.Load(); }
        catch { Note("Couldn’t load Steam preferences. Advanced updates are off.", true); }
        if (steamOptions is { Enabled: true, DailyHour: int h }) steamStatus = $"Steam scheduled for {h:00}:00";
        steamTimer.Tick += SteamTick;
        steamTimer.Start();
    }

    async void SteamSettings()
    {
        if (busy) return;
        var panel = new StackPanel();
        var enabled = new CheckBox
        {
            Content = "Enable advanced Steam updates",
            IsChecked = steamOptions.Enabled,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 10)
        };
        panel.Children.Add(enabled);
        panel.Children.Add(PanelText("Queue downloads without launching games. This unofficial integration may stop working after a Steam update."));
        var warning = PanelText("Starting Steam here opens a local developer port. Other programs on this PC could control your signed-in Steam session until you fully exit Steam. Disabling this setting alone leaves the port open.");
        warning.Foreground = ColorOf("#A45209");
        panel.Children.Add(warning);
        var daily = new CheckBox { Content = "Automatically queue pending updates daily", IsChecked = steamOptions.DailyHour != null };
        var hour = new ComboBox
        {
            ItemsSource = Enumerable.Range(0, 24).Select(h => $"{h:00}:00").ToArray(),
            SelectedIndex = steamOptions.DailyHour ?? 3,
            Width = 96,
            Padding = new Thickness(6, 4, 6, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 8)
        };
        panel.Children.Add(daily);
        panel.Children.Add(hour);
        panel.Children.Add(PanelText("Runs once during the selected local hour while this updater is open. May start Steam in the background. Skips paused games and titles set to update on launch."));
        panel.Children.Add(PanelText("When you click Update, you can approve a Steam restart if needed. To connect here instead, exit standard Steam first. Sign in through Steam."));
        var connect = new CheckBox { Content = "Start or connect to Steam when I save", Margin = new Thickness(0, 2, 0, 8) };
        panel.Children.Add(connect);
        void Sync()
        {
            daily.IsEnabled = connect.IsEnabled = enabled.IsChecked == true;
            hour.IsEnabled = daily.IsEnabled && daily.IsChecked == true;
        }
        enabled.Click += (_, _) => Sync();
        daily.Click += (_, _) => Sync();
        Sync();
        if (!Dialog("Advanced Steam Integration", panel, "Save settings") || capture) return;
        var next = new SteamOptions(enabled.IsChecked == true, hour.IsEnabled ? hour.SelectedIndex : null, steamOptions.LastRun);
        try { next.Save(); }
        catch (Exception ex) { Dialog("Couldn’t save Steam settings", PanelText(ex.Message)); return; }
        steamOptions = next;
        steamStatus = next.DailyHour is int h ? $"Steam scheduled for {h:00}:00" : "Advanced Steam enabled";
        ShowSummary();
        if (next.Enabled && connect.IsChecked == true) await SendSteam([], false);
    }

    async void ChooseSteamUpdates(List<Entry> candidates)
    {
        if (busy || candidates.Count == 0 || SteamClient is not { StoreDetected: true } client) return;
        bool enable = !steamOptions.Enabled;
        bool restart = false;
        string? unavailable = null;
        try { restart = !capture && SteamSession.Owner(client.Icon) == 0 && SteamSession.Running(); }
        catch (Exception ex) { unavailable = ex.Message; }
        var panel = new StackPanel();
        bool single = candidates.Count == 1;
        if (single)
        {
            var game = candidates[0];
            panel.Children.Add(PanelText($"{game.Name}\n{game.Installed} → {game.Latest}   ·   {game.Key}"));
        }
        if (unavailable != null)
            panel.Children.Add(PanelText("Direct downloads unavailable. " + unavailable + "\nUse Steam Downloads to update manually."));
        else if (enable)
        {
            panel.Children.Add(PanelText("Direct downloads require Advanced Steam Integration. Confirming enables it for future requests. Daily updates stay off. Manage this under Advanced on the Steam card."));
        }
        if (restart)
            panel.Children.Add(PanelText("Steam is open in standard mode. To queue the selected update, Cereal PC Updater will ask Steam to exit, then reopen it in advanced mode. Save your work in Steam first."));
        var warning = PanelText("Games won’t launch. Advanced mode opens a developer port that lets other local software control your signed-in Steam session until you fully exit Steam.");
        warning.Foreground = ColorOf("#A45209");
        if (unavailable == null) panel.Children.Add(warning);
        var choices = candidates.Select(game => (game, box: new CheckBox
        {
            Content = $"{game.Name}   ·   {game.State}",
            IsChecked = true,
            Margin = new Thickness(0, 5, 0, 6)
        })).ToList();
        if (unavailable == null && choices.Count > 1)
        {
            var all = new CheckBox { Content = "Select all Steam updates", IsChecked = true, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
            all.Click += (_, _) => choices.ForEach(x => x.box.IsChecked = all.IsChecked == true);
            foreach (var choice in choices) choice.box.Click += (_, _) => all.IsChecked = choices.All(x => x.box.IsChecked == true);
            panel.Children.Add(all);
        }
        if (!single && unavailable == null) foreach (var choice in choices) panel.Children.Add(choice.box);
        string? manual = null;
        {
            var links = new WrapPanel();
            void Manual(string name, string uri)
            {
                var button = Btn(name, () => { manual = uri; Window.GetWindow(panel).DialogResult = true; });
                button.Margin = new Thickness(0, 4, 6, 0);
                button.Padding = new Thickness(10, 6, 10, 6);
                links.Children.Add(button);
            }
            Manual("Open Downloads manually", GameStores.SteamDownloads);
            if (single && GameUpdates.PlayUri(candidates[0]) is { } play) Manual("Update and play", play);
            panel.Children.Add(links);
        }
        var action = restart ? "Restart Steam and queue" : enable ? "Enable and queue" : single ? "Queue update" : "Queue selected";
        if (!Dialog(single ? "Queue Steam update" : "Queue Steam updates", panel, unavailable == null ? action : null) || capture) return;
        if (manual != null) { Open(manual); return; }
        if (unavailable != null) return;
        var selected = choices.Where(x => x.box.IsChecked == true).Select(x => x.game).ToList();
        if (selected.Count == 0) return;
        if (enable)
        {
            var next = new SteamOptions(true);
            try { next.Save(); }
            catch (Exception ex) { Dialog("Couldn’t save Steam settings", PanelText(ex.Message)); return; }
            steamOptions = next;
        }
        await SendSteam(selected, false, restart);
    }

    internal static bool ScheduledGame(Entry game) =>
        IsGameUpdate(game) && GameUpdates.SteamId(game) != null && game.State == "Pending" && game.Policy is "Steam default" or "High priority";

    async Task SendSteam(List<Entry> selected, bool scheduled, bool restart = false)
    {
        if (capture || busy || !steamOptions.Enabled || SteamClient is not { StoreDetected: true } client) return;
        Status("Connecting to Steam", "Checking the local download interface…", "Connecting…", true);
        var results = new List<string>();
        var sent = new List<Entry>();
        int confirmed = 0;
        bool connected = false, failed = false;
        using var queue = new SteamQueue();
        var phases = PhaseLog(client, selected);
        using var wait = BeginLauncherWait();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(wait.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(100 + Math.Min(300, selected.Count * 3)));
            var token = timeout.Token;
            if (restart && !scheduled)
            {
                Description.Text = "Waiting for Steam to exit safely…";
                await Task.Run(() => SteamSession.ExitStandardSession(client.Icon, token), token);
                Description.Text = "Starting Steam and waiting for its library…";
            }
            await Task.Run(() => queue.Connect(client.Icon, token), token);
            connected = true;
            steamRunning = true;
            foreach (var game in selected)
            {
                token.ThrowIfCancellationRequested();
                if (SteamSession.Playing()) { results.Add("Paused requests because a Steam game is running."); break; }
                var fresh = ReadFreshGame(game);
                if (fresh == null || GameUpdates.SteamId(fresh) is not uint id || (scheduled && !ScheduledGame(fresh)))
                {
                    results.Add($"{game.Name} • skipped after rechecking its manifest");
                    continue;
                }
                Description.Text = game.Name;
                game.ApplySteamRecord(fresh); // Confirm against the build installed now, not at the last scan.
                bool accepted = await queue.Queue(id, token);
                if (accepted) sent.Add(game);
                else { failed = true; results.Add($"{game.Name} • Steam declined the request"); }
            }
        }
        catch (OperationCanceledException)
        {
            failed |= !wait.IsCancellationRequested;
            results.Add(wait.IsCancellationRequested
                ? "Stopped sending requests. Check Steam Downloads for any already sent."
                : "Steam timed out. Check Downloads before retrying.");
        }
        catch (IOException ex) { failed = true; results.Add(ex.Message); }
        catch (Exception) { failed = true; results.Add("Steam’s local connection is unavailable. Check Steam and retry."); }
        if (gameActions.IsCancellationRequested) return;
        if (sent.Count > 0 && !scheduled)
        {
            EndLauncherWait();
            steamStatus = $"Tracking {sent.Count} Steam update{(sent.Count == 1 ? "" : "s")}";
            Note(steamStatus + (results.Count == 0 ? "" : "\n" + string.Join("\n", results)), failed);
            ShowSummary();
            await TrackSteam(sent, results, phases, queue);
            return;
        }
        if (sent.Count > 0)
        {
            Description.Text = "Checking the selected games in Steam’s queue…";
            try { confirmed = await ConfirmSteamDownloads(sent, results, wait.Token); }
            catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
        }
        EndLauncherWait();
        if (gameActions.IsCancellationRequested) return;
        if (wait.IsCancellationRequested)
        {
            steamStatus = "Stopped waiting. Check Steam Downloads before retrying.";
            Note(steamStatus);
            ShowSummary();
            return;
        }
        steamStatus = !connected ? "Steam connection unavailable · See Activity" :
            selected.Count == 0 ? "Steam connected" : $"{confirmed} of {selected.Count} Steam requests confirmed";
        Note(steamStatus + "\n" + string.Join("\n", results), failed || confirmed < sent.Count);
        ShowSummary();
        if (scheduled) return;
        var panel = new StackPanel();
        panel.Children.Add(PanelText(string.Join("\n", results)));
        if (connected) panel.Children.Add(PanelText("Steam controls download order and completion. Progress updates as Steam writes to disk. Exit Steam fully to close the developer port."));
        if (selected.Count > 0)
        {
            var downloads = Btn("Steam downloads", () => Open(GameStores.SteamDownloads));
            downloads.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(downloads);
        }
        if (Dialog(connected ? steamStatus : "Steam connection unavailable", panel, connected ? null : "Retry") && !busy)
        {
            if (selected.Count > 0) ChooseSteamUpdates(selected);
            else await SendSteam([], false);
        }
    }

    internal static string? SteamConfirmation(Entry game, Entry? fresh)
    {
        if (fresh == null || fresh.Key != game.Key || fresh.Name != game.Name) return null;
        if (fresh.State == "Updating") return "Updating";
        if (fresh.State == "Queued") return game.State == "Queued" ? "Still queued" : "Queued";
        // Steam may install a different build than first planned, such as a newer release or a rollback.
        // An unchanged build that misses the target is still unconfirmed.
        if (fresh.State == "No update flagged" && GameStores.Numeric(fresh.Current) &&
            (game.PublisherVersion == "" || fresh.Current == game.PublisherVersion || GameStores.Numeric(game.Current) && fresh.Current != game.Current))
            return $"Updated • {fresh.Installed}";
        return null;
    }

    async Task<int> ConfirmSteamDownloads(List<Entry> sent, List<string> results, CancellationToken token)
    {
        // The client can acknowledge a call without scheduling the download. Verify independently.
        var waiting = sent.ToList();
        for (int pass = 0; pass < 12 && waiting.Count > 0; pass++)
        {
            await Task.Delay(500, token);
            var observations = await Task.Run(() => waiting.Select(game => (game, fresh: ReadFreshGame(game))).ToList(), token);
            foreach (var (game, fresh) in observations)
            {
                if (SteamConfirmation(game, fresh) is not string state) continue;
                int index = items.IndexOf(game);
                if (index >= 0) items[index].ApplySteamRecord(fresh!);
                results.Add($"{game.Name} • {state}");
                waiting.Remove(game);
            }
        }
        foreach (var game in waiting)
            results.Add($"{game.Name} • request sent, but Steam hasn’t confirmed a queue change. Check Downloads before retrying.");
        return sent.Count - waiting.Count;
    }

    static Entry? ReadFreshGame(Entry game)
    {
        try
        {
            var row = GameStores.ReadSteamFile(game.SteamManifest);
            if (row == null || row.Key != game.Key || row.Name != game.Name) return null;
            row.StoreDetected = game.StoreDetected;
            return row;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    async void SteamTick(object? sender, EventArgs args)
    {
        if (capture || busy || steamTick || !steamOptions.Enabled || OtherDialogOpen || SteamClient?.StoreDetected != true) return;
        steamTick = true;
        try
        {
            var now = DateTime.Now;
            bool due = steamOptions.Due(now);
            if (!due && !GamesView) return;
            var source = items;
            var watching = source.Where(x => x.SteamManifest != "" && !steamWindows.ContainsKey(x.Key) && (due || x.LauncherUpdate)).ToArray();
            var fresh = await Task.Run(() => watching.Select(x => (old: x, row: ReadFreshGame(x))).ToArray());
            if (gameActions.IsCancellationRequested || source != items || busy || OtherDialogOpen || !steamOptions.Enabled) return;
            bool changed = false;
            foreach (var (old, row) in fresh)
            {
                if (row != null && items.Contains(old)) changed |= old.ApplySteamRecord(row);
            }
            if (changed) ShowSummary(steamOnly: true);
            if (!due || !steamOptions.Due(now) || SteamSession.Playing()) return;
            steamOptions = steamOptions with { LastRun = DateOnly.FromDateTime(now) };
            steamOptions.Save();
            var selected = fresh.Where(x => x.row != null && ScheduledGame(x.row)).Select(x => x.old).ToList();
            if (selected.Count > 0) await SendSteam(selected, true);
            else Note("Scheduled Steam check • no eligible pending games.");
        }
        catch (Exception ex) { Note("Steam refresh • " + ex.Message, true); }
        finally { steamTick = false; }
    }
}
