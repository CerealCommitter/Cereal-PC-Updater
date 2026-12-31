using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ComputerUpdater;

// Downloads a release beside the running executable, verifies it, then swaps the two files.
// Windows lets a running executable be renamed but not overwritten.
internal static class SelfUpdate
{
    internal const string AssetName = "CerealPCUpdater.exe";
    internal const long MaxSize = 200L << 20;
    internal sealed record Asset(Uri Url, long Size, string Sha256);

    internal static string Fresh(string exe) => exe + ".update-new";
    internal static string Old(string exe) => exe + ".update-old";

    internal static bool Trusted(Uri url) => url is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo: "" } &&
        (url.Host == "github.com" || url.Host.EndsWith(".githubusercontent.com", StringComparison.Ordinal));

    internal static async Task Download(HttpClient client, Asset asset, Version version, string exe, IProgress<long>? progress, CancellationToken token)
    {
        var path = Fresh(exe);
        File.Delete(path);
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
            stall.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var response = await Request(client, asset.Url, stall.Token);
                await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    for (int read; (read = await source.ReadAsync(buffer, stall.Token)) > 0;)
                    {
                        stall.CancelAfter(TimeSpan.FromSeconds(30));
                        if ((total += read) > asset.Size) break;
                        hash.AppendData(buffer, 0, read);
                        await file.WriteAsync(buffer.AsMemory(0, read), stall.Token);
                        progress?.Report(total);
                    }
                    if (total != asset.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The download didn’t match the release on GitHub, so it was discarded. Try again.");
                    file.Flush(true);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new InvalidDataException("The download stopped responding. Check your connection and try again.");
            }
            var info = FileVersionInfo.GetVersionInfo(path);
            if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != version)
                throw new InvalidDataException("The downloaded file isn’t the version listed on GitHub, so it was discarded.");
            token.ThrowIfCancellationRequested();
        }
        catch { TryDelete(path); throw; }
    }

    static async Task<HttpResponseMessage> Request(HttpClient client, Uri address, CancellationToken token)
    {
        for (int hop = 0; ; hop++)
        {
            if (!Trusted(address) || hop > 3) throw new InvalidDataException("GitHub returned an unexpected download address.");
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd($"CerealPCUpdater/{UpdaterRelease.Current}");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } next)
            {
                response.Dispose();
                address = new Uri(address, next);
                continue;
            }
            if (response.IsSuccessStatusCode) return response;
            response.Dispose();
            throw new InvalidDataException("GitHub couldn’t provide the download. Try again later.");
        }
    }

    // The old version returns if the new one can't take its place or start.
    internal static async Task Install(string exe, Func<string, Task> start, CancellationToken token = default, int attempts = 40)
    {
        string fresh = Fresh(exe), old = Old(exe);
        try
        {
            token.ThrowIfCancellationRequested();
            // Another copy may have opened during the download.
            if (OtherCopyRunning(exe)) throw new InvalidDataException("Another copy of Cereal PC Updater is open. Close it, then try again.");
            if (File.Exists(old) && !TryDelete(old))
                throw new InvalidDataException("The previous version is still closing. Wait a moment, then try again.");
            File.Move(exe, old);
        }
        catch { TryDelete(fresh); throw; }
        try
        {
            File.Move(fresh, exe);
            await start(exe);
        }
        catch
        {
            // Antivirus or crash reporting can briefly hold a file that failed to start.
            for (int i = 1; ; i++)
            {
                try { File.Move(old, exe, true); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (i >= attempts)
                        throw new InvalidDataException($"The new version couldn’t start and the current version couldn’t be put back. Close this app, then rename {Path.GetFileName(old)} to {Path.GetFileName(exe)} in {Path.GetDirectoryName(exe)}, replacing the file there.", ex);
                }
                await Task.Delay(250);
            }
            TryDelete(fresh);
            throw;
        }
    }

    static string ReadyName(string exe) => @"Local\CerealPCUpdater-ready-" +
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(exe.ToUpperInvariant())))[..32];

    // Only an opened window proves the new version works. A running process may just be showing an error or .NET setup.
    // Later releases must keep calling Opened, or this version will restore itself.
    internal static async Task Start(string exe, int grace = 15000)
    {
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(exe));
        using var process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! })
            ?? throw new IOException("The new version didn’t start.");
        while (!process.HasExited)
        {
            if (ready.WaitOne(0)) return;
            await Task.Delay(100);
        }
        // .NET setup closes this process and opens the app again.
        for (int waited = 0; process.ExitCode == 0 && waited < grace; waited += 100)
        {
            if (ready.WaitOne(0)) return;
            await Task.Delay(100);
        }
        if (!ready.WaitOne(0)) throw new IOException("The new version closed before it finished opening.");
    }

    internal static void Opened(string exe)
    {
        if (EventWaitHandle.TryOpenExisting(ReadyName(exe), out var ready))
            using (ready) ready.Set();
        _ = Task.Run(() => Cleanup(exe));
    }

    // Another copy may be mid-update, or need this file to start its administrator helper.
    internal static bool OtherCopyRunning(string exe)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId) continue;
                try { if (string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true; }
                catch (InvalidOperationException) { } // Already closed.
                catch (Win32Exception) { return true; }
            }
        }
        return false;
    }

    // The previous version stays locked until it finishes closing.
    internal static async Task Cleanup(string exe)
    {
        for (int i = 0; i < 30 && File.Exists(Old(exe)) && !TryDelete(Old(exe)); i++) await Task.Delay(1000);
    }

    static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static string Explain(Exception ex) => ex switch
    {
        InvalidDataException => ex.Message,
        UnauthorizedAccessException => "Windows didn’t allow changes in the app’s folder. Move the app to a folder you can edit, such as Documents, or download the new version from GitHub.",
        HttpRequestException => "Couldn’t reach GitHub. Check your connection and try again.",
        Win32Exception => "Windows blocked the new version from starting, so the current version was kept.",
        _ => "The update couldn’t be installed, so the current version was kept. " + ex.Message
    };
}

public partial class MainWindow
{
    // Modal, so nothing else can start while the app is being replaced.
    bool RunSelfUpdate(UpdaterRelease.Release release, string exe, HttpClient client, Func<string, Task> start)
    {
        using var cancel = new CancellationTokenSource();
        bool working = true, done = false;
        var win = new Window
        {
            Owner = this,
            Title = "Updating Cereal PC Updater",
            Width = 520,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = Brushes.White,
            Foreground = ColorOf("#19233B"),
            FontFamily = FontFamily,
            FontSize = 14,
            Resources = Resources
        };
        var body = new StackPanel();
        var row = new UpdateProgressRow(body, $"Cereal PC Updater v{release.Version}");
        row.Display("Downloading", "Contacting GitHub…");
        var close = Btn("Cancel", () => win.Close());
        close.IsCancel = true;
        var page = Btn("View release on GitHub", () => Open(release.Url));
        page.Margin = new Thickness(0, 0, 10, 0);
        page.Visibility = Visibility.Collapsed;
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { page, close } };
        win.Content = new Grid { Background = Brushes.White, Children = { TopToBottom(24, body, body, footer) } };
        win.Closing += (_, e) =>
        {
            if (!working) return;
            e.Cancel = true;
            cancel.Cancel();
        };
        win.Loaded += async (_, _) =>
        {
            try
            {
                var asset = release.Asset!;
                var progress = new Progress<long>(bytes =>
                {
                    if (working && close.IsEnabled)
                        row.Display("Downloading", $"{bytes / 1048576d:N1} of {asset.Size / 1048576d:N1} MB", bytes / (double)asset.Size);
                });
                await SelfUpdate.Download(client, asset, release.Version, exe, progress, cancel.Token);
                close.IsEnabled = false;
                row.Display("Restarting", "The new version is verified and opening now…");
                await SelfUpdate.Install(exe, start, cancel.Token);
                done = true;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Note("Updater install • " + ex.Message, true);
                row.Display("Not updated", SelfUpdate.Explain(ex), attention: true);
                page.Visibility = Visibility.Visible;
                close.Content = "Close";
                close.IsEnabled = true;
                working = false;
                return;
            }
            working = false;
            win.Close();
        };
        win.ShowDialog();
        return done;
    }
}
