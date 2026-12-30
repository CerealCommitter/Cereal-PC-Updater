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
    static readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 1024 * 1024
    };

    internal sealed record Release(Version Version, string Tag)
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
        return new(version, name);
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
        string heading, detail, brief, link = UpdaterRelease.Releases, button = "Open GitHub Releases";
        try
        {
            var release = capture ? new UpdaterRelease.Release(UpdaterRelease.Current, "v" + UpdaterRelease.Current)
                                  : await UpdaterRelease.Latest(cancel.Token);
            heading = release.Status;
            brief = release.Version > UpdaterRelease.Current ? "Update available" : "Up to date";
            detail = $"Cereal PC Updater\nInstalled   v{UpdaterRelease.Current}\nLatest stable   v{release.Version}";
            if (release.Version > UpdaterRelease.Current)
                detail += "\n\nDownload the new executable from GitHub Releases. Finish any active updates and close this app before replacing it.";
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
            Note("Updater check • " + ex.Message);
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
        if (installing || ComponentDispatcher.IsThreadModal)
        {
            UpdaterCheckLabel.Text = brief;
            UpdaterCheck.ToolTip = detail + "\n\nCheck again after closing other dialogs and finishing updates to open the release link.";
            AutomationProperties.SetName(UpdaterCheck, $"{heading}. Check for Cereal PC Updater updates again");
            return;
        }
        if (Dialog(heading, PanelText(detail), button, cancelLabel: "Close")) Open(link);
    }
}
