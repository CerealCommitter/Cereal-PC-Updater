using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

internal sealed record LauncherRelease(string Label, string Version, string Status, bool Newer, string Detail);

internal static class LauncherVersions
{
    // Use exact names. A game mentioning its publisher is not itself a launcher.
    internal static string? NameFor(string name) => name.Trim().ToLowerInvariant() switch
    {
        "ubisoft connect" or "uplay" or "ubisoft game launcher" or "ubisoft connect services" => "Ubisoft Connect",
        "origin" => "Origin",
        "ea app" or "ea desktop" or "ea" => "EA app",
        "xbox" or "microsoft.gamingapp" => "Xbox",
        "battle.net" or "blizzard battle.net" or "battle.net launcher" => "Battle.net",
        "gog galaxy" or "gog galaxy 2.0" => "GOG Galaxy",
        "riot client" or "riotclientservices" => "Riot Client",
        "rockstar games launcher" => "Rockstar Games Launcher",
        "amazon games" or "amazon games app" => "Amazon Games",
        "itch" or "itch.io" => "itch.io",
        "playnite" => "Playnite",
        "humble app" => "Humble App",
        "bethesda.net launcher" => "Bethesda.net Launcher",
        "wargaming.net game center" => "Wargaming.net",
        "2k launcher" => "2K Launcher",
        _ => null
    };

    internal static string DisplayState(Entry client) => client.State switch
    {
        "Patch ready" => "Patch ready",
        _ when client.HasUpdate => "Update available",
        "Checked" when client.Current.Length > 0 => "Client current",
        "Inventory" or "Checked" or "Check Steam" or "Check Epic" => "Check in app",
        _ => client.State
    };

    internal const string XboxFamily = "Microsoft.GamingApp_8wekyb3d8bbwe";
    internal const string XboxStore = "ms-windows-store://pdp/?ProductId=9MV0B5HZVK9Z";
    const string UbisoftInstaller = "https://static3.cdn.ubi.com/orbit/launcher_installer/UbisoftConnectInstaller.exe";
    static readonly HttpClient Http = new() { MaxResponseContentBufferSize = 4_194_304 };
    static readonly string PatchFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        @"Ubisoft\Ubisoft Game Launcher\patch");

    internal static bool Xbox(Entry entry) => entry.Key.Equals(XboxFamily, StringComparison.OrdinalIgnoreCase);
    internal static bool Ubisoft(Entry entry) => entry.Key.Equals("Uplay", StringComparison.OrdinalIgnoreCase) ||
        entry.Name.Equals("Ubisoft Connect", StringComparison.OrdinalIgnoreCase);

    internal static Version? XboxPackage(string json, string architecture)
    {
        using var doc = JsonDocument.Parse(json);
        var product = doc.RootElement.GetProperty("Product");
        Version? best = null;
        foreach (var offer in product.GetProperty("DisplaySkuAvailabilities").EnumerateArray())
        {
            if (!offer.TryGetProperty("Sku", out var sku) || !sku.TryGetProperty("Properties", out var props)
                || !props.TryGetProperty("Packages", out var packages) || packages.ValueKind != JsonValueKind.Array) continue;
            foreach (var package in packages.EnumerateArray())
            {
                if (!package.TryGetProperty("PackageFamilyName", out var family) || family.GetString() != XboxFamily ||
                    !package.TryGetProperty("PlatformDependencies", out var platforms) ||
                    !platforms.EnumerateArray().Any(x => x.TryGetProperty("PlatformName", out var p) && p.GetString() == "Windows.Desktop") ||
                    !package.TryGetProperty("Architectures", out var arch) ||
                    !arch.EnumerateArray().Any(x => x.GetString() == "neutral" || architecture.Equals(x.GetString(), StringComparison.OrdinalIgnoreCase)) ||
                    !package.TryGetProperty("PackageFullName", out var fullName)) continue;
                var parts = fullName.GetString()?.Split('_');
                if (parts is ["Microsoft.GamingApp", var number, _, _, "8wekyb3d8bbwe"] &&
                    Version.TryParse(number, out var version) && version.Revision >= 0 && (best == null || version > best))
                    best = version;
            }
        }
        return best;
    }

    internal static Version? InstallerRelease(byte[] prefix)
    {
        // The product name uses the three-part client version. The executable's four-part
        // FileVersion is the installer version and is not directly comparable to upc.exe.
        var match = Regex.Match(Encoding.Unicode.GetString(prefix),
            @"ProductName\0+Ubisoft Connect (\d+\.\d+\.\d+) installer\0", RegexOptions.NonBacktracking);
        return Version.TryParse(match.Groups[1].Value, out var version) ? version : null;
    }

    // WinGet lists Ubisoft's installer as A.B.0.C. The running client uses A.B.C.
    internal static Version? PackageVersion(Entry app)
    {
        if (!Version.TryParse(app.Target, out var version)) return null;
        return Ubisoft(app) && version.Build == 0 && version.Revision >= 0
            ? new Version(version.Major, version.Minor, version.Revision) : version;
    }

    static async Task<Version?> PublishedUbisoft(CancellationToken token)
    {
        const int size = 262144;
        using var request = new HttpRequestMessage(HttpMethod.Get, UbisoftInstaller);
        request.Headers.Range = new(0, size - 1);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != 0)
            return null;
        using var stream = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[size];
        await stream.ReadExactlyAsync(buffer, token);
        return InstallerRelease(buffer);
    }

    static Version? LocalUbisoft(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var path = Path.Combine(folder, "upc.exe");
        return File.Exists(path) && Version.TryParse(FileVersionInfo.GetVersionInfo(path).ProductVersion, out var version) ? version : null;
    }

    static Version? StagedUbisoft()
    {
        var marker = Path.Combine(PatchFolder, "patch.txt");
        if (!File.Exists(marker)) return null;
        var build = File.ReadLines(marker).FirstOrDefault()?.Trim();
        if (!int.TryParse(build, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return null;
        var folder = Path.Combine(PatchFolder, number.ToString(CultureInfo.InvariantCulture));
        var patch = LocalUbisoft(folder);
        return patch?.Build == number && File.ReadAllText(Path.Combine(folder, "version.txt")).Trim() == build ? patch : null;
    }

    internal static LauncherRelease Compare(bool xbox, string installed, Version? published, Version? staged)
    {
        bool known = Version.TryParse(installed, out var current);
        bool patch = !xbox && staged != null && known && staged > current;
        bool usePatch = patch && (published == null || staged > published);
        var available = usePatch ? staged : published;
        string label = xbox ? "Store" : usePatch ? "Downloaded" : "Latest";
        string source = xbox ? "Microsoft Store • public Xbox catalog for Windows desktop. Availability may vary by account and rollout."
            : usePatch ? "Ubisoft Connect • downloaded client patch. The latest public release could not be confirmed."
            : "Ubisoft Connect • version from Ubisoft’s published Windows installer.";
        if (available == null) return new(label, "Unavailable", "Check failed", false,
            xbox ? "Could not verify the Xbox package in the Microsoft Store catalog." : "Could not verify a Ubisoft Connect release or a downloaded client patch.");
        bool newer = known && available > current;
        string status = !known ? "Review" : newer ? patch && staged == available ? "Patch ready" : xbox ? "Store update" : "Update available" :
            current == available ? "Checked" : xbox ? "Ahead of Store" : "Ahead of release";
        if (known && current > available)
            source += "\nYour installed version is newer than the public listing. No downgrade is needed.";
        if (patch) source += $"\nUbisoft has downloaded client patch {staged}. Open Ubisoft Connect to apply it.";
        if (!xbox) source += "\nUbisoft Connect Services is a separate Steam component with its own build number.";
        return new(label, available.ToString(), status, newer, source);
    }

    internal static async Task<List<(Entry App, string Current, LauncherRelease Release)>> Check(List<Entry> entries, bool refreshInstalled)
    {
        var targets = entries.Where(x => x.Group == "Applications" && (Xbox(x) || Ubisoft(x))).ToArray();
        return [.. await Task.WhenAll(targets.Select(async app =>
        {
            bool xbox = Xbox(app);
            string current = app.Current;
            Version? staged = null, remote = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            var token = timeout.Token;
            try
            {
                var market = RegionInfo.CurrentRegion.TwoLetterISORegionName;
                string url = $"https://displaycatalog.mp.microsoft.com/v7.0/products/9MV0B5HZVK9Z?market={market}&languages=en-us";
                remote = xbox ? XboxPackage(await Http.GetStringAsync(url, token), RuntimeInformation.OSArchitecture.ToString())
                    : await PublishedUbisoft(token);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException or
                KeyNotFoundException or InvalidOperationException or ArgumentException) { }
            if (!xbox)
            {
                try { current = LocalUbisoft(app.InstallDir)?.ToString() ?? current; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception) { }
                try { staged = StagedUbisoft(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
            }
            else if (refreshInstalled)
            {
                try
                {
                    var version = await Scanner.Run(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                        6, "-NoProfile", "-NonInteractive", "-Command", "(Get-AppxPackage -Name Microsoft.GamingApp).Version");
                    if (Version.TryParse(version.Trim(), out var local)) current = local.ToString();
                }
                catch (Exception) { /* Keep the last inventory version if the package query fails. */ }
            }
            return (app, current, Compare(xbox, current, remote, staged));
        }))];
    }
}
