using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;

namespace ComputerUpdater;

public partial class MainWindow
{
    string storeFilter = "";

    Action? updateSteamCounts;

    void GameHeader(bool countsOnly = false)
    {
        int pending = items.Count(x => InGroup(x) && IsGameUpdate(x));
        int review = items.Count(x => InGroup(x) && x.NeedsReview);
        var hints = new List<string>();
        if (GameProblemCount > 0) hints.Add("Incomplete check • see Activity");
        if (pending > 0) hints.Add(UpdateCount(pending, "game"));
        if (review > 0) hints.Add($"{review} to review");
        if (items.Any(x => x.Store == GameStores.Steam) && !steamRunning) hints.Add("Open Steam to refresh its queue");
        if (items.Any(x => x.Store == GameStores.Epic && !x.IsClient && x.State == "Check Epic"))
            hints.Add("Open Epic online and refresh");
        GameHint.Text = hints.Count == 0 ? "Game downloads are managed by each launcher." : string.Join("   ·   ", hints);
        GameHint.Foreground = ColorOf(GameProblemCount > 0 ? "#A45209" : "#52637D");
        if (countsOnly) { updateSteamCounts?.Invoke(); return; }
        Cards.Children.Clear();
        OtherCards();
        Stores.Children.Clear();
        foreach (string store in new[] { "", GameStores.Steam, GameStores.Epic })
        {
            var button = Btn(store == "" ? "All stores" : store, () =>
            {
                storeFilter = store;
                Query.Clear();
                GameHeader();
                Menu();
                Filter();
            }, storeFilter == store);
            button.Padding = new Thickness(12, 5, 12, 5);
            button.Margin = new Thickness(5, 0, 0, 0);
            button.FontSize = 13;
            Stores.Children.Add(button);
            if (store != "") Cards.Children.Add(ClientCard(store));
        }
    }

    static Border LauncherBadge(Entry? client, string fallback = "Check in app")
    {
        string status = client?.DisplayState ?? fallback;
        var (ink, fill) = status switch
        {
            "Client current" => ("#097665", "#DDF7F0"),
            "Update available" or "Patch ready" => ("#096879", "#DCF5F7"),
            "Check failed" or "Check in app" => ("#A45209", "#FFF1DC"),
            _ when client?.NeedsReview == true => ("#A45209", "#FFF1DC"),
            _ => ("#54647D", "#EEF2F7")
        };
        var badge = new Border
        {
            Background = ColorOf(fill),
            Child = new TextBlock { Text = status, FontSize = 12, Foreground = ColorOf(ink) },
            Padding = new Thickness(9, 4, 9, 4),
            CornerRadius = new CornerRadius(12),
            ToolTip = client?.Source ?? status,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(badge, Dock.Right);
        return badge;
    }

    Border ClientCard(string store)
    {
        bool steam = store == GameStores.Steam;
        var rows = items.Where(x => x.Store == store && LibraryClient(x) == null).ToArray();
        var client = rows.FirstOrDefault(x => x.IsClient);
        bool detected = client?.StoreDetected == true;
        bool failed = gameIssues.TryGetValue(store, out var errors);
        var title = steam ? "Steam" : "Epic Games";
        var stack = new StackPanel();
        TextBlock Label(string value, int size, string ink) => new()
        {
            Text = value,
            FontSize = size,
            Foreground = ColorOf(ink),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = value
        };
        var top = new DockPanel();
        top.Children.Add(LauncherBadge(client, failed ? "Check failed" : "Not detected"));
        if (client?.Logo != null)
            top.Children.Add(new Image { Source = client.Logo, Width = 28, Height = 28, Margin = new Thickness(0, 0, 9, 0) });
        var heading = Label(title, 17, "#19233B");
        heading.FontWeight = FontWeights.SemiBold;
        top.Children.Add(heading);
        stack.Children.Add(top);
        string version = client == null ? "Client unavailable" : client.Installed +
            (client.LauncherUpdate ? " → " + client.Latest : "");
        var last = client?.LastCheck is DateTime at ?
            $" • {(client.EpicUpgradeOffered ? "Offered" : "Checked")} {(at.Date == DateTime.Today ? at.ToString("T") : at.ToString("g"))}" : "";
        var info = Label(version + last, 13, "#515F7A");
        info.Margin = new Thickness(0, 8, 0, 5);
        stack.Children.Add(info);
        string Counts()
        {
            int pending = rows.Count(IsGameUpdate);
            int review = rows.Count(x => !x.IsClient && x.NeedsReview);
            var count = rows.Count(x => !x.IsClient);
            string summary = count == 1 ? "1 library item" : $"{count} library items";
            if (failed) summary += "   •   Check incomplete";
            else if (pending > 0) summary += $"   •   {pending} pending";
            if (review > 0) summary += $"   •   {review} to review";
            return summary;
        }
        var status = Label(Counts(), 13, failed ? "#A45209" : "#51617A");
        if (steam) updateSteamCounts = () =>
        {
            status.Text = Counts();
            if (errors == null) status.ToolTip = status.Text;
        };
        if (errors != null) status.ToolTip = string.Join("\n", errors);
        stack.Children.Add(status);
        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        void Add(string text, Action click)
        {
            var b = Btn(text, click);
            AutomationProperties.SetName(b, title + " " + text);
            b.Padding = new Thickness(10, 5, 10, 5);
            b.FontSize = 12;
            b.Margin = new Thickness(0, 0, 6, 0);
            b.Foreground = ColorOf("#483ACA");
            actions.Children.Add(b);
        }
        if (detected)
        {
            if (client!.LauncherUpdate) Add(steam ? "Open Steam" : "Open Epic", () => LaunchStore(client));
            Add(steam ? "Downloads" : "Epic library", () => Open(steam ? GameStores.SteamDownloads : GameStores.EpicLibrary));
        }
        if (client != null) Add("Client details", () => Show(client));
        if (steam && detected) Add(steamOptions.Enabled ? "Advanced · On" : "Advanced · Off", SteamSettings);
        if (failed) Add("Activity", Activity);
        stack.Children.Add(actions);
        return new Border
        {
            Background = Brushes.White,
            BorderBrush = ColorOf("#DFE4F0"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Margin = new Thickness(6, 0, 6, 0),
            Padding = new Thickness(16, 13, 16, 13),
            Child = stack
        };
    }
}
