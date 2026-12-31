using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

// Windows lists patches by KB number. Microsoft's support pages and the local update history supply readable names.
static class KbArticles
{
    // Found is false when Microsoft has no page for the number. A failed request returns null instead.
    internal sealed record Article(bool Found, string Title);

    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    static readonly Dictionary<string, Article> known = [];

    internal static string Url(string kb) => "https://support.microsoft.com/help/" + kb[2..];
    internal static string Number(Entry row) => row.Group != "Windows" ? "" :
        Regex.IsMatch(row.Target, @"^KB\d{5,8}$") ? row.Target : Regex.IsMatch(row.Current, @"^KB\d{5,8}$") ? row.Current : "";

    internal static async Task Describe(List<Entry> rows, Dictionary<string, string> history, Func<string, Task<Article?>>? fetch = null)
    {
        var patches = rows.Where(x => Number(x) != "").ToList();
        using var gate = new SemaphoreSlim(6);
        async Task<(string Kb, Article? Article)> Get(string kb)
        {
            if (fetch == null && known.TryGetValue(kb, out var saved)) return (kb, saved);
            await gate.WaitAsync();
            try { return (kb, await (fetch ?? Fetch)(kb)); }
            catch (Exception) { return (kb, null); /* Names are optional. The scan result doesn't depend on them. */ }
            finally { gate.Release(); }
        }
        var articles = (await Task.WhenAll(patches.Select(Number).Distinct().Select(Get))).ToDictionary(x => x.Kb, x => x.Article);
        foreach (var row in patches)
        {
            string kb = Number(row);
            var article = articles[kb];
            if (fetch == null && article != null) known[kb] = article;
            if (article?.Found != false) row.Help = Url(kb);
            // Windows Update titles that already name a product stay as they are.
            if (row.UpdateId != "" && !Regex.IsMatch(row.Name, @"^\d{4}-\d{2} (Cumulative |Security |Preview |Quality )?Update( Preview)? \(KB\d+\)", RegexOptions.IgnoreCase)) continue;
            string name = Readable(article?.Title ?? "", kb);
            if (name == "" && row.UpdateId == "")
                name = history.TryGetValue(kb, out var title) ? title.Replace($"({kb})", "").Replace("  ", " ").Trim() :
                    row.Maker == "" ? "" : $"{row.Maker} ({kb})";
            if (name == "" || name == row.Name) continue;
            if (row.UpdateId != "") row.Source += "\n" + row.Name;
            row.Name = name;
        }
    }

    // "December 11, 2026 - KB5143899 (OS Builds 26300.10253 and 26100.10253) Out-of-band" and "KB5121794: Feature update to Windows 11"
    internal static string Readable(string title, string kb)
    {
        title = Regex.Replace(WebUtility.HtmlDecode(title), @"\s+", " ").Trim();
        title = Regex.Replace(title, @"\s*[|-] Microsoft Support$", "");
        if (!title.Contains(kb[2..])) return "";
        var match = Regex.Match(title, $@"^(?:(?<date>[A-Z][a-z]+ \d{{1,2}}, \d{{4}})\s*[-\u2013\u2014:]\s*)?{kb}\b\s*[-\u2013\u2014:]?\s*(?<rest>.*)$");
        if (!match.Success) return title;
        string date = match.Groups["date"].Value, rest = match.Groups["rest"].Value;
        if (Regex.Match(rest, @"^\(OS Builds? [^)]*\)\s*(?<kind>.*)$") is { Success: true } build)
            rest = build.Groups["kind"].Value.ToLowerInvariant() switch
            {
                "" => "Windows cumulative update",
                "out-of-band" => "Windows out-of-band update",
                "preview" => "Windows preview update",
                var kind => "Windows update, " + kind
            };
        return rest == "" ? "" : date == "" ? rest : $"{rest} • {date}";
    }

    static async Task<Article?> Fetch(string kb)
    {
        using var response = await http.GetAsync(Url(kb), HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == HttpStatusCode.NotFound) return new(false, "");
        if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri?.Host != "support.microsoft.com") return null;
        // The title is near the top. Don't download the whole article.
        using var limit = new CancellationTokenSource(http.Timeout);
        await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
        var page = new byte[65536];
        int length = await stream.ReadAtLeastAsync(page, page.Length, false, limit.Token);
        var title = Regex.Match(Encoding.UTF8.GetString(page, 0, length), "<title>(.*?)</title>", RegexOptions.Singleline);
        return title.Success ? new(true, title.Groups[1].Value) : null;
    }
}
