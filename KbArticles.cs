using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

// Windows lists patches by KB number. Microsoft's support pages and the local update history supply readable names.
static class KbArticles
{
    // Found is false when Microsoft has no page for the number or shows another article. A failed request returns null instead.
    internal sealed record Article(bool Found, string Title);

    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    static readonly ConcurrentDictionary<string, Article> known = [];

    internal static string Url(string kb) => "https://support.microsoft.com/help/" + kb[2..];
    internal static string Number(Entry row) => row.Group != "Windows" ? "" :
        IsKb(row.Target) ? row.Target : IsKb(row.Current) ? row.Current : "";
    static bool IsKb(string text) => Regex.IsMatch(text, @"\AKB[0-9]{5,8}\z");

    // Names are optional, so everything here ends once the token is canceled. Rows without a name by then keep their KB number.
    internal static async Task Describe(List<Entry> rows, Task<Dictionary<string, string>> history, CancellationToken token, Func<string, CancellationToken, Task<Article?>>? fetch = null)
    {
        var patches = rows.Where(x => Number(x) != "").ToList();
        using var gate = new SemaphoreSlim(6);
        async Task<(string Kb, Article? Article)> Get(string kb)
        {
            if (fetch == null && known.TryGetValue(kb, out var saved)) return (kb, saved);
            bool entered = false;
            try
            {
                await gate.WaitAsync(token);
                entered = true;
                var request = Task.Run(() => (fetch ?? ((x, stop) => Fetch(http, x, stop)))(kb, token), token);
                // A request left behind at the deadline can still fail later.
                _ = request.ContinueWith(x => x.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return (kb, await request.WaitAsync(token));
            }
            catch (Exception) { return (kb, null); }
            finally { if (entered) gate.Release(); }
        }
        var articles = (await Task.WhenAll(patches.Select(Number).Distinct().Select(Get))).ToDictionary(x => x.Kb, x => x.Article);
        var titles = await Within(history, [], Timeout.InfiniteTimeSpan, token);
        foreach (var row in patches)
        {
            string kb = Number(row);
            var article = articles[kb];
            if (fetch == null && article?.Found == true) known[kb] = article;
            row.Help = article?.Found == false ? "" : Url(kb);
            // Windows Update titles that already name a product stay as they are.
            if (row.UpdateId != "" && !Regex.IsMatch(row.Name, @"^\d{4}-\d{2} (Cumulative |Security |Preview |Quality )?Update( Preview)? \(KB\d+\)", RegexOptions.IgnoreCase)) continue;
            string name = Readable(article?.Title ?? "", kb);
            if (name == "" && row.UpdateId == "")
                name = titles.TryGetValue(kb, out var title) ? title.Replace($"({kb})", "").Replace("  ", " ").Trim() :
                    row.Maker == "" ? "" : $"{row.Maker} ({kb})";
            if (name == "" || name == row.Name) continue;
            if (row.UpdateId != "") row.Source += "\n" + row.Name;
            row.Name = name;
        }
    }

    static bool Mentions(string title, string kb) => Regex.IsMatch(title, $"(?<![0-9]){kb[2..]}(?![0-9])");

    // Windows Update calls can hang. Use the fallback when one fails, takes too long or is canceled.
    internal static async Task<T> Within<T>(Task<T> task, T fallback, TimeSpan limit, CancellationToken token)
    {
        try { return await task.WaitAsync(limit, token); }
        catch (Exception) { return fallback; }
    }

    // "December 11, 2026 - KB5143899 (OS Builds 26300.10253 and 26100.10253) Out-of-band" and "KB5121794: Feature update to Windows 11"
    internal static string Readable(string title, string kb)
    {
        title = Regex.Replace(WebUtility.HtmlDecode(title), @"[\s\p{C}]+", " ").Trim();
        if (title.Length > 200) return "";
        title = Regex.Replace(title, @"\s*[|-] Microsoft Support$", "");
        if (!Mentions(title, kb)) return "";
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

    internal static async Task<Article?> Fetch(HttpClient client, string kb, CancellationToken token)
    {
        using var response = await client.GetAsync(Url(kb), HttpCompletionOption.ResponseHeadersRead, token);
        // Another site's answer, such as a sign-in page or proxy error, says nothing about the article.
        if (response.RequestMessage?.RequestUri?.Host != "support.microsoft.com") return null;
        if (response.StatusCode == HttpStatusCode.NotFound) return new(false, "");
        if (!response.IsSuccessStatusCode) return null;
        // The title and article number are near the top. Stop there instead of downloading the whole article.
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var page = new byte[65536];
        string title = "";
        for (int length = 0; length < page.Length;)
        {
            int read = await stream.ReadAsync(page.AsMemory(length), token);
            if (read == 0) break;
            length += read;
            string html = Encoding.UTF8.GetString(page, 0, length);
            if (title == "") title = Regex.Match(html, @"<title(\s[^>]*)?>(?<text>[^<]*)</title", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking).Groups["text"].Value;
            if (title == "") continue;
            if (Mentions(title, kb)) return new(true, title);
            // Some titles leave the number out, such as "Windows Security app update".
            if (html.Contains($"name=\"awa-kb_id\" content=\"{kb[2..]}\"", StringComparison.OrdinalIgnoreCase)) return new(true, $"{kb}: {title.Trim()}");
        }
        return title == "" ? null : new(false, "");
    }
}
