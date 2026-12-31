using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;

namespace ComputerUpdater;

internal static class UpdaterRelease
{
    internal static readonly Version Current = new(typeof(UpdaterRelease).Assembly.GetName().Version!.ToString(3));
    internal static string WindowTitle => $"Cereal PC Updater v{Current}";
    const string Repo = "CerealCommitter/Cereal-PC-Updater";
    internal const string Releases = "https://github.com/" + Repo + "/releases";
    internal static readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 1024 * 1024
    };

    internal sealed record Release(Version Version, string Tag, SelfUpdate.Asset? Asset = null)
    {
        internal string Url => $"{Releases}/tag/{Tag}";
        internal string Status => Version > Current ? "Update available" :
            Version == Current ? "You’re up to date" : "You’re ahead of the latest release";
    }

    internal static Release Parse(string text)
    {
        using var response = JsonDocument.Parse(text);
        var root = response.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String ||
            tag.GetString() is not { Length: > 0 and < 40 } name ||
            !Regex.IsMatch(name, @"\A[vV]?[0-9]+\.[0-9]+\.[0-9]+\z") ||
            !Version.TryParse(name.TrimStart('v', 'V'), out var version))
            throw new InvalidDataException("GitHub did not return a recognized stable version.");
        return new(version, name, Download(root));
    }

    // Without a complete entry the app can only link to the release page.
    static SelfUpdate.Asset? Download(JsonElement root)
    {
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        foreach (var asset in assets.EnumerateArray())
        {
            string Text(string key) => asset.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            if (asset.ValueKind != JsonValueKind.Object || Text("name") != SelfUpdate.AssetName) continue;
            return Text("state") == "uploaded" && Regex.Match(Text("digest"), @"\Asha256:([0-9a-fA-F]{64})\z") is { Success: true } digest &&
                asset.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out long bytes) &&
                bytes is > 0 and <= SelfUpdate.MaxSize &&
                Uri.TryCreate(Text("browser_download_url"), UriKind.Absolute, out var url) && SelfUpdate.Trusted(url)
                ? new(url, bytes, digest.Groups[1].Value) : null;
        }
        return null;
    }

    internal static async Task<Release> Latest(CancellationToken token)
    {
        var address = new Uri($"https://api.github.com/repos/{Repo}/releases/latest");
        for (int hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd($"CerealPCUpdater/{Current}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var result = await client.SendAsync(request, token);
            if ((int)result.StatusCode is 301 or 302 or 307 or 308)
            {
                if (hop == 3) throw new InvalidDataException("GitHub redirected this request too many times.");
                address = Redirect(address, result.Headers.Location);
                continue;
            }
            return await Read(result, token);
        }
    }

    // GitHub redirects API requests after a repository or account rename. Never follow one to another host.
    internal static Uri Redirect(Uri from, Uri? location)
    {
        if (location != null && new Uri(from, location) is { Scheme: "https", Host: "api.github.com", IsDefaultPort: true, UserInfo: "" } next)
            return next;
        throw new InvalidDataException("GitHub returned an unexpected redirect.");
    }

    static async Task<Release> Read(HttpResponseMessage result, CancellationToken token)
    {
        if (result.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidDataException("No public stable release could be found. Try again later.");
        if (result.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new InvalidDataException("GitHub limited this request. Try again later or open Releases in your browser.");
        result.EnsureSuccessStatusCode();
        return Parse(await result.Content.ReadAsStringAsync(token));
    }
}

public partial class MainWindow
{
    UpdaterRelease.Release? sampleRelease;

    async void CheckUpdater(object sender, RoutedEventArgs e)
    {
        if (!UpdaterCheck.IsEnabled) return;
        UpdaterCheck.IsEnabled = false;
        UpdaterCheckLabel.Text = "Checking…";
        UpdaterCheck.ToolTip = "Check GitHub for a new version of Cereal PC Updater";
        AutomationProperties.SetName(UpdaterCheck, "Check for Cereal PC Updater updates");
        using var cancel = new CancellationTokenSource();
        void Stop(object? _, EventArgs args) => cancel.Cancel();
        Closed += Stop;
        UpdaterRelease.Release? offer = null;
        string heading, detail, brief, link = UpdaterRelease.Releases, button = "Open GitHub Releases";
        try
        {
            var release = capture ? sampleRelease ?? new UpdaterRelease.Release(UpdaterRelease.Current, "v" + UpdaterRelease.Current)
                                  : await UpdaterRelease.Latest(cancel.Token);
            heading = release.Status;
            brief = release.Version > UpdaterRelease.Current ? "Update available" : "Up to date";
            detail = $"Cereal PC Updater\nInstalled   v{UpdaterRelease.Current}\nLatest stable   v{release.Version}";
            if (release.Version > UpdaterRelease.Current)
            {
                if (release.Asset != null && Environment.ProcessPath?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true) offer = release;
                detail += offer != null
                    ? $"\n\nThe new version replaces this one in {Path.GetDirectoryName(Environment.ProcessPath)} and the app restarts. Your settings are kept."
                    : "\n\nDownload the new executable from GitHub Releases. Finish any active updates and close this app before replacing it.";
            }
            link = release.Url;
            button = "View release on GitHub";
        }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested) return;
            heading = "Couldn’t check for updates";
            brief = "Check failed";
            detail = ex is InvalidDataException ? ex.Message :
                "Couldn’t reach GitHub or read the release. Check your connection and try again.";
            Note("Updater check • " + ex.Message, true);
        }
        finally
        {
            Closed -= Stop;
            UpdaterCheckLabel.Text = "Check for updates";
            UpdaterCheck.IsEnabled = true;
        }
        if (!IsLoaded) return;
        Note($"Cereal PC Updater • {heading}");
        // Don't cover an active update or a decision the user is already making.
        if (installing || launcherWait != null || ComponentDispatcher.IsThreadModal)
        {
            UpdaterCheckLabel.Text = brief;
            UpdaterCheck.ToolTip = detail + "\n\nCheck again after closing other dialogs and finishing updates to continue.";
            AutomationProperties.SetName(UpdaterCheck, $"{heading}. Check for Cereal PC Updater updates again");
            return;
        }
        // A scan or update that is still starting could launch a helper from the file being replaced.
        if (offer != null && busy)
        {
            detail = $"Cereal PC Updater\nInstalled   v{UpdaterRelease.Current}\nLatest stable   v{offer.Version}\n\nWait for the current scan or update to finish, then check again to install it.";
            offer = null;
        }
        if (offer == null)
        {
            if (Dialog(heading, PanelText(detail), button, cancelLabel: "Close")) Open(link);
            return;
        }
        var notes = Btn("View release on GitHub", () => Open(link));
        if (!Dialog(heading, PanelText(detail), "Download and install", alternate: notes, cancelLabel: "Not now") || capture || busy || installing) return;
        var exe = Environment.ProcessPath!;
        if (SelfUpdate.OtherCopyRunning(exe))
        {
            Dialog("Close the other copy first", PanelText("Another copy of Cereal PC Updater is open. Close it, then check for updates again."));
            return;
        }
        if (RunSelfUpdate(offer, exe, UpdaterRelease.client, path => SelfUpdate.Start(path))) Application.Current.Shutdown();
    }
}
