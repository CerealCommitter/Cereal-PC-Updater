using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ComputerUpdater;

public partial class MainWindow
{
    sealed class SampleGitHub(Func<Uri, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(reply(request.RequestUri!));
    }

    sealed class StuckStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) { await Task.Delay(-1, token); return 0; }
        public override bool CanSeek => false;
    }

    async Task SelfUpdateTests(Action<FrameworkElement> screenshot)
    {
        static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException("Self update: " + message); }
        static async Task<bool> Rejects<T>(Func<Task> action) where T : Exception
        {
            try { await action(); return false; }
            catch (T) { return true; }
        }

        const string address = "https://github.com/CerealCommitter/Cereal-PC-Updater/releases/download/v9.0.0/CerealPCUpdater.exe";
        var hash = new string('a', 64);
        SelfUpdate.Asset? Asset(string url = address, string? digest = null, long size = 5, string name = "CerealPCUpdater.exe") =>
            UpdaterRelease.Parse(JsonSerializer.Serialize(new
            {
                tag_name = "v9.0.0", draft = false, prerelease = false,
                assets = new object?[] { null, new { name = name + ".sha256" }, new { name, state = "uploaded", size, digest = digest ?? "sha256:" + hash, browser_download_url = url } }
            })).Asset;
        Check(Asset() is { Size: 5 } listed && listed.Sha256 == hash && listed.Url.AbsoluteUri == address, "read the release file");
        Check(Asset("http://github.com/x") == null && Asset("https://github.com.example.com/x") == null && Asset("https://example.com/x") == null &&
            Asset(digest: "") == null && Asset(digest: "sha256:12") == null && Asset(size: 0) == null && Asset(size: SelfUpdate.MaxSize + 1) == null &&
            Asset(name: "Other.exe") == null, "ignore unsafe or incomplete files");

        var folder = Directory.CreateTempSubdirectory("SelfUpdate-");
        try
        {
            var exe = Path.Combine(folder.FullName, "Tool.exe");
            var payload = File.ReadAllBytes(Environment.ProcessPath!);
            var asset = new SelfUpdate.Asset(new(address), payload.Length, Convert.ToHexString(SHA256.HashData(payload)));
            var release = new UpdaterRelease.Release(UpdaterRelease.Current, "v" + UpdaterRelease.Current, asset);
            void Reset() { foreach (var file in folder.GetFiles()) file.Delete(); File.WriteAllText(exe, "old"); }
            bool Kept() => File.ReadAllText(exe) == "old" && folder.GetFiles().Length == 1;
            HttpClient Server(byte[] bytes, string redirect = "https://release-assets.githubusercontent.com/file") => new(new SampleGitHub(url =>
            {
                if (url.Host != "github.com") return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                var moved = new HttpResponseMessage(HttpStatusCode.Found);
                moved.Headers.Location = new(redirect);
                return moved;
            }));
            Task Get(HttpClient client, Version? version = null, CancellationToken token = default) =>
                SelfUpdate.Download(client, asset, version ?? release.Version, exe, null, token);

            Reset();
            var tampered = payload.ToArray();
            tampered[^1] ^= 1;
            Check(await Rejects<InvalidDataException>(() => Get(Server(tampered))) && Kept(), "reject a changed file");
            Check(await Rejects<InvalidDataException>(() => Get(Server(payload[..^1]))) && Kept(), "reject a short file");
            Check(await Rejects<InvalidDataException>(() => Get(Server([.. payload, 0]))) && Kept(), "reject a long file");
            Check(await Rejects<InvalidDataException>(() => Get(Server(payload), new Version(99, 0, 0))) && Kept(), "reject another version");
            Check(await Rejects<InvalidDataException>(() => Get(Server(payload, "https://example.com/file"))) && Kept(), "reject another host");
            Check(await Rejects<InvalidDataException>(() => Get(Server(payload, address))) && Kept(), "stop redirect loops");

            await Get(Server(payload));
            Check(await Rejects<IOException>(() => SelfUpdate.Install(exe, _ => throw new IOException("blocked"))) && Kept(), "restore the old version");

            // A new file that is briefly held still gets replaced. One that stays held is explained.
            async Task Hold(string path, int time)
            {
                var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                _ = Task.Delay(time).ContinueWith(_ => held.Dispose());
                await Task.Yield();
                throw new IOException("blocked");
            }
            await Get(Server(payload));
            Check(await Rejects<IOException>(() => SelfUpdate.Install(exe, path => Hold(path, 700))) && Kept(), "retry the restore");
            await Get(Server(payload));
            Check(await Rejects<InvalidDataException>(() => SelfUpdate.Install(exe, path => Hold(path, 1500), attempts: 2)) &&
                File.ReadAllText(SelfUpdate.Old(exe)) == "old", "explain a failed restore");
            await Task.Delay(1500);
            Reset();
            await Get(Server(payload));
            Check(await Rejects<OperationCanceledException>(() => SelfUpdate.Install(exe, _ => Task.CompletedTask, new(true))) && Kept(), "cancel before the swap");
            await Get(Server(payload));
            File.WriteAllText(SelfUpdate.Old(exe), "older");
            using (new FileStream(SelfUpdate.Old(exe), FileMode.Open, FileAccess.Read, FileShare.Read))
                Check(await Rejects<InvalidDataException>(() => SelfUpdate.Install(exe, _ => Task.CompletedTask)) && File.ReadAllText(exe) == "old", "wait for the previous version");
            Reset();

            // Nothing changes when the current file can't be renamed.
            await Get(Server(payload));
            using (new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check(await Rejects<IOException>(() => SelfUpdate.Install(exe, _ => Task.CompletedTask)) && File.ReadAllText(exe) == "old", "keep a file that cannot move");
            Check(Kept(), "discard the unused download");

            // Neither an error nor a clean exit counts as opening.
            Check(await Rejects<IOException>(() => SelfUpdate.Start(Path.Combine(Environment.SystemDirectory, "where.exe"), 300)) &&
                await Rejects<IOException>(() => SelfUpdate.Start(Path.Combine(Environment.SystemDirectory, "hostname.exe"), 300)), "require an open window");

            Reset();
            string? started = null;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => screenshot((FrameworkElement)OwnedWindows.Cast<Window>().Single().Content)));
            Check(RunSelfUpdate(release, exe, Server(payload), async path => { await Task.Delay(300); started = path; }) && started == exe &&
                File.ReadAllBytes(exe).AsSpan().SequenceEqual(payload) && File.ReadAllText(SelfUpdate.Old(exe)) == "old", "install and restart");
            await SelfUpdate.Cleanup(exe);
            Check(folder.GetFiles().Length == 1, "remove the previous version");

            Reset();
            // Acts once the window is ready, however long that takes.
            void Finish(Func<Window, Button[], bool> ready, Action<Window, Button[]> act) => Dispatcher.BeginInvoke(async () =>
            {
                while (true)
                {
                    await Task.Delay(50);
                    if (OwnedWindows.Cast<Window>().SingleOrDefault() is not { IsLoaded: true } win) continue;
                    var grid = (Grid)((Grid)win.Content).Children[0];
                    var buttons = ((Panel)grid.Children[^1]).Children.OfType<Button>().ToArray();
                    if (!ready(win, buttons)) continue;
                    act(win, buttons);
                    return;
                }
            });
            bool explained = false;
            Finish((_, buttons) => Equals(buttons[1].Content, "Close"), (win, buttons) => { explained = buttons[0].IsVisible; win.Close(); });
            Check(!RunSelfUpdate(release, exe, Server(tampered), _ => Task.CompletedTask) && explained && Kept(), "explain a failure");
            var stuck = new HttpClient(new SampleGitHub(_ => new(HttpStatusCode.OK) { Content = new StreamContent(new StuckStream()) }));
            Finish((_, _) => true, (_, buttons) => buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            Check(!RunSelfUpdate(release, exe, stuck, _ => Task.CompletedTask) && Kept(), "cancel a download");

            // The check offers the install and declining it changes nothing.
            sampleRelease = new(new Version(99, 0, 0), "v99.0.0", asset);
            bool offered = false;
            void Offers(params object[] expected)
            {
                offered = false;
                Finish((_, _) => true, (win, buttons) =>
                {
                    offered = win.Title == "Update available" && buttons.Select(x => x.Content).SequenceEqual(expected);
                    win.DialogResult = false;
                });
                UpdaterCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Offers("Not now", "View release on GitHub", "Download and install");
            Check(offered && UpdaterCheck.IsEnabled, "offer the new version");
            busy = true;
            try { Offers("Close", "View release on GitHub"); }
            finally { busy = false; }
            Check(offered, "wait for a scan or update");
            Note("Self update download, verification, swap, rollback and prompt tests passed");
        }
        finally
        {
            sampleRelease = null;
            folder.Delete(true);
        }
    }
}
