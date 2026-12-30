using System.Net.Http;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ComputerUpdater;

static class Nvidia
{
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(18) };
    public static async Task Check(List<Entry> list)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        var cards = list.Where(x => x.Group == "Drivers" && x.Name.StartsWith("NVIDIA GeForce ") && x.Current != "").ToList();
        if (cards.Count == 0) return;
        var models = XDocument.Parse(await http.GetStringAsync("https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=3"));
        foreach (var card in cards)
        {
            var model = models.Descendants("LookupValue").FirstOrDefault(x => (string?)x.Element("Name") == card.Name);
            if (model == null) continue;
            int product = (int)model.Element("Value")!, series = (int)model.Attribute("ParentID")!;
            var url = $"https://www.nvidia.com/Download/processFind.aspx?dtcid=1&lang=en-us&lid=1&osid=135&pfid={product}&psid={series}";
            var html = await http.GetStringAsync(url);
            var match = Regex.Match(html, @"driverResults.aspx/(\d+)/en-us'>GeForce Game Ready Driver.{0,300}?<td[^>]*>(\d{3}\.\d{2})</td>", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
            if (!match.Success) throw new Exception("Could not verify a Game Ready release for " + card.Name);
            var v = Version.Parse(card.Current);
            if (v.Build < 0 || v.Revision < 0 || v.Revision > 9999) continue;
            var digits = $"{v.Build % 10}{v.Revision:D4}";
            var installed = Version.Parse(digits.Insert(3, "."));
            card.PublisherVersion = match.Groups[2].Value;
            card.Help = "https://www.nvidia.com/en-us/drivers/details/" + match.Groups[1].Value + "/";
            card.Source = $"NVIDIA Game Ready (WHQL) • installed {installed}\nCheck your driver channel before installing. Studio releases may differ.";
            card.State = Version.Parse(card.PublisherVersion) > installed ? "Review" : "Checked";
        }
    }
}
