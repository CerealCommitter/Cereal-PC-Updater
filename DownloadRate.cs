namespace ComputerUpdater;

// The UI ticks faster than Windows refreshes its byte counters. Average over
// recent advances, so duplicate samples don't make the speed jump up and down.
internal sealed class DownloadRate
{
    readonly Queue<(double Time, double Bytes)> samples = new();
    string? url;
    double total, lastBytes, lastAdvance;

    internal string Describe(InstallProgress.Reading reading, double now)
    {
        var bytes = reading.Received;
        if (reading.Stage is not ("Downloading" or "Downloading Windows update") || reading.Total <= 0 || bytes >= reading.Total)
        {
            samples.Clear();
            return "";
        }
        if (url != reading.Url?.AbsoluteUri || total != reading.Total || bytes < lastBytes)
            samples.Clear();
        if (samples.Count > 0 && now - lastAdvance >= 5)
        {
            if (bytes == lastBytes) return "Waiting for download progress…";
            samples.Clear();
        }
        if (samples.Count == 0 || bytes != lastBytes)
        {
            url = reading.Url?.AbsoluteUri;
            total = reading.Total;
            lastBytes = bytes;
            lastAdvance = now;
            samples.Enqueue((now, bytes));
            while (samples.Count > 1 && now - samples.Peek().Time > 6) samples.Dequeue();
        }
        var first = samples.Peek();
        double seconds = lastAdvance - first.Time;
        if (seconds < 0.75) return "Measuring download speed…";
        double speed = (bytes - first.Bytes) / seconds;
        string rate = speed switch
        {
            >= 1073741824 => $"{speed / 1073741824:N2} GiB/s",
            >= 1048576 => $"{speed / 1048576:N1} MiB/s",
            >= 1024 => $"{speed / 1024:N1} KiB/s",
            _ => $"{speed:N0} B/s"
        };
        double left = Math.Ceiling((total - bytes) / speed);
        return left is > 0 and < 604800 ? $"{rate}   ·   ~{TimeLeft((int)left)} left to download" : rate;
    }

    internal static string TimeLeft(int seconds) => seconds switch
    {
        >= 3600 => $"{seconds / 3600} h {seconds / 60 % 60} min",
        >= 60 => $"{seconds / 60} min {seconds % 60} s",
        _ => $"{seconds} s"
    };
}
