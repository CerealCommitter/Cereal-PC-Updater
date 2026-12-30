using System.Net.Http;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

static class Asrock
{
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    public static async Task Check(List<Entry> list)
    {
        var board = list.Find(x => x.Key == "Board" && x.Maker.Equals("ASRock", StringComparison.OrdinalIgnoreCase));
        var bios = list.Find(x => x.Key == "BIOS");
        if (board == null || bios == null || !Regex.IsMatch(board.Name, @"^[A-Za-z0-9][A-Za-z0-9 +().-]{2,65}$")) return;
        var vendor = list.Find(x => x.Key == "CPU")?.Maker switch { "AuthenticAMD" => "AMD", "GenuineIntel" => "Intel", _ => null };
        if (vendor == null) return;
        var url = $"https://www.asrock.com/mb/{vendor}/{Uri.EscapeDataString(board.Name)}/index.asp";
        bios.Help = url + "#BIOS";
        bios.Source = "ASRock • " + board.Name + "\nAutomatic check unavailable. Verify the model and release on the ASRock site.";
        var page = await http.GetStringAsync(url);
        var release = Regex.Match(page, @"Latest BIOS:\s*(\d+\.\d+)\s*<br");
        if (!page.Contains($"content=\"ASRock {board.Name}\"", StringComparison.OrdinalIgnoreCase) || !release.Success)
            throw new Exception("Could not verify the motherboard model and BIOS release.");
        bios.Source = "ASRock • " + board.Name + "\nCheck board revision and release notes with the manufacturer. BIOS flashing is manual.";
        bios.PublisherVersion = release.Groups[1].Value;
        bios.State = Version.TryParse(bios.Current.TrimStart('P'), out var current) && current >= Version.Parse(bios.PublisherVersion) ? "Checked" : "Review";
    }
}
