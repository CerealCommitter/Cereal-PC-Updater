using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace ComputerUpdater;

// Windows Update Agent accepts Automation callbacks with a default dispatch method.
// Poll the job for progress on the worker thread, never on the WPF dispatcher.
[ComVisible(true), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IUpdateCallback
{
    [DispId(0)]
    void Invoke(object job, object args);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None), ComDefaultInterface(typeof(IUpdateCallback))]
public sealed class UpdateCallback : IUpdateCallback
{
    public void Invoke(object job, object args) { }
}

// OptionalProblem is set when the optional search failed, so its updates are unknown.
sealed record WindowsOffers(List<Entry> Updates, string OptionalProblem = "");

// Standard finishes first, so a slow optional search can't hold back or lose its results.
sealed record WindowsSearches(Task<List<Entry>> Standard, Task<WindowsOffers>? All)
{
    internal bool Done => All?.IsCompleted ?? Standard.IsCompleted;

    internal static WindowsSearches Start(Func<string, List<Entry>> search, bool optional, Task<List<Entry>>? standard = null, Task? previousOptional = null, Func<bool>? replaced = null)
    {
        var first = standard ?? Task.Run(() => search(""));
        _ = first.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        if (!optional) return new(first, null);
        var all = Task.Run(async () =>
        {
            var found = await first;
            // Only one optional search runs at a time, even if an earlier one is stuck.
            if (previousOptional != null) await previousOptional.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (replaced?.Invoke() == true) return new(found, "A newer search replaced this one.");
            // This continuation can run before others waiting for the standard results. Don't hold them up.
            return await Task.Run(() => WindowsUpdates.Combine(found, search));
        });
        _ = all.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        return new(first, all);
    }

    // Two scans can share a search. Each gets its own rows, so changes in one don't reach the other.
    internal async Task<WindowsOffers> Offers(TimeSpan limit, CancellationToken token)
    {
        var offers = await Wait(limit, token);
        return offers with { Updates = offers.Updates.ConvertAll(x => x.Copy()) };
    }

    // Each search has its own time limit.
    async Task<WindowsOffers> Wait(TimeSpan limit, CancellationToken token)
    {
        var standard = await Standard.WaitAsync(limit, token);
        if (All == null) return new(standard);
        try { return await All.WaitAsync(limit, token); }
        catch (TimeoutException) { return new(standard, "Search timed out. Scan again to retry."); }
        catch (OperationCanceledException) { return new(standard, "Check skipped. Scan again to retry."); }
    }
}

static class WindowsUpdates
{
    // Windows leaves these out unless they are requested by name.
    const string Optional = " and DeploymentAction='OptionalInstallation'";
    static dynamic Create(string progId) => Activator.CreateInstance(Type.GetTypeFromProgID(progId, true)!)!;
    static dynamic Search(dynamic session, string filter)
    {
        dynamic searcher = session.CreateUpdateSearcher();
        searcher.Online = true;
        dynamic result = searcher.Search("IsInstalled=0 and IsHidden=0" + filter);
        int code = result.ResultCode;
        if (code != 2) throw new Exception($"Windows Update search incomplete (result {code}).");
        return result.Updates;
    }
    internal static List<Entry> Search(string filter) => Read(Search(Create("Microsoft.Update.Session"), filter));
    internal static WindowsOffers Combine(List<Entry> standard, Func<string, List<Entry>> search)
    {
        var found = standard.ToList();
        try
        {
            foreach (var row in search(Optional).Where(x => found.All(y => y.UpdateId != x.UpdateId)))
            {
                row.Optional = true;
                row.State = "Optional";
                found.Add(row);
            }
            return new(found);
        }
        catch (Exception ex) { return new(found, string.IsNullOrWhiteSpace(ex.Message) ? "Optional update search failed." : ex.Message); }
    }
    // A pinned optional update is also left out of the standard search.
    internal static T Find<T>(Func<string, T> search, Func<T, int> count, Guid id, int revision)
    {
        string pin = $" and UpdateID='{id:D}' and RevisionNumber={revision}";
        var result = search(pin);
        return count(result) == 0 ? search(pin + Optional) : result;
    }
    static List<Entry> Read(dynamic updates)
    {
        var found = new List<Entry>();
        for (int i = 0; i < updates.Count; i++)
        {
            dynamic u = updates.Item(i);
            bool driver = (int)u.Type == 2;
            string title = u.Title;
            string id = u.Identity.UpdateID;
            var row = new Entry
            {
                Name = title,
                Group = driver ? "Drivers" : "Windows",
                Maker = "Microsoft",
                UpdateId = id + "." + u.Identity.RevisionNumber,
                Source = "Windows Update • " + id,
                Target = u.KBArticleIDs.Count > 0 ? "KB" + u.KBArticleIDs.Item(0) : "Revision " + u.Identity.RevisionNumber,
                State = "Update"
            };
            if (driver)
            {
                row.Key = u.DriverHardwareID ?? "";
                row.Maker = u.DriverManufacturer ?? "Windows Update";
                row.Target = title.Split(" - ").Last();
            }
            found.Add(row);
        }
        return found;
    }
    // True while Windows waits for a restart to finish earlier updates, even ones installed elsewhere.
    internal static bool RestartPending()
    {
        try { return Create("Microsoft.Update.SystemInfo").RebootRequired; }
        catch (Exception) { return false; }
    }
    // Titles of installed updates by KB number, from the local Windows Update history.
    internal static Dictionary<string, string> History()
    {
        var titles = new Dictionary<string, string>();
        try
        {
            dynamic searcher = Create("Microsoft.Update.Session").CreateUpdateSearcher();
            int count = searcher.GetTotalHistoryCount();
            if (count == 0) return titles;
            dynamic history = searcher.QueryHistory(0, count);
            for (int i = 0; i < history.Count; i++)
            {
                dynamic item = history.Item(i);
                if ((int)item.ResultCode != 2) continue;
                string title = item.Title ?? "";
                var kb = System.Text.RegularExpressions.Regex.Match(title, @"\bKB\d{5,8}\b");
                if (kb.Success) titles.TryAdd(kb.Value, title);
            }
        }
        catch (Exception) { /* The history only adds names. */ }
        return titles;
    }
    public static void MatchDrivers(List<Entry> updates, List<Entry> local)
    {
        foreach (var row in updates.Where(x => x.Group == "Drivers" && x.Key != ""))
            row.Current = local.FirstOrDefault(e => e.Group == "Drivers" &&
                e.Key.Equals(row.Key, StringComparison.OrdinalIgnoreCase))?.Current ?? "";
    }
    internal static Window TermsWindow(string title, string terms)
    {
        var work = SystemParameters.WorkArea;
        var window = new Window
        {
            Title = "Windows Update license terms",
            Topmost = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Width = Math.Min(680, work.Width),
            Height = Math.Min(580, work.Height),
            FontSize = 14,
            MinWidth = Math.Min(380, work.Width),
            MinHeight = Math.Min(300, work.Height)
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var decline = new Button { Content = "Decline", IsCancel = true, IsDefault = true, Padding = new Thickness(16, 8, 16, 8) };
        var accept = new Button
        {
            Content = "Accept and install",
            IsEnabled = !string.IsNullOrWhiteSpace(terms),
            Padding = decline.Padding,
            Margin = new Thickness(10, 0, 0, 0)
        };
        decline.Click += (_, _) => window.DialogResult = false;
        accept.Click += (_, _) => window.DialogResult = true;
        actions.Children.Add(decline);
        actions.Children.Add(accept);
        var heading = new TextBlock
        {
            Text = title,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 74,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        };
        var text = new TextBox
        {
            Text = terms,
            TextWrapping = TextWrapping.Wrap,
            IsReadOnly = true,
            Padding = new Thickness(10),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        System.Windows.Automation.AutomationProperties.SetName(text, "License terms");
        window.Content = MainWindow.TopToBottom(20, text, heading, text, actions);
        return window;
    }

    static bool? AcceptTerms(string title, string terms)
    {
        if (string.IsNullOrWhiteSpace(terms)) return null;
        bool? accepted = null;
        var thread = new Thread(() =>
        {
            try { accepted = TermsWindow(title, terms).ShowDialog() == true; }
            catch (Exception) { accepted = null; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return accepted;
    }

    internal static bool CallbackRejected(Exception ex) =>
        ex.HResult is unchecked((int)0x80004002) or unchecked((int)0x80070057);

    static dynamic RunJob(dynamic operation, bool download, InstallProgress progress)
    {
        var stage = progress.Stage = download ? "Downloading Windows update" : "Installing Windows update";
        var callback = new UpdateCallback();
        dynamic job;
        try
        {
            job = download ? operation.BeginDownload(callback, callback, null) : operation.BeginInstall(callback, callback, null);
        }
        catch (Exception ex) when (CallbackRejected(ex))
        {
            // The provider rejected the callback before creating a job.
            return download ? operation.Download() : operation.Install();
        }
        try
        {
            while (!(bool)job.IsCompleted)
            {
                try
                {
                    dynamic data = job.GetProgress();
                    int percent = data.PercentComplete;
                    if (percent is >= 0 and <= 100)
                    {
                        double received = download ? (double)data.CurrentUpdateBytesDownloaded : 0;
                        double total = download ? (double)data.CurrentUpdateBytesToDownload : 0;
                        string amount = total > 0 ? $"{received / 1048576:N1} / {total / 1048576:N1} MiB" : "";
                        progress.Receive(new(stage, percent / 100d, amount, Received: received, Total: total));
                    }
                }
                catch (Exception) { /* Optional telemetry cannot interrupt the active job. */ }
                Thread.Sleep(500);
            }
            return download ? operation.EndDownload(job) : operation.EndInstall(job);
        }
        finally
        {
            try { job.CleanUp(); }
            catch (COMException) { /* The final update result is authoritative. */ }
        }
    }

    public static int Install(string token, InstallProgress progress)
    {
        var parts = token.Split('.');
        if (parts.Length != 2 || !Guid.TryParse(parts[0], out var id) || !int.TryParse(parts[1], out var rev)) return 1;
        dynamic session = Create("Microsoft.Update.Session");
        dynamic installer = session.CreateUpdateInstaller();
        if (installer.RebootRequiredBeforeInstallation) throw new RestartBeforeInstallException();
        dynamic results = Find<object>(filter => Search(session, filter), x => (int)((dynamic)x).Count, id, rev);
        if (results.Count != 1) throw new Exception("Update no longer applicable. Scan again.");
        dynamic update = results.Item(0);
        if (!update.EulaAccepted)
        {
            progress.Stage = "Review Windows terms";
            var accepted = AcceptTerms((string)update.Title, (string)update.EulaText);
            if (accepted == null) throw new BatchSkippedException("Windows license terms could not be displayed.");
            if (accepted == false)
                throw new BatchSkippedException("Windows license terms were not accepted.", voluntary: true);
            progress.Stage = "Preparing download";
            update.AcceptEula();
        }
        dynamic collection = Create("Microsoft.Update.UpdateColl");
        collection.Add(update);
        dynamic downloader = session.CreateUpdateDownloader();
        downloader.Updates = collection;
        if ((int)RunJob(downloader, true, progress).ResultCode != 2) throw new Exception("Download failed.");
        if (installer.RebootRequiredBeforeInstallation) throw new RestartBeforeInstallException();
        installer.Updates = collection;
        dynamic result = RunJob(installer, false, progress);
        if ((int)result.ResultCode != 2) throw new Exception($"Installation failed (0x{(int)result.HResult:X8}).");
        return result.RebootRequired ? 3010 : 0;
    }
}
