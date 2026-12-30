using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace ComputerUpdater;

// Only connect to the desktop client's own local listener in this Windows session.
internal static class SteamSession
{
    internal const int Port = 8080;
    internal static bool Playing()
    {
        using var steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        if (steam?.GetValue("RunningAppID") is int id && id != 0) return true;
        using var apps = steam?.OpenSubKey("Apps");
        if (apps == null) return false;
        foreach (var name in apps.GetSubKeyNames())
        {
            using var app = apps.OpenSubKey(name);
            if (app?.GetValue("Running") is int running && running != 0) return true;
        }
        return false;
    }

    internal static bool Running()
    {
        var processes = Process.GetProcessesByName("steam");
        try { return processes.Any(p => p.SessionId == Session); }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    static readonly int Session = GetSession();
    static int GetSession() { using var p = Process.GetCurrentProcess(); return p.SessionId; }

    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int size, bool order, int family, int tableClass, uint reserved);

    internal static IEnumerable<(IPAddress Address, int Pid)> Listeners(byte[] table, bool ipv6)
    {
        // MIB_TCP{6}ROW_OWNER_PID uses network byte order for ports.
        int stride = ipv6 ? 56 : 24;
        int count = BitConverter.ToInt32(table);
        if (count < 0 || count > (table.Length - 4) / stride) throw new InvalidDataException();
        for (int i = 0; i < count; i++)
        {
            int row = 4 + i * stride;
            int port = row + (ipv6 ? 20 : 8);
            if (table[port] * 256 + table[port + 1] != Port) continue;
            var address = new IPAddress(table.AsSpan(row + (ipv6 ? 0 : 4), ipv6 ? 16 : 4));
            yield return (address, BitConverter.ToInt32(table, row + stride - 4));
        }
    }

    static byte[] Table(int family)
    {
        int size = 0;
        byte[]? table = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var error = GetExtendedTcpTable(table, ref size, false, family, 3, 0); // TCP_TABLE_OWNER_PID_LISTENER
            if (error == 0 && table != null) return table;
            if (error != 122 || size < 4 || size > 16_777_216) break;
            table = new byte[size];
        }
        throw new IOException("Windows could not verify the Steam connection.");
    }

    internal static int Owner(string exe)
    {
        var listeners = Listeners(Table(2), false).Concat(Listeners(Table(23), true)).ToArray();
        if (listeners.Length == 0) return 0;
        var owner = listeners[0].Pid;
        if (listeners.Any(x => !IPAddress.IsLoopback(x.Address) || x.Pid != owner) ||
            !listeners.Any(x => x.Address.Equals(IPAddress.Loopback)))
            throw new IOException("Port 8080 is shared or exposed outside localhost. Advanced updates are unavailable.");
        try
        {
            using var process = Process.GetProcessById(owner);
            var path = process.MainModule?.FileName ?? "";
            var folder = Path.GetDirectoryName(Path.GetFullPath(exe))!;
            if (process.SessionId != Session || !new[] { "cef.win64", "cef.win32" }.Any(arch =>
                Path.Combine(folder, "bin", "cef", arch, "steamwebhelper.exe").Equals(path, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Another application owns port 8080. Use standard updates or free that port.");
            return owner;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            throw new IOException("Couldn’t verify the application using port 8080. Use Steam Downloads or free the port and retry.", ex);
        }
    }

    internal static async Task VerifyPublisher(string path, CancellationToken token = default)
    {
        // Encode the path. PowerShell also ends single-quoted strings at curly quotes, which are valid in folder names.
        var script = "$env:PSModulePath=\"$PSHOME\\Modules\"; Import-Module \"$PSHOME\\Modules\\Microsoft.PowerShell.Security\\Microsoft.PowerShell.Security.psd1\" -ErrorAction Stop; " +
            "$file=[Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('" +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(path)) + "')); " +
            "$s=Get-AuthenticodeSignature -LiteralPath $file; if($s.Status -eq 'Valid' -and $s.SignerCertificate.Subject -match '^CN=Valve Corp(oration)?\\.?,' ){ 'Valve' }";
        var result = await Scanner.Run(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            15, token, "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        if (result.Trim() != "Valve") throw new IOException("Could not verify Valve’s signature. Check your Steam installation.");
    }

    // Only called from an explicit interactive restart confirmation, never from a timer.
    internal static async Task ExitStandardSession(string exe, CancellationToken token)
    {
        if (!Running() || Owner(exe) != 0) return;
        if (!Path.GetFileName(exe).Equals("steam.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The Steam installation path has changed. Refresh games.");
        await VerifyPublisher(exe, token);
        var games = GameStores.SteamLibrary(out var root);
        if (string.IsNullOrWhiteSpace(root) ||
            !Path.GetFullPath(Path.Combine(root, "steam.exe")).Equals(Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The Steam installation changed. Refresh games.");
        if (games.Any(x => x.Group == "Warning"))
            throw new IOException("Couldn’t verify all Steam libraries. Exit Steam yourself before retrying.");
        if (games.Any(x => x.State is "Updating" or "Installing") || Playing())
            throw new IOException("Steam is busy playing, installing or updating a game. Finish that activity before restarting Steam.");
        token.ThrowIfCancellationRequested();
        if (!Running() || Owner(exe) != 0) return;
        using var request = Process.Start(new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(exe))!,
            UseShellExecute = false,
            ArgumentList = { "-shutdown" }
        });
        for (int i = 0; i < 90; i++)
        {
            await Task.Delay(500, token);
            if (!Running() && (request == null || request.HasExited)) return;
        }
        throw new IOException("Steam has not finished closing. Check Steam for a prompt, then try again. No processes were forced to close.");
    }

    internal static async Task<int> Prepare(string exe, CancellationToken token, bool existingOnly = false)
    {
        if (!existingOnly && Playing()) throw new IOException("A Steam game is running. Try again after closing it.");
        int owner = Owner(exe);
        if (owner == 0)
        {
            if (existingOnly) throw new IOException("Steam’s live connection is unavailable.");
            if (Running()) throw new IOException("Steam is running in standard mode. Choose Steam → Exit when ready, then retry here. The updater won’t close Steam.");
            if (!File.Exists(exe) || !Path.GetFileName(exe).Equals("steam.exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Steam installation unavailable.");
            await VerifyPublisher(exe, token);
            token.ThrowIfCancellationRequested();
            if (Running() || Owner(exe) != 0) throw new IOException("Steam changed while connecting. Retry.");
            using var started = Process.Start(new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(exe))!,
                UseShellExecute = false,
                ArgumentList = { "-silent", "-cef-enable-debugging" }
            });
            for (int i = 0; i < 45 && owner == 0; i++)
            {
                await Task.Delay(1000, token);
                owner = Owner(exe);
            }
        }
        if (owner == 0) throw new IOException("Steam hasn’t opened the local connection. Finish signing in or updating Steam, then retry.");
        using var helper = Process.GetProcessById(owner);
        await VerifyPublisher(helper.MainModule!.FileName!, token);
        return owner;
    }
}
