using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;

namespace ComputerUpdater;

public partial class MainWindow
{
    void AgreementTests(Action<FrameworkElement> captureView)
    {
        static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) yield return match;
                foreach (var nested in Find<T>(child)) yield return nested;
            }
        }
        var dir = System.IO.Directory.CreateTempSubdirectory("UpdaterAgreement-");
        string path = System.IO.Path.Combine(dir.FullName, "nested", "agreement.json");
        try
        {
            // Returns the result, or fails if the prompt appears when it should not.
            bool Ask(bool agree, bool expected = true)
            {
                bool shown = false, valid = false;
                var pending = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    var win = OwnedWindows.Cast<Window>().SingleOrDefault(x => x.Title == AgreementTitle);
                    if (win == null) return;
                    shown = true;
                    try
                    {
                        var box = Find<CheckBox>(win).Single();
                        var go = Find<Button>(win).Single(x => Equals(x.Content, "Agree and continue"));
                        void Toggle() => ((System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.CheckBoxAutomationPeer(box)).Toggle();
                        valid = box.IsChecked == false && !go.IsEnabled && !go.IsDefault;
                        Toggle();
                        valid &= go.IsEnabled;
                        if (agree) { captureView((FrameworkElement)win.Content); go.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); return; }
                        Toggle();
                        valid &= !go.IsEnabled;
                    }
                    catch { valid = false; }
                    win.Close();
                }));
                bool result = ConfirmAgreement(path);
                pending.Abort();
                if (shown != expected || shown && !valid) throw new Exception("Agreement prompt failed");
                return result;
            }
            if (Ask(false) || System.IO.File.Exists(path)) throw new Exception("Declined agreement was accepted");
            if (!Ask(true) || !UserAgreement.Accepted(path)) throw new Exception("Agreement was not saved");
            if (!Ask(true, expected: false)) throw new Exception("Saved agreement was ignored");
            foreach (var stale in new[] { "{\"Version\":0}", "null", "broken" })
            {
                System.IO.File.WriteAllText(path, stale);
                if (Ask(false)) throw new Exception("Outdated agreement was accepted");
            }
            System.IO.File.SetAttributes(path, System.IO.FileAttributes.ReadOnly);
            try
            {
                if (!Ask(true) || UserAgreement.Accepted(path) || dir.GetFiles("*", System.IO.SearchOption.AllDirectories).Length != 1)
                    throw new Exception("Failed agreement save was not handled");
            }
            finally { System.IO.File.SetAttributes(path, System.IO.FileAttributes.Normal); }
            // On a short screen the text scrolls and the choice stays in view.
            double height = Height, min = MinHeight;
            MinHeight = 0; Height = 380; UpdateLayout();
            try
            {
                bool visible = false;
                var pending = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    var win = OwnedWindows.Cast<Window>().Single(x => x.Title == AgreementTitle);
                    var root = (FrameworkElement)win.Content;
                    var box = Find<CheckBox>(win).Single();
                    double bottom = box.TransformToAncestor(root).Transform(new Point(0, box.ActualHeight)).Y;
                    visible = win.ActualHeight <= 351 && bottom < root.ActualHeight && Find<ScrollViewer>(win).Any(x => x.ScrollableHeight > 0);
                    win.Close();
                }));
                ConfirmAgreement(path);
                if (!visible) throw new Exception("Agreement choice is cut off on a short screen");
            }
            finally { Height = height; MinHeight = min; UpdateLayout(); }
            ShowSummary();
            Note("First launch agreement tests passed");
        }
        finally { dir.Delete(true); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowEx(uint ex, string name, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")]
    static extern nint SendMessage(nint handle, uint message, nint wParam, nint lParam);

    async Task MeterTests()
    {
        var progress = new InstallProgress();
        progress.Observe("Downloading https://example.invalid/Editor.msi");
        var request = progress.Latest.Url!;
        var rate = new DownloadRate();
        InstallProgress.Reading Transfer(ulong mib) => InstallMeter.Transfer(request, request.AbsoluteUri, mib << 20, 100UL << 20)!;
        string warmup = rate.Describe(Transfer(0), 0);
        var speed = rate.Describe(Transfer(10), 1);
        if (!warmup.Contains("Measuring") || !speed.Contains("MiB/s") || !speed.Contains("~9 s left") ||
            rate.Describe(Transfer(10), 1.5) != speed ||
            !rate.Describe(Transfer(30), 3).Contains("~7 s left") ||
            !rate.Describe(Transfer(30), 8).Contains("Waiting") ||
            rate.Describe(Transfer(40), 9) != warmup ||
            !rate.Describe(Transfer(41), 11).Contains("~1 min 58 s left") ||
            rate.Describe(Transfer(5), 12) != warmup ||
            rate.Describe(Transfer(15) with { Url = new Uri("https://example.invalid/second.msi") }, 13) != warmup ||
            rate.Describe(Transfer(100), 14) != "" ||
            rate.Describe(new("Installing", .4), 15) != "")
            throw new Exception("Download speed, estimate or reset failed.");
        Note("Download speed, remaining time, stall and retry tests passed");
        if (InstallMeter.Transfer(request, request.AbsoluteUri, 29, 100)?.Label != "Downloading 29%" ||
            InstallMeter.Transfer(request, "https://example.invalid/other.msi", 29, 100) != null ||
            InstallMeter.Transfer(request, request.AbsoluteUri, 5, 0) != null ||
            InstallMeter.Transfer(request, request.AbsoluteUri, 101, 100) != null)
            throw new Exception("Invalid download progress or source matching.");
        progress.Observe("Successfully verified installer hash");
        if (progress.Latest is not { Url: null, Stage: "Preparing installer", Fraction: null })
            throw new Exception("Download progress survived a phase change.");
        progress.Observe("Uninstalling previous version...");
        if (progress.Stage != "Removing old version") throw new Exception("Removal stage missing.");
        progress.Observe("Starting package install...");
        var fixture = new Window
        {
            Owner = this,
            Width = 300,
            Height = 100,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ProgressBar { Maximum = 200, Value = 70 }
        };
        try
        {
            fixture.Show();
            fixture.UpdateLayout();
            var handle = new System.Windows.Interop.WindowInteropHelper(fixture).Handle;
            if (await Task.Run(() => InstallMeter.InstallerFraction(handle)).WaitAsync(TimeSpan.FromSeconds(5)) != .35)
                throw new Exception("Accessible installer progress failed.");
            fixture.Content = null;
            // Exercise the same native control used by the Windows Installer passive UI.
            var bar = CreateWindowEx(0, "msctls_progress32", "", 0x50000000, 0, 0, 250, 24, handle, 0, 0, 0);
            if (bar == 0) throw new Exception("Could not create installer progress fixture.");
            SendMessage(bar, 0x406, 10, 210);
            SendMessage(bar, 0x402, 140, 0);
            var meter = new InstallMeter();
            var windows = new InstallerWindows(false, handle, false);
            var reading = meter.Sample(progress.Latest, windows);
            for (int i = 0; i < 25 && reading.Fraction == null; i++)
            {
                await Task.Delay(100);
                reading = meter.Sample(progress.Latest, windows);
            }
            if (reading.Label != "Installing 65%") throw new Exception("Native installation percentage missing.");
            progress.Observe("Successfully installed");
            if (meter.Sample(progress.Latest, windows).Fraction != null)
                throw new Exception("Stale installer progress.");
            Note("Download matching, accessible and native installer percentage tests passed");
        }
        finally { fixture.Close(); }
    }

    async Task InstallProgressTests(Action<FrameworkElement> screenshot)
    {
        await MeterTests();
        static Entry App(string name) => new()
        {
            Group = "Applications",
            Name = name,
            Package = "Sample." + name,
            Current = "1.0",
            Target = "2.0"
        };
        static string Line(string name, string id, string version) =>
            name.PadRight(32) + id.PadRight(35) + version.PadRight(14);
        string catalog = string.Join('\n', Line("Name", "Id", "Version") + "Available", new string('-', 95),
            Line("Editor", "Sample.Editor", "2.0"), Line("Player", "Sample.Player", "2.0"));
        var first = App("Editor");
        var second = App("Player");
        var downloaded = new TaskCompletionSource<bool>();
        var verified = new TaskCompletionSource<string>();
        int calls = 0;
        var task = RunUpdates([first, second], (entry, progress) =>
        {
            calls++;
            progress.Observe("Downloading https://example.invalid/sample");
            progress.Observe("  ███  48.0 MB / 128 MB");
            return entry == first ? downloaded.Task : Task.FromResult(false);
        }, () => verified.Task);
        var view = installView!;
        var win = view.Window;
        for (int i = 0; i < 30 && !win.Title.StartsWith("Downloading"); i++) await Task.Delay(100);
        await Task.Delay(850);
        current!.Observe("  ███████  64.0 MB / 128 MB");
        for (int i = 0; i < 30 && !Description.Text.Contains("MiB/s"); i++) await Task.Delay(100);
        if (!win.IsVisible || !installing || !busy || !Action.IsEnabled || current?.Latest.Fraction != .5 ||
            !Description.Text.Contains("MiB/s") || !Description.Text.Contains("left to download") ||
            !win.Title.StartsWith("Downloading 50%") || Summary.Text != "Downloading 50%" || Progress.IsIndeterminate ||
            Progress.Value != Progress.Maximum / 2 || calls != 1) throw new Exception("Application progress did not refresh.");
        screenshot((FrameworkElement)win.Content);
        win.Close();
        if (win.IsVisible || !installing) throw new Exception("Closing the progress window must background the queue.");
        ActionClick(Action, new RoutedEventArgs());
        if (!win.IsVisible || calls != 1) throw new Exception("Show application progress without restarting.");
        downloaded.SetResult(false);
        for (int i = 0; i < 30 && calls != 2; i++) await Task.Delay(50);
        if (!win.IsVisible || !win.Title.Contains("Checking") || !busy || calls != 2)
            throw new Exception("Keep application progress open for batch verification.");
        verified.SetResult(catalog);
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!win.IsVisible || win.Title != "Updates complete" || installing || busy ||
            first.Current != "2.0" || second.Current != "2.0" || !Stamp.Text.Contains("2 updates verified"))
            throw new Exception("Keep verified results open and release the update queue.");
        bool closed = false;
        win.Closed += (_, _) => closed = true;
        win.Close();
        if (!closed || lastResults != null) throw new Exception("Allow manual dismissal after verification.");

        var stop = new TaskCompletionSource<bool>();
        calls = 0;
        task = RunUpdates([App("Editor"), App("Player")], (_, _) => { calls++; return stop.Task; }, () => Task.FromResult(catalog));
        view = installView!;
        view.Stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        stop.SetException(new InvalidOperationException("Sample installer failed"));
        await task;
        if (!view.Window.IsVisible || calls != 1 || !stopAfterCurrent || !view.Window.Title.Contains("stopped") ||
            !Equals(view.Retry.Content, "Retry updates (2)"))
            throw new Exception("Failed and skipped items must stay visible.");
        view.Window.Close();
        var unknown = new TaskCompletionSource<string>();
        task = RunUpdates([App("Unlisted")], (_, _) => Task.FromResult(false), () => unknown.Task);
        win = installView!.Window;
        win.Hide();
        unknown.SetResult(catalog);
        await task;
        if (!win.IsVisible || !win.Title.Contains("attention")) throw new Exception("Unverified update dropped in background.");
        win.Close();
        Note("Live app updates, background, queue stop, verification and manual close tests passed");
    }

    async Task SteamProgressTests(Action<FrameworkElement> screenshot)
    {
        var folder = Directory.CreateTempSubdirectory("SteamProgress-");
        var old = items;
        try
        {
            string Manifest(int id) => Path.Combine(folder.FullName, $"appmanifest_{id}.acf");
            void Write(int id, int flags, int build, int downloaded, int staged, int target = 456)
            {
                var name = id == 42 ? "Alpine Crossing" : "Coastal Rally";
                File.WriteAllText(Manifest(id), $$"""
                    "AppState" {
                    "appid" "{{id}}" "name" "{{name}}" "StateFlags" "{{flags}}"
                    "buildid" "{{build}}" "TargetBuildID" "{{target}}" "BytesDownloaded" "{{downloaded}}"
                    "BytesToDownload" "104857600" "BytesStaged" "{{staged}}" "BytesToStage" "1073741824"
                    }
                    """);
            }
            Write(42, 6, 123, 0, 0);
            Write(43, 6, 123, 0, 0);
            var games = new[] { 42, 43 }.Select(id => GameStores.ReadSteamFile(Manifest(id))!).ToList();
            items = games.ToList();
            ShowSummary();
            var gridSource = Table.ItemsSource;
            var firstTab = Tabs.Children[0];
            Table.Items.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(Entry.Name), System.ComponentModel.ListSortDirection.Descending));
            Table.SelectedItem = games[1];
            var file = Path.Combine(folder.FullName, "content_log.txt");
            File.WriteAllText(file, "[before] AppID 42 scheduler finished : removed (result Corrupt update files)\n");
            var phases = new SteamPhaseLog(file, [42, 43]);
            File.AppendAllText(file, "[now] AppID 42 App update changed : Running Update,Staging,\n");
            Write(42, 260, 123, 104857600, 805306368);
            Write(43, 12, 123, 0, 0);
            var tracked = TrackSteam(games, [], phases, null);
            var window = steamWindows[games[0].Key];
            for (int i = 0; i < 30 && items[0].State != "Updating"; i++) await Task.Delay(100);
            if (!window.IsVisible || phases.Phase(42) != "Installing" || !items[0].SteamProgress || items[1].State != "Queued")
                throw new InvalidOperationException("Steam progress view did not follow both games.");
            if (Table.ItemsSource != gridSource || Table.SelectedItem != games[1] || Table.Items.SortDescriptions.Count == 0 || Tabs.Children[0] != firstTab)
                throw new Exception("Steam changes reset grid selection, sorting or tabs");
            screenshot((FrameworkElement)window.Content);
            window.Hide();
            busy = true;
            SteamTracking.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            busy = false;
            if (!window.IsVisible || steamWindows.Count != 2) throw new InvalidOperationException("Reopen progress without requeuing");
            window.Hide();
            Write(43, 516, 123, 0, 0);
            for (int i = 0; i < 35 && !window.IsVisible; i++) await Task.Delay(100);
            if (!window.IsVisible || items[1].State != "Paused") throw new Exception("Paused Steam item needs attention.");
            Write(43, 132, 123, 0, 0);
            bool Logged(string phase) => log.Any(x => x.Contains("Coastal Rally • " + phase) && logIssues.Contains(x));
            for (int i = 0; i < 35 && !Logged("Needs attention"); i++) await Task.Delay(100);
            if (!Logged("Needs attention") || Logged("Paused")) throw new Exception("A Steam failure after a pause is not marked in Activity.");
            window.Close();
            if (window.IsVisible || steamWindows.Count != 2) throw new Exception("Closing lost a healthy download.");
            ViewSteamProgress(games[0]);
            // Steam installs a newer build than requested, and retargets the other game to its current build.
            Write(42, 4, 789, 104857600, 1073741824);
            Write(43, 260, 123, 52428800, 0, target: 123);
            for (int i = 0; i < 40 && items[1].State != "Updating"; i++) await Task.Delay(100);
            if (!window.IsVisible || items[0].Current != "789" || items[1].State != "Updating")
                throw new InvalidOperationException("Steam progress closed before the batch finished.");
            Write(43, 4, 123, 104857600, 1073741824, target: 123);
            await tracked.WaitAsync(TimeSpan.FromSeconds(7));
            if (window.IsVisible || steamWindows.Count != 0 || items.Any(x => x.LauncherUpdate) || items[1].Current != "123")
                throw new InvalidOperationException("Steam progress did not close after build verification.");
            Note("Live Steam progress, batch tracking and auto-close tests passed");
        }
        finally
        {
            foreach (var win in steamWindows.Values.Distinct().ToArray()) win.Close();
            items = old;
            steamStatus = "Advanced Steam enabled";
            ShowSummary();
            folder.Delete(true);
        }
    }

    async Task GameControlTests(Action<FrameworkElement> capture)
    {
        // PowerShell treats curly quotes as string delimiters. A path must never run as script.
        bool rejected = false;
        try { await SteamSession.VerifyPublisher("C:\\missing\\x\u2019; \u2019Valve\u2019; #"); }
        catch (Exception ex) when (ex is System.IO.IOException || ex.Message.Contains("SignatureCommandsBaseFileNotFound")) { rejected = true; }
        if (!rejected) throw new Exception("Quoted Steam path ran as script");
        // Activity must scroll with the mouse wheel over its text, and labels must keep their own colour.
        var saved = log.ToArray();
        log.InsertRange(0, Enumerable.Range(0, 200).Select(i => $"Sample activity {i}"));
        Note("Sample failure", true);
        bool scrolled = false, flagged = false;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = OwnedWindows.Cast<Window>().Single(x => x.Title == "Activity this session");
            try
            {
                var text = ((Grid)((Grid)dialog.Content).Children[0]).Children.OfType<RichTextBox>().Single();
                // Issues are red and labelled, so colour isn't the only cue. Other lines keep the normal colour.
                var lines = text.Document.Blocks.OfType<System.Windows.Documents.Paragraph>().Take(2).ToArray();
                string Line(int i) => new System.Windows.Documents.TextRange(lines[i].ContentStart, lines[i].ContentEnd).Text;
                flagged = lines[0].Foreground is SolidColorBrush { Color: { R: 0xB4, G: 0x23, B: 0x18 } } && Line(0).EndsWith("Issue • Sample failure") &&
                    lines[1].Foreground is SolidColorBrush { Color: { R: 0x49, G: 0x59, B: 0x76 } } && Line(1) == "Sample activity 0";
                capture((FrameworkElement)dialog.Content);
                DependencyObject inner = text;
                while (inner is not ScrollViewer) inner = VisualTreeHelper.GetChild(inner, 0);
                ((UIElement)((ScrollViewer)inner).Content).RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = MouseWheelEvent });
                dialog.UpdateLayout();
                scrolled = text.VerticalOffset > 0 && dialog.ActualHeight <= 651;
            }
            finally { dialog.Close(); }
        }));
        Activity();
        log.Clear(); log.AddRange(saved);
        if (!scrolled) throw new Exception("Activity does not scroll with the mouse wheel");
        if (!flagged) throw new Exception("Activity does not mark issues");
        var label = new CheckBox { Content = "Sample", Resources = Resources };
        var labelHost = new Window { Owner = this, Resources = Resources, Content = label, Width = 200, Height = 100, ShowInTaskbar = false };
        labelHost.Show();
        bool readable = label.Foreground is SolidColorBrush { Color: { R: 0x19, G: 0x23, B: 0x3B } };
        labelHost.Close();
        if (!readable) throw new Exception("Checkbox labels follow the system colour");
        // Use an isolated fixture window. Never inspect or invoke the user's launchers in diagnostics.
        int requested = 0, wrong = 0;
        var panel = new StackPanel();
        var fixture = new Window
        {
            Owner = this,
            Width = 300,
            Height = 270,
            Content = panel,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        panel.Children.Add(Btn("Update", () => wrong++));
        panel.Children.Add(Btn("Play Alpine", () => wrong++));
        panel.Children.Add(Btn("Update Alpine Crossing", () => wrong++));
        var disabled = Btn("Update Alpine", () => wrong++);
        disabled.IsEnabled = false;
        panel.Children.Add(disabled);
        var target = new GroupBox { Header = "Alpine", Content = Btn("Resume", () => requested++) };
        System.Windows.Automation.AutomationProperties.SetName(target, "Alpine");
        panel.Children.Add(target);
        try
        {
            fixture.Show();
            fixture.UpdateLayout();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(fixture).Handle;
            await Task.Run(() =>
            {
                var root = System.Windows.Automation.AutomationElement.FromHandle(hwnd);
                var action = GameUpdates.FindAction(root, "Alpine") ?? throw new InvalidOperationException("Missing game action");
                action.Invoke();
            }).WaitAsync(TimeSpan.FromSeconds(5));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (requested != 1 || wrong != 0) throw new InvalidOperationException("Incorrect game action");
            disabled.IsEnabled = true;
            fixture.UpdateLayout();
            await Task.Run(() =>
            {
                var root = System.Windows.Automation.AutomationElement.FromHandle(hwnd);
                if (GameUpdates.FindAction(root, "Alpine") != null || GameUpdates.FindAction(root, "Missing") != null)
                    throw new InvalidOperationException("Ambiguous game action");
            }).WaitAsync(TimeSpan.FromSeconds(5));
            Note("Game control matching and invocation tests passed");
        }
        finally { fixture.Close(); }
    }

    // Both diagnostic modes exercise the same non-installable fixture inventory.
    void SmokeTests()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }
        static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, b));
        static IEnumerable<T> Children<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) yield return match;
                foreach (var nested in Children<T>(child)) yield return nested;
            }
        }
        string? dialogError = null;
        bool seen = false;
        void CancelNext(string title, Entry? only = null)
        {
            seen = false;
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var w = OwnedWindows.Cast<Window>().SingleOrDefault();
                if (w == null) return;
                seen = true;
                if (w.Title != title) dialogError = "Unexpected dialog";
                if (only != null)
                {
                    string body = string.Join("\n", Children<TextBlock>(w).Select(t => t.Text));
                    if (title == "Queue Steam update" && !steamOptions.Enabled && (!body.Contains("Advanced Steam Integration") ||
                        !Children<Button>(w).Any(x => Equals(x.Content, "Enable and queue"))))
                        dialogError = "Steam direct setup must be offered on the first update";
                    if (!body.Contains(only.Name) || body.Count(c => c == '→') != 1)
                        dialogError = "Row update must confirm only the clicked app";
                }
                w.DialogResult = false;
            }));
        }
        Check(BrandLogo.Source != null && UpdaterVersion.Text == $"v{UpdaterRelease.Current}" &&
            Title == UpdaterRelease.WindowTitle, "Cereal branding and app version");
        static UpdaterRelease.Release ParseRelease(string tag, bool preview = false) =>
            UpdaterRelease.Parse(System.Text.Json.JsonSerializer.Serialize(new { tag_name = tag, draft = false, prerelease = preview }));
        var newer = ParseRelease($"v{UpdaterRelease.Current.Major + 1}.0.0");
        Check(newer.Status == "Update available" && newer.Url == UpdaterRelease.Releases + "/tag/" + newer.Tag &&
            ParseRelease("0.9.9").Version < UpdaterRelease.Current &&
            ParseRelease("1.10.0").Version > ParseRelease("1.9.0").Version &&
            ParseRelease("v" + UpdaterRelease.Current).Status == "You’re up to date", "Compare stable GitHub releases");
        foreach (var tag in new[] { "v1.2.3-beta", "v1.2.3/../other", "v1.2", "", "v9.0.0" })
        {
            try { ParseRelease(tag, tag == "v9.0.0"); throw new Exception("Invalid release accepted"); }
            catch (System.IO.InvalidDataException) { }
        }
        var api = new Uri("https://api.github.com/repos/a/b/releases/latest");
        Check(UpdaterRelease.Redirect(api, new Uri("/repositories/1/releases/latest", UriKind.Relative)).AbsoluteUri ==
            "https://api.github.com/repositories/1/releases/latest", "Follow GitHub API redirects");
        foreach (var target in new[] { "https://example.com/", "http://api.github.com/", "https://api.github.com:444/", "https://api.github.com.example.com/", null })
        {
            try { UpdaterRelease.Redirect(api, target == null ? null : new Uri(target)); throw new Exception("Unsafe redirect accepted"); }
            catch (System.IO.InvalidDataException) { }
        }
        System.Windows.Interop.ComponentDispatcher.PushModal();
        try { Click(UpdaterCheck); }
        finally { System.Windows.Interop.ComponentDispatcher.PopModal(); }
        Check(UpdaterCheck.IsEnabled && UpdaterCheckLabel.Text == "Up to date", "Updater result stays inline over a dialog");
        CancelNext("You’re up to date");
        Click(UpdaterCheck);
        Check(UpdaterCheckLabel.Text == "Check for updates", "Updater label resets");
        Check(seen && dialogError == null && UpdaterCheck.IsEnabled, "Updater release dialog");
        Note("Updater version, GitHub release and dialog tests passed");
        using (var wait = BeginLauncherWait())
        {
            ActionClick(Action, new RoutedEventArgs());
            Check(wait.IsCancellationRequested && !gameActions.IsCancellationRequested, "Cancel only the current launcher wait");
            EndLauncherWait();
            ShowSummary();
        }
        var original = items.Count;
        Query.Text = "__No_Matches_For_This_Search__";
        Check(visible.Count == 0, "Search");
        Query.Clear();
        var progressRow = new UpdateProgressRow(new StackPanel(), "Fixture");
        bool News(string phase, bool attention = true)
        {
            var state = new SteamProgressState(phase, "", Attention: attention);
            bool news = progressRow.News(state);
            progressRow.Display(state.Phase, state.Detail, state.Fraction, state.Done, state.Attention, state.Issue);
            return news;
        }
        Check(News("Paused") && !News("Paused") && News("Needs attention") && !News("Needs attention") &&
            !News("Checking Steam") && !News("Needs attention") && !News("Checking Steam", false) && !News("Needs attention") && News("Steam closed") &&
            !News("Downloading", false) && News("Needs attention"), "Steam problems are reported once");
        Check(!progressRow.Active && !News("Checking Steam", false) && !progressRow.Active && !News("Downloading", false) && progressRow.Active, "A known Steam failure does not reopen the window");
        var driver = new Entry { Group = "Drivers", Name = "NVIDIA - Display - 32.0.16.2205", Current = "32.0.16.2101", Target = "32.0.16.2205", UpdateId = "fixture" };
        items.Add(driver);
        foreach (var number in new[] { "621.01", "622.05", "32.0.16.2101" })
        {
            Query.Text = number;
            Check(visible.SequenceEqual([driver]), "Search for driver number " + number);
        }
        items.Remove(driver);
        Query.Clear();
        Click((Button)Nav.Children[2]);
        Check(visible.All(x => x.Group == "Drivers"), "Driver category");
        Click((Button)Nav.Children[0]);
        Check(visible.Count == original, "Overview");
        Click((Button)Tabs.Children[1]);
        Check(visible.All(x => x.HasUpdate), "Updates tab");
        if (visible.Any(x => x.Ready))
        {
            var peer = new CheckBoxAutomationPeer(SelectAll);
            ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)!).Toggle();
            SelectVisible(SelectAll, new RoutedEventArgs());
            Check(visible.All(x => x.Chosen == x.Ready) && Selected.IsEnabled, "Selection excludes launcher updates");
            Table.UpdateLayout();
            var rowButton = Children<Button>(Table).First(b => b.Name == "UpdateOne" && b.IsVisible);
            var item = (Entry)rowButton.DataContext;
            Scan.IsEnabled = false;
            Check(!rowButton.IsEnabled, "Row update disabled while busy");
            Scan.IsEnabled = true;
            Check(rowButton.IsEnabled, "Row update enabled");
            CancelNext("Confirm updates", item);
            Click(rowButton);
            Check(seen && dialogError == null, dialogError ?? "No confirmation on row update");
            Check(visible.All(x => x.Chosen == x.Ready) && !installing, "Row cancellation preserves selection");
            Note("Row update confirmed only the clicked item with all updates selected");
            CancelNext("Confirm updates");
            Click(Selected);
            Check(seen && dialogError == null && !installing, "Canceled install");
            SelectAll.IsChecked = false;
            SelectVisible(SelectAll, new RoutedEventArgs());
            Check(!Selected.IsEnabled, "Clear selection");
        }
        CancelNext("Account sign-in");
        Check(!Accounts(), "Account dialog");
        Click((Button)Nav.Children[5]);
        Check(visible.All(x => x.Group == "Games" && !x.Ready && !x.IsClient), "Launcher updates stay out of automatic installers");
        Click((Button)Tabs.Children[1]);
        Check(visible.Count == items.Count(IsGameUpdate), "Game update filter");
        Table.UpdateLayout();
        foreach (var label in new[] { "Update", "Resume" })
        {
            var control = Children<Button>(Table).First(b => b.Name == "LauncherButton" && b.IsVisible && Equals(b.Content, label));
            var game = (Entry)control.DataContext;
            CancelNext(game.Store == GameStores.Steam ? "Queue Steam update" : "Update game", game);
            Click(control);
            Check(seen && dialogError == null && !busy && !installing, dialogError ?? "Cancel game request");
        }
        Check(!steamOptions.Enabled, "Cancel must leave advanced mode disabled");
        CancelNext("Queue Steam updates");
        Click(Selected);
        Check(seen && !steamOptions.Enabled, "Batch offers direct Steam setup before opt-in");
        Check(Cards.Children.Count == 2 && Tabs.Children.Count == 3 && !visible.Any(x => x.IsClient), "Clients appear only on cards");
        Check(MoreCards.Children.Count == 2, "Additional clients deduplicated");
        CancelNext("Advanced Steam Integration");
        SteamSettings();
        Check(seen && !steamOptions.Enabled, "Advanced Steam opt-in cancellation");
        steamOptions = new(true);
        ShowSummary();
        CancelNext("Queue Steam updates");
        Click(Selected);
        Check(seen && !busy && SteamCandidates().Count == 2, "Cancel Steam-only batch");
        var component = new Entry
        {
            Group = "Games",
            Store = "Steam",
            Name = "Ubisoft Connect Services",
            Key = "Steam App 4099820",
            StoreDetected = true,
            LauncherUpdate = true,
            State = "Pending",
            Policy = "Steam default"
        };
        items.Add(component);
        var ubisoft = items.Single(x => x.Name == "Ubisoft Connect");
        ApplyLauncherReleases([(ubisoft, "2.0", LauncherVersions.Compare(false, "2.0", new Version("2.0"), null))]);
        ShowSummary();
        UpdateLayout();
        Check(Children<TextBlock>(Cards).Any(x => x.Text == "Client current") &&
            Children<TextBlock>(Cards).Any(x => x.Text == "Update available") &&
            Children<TextBlock>(MoreCards).Any(x => x.Text == "Client current") &&
            Children<TextBlock>(MoreCards).Any(x => x.Text == "Check in app"), "Consistent launcher card badges");
        Note("Shared launcher status tests passed");
        Check(!InGroup(component) && MoreCards.Children.Count == 2, "Steam service belongs on existing launcher card");
        Check(SteamCandidates().Count == 2 && !ScheduledGame(component) && GameUpdates.SteamId(component) == 4099820,
            "Launcher component stays individually actionable outside game batches");
        Click((Button)Nav.Children[0]);
        Click((Button)Tabs.Children[LauncherTab]);
        Check(visible.Count == 2 && visible.Contains(component) && visible.Count(x => x.IsClient) == 1 &&
            Equals(((Button)Tabs.Children[LauncherTab]).Content, "Launchers  2"), "Overview launchers include only client and service");
        var launcherRows = visible.ToArray();
        Click((Button)Tabs.Children[GameUpdatesTab]);
        Check(visible.Count == 3 && !visible.Intersect(launcherRows).Any() && visible.Count(x => x.Store == "Steam") == 2 &&
            Equals(((Button)Tabs.Children[GameUpdatesTab]).Content, "Games  3") && Equals(GameLink.Content, "View game updates (3)"),
            "Overview games exclude launcher updates and badges agree");
        Query.Text = "Ubisoft";
        Check(visible.Count == 0, "Search cannot mix launchers into games");
        Click((Button)Tabs.Children[LauncherTab]);
        Check(visible.SequenceEqual([component]), "Search within launcher updates");
        Query.Clear();
        items.Remove(component);
        Note("Separate game and launcher update tests passed");
        steamOptions = new();
        Note("Advanced Steam controls and launcher card tests passed");
        OfflineTests();
        Note("Steam, Epic, launcher filters and manual update separation passed");
        Click((Button)Nav.Children[0]);
        Click((Button)Tabs.Children[0]);
        var progress = new InstallProgress();
        progress.Observe("Downloading https://example.com/test");
        Check(progress.Stage == "Downloading", "Download phase");
        progress.Observe("512 MB / 1.00 GB");
        Check(progress.Latest.Fraction == .5, "Download sizes");
        progress.Observe("Starting package install...");
        Check(progress.Stage == "Installing" && progress.Latest.Fraction == null, "Install phase resets bytes");
        progress.Observe("  █████  41%");
        Check(progress.Latest.Fraction == .41, "Reported percentage");
        Check(progress.Describe(new(true, 0, false)).Alert, "Consent alert");
        Check(progress.Describe(new(false, 1, true)).Alert, "Minimized alert");
        Check(!progress.Describe(default).Alert, "Clear alert");
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        Check(InstallerWindows.Inspect(Environment.ProcessId).Window == handle, "Window discovery");
        WindowState = WindowState.Minimized;
        var hidden = InstallerWindows.Inspect(Environment.ProcessId);
        Check(hidden.Window == handle && hidden.Minimized, "Minimized window discovery");
        hidden.Reveal();
        WindowState = WindowState.Normal;
        var success = new Entry { Package = "Test.App", Target = "2.44.8", Chosen = true };
        var unknown = new Entry { Package = "Test.Unverified", Current = "1.1", Target = "2.44.8" };
        Check(Scanner.Verify([success, unknown], [new Entry { Package = "Test.App", Current = "2.44.8.0", State = "Checked" }]) == 1, "App verification");
        Check(!success.Ready && !success.Chosen && success.Current == "2.44.8.0", "Verified update");
        Check(!unknown.Ready && unknown.Current == "1.1" && unknown.Latest == "2.44.8" && unknown.State == "Review", "Unconfirmed version");
        Note("Window discovery, prompt state and verification tests passed");
    }
}
