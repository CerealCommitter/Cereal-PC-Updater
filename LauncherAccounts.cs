using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ComputerUpdater;

// Unsure and Fresh only describe a log: a sign-in that Epic is still settling, and regular token checks without the sign-in itself.
internal enum SignIn { Unknown, Out, In, Unsure, Fresh }
internal sealed record AccountStatus(SignIn State, string Text)
{
    internal string Ink => State switch { SignIn.In => "#087467", SignIn.Out => "#A45209", _ => "#52637D" };
}

// Reads only whether an account is signed in. Names, IDs and tokens are never read out or kept.
internal static class LauncherAccounts
{
    internal static AccountStatus Read(string launcher)
    {
        try { return launcher == "Steam" ? Steam() : Epic(); }
        catch (Exception) // An unreadable launcher record must not interrupt the window.
        {
            return new(SignIn.Unknown, "Couldn’t check sign-in");
        }
    }

    // Other Windows users can have their own launcher running.
    static List<(int Id, DateTime Started)> Running(string name)
    {
        using var self = Process.GetCurrentProcess();
        var found = new List<(int, DateTime)>();
        foreach (var process in Process.GetProcessesByName(name))
            using (process)
                try { if (process.SessionId == self.SessionId) found.Add((process.Id, process.StartTime.ToUniversalTime())); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } // Just closed, or not readable.
        return found;
    }

    static AccountStatus Steam()
    {
        using var steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        using var active = steam?.OpenSubKey("ActiveProcess");
        var running = Running("steam");
        // Until Steam records its own process, the saved user belongs to an earlier run.
        var user = running.Any(x => x.Id == active?.GetValue("pid") as int?) ? active?.GetValue("ActiveUser") as int? : null;
        return Steam(running.Count > 0, user, steam?.GetValue("AutoLoginUser") is string { Length: > 0 });
    }

    internal static AccountStatus Steam(bool running, int? user, bool remembered) =>
        !running ? new(SignIn.Unknown, remembered ? "Steam is closed  ·  Account remembered" : "Steam is closed") :
        user == null ? new(SignIn.Unknown, "Sign-in not reported. Check Steam.") :
        user != 0 ? new(SignIn.In, "Signed in") : new(SignIn.Out, "Not signed in");

    static AccountStatus Epic()
    {
        var running = Running("EpicGamesLauncher");
        DateTime? started = running.Count > 0 ? running.Min(x => x.Started) : null;
        var logs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"com.epicgames.eglv2\logs");
        return Epic(started != null, EpicSession(logs, started));
    }

    // While Epic runs, only its current session counts. Older logs, or a running classic launcher, say nothing about it.
    internal static SignIn EpicSession(string logs, DateTime? started, Func<string, SignIn>? read = null)
    {
        DateTime? fresh = null;
        foreach (var (path, session, _) in GameStores.EpicLogs(logs).OrderByDescending(x => x.Session).ThenBy(x => x.Part).Take(5))
        {
            if (started is { } start && session < start.AddSeconds(-10) || fresh != null && session != fresh) break;
            SignIn state;
            try { state = (read ?? EpicState)(path); }
            catch (FileNotFoundException) { continue; } // Epic just renamed or deleted this part.
            // An older part can't speak for one that is locked. The window reads again in a few seconds.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return SignIn.Unknown; }
            if (state == SignIn.Unsure) return SignIn.Unknown;
            if (state is SignIn.In or SignIn.Out) return state;
            // The sign-in can be in an older part of the same session, or in one that Epic has deleted.
            if (state == SignIn.Fresh) fresh ??= session;
        }
        return fresh != null ? SignIn.In : SignIn.Unknown;
    }

    internal static AccountStatus Epic(bool running, SignIn state) => state switch
    {
        SignIn.In => new(running ? SignIn.In : SignIn.Unknown, running ? "Signed in" : "Epic is closed  ·  Signed in last time"),
        SignIn.Out => new(SignIn.Out, "Not signed in"),
        _ => new(SignIn.Unknown, running ? "Sign-in not reported. Check Epic." : "Epic is closed")
    };

    static readonly System.Collections.Concurrent.ConcurrentDictionary<(uint, ulong), (long Read, SignIn State)> epicLogs = new();

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct FileDetails
    {
        internal uint Attributes;
        internal long Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out FileDetails details);

    // Epic's log grows to many megabytes. After the first read, only look at complete lines that were added.
    internal static SignIn EpicState(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // A full log is renamed and replaced. The file's own ID follows the rename, while its name, header and creation time can repeat.
        if (!GetFileInformationByHandle(file.SafeFileHandle, out var details)) throw new IOException("Unreadable launcher log.");
        var id = (details.Volume, (ulong)details.IndexHigh << 32 | details.IndexLow);
        var seen = epicLogs.GetValueOrDefault(id);
        long length = file.Length;
        if (length < seen.Read) seen = default;
        file.Position = seen.Read;
        var added = new byte[length - seen.Read];
        int count = file.ReadAtLeast(added, added.Length, throwOnEndOfStream: false);
        int end = added.AsSpan(0, count).LastIndexOf((byte)'\n') + 1;
        if (end == 0) return seen.State;
        using var reader = new StreamReader(new MemoryStream(added, 0, end));
        var state = EpicState(reader, seen.State);
        epicLogs[id] = (seen.Read + end, state);
        return state;
    }

    static readonly Regex EpicEvent = new(@"\scategory=([A-Za-z.]+)(?:\s|$)", RegexOptions.NonBacktracking);

    // The last event wins. Quitting Epic doesn't write a sign-out event.
    internal static SignIn EpicState(TextReader log, SignIn state = SignIn.Unknown)
    {
        while (log.ReadLine() is { } line)
        {
            if (!line.Contains("category=Auth.", StringComparison.Ordinal) && !line.Contains("category=User.Auth", StringComparison.Ordinal) &&
                !line.Contains("category=EosClient.AuthListener.", StringComparison.Ordinal)) continue;
            state = EpicEvent.Match(line).Groups[1].Value switch
            {
                "Auth.Restore.Succeeded" or "EosClient.AuthListener.LoggedInReceived" => SignIn.In,
                "User.AuthSignInCompleted" when line.Contains("result=\"success\"", StringComparison.Ordinal) => SignIn.In,
                "Auth.Restore.NoToken" or "Auth.Restore.CredentialRejected" or "Auth.SignedOut" or "User.AuthSignOut" or
                    "Auth.Refresh.SessionEnded" or "Auth.Refresh.TimerSessionEnded" or "Auth.Refresh.TimerSignedOut" or
                    "Auth.Refresh.CredentialRejectedSignOut" or "Auth.Refresh.InvoluntarySignOutDetail" or
                    "EosClient.AuthListener.LoggedOutReceived" => SignIn.Out,
                "Auth.Restore.Started" => SignIn.Unsure,
                // After a full log is replaced, regular token checks are all that shows an ongoing sign-in.
                "Auth.Refresh.StaleCheckFresh" or "Auth.Refresh.RearmedStillFresh" when state == SignIn.Unknown => SignIn.Fresh,
                // These can recover, so stop claiming a sign-in until Epic reports one again.
                "Auth.Restore.TransientFailure" or "Auth.Restore.KeyringLocked" or "Auth.Restore.TokenReadFailed" or "Auth.Restore.AccountRejected" or
                    "Auth.Refresh.TokenRevoked" or "Auth.Refresh.NoRefreshToken" or "Auth.Refresh.Exhausted" or "Auth.Unauthenticated"
                    when state != SignIn.Out => SignIn.Unsure,
                _ => state
            };
        }
        return state;
    }

    // Legendary deletes this file when its account is removed.
    internal static AccountStatus Legendary(string? folder = null)
    {
        try
        {
            folder ??= Environment.GetEnvironmentVariable("LEGENDARY_CONFIG_PATH") is { Length: > 0 } custom ? custom :
                Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config ? config :
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), "legendary");
            var file = new FileInfo(Path.Combine(folder, "user.json"));
            return file.Exists && file.Length > 2 ? new(SignIn.In, "Sign-in saved") : new(SignIn.Out, "Not signed in");
        }
        catch (Exception) { return new(SignIn.Unknown, "Couldn’t check sign-in"); }
    }
}

public partial class MainWindow
{
    Func<string, AccountStatus> accountStatus = LauncherAccounts.Read;

    // Signing in happens in the launcher, so keep checking while this window is open.
    DispatcherTimer AccountRows(StackPanel panel)
    {
        var rows = new List<(string Name, TextBlock Status, Button Open)>();
        foreach (var client in clients.Where(x => x.Name is "Steam" or "Epic Games Launcher"))
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var open = Btn("Open & sign in", () => Open(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), @"shell:AppsFolder\" + client.Key));
            DockPanel.SetDock(open, Dock.Right);
            row.Children.Add(open);
            var status = new TextBlock { Text = "Checking…", FontSize = 13, Foreground = ColorOf("#52637D"), Margin = new Thickness(0, 2, 8, 0), TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            AutomationProperties.SetName(status, $"{client.Name}, Checking…");
            AutomationProperties.SetName(open, $"Open & sign in, {client.Name}");
            row.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = client.Name }, status } });
            panel.Children.Add(row);
            rows.Add((client.Name, status, open));
        }
        bool reading = false;
        var read = accountStatus;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        async void Update(object? sender, EventArgs e)
        {
            if (reading) return;
            reading = true;
            try
            {
                var found = await Task.Run(() => rows.Select(x => read(x.Name)).ToArray());
                if (!timer.IsEnabled) return; // The window closed.
                foreach (var (row, status) in rows.Zip(found))
                {
                    row.Open.Content = status.State == SignIn.In ? "Open" : "Open & sign in";
                    AutomationProperties.SetName(row.Open, $"{row.Open.Content}, {row.Name}, {status.Text}");
                    if (row.Status.Text == status.Text) continue;
                    row.Status.Text = status.Text;
                    row.Status.Foreground = ColorOf(status.Ink);
                    AutomationProperties.SetName(row.Status, $"{row.Name}, {status.Text}");
                    Announce(row.Status);
                }
            }
            finally { reading = false; }
        }
        static void Announce(UIElement element) =>
            System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(element)?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        timer.Tick += Update;
        timer.Start();
        Update(null, EventArgs.Empty);
        return timer;
    }

    void AccountTests(Action<FrameworkElement> screenshot)
    {
        static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException("Accounts: " + message); }
        static SignIn Epic(params string[] events) => LauncherAccounts.EpicState(new StringReader(string.Join("\n", events.Select(x =>
            $"2026-12-30T05:33:36.260371Z  INFO eglv2_lib::auth: src\\auth.rs:318: Sample category={x}"))));
        const string success = "User.AuthSignInCompleted method=\"browser\" result=\"success\"";
        Check(Epic("Auth.Restore.Succeeded duration_ms=3") == SignIn.In && Epic("Auth.Restore.NoToken", success) == SignIn.In &&
            Epic(success, "EosClient.AuthListener.LoggedInReceived", "EosClient.AuthListener.Exited") == SignIn.In, "Epic signed in");
        Check(Epic("Auth.Restore.NoToken") == SignIn.Out && Epic(success, "User.AuthSignOut") == SignIn.Out &&
            Epic("Auth.Restore.Succeeded", "Auth.Refresh.SessionEnded") == SignIn.Out && Epic("Auth.Restore.CredentialRejected") == SignIn.Out, "Epic signed out");
        Check(Epic() == SignIn.Unknown && Epic("Auth.Restore.Started", "Auth.Refresh.Scheduled") == SignIn.Unsure &&
            Epic("User.AuthSignInCompleted result=\"failure\"") == SignIn.Unknown &&
            Epic("Auth.Restore.Succeeded", "Auth.Refresh.TokenRevoked", "Auth.Refresh.StaleCheckFresh") == SignIn.Unsure && Epic("User.AuthSignOut", "Auth.Unauthenticated") == SignIn.Out &&
            Epic("Auth.Restore.Succeeded", "Auth.Refresh.TimerSignedOut") == SignIn.Out && Epic(success, "Auth.Refresh.TokenRevoked", success) == SignIn.In && Epic("Auth.Restore.SucceededLater") == SignIn.Unknown, "Epic unknown");
        Check(LauncherAccounts.Epic(false, SignIn.In).State == SignIn.Unknown && LauncherAccounts.Epic(true, SignIn.In).Text == "Signed in", "Epic closed");
        Check(LauncherAccounts.Steam(true, 5, true).State == SignIn.In && LauncherAccounts.Steam(true, 0, true).State == SignIn.Out &&
            LauncherAccounts.Steam(true, null, true).State == SignIn.Unknown && LauncherAccounts.Steam(false, 5, true).State == SignIn.Unknown, "Steam status");
        var folder = Directory.CreateTempSubdirectory("Accounts-");
        var oldClients = clients;
        var oldStatus = accountStatus;
        try
        {
            Check(LauncherAccounts.Legendary(folder.FullName).State == SignIn.Out, "Legendary signed out");
            File.WriteAllText(Path.Combine(folder.FullName, "user.json"), "{\"sample\":1}");
            Check(LauncherAccounts.Legendary(folder.FullName).State == SignIn.In, "Legendary signed in");

            var log = Path.Combine(folder.FullName, "epic.log");
            File.WriteAllText(log, "x category=Auth.Restore.Succeeded a=1\n" + new string('-', 20000) + "\nx category=User.AuthSignOut");
            Check(LauncherAccounts.EpicState(log) == SignIn.In && LauncherAccounts.EpicState(log) == SignIn.In, "Epic log");
            File.AppendAllText(log, "Later a=1\n");
            Check(LauncherAccounts.EpicState(log) == SignIn.In, "Epic unfinished line");
            File.AppendAllText(log, "x category=User.AuthSignOut a=1\n");
            Check(LauncherAccounts.EpicState(log) == SignIn.Out, "Epic log growth");
            File.WriteAllText(log, "x category=Auth.Restore.Started\n");
            Check(LauncherAccounts.EpicState(log) == SignIn.Unsure, "Epic log replaced");
            // A replacement can repeat the old header and creation time, and be longer by the next read.
            string header = new string('=', 700) + "\n";
            File.WriteAllText(log, header + "x category=Auth.Restore.Succeeded a=1\n");
            Check(LauncherAccounts.EpicState(log) == SignIn.In, "Epic log header");
            var created = File.GetCreationTimeUtc(log);
            File.Move(log, log + ".1");
            File.WriteAllText(log, header + "x category=User.AuthSignOut a=1\n" + new string('-', 30000) + "\n");
            File.SetCreationTimeUtc(log, created);
            Check(LauncherAccounts.EpicState(log + ".1") == SignIn.In, "Epic renamed log");
            Check(LauncherAccounts.EpicState(log) == SignIn.Out, "Epic longer log replaced");

            // A running launcher only counts events from its own session.
            void Session(string time, string name) => File.WriteAllText(Path.Combine(folder.FullName, $"EpicGamesLauncher_2026-12-30_{time}.log"), $"x category={name}\n");
            var start = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
            Session("08-00-00", "Auth.Restore.Succeeded");
            Check(LauncherAccounts.EpicSession(folder.FullName, null) == SignIn.In && LauncherAccounts.EpicSession(folder.FullName, start) == SignIn.Unknown, "Epic earlier session");
            Session("12-00-01", "Auth.Restore.Started");
            Check(LauncherAccounts.EpicSession(folder.FullName, start) == SignIn.Unknown, "Epic restore pending");
            Session("12-00-02", "Auth.Restore.Succeeded");
            Session("12-30-00", "Auth.Refresh.Scheduled");
            Check(LauncherAccounts.EpicSession(folder.FullName, start) == SignIn.In, "Epic current session");
            // Epic renames a full log to .log.1, continues in a new .log and later deletes the part with the sign-in.
            var part = Path.Combine(folder.FullName, "EpicGamesLauncher_2026-12-30_12-30-00.log");
            void Parts(string older, string newer) { File.Delete(part); File.Delete(part + ".1"); File.WriteAllText(part + ".1", $"x category={older} a=1\n"); File.WriteAllText(part, $"x category={newer} a=1\n"); }
            SignIn Current() => LauncherAccounts.EpicSession(folder.FullName, start.AddMinutes(30));
            Parts("Auth.Restore.Succeeded", "Auth.Other");
            Check(Current() == SignIn.In, "Epic sign-in in the older part");
            Parts("Auth.Refresh.Scheduled", "Auth.Refresh.StaleCheckFresh");
            Check(Current() == SignIn.In, "Epic sign-in deleted with an old part");
            Parts("Auth.Refresh.Scheduled", "Auth.Refresh.RearmedStillFresh");
            Check(Current() == SignIn.In, "Epic regular token check");
            using (File.Open(part + ".1", FileMode.Open, FileAccess.Read, FileShare.None)) Check(Current() == SignIn.Unknown, "Epic older part locked");
            Parts("Auth.Restore.Succeeded", "User.AuthSignOut");
            Check(Current() == SignIn.Out, "Epic sign-out in the current part");
            using (File.Open(part, FileMode.Open, FileAccess.Read, FileShare.None)) Check(Current() == SignIn.Unknown, "Epic current part locked");
            Check(LauncherAccounts.EpicSession(folder.FullName, start.AddMinutes(30), x => x == part ? throw new FileNotFoundException() : LauncherAccounts.EpicState(x)) == SignIn.In, "Epic part renamed");
            Parts("Auth.Refresh.Scheduled", "Auth.Refresh.RearmedStillFresh");
            Session("12-15-00", "User.AuthSignOut");
            Check(LauncherAccounts.EpicSession(folder.FullName, null) == SignIn.In, "Epic earlier sign-out does not count");
            Parts("User.AuthSignOut", "Auth.Other");
            Check(Current() == SignIn.Out, "Epic sign-out in the older part");
            Parts("Auth.Refresh.TokenRevoked", "Auth.Refresh.StaleCheckFresh");
            Check(Current() == SignIn.Unknown, "Epic doubt in the older part");
            Parts("Auth.Refresh.Scheduled", "Auth.Refresh.Scheduled");
            Check(Current() == SignIn.Unknown, "Epic session without a sign-in");

            // The open window follows a sign-in made in the launcher.
            clients = [new() { Name = "Epic Games Launcher", Group = "Client" }, new() { Name = "Steam", Group = "Client" }];
            bool signedIn = false;
            accountStatus = name => name == "Steam" ? new(SignIn.In, "Signed in") : signedIn ? new(SignIn.In, "Signed in") : new(SignIn.Out, "Not signed in");
            string? problem = "not shown";
            _ = Dispatcher.BeginInvoke(async () =>
            {
                Window? win = null;
                try
                {
                    async Task<bool> Wait(Func<bool> ready) { for (int i = 0; i < 200 && !ready(); i++) await Task.Delay(50); return ready(); }
                    if (!await Wait(() => (win = OwnedWindows.Cast<Window>().FirstOrDefault(x => x.IsLoaded)) != null)) return;
                    var content = (FrameworkElement)win!.Content;
                    static IEnumerable<DependencyObject> All(DependencyObject parent) => LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>().SelectMany(x => All(x).Prepend(x));
                    int Count(string text) => All(content).Count(x => x is TextBlock { Text: var t } && t == text || x is Button { Content: string c } && c == text);
                    problem = "first status";
                    if (!await Wait(() => Count("Not signed in") == 1 && Count("Signed in") == 1 && Count("Open & sign in") == 1 && Count("Open") == 1)) return;
                    screenshot(content);
                    signedIn = true;
                    problem = await Wait(() => Count("Signed in") == 2 && Count("Open") == 2) ? null : "live status";
                }
                catch (Exception ex) { problem = ex.Message; }
                finally { foreach (var open in OwnedWindows.Cast<Window>().ToArray()) open.Close(); }
            });
            Check(!Accounts() && problem == null, problem ?? "dialog");
            Note("Account sign-in status tests passed");
        }
        finally
        {
            clients = oldClients;
            accountStatus = oldStatus;
            folder.Delete(true);
        }
    }
}
