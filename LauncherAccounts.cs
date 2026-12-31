using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ComputerUpdater;

internal enum SignIn { Unknown, Out, In }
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

    static bool Running(string name)
    {
        var found = Process.GetProcessesByName(name);
        foreach (var process in found) process.Dispose();
        return found.Length > 0;
    }

    static AccountStatus Steam()
    {
        using var steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        using var active = steam?.OpenSubKey("ActiveProcess");
        return Steam(Running("steam"), active?.GetValue("ActiveUser") as int?, steam?.GetValue("AutoLoginUser") is string { Length: > 0 });
    }

    // Steam can leave the last user behind after a crash, so the value only counts while Steam runs.
    internal static AccountStatus Steam(bool running, int? user, bool remembered) =>
        !running ? new(SignIn.Unknown, remembered ? "Steam is closed  ·  Account remembered" : "Steam is closed") :
        user == null ? new(SignIn.Unknown, "Couldn’t check sign-in") :
        user != 0 ? new(SignIn.In, "Signed in") : new(SignIn.Out, "Not signed in");

    static AccountStatus Epic()
    {
        var logs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"com.epicgames.eglv2\logs");
        var state = SignIn.Unknown;
        if (Directory.Exists(logs))
            foreach (var path in Directory.EnumerateFiles(logs, "EpicGamesLauncher_*.log").OrderByDescending(File.GetLastWriteTimeUtc).Take(5))
            {
                state = EpicState(path);
                if (state != SignIn.Unknown) break;
            }
        return Epic(Running("EpicGamesLauncher"), state);
    }

    internal static AccountStatus Epic(bool running, SignIn state) => state switch
    {
        SignIn.In => new(running ? SignIn.In : SignIn.Unknown, running ? "Signed in" : "Epic is closed  ·  Signed in last time"),
        SignIn.Out => new(SignIn.Out, "Not signed in"),
        _ => new(SignIn.Unknown, running ? "Sign-in not reported. Check Epic." : "Epic is closed")
    };

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, SignIn State)> epicLogs = new();

    // Epic's log grows to many megabytes. After the first read, only look at what was added.
    internal static SignIn EpicState(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = file.Length;
        var seen = epicLogs.GetValueOrDefault(path);
        if (length == seen.Length) return seen.State;
        if (length < seen.Length) seen = default;
        // Overlap, because the last line may have been incomplete. Repeated events keep their order.
        file.Position = Math.Max(0, seen.Length - 8192);
        using var reader = new StreamReader(file);
        var state = EpicState(reader, seen.State);
        epicLogs[path] = (length, state);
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
                    "Auth.Refresh.SessionEnded" or "EosClient.AuthListener.LoggedOutReceived" => SignIn.Out,
                _ => state
            };
        }
        return state;
    }

    // Legendary deletes this file when its account is removed.
    internal static AccountStatus Legendary(string? folder = null)
    {
        folder ??= Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config ? config :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), "legendary");
        var file = new FileInfo(Path.Combine(folder, "user.json"));
        return file.Exists && file.Length > 2 ? new(SignIn.In, "Sign-in saved") : new(SignIn.Out, "Not signed in");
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
            row.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = client.Name }, status } });
            panel.Children.Add(row);
            rows.Add((client.Name, status, open));
        }
        bool reading = false;
        async void Update(object? sender, EventArgs e)
        {
            if (reading) return;
            reading = true;
            try
            {
                var found = await Task.Run(() => rows.Select(x => accountStatus(x.Name)).ToArray());
                foreach (var (row, status) in rows.Zip(found))
                {
                    row.Open.Content = status.State == SignIn.In ? "Open" : "Open & sign in";
                    AutomationProperties.SetName(row.Open, $"{row.Open.Content}, {row.Name}, {status.Text}");
                    if (row.Status.Text == status.Text) continue;
                    row.Status.Text = status.Text;
                    row.Status.Foreground = ColorOf(status.Ink);
                    Announce(row.Status);
                }
            }
            finally { reading = false; }
        }
        static void Announce(UIElement element) =>
            System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(element)?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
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
        Check(Epic() == SignIn.Unknown && Epic("Auth.Restore.Started", "Auth.Refresh.Scheduled") == SignIn.Unknown &&
            Epic("User.AuthSignInCompleted result=\"failure\"") == SignIn.Unknown && Epic("Auth.Restore.SucceededLater") == SignIn.Unknown, "Epic unknown");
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
            File.WriteAllText(log, "x category=Auth.Restore.Succeeded a=1\n" + new string('-', 20000) + "\nx category=User.Auth");
            Check(LauncherAccounts.EpicState(log) == SignIn.In && LauncherAccounts.EpicState(log) == SignIn.In, "Epic log");
            File.AppendAllText(log, "SignOut a=1\n");
            Check(LauncherAccounts.EpicState(log) == SignIn.Out, "Epic log growth");
            File.WriteAllText(log, "x category=Auth.Restore.Started\n");
            Check(LauncherAccounts.EpicState(log) == SignIn.Unknown, "Epic log replaced");

            // The open window follows a sign-in made in the launcher.
            clients = [new() { Name = "Epic Games Launcher", Group = "Client" }, new() { Name = "Steam", Group = "Client" }];
            bool signedIn = false;
            accountStatus = name => name == "Steam" ? new(SignIn.In, "Signed in") : signedIn ? new(SignIn.In, "Signed in") : new(SignIn.Out, "Not signed in");
            string? problem = "not shown";
            _ = Dispatcher.BeginInvoke(async () =>
            {
                Window? win = null;
                for (int i = 0; i < 100 && win == null; i++) { await Task.Delay(50); win = OwnedWindows.Cast<Window>().SingleOrDefault(x => x.IsLoaded); }
                if (win == null) return;
                var content = (FrameworkElement)win.Content;
                static IEnumerable<DependencyObject> All(DependencyObject parent) => LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>().SelectMany(x => All(x).Prepend(x));
                int Count(string text) => All(content).Count(x => x is TextBlock { Text: var t } && t == text || x is Button { Content: string c } && c == text);
                async Task<bool> Wait(Func<bool> ready) { for (int i = 0; i < 120 && !ready(); i++) await Task.Delay(50); return ready(); }
                if (!await Wait(() => Count("Not signed in") == 1 && Count("Signed in") == 1 && Count("Open & sign in") == 1 && Count("Open") == 1)) problem = "first status";
                else
                {
                    screenshot(content);
                    signedIn = true;
                    problem = await Wait(() => Count("Signed in") == 2 && Count("Open") == 2) ? null : "live status";
                }
                win.DialogResult = false;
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
