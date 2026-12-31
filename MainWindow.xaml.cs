using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.IO;
using System.Windows.Media.Imaging;

namespace ComputerUpdater;

public partial class MainWindow : Window
{
    List<Entry> items = [], clients = [];
    System.Collections.ObjectModel.ObservableCollection<Entry> visible = [];
    readonly List<string> log = [];
    readonly string[] groups = ["Overview", "Applications", "Drivers", "Windows", "Hardware", "Games"];
    readonly string[] symbols = ["\uE80F", "\uECAA", "\uE950", "\uE8A9", "\uE7F4", "\uE7FC"];
    const int WindowsTab = 3, LauncherTab = 4, GameUpdatesTab = 5;
    // Patches, optional updates and drivers offered by Windows Update, including those waiting for a restart or another check.
    static bool IsWindowsUpdate(Entry e) => e.UpdateId != "" && (e.Ready || e.AwaitingCheck);
    bool OverviewStoreTab => group == 0 && tab is LauncherTab or GameUpdatesTab;
    bool GamesView => groups[group] == "Games";
    LegendaryConnection? legendary;
    CancellationTokenSource? skipWindows, skipScopes;
    WindowsSearches? windowsSearch, outdatedSearch;
    Task lastOptional = Task.CompletedTask;
    int optionalRun;
    bool windowsRestart;
    Func<bool> restartPending = WindowsUpdates.RestartPending;
    Task<bool>? restartCheck;
    // Joins a call that is still stuck instead of starting another.
    Task<bool> RestartCheck() => restartCheck?.IsCompleted == false ? restartCheck : restartCheck = Task.Run(restartPending);
    Task<Dictionary<string, string>>? patchHistory;
    // Updates installed since this app started that need a restart. A new scan keeps their status.
    readonly List<Entry> awaitingRestart = [];
    // Pages where an update couldn't start until Windows restarts.
    readonly HashSet<string> blockedGroups = [];
    void KeepRestarts(List<Entry> rows)
    {
        static string Id(Entry x) => x.UpdateId.Split('.')[0];
        foreach (var update in awaitingRestart)
        {
            if (update.UpdateId != "") rows.RemoveAll(x => x.UpdateId != "" && Id(x) == Id(update));
            else if (App(update) is { } app) rows.Remove(app);
        }
        rows.AddRange(awaitingRestart);
        // An installer can change the registration. Without a clear match, leave every copy listed.
        Entry? App(Entry update)
        {
            var copies = rows.Where(x => x.Group == update.Group && x.Package == update.Package && !update.OtherCopies.Contains(x.Key)).ToList();
            return rows.Find(x => x.Group == update.Group && x.Key != "" && x.Key == update.Key) ??
                (copies.Where(x => x.Ready && x.Target == update.Target).ToList() is [var offer] ? offer : copies is [var only] ? only : null);
        }
    }
    Func<string, List<Entry>> searchWindows = WindowsUpdates.Search;
    TimeSpan windowsLimit = TimeSpan.FromSeconds(120);
    TimeSpan[] windowsRetries = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30)];
    bool? showLaunchers;
    string lastSuccess = "";

    // Overview has six tabs, so they sit closer together in a narrow window.
    Thickness TabPadding => group != 0 ? new(10, 8, 10, 8) : ActualWidth < 1120 ? new(4, 8, 4, 8) : new(7, 8, 7, 8);

    void LayoutLaunchers()
    {
        bool showMachine = ActualHeight >= 730;
        MachineInfo.Visibility = showMachine ? Visibility.Visible : Visibility.Collapsed;
        BrandLogo.Height = Math.Clamp(ActualHeight - (showMachine ? 668 : 606), 52, 134);
        foreach (var link in Nav.Children.OfType<Button>().Concat(Tools.Children.OfType<Button>()))
            link.Padding = SidebarPadding;
        foreach (Button link in Tabs.Children) link.Padding = TabPadding;
        bool expanded = showLaunchers ?? ActualHeight >= 790;
        LauncherCards.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        LauncherCards.MaxHeight = Math.Clamp(ActualHeight - 530, 120, 350);
        ToggleLaunchers.Content = expanded ? "Hide launchers" : "Show launchers";
    }

    void ToggleCards(object sender, RoutedEventArgs e)
    {
        showLaunchers = LauncherCards.Visibility != Visibility.Visible;
        LayoutLaunchers();
    }

    // Joins a standard search that is still running. Finished results are never reused.
    WindowsSearches WindowsSearch(bool optional = true)
    {
        var running = windowsSearch?.Standard.IsCompleted == false ? windowsSearch : null;
        if (running != null && running != outdatedSearch && (running.All != null || !optional)) return running;
        // One that began before an installation can't be used. Search again once it ends.
        async Task<List<Entry>> Next()
        {
            await ((Task)running!.Standard).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return await Task.Run(() => searchWindows(""));
        }
        var standard = running == null ? null : running == outdatedSearch ? Next() : running.Standard;
        int run = optional ? ++optionalRun : 0;
        windowsSearch = WindowsSearches.Start(searchWindows, optional, standard, lastOptional, () => Volatile.Read(ref optionalRun) != run);
        if (windowsSearch.All != null) lastOptional = windowsSearch.All;
        return windowsSearch;
    }
    int group, tab;
    bool busy = true;
    // The pages each problem affects. A failed BIOS check doesn't make the Windows page incomplete.
    readonly List<int[]> problems = [];
    static readonly int[] everyPage = [1, 2, 3, 4], appPage = [1], windowsPages = [2, 3];
    internal static int[] PublisherPages(string error) => error.StartsWith("ASRock ") ? [4] : error.StartsWith("NVIDIA ") ? [2] : appPage;
    internal static int[] InventoryPages(string part) => part switch
    {
        "Registry" or "Store" or "Clients" => appPage,
        "Drivers" => [2],
        "Windows" or "Patches" => [3],
        "Hardware" => [4],
        _ => everyPage
    };
    int ProblemCount => group == 0 ? problems.Count + GameProblemCount : problems.Count(x => x.Contains(group));
    readonly bool capture;
    static SolidColorBrush ColorOf(string hex) => new((Color)ColorConverter.ConvertFromString(hex));
    static Button Btn(string label, Action action, bool primary = false)
    {
        var b = new Button { Content = label };
        if (primary) { b.Background = ColorOf("#5346E6"); b.Foreground = Brushes.White; }
        b.Click += (_, _) => action();
        return b;
    }
    public MainWindow(bool capture = false, bool offline = false)
    {
        this.capture = capture;
        InitializeComponent();
        Title = UpdaterRelease.WindowTitle;
        UpdaterVersion.Text = $"v{UpdaterRelease.Current}";
        var area = SystemParameters.WorkArea;
        MinHeight = Math.Min(MinHeight, area.Height);
        Height = Math.Min(Height, area.Height);
        Width = Math.Min(Width, area.Width);
        SizeChanged += (_, _) => LayoutLaunchers();
        PC.Text = Environment.MachineName;
        Tools.Children.Add(Link("\uE77B", "Accounts", ManageAccounts));
        Tools.Children.Add(Link("\uE9D9", "Activity", Activity));
        Tools.Children.Add(Link("\uE946", "Scan coverage", Coverage));
        Menu();
        Loaded += async (_, _) =>
        {
            if (!capture && Environment.ProcessPath is { } exe) SelfUpdate.Opened(exe);
            if (!capture && !ConfirmAgreement(UserAgreement.FilePath)) { Close(); return; }
            if (!capture) InitializeSteam();
            if (!offline) await Refresh();
            if (capture)
            {
                if (!offline)
                {
                    if (busy || !Stamp.Text.StartsWith("Full scan") || !log.Any(x => x.Contains("WinGet •")) ||
                        !log.Any(x => x.Contains("Direct publisher checks •")) || !log.Any(x => x.Contains("Windows Update •")))
                    {
                        File.WriteAllText("ui.local.txt", "Startup scan did not check all PC sources.");
                        Application.Current.Shutdown(1);
                        return;
                    }
                    var startup = string.Join(" • ", items.Where(x => x.IsClient).Select(x => $"{x.Store} {x.DisplayState}"));
                    Note("Startup clients • " + startup);
                    if (SteamClient is { StoreDetected: true } steam)
                    {
                        try
                        {
                            await SteamSession.VerifyPublisher(steam.Icon);
                            var helper = Path.Combine(Path.GetDirectoryName(steam.Icon)!, @"bin\cef\cef.win64\steamwebhelper.exe");
                            if (File.Exists(helper)) await SteamSession.VerifyPublisher(helper);
                            Note($"Steam diagnostics • verified publisher, local interface {(SteamSession.Owner(steam.Icon) == 0 ? "closed" : "detected")}");
                        }
                        catch (Exception ex) { Note("Steam diagnostics • check failed (" + ex.GetType().Name + ")", true); }
                    }
                    Note($"Additional launcher cards • {items.Concat(clients).Select(x => LauncherVersions.NameFor(x.Name)).Where(x => x != null).Distinct().Count()}");
                    var applications = items.Where(x => x.Ready && x.Package != "").ToList();
                    await Scanner.CheckScopes(applications);
                    await Scanner.ScopedOffers("machine", MachineWinget.Resolve());
                    Note($"Update scopes • {applications.Count(x => x.NeedsAdmin)} machine, {applications.Count(x => x.InstallScope == "user")} user, {applications.Count(x => x.InstallScope == "")} unknown");
                    await RefreshGames();
                }
                var liveSummary = offline ? "Offline fixtures" :
                    $"Live scan • {items.Count(x => x.Automatic)} automatic, {UpdateCount(items.Count(IsGameUpdate), "game")}, {UpdateCount(items.Count(IsLauncherUpdate), "launcher")}, {problems.Count} PC issues, {GameProblemCount} launcher issues";
                var scanLines = log.Where(x => x.Contains("Launcher version •") || x.Contains("Steam diagnostics •") ||
                    x.Contains("Additional launcher cards •") || x.Contains("Startup clients •") || x.Contains("Library size") ||
                    x.Contains("Inventory •") || x.Contains("applicable updates") || x.Contains("WinGet •") && x.EndsWith(" upgrades") ||
                    x.Contains("Direct publisher checks •") || x.Contains("Update scopes •")).ToArray();
                log.Clear();
                // Render only sample rows so diagnostic images are safe to share.
                PC.Text = "Sample PC";
                OS.Text = "Windows 11";
                items = Samples();
                SampleLauncherVersions();
                clients = [new() { Name = "Ubisoft Connect", Group = "Client" }, new() { Name = "Xbox", Group = "Client" }];
                problems.Clear();
                gameIssues.Clear();
                steamRunning = true;
                pcTime = gameTime = DateTime.Now;
                ShowSummary();
                await Task.Delay(300);
                void CaptureView(string filename, FrameworkElement? view = null)
                {
                    view ??= (FrameworkElement)Content;
                    view.UpdateLayout();
                    var bmp = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bmp.Render(view);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bmp));
                    using var file = File.Create(filename);
                    png.Save(file);
                }
                CaptureView("view.local.png");
                tab = LauncherTab;
                ShowSummary();
                CaptureView("launchers.local.png");
                tab = 0;
                group = 5;
                steamOptions = new();
                ShowSummary();
                await Task.Delay(150);
                CaptureView("games.local.png");
                Width = MinWidth;
                Height = MinHeight;
                await Task.Delay(200);
                CaptureView("compact.local.png");
                steamOptions = new();
                Width = 1250;
                Height = 840;
                group = 0;
                items = Samples();
                ShowSummary();
                await Task.Delay(100);
                try
                {
                    await BatchTests((file, view) => CaptureView(file, view));
                    await InstallProgressTests(view => CaptureView("app-progress.local.png", view));
                    await SteamProgressTests(view => CaptureView("progress.local.png", view));
                    await GameControlTests(view => CaptureView("activity.local.png", view));
                    AgreementTests(view => CaptureView("agreement.local.png", view));
                    AccountTests(view => CaptureView("accounts.local.png", view));
                    await SelfUpdateTests(view => CaptureView("self-update.local.png", view));
                    SmokeTests();
                    File.WriteAllLines("ui.local.txt", new[] { "UI smoke tests passed", liveSummary }.Concat(scanLines)
                        .Concat(log.Where(line => line.Contains("tests passed") || line.Contains("separation passed") || line.Contains("confirmed only"))));
                }
                catch (Exception ex) { File.WriteAllText("ui.local.txt", ex.Message); Application.Current.Shutdown(1); return; }
                Close();
            }
        };
        Closed += (_, _) => { skipScopes?.Cancel(); steamTimer.Stop(); gameActions.Cancel(); };
        Closing += (_, e) =>
        {
            if (installView == null) return;
            e.Cancel = true;
            installView.Show();
            installView.OfferStop();
        };
    }
    Thickness SidebarPadding => ActualHeight < 680 ? new(12, 7, 10, 7) : new(12, 9, 10, 9);
    Button Link(string glyph, string title, Action action, bool active = false, string count = "")
    {
        var b = Btn("", action);
        if (count != "") b.ToolTip = $"{count} inventory records";
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        b.Padding = SidebarPadding;
        b.Margin = new Thickness(0, 2, 0, 2);
        b.BorderBrush = Brushes.Transparent;
        b.Background = active ? ColorOf("#EFEDFF") : Brushes.Transparent;
        b.Foreground = ColorOf(active ? "#5142DC" : "#57657F");
        var panel = new DockPanel();
        var number = new TextBlock { Text = count, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Opacity = .76 };
        DockPanel.SetDock(number, Dock.Right);
        panel.Children.Add(number);
        panel.Children.Add(new TextBlock { Text = glyph, FontFamily = new("Segoe MDL2 Assets"), FontSize = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        panel.Children.Add(new TextBlock { Text = title });
        b.Content = panel;
        return b;
    }
    void Menu()
    {
        Heading.Text = groups[group];
        Table.Columns[0].Visibility = GamesView || OverviewStoreTab ? Visibility.Collapsed : Visibility.Visible;
        ScanLabel.Text = GamesView ? "Refresh games" : "Scan for updates";
        if (!busy && GamesView) GameHeader();
        Nav.Children.Clear();
        for (int i = 0; i < groups.Length; i++)
        {
            var n = i;
            Nav.Children.Add(Link(symbols[i], groups[i], () => { group = n; storeFilter = ""; tab = 0; Query.Clear(); if (busy) { Menu(); Filter(); } else ShowSummary(); }, group == i,
                i == 0 ? "" : (groups[n] == "Games" ? items.Count(IsLibraryGame) : items.Count(x => x.Group == groups[n])).ToString()));
        }
        Tabs.Children.Clear();
        foreach (var label in TabLabels())
        {
            int n = Tabs.Children.Count;
            var b = Btn(label, () => { tab = n; Menu(); Filter(); });
            b.Padding = TabPadding;
            b.Background = n == tab ? ColorOf("#EEEDFF") : Brushes.Transparent;
            b.Foreground = ColorOf(n == tab ? "#5143D8" : "#66738D");
            b.BorderBrush = Brushes.Transparent;
            Tabs.Children.Add(b);
        }
    }
    List<string> TabLabels()
    {
        var category = items.Where(InGroup).ToList();
        int available = GamesView ? category.Count(IsGameUpdate) : category.Count(x => x.Automatic);
        var labels = new List<string> { GamesView ? "All games" : "All items", (GamesView ? "Updates" : "Automatic") + $"  {available}", (GamesView ? "Review" : "Manual") + $"  {category.Count(x => x.NeedsReview)}" };
        if (group == 0)
        {
            labels.Add($"Windows  {category.Count(IsWindowsUpdate)}");
            labels.Add($"Launchers  {category.Count(IsLauncherUpdate)}");
            labels.Add($"Games  {category.Count(IsGameUpdate)}");
        }
        return labels;
    }
    bool InGroup(Entry e) => group == 0 || (e.Group == groups[group] && (!GamesView || (IsLibraryGame(e) && (storeFilter == "" || e.Store == storeFilter))));
    void SearchChanged(object sender, TextChangedEventArgs args) { if (Table != null) Filter(); }
    void Filter(bool incremental = false)
    {
        Hint.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        var matches = items.Where(x => InGroup(x) && (tab switch
        {
            1 => GamesView ? IsGameUpdate(x) : x.Automatic,
            2 => x.NeedsReview,
            WindowsTab when group == 0 => IsWindowsUpdate(x),
            LauncherTab => IsLauncherUpdate(x),
            GameUpdatesTab => IsGameUpdate(x),
            _ => true
        }) &&
            $"{x.Name} {x.Maker} {x.Current} {x.Installed} {x.Latest} {x.Package} {x.Target} {x.Group} {x.State} {x.DisplayState} {x.Policy} {x.PublisherVersion}".Contains(Query.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Automatic).ThenByDescending(x => x.Ready).ThenByDescending(x => x.LauncherUpdate || x.ClientUpdate).ThenByDescending(x => x.IsClient)
            .ThenByDescending(x => x.NeedsReview).ThenBy(x => x.Name).ToList();
        if (incremental)
        {
            var desired = matches.ToHashSet();
            foreach (var removed in visible.Where(x => !desired.Contains(x)).ToArray()) visible.Remove(removed);
            foreach (var added in matches.Except(visible).ToList()) visible.Add(added);
        }
        else Table.ItemsSource = visible = new(matches);
        Empty.Text = visible.Count > 0 ? "" : busy ? "Scanning…" : Query.Text != "" ? "No matching items" :
            group == 0 && tab == WindowsTab ? problems.Contains(windowsPages) ? "Windows check incomplete. See Activity." : "No pending Windows updates" :
            tab == LauncherTab ? "No pending launcher updates" :
            tab == GameUpdatesTab || (GamesView && tab == 1) ? "No pending game updates" : "No matching items";
        Selection();
    }
    void Selection()
    {
        int n = items.Count(x => x.Chosen && x.Ready);
        Selected.Visibility = OverviewStoreTab ? Visibility.Collapsed : Visibility.Visible;
        Count.Text = OverviewStoreTab ? $"{visible.Count:N0} shown" :
            $"{visible.Count:N0} items shown   ·   {n} selected across all categories";
        Count.ToolTip = Count.Text;
        Selected.Content = n == 0 ? "Update selected" : $"Update selected ({n})";
        Selected.IsEnabled = !busy && n > 0;
        if (GamesView)
        {
            var updates = SteamCandidates();
            bool advanced = SteamClient?.StoreDetected == true && storeFilter != GameStores.Epic;
            string hint = !advanced ? "Use Update on each game" : storeFilter == "" && visible.Any(x => x.Store == GameStores.Epic && IsGameUpdate(x))
                ? "Steam batches only. Update Epic games individually." : steamOptions.Enabled ? steamStatus : "Direct Steam updates require Advanced mode";
            Count.Text = $"{visible.Count} shown   ·   {hint}";
            Count.ToolTip = Count.Text;
            Selected.Content = advanced ? $"Update Steam games ({updates.Count})" : "Update individually";
            Selected.IsEnabled = !busy && advanced && updates.Count > 0;
        }
        SelectAll.IsEnabled = visible.Any(x => x.Automatic || x.Ready && x.Chosen);
        SelectAll.IsChecked = SelectAll.IsEnabled && visible.All(x => !x.Automatic || x.Chosen);
    }
    void Toggle(object sender, RoutedEventArgs e) => Selection();
    void SelectVisible(object sender, RoutedEventArgs e)
    {
        bool select = SelectAll.IsChecked == true;
        // Selecting leaves optional updates alone. Clearing includes them.
        foreach (var x in visible.Where(x => select ? x.Automatic : x.Ready)) x.Chosen = select;
        Table.Items.Refresh(); Selection();
    }
    void Status(string title, string detail, string action, bool working)
    {
        busy = working;
        if (lastResults != null) lastResults.Retry.IsEnabled = !working;
        GameLink.Visibility = Visibility.Collapsed;
        GamePanel.Visibility = GamesView && !working ? Visibility.Visible : Visibility.Collapsed;
        Hero.Visibility = GamePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        Summary.Text = title; Description.Text = detail; Description.ToolTip = detail;
        Progress.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
        Action.Content = working && installView != null ? "View progress" : action;
        Scan.IsEnabled = !working;
        Action.IsEnabled = !working || installView != null;
        Selection();
    }
    readonly HashSet<string> logIssues = [];
    void Note(string text, bool issue = false)
    {
        var line = $"{DateTime.Now:T}    {(issue ? "Issue • " : "")}{text}";
        log.Insert(0, line);
        if (issue) logIssues.Add(line);
    }
    void Issue(string source, Exception ex, int[]? pages = null) { problems.Add(pages ?? everyPage); Note(source + " • " + ex.Message, true); }
    async Task<bool> Refresh()
    {
        problems.Clear();
        lastSuccess = "";
        Stamp.Text = "Full scan in progress…";
        Status("Scanning for updates", "Checking apps, Windows, drivers, hardware and game libraries…", "Scanning…", true);
        var elapsed = Stopwatch.StartNew();
        var inventory = Scanner.Local();
        var connection = legendary;
        var games = Task.Run(() => GameStores.Scan(connection));
        using var skip = new CancellationTokenSource();
        skipWindows = skip;
        var windows = WindowsSearch();
        void OfferSkip()
        {
            Action.Content = skip.IsCancellationRequested ? "Windows check skipped" : "Skip Windows check";
            Action.IsEnabled = !skip.IsCancellationRequested && !windows.Done;
            if (windows.Done && !skip.IsCancellationRequested) Action.Content = "Scanning…";
        }
        OfferSkip();
        _ = windows.All!.ContinueWith(t =>
        {
            _ = t.Exception;
            if (skipWindows == skip) OfferSkip();
        }, TaskScheduler.FromCurrentSynchronizationContext());
        var catalogTask = Scanner.Catalog();
        List<Entry> local = [];
        try { local = await inventory; } catch (Exception ex) { Issue("Inventory", ex); }
        foreach (var warning in local.Where(x => x.Group == "Warning")) Issue(warning.Name, new Exception(warning.Current), InventoryPages(warning.Name));
        clients = local.Where(x => x.Group == "Client").ToList();
        local.RemoveAll(x => x.Group is "Client" or "Warning");
        var restarting = RestartCheck();
        if (patchHistory?.IsCompleted != false) patchHistory = Task.Run(WindowsUpdates.History);
        var patchNames = DescribePatches(local.ToList(), 10);
        async Task DescribePatches(List<Entry> rows, int seconds)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(skip.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(seconds));
            await KbArticles.Describe(rows, patchHistory, limit.Token);
        }
        var releases = LauncherVersions.Check(local, false);
        OS.Text = local.Find(x => x.Key == "OS")?.Name.Replace("Microsoft ", "") ?? "This PC";
        Status("Checking online sources", "Comparing app versions and looking for Windows and driver updates…", "Scanning…", true);
        OfferSkip();
        bool catalogLoaded = false, windowsChecked = false;
        try
        {
            var catalog = await catalogTask;
            var merged = local.ToList();
            Scanner.Merge(merged, catalog);
            local = merged;
            catalogLoaded = true;
        }
        catch (Exception ex) { Issue("WinGet", ex, appPage); }
        foreach (var error in await Scanner.Publishers(local)) Issue("Publisher", new Exception(error), PublisherPages(error));
        Note($"Direct publisher checks • {local.Count(x => x.PublisherVersion != "")} versions received");
        try { windowsChecked = await AddWindows(local, windows, skip.Token); }
        finally { skipWindows = null; Action.IsEnabled = false; Action.Content = "Scanning…"; }
        // Only a restart clears this, and that closes the app.
        windowsRestart |= await KbArticles.Within(restarting, false, TimeSpan.FromSeconds(5), skip.Token);
        await patchNames;
        await DescribePatches(local.Where(x => x.UpdateId != "").ToList(), 5);
        KeepRestarts(local);
        ApplyLauncherReleases(await releases);
        if (catalogLoaded) Note($"WinGet • {local.Count(x => x.Ready && x.Package != "")} upgrades");
        AddGames(local, await games);
        items = local;
        Note($"Inventory • {items.Count} records in {elapsed.Elapsed.TotalSeconds:N1}s");
        pcTime = DateTime.Now;
        if (installView == null) ShowSummary();
        return windowsChecked;
    }

    async Task<bool> AddWindows(List<Entry> local, WindowsSearches windows, CancellationToken token)
    {
        try
        {
            var wu = await windows.Offers(windowsLimit, token);
            WindowsUpdates.MatchDrivers(wu.Updates, local);
            local.AddRange(wu.Updates);
            int optional = wu.Updates.Count(x => x.Optional);
            Note($"Windows Update • {wu.Updates.Count - optional} applicable updates, {optional} optional");
            if (wu.OptionalProblem != "") Issue("Windows Update optional updates", new Exception(wu.OptionalProblem), windowsPages);
            return true;
        }
        catch (OperationCanceledException) { Issue("Windows Update", new Exception("Check skipped. Scan again to retry."), windowsPages); }
        catch (TimeoutException) { Issue("Windows Update", new Exception("Search timed out. Scan again to retry."), windowsPages); }
        catch (Exception ex) { Issue("Windows Update", ex, windowsPages); }
        return false;
    }

    static string UpdateCount(int count, string kind) => $"{count} {kind} update{(count == 1 ? "" : "s")}";

    void ShowSummary(bool steamOnly = false)
    {
        int n = items.Count(x => x.Automatic && InGroup(x));
        int review = items.Count(x => x.NeedsReview && InGroup(x));
        int games = items.Count(IsGameUpdate), launchers = items.Count(IsLauncherUpdate);
        bool hasStoreUpdates = games + launchers > 0;
        string shortcut = games > 0 ? "View game updates" : "View launcher updates";
        int windows = items.Count(IsWindowsUpdate);
        string breakdown = string.Join("   •   ", new[] { (Count: games, Kind: "game"), (Count: launchers, Kind: "launcher") }
            .Where(x => x.Count > 0).Select(x => $"{x.Count} {x.Kind}{(x.Count == 1 ? "" : "s")}"));
        int issues = GamesView ? GameProblemCount : ProblemCount;
        var when = GamesView ? gameTime : pcTime;
        Stamp.Text = (GamesView ? "Library refresh" : "Full scan") +
            $"   ·   {when:G}" + (issues > 0 ? $"   ·   {issues} issue{(issues == 1 ? "" : "s")} in Activity" : "");
        if (!GamesView && lastSuccess != "") Stamp.Text = lastSuccess + "   ·   " + Stamp.Text;
        if (GamesView) Status("", "", "", false);
        else
        {
            var scope = group == 0 ? "PC" : groups[group];
            bool restart = windowsRestart && (group is 0 or 2 or 3 || blockedGroups.Contains(groups[group])) || items.Any(x => InGroup(x) && x.State == Scanner.RestartRequired);
            string incomplete = (restart && (n > 0 || group == 0 && hasStoreUpdates) ? "Restart required   •   " : "") + (issues > 0 ? "Check incomplete   •   " : "");
            var detail = incomplete + $"{review} manual" + (group == 0 && windows > 0 ? $"   •   {windows} from Windows" : "") +
                (group == 0 && breakdown != "" ? "   •   " + breakdown : "");
            if (n > 0)
                Status($"{n} automatic update{(n == 1 ? "" : "s")}", detail,
                    group == 0 ? $"Update all on PC ({n})" : $"Update {scope} ({n})", false);
            else if (group == 0 && hasStoreUpdates)
                Status("Updates available", detail, shortcut, false);
            else Status(restart ? "Restart Windows to finish updating" : issues > 0 ? "Scan incomplete" : "No automatic updates found", detail,
                review > 0 ? "View manual items" : "Scan again", false);
            if (group == 0 && hasStoreUpdates && n > 0)
            {
                GameLink.Content = $"{shortcut} ({(games > 0 ? games : launchers)})";
                GameLink.Visibility = Visibility.Visible;
            }
        }
        if (steamOnly)
        {
            var labels = TabLabels();
            for (int i = 0; i < labels.Count; i++) ((Button)Tabs.Children[i]).Content = labels[i];
            if (GamesView) GameHeader(countsOnly: true);
            Filter(incremental: true);
        }
        else { Menu(); Filter(); }
    }

    void ViewStoreUpdates(object sender, RoutedEventArgs e)
    {
        bool games = items.Any(IsGameUpdate);
        group = games ? 5 : 0;
        storeFilter = "";
        tab = games ? 1 : LauncherTab;
        Query.Clear();
        ShowSummary();
    }

    async void ScanClick(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (GamesView) { await RefreshGames(); return; }
        await Refresh();
    }

    void ActionClick(object sender, RoutedEventArgs e)
    {
        if (launcherWait != null)
        {
            Action.IsEnabled = false;
            Action.Content = "Stopping…";
            launcherWait.Cancel();
            return;
        }
        if (skipScopes != null) { skipScopes.Cancel(); return; }
        if (skipWindows != null)
        {
            if (windowsSearch?.Done == true) return;
            skipWindows.Cancel();
            Action.IsEnabled = false;
            Action.Content = "Windows check skipped";
            return;
        }
        if (installView != null)
        {
            installView.Show();
            return;
        }
        if (busy || GamesView) return;
        var automatic = items.Where(x => InGroup(x) && x.Automatic).ToList();
        if (automatic.Count > 0) Apply(automatic);
        else if (group == 0 && (items.Any(IsGameUpdate) || items.Any(IsLauncherUpdate))) ViewStoreUpdates(sender, e);
        else if (items.Any(x => InGroup(x) && x.NeedsReview)) { tab = 2; Query.Clear(); Menu(); Filter(); }
        else ScanClick(sender, e);
    }

    void SelectedClick(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (GamesView && SteamClient?.StoreDetected == true && storeFilter != GameStores.Epic) ChooseSteamUpdates(SteamCandidates());
        else if (GamesView) return;
        else Apply(items.Where(x => x.Chosen && x.Ready).ToList());
    }

    async void ManageAccounts()
    {
        if (busy) return;
        bool refresh = Accounts();
        if (refresh && !busy) await RefreshGames();
    }

    async Task RefreshGames()
    {
        Status("Refreshing games", "Reading launcher versions and game manifests…", "Scanning…", true);
        var connection = legendary;
        var releases = LauncherVersions.Check(items, true);
        var games = await Task.Run(() => GameStores.Scan(connection));
        ApplyLauncherReleases(await releases);
        ReplaceGames(games);
    }

    void ReplaceGames(List<Entry> games)
    {
        items.RemoveAll(x => x.Group == "Games");
        AddGames(items, games);
        ShowSummary();
    }
    void UpdateRow(object sender, RoutedEventArgs e)
    {
        if (!busy && sender is Button { DataContext: Entry { Ready: true } item } && items.Contains(item))
            Apply([item]);
    }
    bool installing => installView != null;
    async void Apply(List<Entry> batch, Window? retryFrom = null)
    {
        if (busy || batch.Count == 0 || batch.Any(x => !x.Ready)) return;
        if (batch.Count == 1) batch[0].InstallScope = "";
        bool autoDefer;
        retryFrom?.Hide();
        try
        {
            bool photoOnly = batch.Count == 1 && InstallerCompatibility.PhotoCraft(batch[0]);
            if (!capture && (batch.Count > 1 || photoOnly) && batch.Any(x => x.UpdateId == ""))
            {
                using var skip = new CancellationTokenSource();
                skipScopes = skip;
                Status("Checking update permissions", "Identifying administrator and user installations…", "Checking…", true);
                try
                {
                    Action.IsEnabled = true;
                    Action.Content = "Cancel check";
                    await Scanner.CheckScopes(batch, skip.Token);
                }
                catch (Exception) when (skip.IsCancellationRequested)
                {
                    Note("Update permission check canceled.");
                    return;
                }
                catch (Exception ex)
                {
                    Note("Update permissions • " + ex.Message, true);
                    // Unknown scopes stay disabled. Independent Windows offers remain eligible.
                }
                finally { skipScopes = null; if (IsLoaded) ShowSummary(); }
                if (skip.IsCancellationRequested || !IsLoaded) return;
                if (photoOnly && batch[0].InstallScope != "machine")
                {
                    Dialog("Check PhotoCraft installation", PanelText(InstallerCompatibility.PhotoCraftScopeAdvice(batch[0])));
                    return;
                }
            }
            batch = batch.OrderByDescending(x => x.NeedsAdmin).ThenBy(x => x.UpdateId != "").ToList();
            if (!capture && NeedsInstallerCheck(batch))
            {
                Status("Checking for active installers", "Looking for earlier WinGet installations…", "Checking…", true);
                try { if (!await CheckActiveInstallers(() => CompetingInstaller.Probe(0))) return; }
                finally { if (IsLoaded) ShowSummary(); }
                if (!IsLoaded) return;
            }
            if (!ConfirmUpdates(batch, out autoDefer)) return;
            retryFrom?.Close();
            retryFrom = null;
        }
        finally
        {
            if (IsLoaded && retryFrom != null && OwnedWindows.Cast<Window>().Contains(retryFrom))
            {
                retryFrom.Show();
                retryFrom.Activate();
            }
        }
        if (capture) return;
        using var session = new BatchSession(batch);
        await RunUpdates(batch, session.Install, Scanner.Catalog, session, autoDefer: autoDefer);
    }

    enum InstallerChoice { Cancel, Recheck, Continue }

    static bool EligibleUserUpdate(Entry item) => item.InstallScope == "user" && !InstallerCompatibility.PhotoCraft(item);
    static bool NeedsInstallerCheck(List<Entry> batch) => batch.Any(x => x.Package != "" && x.UpdateId == "" &&
        (x.NeedsAdmin || EligibleUserUpdate(x) || batch.Count == 1 && !InstallerCompatibility.PhotoCraft(x)));

    async Task<bool> CheckActiveInstallers(Func<Task<CompetingInstaller?>> probe)
    {
        while (IsLoaded)
        {
            CompetingInstaller? other;
            try { other = await probe().WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                Note("Couldn’t check for active installers. Check for unfinished updates before continuing.", true);
                return IsLoaded && Dialog("Installer check unavailable", PanelText(
                    "Check for unfinished installations before continuing. Another installer may delay your updates."), "Continue");
            }
            if (!IsLoaded) return false;
            if (other == null) return true;
            Note("Active installer • " + other.Detail);
            var choice = InstallerWarning(other);
            if (choice != InstallerChoice.Recheck) return choice == InstallerChoice.Continue;
        }
        return false;
    }

    InstallerChoice InstallerWarning(CompetingInstaller other)
    {
        var body = new StackPanel();
        if (other.Product != "") body.Children.Add(PanelText(other.Product + " installer"));
        body.Children.Add(PanelText(other.Detail));
        body.Children.Add(PanelText("This may be left over from an earlier update. WinGet may wait until it finishes. " +
            "Check for prompts and let it finish before starting more updates."));
        var hint = PanelText(other.CanReveal ? "" : "No installer window is available. Setup may be running silently.");
        if (other.CanReveal)
        {
            hint.Visibility = Visibility.Collapsed;
            var show = Btn("Show installer", () =>
            {
                if (other.Reveal()) { hint.Visibility = Visibility.Collapsed; return; }
                hint.Text = "Use Alt+Tab or the taskbar to look for the installer, or check again if it has finished.";
                hint.Visibility = Visibility.Visible;
            });
            show.HorizontalAlignment = HorizontalAlignment.Left;
            show.Margin = new Thickness(0, 0, 0, 10);
            body.Children.Add(show);
        }
        body.Children.Add(hint);
        var choice = InstallerChoice.Cancel;
        Button? proceed = null;
        proceed = Btn("Continue anyway", () =>
        {
            choice = InstallerChoice.Continue;
            Window.GetWindow(proceed!)!.DialogResult = false;
        });
        return Dialog("Another installer is running", body, "Check again", alternate: proceed)
            ? InstallerChoice.Recheck : choice;
    }

    bool ConfirmUpdates(List<Entry> batch) => ConfirmUpdates(batch, out _);
    bool ConfirmUpdates(List<Entry> batch, out bool autoDefer)
    {
        autoDefer = false;
        string caution = "Save your work first. Installers may close apps, require a restart or need a new license." +
            (lastResults == null ? "" : "\nStarting this update will replace the previous results window. Its summary stays in Activity.");
        static string DescriptionOf(Entry x) => $"{x.Name}{(x.Optional ? "   •   Optional" : "")}   •   {x.Installed} → {x.VersionText(x.Target)}\n{(x.Package != "" ? x.Package : x.Source.Split('\n')[0])}" +
            (InstallerCompatibility.PhotoCraft(x) ? "\n" + (x.InstallScope == "machine" ?
                "Keep PhotoCraft installed for everyone on this PC." : InstallerCompatibility.PhotoCraftScopeAdvice(x)) : "") +
            (RunningApplications.NoLocation(x) ? "\n" + RunningApplications.Unchecked : "");
        if (batch.Count == 1)
            return Dialog("Confirm updates", PanelText(caution + "\n\n" + DescriptionOf(batch[0]) +
                (batch[0].NeedsAdmin ? "\nAdministrator approval required." : "")), "Install update");

        var body = new StackPanel();
        var message = new StackPanel();
        var headline = new TextBlock { FontWeight = FontWeights.SemiBold, Foreground = ColorOf("#834509") };
        var detail = PanelText("");
        detail.Margin = new Thickness(0, 4, 0, 0);
        message.Children.Add(headline);
        message.Children.Add(detail);
        var warning = new Border
        {
            Child = message,
            Background = ColorOf("#FFF5E6"),
            BorderBrush = ColorOf("#F5D4A3"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var selected = new HashSet<Entry>();
        Button? install = null;
        void Sync()
        {
            int admin = selected.Count(x => x.NeedsAdmin);
            headline.Text = admin > 0 ? "One Windows approval for this batch" : "No administrator updates selected";
            detail.Text = (admin > 0
                ? $"Cereal PC Updater will request administrator approval only once. This covers {admin} {(admin == 1 ? "update" : "updates")} marked Administrator. Declining skips those updates."
                : "Cereal PC Updater won’t request administrator approval.") + " Individual installers may still show prompts.";
            if (install == null) return;
            install.Content = $"Install {selected.Count}";
            install.IsEnabled = selected.Count > 0;
        }
        body.Children.Add(PanelText(caution));
        var defer = new CheckBox
        {
            Content = "Skip and continue when apps are in use",
            FontWeight = FontWeights.SemiBold, IsChecked = true,
            Margin = new Thickness(0, 4, 0, 4)
        };
        if (batch.Any(x => x.Package != ""))
        {
            body.Children.Add(defer);
            body.Children.Add(PanelText("Check skipped apps again at the end and update them if closed. Uncheck to decide for each running app."));
        }
        foreach (var group in batch.GroupBy(x => x.NeedsAdmin ? "Administrator" : EligibleUserUpdate(x) ? "Your account" : "Will be skipped"))
        {
            bool eligible = group.Key != "Will be skipped";
            var all = new CheckBox
            {
                Content = $"{group.Key} ({group.Count()})",
                IsEnabled = eligible,
                IsChecked = eligible,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 5, 0, 8)
            };
            body.Children.Add(all);
            if (!eligible) body.Children.Add(PanelText("WinGet couldn’t confirm a compatible installation scope. Scan again or check the publisher’s instructions."));
            var boxes = new List<CheckBox>();
            foreach (var entry in group)
            {
                var label = PanelText(DescriptionOf(entry));
                label.FontSize = 13;
                label.Margin = new Thickness(0, 0, 0, 8);
                label.MaxWidth = 405;
                var box = new CheckBox { Content = label, IsEnabled = eligible, IsChecked = eligible, Margin = new Thickness(20, 0, 0, 0) };
                if (eligible) selected.Add(entry);
                boxes.Add(box);
                body.Children.Add(box);
                box.Checked += (_, _) => { selected.Add(entry); all.IsChecked = boxes.All(b => b.IsChecked == true); Sync(); };
                box.Unchecked += (_, _) => { selected.Remove(entry); all.IsChecked = false; Sync(); };
            }
            all.Click += (_, _) =>
            {
                bool value = all.IsChecked == true;
                foreach (var box in boxes) box.IsChecked = value;
            };
        }
        if (!Dialog("Confirm updates", body, "Install", warning, b => { install = b; Sync(); })) return false;
        batch.RemoveAll(x => !selected.Contains(x));
        autoDefer = batch.Count > 1 && defer.IsChecked == true;
        return batch.Count > 0;
    }

    async Task RunUpdates(List<Entry> batch, Func<Entry, InstallProgress, Task<bool>> install, Func<Task<string>> readVersions,
        BatchSession? session = null, Func<Entry, CancellationToken, Task<AppDecision>>? prepare = null,
        bool autoDefer = true, Func<Entry, AppConflict?>? detectConflict = null, bool nativeWsl = false)
    {
        if (nativeWsl && (batch.Count != 1 || !Scanner.CanUpdateWsl(batch[0]) || session != null))
            throw new InvalidOperationException("Native WSL updates must run separately.");
        using var lifetime = tracking = new CancellationTokenSource();
        lastResults?.Window.Close();
        var view = installView = new InstallProgressView(this, batch, nativeWsl);
        lastSuccess = "";
        stopAfterCurrent = false;
        var succeeded = new List<Entry>();
        var queue = new List<Entry>(batch);
        var deferred = new HashSet<Entry>();
        var sinceDeferral = new Stopwatch();
        bool blocked = false, initiated = false, uncertainInstaller = false, triedWindows = false, restartReported = false;
        var restart = new HashSet<Entry>();
        void Review(Entry item, string reason)
        {
            Scanner.Unconfirmed(item, reason);
            view.Problem(item, "Check version", reason);
        }
        void AwaitRestart(Entry item)
        {
            Scanner.AwaitRestart(item);
            if (item.UpdateId == "")
                item.OtherCopies = [.. items.Where(x => x != item && x.Group == item.Group && x.Package == item.Package && x.Key != item.Key).Select(x => x.Key)];
            awaitingRestart.Add(item);
            view.Problem(item, Scanner.RestartRequired, "Restart Windows to finish installing.");
        }
        try
        {
            for (int i = 0; i < queue.Count; i++)
            {
                var entry = queue[i];
                bool retry = i >= batch.Count;
                view.Start(entry, retry, deferred.Count);
                bool dispatched = false, scopedWinGet = false;
                try
                {
                    if (entry.Package != "" && (session?.Available(entry) ?? true))
                    {
                        bool automatic = view.Batch && autoDefer && (!capture || detectConflict != null);
                        if (automatic)
                        {
                            // Give the final conflict time to clear even when no
                            // other installer ran. Share one grace period per batch.
                            if (retry && sinceDeferral.IsRunning)
                            {
                                var grace = capture ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(10);
                                while (sinceDeferral.Elapsed < grace)
                                {
                                    view.RecheckIn(grace - sinceDeferral.Elapsed);
                                    await Task.Delay(capture ? 50 : 1000, lifetime.Token);
                                }
                                await view.Decision;
                                lifetime.Token.ThrowIfCancellationRequested();
                                sinceDeferral.Stop();
                            }
                            view.Checking(entry, "Checking running apps");
                            var conflict = await Task.Run(() => detectConflict != null ? detectConflict(entry) :
                                RunningApplications.Conflict(entry), lifetime.Token);
                            await view.Decision;
                            lifetime.Token.ThrowIfCancellationRequested();
                            if (conflict != null)
                            {
                                bool later = !retry && !stopAfterCurrent;
                                if (session != null) await session.Skip(entry, retryLater: later);
                                if (later)
                                {
                                    deferred.Add(entry);
                                    queue.Add(entry);
                                    view.Defer(entry, conflict.Message);
                                    sinceDeferral.Restart();
                                }
                                else view.Problem(entry, "Skipped", conflict.Message + " Retry when ready.", retryable: true);
                                Note($"{(later ? "Deferred" : "Skipped")} • {conflict.Message}");
                                await view.Decision;
                                if (!stopAfterCurrent) continue;
                                foreach (var remaining in queue.Skip(i + 1))
                                    view.Problem(remaining, "Skipped", "Queue stopped.", retryable: true, voluntary: true);
                                break;
                            }
                            if (retry) view.ReopenReminder = true;
                        }
                        var decision = prepare != null ? await prepare(entry, lifetime.Token) :
                            capture || automatic ? AppDecision.Proceed : await PrepareApplication(entry, view, lifetime.Token);
                        await view.Decision;
                        lifetime.Token.ThrowIfCancellationRequested();
                        if (decision != AppDecision.Proceed)
                        {
                            stopAfterCurrent |= decision == AppDecision.Cancel;
                            if (!stopAfterCurrent && session != null) await session.Skip(entry);
                            var reason = decision == AppDecision.Cancel ? "Canceled before installation." : "You chose to skip this app.";
                            view.Problem(entry, "Skipped", reason, retryable: true, voluntary: true);
                            Note($"Skipped • {entry.Name} • {reason}");
                            if (!stopAfterCurrent) continue;
                            var stopped = decision == AppDecision.Cancel ? "Queue canceled." : "Queue stopped.";
                            foreach (var remaining in queue.Skip(i + 1))
                                view.Problem(remaining, "Skipped", stopped, retryable: true, voluntary: true);
                            break;
                        }
                    }
                    scopedWinGet = !nativeWsl && entry.UpdateId == "" && entry.InstallScope is "machine" or "user";
                    dispatched = true;
                    // A Windows search from before this installation is out of date, even if verification never runs.
                    // So is a restart check that is still running.
                    if (entry.UpdateId != "")
                    {
                        outdatedSearch = windowsSearch;
                        restartCheck = null;
                        triedWindows = true;
                    }
                    try
                    {
                        if (await InstallOne(entry, view, install)) restart.Add(entry);
                    }
                    catch (RestartInitiatedException)
                    {
                        initiated = true;
                        restart.Add(entry);
                    }
                    succeeded.Add(entry);
                    view.Installed(entry);
                    Note(nativeWsl ? "wsl --update completed." : $"Installer completed • {entry.Name} {entry.VersionText(entry.Target)}");
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    uncertainInstaller = dispatched;
                    if (dispatched) Review(entry, "Tracking stopped. The installer may still be running. Check before retrying.");
                    else view.Problem(entry, "Skipped", "Stopped before installation.", retryable: true, voluntary: true);
                    Note($"Stopped waiting • {entry.Name}");
                }
                catch (InstallationUnknownException ex)
                {
                    uncertainInstaller = true;
                    stopAfterCurrent = true;
                    Review(entry, ex.Message);
                    Note($"Unconfirmed • {entry.Name} • {ex.Message}", true);
                }
                catch (BatchSkippedException ex)
                {
                    view.Problem(entry, "Skipped", ex.Message, retryable: ex.Voluntary || entry.NeedsAdmin, voluntary: ex.Voluntary);
                    Note($"Skipped • {entry.Name} • {ex.Message}");
                }
                catch (RestartBeforeInstallException ex)
                {
                    blocked = windowsRestart = true;
                    blockedGroups.Add(entry.Group);
                    view.Problem(entry, "Skipped", ex.Message);
                    Note($"Restart needed • {entry.Name} • {ex.Message}");
                }
                catch (Exception ex)
                {
                    if (!dispatched && session != null) await session.Skip(entry);
                    var explanation = nativeWsl && dispatched ? "WSL’s update command failed. Run wsl --version in Windows Terminal to check the installed release. See Activity for details." :
                        ex is BatchInstallException helper ? helper.Explanation :
                        await Task.Run(() => UpdateErrors.Explain(entry, ex.Message));
                    // Single-app confirmation normally drops --scope. PhotoCraft
                    // always needs machine scope, even when updated on its own.
                    bool retrySingle = scopedWinGet && !InstallerCompatibility.PhotoCraft(entry) && UpdateErrors.NoMatch(ex.Message);
                    if (retrySingle)
                        explanation = "WinGet found no match with the batch installation settings. Try updating this app individually so WinGet can detect the installation.";
                    bool incompatible = !nativeWsl && dispatched && entry.Package != "" && entry.UpdateId == "" &&
                        !retrySingle && UpdateErrors.NeedsManualReview(ex.Message);
                    if (!nativeWsl && entry.Package == "Microsoft.WSL" && !explanation.Contains("Update with WSL"))
                        explanation += " " + InstallerCompatibility.Advice(entry.Package);
                    if (incompatible) InstallerCompatibility.Manual(entry, explanation);
                    view.Problem(entry, "Failed", explanation, retryable: !incompatible);
                    Note($"Failed • {entry.Name} • {explanation}\n{ex.Message}", true);
                }
                await view.Decision;
                if (!blocked && !initiated && !stopAfterCurrent) continue;
                foreach (var remaining in queue.Skip(i + 1))
                    view.Problem(remaining, "Skipped", blocked || initiated ? "Restart Windows before continuing." : "Queue stopped.",
                        retryable: !uncertainInstaller && !blocked && !initiated, voluntary: !blocked && !initiated);
                break;
            }

            session?.Dispose();
            // A failed update can need a restart too.
            if (triedWindows) restartReported = await KbArticles.Within(RestartCheck(), false, TimeSpan.FromSeconds(5), lifetime.Token);
            windowsRestart |= restartReported;
            if (succeeded.Count == 0) return;
            view.Verify(succeeded);
            Status("Checking installed versions", "Verifying updated apps and Windows offers…", "View progress", true);
            foreach (var item in restart)
            {
                AwaitRestart(item);
                if (item.UpdateId != "") windowsRestart = true;
            }
            var pending = succeeded.Except(restart).ToList();
            if (initiated || lifetime.IsCancellationRequested)
            {
                foreach (var item in pending) Review(item, "Verification interrupted. Scan again.");
                return;
            }
            var apps = pending.Where(x => x.UpdateId == "").ToList();
            if (nativeWsl && apps.Count == 1)
            {
                var item = apps[0];
                string report = "";
                try { report = await WaitForOperation(readVersions(), lifetime.Token); }
                catch (Exception ex) { Note("WSL verification • " + ex.Message, true); }
                if (Scanner.VerifyWsl(item, report))
                {
                    view.Verified(item);
                    Note($"Verified WSL {item.Current} with wsl --version.");
                }
                else Review(item, "Couldn’t confirm the WSL upgrade. Run wsl --version in Windows Terminal and scan again.");
                return;
            }
            if (apps.Count > 0)
            {
                var check = Stopwatch.StartNew();
                List<Entry> installed = [];
                bool loaded = false;
                try
                {
                    Scanner.Merge(installed, await WaitForOperation(readVersions(), lifetime.Token));
                    loaded = true;
                }
                catch (Exception ex) { Note("App verification • " + ex.Message, true); }
                var confirmed = new List<Entry>();
                foreach (var app in apps)
                {
                    if (!loaded) Review(app, "Couldn’t read the catalog. Scan again to verify.");
                    else if (Scanner.Verify([app], installed) == 1)
                    {
                        view.Verified(app);
                        confirmed.Add(app);
                    }
                    else view.Problem(app, "Check version", "The installer finished. Scan again to confirm the installed version.");
                }
                Note($"WinGet verified {confirmed.Count} of {apps.Count} versions in {check.Elapsed.TotalSeconds:N1}s.");
                if (!lifetime.IsCancellationRequested && confirmed.Count > 0)
                {
                    try { ApplyLauncherReleases(await WaitForOperation(LauncherVersions.Check(confirmed, true), lifetime.Token)); }
                    catch (Exception ex) { Note("Launcher verification • " + ex.Message, true); }
                }
            }
            var patches = pending.Where(x => x.UpdateId != "").ToList();
            if (patches.Count > 0)
            {
                var unconfirmed = await VerifyWindows(patches, lifetime.Token);
                // Windows can ask for the restart a little later.
                if (!restartReported) restartReported = await KbArticles.Within(RestartCheck(), false, TimeSpan.FromSeconds(5), lifetime.Token);
                windowsRestart |= restartReported;
                foreach (var update in patches)
                {
                    if (unconfirmed.TryGetValue(update, out var reason))
                    {
                        if (reason == StillListed && (restartReported || restart.Any(x => x.UpdateId != "")) && !lifetime.IsCancellationRequested)
                        {
                            AwaitRestart(update);
                            restart.Add(update);
                            Note($"Restart needed • {update.Name} • {reason}");
                            continue;
                        }
                        Review(update, reason);
                        Note($"Unconfirmed • {update.Name} • {reason}", true);
                        continue;
                    }
                    items.Remove(update);
                    view.Verified(update);
                }
            }
        }
        catch (Exception ex)
        {
            Note("Update verification • " + ex.Message, true);
            foreach (var entry in succeeded.Except(restart)) Review(entry, "Verification failed. Scan again to check this update.");
        }
        finally
        {
            await view.Decision;
            tracking = null;
            installView = null;
            lastResults = view;
            view.Finish(blocked || restart.Count > 0, uncertainInstaller);
            ShowSummary();
        }
    }
    const string StillListed = "Windows reported success but still lists this update. Restart Windows, then scan again.";
    // A driver install can drop the network, and Windows can list an installed update a little longer.
    // Returns the updates that stay unconfirmed, with the reason.
    async Task<Dictionary<Entry, string>> VerifyWindows(List<Entry> patches, CancellationToken token)
    {
        const string unknown = "Windows Update could not confirm the result. Scan again.";
        var open = patches.ToDictionary(x => x, _ => unknown);
        try
        {
            // A search from before the installation can't confirm it.
            outdatedSearch = windowsSearch;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    var search = WindowsSearch(open.Keys.Any(x => x.Optional));
                    var offers = await search.Offers(windowsLimit, token);
                    foreach (var update in open.Keys.ToList())
                    {
                        // The ID is followed by the revision. A newer revision still needs installing.
                        var offer = offers.Updates.Find(x => x.UpdateId.Split('.')[0] == update.UpdateId.Split('.')[0]);
                        if (offer != null)
                            open[update] = offer.UpdateId == update.UpdateId
                                ? StillListed
                                : "Windows now offers another revision of this update. Scan again.";
                        else if (update.Optional && offers.OptionalProblem != "")
                            open[update] = unknown;
                        else open.Remove(update);
                    }
                    if (token.IsCancellationRequested)
                    {
                        Note("Windows verification • Stopped waiting.");
                        return open;
                    }
                    if (offers.OptionalProblem != "") Note("Windows verification • " + offers.OptionalProblem);
                    // A search that outlasted its limit can't be repeated until it ends.
                    if (!search.Done)
                    {
                        // One early listing doesn't show that an update is waiting for a restart.
                        foreach (var update in open.Keys.Where(x => open[x] == StillListed).ToList()) open[update] = unknown;
                        return open;
                    }
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or TimeoutException))
                {
                    Note("Windows verification • " + ex.Message);
                    // An earlier answer may no longer be true.
                    foreach (var update in open.Keys.ToList()) open[update] = unknown;
                }
                if (open.Count == 0 || attempt == windowsRetries.Length) return open;
                Note($"Windows verification • checking again in {windowsRetries[attempt].TotalSeconds:N0}s");
                await Task.Delay(windowsRetries[attempt], token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            Note("Windows verification • " + (token.IsCancellationRequested ? "Stopped waiting." : ex.Message));
            foreach (var update in open.Keys.ToList()) open[update] = unknown;
            return open;
        }
    }
    static TextBlock PanelText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 22, Margin = new Thickness(0, 0, 8, 12), Foreground = ColorOf("#495976") };
    // Children are added in visual order so keyboards and screen readers follow it. Only fill stretches.
    internal static Grid TopToBottom(double margin, UIElement fill, params UIElement?[] elements)
    {
        var layout = new Grid { Margin = new Thickness(margin) };
        foreach (var element in elements.OfType<UIElement>())
        {
            layout.RowDefinitions.Add(new RowDefinition { Height = element == fill ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow(element, layout.RowDefinitions.Count - 1);
            layout.Children.Add(element);
        }
        return layout;
    }
    // Selectable, so lines can be copied into a problem report.
    RichTextBox ActivityText()
    {
        var document = new System.Windows.Documents.FlowDocument { PagePadding = new Thickness(0), FontFamily = FontFamily, FontSize = 14, TextAlignment = TextAlignment.Left };
        foreach (var line in log)
        {
            bool issue = logIssues.Contains(line);
            document.Blocks.Add(new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(line))
            {
                Margin = new Thickness(0, 0, 0, 16),
                Foreground = ColorOf(issue ? "#B42318" : "#495976"),
                FontWeight = issue ? FontWeights.SemiBold : FontWeights.Normal
            });
        }
        var text = new RichTextBox(document)
        {
            IsReadOnly = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = ColorOf("#495976"),
            Margin = new Thickness(0, 0, 8, 12)
        };
        System.Windows.Automation.AutomationProperties.SetName(text, "Activity");
        return text;
    }
    bool Dialog(string title, UIElement body, string? confirm = null, UIElement? warning = null, Action<Button>? configure = null, Window? owner = null, Button? alternate = null, string cancelLabel = "Cancel", UIElement? consent = null)
    {
        var win = new Window
        {
            Owner = owner ?? this,
            Title = title,
            Width = 555,
            SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Clamp(ActualHeight - 30, 260, 650),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = Brushes.White,
            Foreground = ColorOf("#19233B"),
            FontFamily = FontFamily,
            FontSize = 14,
            Resources = Resources
        };
        var head = PanelText(title); head.Foreground = ColorOf("#19233B"); head.FontSize = 22; head.LineHeight = 32; head.FontWeight = FontWeights.Bold;
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = Btn(confirm == null ? "Close" : cancelLabel, () => win.DialogResult = false);
        cancel.IsCancel = true;
        footer.Children.Add(cancel);
        if (alternate != null) footer.Children.Add(alternate);
        if (confirm != null)
        {
            var b = Btn(confirm, () => win.DialogResult = true, true);
            b.IsDefault = title == "Confirm updates";
            configure?.Invoke(b);
            footer.Children.Add(b);
        }
        // A text box scrolls itself. Nesting it would swallow the mouse wheel.
        var scroll = body is System.Windows.Controls.Primitives.TextBoxBase ? body : new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        // Consent stays visible above the buttons when the text has to scroll.
        var layout = TopToBottom(26, scroll, head, warning, scroll, consent, footer);
        foreach (Button button in footer.Children)
        {
            button.Margin = new Thickness(button == cancel ? 0 : 10, 6, 0, 0);
            if (alternate != null) button.Padding = new Thickness(9, 10, 9, 10);
        }
        win.Content = new Grid { Background = Brushes.White, Children = { layout } };
        return win.ShowDialog() == true;
    }
    void Open(string path, string? argument = null)
    {
        try
        {
            var start = new ProcessStartInfo(path) { UseShellExecute = true };
            if (argument != null) start.ArgumentList.Add(argument);
            Process.Start(start);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
    }
    bool Accounts()
    {
        var panel = new StackPanel();
        panel.Children.Add(PanelText("Sign in through the launchers and let them refresh first. Return here when ready. Steam’s local queue, Epic’s manifests and Epic’s log are read locally. You can skip sign-in."));
        var checks = AccountRows(panel);
        var connection = EpicConnection(panel);
        checks.Tick += (_, _) => connection();
        try { return Dialog("Account sign-in", panel, "Refresh games"); }
        finally { checks.Stop(); }
    }
    void Activity() => Dialog("Activity this session", ActivityText());
    void Coverage() => Dialog("Scan coverage", PanelText(
        "Update   •   An installable version was listed by WinGet or Windows Update. Overview covers the whole PC. Category buttons cover that category, including filtered rows. Selected updates can span categories.\n\n" +
        "Checked   •   No newer release was reported by the matched source. This does not guarantee the latest release.\n\n" +
        "Review   •   A publisher lists a newer build or the installed version is uncertain. Check the app’s own updater. The Manual tab lists these with optional Windows updates.\n\n" +
        "Optional   •   Windows returned this update only when asked for optional ones. Update all leaves it out. Install it from its own row or select it.\n\n" +
        "Restart required   •   The update installed and Windows needs a restart to finish. The status stays after another scan until you restart.\n\n" +
        "View KB   •   Opens the Microsoft Support article for a Windows update. It is hidden when Microsoft has no article for that number.\n\n" +
        "Inventory   •   Local record only. Windows Update searches the PC for applicable patches, drivers and firmware. Offers appear as separate rows. Check the manufacturer for other BIOS and driver releases.\n\n" +
        "Games   •   Xbox uses the public Microsoft Store listing. Ubisoft Connect uses publisher metadata and downloaded patches. Steam components can have content updates with the same build number. Startup checks the Steam client against Valve’s stable release. Game update flags are local. Open Steam before refreshing. Epic reads classic and EGLv2 installations and recent launcher checks. Legendary can compare unmatched games. Steam Update asks to enable Advanced Steam Integration and queues the selected game. Epic Update only tries the selected game’s launcher button. Update and play may launch the game. PC updates exclude games.\n\n" +
        "Direct stable feeds cover supported Chrome, Firefox, PowerShell, PowerToys, GitHub CLI and uv installations. Windows 11 GeForce checks use NVIDIA Game Ready releases for exact model matches. Supported ASRock boards are checked against ASRock BIOS listings. WinGet uses a community catalog. Double-click a row for sources."));
    void OpenRow(object sender, MouseButtonEventArgs e)
    {
        for (var element = e.OriginalSource as Visual; element != null && element != Table; element = VisualTreeHelper.GetParent(element) as Visual)
            if (element is System.Windows.Controls.Primitives.ButtonBase) return;
        if (ItemsControl.ContainerFromElement(Table, e.OriginalSource as DependencyObject) is DataGridRow row && row.Item is Entry item) Show(item);
    }
    void OpenArticle(object sender, RoutedEventArgs e) => Open(((Entry)((Button)sender).DataContext).Help);
    void Details(object sender, RoutedEventArgs e) => Show((Entry)((Button)sender).DataContext);
    async void UpdateWithWsl(Entry item)
    {
        if (busy || capture || !items.Contains(item) || !Scanner.CanUpdateWsl(item)) return;
        if (!Dialog("Update with WSL", PanelText(
            "Save your Linux and Docker work first. Windows will run wsl.exe --update for the latest WSL release. " +
            "The version may differ from WinGet’s offer. Windows may request approval. This does not update packages inside your Linux distributions."),
            "Update with WSL")) return;
        Status("Checking for active installers", "Looking for earlier WinGet installations…", "Checking…", true);
        try { if (!await CheckActiveInstallers(() => CompetingInstaller.Probe(0))) return; }
        finally { if (IsLoaded) ShowSummary(); }
        if (!IsLoaded) return;
        await RunUpdates([item], Scanner.UpdateWsl, Scanner.WslVersion, nativeWsl: true);
    }

    void Show(Entry x)
    {
        var panel = new StackPanel();
        string release = x.Group == "Games" || x.ClientRelease != null ? "" : $"\nPublisher release     {(x.PublisherVersion == "" ? "—" : x.PublisherVersion)}";
        string windows = Nvidia.DriverNumber(x, x.Current) == null ? "" : $"\nWindows driver version     {x.Current}";
        string available = x.Ready && x.PublisherVersion == "" ? "Available" : x.ClientRelease?.Label ?? "Available";
        panel.Children.Add(PanelText($"{x.Name}\n{x.Group}   •   {x.Subtitle}\nStatus     {x.DisplayState}\n\nInstalled     {x.Installed}{windows}\n{available}     {x.Latest}{release}\n\n{x.Source}\n{x.Key}"));
        if (x.Optional && x.Ready) panel.Children.Add(PanelText("Windows offers this as an optional update. Update all leaves it out. Install it if you need what it fixes."));
        if (x.ClientRelease != null)
            panel.Children.Add(Btn(LauncherVersions.Xbox(x) ? "Open Microsoft Store" : "Open Ubisoft Connect", () => OpenPublisher(x)));
        if (x.StoreDetected)
        {
            if (x.Store == GameStores.Epic && !x.IsClient)
                panel.Children.Add(PanelText($"In the Epic library, search for “{x.Name}” to review this title."));
            panel.Children.Add(Btn(x.StoreButton, () => LaunchStore(x)));
        }
        if (x.LauncherInstaller) panel.Children.Add(PanelText("Launcher packages are excluded from automatic updates."));
        if (x.Help != "") panel.Children.Add(Btn(x.HasArticle ? x.ArticleName : x.Key == "BIOS" ? "View BIOS at ASRock" : "View release at NVIDIA", () => Open(x.Help)));
        if (x.Package.StartsWith("Google.Chrome")) panel.Children.Add(Btn("Open Chrome update instructions", () => Open("https://support.google.com/chrome/answer/95414")));
        if (x.Group is "Windows" or "Drivers" or "Hardware") panel.Children.Add(Btn("Open Windows Update", () => Open("ms-settings:windowsupdate")));
        bool canInstall = x.Ready && !busy;
        bool canRequest = !busy && GameUpdates.Eligible(x);
        if (InstallerCompatibility.Instructions(x.Package) is { } url)
            panel.Children.Add(Btn("Publisher instructions", () => Open(url)));
        bool useWsl = false;
        if (!busy && Scanner.CanUpdateWsl(x))
        {
            var wsl = Btn("Update with WSL", () =>
            {
                useWsl = true;
                Window.GetWindow(panel).DialogResult = false;
            });
            wsl.Margin = new Thickness(0, 8, 0, 0);
            panel.Children.Add(wsl);
        }
        if (!Dialog("Item details", panel, canInstall ? "Update" : canRequest ? x.GameButton : null))
        {
            if (useWsl) UpdateWithWsl(x);
            return;
        }
        if (canRequest) UpdateGame(x);
        else if (canInstall) Apply([x]);
    }
}
