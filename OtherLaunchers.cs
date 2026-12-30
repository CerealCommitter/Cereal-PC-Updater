using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ComputerUpdater;

public partial class MainWindow
{
    internal static string? LibraryClient(Entry row) =>
        row.Group == "Games" && !row.IsClient ? LauncherVersions.NameFor(row.Name) : null;

    // LauncherUpdate records the update source. Classify the item itself separately.
    internal static bool IsLibraryGame(Entry row) =>
        row.Group == "Games" && !row.IsClient && LibraryClient(row) == null;

    internal static bool IsGameUpdate(Entry row) => row.LauncherUpdate && IsLibraryGame(row);

    internal static bool IsLauncherUpdate(Entry row) =>
        row.Ready && row.Group == "Applications" && LauncherVersions.NameFor(row.Name) != null ||
        row.ClientRelease?.Newer == true || row.LauncherUpdate && (row.IsClient || LibraryClient(row) != null);

    void ApplyLauncherReleases(List<(Entry App, string Current, LauncherRelease Release)> releases)
    {
        foreach (var (app, current, release) in releases)
        {
            if (app.AwaitingCheck) continue;
            app.ClientRelease = release;
            app.LastCheck = DateTime.Now;
            app.Current = current;
            app.PublisherVersion = release.Version == "Unavailable" ? "" : release.Version;
            app.Source = $"{release.Detail}\nChecked {app.LastCheck:g}";
            if (app.Ready)
            {
                var target = LauncherVersions.PackageVersion(app);
                // A stale package offer must not override a newer installed client or a different publisher release.
                if (target == null || !Version.TryParse(current, out var installed) || target <= installed ||
                    app.PublisherVersion != "" && target.ToString() != app.PublisherVersion)
                {
                    app.Chosen = false;
                    app.Target = "";
                }
                else app.Source += $"\nWinGet installer • {app.Package} {app.Target}";
            }
            app.State = app.Ready && app.PublisherVersion == "" ? "Update" : release.Status;
            Note($"Launcher version • {LauncherVersions.NameFor(app.Name)} • installed {app.Installed}, {release.Label} {release.Version} ({app.DisplayState})");
        }
    }

    void OpenPublisher(Entry app)
    {
        if (LauncherVersions.Xbox(app)) Open(LauncherVersions.XboxStore);
        else if (clients.FirstOrDefault(x => LauncherVersions.NameFor(x.Name) == "Ubisoft Connect") is { } start)
            Open(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), @"shell:AppsFolder\" + start.Key);
        else Open("https://www.ubisoft.com/ubisoft-connect");
    }

    void OtherCards()
    {
        MoreCards.Children.Clear();
        var sources = items.Where(x => x.Group == "Applications" || LibraryClient(x) != null).Concat(clients);
        foreach (var group in sources.GroupBy(x => LauncherVersions.NameFor(x.Name)).Where(x => x.Key != null).OrderBy(x => x.Key))
        {
            var app = group.Where(x => x.Group == "Applications").OrderByDescending(x => x.ClientRelease != null)
                .ThenByDescending(x => x.Ready).ThenByDescending(x => x.Current != "").FirstOrDefault();
            var start = group.FirstOrDefault(x => x.Group == "Client");
            var services = group.Where(x => x.Group == "Games").ToList();
            var content = new StackPanel();
            var heading = new DockPanel();
            var actions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            void Add(string label, Action click)
            {
                var button = Btn(label, click);
                button.Padding = new Thickness(9, 3, 9, 3);
                button.Margin = new Thickness(0, 0, 5, 0);
                button.FontSize = 12;
                button.Foreground = ColorOf("#483ACA");
                System.Windows.Automation.AutomationProperties.SetName(button, $"{group.Key} {label}");
                actions.Children.Add(button);
            }
            if (start != null) Add("Open", () => Open(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe"), @"shell:AppsFolder\" + start.Key));
            if (app != null)
            {
                if (LauncherVersions.Xbox(app)) Add("Store", () => OpenPublisher(app));
                else if (start == null && app.ClientRelease != null) Add("Open Ubisoft", () => OpenPublisher(app));
                Add("Details", () => Show(app));
                if (app.Ready) Add("Update", () => Apply([app]));
            }

            var release = app?.ClientRelease;
            heading.Children.Add(LauncherBadge(app));
            if (app?.Logo != null) heading.Children.Add(new Image { Source = app.Logo, Width = 21, Height = 21, Margin = new Thickness(0, 0, 8, 0) });
            heading.Children.Add(new TextBlock
            {
                Text = group.Key,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = group.Key
            });
            content.Children.Add(heading);
            string version = app?.Current is { Length: > 0 } ? app.Current : "Unknown";
            string detail = $"Installed  {version}" + (app?.Ready == true && app.PublisherVersion == "" ? $"     •     Available  {app.Latest}" :
                release == null ? "" : $"     •     {release.Label}  {release.Version}");
            content.Children.Add(new TextBlock
            {
                Text = detail,
                Margin = new Thickness(0, 4, 0, 7),
                FontSize = 12,
                Foreground = ColorOf("#52637D"),
                TextWrapping = TextWrapping.Wrap,
                ToolTip = app?.Source ?? detail
            });
            content.Children.Add(actions);
            foreach (var service in services)
            {
                var line = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
                var button = Btn(GameUpdates.Eligible(service) || service.SteamProgress ? service.GameButton : "Details", () =>
                {
                    if (service.SteamProgress) ViewSteamProgress(service);
                    else if (GameUpdates.Eligible(service)) UpdateGame(service);
                    else Show(service);
                });
                button.SetBinding(Button.ContentProperty, new System.Windows.Data.Binding(nameof(Entry.ComponentAction)) { Source = service });
                button.Padding = new Thickness(9, 3, 9, 3);
                button.FontSize = 12;
                DockPanel.SetDock(button, Dock.Right);
                line.Children.Add(button);
                line.Children.Add(new TextBlock
                {
                    Text = $"{service.Name} · {service.Store}",
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = $"{service.Name} · {service.Store} · {service.DisplayState}"
                });
                content.Children.Add(line);
            }
            MoreCards.Children.Add(new Border
            {
                Child = content,
                CornerRadius = new CornerRadius(11),
                BorderThickness = new Thickness(1),
                Background = Brushes.White,
                BorderBrush = ColorOf("#DFE4F0"),
                Margin = new Thickness(6, 8, 6, 0),
                Padding = new Thickness(12, 8, 12, 8)
            });
        }
    }
}
