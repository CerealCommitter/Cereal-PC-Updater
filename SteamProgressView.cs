using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ComputerUpdater;

public partial class MainWindow
{
    readonly Dictionary<string, Window> steamWindows = new();

    sealed class UpdateProgressRow
    {
        readonly Border card;
        readonly TextBlock stage = new() { FontWeight = FontWeights.SemiBold, FontSize = 13 };
        readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = ColorOf("#52637D") };
        readonly ProgressBar meter = new()
        {
            Maximum = 1,
            Height = 7,
            Margin = new Thickness(0, 10, 0, 8),
            Background = ColorOf("#E8EAF7"),
            BorderThickness = new Thickness(0)
        };
        internal bool Attention { get; private set; }
        internal string Issue { get; private set; } = "";
        // A known failure stays one while its manifest can't be read for a moment.
        internal bool Active => !Done && !Attention && Issue == "";
        // A failure after a pause is news, even though the row already asked for attention.
        internal bool News(SteamProgressState state) => state.Issue ? state.Phase != Issue : state.Attention && !Attention;
        internal bool Done { get; private set; }

        internal UpdateProgressRow(Panel container, string title)
        {
            var header = new DockPanel();
            DockPanel.SetDock(stage, Dock.Right);
            header.Children.Add(stage);
            header.Children.Add(new TextBlock
            {
                Text = title,
                ToolTip = title,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 10, 0)
            });
            var stack = new StackPanel();
            stack.Children.Add(header);
            stack.Children.Add(meter);
            stack.Children.Add(detail);
            card = new Border
            {
                Background = ColorOf("#F7F8FE"),
                BorderBrush = ColorOf("#E2E6F4"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(15, 13, 15, 13),
                Margin = new Thickness(0, 0, 0, 10),
                Child = stack
            };
            container.Children.Add(card);
        }

        internal void Reveal() => card.BringIntoView();

        internal void Display(string phase, string message, double? fraction = null, bool done = false, bool attention = false, bool issue = false)
        {
            Done = done;
            // A manifest that can't be read for a moment doesn't make the same failure news again.
            if (issue || phase != "Checking Steam") Issue = issue ? phase : "";
            Attention = attention;
            var color = done ? "#087467" : attention ? "#A45209" : "#5346E6";
            stage.Foreground = meter.Foreground = ColorOf(color);
            stage.Text = phase + (fraction is double ratio && !done ? $"  {InstallProgress.Reading.Percentage(ratio)}%" : "");
            detail.Text = message;
            meter.IsIndeterminate = fraction == null && !attention && phase is not ("Queued" or "Awaiting verification" or "Skipped");
            meter.Value = fraction ?? 0;
        }
    }

    static SteamPhaseLog PhaseLog(Entry client, IEnumerable<Entry> games) =>
        new(Path.Combine(Path.GetDirectoryName(client.Icon)!, "logs", "content_log.txt"), games.Select(SteamAppId).ToArray());

    // GameUpdates.SteamId deliberately excludes in-progress games from queue requests.
    static uint SteamAppId(Entry game) => game.Key.StartsWith("Steam App ", StringComparison.Ordinal) &&
        uint.TryParse(game.Key[10..], out uint id) ? id : 0;

    void ReopenSteam(object sender, RoutedEventArgs e)
    {
        foreach (var window in steamWindows.Values.Distinct().ToList())
        {
            if (!window.IsVisible) window.Show();
            window.WindowState = WindowState.Normal;
            window.Activate();
        }
    }

    async void ViewSteamProgress(Entry game)
    {
        if (steamWindows.TryGetValue(game.Key, out var existing))
        {
            if (!existing.IsVisible) existing.Show();
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        if (busy || capture || SteamClient is not { } client || SteamAppId(game) == 0) return;
        using var queue = new SteamQueue();
        await TrackSteam([game], [], PhaseLog(client, [game]), steamOptions.Enabled ? queue : null, client.Icon);
    }

    // The progress window has its own polling lifetime. Closing it never cancels a Steam download.
    async Task TrackSteam(List<Entry> games, List<string> issues, SteamPhaseLog phases, SteamQueue? queue, string? attachTo = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(gameActions.Token);
        var token = lifetime.Token;
        var clock = Stopwatch.StartNew();
        var win = new Window
        {
            Owner = this,
            Title = "Steam updates",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Clamp(ActualHeight - 30, 260, 650),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanMinimize,
            Background = Brushes.White,
            FontFamily = FontFamily,
            Foreground = ColorOf("#19233B"),
            FontSize = 14,
            Resources = Resources
        };
        var title = new TextBlock { Text = "Steam updates", FontSize = 22, FontWeight = FontWeights.SemiBold };
        var status = PanelText("Checking downloads…");
        status.Margin = new Thickness(0, 4, 0, 14);
        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        bool mayHide = true;
        var close = Btn("Run in background", () =>
        {
            if (mayHide) win.Hide();
            else win.Close();
        }, true);
        DockPanel.SetDock(close, Dock.Right);
        footer.Children.Add(close);
        var downloads = Btn("Steam downloads", () => { if (!capture) Open(GameStores.SteamDownloads); });
        downloads.HorizontalAlignment = HorizontalAlignment.Left;
        footer.Children.Add(downloads);
        var body = new StackPanel();
        // Preserve the starting build and pause state while inventory rows update in place. The target follows Steam.
        var requested = games.ToDictionary(x => x, x => new Entry
        {
            Name = x.Name,
            Key = x.Key,
            Store = x.Store,
            Current = x.Current,
            State = x.State,
            PublisherVersion = x.PublisherVersion,
            LauncherUpdate = x.LauncherUpdate
        });
        var rows = games.ToDictionary(x => x, x => new UpdateProgressRow(body, x.Name));
        foreach (var row in rows.Values) row.Display("Checking", "Reading Steam’s queue…");
        foreach (var issue in issues) body.Children.Add(PanelText(issue));
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        win.Content = new Grid { Background = Brushes.White, Children = { TopToBottom(24, scroll, title, status, scroll, footer) } };
        foreach (var game in games) steamWindows[game.Key] = win;
        SteamTracking.Visibility = Visibility.Visible;
        win.Closing += (_, e) =>
        {
            if (!mayHide || token.IsCancellationRequested) return;
            e.Cancel = true;
            win.Hide();
        };
        void Notify()
        {
            if (token.IsCancellationRequested) return;
            if (!win.IsVisible) win.Show();
            if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
            if (!capture) InstallerWindows.Flash(new System.Windows.Interop.WindowInteropHelper(win).Handle);
        }
        win.Closed += (_, _) =>
        {
            lifetime.Cancel();
            foreach (var game in games)
                if (steamWindows.GetValueOrDefault(game.Key) == win) steamWindows.Remove(game.Key);
            if (steamWindows.Count == 0) SteamTracking.Visibility = Visibility.Collapsed;
        };
        win.Show();
        try
        {
            if (attachTo != null && queue != null)
            {
                try { await Task.Run(() => queue.Connect(attachTo, token, existingOnly: true), token); }
                catch (Exception) { queue = null; }
            }
            while (!token.IsCancellationRequested)
            {
                var start = clock.Elapsed;
                var active = games.Where(g => !rows[g].Done).ToArray();
                var observation = Task.Run(() =>
                {
                    phases.Read();
                    return active.Select(game => (game, fresh: ReadFreshGame(game))).ToArray();
                }, token);
                SteamTransfer? sample = null;
                if (queue != null && steamOptions.Enabled)
                {
                    try { sample = await queue.Sample(active.Select(SteamAppId).ToArray(), token); }
                    catch (Exception) { queue = null; }
                }
                var readings = await observation;
                token.ThrowIfCancellationRequested();
                bool changed = false, notify = false, needsAttention = issues.Count > 0;
                bool offline = !capture && sample == null && !SteamSession.Running();
                foreach (var (game, fresh) in readings)
                {
                    var original = requested[game];
                    if (fresh?.State is "Updating" or "Queued" || sample?.AppId == SteamAppId(game) && !sample.Paused)
                        original.State = "Updating";
                    if (fresh is { LauncherUpdate: true, PublisherVersion: not "" }) original.PublisherVersion = fresh.PublisherVersion;
                    var state = SteamProgressState.Describe(original, fresh, sample, phases.Phase(SteamAppId(game)), clock.Elapsed);
                    if (offline && !state.Done) state = new("Steam closed", "Open Steam to continue this update.", Attention: true);
                    if (rows[game].News(state))
                    {
                        Note($"{game.Name} • {state.Phase} • {state.Detail}", state.Issue);
                        notify = true;
                    }
                    rows[game].Display(state.Phase, state.Detail, state.Fraction, state.Done, state.Attention, state.Issue);
                    if (games.Count == 1)
                        win.Title = $"{game.Name} • {state.Phase}" + (state.Fraction is double ratio && !state.Done ? $" {InstallProgress.Reading.Percentage(ratio)}%" : "");
                    if (state.Done) Note($"{game.Name} • {state.Detail}");
                    needsAttention |= state.Attention;
                    if (fresh == null || fresh.State == "No update flagged" && !state.Done) continue;
                    int index = items.FindIndex(x => x.Key == game.Key && x.SteamManifest == game.SteamManifest);
                    if (index < 0) continue;
                    changed |= items[index].ApplySteamRecord(fresh);
                }
                int finished = rows.Values.Count(x => x.Done);
                bool complete = finished == games.Count;
                if (games.Count > 1) win.Title = $"Steam updates • {finished} of {games.Count} installed";
                string elapsed = Duration(clock.Elapsed);
                title.Text = complete && !needsAttention ? "Steam updates complete" : "Steam updates";
                status.Text = $"{finished} of {games.Count} installed   ·   {elapsed} elapsed" +
                    (complete && !needsAttention ? "   ·   Closing…" : needsAttention ? "   ·   Check Steam" : "");
                bool wasActive = mayHide;
                mayHide = rows.Values.Any(row => row.Active);
                close.Content = mayHide ? "Run in background" : "Close";
                steamStatus = $"{finished} of {games.Count} Steam updates installed";
                if (!busy && changed) ShowSummary(steamOnly: true);
                else if (!busy && GamesView) Selection();
                if (notify || wasActive && !mayHide && needsAttention) Notify();
                if (complete)
                {
                    if (needsAttention) { await Task.Delay(Timeout.Infinite, token); return; }
                    await Task.Delay(1800, token);
                    win.Close();
                    return;
                }
                int delay = Math.Max(100, 1000 - (int)(clock.Elapsed - start).TotalMilliseconds);
                await Task.Delay(delay, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Note("Steam progress • " + ex.Message, true);
            status.Text = "Live progress unavailable. Check Steam Downloads.";
            mayHide = false;
            close.Content = "Close";
            Notify();
            try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { }
        }
        finally
        {
            mayHide = false;
            if (steamWindows.ContainsValue(win)) win.Close();
            if (!gameActions.IsCancellationRequested && !busy)
            {
                if (rows.Values.Any(x => !x.Done)) steamStatus = "Check Steam Downloads for remaining updates";
                ShowSummary(steamOnly: true);
            }
        }
    }
}
