using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ComputerUpdater;

public partial class MainWindow
{
    async Task PreflightTests(Entry sample)
    {
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
        }
        var dir = Directory.CreateTempSubdirectory("UpdaterEvidence-");
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(dir.FullName,
                @"Packages\Microsoft.DesktopAppInstaller_8wekyb3d8bbwe\LocalState\DiagOutputDir"));
            var file = Path.Combine(folder.FullName, $"{sample.Package}.{sample.Target}-26-12-30-13-38-52.log");
            string Read(string path) => UpdateErrors.LogEvidence(sample, "Installer log is available at: " + path, dir.FullName);
            foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode })
            {
                File.WriteAllText(file, new string('z', 70000) + "Greenshot is currently running.", encoding);
                Check(Read(file).Contains("currently running"), "Read diagnostic tail with correct encoding");
            }
            Check(Read(file + ".other") == "" && Read(file.Replace(sample.Target, "other")) == "" &&
                Read(Path.Combine(dir.FullName, Path.GetFileName(file))) == "", "Reject unrelated log paths");
            var link = file.Replace("13-38-52", "13-38-53");
            try
            {
                File.CreateSymbolicLink(link, file);
                Check(Read(link) == "", "Reject redirected log files");
            }
            catch (UnauthorizedAccessException) { Note("Symbolic link fixture unavailable"); }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 1314) { Note("Symbolic link fixture unavailable"); }
        }
        finally { dir.Delete(true); }

        var instance = new RunningApplications.Instance(123, 456, RunningApplications.Image(sample)!, 1, 789, false);
        Check(RunningApplications.ManualReason(sample, [instance with { Windows = 2 }]).Contains("Several") &&
            RunningApplications.ManualReason(sample, [instance with { Elevated = true }]).Contains("permissions") &&
            RunningApplications.ManualReason(sample, [instance, instance with { Pid = 124 }]).Contains("Several"),
            "Multiple windows or elevated instances require manual closure");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try { await RunningApplications.RequestClose(sample, [instance], stop.Token); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { }

        using (var cancelScan = new CancellationTokenSource())
        {
            var scan = Scanner.Run(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                12, cancelScan.Token, "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 10");
            cancelScan.CancelAfter(100);
            try { await scan.WaitAsync(TimeSpan.FromSeconds(4)); throw new Exception("Scan ignored cancellation"); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancelScan.Token) { }
        }

        static IEnumerable<Button> Buttons(DependencyObject root)
        {
            if (root is Button match) yield return match;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var b in Buttons(VisualTreeHelper.GetChild(root, i))) yield return b;
        }

        async Task Exercise(bool sent, bool cancel, bool retryClose = false)
        {
            var view = new InstallProgressView(this, [sample]);
            using var token = new CancellationTokenSource();
            int attempts = 0, dialogs = 0;
            bool invalid = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            timer.Tick += (_, _) =>
            {
                var dialog = view.Window.OwnedWindows.Cast<Window>().FirstOrDefault(x => x.IsVisible);
                if (dialog == null) return;
                var buttons = Buttons(dialog).ToList();
                if (buttons.Any(x => Equals(x.Content, "Skip and continue"))) invalid = true;
                var text = ++dialogs == 1 ? "Close and update" : !retryClose ? "Try without closing" :
                    dialogs == 2 ? "Check again" : "Close and update";
                if (dialogs == 2 && !buttons.Any(x => Equals(x.Content, "Check again"))) invalid = true;
                var next = buttons.SingleOrDefault(x => Equals(x.Content, text));
                if (dialogs > 3 || next == null) { invalid = true; dialog.DialogResult = false; }
                else next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            timer.Start();
            try
            {
                var outcome = await PrepareApplication(sample, view, token.Token,
                    _ => attempts == 0 || (!sent && attempts < 2) ? [instance] : [],
                    (_, _, ct) =>
                    {
                        attempts++;
                        if (cancel) token.Cancel();
                        ct.ThrowIfCancellationRequested();
                        return Task.FromResult(sent || attempts > 1);
                    }, helpers: () => attempts == 0 ? new("Child.exe", 1, "App helper still running") : null)
                    .WaitAsync(TimeSpan.FromSeconds(4));
                Check(!cancel && !invalid && attempts == (retryClose ? 2 : 1) &&
                    dialogs == (retryClose ? 3 : sent ? 1 : 2) && outcome == AppDecision.Proceed,
                    "Close request and immediate manual fallback");
                if (sent) Check(view.ReopenReminder, "Show reopening reminder after exit");
            }
            catch (OperationCanceledException) when (cancel && token.IsCancellationRequested) { }
            finally
            {
                timer.Stop();
                view.Problem(sample, "Skipped", "Fixture complete");
                view.Finish(false);
                view.Window.Close();
            }
        }
        await Exercise(true, false);
        await Exercise(false, false);
        await Exercise(false, false, retryClose: true);
        await Exercise(false, true);
        var batchView = new InstallProgressView(this, [sample, sample.Copy()]);
        int checks = 0;
        var prompt = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        prompt.Tick += (_, _) =>
        {
            var dialog = batchView.Window.OwnedWindows.Cast<Window>().FirstOrDefault(x => x.IsVisible);
            if (dialog == null) return;
            var buttons = Buttons(dialog).ToArray();
            var next = buttons.FirstOrDefault(x => Equals(x.Content, checks == 1 ? "Check again" : "Skip and continue"));
            if (next == null || buttons.Any(x => Equals(x.Content, "Close and update"))) dialog.DialogResult = false;
            else next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        prompt.Start();
        try
        {
            var decision = await PrepareApplication(sample, batchView, CancellationToken.None,
                helpers: () => { Interlocked.Increment(ref checks); return new("Helper", 1, "In use"); }).WaitAsync(TimeSpan.FromSeconds(5));
            Check(decision == AppDecision.Skip && checks == 2 && !batchView.ReopenReminder, "Check helper then skip without requesting closure");
        }
        finally
        {
            prompt.Stop();
            batchView.Finish(false);
            batchView.Window.Close();
        }
        Note("Installer log boundaries, close requests, fallback and cancellation tests passed");
    }
}
