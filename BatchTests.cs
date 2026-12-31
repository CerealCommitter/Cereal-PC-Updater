using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ComputerUpdater;

public partial class MainWindow
{
    async Task BatchTests(Action<string, FrameworkElement> captureView)
    {
        static void Check(bool result, string text)
        {
            if (!result) throw new InvalidOperationException(text);
        }
        static Entry App(string name) => new()
        {
            Group = "Applications",
            Name = name,
            Package = "Fixture." + name,
            Current = "1.0",
            Target = "2.0",
            Source = "WinGet • Fixture." + name
        };
        static string Body(DependencyObject node)
        {
            if (node is TextBlock t) return t.Text;
            return string.Join("\n", Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(node))
                .Select(i => Body(VisualTreeHelper.GetChild(node, i))));
        }
        static string Line(string name, string id, string version) => name.PadRight(32) + id.PadRight(35) + version.PadRight(14);
        string catalog = string.Join('\n', Line("Name", "Id", "Version") + "Available", new string('-', 95),
            Line("Editor", "Fixture.Editor", "2.0"), Line("Player", "Fixture.Player", "2.0"));
        var editor = App("Editor");
        var player = App("Player");
        var fail = App("Fail");
        var third = App("Browser");
        List<Entry> batch = [editor, fail, third, player];
        Scanner.AssignScopes(batch, [editor, fail, third], [player]);
        Check(editor.NeedsAdmin && !player.NeedsAdmin && player.InstallScope == "user", "Scope isolation");
        Check(!new BatchSession.Job("--id", "2", "").Valid && !new BatchSession.Job("App.Name", "--force", "").Valid &&
            !new BatchSession.Job("App.Name", "2", "bad").Valid && new BatchSession.Job("", "", Guid.NewGuid() + ".1").Valid,
            "Invalid helper plan validation");
        Check(Scanner.InstallResult(3010, "") && Scanner.InstallResult(unchecked((int)0x8A150109), "") && !Scanner.InstallResult(0, ""), "Restart handling");
        try { Scanner.InstallResult(unchecked((int)0x8A15010A), ""); throw new Exception("Missing restart block"); }
        catch (RestartBeforeInstallException) { }

        Check(WindowsUpdates.CallbackRejected(new InvalidCastException()) &&
            WindowsUpdates.CallbackRejected(new ArgumentException()) &&
            !WindowsUpdates.CallbackRejected(new UnauthorizedAccessException()), "Handle only callback rejection HRESULTs");
        var terms = WindowsUpdates.TermsWindow("Sample Windows update", new string('x', 10000));
        var termsPanel = (Grid)terms.Content;
        Check(termsPanel.Children[0] is TextBlock && termsPanel.Children[1] is TextBox && termsPanel.Children[2] is StackPanel &&
            termsPanel.Children.OfType<TextBox>().Single() is { IsReadOnly: true, VerticalScrollBarVisibility: ScrollBarVisibility.Auto } &&
            termsPanel.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single(x => x.IsDefault).IsCancel,
            "Terms must be scrollable and default to decline");
        terms.Close();
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            try { await Scanner.CheckScopes([editor], cancel.Token); throw new Exception("Canceled scope check ran"); }
            catch (OperationCanceledException) { }
            Scanner.AssignScopes(batch, [editor, fail, third], [player]);
        }
        using (var cancel = new CancellationTokenSource())
        {
            var fixture = Scanner.Run(System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                15, cancel.Token, "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 10");
            cancel.CancelAfter(150);
            try { await fixture.WaitAsync(TimeSpan.FromSeconds(4)); throw new Exception("Scan process ignored cancellation"); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        var unusual = new List<Entry>();
        Scanner.Merge(unusual, catalog + "\n" + Line("Unusual", "Fixture.Unusual", "1.0") + "2.0~rc1" +
            "\n" + Line("Valid", "Fixture.Valid", "1.0") + "2.0");
        Check(unusual.Single(x => x.Name == "Unusual") is { Ready: false, NeedsReview: true } &&
            unusual.Single(x => x.Name == "Valid").Ready, "Invalid helper versions must not affect other offers");
        Note("License display, scope cancellation and invalid offer isolation tests passed");

        string confirmation = "";
        void CancelConfirmation(bool screenshot)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dialog = OwnedWindows.Cast<Window>().Single(x => x.Title == "Confirm updates");
                confirmation = Body(dialog);
                if (screenshot) captureView("batch-confirm.local.png", (FrameworkElement)dialog.Content);
                dialog.DialogResult = false;
            }));
        }
        CancelConfirmation(true);
        Check(!ConfirmUpdates(batch) && confirmation.Contains("only once") && confirmation.Contains("3 updates marked Administrator") &&
            confirmation.Contains("Your account"), "Missing single approval warning");

        var photo = App("PhotoCraft");
        photo.Package = "ArtCraft.PhotoCraft";
        photo.Target = "0.25.0";
        photo.InstallScope = "machine";
        CancelConfirmation(false);
        Check(!ConfirmUpdates([photo]) && confirmation.Contains("installed for everyone") &&
            confirmation.Contains("Administrator approval required"), "Explain PhotoCraft installation scope before approval");
        var wsl = App("Windows Subsystem for Linux");
        wsl.Package = "Microsoft.WSL";
        wsl.Current = "2.7.11.0";
        wsl.Target = "3.0.5";
        wsl.InstallScope = "user";
        CancelConfirmation(false);
        Check(!ConfirmUpdates([wsl]) && confirmation.Contains("wsl.exe --update") && confirmation.Contains("administrator approval") &&
            confirmation.Contains("Docker") && confirmation.Contains("3.0.5"), "Explain administrator approval for individual WSL updates");
        CancelConfirmation(false);
        Check(!ConfirmUpdates([editor, wsl, player]) && confirmation.Contains("2 updates marked Administrator") &&
            confirmation.Contains("wsl.exe --update"), "Include WSL in the single administrator approval");
        var batchWsl = wsl.Copy();
        InstallerCompatibility.Manual(wsl, "Use WSL");
        string[] actions = [];
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = OwnedWindows.Cast<Window>().Single(x => x.Title == "Item details");
            actions = Find<Button>(dialog).Where(x => x.IsVisible).Select(x => x.Content).OfType<string>().ToArray();
            dialog.DialogResult = false;
        }));
        Show(wsl);
        Check(actions.Contains("Update with WSL") && actions.Contains("Publisher instructions") && !actions.Contains("Update"),
            "Manual WSL details must offer the native action without an automatic WinGet retry");

        var pruning = new List<Entry>(batch) { App("Uncertain") };
        static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
        {
            if (root is T match) yield return match;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var child in Find<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
        }
        bool pruned = false;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = OwnedWindows.Cast<Window>().Single(x => x.Title == "Confirm updates");
            var boxes = Find<CheckBox>(dialog).ToList();
            var button = Find<Button>(dialog).Single(x => x.IsDefault);
            var initial = Equals(button.Content, "Install 4") && boxes.Count(x => !x.IsEnabled) == 2;
            boxes.Single(x => x.Content is TextBlock t && t.Text.Contains("Editor")).IsChecked = false;
            pruned = initial && Equals(button.Content, "Install 3") && Body(dialog).Contains("2 updates marked Administrator");
            dialog.DialogResult = true;
        }));
        Check(ConfirmUpdates(pruning, out var defer) && defer && pruned && pruning.SequenceEqual(new[] { fail, third, player }),
            "Only selected and eligible jobs may be approved");
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = OwnedWindows.Cast<Window>().Single(x => x.Title == "Confirm updates");
            Find<CheckBox>(dialog).Single(x => x.Content is string s && s.StartsWith("Skip and continue")).IsChecked = false;
            dialog.DialogResult = true;
        }));
        Check(ConfirmUpdates([editor, third], out var ask) && !ask, "Ask about conflicts when automatic deferral is off");
        Note("Batch exclusions, live counts and selection tests passed");

        // The probe starts the packaged executable with no elevation and cannot launch installers.
        using var session = new BatchSession(batch, probe: true);
        var progress = new InstallProgress();
        Check(!await session.Install(editor, progress) && progress.Latest.Fraction == .5 &&
            progress.Activity.TakeActivity() && !progress.Activity.TakeActivity(), "Helper activity is consumed exactly once");
        int pid = session.WorkerId;
        Check(pid > 0, "Missing batch process");
        try { await session.Install(third, progress); throw new Exception("Accepted the wrong package"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("order")) { }
        try { await session.Install(fail, progress); throw new Exception("Expected a helper failure"); }
        catch (BatchInstallException ex) when (ex.Message == "Simulated failure" && ex.Explanation.Contains("in use")) { }
        Check(pid == session.WorkerId && !await session.Install(third, progress) && session.WorkerId == 0, "Helper reuse and cleanup");
        Note("Single helper, restricted plan, progress and continuation tests passed");

        var fourth = App("Fourth");
        fourth.InstallScope = "machine";
        using (var skipping = new BatchSession([editor, third, fail, fourth], probe: true))
        {
            await skipping.Skip(editor);
            Check(skipping.WorkerId == 0 && !await skipping.Install(third, progress), "Skip before approval");
            var helper = skipping.WorkerId;
            await skipping.Skip(fail);
            Check(helper > 0 && helper == skipping.WorkerId && !await skipping.Install(fourth, progress) && skipping.WorkerId == 0,
                "Skip a job in an approved batch without changing helpers");
        }
        var sample = new Entry
        {
            Name = "Greenshot 1.3.315",
            Current = "1.3.315",
            Target = "1.3.328",
            Group = "Applications",
            Package = "Greenshot.Greenshot",
            Icon = "\"C:\\Apps\\Greenshot\\Greenshot.exe\",0",
            InstallDir = @"C:\Apps\Greenshot\"
        };
        using (var moving = new BatchSession([editor, third, fourth], probe: true))
        {
            await moving.Skip(editor, retryLater: true);
            Check(moving.WorkerId == 0 && !await moving.Install(third, progress), "Deferral before UAC");
            int helper = moving.WorkerId;
            await moving.Skip(fourth, retryLater: true);
            try { await moving.Skip(editor, retryLater: true); throw new Exception("Allowed duplicate deferral"); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("deferral")) { }
            Check(helper > 0 && !await moving.Install(editor, progress) && moving.WorkerId == helper &&
                !await moving.Install(fourth, progress) && moving.WorkerId == 0, "Deferral after approval preserves worker and order");
        }
        var git = App("Git");
        var moved = new HashSet<BatchSession.Job>();
        Check(!BatchSession.CanDefer(new("", "", Guid.NewGuid() + ".1"), moved) &&
            BatchSession.CanDefer(BatchSession.Job.From(editor), moved) &&
            !BatchSession.CanDefer(BatchSession.Job.From(editor), moved), "Worker deferral is app-only and single-use");
        git.Package = "Git.Git";
        git.InstallDir = @"C:\Program Files\Git\";
        RunningApplications.ProcessInfo[] shells = [
            new(1, 0, 1, @"C:\Users\Example\.local\bin\claude.exe"),
            new(2, 1, 2, @"C:\Program Files\Git\bin\bash.exe"),
            new(3, 2, 3, @"C:\Program Files\Git\usr\bin\bash.exe"),
            new(4, 1, 4, @"C:\Program Files\GitHub\bin\bash.exe"),
            new(5, 0, 5, @"C:\Tools\bash.exe")];
        Check(RunningApplications.Conflict(git, snapshot: shells) is { Count: 2 } conflict &&
            conflict.Message.Contains("Claude Code") && conflict.Message.Contains("bash.exe"), "Identify nested Git shell owners");
        Check(RunningApplications.Conflict(git, snapshot: [shells[0], new(9, 1, 1, @"C:\Windows\cmd.exe"),
            new(10, 9, 2, @"C:\Windows\OpenConsole.exe"), shells[1] with { Parent = 10 }]) is { } wrappedGit &&
            wrappedGit.Message.Contains("Claude Code"), "Trace parent through terminal wrappers");
        Check(RunningApplications.Conflict(git, snapshot: shells, ignoreRoot: 2) == null,
            "Exclude the installer and its descendants from stall conflicts");
        Check(RunningApplications.Conflict(git, snapshot: [shells[0] with { Path = @"C:\DesktopApp\claude.exe" }, shells[1]]) is { } desktop &&
            !desktop.Message.Contains("Claude Code"), "A desktop app sharing a name is not necessarily the CLI");
        var portableGit = git.Copy();
        portableGit.InstallDir = @"D:\Git";
        Check(RunningApplications.Conflict(portableGit, snapshot: [shells[1] with { Path = @"D:\Git\bin\bash.exe" }]) != null,
            "Git installed at top level");
        Check(RunningApplications.Conflict(git, snapshot: shells[3..]) == null &&
            RunningApplications.Conflict(git, snapshot: [shells[0] with { Started = 6 }, shells[1]]) is { } reused &&
            !reused.Message.Contains("Claude"), "Ignore unrelated files and reused owner PIDs");
        var unknownApp = App("Unknown");
        unknownApp.InstallDir = @"C:\Program Files";
        Check(RunningApplications.NoLocation(unknownApp) && RunningApplications.Conflict(unknownApp, snapshot: shells) == null,
            "Do not match the whole Programs folder");
        var studio = App("LM Studio 0.4.32+3");
        studio.Package = "ElementLabs.LMStudio";
        studio.Icon = @"C:\Programs\LM Studio\LM Studio.exe,0";
        Check(RunningApplications.Image(studio) == null && !RunningApplications.NoLocation(studio) &&
            RunningApplications.Conflict(studio, snapshot: [new(8, 0, 1, @"C:\Programs\LM Studio\LM Studio.exe")]) != null,
            "An icon can identify a conflict without authorizing closure");
        studio.Icon = @"C:\ProgramData\Package Cache\vendor\LM Studio.exe,0";
        Check(RunningApplications.NoLocation(studio), "Do not infer application folders from installer caches");
        var cached = App("Editor");
        foreach (var icon in new[] { @"C:\ProgramData\Package Cache\Vendor\Editor.exe", @"D:\Temp\Editor.exe",
            @"C:\Apps\Installer\Editor.exe" })
        {
            cached.Icon = icon;
            Check(RunningApplications.Image(cached) == null && RunningApplications.NoLocation(cached),
                "Even matching executable names cannot authorize an installer cache");
        }
        cached.InstallDir = @"C:\Program Files\";
        cached.Icon = @"C:\Program Files\Editor.exe";
        Check(RunningApplications.Image(cached) == null && RunningApplications.NoLocation(cached),
            "Reject a shared folder with a matching icon");
        var browser = App("Browser");
        browser.Icon = @"D:\Portable\Browser\Browser.exe";
        Check(RunningApplications.Conflict(browser, snapshot: [new(6, 0, 1, @"D:\Portable\Browser\helper.exe")]) != null,
            "Detect helpers beside a validated executable icon");
        var chrome = App("Google Chrome");
        chrome.Package = "Google.Chrome.EXE";
        var chromeRoot = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Check(RunningApplications.Conflict(chrome, snapshot: [new(7, 0, 1, chromeRoot + @"\Google\Chrome\Application\chrome.exe")]) != null,
            "Chrome EXE fallback without an install directory");
        browser.InstallDir = @"D:\Tools\Browser";
        Check(RunningApplications.Conflict(browser, snapshot: [new(6, 0, 1, @"D:\Tools\Browser\bin\renderer.exe")]) != null,
            "Non-Git helper detection");
        var notice = await TestCompetingInstaller();
        async Task<(string Heading, string Hint, bool Alert)> TestCompetingInstaller()
        {
            var time = DateTime.Today.AddHours(9).ToFileTime();
            Dictionary<int, RunningApplications.ProcessInfo> earlier = new()
            {
                [10] = new(10, 0, time, @"C:\Apps\WinGet.exe"),
                [11] = new(11, 10, time, @"C:\Windows\conhost.exe"),
                [12] = new(12, 10, time + 1, @"C:\Temp\Git-2.56.1.2-64-bit.exe"),
                [13] = new(13, 12, time + 2, @"C:\Temp\Git-2.56.1.2-64-bit.tmp"),
                [14] = new(14, 12, time - 1, @"C:\Unrelated.exe"),
                [15] = new(15, 10, time, @"C:\Apps\OpenConsole.exe")
            };
            var gitSetup = CompetingInstaller.Find(earlier).Single();
            var late = new TaskCompletionSource<CompetingInstaller?>();
            var sampledRoots = new List<int>();
            var probes = new InstallerCheck { Probe = id =>
            {
                sampledRoots.Add(id);
                return id == 1 ? late.Task : Task.FromResult<CompetingInstaller?>(gitSetup);
            }};
            CompetingInstaller? Tick(int root, int second, bool eligible = true) =>
                probes.Sample(root, TimeSpan.FromSeconds(second), eligible);
            Check(Tick(1, 0) == null && Tick(1, 1) == null && sampledRoots.Count == 0, "Debounce installer checks");
            Tick(1, 2);
            Tick(2, 3);
            late.SetResult(gitSetup);
            Check(Tick(2, 4) == null && Tick(2, 6) == null && Tick(2, 7) == gitSetup &&
                Tick(2, 8, false) == null && sampledRoots.SequenceEqual([1, 2]), "Drop stale worker and stage results");
            Check(gitSetup is { Product: "Git", WinGetId: 10 } &&
                CompetingInstaller.WindowOwners(gitSetup.Setup, earlier).SetEquals([12, 13]),
                "Identify the earlier Git setup and its live child without stale PID links");
            earlier[12] = earlier[12] with { Started = time - 10 };
            Check(!CompetingInstaller.Find(earlier).Any() && CompetingInstaller.WindowOwners(gitSetup.Setup, earlier).Count == 0,
                "Reused WinGet and installer PIDs cannot authorize a window or a warning");
            earlier.Remove(12);
            Check(!CompetingInstaller.Find(earlier).Any(), "WinGet scans and console hosts are not installers");
            earlier[16] = new(16, 10, time, @"C:\Editor\unins000.exe");
            Check(CompetingInstaller.Find(earlier).Single().WinGetId == 10, "WinGet may be uninstalling an older version");
            earlier.Remove(16);
            earlier[17] = new(17, 90, time, System.IO.Path.Combine(System.IO.Path.GetTempPath(), @"WinGet\Vendor.Editor.2.0\app.exe"));
            Check(CompetingInstaller.Find(earlier).Single() is { Product: "Editor", WinGetId: null },
                "Detached WinGet setup survives the loss of its parent");
            var yesterday = DateTime.Today.AddDays(-1).AddHours(9);
            earlier[18] = new(18, 90, yesterday.ToFileTime(),
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), @"WinGet\Notepad++.Notepad++.8.8.1\npp.exe"));
            var npp = CompetingInstaller.Find(earlier).Single(x => x.Setup.Id == 18);
            earlier[19] = new(19, 0, time, System.IO.Path.Combine(System.IO.Path.GetTempPath(), @"WinGet\Google.Chrome.EXE.130.1\chrome.exe"));
            earlier[20] = new(20, 0, time, System.IO.Path.Combine(System.IO.Path.GetTempPath(), @"WinGet\7zip.7zip.24.09\7z.exe"));
            var names = CompetingInstaller.Find(earlier).Select(x => x.Product).ToHashSet();
            Check(names.Contains("Chrome.EXE") && names.Contains("7zip") && npp.Heading(false).Contains("Notepad++"),
                "Keep multi-part and digit-leading product names for detached setups");
            Check(npp.Product == "Notepad++" && npp.Detail.Contains(yesterday.ToString("g")),
                "Recognize plus signs in package IDs and date earlier installations");
            Check(CompetingInstaller.Choose([gitSetup, npp], p => p.Id == 18) is { Product: "Notepad++", CanReveal: true } &&
                CompetingInstaller.Choose([gitSetup, npp], _ => false) is { Product: "Git", CanReveal: false, Multiple: true } several &&
                several.Heading(true) == "Waiting for another installer", "Prioritize an available prompt without assuming lock ownership");
            Check(InstallerWindows.AcceptCloak(2, true) && !InstallerWindows.AcceptCloak(2, false) &&
                !InstallerWindows.AcceptCloak(1, true) && !InstallerWindows.AcceptCloak(3, true),
                "Allow shell-cloaked windows only for installer discovery");
            var waiting = new InstallProgress { Other = gitSetup };
            waiting.Observe("Successfully verified installer hash");
            waiting.Activity.Signal();
            waiting.Activity.Describe(waiting.Latest, TimeSpan.FromSeconds(-100), false);
            Check(waiting.Activity.Describe(waiting.Latest, TimeSpan.Zero, false).Alert, "Stall before another setup appears");
            var stalledSetup = waiting.Describe(default);
            Check(stalledSetup.Heading == "Possible stall" && stalledSetup.Hint.Contains("No progress") &&
                stalledSetup.Hint.Contains("Git-"), "An earlier setup must not suppress the current setup's stall warning");
            waiting.Activity.Signal();
            Check(waiting.Describe(default).Heading == "Git installer is running", "Preparation alone cannot confirm a wait");
            var clock = new InstallActivity();
            clock.Signal();
            clock.Describe(waiting.Latest, TimeSpan.Zero, false);
            Check(!clock.Describe(waiting.Latest, TimeSpan.FromSeconds(5), false, competing: true).Alert &&
                !clock.Describe(waiting.Latest, TimeSpan.FromMinutes(5), false, competing: true).Alert &&
                clock.Describe(waiting.Latest, TimeSpan.FromMinutes(6), false).Hint == "" &&
                clock.Describe(waiting.Latest, TimeSpan.FromMinutes(8), false).Alert,
                "Pause the stall clock while competing, then resume monitoring from clearance");
            waiting.RevealFailed();
            Check(waiting.WithRevealHint(gitSetup.Detail, false).Contains(gitSetup.Detail + "\nUse Alt+Tab"),
                "Keep installer details alongside a failed reveal hint");
            waiting.Observe("Waiting for another installation to complete...");
            Check(waiting.WithRevealHint("", false) == "", "Discard reveal hint from an earlier phase");
            var notice = waiting.Describe(default);
            Check(notice.Heading == "Waiting for Git installer to finish" && notice.Alert && notice.Hint.Contains("No installer window") &&
                waiting.Describe(new(true, 0, false)).Heading == "Check Windows approval" &&
                !waiting.Describe(new(false, 123, false)).Alert, "Give the current prompt priority over competing installers");
            waiting.Observe("Starting package install...");
            Check(waiting.Describe(default).Heading == "Installing", "Resume normal status as soon as setup starts");
            var unknown = App("Unknown");
            var system = new Entry { UpdateId = "KB" };
            Check(NeedsInstallerCheck([unknown]) && !NeedsInstallerCheck([system, unknown]) &&
                NeedsInstallerCheck([system, player]), "Preflight only when a WinGet update is eligible");
            foreach (var (label, expected) in new[] { ("Check again", InstallerChoice.Recheck),
                ("Cancel", InstallerChoice.Cancel), ("Continue anyway", InstallerChoice.Continue) })
            {
                bool show = expected == InstallerChoice.Recheck;
                bool valid = false;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    var dialog = OwnedWindows.Cast<Window>().Single(x => x.Title == "Another installer is running");
                    if (show) captureView("installer-warning.local.png", (FrameworkElement)dialog.Content);
                    valid = Body(dialog).Contains("Git installer") && Find<Button>(dialog).Any(x => Equals(x.Content, "Show installer")) == show;
                    Find<Button>(dialog).Single(x => Equals(x.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }));
                int attempts = 0;
                bool proceed = await CheckActiveInstallers(() => Task.FromResult<CompetingInstaller?>(
                    ++attempts == 1 ? gitSetup with { CanReveal = show } : null));
                Check(proceed == (expected != InstallerChoice.Cancel) && valid && attempts == (show ? 2 : 1),
                    "Installer warning choice " + label);
            }
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                OwnedWindows.Cast<Window>().Single(x => x.Title == "Installer check unavailable").DialogResult = false));
            Check(!await CheckActiveInstallers(() => Task.FromException<CompetingInstaller?>(new TimeoutException())),
                "Cancel after a preflight timeout");
            Note("Competing WinGet, detached setup, foreground identity and preflight warning tests passed");
            return notice;
        }
        var monitor = new InstallActivity();
        var stalled = new InstallProgress.Reading("Installing", .4);
        var consoleOnly = new InstallActivity();
        List<(int Id, int Parent, string Name)> processTree = [(1, 0, "winget.exe"), (2, 1, "ConHost.exe"), (3, 0, "Other.exe")];
        void SampleChild(int id) => consoleOnly.Record(id, 1, 0, 0);
        InstallerWindows.InstallerTree(1, processTree, SampleChild);
        consoleOnly.Describe(stalled, TimeSpan.Zero, false);
        Check(!consoleOnly.Describe(stalled, TimeSpan.FromSeconds(100), false).Alert, "WinGet console alone cannot trigger a stall");
        processTree.Add((4, 2, "OPENCONSOLE.EXE"));
        InstallerWindows.InstallerTree(1, processTree, SampleChild);
        Check(!consoleOnly.TakeActivity(), "OpenConsole must not count as installer activity");
        processTree.Add((5, 4, "Setup.exe"));
        var sampled = new List<int>();
        var visibleTree = InstallerWindows.InstallerTree(1, processTree, sampled.Add);
        Check(sampled.SequenceEqual([5]) && visibleTree.SetEquals([1, 2, 4, 5]), "Sample setup across console hosts and retain window discovery");
        foreach (double? fraction in new double?[] { null, 0, .5, 1 })
        {
            var transfer = new InstallActivity();
            var download = new InstallProgress.Reading("Downloading", fraction);
            transfer.Describe(download, TimeSpan.Zero, false);
            Check(transfer.Describe(download, TimeSpan.FromSeconds(90), false).Alert == (fraction is >= 0 and < 1),
                "Only measured, incomplete downloads trigger a download stall warning");
            Check(!transfer.Describe(download with { Fraction = .75 }, TimeSpan.FromSeconds(91), false).Alert,
                "Changed download progress clears the warning");
        }
        Note("Console host filtering and measured download stall tests passed");
        bool Alert(int seconds, bool prompt = false) => monitor.Describe(stalled, TimeSpan.FromSeconds(seconds), prompt).Alert;
        Check(!Alert(0) && !Alert(90), "Do not alert without observable installer processes");
        monitor.Record(2, 1, 0, 0);
        Check(!Alert(91), "A new process starts the activity window");
        for (int i = 1; i <= 30; i++)
        {
            monitor.Record(2, 1, i * TimeSpan.TicksPerMillisecond * 10, (ulong)i * 600);
            Check(Alert(91 + 3 * i) == (i == 30), "Low background activity must not hide a stall");
        }
        monitor.Record(2, 1, 0, 20000);
        monitor.Record(2, 1, 0, 40000);
        Check(!Alert(182) && !Alert(270), "I/O counts as activity");
        monitor.Record(2, 1, TimeSpan.TicksPerSecond, 40000);
        Check(!Alert(271) && Alert(361) && !Alert(362, true) && !Alert(363), "CPU and prompt recovery");
        stalled = new("Installing", .5);
        Check(!Alert(455), "Reported progress clears a stall");
        var patchActivity = new InstallActivity();
        patchActivity.Describe(stalled, TimeSpan.Zero, false, monitorInstaller: false);
        Check(patchActivity.Describe(stalled, TimeSpan.FromMinutes(5), false, monitorInstaller: false) is
            { Alert: false, Hint.Length: > 0 }, "An opaque Windows service cannot trigger a false activity warning");
        for (int i = 0; i < 100 && monitor.Conflict == null; i++)
        {
            monitor.Describe(stalled, TimeSpan.FromSeconds(550), false, () => new AppConflict("fixture", 1, "In use"));
            await Task.Delay(10);
        }
        Check(monitor.Conflict == "In use" && !Alert(551, true) && monitor.Conflict == null, "Discover and clear a late stall conflict");
        Note("Application ownership, helper deferral and installer activity tests passed");
        Check(RunningApplications.Image(sample) == @"C:\Apps\Greenshot\Greenshot.exe", "Greenshot icon path");
        sample.Icon = "\"C:\\Apps\\Greenshot\\Greenshot.exe,0\"";
        sample.InstallDir = "";
        Check(RunningApplications.Image(sample) == @"C:\Apps\Greenshot\Greenshot.exe", "Icon index inside quotes without directory fallback");
        var invalidIcon = App("Example");
        invalidIcon.Icon = @"C:\Apps\Example\unins000.exe";
        Check(RunningApplications.Image(invalidIcon) == null, "Uninstallers are not running apps");
        invalidIcon.Icon = @"C:\Apps\Other\Other.exe";
        Check(RunningApplications.Image(invalidIcon) == null, "Unrelated icon without installation directory");
        var sharedHost = App("pwsh");
        sharedHost.InstallDir = @"C:\Apps\Shell";
        Check(RunningApplications.Image(sharedHost) == null, "Directory fallback excludes shared hosts");
        const string output = "0x8A150006 Successfully verified installer hash\nInstaller failed with exit code: 1";
        var blocked = UpdateErrors.Describe(sample, output, "Setup has detected that Greenshot is currently running.");
        Check(blocked.Contains("system tray") && !blocked.Contains("0x") &&
            !UpdateErrors.Describe(sample, output, "").Contains("running") &&
            UpdateErrors.Describe(sample, "0x8A150011", "").Contains("integrity") &&
            UpdateErrors.Describe(sample, "0x8A150102", "").Contains("Another installation"),
            "Actionable errors must distinguish running apps from generic failures");

        Check(!UpdateErrors.Describe(sample, "Installer failed with exit code: 5", "").Contains("denied") &&
            UpdateErrors.Describe(sample, "Installer failed with exit code: 5", "Access is denied").Contains("denied"),
            "Ambiguous installer exit codes require supporting evidence");
        await CompatibilityTests();
        bool wrapped = false;
        foreach (var (buttonText, expected) in new[] { ("Skip and continue", RunningChoice.Skip),
            ("Cancel remaining updates", RunningChoice.Cancel), ("Close and update", RunningChoice.Close),
            ("Check again", RunningChoice.Check), ("Try without closing", RunningChoice.TryOpen) })
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dialog = OwnedWindows.Cast<Window>().Single(x => x.Title == "Application running");
                if (buttonText == "Skip and continue") captureView("running-app.local.png", (FrameworkElement)dialog.Content);
                if (buttonText == "Try without closing")
                {
                    dialog.FontSize = 19;
                    dialog.UpdateLayout();
                    var footer = Find<WrapPanel>(dialog).Single();
                    var controls = footer.Children.Cast<Button>().ToArray();
                    wrapped = controls.All(b => b.Margin.Top >= 6 && b.ActualWidth <= footer.ActualWidth) &&
                        controls.Last().TranslatePoint(new Point(), footer).Y > controls.First().ActualHeight;
                }
                var button = Find<Button>(dialog).FirstOrDefault(x => Equals(x.Content, buttonText));
                if (button == null) { dialog.DialogResult = false; return; }
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            Check(AskRunning(sample, RunningApplications.Image(sample)!, 1, buttonText == "Check again" ? "Close it manually." : "", this, true) == expected,
                "Running app choice " + buttonText);
        }
        Check(wrapped, "Large running-app buttons wrap with space between rows");
        await PreflightTests(sample);
        Note("Running application choices, administrator skips and installer explanation tests passed");

        var soft = App("Restart");
        soft.InstallScope = "machine";
        using (var continuing = new BatchSession([soft, third], probe: true))
        {
            Check(await continuing.Install(soft, progress) && continuing.WorkerId > 0 && !await continuing.Install(third, progress),
                "Helper must survive a restart-to-finish result");
        }

        int prompts = 0;
        List<Entry> approvalBatch = [batchWsl, .. batch];
        using var canceled = new BatchSession(approvalBatch)
        {
            Launch = info =>
            {
                Check(info.Verb == "runas", "Wrong approval request");
                prompts++;
                throw new System.ComponentModel.Win32Exception(1223);
            }
        };
        foreach (var app in approvalBatch.Where(x => x.NeedsAdmin))
        {
            try { await canceled.Install(app, progress); throw new Exception("Approval cancellation ignored"); }
            catch (BatchSkippedException ex) when (ex.Voluntary) { }
        }
        Check(prompts == 1 && canceled.WorkerId == 0, "Canceled approval must not repeat");
        Note("One administrator request and cancellation tests passed");

        var original = items;
        try
        {
            var companion = App("Editor");
            companion.InstallScope = "machine";
            items = [batchWsl, companion];
            using (var probe = new BatchSession(items, probe: true))
            {
                int worker = 0;
                int catalogChecks = 0, wslChecks = 0;
                await RunUpdates(items, async (item, status) =>
                {
                    var result = await probe.Install(item, status);
                    if (item == batchWsl) worker = probe.WorkerId;
                    return result;
                }, () => { catalogChecks++; return Task.FromResult(catalog); }, probe,
                    readWsl: () => { wslChecks++; return Task.FromResult("WSL version: 3.0.6.0"); });
                Check(worker != 0 && catalogChecks == 1 && wslChecks == 1 && companion.Current == "2.0" &&
                    batchWsl.Current == "3.0.6.0" && lastResults!.Window.Title == "Updates complete",
                    "A user-scoped WSL offer joins the administrator queue and verifies independently of WinGet");
                lastResults!.Window.Close();
            }
            // Exercise the helper queue without elevation. Inject the two
            // rejections after the helper has consumed each simulated job.
            var noScope = App("Unspecified");
            var after = App("Editor");
            noScope.InstallScope = after.InstallScope = "machine";
            items = [photo, noScope, after];
            using (var probe = new BatchSession(items, probe: true))
            {
                await RunUpdates(items, async (item, status) =>
                {
                    await probe.Install(item, status);
                    if (item != after) throw new BatchInstallException("0x8A150010", "No applicable installer");
                    return false;
                }, () => Task.FromResult(catalog), probe);
            }
            var summaryView = lastResults!;
            Check(photo.NeedsReview && !photo.Ready && !photo.Chosen && photo.Latest == "0.25.0" &&
                noScope.Ready && after.Current == "2.0" && !after.AwaitingCheck && Equals(summaryView.Retry.Content, "Retry failed (1)"),
                "Keep PhotoCraft scoped, allow an individual retry, and complete later administrator jobs");
            CancelConfirmation(false);
            summaryView.Retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(confirmation.Contains("Unspecified") && !confirmation.Contains("PhotoCraft") &&
                !Scanner.UpgradeCommand(noScope).ArgumentList.Contains("--scope") && summaryView.Window.IsVisible,
                "Single retry must ask for confirmation without the batch scope filter");
            summaryView.Window.Close();
            var verification = new TaskCompletionSource<string>();
            var backgroundTask = RunUpdates([App("Editor"), App("Player")], (_, _) => Task.FromResult(false), () => verification.Task);
            var results = installView!.Window;
            bool closed = false;
            results.Closed += (_, _) => closed = true;
            results.Hide();
            Check(installView.NeedsAlert, "Hidden results need a taskbar signal");
            WindowState = WindowState.Minimized;
            verification.SetResult(catalog);
            await backgroundTask;
            results.UpdateLayout();
            Check(WindowState != WindowState.Minimized && results.IsVisible && Body(results).Contains("2 verified   ·   0 failed   ·   0 skipped") &&
                !Body(results).Contains("Closing…"), "Show verified results after background updates");
            Find<Button>(results).Single(x => Equals(x.Content, "Close")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(closed && lastResults == null, "Close button dismisses the completed batch");
            foreach (bool released in new[] { false, true })
            {
                var dispatches = new List<string>();
                var checks = 0;
                await RunUpdates([App("Editor"), App("Player")], (item, _) =>
                {
                    dispatches.Add(item.Name);
                    return Task.FromResult(false);
                }, () => Task.FromResult(catalog), detectConflict: item =>
                    item.Name == "Editor" && (++checks == 1 || !released) ? new("test", 1, "Editor in use") : null);
                lastResults!.Window.UpdateLayout();
                Check(checks == 2 && (released
                    ? dispatches.SequenceEqual(["Player", "Editor"]) && Body(lastResults.Window).Contains("2 verified")
                    : dispatches.SequenceEqual(["Player"]) && Body(lastResults.Window).Contains("Editor in use") &&
                        Equals(lastResults.Retry.Content, "Retry skipped (1)")), "Bounded recheck and retry only after release");
                lastResults.Window.Close();
            }
            Note("Blocked apps skip ahead, recheck once and stay retryable if still busy");
            var adminBusy = App("AdminBusy");
            var adminReady = App("AdminReady");
            var userBusy = App("Player");
            adminBusy.InstallScope = adminReady.InstallScope = "machine";
            userBusy.InstallScope = "user";
            List<Entry> declinedBatch = [adminBusy, adminReady, userBusy];
            int approvals = 0, userChecks = 0, userInstalls = 0;
            var graceClock = new System.Diagnostics.Stopwatch();
            TimeSpan recheckedAfter = TimeSpan.Zero;
            using (var declinedSession = new BatchSession(declinedBatch, probe: true)
            {
                Launch = _ => { approvals++; throw new System.ComponentModel.Win32Exception(1223); }
            })
            {
                await RunUpdates(declinedBatch, (item, status) =>
                {
                    if (item != userBusy) return declinedSession.Install(item, status);
                    userInstalls++;
                    return Task.FromResult(false);
                }, () => Task.FromResult(catalog), declinedSession, detectConflict: item =>
                {
                    if (item == adminReady) return null;
                    if (item == userBusy)
                    {
                        if (++userChecks == 2) { recheckedAfter = graceClock.Elapsed; return null; }
                        graceClock.Start();
                    }
                    return new("fixture", 1, "Busy");
                });
                Check(approvals == 1 && userChecks == 2 && userInstalls == 1 && recheckedAfter >= TimeSpan.FromMilliseconds(100),
                    "Declined administrator jobs preserve the grace period for user updates");
                lastResults!.Window.Close();
            }
            Note("Mixed-scope grace period after declined elevation tests passed");
            var dispatchedBeforeStop = 0;
            var waitingToRetry = RunUpdates([App("Editor"), App("Player")], (item, _) =>
            {
                dispatchedBeforeStop++;
                return Task.FromResult(false);
            }, () => Task.FromResult(catalog), detectConflict: item =>
                item.Name == "Player" ? new("test", 1, "Player in use") : null);
            for (int i = 0; i < 200 && installView != null && !Body(installView.Window).Contains("Rechecking in"); i++)
                await Task.Delay(5);
            Check(installView != null && Body(installView.Window).Contains("Rechecking in"), "Grace period before rechecking the final app");
            stopAfterCurrent = true;
            tracking!.Cancel();
            await waitingToRetry;
            Check(dispatchedBeforeStop == 1 && lastResults!.Window.Title == "Update queue stopped", "Stop waiting cancels a pending recheck");
            lastResults!.Window.Close();
            foreach (bool stopEarly in new[] { false, true })
            {
                var first = App("Editor");
                var second = App("Middle");
                var last = App("Last");
                first.InstallScope = second.InstallScope = last.InstallScope = "machine";
                var personal = App("Player");
                personal.InstallScope = "user";
                List<Entry> mixed = [first, second, last, personal];
                using var probe = new BatchSession(mixed, probe: true);
                var dispatched = new List<Entry>();
                var attempts = 0;
                int worker = 0;
                bool same = true;
                await RunUpdates(mixed, async (item, status) =>
                {
                    dispatched.Add(item);
                    if (item == personal) return false;
                    var result = await probe.Install(item, status);
                    if (item == second)
                    {
                        worker = probe.WorkerId;
                        if (stopEarly) installView!.Stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    else same &= worker == probe.WorkerId;
                    return result;
                }, () => Task.FromResult(catalog), probe, detectConflict: item =>
                    item == last || item == first && ++attempts == 1 ? new("test", 1, "Busy") : null);
                Check(worker != 0 && same && probe.WorkerId == 0 && (stopEarly
                    ? dispatched.SequenceEqual([second]) && Equals(lastResults!.Retry.Content, "Retry skipped (3)")
                    : dispatched.SequenceEqual([second, personal, first]) && Equals(lastResults!.Retry.Content, "Retry skipped (1)")),
                    "Integrated deferral, one worker, personal jobs, remaining skips and queue stop");
                lastResults!.Window.Close();
            }
            var declined = App("Decline");
            declined.InstallScope = "machine";
            using (var termsProbe = new BatchSession([declined], probe: true))
            {
                await RunUpdates([declined], termsProbe.Install, () => Task.FromResult(catalog), termsProbe);
                Check(lastResults!.Window.Title == "Updates finished, 1 skipped" &&
                    Equals(lastResults.Retry.Content, "Retry skipped (1)"), "Declined terms are a user choice");
                lastResults.Window.Close();
            }
            var scanIssues = problems.Count;
            await RunUpdates([App("Editor")], (_, _) => Task.FromResult(false),
                () => Task.FromException<string>(new System.IO.IOException("Catalog unavailable")));
            Check(problems.Count == scanIssues && lastResults!.Window.Title == "Updates need attention",
                "Verification failures must not change the previous scan");
            lastResults!.Window.Close();

            items = [editor, fail, player];
            var start = new TaskCompletionSource<bool>();
            int calls = 0;
            var task = RunUpdates(items, (entry, _) =>
            {
                calls++;
                if (entry == fail) throw new InvalidOperationException("Installer reported an error.");
                return entry == editor ? start.Task : Task.FromResult(false);
            }, () => Task.FromResult(catalog));
            var view = installView!;
            view.Report(editor, new("Preparing installer"), notice.Heading, notice.Hint, true, false, "Show other installer");
            view.Window.UpdateLayout();
            Check(view.Window.Title.StartsWith(notice.Heading) && Body(view.Window).Contains(notice.Heading),
                "Show the earlier installer in progress, including when it has no visible window");
            captureView("waiting-installer.local.png", (FrameworkElement)view.Window.Content);
            view.Report(editor, new("Preparing installer"), notice.Heading, notice.Hint, true, true, "Show other installer");
            view.Window.FontSize = 19;
            view.Window.UpdateLayout();
            var buttons = Find<Button>(view.Window).Where(b => b.IsVisible).ToArray();
            Check(buttons.Length == 4 && buttons.All(b =>
            {
                var edge = b.TranslatePoint(new Point(b.ActualWidth, b.ActualHeight), view.Window);
                return edge.X <= view.Window.ActualWidth && edge.Y <= view.Window.ActualHeight;
            }), "Large-text installer controls fit");
            view.Window.FontSize = 14;
            view.Window.WindowState = WindowState.Minimized;
            Check(view.NeedsAlert, "Minimized results need a taskbar signal");
            start.SetResult(false);
            await task;
            Check(view.Window.WindowState == WindowState.Normal, "Restore minimized failure summary");
            view.Window.UpdateLayout();
            Check(calls == 3 && view.Retry.IsVisible && Body(view.Window).Contains("2 verified   ·   1 failed   ·   0 skipped"), "Failure summary");
            captureView("batch-results.local.png", (FrameworkElement)view.Window.Content);
            CancelConfirmation(false);
            view.Retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(confirmation.Contains("Fail") && !confirmation.Contains("Editor") && !confirmation.Contains("Player"), "Retry selection");
            Check(view.Window.IsVisible && fail.InstallScope == "", "Retry cancellation restores results and clears stale scope");
            Status("Checking", "", "", true);
            Check(!view.Retry.IsEnabled, "Disable retry while scanning");
            ShowSummary();
            Check(view.Retry.IsEnabled, "Restore retry after scanning");
            items = [];
            view.Retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            view.Window.UpdateLayout();
            Check(Body(view.Window).Contains("2 verified") && Body(view.Window).Contains("No matching updates remain"),
                "Retry after a rescan must preserve totals");
            closed = false;
            view.Window.Closed += (_, _) => closed = true;
            foreach (var decision in new[] { AppDecision.Skip, AppDecision.Cancel })
            {
                var gate = new TaskCompletionSource<AppDecision>();
                var invoked = new List<string>();
                task = RunUpdates([sample, App("Player")], (item, _) =>
                {
                    invoked.Add(item.Name);
                    return Task.FromResult(false);
                }, () => Task.FromResult(catalog), prepare: (item, _) =>
                    item == sample ? gate.Task : Task.FromResult(AppDecision.Proceed));
                view = installView!;
                gate.SetResult(decision);
                await task;
                Check(decision == AppDecision.Skip ? invoked.SequenceEqual(["Player"]) : invoked.Count == 0,
                    "Running app decision must control queue dispatch");
                Check(closed, "A new confirmed batch replaces previous results");
                if (decision == AppDecision.Skip)
                    Check(view.Retry.IsVisible && Equals(view.Retry.Content, "Retry skipped (1)") &&
                        view.Window.Title == "Updates finished, 1 skipped", "Voluntary skip is neutral and retryable");
                else Check(Equals(view.Retry.Content, "Retry skipped (2)"), "Cancel preserves every unstarted item");
                view.Window.Close();
            }
            async Task CheckRetry(bool voluntary)
            {
                var skip = App("Skipped");
                var error = App("Failed");
                var cancel = App("Cancel");
                var offers = voluntary ? new List<Entry> { skip, error, cancel } : [error, skip];
                await RunUpdates(offers, (entry, _) => entry == error
                    ? Task.FromException<bool>(new InvalidOperationException("Sample failure"))
                    : Task.FromException<bool>(new BatchSkippedException("Not eligible")),
                    () => Task.FromResult(catalog), prepare: (item, _) => Task.FromResult(
                        item == cancel ? AppDecision.Cancel : item == skip && voluntary ? AppDecision.Skip : AppDecision.Proceed));
                var finished = lastResults!;
                Check(Equals(finished.Retry.Content, voluntary ? "Retry updates (3)" : "Retry failed (1)"),
                    "Retry label must describe only eligible jobs");
                finished.Window.Close();
            }
            await CheckRetry(true);
            await CheckRetry(false);
            await RunUpdates([App("Editor")], (_, _) => throw new Exception("Unexpected dispatch"),
                () => Task.FromResult(catalog), prepare: (_, _) => Task.FromResult(AppDecision.Cancel));
            Check(lastResults!.Window.Title == "Update canceled" && Equals(lastResults.Retry.Content, "Retry skipped (1)"), "Single cancel result");
            lastResults.Window.Close();
            var gateStop = new TaskCompletionSource<AppDecision>();
            var stopped = RunUpdates([App("Editor"), App("Player")], (_, _) => throw new Exception("Unexpected dispatch"),
                () => Task.FromResult(catalog), prepare: (_, _) => gateStop.Task);
            view = installView!;
            view.Stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            gateStop.SetResult(AppDecision.Skip);
            await stopped;
            view.Window.UpdateLayout();
            Check(Body(view.Window).Contains("Queue stopped.") && Equals(view.Retry.Content, "Retry skipped (2)"),
                "Stop then skip should retain the stop reason");
            view.Window.Close();
            Note("Retry eligibility, voluntary stop and single cancel tests passed");
            var restart = new TaskCompletionSource<bool>();
            calls = 0;
            var pending = App("Editor");
            task = RunUpdates([pending, App("Player")], (_, _) => ++calls == 1 ? restart.Task : Task.FromResult(false), () => Task.FromResult(catalog));
            view = installView!;
            restart.SetResult(true);
            await task;
            Check(calls == 2 && view.Window.Title == "Restart required" && !view.Retry.IsVisible &&
                Body(view.Window).Contains("1 verified") && pending.Current == "1.0" && pending.Target == "2.0" && !pending.Ready,
                "Restart to finish must preserve versions and allow compatible updates");
            view.Window.Close();
            foreach (int code in new[] { 1641, unchecked((int)0x8A15010A), unchecked((int)0x8A15010B) })
            {
                calls = 0;
                var signal = new TaskCompletionSource<bool>();
                task = RunUpdates([App("Editor"), App("Player")], async (_, _) =>
                {
                    calls++;
                    await signal.Task;
                    return Scanner.InstallResult(code, "");
                }, () => Task.FromResult(catalog));
                view = installView!;
                signal.SetResult(true);
                await task;
                Check(calls == 1 && view.Window.Title == "Restart required", "Restart block");
                view.Window.Close();
            }
            var interrupted = App("Disconnect");
            interrupted.InstallScope = "machine";
            using (var broken = new BatchSession([interrupted, third], probe: true))
            {
                task = RunUpdates([interrupted, third], broken.Install, () => Task.FromResult(catalog), broken);
                view = installView!;
                await task.WaitAsync(TimeSpan.FromSeconds(12));
                view.Window.UpdateLayout();
                Check(interrupted.AwaitingCheck && !interrupted.Ready && !view.Retry.IsVisible &&
                    Body(view.Window).Contains("1 skipped") && stopAfterCurrent, "Disconnected installer must not allow immediate retry");
                view.Window.Close();
            }
            Note("Helper disconnect and Windows callback rejection tests passed");
            var stuck = new TaskCompletionSource<bool>();
            var hung = App("Stuck");
            calls = 0;
            task = RunUpdates([hung, App("Player")], (_, _) => { calls++; return stuck.Task; }, () => Task.FromResult(catalog));
            view = installView!;
            stopAfterCurrent = true;
            tracking!.Cancel();
            await task.WaitAsync(TimeSpan.FromSeconds(2));
            Check(!busy && !installing && !view.Retry.IsVisible && calls == 1 && !hung.Ready && hung.Current == "1.0" && !stuck.Task.IsCompleted,
                "Stop waiting must detach safely");
            stuck.SetResult(false);
            view.Window.Close();
            var (realSearch, realRetries, realLimit) = (searchWindows, windowsRetries, windowsLimit);
            try
            {
                windowsRetries = [TimeSpan.Zero, TimeSpan.Zero];
                // Earlier batch tests leave their own restart status behind.
                awaitingRestart.Clear();
                blockedGroups.Clear();
                restartPending = () => false;
                windowsRestart = false;
                async Task<(bool Verified, int Searches, string Text)> Confirm(bool optional, params Func<Entry, bool, List<Entry>>[] answers)
                {
                    var update = new Entry { Group = "Windows", Name = "Sample patch", UpdateId = "a.1", Target = "KB1", Optional = optional, State = optional ? "Optional" : "Update" };
                    items = [update];
                    int searches = 0;
                    searchWindows = filter => filter == "" ? answers[Math.Min(searches++, answers.Length - 1)](update, false) : answers[Math.Min(searches - 1, answers.Length - 1)](update, true);
                    await RunUpdates([update], (_, _) => Task.FromResult(false), () => Task.FromResult(catalog));
                    lastResults!.Window.UpdateLayout();
                    var text = Body(lastResults.Window);
                    lastResults.Window.Close();
                    return (items.Count == 0 && text.Contains("1 verified"), searches, text);
                }
                List<Entry> Offline(Entry _, bool optional) => throw new Exception("Network unavailable");
                List<Entry> Listed(Entry x, bool optional) => optional == x.Optional ? [x] : [];
                List<Entry> Gone(Entry _, bool optional) => [];
                List<Entry> Partial(Entry _, bool optional) => optional ? throw new Exception("Optional search failed") : [];
                List<Entry> Revised(Entry _, bool optional) => optional ? [] : [new() { UpdateId = "a.2" }];
                Check(await Confirm(false, Gone) is (true, 1, _), "Verify a Windows update once");
                Check(await Confirm(false, Offline, Listed, Gone) is (true, 3, _), "Verify again after a dropped connection or a late listing");
                Check(await Confirm(false, Offline) is (false, 3, var failed) && failed.Contains("could not confirm"), "Unconfirmed after every retry");
                Check(await Confirm(false, Listed) is (false, 3, var listed) && listed.Contains("still lists"), "Still listed after every retry");
                Check(items is [{ State: "Review" }] && !windowsRestart, "A listed update without a pending restart needs another check");
                restartPending = () => true;
                Check(await Confirm(false, Listed) is (false, 3, _) && windowsRestart && items is [{ State: Scanner.RestartRequired }] && awaitingRestart.Contains(items[0]), "A listed update waits for a pending restart");
                awaitingRestart.Clear();
                Check(await Confirm(false, Listed, Offline) is (false, 3, _) && items is [{ State: "Review" }] && awaitingRestart.Count == 0, "A listing followed by failed checks isn't a restart");
                windowsRetries = [TimeSpan.FromMinutes(5)];
                var stopping = Confirm(false, Listed);
                for (int i = 0; i < 250 && !log[0].Contains("checking again"); i++) await Task.Delay(20);
                tracking!.Cancel();
                Check(await stopping.WaitAsync(TimeSpan.FromSeconds(5)) is (false, 1, _) && items is [{ State: "Review" }] && awaitingRestart.Count == 0, "Stopping verification isn't a restart");
                restartPending = () => false;
                windowsRestart = true;
                windowsRetries = [TimeSpan.Zero, TimeSpan.Zero];
                Check(await Confirm(false, Listed) is (false, 3, _) && items is [{ State: "Review" }] && awaitingRestart.Count == 0, "An app's restart doesn't explain a listed Windows update");
                windowsRestart = false;
                int reads = 0;
                restartPending = () => ++reads > 1;
                Check(await Confirm(false, Listed) is (false, 3, _) && reads == 2 && windowsRestart && items is [{ State: Scanner.RestartRequired }], "Windows can ask for a restart late");
                restartPending = () => false;
                windowsRestart = false;
                awaitingRestart.Clear();
                Entry asks = new() { Group = "Windows", Name = "Asks for a restart", UpdateId = "p.1", Target = "KB6", State = "Update", Source = "Windows Update" },
                    listedToo = new() { Group = "Windows", Name = "Still listed", UpdateId = "q.1", Target = "KB7", State = "Update", Source = "Windows Update" };
                items = [asks, listedToo];
                searchWindows = filter => filter == "" ? [new() { UpdateId = "q.1" }] : [];
                await RunUpdates([asks, listedToo], (x, _) => Task.FromResult(x == asks), () => Task.FromResult(catalog));
                lastResults!.Window.Close();
                Check(awaitingRestart.SequenceEqual([asks, listedToo]) && listedToo.State == Scanner.RestartRequired, "A listed update waits for the restart another update asked for");
                awaitingRestart.Clear();
                windowsRestart = false;
                // A check from before the installation is still running. Its answer is out of date.
                var oldCheck = new TaskCompletionSource<bool>();
                restartCheck = oldCheck.Task;
                restartPending = () => true;
                Entry failing = new() { Group = "Windows", Name = "Failing patch", UpdateId = "z.1", Target = "KB3", State = "Update", Source = "Windows Update" };
                items = [failing];
                await RunUpdates([failing], (_, _) => Task.FromException<bool>(new Exception("Install failed")), () => Task.FromResult(catalog));
                lastResults!.Window.Close();
                oldCheck.SetResult(false);
                Check(windowsRestart && failing.State == "Update" && awaitingRestart.Count == 0, "A failed Windows update can need a restart");
                windowsRetries = [TimeSpan.Zero, TimeSpan.Zero];
                restartPending = () => false;
                windowsRestart = false;
                awaitingRestart.Clear();
                Check(await Confirm(false, Partial) is (true, 1, _) && await Confirm(true, Partial, Gone) is (true, 2, _) && await Confirm(true, Partial) is (false, 3, _),
                    "An optional update needs the optional search");

                Check(await Confirm(true, Listed, Gone) is (true, 2, _), "Optional listing disappears");
                Check(await Confirm(false, Revised) is (false, 3, var revised) && revised.Contains("another revision"), "A newer revision is not verified");

                using var release = new ManualResetEventSlim();
                List<Entry> Slow(bool slow) { if (slow) release.Wait(TimeSpan.FromSeconds(20)); return []; }
                windowsLimit = TimeSpan.FromSeconds(1);
                Check(await Confirm(false, (_, optional) => Slow(optional)) is (true, 1, _), "A standard update doesn't wait for the optional search");
                Check(await Confirm(true, (_, optional) => Slow(optional)) is (false, 1, _) && windowsSearch is { Done: false }, "A slow optional search stays unconfirmed");
                release.Set();
                await windowsSearch!.All!;
                release.Reset();
                restartPending = () => true;
                Check(await Confirm(true, (x, optional) => optional ? Slow(true) : [x]) is (false, 1, _) && items is [{ State: "Review" }] && awaitingRestart.Count == 0, "One listing with a stuck optional search isn't a restart");
                restartPending = () => false;
                windowsRestart = false;
                release.Set();
                await windowsSearch!.All!;
                release.Reset();
                Check(await Confirm(false, (_, _) => Slow(true)) is (false, 1, _), "A slow standard search stays unconfirmed");
                var joined = WindowsSearch();
                Check(joined.All != null && !joined.Done, "A scan adds the optional search to one still running");
                release.Set();
                await joined.All!;
                release.Reset();
                var late = new Entry { UpdateId = "d.1" };
                searchWindows = filter => { if (filter != "") Slow(true); return filter == "" ? [late] : []; };
                var partial = await WindowsSearch().Offers(windowsLimit, default);
                Check(partial.Updates is [{ UpdateId: "d.1" }] && partial.Updates[0] != late && partial.OptionalProblem.Contains("timed out"), "Keep standard results when the optional search is slow");
                using (var skipped = new CancellationTokenSource())
                {
                    skipped.Cancel();
                    var kept = await windowsSearch!.Offers(windowsLimit, skipped.Token);
                    partial.Updates[0].Chosen = true;
                    Scanner.Unconfirmed(partial.Updates[0], "Changed");
                    Check(kept.Updates is [{ UpdateId: "d.1", Chosen: false, AwaitingCheck: false }] && (await windowsSearch.Offers(windowsLimit, skipped.Token)).Updates[0] is { Chosen: false, AwaitingCheck: false } && kept.OptionalProblem.Contains("skipped"), "Keep standard results when the check is skipped");
                }
                release.Set();
                await windowsSearch!.All!;
                release.Reset();
                // The standard search is still running when the scan starts waiting, which is the usual case.
                foreach (bool skip in new[] { false, true })
                {
                    for (int i = 0; i < 3; i++)
                    {
                        using var standardGate = new ManualResetEventSlim();
                        using var optionalGate = new ManualResetEventSlim();
                        using var stop = new CancellationTokenSource();
                        var both = WindowsSearches.Start(filter =>
                        {
                            (filter == "" ? standardGate : optionalGate).Wait(TimeSpan.FromSeconds(20));
                            return filter == "" ? [late] : [];
                        }, true);
                        // Let the optional search queue behind the standard one first, as it does in a scan.
                        await Task.Delay(150);
                        var offered = both.Offers(TimeSpan.FromSeconds(skip ? 10 : 1), stop.Token);
                        await Task.Delay(50);
                        standardGate.Set();
                        await both.Standard;
                        if (skip) { await Task.Delay(100); stop.Cancel(); }
                        var kept = await offered.WaitAsync(TimeSpan.FromSeconds(5));
                        Check(kept.Updates is [{ UpdateId: "d.1" }] && kept.OptionalProblem.Contains(skip ? "skipped" : "timed out"), "Keep standard results that arrive during the wait");
                        optionalGate.Set();
                        await both.All!;
                    }
                }
                int standardRuns = 0, optionalRuns = 0;
                searchWindows = filter =>
                {
                    if (filter == "") return [new() { UpdateId = $"run.{Interlocked.Increment(ref standardRuns)}" }];
                    if (Interlocked.Increment(ref optionalRuns) == 1) Slow(true);
                    return [];
                };
                var counted = searchWindows;
                var stuck1 = await WindowsSearch().Offers(windowsLimit, default);
                var stuck2 = await WindowsSearch().Offers(windowsLimit, default);
                Check(stuck1.Updates is [{ UpdateId: "run.1" }] && stuck2.Updates is [{ UpdateId: "run.2" }] && stuck2.OptionalProblem.Contains("timed out") && Volatile.Read(ref optionalRuns) == 1,
                    "A new scan repeats the standard search while an optional one is stuck");
                Check(await Confirm(false, Gone) is (true, 1, _), "A stuck optional search doesn't block a standard update");
                searchWindows = counted;
                var newest = WindowsSearch();
                release.Set();
                await newest.All!;
                Check(optionalRuns == 2, "Only the newest waiting optional search runs");
                windowsLimit = realLimit;
                windowsRetries = [TimeSpan.FromMinutes(5)];
                var canceling = Confirm(false, Offline);
                for (int i = 0; i < 250 && !log[0].Contains("checking again"); i++) await Task.Delay(20);
                Check(log[0].Contains("checking again"), "Announce the next check");
                tracking!.Cancel();
                Check(await canceling.WaitAsync(TimeSpan.FromSeconds(5)) is (false, 1, _) && log.Take(4).Any(x => x.Contains("Stopped waiting.")), "Stop waiting between checks");
                windowsRetries = [TimeSpan.Zero, TimeSpan.Zero];

                var earlier = new TaskCompletionSource<List<Entry>>();
                windowsSearch = new(earlier.Task, null);
                var waiting = Confirm(false, Gone);
                Check(!waiting.IsCompleted, "Wait for a search from before the installation");
                earlier.SetException(new Exception("Old search failed"));
                Check(await waiting is (true, 1, _), "Search again after the earlier search ends");
                earlier = new();
                windowsSearch = new(earlier.Task, null);
                waiting = Confirm(false, Listed);
                earlier.SetResult([]);
                Check(await waiting is (false, 3, _), "An earlier result can't verify an update");
                windowsSearch = new(new TaskCompletionSource<List<Entry>>().Task, null);
                waiting = Confirm(false, Gone);
                tracking!.Cancel();
                Check(await waiting.WaitAsync(TimeSpan.FromSeconds(5)) is (false, 0, _), "Stop waiting for an earlier search");
                var oldSearch = new TaskCompletionSource<List<Entry>>();
                windowsSearch = outdatedSearch = new(oldSearch.Task, null);
                searchWindows = filter => filter == "" ? [new() { UpdateId = "new.1" }] : [];
                var next = WindowsSearch();
                Check(next != outdatedSearch && !next.Standard.IsCompleted && WindowsSearch() == next, "A scan waits for a search from before an installation");
                oldSearch.SetResult([late]);
                Check((await next.Offers(TimeSpan.FromSeconds(10), default)).Updates is [{ UpdateId: "new.1" }], "A scan ignores results from before an installation");
                var beforeRestart = new TaskCompletionSource<List<Entry>>();
                windowsSearch = new(beforeRestart.Task, null);
                outdatedSearch = null;
                var restartPatch = new Entry { Group = "Windows", Name = "Restart patch", UpdateId = "r.1", Target = "KB5143899", Optional = true, State = "Optional", Source = "Windows Update", Help = KbArticles.Url("KB5143899") };
                awaitingRestart.Clear();
                items = [restartPatch];
                (group, tab) = (3, 0);
                await RunUpdates([restartPatch], (_, _) => Task.FromResult(true), () => Task.FromResult(catalog));
                lastResults!.Window.Close();
                Check(restartPatch is { DisplayState: "Restart required", Ready: false, NeedsReview: true } && restartPatch.Source == "Windows Update\nInstalled. Restart Windows to finish, then scan again." &&
                    Summary.Text == "Restart Windows to finish updating" && visible.SequenceEqual([restartPatch]), "The main page keeps the restart status");
                captureView("restart.local.png", (FrameworkElement)Content);
                items = [new() { Group = "Windows", UpdateId = "r.2", Target = "KB5143899" }, new() { Group = "Windows", UpdateId = "s.1", Name = "Other", Target = "KB1", State = "Update" }];
                KeepRestarts(items);
                ShowSummary();
                Check(items.Count == 2 && items.Contains(restartPatch) && Summary.Text == "1 automatic update" && Description.Text.StartsWith("Restart required"), "A new scan keeps the restart status");
                Issue("Windows Update", new Exception("Offline"), windowsPages);
                items = [];
                KeepRestarts(items);
                ShowSummary();
                Check(windowsRestart && Summary.Text == "Restart Windows to finish updating" && Description.Text.StartsWith("Check incomplete"), "A failed Windows check keeps the restart status");
                problems.Clear();
                awaitingRestart.Clear();
                windowsRestart = false;
                // WinGet offers the old version again until the restart. Another copy of the app keeps its own row.
                var restartApp = new Entry { Group = "Applications", Name = "Restart app", Key = "app", Package = "Sample.Restart", Current = "1.0", Target = "2.0", State = "Update", Source = "WinGet" };
                Entry Copy(string key) => new() { Group = "Applications", Name = "Restart app", Key = key, Package = "Sample.Restart", Current = "1.0", Target = "2.0", State = "Update" };
                items = [restartApp];
                group = 1;
                await RunUpdates([restartApp], (_, _) => Task.FromResult(true), () => Task.FromResult(catalog));
                lastResults!.Window.Close();
                items = [Copy("other"), Copy("app")];
                KeepRestarts(items);
                ShowSummary();
                Check(items.Count == 2 && items[0].Key == "other" && items[1] == restartApp && restartApp.DisplayState == "Restart required" && Description.Text.StartsWith("Restart required"), "A new scan keeps an app's restart status");
                items = [Copy("new-key")];
                KeepRestarts(items);
                Check(items.SequenceEqual([restartApp]), "An app keeps its restart status when its registration changes");
                var updated = Copy("other");
                (updated.Current, updated.Target, updated.State) = ("2.0", "", "Checked");
                items = [updated, Copy("new-key")];
                KeepRestarts(items);
                Check(items.SequenceEqual([updated, restartApp]), "Another copy of the app stays listed");
                // WinGet can move the offer to the other copy once the first one is updated.
                Entry first = Copy("first"), other = Copy("other");
                items = [first, other];
                await RunUpdates([first], (_, _) => Task.FromResult(true), () => Task.FromResult(catalog));
                lastResults!.Window.Close();
                awaitingRestart.Remove(first);
                (awaitingRestart[0], updated.Key) = (first, "first-new");
                items = [updated, other];
                KeepRestarts(items);
                Check(items.SequenceEqual([other, first]), "Another copy keeps its own offer");
                (first, other) = (Copy("first"), Copy(""));
                items = [first, other];
                await RunUpdates([first], (_, _) => Task.FromResult(true), () => Task.FromResult(catalog));
                lastResults!.Window.Close();
                awaitingRestart.Remove(first);
                awaitingRestart[0] = first;
                items = [updated, other];
                KeepRestarts(items);
                Check(items.SequenceEqual([other, first]), "Another copy without a key keeps its own offer");
                // Apps that WinGet lists without a registry entry have no key.
                var unkeyed = Copy("");
                (updated.Key, awaitingRestart[0]) = ("", unkeyed);
                items = [updated, Copy("")];
                KeepRestarts(items);
                Check(items.SequenceEqual([updated, unkeyed]), "An app without a key replaces its own offer");
                awaitingRestart[0] = restartApp;
                var secondApp = Copy("second");
                awaitingRestart.Add(secondApp);
                items = [];
                KeepRestarts(items);
                Check(items.SequenceEqual([restartApp, secondApp]), "Two copies both keep their restart status");
                awaitingRestart.Clear();
                group = 3;
                items = [new() { Group = "Windows", Name = "Blocked patch", UpdateId = "b.1", Target = "KB2", State = "Update", Source = "Windows Update" }];
                await RunUpdates([items[0]], (_, _) => Task.FromException<bool>(new RestartBeforeInstallException()), () => Task.FromResult(catalog));
                lastResults!.Window.Close();
                ShowSummary();
                Check(windowsRestart && Description.Text.StartsWith("Restart required"), "Report a restart needed before installing");
                group = 2;
                ShowSummary();
                Check(Summary.Text == "Restart Windows to finish updating", "Windows drivers wait for the same restart");
                group = 1;
                ShowSummary();
                Check(Summary.Text == "No automatic updates found", "A Windows restart doesn't affect Applications");
                var blockedApp = Copy("blocked");
                items = [blockedApp];
                await RunUpdates([blockedApp], (_, _) => Task.FromException<bool>(new RestartBeforeInstallException()), () => Task.FromResult(catalog));
                lastResults!.Window.Close();
                Check(Description.Text.StartsWith("Restart required"), "Applications reports a restart that blocked an app");
                blockedGroups.Clear();
                group = 3;
                items = [];
                ShowSummary();
                Check(Summary.Text == "Restart Windows to finish updating", "Report a restart Windows is waiting for");
                group = 4;
                ShowSummary();
                Check(Summary.Text == "No automatic updates found", "A Windows restart doesn't affect Hardware");
                windowsRestart = false;
                group = 0;
                next = WindowsSearch();
                beforeRestart.SetResult([late]);
                Check((await next.Offers(TimeSpan.FromSeconds(10), default)).Updates is [{ UpdateId: "new.1" }], "A scan after a restart notice ignores earlier results");
                windowsSearch = null;
                using (var holdOptional = new ManualResetEventSlim())
                {
                    var optionalWait = Confirm(true, (_, optional) => { if (optional) holdOptional.Wait(TimeSpan.FromSeconds(20)); return []; });
                    for (int i = 0; i < 250 && windowsSearch?.Standard.IsCompleted != true; i++) await Task.Delay(20);
                    tracking!.Cancel();
                    Check(await optionalWait.WaitAsync(TimeSpan.FromSeconds(5)) is (false, 1, _) && log.Take(4).Any(x => x.Contains("Stopped waiting.")) && !log.Take(4).Any(x => x.Contains("Check skipped")), "Stop waiting during the optional search");
                    holdOptional.Set();
                    await windowsSearch!.All!;
                }

                int before = problems.Count;
                var found = new List<Entry>();
                Check(await AddWindows(found, WindowsSearches.Start(filter => filter == "" ? [late] : throw new Exception("Optional offline"), true), default) &&
                    found is [{ UpdateId: "d.1" }] && problems.Count == before + 1 && logIssues.Contains(log[0]) && log[0].Contains("Optional offline"), "A failed optional search is an issue and keeps standard updates");
                Check(!await AddWindows(found, WindowsSearches.Start(_ => throw new Exception("Standard offline"), true), default) &&
                    found.Count == 1 && problems.Count == before + 2 && log[0].Contains("Standard offline"), "A failed standard search is an issue");
                problems.Clear();
                items = [];
                string Banner(int page) { group = page; ShowSummary(); return Summary.Text; }
                Issue("Publisher", new Exception("ASRock • Unavailable"), PublisherPages("ASRock • Unavailable"));
                Check(Banner(4) == "Scan incomplete" && Banner(0) == "Scan incomplete" && Banner(3) == "No automatic updates found" && Banner(1) == "No automatic updates found",
                    "A failed BIOS check affects only Hardware and Overview");
                problems.Clear();
                Issue("Windows Update", new Exception("Offline"), windowsPages);
                Check(Banner(3) == "Scan incomplete" && Banner(2) == "Scan incomplete" && Banner(4) == "No automatic updates found", "A failed Windows check affects Windows and Drivers");
                problems.Clear();
                Issue("Inventory", new Exception("Offline"));
                Check(Enumerable.Range(0, 5).All(x => Banner(x) == "Scan incomplete"), "A failed inventory affects every page");
                Check(InventoryPages("Store").SequenceEqual([1]) && InventoryPages("Drivers").SequenceEqual([2]) && InventoryPages("Patches").SequenceEqual([3]) &&
                    InventoryPages("Hardware").SequenceEqual([4]) && InventoryPages("Other").Length == 4, "Inventory problem pages");
                Check(PublisherPages("NVIDIA • x").SequenceEqual([2]) && PublisherPages("Google.Chrome • x").SequenceEqual([1]), "Publisher problem pages");
                problems.Clear();
                group = 0;

                var choice = new Entry { Group = "Windows", Name = "Optional patch", UpdateId = "b.1", Target = "KB5143899", Optional = true, State = "Optional" };
                var standard = new Entry { Group = "Windows", Name = "Standard patch", UpdateId = "c.1", Target = "KB3", State = "Update" };
                items = [choice, standard];
                (group, tab) = (0, 0);
                Query.Clear();
                ShowSummary();
                Check(visible.SequenceEqual([standard, choice]), "Automatic updates come first");
                void Row(Entry entry, bool label)
                {
                    Table.UpdateLayout();
                    var row = (DataGridRow)Table.ItemContainerGenerator.ContainerFromItem(entry);
                    Check(Find<Button>(row).Single(x => x.Name == "UpdateOne").IsVisible && Find<Border>(row).Single(x => x.Name == "StateLabel").IsVisible == label &&
                        (!label || Find<TextBlock>(row).Any(x => x.IsVisible && x.Text == "Optional")), "Status column for " + entry.Name);
                }
                Row(standard, false);
                Row(choice, true);
                captureView("optional.local.png", (FrameworkElement)Content);
                CancelConfirmation(false);
                Check(!ConfirmUpdates([choice]) && confirmation.Contains("Optional patch   •   Optional"), "Confirmation names an optional update");
                SelectAll.IsChecked = true;
                SelectVisible(SelectAll, new RoutedEventArgs());
                Check(!choice.Chosen && standard.Chosen && Equals(Action.Content, "Update all on PC (1)"), "Update all and select all leave optional updates out");
                choice.Chosen = true;
                SelectAll.IsChecked = false;
                SelectVisible(SelectAll, new RoutedEventArgs());
                Check(!choice.Chosen && !standard.Chosen, "Clearing select all clears optional updates");
                tab = 1;
                ShowSummary();
                Check(visible.SequenceEqual([standard]) && TabLabels()[1].EndsWith("  1"), "The Automatic tab leaves optional updates out");
                tab = 0;
                var driver = new Entry { Group = "Drivers", Name = "Sample driver", UpdateId = "e.1", Target = "2.0", State = "Update" };
                var unconfirmed = new Entry { Group = "Windows", Name = "Unconfirmed patch", UpdateId = "f.1", Target = "KB5", State = "Update" };
                Scanner.Unconfirmed(unconfirmed, "Unconfirmed.");
                items = [choice, standard, driver, unconfirmed, new() { Group = "Applications", Name = "Sample app", Package = "Sample.App", Target = "2.0" }, new() { Group = "Windows", Name = "KB1", Current = "KB1" }];
                ShowSummary();
                Tabs.Children[WindowsTab].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(visible.ToHashSet().SetEquals([choice, standard, driver, unconfirmed]) && TabLabels()[WindowsTab] == "Windows  4" && Description.Text == "2 manual   •   4 from Windows",
                    "Overview lists pending Windows updates");
                choice.Help = KbArticles.Url("KB5143899");
                Filter();
                Table.UpdateLayout();
                var article = Find<Button>((DataGridRow)Table.ItemContainerGenerator.ContainerFromItem(choice)).Single(x => x.Name == "ArticleButton");
                Check(article.IsVisible && article.TranslatePoint(new Point(article.ActualWidth, 0), Table).X <= Table.ActualWidth - 47, "KB link fits beside Optional and Update");
                captureView("windows-tab.local.png", (FrameworkElement)Content);
                SelectAll.IsChecked = true;
                SelectVisible(SelectAll, new RoutedEventArgs());
                Check(!choice.Chosen && standard.Chosen && driver.Chosen && !unconfirmed.Chosen && Selected.IsVisible && Equals(Selected.Content, "Update selected (2)"), "Select standard updates on the Windows tab");
                SelectAll.IsChecked = false;
                SelectVisible(SelectAll, new RoutedEventArgs());
                items = [];
                ShowSummary();
                Check(Empty.Text == "No pending Windows updates", "Empty Windows tab");
                Issue("Windows Update", new Exception("Offline"), windowsPages);
                ShowSummary();
                Check(Empty.Text.StartsWith("Windows check incomplete") && Description.Text.StartsWith("Check incomplete"), "The Windows tab reports a failed check");
                problems.Clear();
                group = 5;
                Check(TabLabels() is ["All games", _, "Review  0"], "Games keeps Review");
                group = 3;
                Check(TabLabels() is ["All items", _, "Manual  0"], "PC pages use Manual without a Windows tab");
                group = 0;
                // Double-digit counts at the minimum width stay on one row.
                items = [.. Enumerable.Range(0, 28).SelectMany(i => new Entry[]
                {
                    new() { Group = "Windows", Name = "Patch", UpdateId = "x." + i, Target = "KB" },
                    new() { Group = "Windows", Name = "Patch", UpdateId = "y." + i, Target = "KB5143899", Optional = true, Help = KbArticles.Url("KB5143899") },
                    new() { Group = "Games", Store = "Steam", IsClient = true, LauncherUpdate = true, Name = "Client" },
                    new() { Group = "Games", Store = "Steam", LauncherUpdate = true, State = "Pending", Name = "Game" }
                })];
                double normalWidth = Width;
                ShowSummary();
                Width = MinWidth;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                UpdateLayout();
                Check(Table.Columns.Sum(x => x.ActualWidth) <= Table.ActualWidth, "Table columns fit at the minimum width");
                var crowded = visible.First(x => x.HasArticle);
                Table.ScrollIntoView(crowded);
                Table.UpdateLayout();
                var link = Find<Button>((DataGridRow)Table.ItemContainerGenerator.ContainerFromItem(crowded)).Single(x => x.Name == "ArticleButton");
                double edge = link.TranslatePoint(new Point(link.ActualWidth, 0), Table).X, columns = Table.Columns.SkipLast(1).Sum(x => x.ActualWidth);
                Check(link.IsVisible && edge <= columns, $"KB link fits at the minimum width: {edge:N0} of {columns:N0}");
                Check(Tabs.Children.Cast<Button>().Select(x => x.TranslatePoint(new Point(), Tabs).Y).Distinct().Count() == 1, "Overview tabs fit at the minimum width");
                var banner = new TextBlock { Text = Description.Text, FontFamily = FontFamily, FontSize = Description.FontSize };
                banner.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Check(Description.Text == "28 manual   •   56 from Windows   •   28 games   •   28 launchers" && banner.DesiredSize.Width <= Description.ActualWidth,
                    $"The banner fits at the minimum width: {banner.DesiredSize.Width:N0} of {Description.ActualWidth:N0}");
                captureView("narrow-tabs.local.png", (FrameworkElement)Content);
                Width = normalWidth;
                UpdateLayout();
                tab = 0;
                items = [choice];
                ShowSummary();
                Check(!SelectAll.IsEnabled && Equals(Action.Content, "View manual items") && TabLabels()[2] == "Manual  1" && Description.Text.Contains("1 manual"), "An optional update alone is manual");
                choice.Chosen = true;
                Selection();
                Check(SelectAll is { IsEnabled: true, IsChecked: true } && Selected.IsEnabled && Equals(Selected.Content, "Update selected (1)"), "A ticked optional update can be cleared");
                SelectAll.IsChecked = false;
                SelectVisible(SelectAll, new RoutedEventArgs());
                Check(!choice.Chosen && !SelectAll.IsEnabled, "Clear a ticked optional update");
                ActionClick(Action, new RoutedEventArgs());
                Check(tab == 2 && visible.SequenceEqual([choice]), "Manual shows the optional update");
                tab = 0;
            }
            finally { restartPending = WindowsUpdates.RestartPending; blockedGroups.Clear(); awaitingRestart.Clear(); windowsRestart = false; (searchWindows, windowsRetries, windowsLimit, windowsSearch, outdatedSearch, lastOptional) = (realSearch, realRetries, realLimit, null, null, Task.CompletedTask); }
            Note("Optional Windows updates and repeated verification tests passed");
            Note("Batch warning, totals, retry and restart tests passed");
        }
        finally
        {
            items = original;
            ShowSummary();
        }
    }
}
