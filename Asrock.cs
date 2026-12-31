using System.Net.Http;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

static class Asrock
{
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    public static async Task Check(List<Entry> list, Func<string, Task<string>>? fetch = null, TimeSpan? pause = null)
    {
        var board = list.Find(x => x.Key == "Board" && x.Maker.Equals("ASRock", StringComparison.OrdinalIgnoreCase));
        var bios = list.Find(x => x.Key == "BIOS");
        if (board == null || bios == null || !Regex.IsMatch(board.Name, @"^[A-Za-z0-9][A-Za-z0-9 +().-]{2,65}$")) return;
        var vendor = list.Find(x => x.Key == "CPU")?.Maker switch { "AuthenticAMD" => "AMD", "GenuineIntel" => "Intel", _ => null };
        if (vendor == null) return;
        var url = $"https://www.asrock.com/mb/{vendor}/{Uri.EscapeDataString(board.Name)}/index.asp";
        bios.Help = url + "#BIOS";
        bios.Source = "ASRock • " + board.Name + "\nAutomatic check unavailable. Verify the model and release on the ASRock site.";
        fetch ??= http.GetStringAsync;
        async Task<string> Release()
        {
            var page = await fetch(url);
            var match = Regex.Match(page, @"Latest BIOS:\s*(\d+\.\d+)\s*<br");
            if (!page.Contains($"content=\"ASRock {board.Name}\"", StringComparison.OrdinalIgnoreCase) || !match.Success)
                throw new Exception("Could not verify the motherboard model and BIOS release.");
            return match.Groups[1].Value;
        }
        string release;
        try { release = await Release(); }
        catch (Exception)
        {
            // The site sometimes returns an incomplete page. One more try settles most of those.
            await Task.Delay(pause ?? TimeSpan.FromSeconds(3));
            release = await Release();
        }
        bios.Source = "ASRock • " + board.Name + "\nCheck board revision and release notes with the manufacturer. BIOS flashing is manual.";
        bios.PublisherVersion = release;
        bios.State = Version.TryParse(bios.Current.TrimStart('P'), out var current) && current >= Version.Parse(bios.PublisherVersion) ? "Checked" : "Review";
    }
}
