using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace ComputerUpdater;

internal static class GameUpdates
{
    internal static bool Eligible(Entry game) =>
        game is
        {
            Group: "Games", IsClient: false, StoreDetected: true, LauncherUpdate: true,
            State: "Pending" or "Paused" or "Queued", Store: GameStores.Steam or GameStores.Epic
        }
        && !string.IsNullOrWhiteSpace(game.Name);

    internal static uint? SteamId(Entry game)
    {
        if (!Eligible(game) || game.Store != GameStores.Steam || !game.Key.StartsWith("Steam App ", StringComparison.Ordinal)) return null;
        return uint.TryParse(game.Key[10..], out var id) && id != 0 && game.Key == $"Steam App {id}" ? id : null;
    }

    // Launch is a separate, explicit choice. Never use it as an update-only fallback.
    internal static string? PlayUri(Entry game)
    {
        if (!Eligible(game)) return null;
        if (game.Store == GameStores.Steam)
        {
            return SteamId(game) is uint id ? $"steam://rungameid/{id}" : null;
        }
        if (!Regex.IsMatch(game.EpicProductId, @"\A[\w.-]+:[\w.-]+:[\w.-]+\z") ||
            !game.EpicProductId.EndsWith(":" + game.Key, StringComparison.Ordinal)) return null;
        return $"com.epicgames.launcher://apps/{Uri.EscapeDataString(game.EpicProductId)}?action=launch&silent=false";
    }

    static readonly string[] Actions = ["Update", "Update now", "Resume", "Resume download", "Resume update", "Download now"];
    static readonly Condition Buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
    static bool Same(string a, string b) => a.Trim().Equals(b.Trim(), StringComparison.OrdinalIgnoreCase);

    static bool Matches(AutomationElement button, string title)
    {
        var info = button.Current;
        if (!info.IsEnabled || info.IsOffscreen) return false;
        if (Actions.Any(action => Same(info.Name, $"{action} {title}") || Same(info.Name, $"{title} – {action}"))) return true;
        if (!Actions.Any(action => Same(info.Name, action))) return false;

        // Only accept a generic button inside a single accessible game row.
        var parent = button;
        for (int depth = 0; depth < 5; depth++)
        {
            parent = TreeWalker.ControlViewWalker.GetParent(parent);
            if (parent == null) break;
            var kind = parent.Current.ControlType;
            if (kind == ControlType.Window || kind == ControlType.Document || kind == ControlType.List) break;
            if (kind != ControlType.ListItem && kind != ControlType.DataItem && kind != ControlType.Group) continue;
            if (Same(parent.Current.Name, title)) return true;
            if (kind == ControlType.Group) continue;
            var labels = parent.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            return labels.Cast<AutomationElement>().Any(x => Same(x.Current.Name, title));
        }
        return false;
    }

    internal static InvokePattern? FindAction(AutomationElement root, string title)
    {
        var candidates = root.FindAll(TreeScope.Descendants, Buttons).Cast<AutomationElement>()
            .Where(b => Matches(b, title)).Take(2).ToArray();
        if (candidates.Length != 1 || !candidates[0].TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) return null;
        return Matches(candidates[0], title) ? (InvokePattern)pattern : null;
    }

    static nint LauncherWindow(Entry client)
    {
        var processes = Process.GetProcessesByName("EpicGamesLauncher");
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (process.MainWindowHandle == 0) continue;
                    var exe = process.MainModule?.FileName;
                    if (exe == null) continue;
                    if (Same(exe, client.Icon)) return process.MainWindowHandle;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
                {
                    // Another launcher process may be exiting or inaccessible.
                }
            }
            return 0;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static async Task<bool> RequestOnly(Entry game, Entry client, CancellationToken token)
    {
        if (game.Store != GameStores.Epic || !Eligible(game) || !client.IsClient || game.Store != client.Store) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        // A splash or sign-in window can precede the library. Allow the full cold-start budget.
        timeout.CancelAfter(TimeSpan.FromSeconds(55));
        var stop = timeout.Token;
        // Keep cross-process UI Automation calls off the WPF dispatcher.
        var search = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(500, stop);
                var handle = LauncherWindow(client);
                if (handle == 0) continue;
                InvokePattern? action;
                try { action = FindAction(AutomationElement.FromHandle(handle), game.Name); }
                catch (Exception ex) when (ex is ElementNotAvailableException or System.Runtime.InteropServices.COMException
                    or InvalidOperationException or ArgumentException)
                { continue; }
                // Never repeat Invoke if the provider fails after receiving the action.
                if (action == null) continue;
                stop.ThrowIfCancellationRequested();
                action.Invoke();
                return true;
            }
            return false;
        }, stop);
        try { return await search.WaitAsync(stop); }
        catch (OperationCanceledException) { return false; }
    }
}
