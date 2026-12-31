using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ComputerUpdater;

internal sealed record LegendaryConnection(string Path, string Hash)
{
    public static string Digest(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
    }
    public string VerifiedPath()
    {
        if (Hash != Digest(Path)) throw new IOException("Legendary changed. Select it again in Accounts.");
        return Path;
    }
}

public partial class MainWindow
{
    readonly Dictionary<string, string[]> gameIssues = new();
    DateTime gameTime, pcTime;
    bool steamRunning;
    int GameProblemCount => gameIssues.Values.Sum(x => x.Length);

    internal static void MergeGames(List<Entry> inventory, List<Entry> games)
    {
        var ids = games.Where(x => x.Store == GameStores.Steam).Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var epic = games.Where(x => x.Store == GameStores.Epic && !x.IsClient && x.InstallDir.Length > 0).ToArray();
        inventory.RemoveAll(x => x.Group == "Applications" && x.Package == "" &&
            ((x.Key.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase) && ids.Contains(x.Key)) ||
            epic.Any(y => x.Key.Equals("EpicGames-" + y.Key, StringComparison.OrdinalIgnoreCase) || y.Name.Equals(x.Name, StringComparison.OrdinalIgnoreCase)
                && y.InstallDir.TrimEnd('\\', '/').Equals(x.InstallDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))));
        inventory.AddRange(games);
    }

    void AddGames(List<Entry> inventory, List<Entry> games)
    {
        gameTime = DateTime.Now;
        gameIssues.Clear();
        foreach (var store in games.Where(x => x.Group == "Warning").GroupBy(x => x.Store))
        {
            gameIssues[store.Key] = store.Select(x => x.Current).ToArray();
            foreach (var problem in gameIssues[store.Key]) Note(store.Key + " • " + problem, true);
        }
        var running = Process.GetProcessesByName("steam");
        steamRunning = running.Length > 0;
        foreach (var process in running) process.Dispose();
        games.RemoveAll(x => x.Group != "Games");
        MergeGames(inventory, games);
        foreach (var store in games.GroupBy(x => x.Store))
        {
            var client = store.FirstOrDefault(x => x.IsClient);
            var checks = store.Key == GameStores.Epic ? $", {store.Count(x => IsLibraryGame(x) && x.State == "Checked")} checked" : "";
            Note($"{store.Key} • Library size {store.Count(IsLibraryGame)}{checks}, {UpdateCount(store.Count(IsGameUpdate), "game")}, {UpdateCount(store.Count(IsLauncherUpdate), "launcher")}" +
                (client == null ? "" : $" • Client {client.Installed} ({client.DisplayState})"));
        }
    }

    readonly CancellationTokenSource gameActions = new();
    CancellationTokenSource? launcherWait;

    CancellationTokenSource BeginLauncherWait()
    {
        Action.IsEnabled = true;
        Action.Content = "Stop waiting";
        Action.ToolTip = "Stop sending new requests. Requests already sent to the launcher can still run.";
        return launcherWait = CancellationTokenSource.CreateLinkedTokenSource(gameActions.Token);
    }

    void EndLauncherWait()
    {
        launcherWait = null;
        Action.ToolTip = null;
        Action.IsEnabled = false;
    }

    void OpenStore(object sender, RoutedEventArgs e)
    {
        if (busy || sender is not Button { DataContext: Entry game } || !items.Contains(game)) return;
        if (game.ClientUpdate) OpenPublisher(game);
        else if (game.SteamProgress || steamWindows.ContainsKey(game.Key)) ViewSteamProgress(game);
        else if (GameUpdates.Eligible(game)) UpdateGame(game);
        else LaunchStore(game);
    }

    async void UpdateGame(Entry game)
    {
        if (busy || !items.Contains(game) || !GameUpdates.Eligible(game)) return;
        if (game.Store == GameStores.Steam)
        {
            if (steamWindows.ContainsKey(game.Key)) ViewSteamProgress(game);
            else if (GameUpdates.SteamId(game) == null)
                Dialog("Steam update unavailable", PanelText("This title has no valid Steam app ID. Refresh games and try again."));
            else ChooseSteamUpdates([game]);
            return;
        }
        var client = items.FirstOrDefault(x => x.IsClient && x.Store == game.Store);
        if (client == null) return;
        var playUri = GameUpdates.PlayUri(game);
        var panel = new StackPanel();
        panel.Children.Add(PanelText($"{game.Name}\n{game.Store}   •   {game.Installed} → {game.Latest}\n\nChoose Update only to start the download without playing. If {game.Store} doesn’t expose the game’s Update or Resume button, you’ll need to click it in the launcher."));
        bool play = false;
        if (playUri != null)
        {
            panel.Children.Add(PanelText("Update and play asks the launcher to start this game. It may open immediately or after downloading required updates."));
            var alternate = Btn("Update and play", () =>
            {
                play = true;
                Window.GetWindow(panel).DialogResult = true;
            });
            alternate.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(alternate);
        }
        if (!Dialog("Update game", panel, "Update only") || capture) return;
        string message;
        bool issue = false;
        try
        {
            Status($"Contacting {game.Store}", play ? game.Name : $"Keep {game.Name} visible in the Epic library while it opens.", "Requesting…", true);
            var uri = play ? playUri! : GameStores.EpicLibrary;
            using var launcher = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            if (play) message = $"Sent a play request for {game.Name} to {game.Store}.";
            else
            {
                bool unique = items.Count(x => x.Store == game.Store && !x.IsClient &&
                    x.Name.Trim().Equals(game.Name.Trim(), StringComparison.OrdinalIgnoreCase)) == 1;
                using var wait = BeginLauncherWait();
                bool sent = unique && await GameUpdates.RequestOnly(game, client, wait.Token);
                if (wait.IsCancellationRequested && !sent)
                {
                    Note($"Stopped waiting for Epic • Check {game.Name} in the launcher before retrying.");
                    if (!gameActions.IsCancellationRequested) { EndLauncherWait(); ShowSummary(); }
                    return;
                }
                issue = !sent;
                message = sent ? $"Requested the update for {game.Name} in {game.Store}." :
                    $"Couldn’t confirm an Update or Resume button for {game.Name}. Use {game.Store} to start or check the download.";
            }
        }
        catch (Exception ex)
        {
            issue = true;
            message = $"Couldn’t confirm the request for {game.Name}. Check {game.Store}.\n{ex.Message}";
        }
        EndLauncherWait();
        if (gameActions.IsCancellationRequested) return;
        Note(message, issue);
        ShowSummary();
        var result = new StackPanel();
        result.Children.Add(PanelText(message + "\n\nRefresh games to read the latest status from the launcher."));
        var link = Btn(game.StoreButton, () => LaunchStore(game));
        link.HorizontalAlignment = HorizontalAlignment.Left;
        result.Children.Add(link);
        if (Dialog("Game update", result, "Refresh games") && !busy) await RefreshGames();
    }

    void LaunchStore(Entry item)
    {
        if (!item.StoreDetected) return;
        if (item.Store == GameStores.Epic) Open(item.IsClient ? "com.epicgames.launcher://store" : GameStores.EpicLibrary);
        else if (!item.IsClient && item.Key.StartsWith("Steam App ") && uint.TryParse(item.Key[10..], out var app))
            Open($"steam://nav/games/details/{app}");
        else Open("steam://open/main");
    }

    Action EpicConnection(StackPanel panel)
    {
        panel.Children.Add(PanelText("\nOptional Epic game checks\nLegendary is an unofficial third-party tool. It runs with your permissions and accesses your Epic library over the network. Sign in opens its console authorization flow. Disconnect removes this session’s selection and leaves Legendary signed in."));
        var buttons = new WrapPanel();
        var status = PanelText("");
        Button? choose = null, signIn = null;
        void Display()
        {
            choose!.Content = legendary == null ? "Choose legendary.exe" : "Disconnect";
            signIn!.IsEnabled = legendary != null;
            status.Text = legendary == null ? "Local installation records and launcher checks" : $"{LauncherAccounts.Legendary().Text}\n{legendary.Path}\nSHA-256  {legendary.Hash}";
        }
        choose = Btn("", () =>
        {
            if (legendary != null) legendary = null;
            else
            {
                var picker = new OpenFileDialog { Title = "Choose trusted Legendary executable", Filter = "Legendary|legendary.exe" };
                if (picker.ShowDialog() != true || !Path.GetFileName(picker.FileName).Equals("legendary.exe", StringComparison.OrdinalIgnoreCase)) return;
                try
                {
                    var hash = LegendaryConnection.Digest(picker.FileName);
                    if (MessageBox.Show($"This program will run with your permissions. Verify its source before connecting.\n\n{picker.FileName}\n\nSHA-256\n{hash}",
                        "Trust this copy of Legendary?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                        legendary = new(picker.FileName, hash);
                }
                catch (Exception ex) { MessageBox.Show(ex.Message); }
            }
            Display();
        });
        signIn = Btn("Sign in", () =>
        {
            if (legendary == null) return;
            try { Process.Start(new ProcessStartInfo(legendary.VerifiedPath()) { UseShellExecute = true, ArgumentList = { "auth" } }); }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
        });
        signIn.Margin = new Thickness(6, 0, 6, 0);
        buttons.Children.Add(choose);
        buttons.Children.Add(signIn);
        buttons.Children.Add(Btn("Get Legendary", () => Open("https://github.com/derrod/legendary/releases")));
        Display();
        panel.Children.Add(status);
        panel.Children.Add(buttons);
        return Display;
    }
}
