using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ComputerUpdater;

// Ordinary installer windows can be restored. UAC can use a separate desktop.
// Only signal its presence. Windows owns all interaction with consent prompts.
internal readonly record struct InstallerWindows(bool Consent, nint Window, bool Minimized)
{
    internal static IEnumerable<(int Id, int Parent, string Name)> Processes()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (snapshot.IsInvalid || !Process32First(snapshot, ref entry)) yield break;
        do { yield return ((int)entry.Id, (int)entry.Parent, entry.Image); }
        while (Process32Next(snapshot, ref entry));
    }

    internal static HashSet<int> Tree(int root, IEnumerable<(int Id, int Parent)> processes)
    {
        var tree = new HashSet<int>();
        if (root <= 0) return tree;
        var children = processes.ToLookup(p => p.Parent, p => p.Id);
        var pending = new Queue<int>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var pid))
            if (tree.Add(pid))
                foreach (var child in children[pid]) pending.Enqueue(child);
        return tree;
    }

    internal static HashSet<int> InstallerTree(int root, List<(int Id, int Parent, string Name)> snapshot, Action<int>? sample)
    {
        var tree = Tree(root, snapshot.Select(p => (p.Id, p.Parent)));
        if (sample == null) return tree;
        // WinGet's console host can remain alive even if the actual install
        // runs entirely in a service. Keep the full tree for window discovery.
        foreach (var p in snapshot)
            if (p.Id != root && tree.Contains(p.Id) &&
                !p.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase) &&
                !p.Name.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase))
                sample(p.Id);
        return tree;
    }

    internal static bool ConsentPending(IEnumerable<(int Id, int Parent, string Name)> snapshot)
    {
        ProcessIdToSessionId((uint)Environment.ProcessId, out uint session);
        return snapshot.Any(p => string.Equals(p.Name, "consent.exe", StringComparison.OrdinalIgnoreCase)
            && ProcessIdToSessionId((uint)p.Id, out var owner) && owner == session);
    }

    public static InstallerWindows Inspect(int root, Action<int>? sample = null)
    {
        var snapshot = Processes().ToList();
        bool consent = ConsentPending(snapshot);
        if (root <= 0) return new(consent, 0, false);
        var tree = InstallerTree(root, snapshot, sample);
        return InspectTree(tree, consent);
    }

    internal static InstallerWindows InspectTree(HashSet<int> tree, bool consent)
    {
        nint found = 0;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!tree.Contains((int)pid) || !Presented(hwnd, forInstaller: true) || !IsWindowEnabled(hwnd)
                || GetWindowTextLength(hwnd) == 0) return true;
            found = hwnd;
            return false;
        }, 0);
        return new(consent, found, found != 0 && IsIconic(found));
    }

    public bool Reveal()
    {
        if (Window == 0) return false;
        // An elevated setup can refuse SW_RESTORE. Keep the manual switch hint
        // even if Windows would accept a foreground request for its icon.
        if ((!Minimized || ShowWindowAsync(Window, 9)) && SetForegroundWindow(Window)) return true;
        Flash(Window);
        return false;
    }

    public static void Flash(nint window)
    {
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = window, Flags = 3, Count = 6 };
        FlashWindowEx(ref info);
    }

    internal static bool FlashIfBackground(nint window)
    {
        if (window == 0 || GetForegroundWindow() == window) return false;
        Flash(window);
        return true;
    }

    // Windows can cloak an installer on another virtual desktop. It can still
    // be a reveal target. Keep app-close checks restricted to presented windows.
    internal static bool AcceptCloak(uint flags, bool forInstaller) =>
        flags == 0 || (forInstaller && flags == 2); // DWM_CLOAKED_SHELL

    static bool Presented(nint hwnd, bool forInstaller = false)
    {
        if (!IsWindowVisible(hwnd)) return false;
        if (GetWindowRect(hwnd, out var rect) && (rect.Right <= rect.Left || rect.Bottom <= rect.Top)) return false;
        // Keep counting windows whose visibility cannot be determined.
        return DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(uint)) < 0 || AcceptCloak(cloaked, forInstaller);
    }

    internal static bool RequestWindowClose(nint hwnd, int processId)
    {
        GetWindowThreadProcessId(hwnd, out var actual);
        return actual == processId && Presented(hwnd) && IsWindowEnabled(hwnd) && GetWindow(hwnd, 4) == 0 &&
            PostMessageW(hwnd, 0x0010, 0, 0); // WM_CLOSE, allowing normal save/cancel handling
    }

    // Avoid closing just one document or dismissing a save prompt in a multi-window app.
    internal static (int Count, nint Single) AppWindows(int processId)
    {
        int count = 0;
        nint single = 0;
        bool complete = EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != processId || !Presented(hwnd)) return true;
            count++;
            if (IsWindowEnabled(hwnd) && GetWindow(hwnd, 4) == 0) single = hwnd; // GW_OWNER
            return true;
        }, 0);
        return complete ? (count, count == 1 ? single : 0) : (-1, 0);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public nuint Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Image;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct FlashInfo
    {
        public uint Size;
        public nint Window;
        public uint Flags, Count, Timeout;
    }
    delegate bool WindowCallback(nint hwnd, nint data);
    [StructLayout(LayoutKind.Sequential)]
    struct WindowRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out WindowRect rect);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out uint value, int size);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint hwnd, uint message, nuint wparam, nint lparam);
    [DllImport("kernel32.dll")] static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32First(SafeFileHandle handle, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32Next(SafeFileHandle handle, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] internal static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FlashInfo info);
}
