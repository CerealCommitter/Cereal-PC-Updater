using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ComputerUpdater;

// Resolve Microsoft's registered App Installer package inside the helper.
// Never launch a path provided by the caller, PATH or the per-user execution alias.
internal static class MachineWinget
{
    const string Family = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";

    internal static string Resolve()
    {
        int count = 0, length = 0;
        if (GetPackagesByPackageFamily(Family, ref count, null, ref length, 0) != 122 || count == 0)
            throw new IOException("Microsoft App Installer is not registered for the administrator.");
        var names = new nint[count];
        nint buffer = Marshal.AllocHGlobal(checked(length * 2));
        try
        {
            if (GetPackagesByPackageFamily(Family, ref count, names, ref length, buffer) != 0)
                throw new IOException("Cannot resolve Microsoft App Installer.");
            foreach (var pointer in names)
            {
                var name = Marshal.PtrToStringUni(pointer);
                if (name == null) continue;
                var path = new StringBuilder(32768);
                int size = path.Capacity;
                if (GetPackagePathByFullName(name, ref size, path) != 0) continue;
                var folder = path.ToString();
                if (!Path.IsPathFullyQualified(folder) || !Path.GetFileName(folder).Equals(name, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)), "WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
                var file = Path.Combine(folder, "winget.exe");
                if (File.Exists(file)) return file;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        throw new IOException("Microsoft App Installer does not provide a registered WinGet executable.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int GetPackagesByPackageFamily(string family, ref int count, [Out] nint[]? names, ref int length, nint buffer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int GetPackagePathByFullName(string name, ref int length, StringBuilder path);
}
