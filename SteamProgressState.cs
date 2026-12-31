using System.IO;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

// Percentages describe a single phase. A fully downloaded patch can still take
// minutes to unpack, stage and commit, and the installed build is authoritative.
internal sealed record SteamProgressState(string Phase, string Detail, double? Fraction = null, bool Done = false, bool Attention = false)
{
    // A pause or a slow confirmation needs a look, but nothing has failed.
    internal bool Issue => Attention && Phase is not ("Paused" or "Checking Steam" or "Checking build");

    static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / 1073741824d:N2} GiB",
        >= 1L << 20 => $"{bytes / 1048576d:N1} MiB",
        _ => $"{bytes / 1024d:N0} KiB"
    };

    public static string Summary(SteamTransfer t)
    {
        if (t.DownloadSize > t.Received)
            return $"{t.Received / (double)t.DownloadSize:P0} of {Size(t.DownloadSize)} downloaded";
        if (t.StageSize > t.Staged)
            return $"{t.Staged / (double)t.StageSize:P0} of {Size(t.StageSize)} installed";
        return t.DownloadSize > 0 ? "Download complete" : "";
    }

    internal static SteamProgressState Describe(Entry original, Entry? row, SteamTransfer? live, string? phase, TimeSpan elapsed)
    {
        if (row == null || row.Key != original.Key || row.Name != original.Name)
            return new("Checking Steam", "Waiting for the game’s installation record…", Attention: elapsed.TotalSeconds > 15);
        if (row.State == "No update flagged")
        {
            if (MainWindow.SteamConfirmation(original, row) != null)
                return new("Updated", $"{row.Installed} installed", 1, Done: true);
            return new("Checking build", $"Expected {original.Latest}  ·  Installed {row.Installed}", Attention: true);
        }
        if (row.State == "Needs repair" || phase == "Error")
            return new("Needs attention", "Open Steam Downloads to review the update error.", Attention: true);
        if (live != null && row.Key != $"Steam App {live.AppId}") live = null;
        if (live == null && original.State == "Paused" && row.State == "Paused" && elapsed.TotalSeconds < 60)
            return new("Resuming", "Waiting for Steam to confirm the download…");
        if (live?.Paused == true || (live == null && row.State == "Paused"))
            return new("Paused", "Resume the download in Steam.", Attention: true);
        if (live == null && row.State == "Queued")
            return new("Queued", "Waiting for Steam to start this game.");
        if (live == null && row.State is not ("Updating" or "Installing"))
            return elapsed.TotalSeconds < 60 ? new("Request sent", "Waiting for Steam to confirm the download…") :
                new("Not confirmed", "Check Steam Downloads for a sign-in or update prompt.", Attention: true);

        var t = live ?? row.Transfer;
        if (phase is "Preparing" or "Reserving space" or "Finalizing")
            return new(phase, phase == "Finalizing" ? "Applying the last changes…" : "Getting game files ready…");
        if (phase == "Verifying")
            return t is { ProcessSize: > 0 } ? Meter("Verifying", t.Processed, t.ProcessSize, t.DiskRate) :
                new("Verifying", "Checking game files…");
        if (t != null)
        {
            if (t.DownloadSize > t.Received && phase != "Installing")
                return Meter("Downloading", t.Received, t.DownloadSize, t.NetworkRate, t.SecondsLeft);
            if (t.StageSize > t.Staged)
                return Meter("Installing", t.Staged, t.StageSize, t.DiskRate);
            if (t.ProcessSize > t.Processed)
                return Meter("Processing", t.Processed, t.ProcessSize, t.DiskRate);
        }
        return new(phase ?? "Updating", "Waiting for Steam to confirm the installed build…");
    }

    static SteamProgressState Meter(string phase, long done, long total, long rate, int seconds = 0)
    {
        var detail = $"{Size(done)} of {Size(total)}";
        if (rate > 0) detail += $"   ·   {Size(rate)}/s";
        if (seconds is > 0 and < 604800) detail += $"   ·   {DownloadRate.TimeLeft(seconds)} left to download";
        return new(phase, detail, Math.Clamp(done / (double)total, 0, 1));
    }
}

// Only read new phase changes for the selected IDs. Older sessions can contain
// unrelated failures for the very same build.
internal sealed class SteamPhaseLog
{
    readonly string path;
    readonly Dictionary<uint, string?> phases;
    long offset;
    string remainder = "";
    static readonly Regex Signal = new(@"^\[[^\]]+\] AppID (\d+) (App update changed|scheduler finished) : (.+)", RegexOptions.NonBacktracking);

    internal SteamPhaseLog(string path, uint[] ids)
    {
        this.path = path;
        phases = ids.Distinct().ToDictionary(x => x, _ => (string?)null);
        try { offset = new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal string? Phase(uint id) => phases.GetValueOrDefault(id);

    internal void Read()
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < offset || stream.Length - offset > 262144)
            {
                offset = Math.Max(0, stream.Length - 262144);
                remainder = "";
            }
            if (stream.Length == offset) return;
            stream.Position = offset;
            using var reader = new StreamReader(stream);
            var lines = (remainder + reader.ReadToEnd()).Split('\n');
            offset = stream.Position;
            remainder = lines[^1];
            for (int i = 0; i < lines.Length - 1; i++)
            {
                var match = Signal.Match(lines[i]);
                if (!match.Success || !uint.TryParse(match.Groups[1].Value, out var id) || !phases.ContainsKey(id)) continue;
                string value = match.Groups[3].Value;
                phases[id] = match.Groups[2].Value == "scheduler finished"
                    ? value.Contains("result No Error") || value.Contains("Suspended") ? null : "Error"
                    : value.Contains("Committing") ? "Finalizing" :
                    value.Contains("Verifying") ? "Verifying" :
                    value.Contains("Preallocating") ? "Reserving space" :
                    value.Contains("Reconfiguring") ? "Preparing" :
                    value.Contains("Downloading") ? "Downloading" :
                    value.Contains("Staging") ? "Installing" : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
