using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ComputerUpdater;

public partial class MainWindow
{
    InstallProgressView? lastResults;

    sealed class InstallProgressView
    {
        internal readonly Window Window;
        readonly MainWindow owner;
        readonly TextBlock heading = new() { FontSize = 22, FontWeight = FontWeights.SemiBold };
        readonly TextBlock status = PanelText("");
        readonly Button reveal, background, detach;
        internal readonly Button Stop, Retry;
        readonly Dictionary<Entry, string> outcomes = [];
        readonly Dictionary<BatchSession.Job, string> retryable = [];
        readonly Dictionary<Entry, UpdateProgressRow> rows;
        readonly Dictionary<Entry, string> versions;
        readonly Stopwatch elapsed = Stopwatch.StartNew();
        readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
        readonly ScrollViewer scroll;
        int index, total;
        bool retrying;
        string summary = "";
        bool finished, voluntarySkip;
        internal bool ReopenReminder { get; set; }
        internal bool Batch => rows.Count > 1;
        UpdateProgressRow? attention;
        internal string Position => $"{index} of {total}";

        readonly bool nativeWsl;
        internal InstallProgressView(MainWindow owner, List<Entry> batch, bool nativeWsl = false)
        {
            this.owner = owner;
            this.nativeWsl = nativeWsl;
            Window = new Window
            {
                Owner = owner,
                Tag = this,
                Title = "PC updates",
                Width = 570,
                SizeToContent = SizeToContent.Height,
                MaxHeight = Math.Clamp(owner.ActualHeight - 30, 260, 650),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.CanMinimize,
                Background = Brushes.White,
                FontFamily = owner.FontFamily,
                FontSize = 14,
                Foreground = ColorOf("#19233B"),
                Resources = owner.Resources
            };
            status.Margin = new Thickness(0, 4, 0, 14);
            var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 2, 0, 0) };
            background = Btn("Run in background", () =>
            {
                if (finished) Window.Close();
                else Window.Hide();
            }, true);
            reveal = Btn("Show installer", () =>
            {
                if (finished) owner.Dialog("Activity this session", owner.ActivityText(), owner: Window);
                else owner.RevealInstaller(owner, new RoutedEventArgs());
            });
            reveal.Visibility = Visibility.Collapsed;
            detach = Btn("Stop waiting", OfferStop);
            Retry = Btn("Retry failed", RetryUpdates);
            Retry.Visibility = Visibility.Collapsed;
            Stop = Btn("Stop after this", StopAfterCurrent);
            foreach (var button in new[] { reveal, detach, Stop, Retry, background })
            {
                button.Margin = new Thickness(6, 6, 0, 0);
                button.Padding = new Thickness(9, 9, 9, 9);
                footer.Children.Add(button);
            }
            var body = new StackPanel();
            versions = batch.ToDictionary(x => x, x => nativeWsl ? $"{x.Installed} → latest WSL release" :
                x.Current.Length == 0 ? x.Latest : $"{x.Installed} → {x.Latest}");
            rows = batch.ToDictionary(x => x, x => new UpdateProgressRow(body, x.Name));
            foreach (var entry in batch) rows[entry].Display("Queued", versions[entry]);
            scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Window.Content = new Grid { Background = Brushes.White, Children = { TopToBottom(24, scroll, heading, status, scroll, footer) } };
            Window.Closing += (_, e) =>
            {
                if (finished) return;
                e.Cancel = true;
                Window.Hide();
            };
            Window.PreviewKeyDown += (_, e) =>
            {
                if (!finished || e.Key != System.Windows.Input.Key.Escape) return;
                e.Handled = true;
                Window.Close();
            };
            Window.Closed += (_, _) =>
            {
                timer.Stop();
                if (owner.lastResults == this) owner.lastResults = null;
            };
            timer.Tick += (_, _) => UpdateTime();
            timer.Start();
            Window.Show();
        }

        TaskCompletionSource? deciding;
        internal Task Decision => deciding?.Task ?? Task.CompletedTask;

        internal void OfferStop()
        {
            if (finished || deciding != null || owner.installView != this || owner.tracking == null) return;
            var operation = owner.tracking;
            deciding = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                if (MessageBox.Show(Window, "An update is still in progress. Stop waiting and skip the remaining queue?\n\nThe current installer may keep running. Wait for it to finish and scan again before retrying.",
                "Stop waiting for updates?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes ||
                finished || owner.tracking != operation) return;
                owner.stopAfterCurrent = true;
                operation.Cancel();
            }
            finally { deciding.SetResult(); deciding = null; }
        }

        void StopAfterCurrent()
        {
            owner.stopAfterCurrent = true;
            Stop.IsEnabled = false;
            Stop.Content = "Stopping…";
            SetStatus($"{(retrying ? "Recheck" : "Update")} {Position}   ·   Queue stopping");
        }

        void RetryUpdates()
        {
            if (owner.busy) return;
            var remaining = owner.items.Where(x => x.Ready && retryable.ContainsKey(BatchSession.Job.From(x))).ToList();
            if (remaining.Count == 0)
            {
                Retry.Visibility = Visibility.Collapsed;
                SetStatus(summary + "\nNo matching updates remain. Scan again to check.");
                return;
            }
            owner.Apply(remaining, Window);
        }

        void UpdateTime()
        {
            var lines = summary.Split('\n', 2);
            status.Text = $"{lines[0]}   ·   {Duration(elapsed.Elapsed)} elapsed" + (lines.Length > 1 ? "\n" + lines[1] : "");
        }
        void SetStatus(string text) { summary = text; UpdateTime(); }

        internal void Show()
        {
            if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
            if (!Window.IsVisible) Window.Show();
            if (Window.WindowState == WindowState.Minimized) Window.WindowState = WindowState.Normal;
            Window.Activate();
        }

        nint Handle => new System.Windows.Interop.WindowInteropHelper(Window).Handle;
        internal bool NeedsAlert => !Window.IsVisible || Window.WindowState == WindowState.Minimized ||
            owner.WindowState == WindowState.Minimized || InstallerWindows.GetForegroundWindow() != Handle;

        internal void Notify(bool prompt)
        {
            bool alert = NeedsAlert;
            Show();
            if (owner.capture) return;
            bool background = InstallerWindows.FlashIfBackground(Handle);
            if (prompt && (alert || background)) System.Media.SystemSounds.Exclamation.Play();
        }

        internal void Start(Entry entry, bool retry = false, int deferred = 0)
        {
            if (!retry && RunningApplications.NoLocation(entry))
            {
                versions[entry] += "\nRunning-app check unavailable.";
                owner.Note($"{entry.Name} • {RunningApplications.Unchecked}");
            }
            if (retry && !retrying) { retrying = true; index = 0; }
            total = retry ? deferred : rows.Count;
            index++;
            heading.Text = retry ? "Rechecking apps that were in use" : "Updating your PC";
            SetStatus(retry ? $"Recheck {Position}" : $"Update {Position}" +
                (deferred == 0 ? "" : $"   ·   {deferred} to recheck"));
            Stop.Visibility = index < total || !retry && deferred > 0 ? Visibility.Visible : Visibility.Collapsed;
            rows[entry].Reveal();
        }

        internal void Defer(Entry entry, string reason)
        {
            rows[entry].Display("Deferred", versions[entry] + "\n" + reason + " Will recheck at the end.", attention: true);
        }

        internal void RecheckIn(TimeSpan left)
        {
            if (!owner.stopAfterCurrent)
                SetStatus($"Close apps in use   ·   Rechecking in {Math.Ceiling(left.TotalSeconds):0}s");
        }

        internal void Checking(Entry entry, string stage)
        {
            if (retrying && !owner.stopAfterCurrent) SetStatus($"Recheck {Position}");
            owner.Status(stage, entry.Name, "View progress", true);
            Window.Title = $"{stage} • {entry.Name}";
            rows[entry].Display(stage, versions[entry]);
        }

        internal void Report(Entry entry, InstallProgress.Reading reading, string phase, string hint, bool alert, bool canReveal,
            string revealLabel = "Show installer")
        {
            Window.Title = $"{(alert ? phase : reading.Label)} • {entry.Name}";
            reveal.Content = revealLabel;
            reveal.Visibility = canReveal ? Visibility.Visible : Visibility.Collapsed;
            string detail = versions[entry];
            if (!alert && reading.Amount.Length > 0) detail += "   ·   " + reading.Amount;
            if (hint.Length > 0) detail += "\n" + hint;
            rows[entry].Display(phase, detail, alert ? null : reading.Fraction, attention: alert);
        }

        internal void Installed(Entry entry)
        {
            reveal.Visibility = Visibility.Collapsed;
            rows[entry].Display("Awaiting verification", versions[entry] + "   ·   Installer finished");
        }

        internal void Problem(Entry entry, string phase, string detail, bool retryable = false, bool voluntary = false)
        {
            outcomes[entry] = phase;
            // RetryUpdates re-enters the WinGet confirmation flow. A native
            // WSL update must always be confirmed separately in item details.
            if (retryable && !nativeWsl) this.retryable[BatchSession.Job.From(entry)] = phase;
            reveal.Visibility = Visibility.Collapsed;
            if (voluntary) voluntarySkip = true;
            else attention ??= rows[entry];
            rows[entry].Display(phase, versions[entry] + "\n" + detail, attention: !voluntary);
        }

        internal void Verify(List<Entry> completed)
        {
            Stop.Visibility = Visibility.Collapsed;
            Window.Title = heading.Text = "Checking installed versions";
            SetStatus($"{completed.Count} of {rows.Count} installers succeeded");
            foreach (var entry in completed) rows[entry].Display("Verifying", versions[entry]);
            scroll.ScrollToTop();
        }

        internal void Verified(Entry entry)
        {
            outcomes[entry] = "Verified";
            rows[entry].Display("Updated", nativeWsl ? $"Verified WSL {entry.Current}" : versions[entry], 1, done: true);
        }

        internal void Finish(bool restart, bool uncertainInstaller = false)
        {
            finished = true;
            elapsed.Stop();
            timer.Stop();
            detach.Visibility = Stop.Visibility = reveal.Visibility = Visibility.Collapsed;
            background.Content = "Close";
            int Count(string state) => outcomes.Values.Count(x => x == state);
            int done = Count("Verified"), failed = Count("Failed"), skipped = Count("Skipped");
            bool success = !restart && attention == null && done == rows.Count;
            Window.Title = heading.Text = restart ? "Restart required" :
                owner.stopAfterCurrent ? (!Batch && voluntarySkip ? "Update canceled" : "Update queue stopped") :
                success ? "Updates complete" : voluntarySkip && attention == null ? $"Updates finished, {skipped} skipped" : "Updates need attention";
            string totals = $"{done} verified   ·   {failed} failed   ·   {skipped} skipped";
            int review = rows.Count - done - failed - skipped - Count("Restart required");
            if (review > 0) totals += $"   ·   {review} to review";
            if (Count("Restart required") > 0) totals += $"   ·   {Count("Restart required")} pending restart";
            if (restart) totals += "\nRestart Windows, then scan again for remaining updates.";
            else if (ReopenReminder && done > 0) totals += "\nYou can reopen the apps you closed for verified updates.";
            owner.Note("Batch results • " + totals);
            SetStatus(totals);
            if (retryable.Count > 0 && !restart && !uncertainInstaller)
            {
                string label = retryable.Values.All(x => x == "Failed") ? "Retry failed" :
                    retryable.Values.All(x => x == "Skipped") ? "Retry skipped" : "Retry updates";
                Retry.Content = $"{label} ({retryable.Count})";
                Retry.Visibility = Visibility.Visible;
            }
            if (failed > 0)
            {
                reveal.Content = "Activity";
                reveal.Visibility = Visibility.Visible;
            }
            if (success)
                owner.lastSuccess = $"{done} update{(done == 1 ? "" : "s")} verified at {DateTime.Now:t}";
            Notify(prompt: false);
            attention?.Reveal();
        }
    }
}
