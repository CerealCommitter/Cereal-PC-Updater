using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace ComputerUpdater;

// The CLI often prints just "Downloading <url>" when its output is redirected.
// Sample only the matching transfer or a progress control in the installer's process tree.
internal sealed class InstallMeter
{
    Task<InstallProgress.Reading?>? pending;
    InstallProgress.Reading? source, last;
    nint window;

    // WMI and installer UI can both block. Keep at most one outstanding probe and
    // never apply a late sample to a new phase, download or installer window.
    internal InstallProgress.Reading Sample(InstallProgress.Reading current, InstallerWindows windows)
    {
        var handle = current.Stage == "Downloading" ? 0 : windows.Window;
        bool changed = !ReferenceEquals(source, current) || window != handle;
        if (changed)
        {
            last = source = null;
            if (pending is { IsCompleted: false }) return current;
            pending = null;
        }
        if (windows.Consent || windows.Minimized || current.Fraction != null) return current;
        bool download = current.Stage == "Downloading" && current.Url != null;
        if (!download && (handle == 0 || current.Stage is not ("Installing" or "Removing old version" or "Preparing installer")))
            return current;
        if (pending is { IsCompleted: false }) return last ?? current;
        if (pending != null) last = pending.Result;
        source = current;
        window = handle;
        pending = Task.Run(() =>
        {
            try
            {
                if (download) return Download(current.Url!);
                if (InstallerFraction(handle) is double ratio)
                    return new InstallProgress.Reading(current.Stage == "Preparing installer" ? "Setup" : current.Stage, ratio);
            }
            catch (Exception) { /* An optional provider may be unavailable or the window may have closed. */ }
            return null;
        });
        return last ?? current;
    }

    internal static InstallProgress.Reading? Transfer(Uri request, string? url, ulong received, ulong size)
    {
        if (size == 0 || received > size || !Uri.TryCreate(url, UriKind.Absolute, out var source) ||
            source.AbsoluteUri != request.AbsoluteUri) return null;
        const double mib = 1024 * 1024;
        string amount = size >= mib ? $"{received / mib:N1} / {size / mib:N1} MiB" : $"{received:N0} / {size:N0} bytes";
        return new("Downloading", (double)received / size, amount, request, received, size);
    }

    internal static InstallProgress.Reading? Download(Uri request)
    {
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
        dynamic service = locator.ConnectServer(".", @"root\Microsoft\Windows\DeliveryOptimization");
        // Status 0 is an active download. Exclude completed or cached copies of the same URL.
        dynamic files = service.ExecQuery("SELECT SourceURL,TotalBytesDownloaded,FileSize FROM MSFT_DeliveryOptimizationFile WHERE Status=0");
        InstallProgress.Reading? match = null;
        foreach (dynamic file in files)
        {
            dynamic properties = file.Properties_;
            string? url = properties.Item("SourceURL").Value;
            ulong received = Convert.ToUInt64(properties.Item("TotalBytesDownloaded").Value);
            ulong size = Convert.ToUInt64(properties.Item("FileSize").Value);
            if (Transfer(request, url, received, size) is not { } found) continue;
            if (match != null) return null;
            match = found;
        }
        return match;
    }

    static double? Fraction(double low, double high, double position) =>
        high > low && position > low && position <= high ? (position - low) / (high - low) : null;

    internal static double? InstallerFraction(nint handle)
    {
        if (handle == 0 || !IsWindowVisible(handle)) return null;
        // Windows Installer's passive UI uses a native progress bar. Read only
        // scalar values with a timeout. A marquee has no numeric meaning.
        nint bar = 0;
        bool multiple = false;
        EnumChildWindows(handle, (child, _) =>
        {
            var name = new StringBuilder(64);
            if (!IsWindowVisible(child) || GetClassName(child, name, name.Capacity) == 0 ||
                !name.ToString().Equals("msctls_progress32", StringComparison.OrdinalIgnoreCase)) return true;
            if (bar != 0) { multiple = true; return false; }
            bar = child;
            return true;
        }, 0);
        if (multiple) return null;
        if (bar != 0)
        {
            const uint getRange = 0x407, getPosition = 0x408;
            const int style = -16, marquee = 8;
            if ((GetWindowLong(bar, style) & marquee) != 0) return null;
            if (SendMessageTimeout(bar, getRange, 1, 0, 2, 120, out var low) != 0 &&
                SendMessageTimeout(bar, getRange, 0, 0, 2, 120, out var high) != 0 &&
                SendMessageTimeout(bar, getPosition, 0, 0, 2, 120, out var value) != 0)
                return Fraction((int)low, (int)high, (int)value);
        }
        // Managed and custom installers can expose a range through accessibility.
        var root = AutomationElement.FromHandle(handle);
        var bars = root.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ProgressBar),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        if (bars.Count != 1 || !bars[0].TryGetCurrentPattern(RangeValuePattern.Pattern, out var range)) return null;
        var info = ((RangeValuePattern)range).Current;
        return Fraction(info.Minimum, info.Maximum, info.Value);
    }

    delegate bool WindowCallback(nint window, nint data);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(nint parent, WindowCallback callback, nint data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, StringBuilder name, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint SendMessageTimeout(nint window, uint message,
        nint wParam, nint lParam, uint flags, uint timeout, out nint result);
}
