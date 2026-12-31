using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using ComputerUpdater;

internal static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowEx(uint style, string cls, string title, uint flags, int x, int y, int width, int height,
        nint owner, nint menu, nint module, nint data);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint window, int cmd);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint window);

    // Only the disposable copy of this test program can receive a close request.
    [STAThread]
    static void Main(string[] args)
    {
        if (args is ["--fixture"]) { Fixture(); return; }
        var executable = Environment.ProcessPath!;
        if (System.IO.Path.GetFileName(executable) != "RunningApps.exe")
            throw new Exception("Run the fixture through its apphost.");
        using var child = Process.Start(new ProcessStartInfo(executable, "--fixture")
        {
            CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            UseShellExecute = false
        })!;
        try
        {
            void Expect(string text)
            {
                var reply = child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
                if (reply != text) throw new Exception($"Expected {text}, saw {reply}.");
            }
            var detector = typeof(Entry).Assembly.GetType("ComputerUpdater.RunningApplications")!;
            object Call(string name, params object[] values) =>
                detector.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, values)!;
            var entry = new Entry { Name = "RunningApps", Package = "Fixture.RunningApps" };
            void Test(int windows, bool shouldSend)
            {
                var matches = (IList)Call("Find", executable);
                object Field(string name) => matches[0]!.GetType().GetProperty(name)!.GetValue(matches[0])!;
                if (matches.Count != 1 || (int)Field("Pid") != child.Id || (int)Field("Windows") != windows)
                    throw new Exception("Unexpected fixture identity or window count.");
                var api = typeof(Entry).Assembly.GetType("ComputerUpdater.InstallerWindows")!;
                var setup = api.GetMethod("Inspect")!.Invoke(null, [child.Id, null]);
                var handle = (nint)api.GetProperty("Window")!.GetValue(setup)!;
                if ((handle != 0) != (windows > 0))
                    throw new Exception("Installer reveal must ignore invisible and zero-size helper windows.");
                if (windows == 1)
                {
                    var flash = api.GetMethod("FlashIfBackground", BindingFlags.Static | BindingFlags.NonPublic)!;
                    if (!(bool)flash.Invoke(null, [Field("Window")])!)
                        throw new Exception("A background fixture should request a taskbar flash.");
                }
                var sent = ((Task<bool>)Call("RequestClose", entry, matches, CancellationToken.None)).GetAwaiter().GetResult();
                if (sent != shouldSend) throw new Exception($"Unexpected close decision for {windows} windows. {matches[0]}");
            }
            Expect("two");
            var fixture = new Entry
            {
                Name = "Editor", Group = "Applications", Package = "Fixture.Editor", Target = "2.0",
                InstallDir = System.IO.Path.GetDirectoryName(executable)!
            };
            object? Conflict() => detector.GetMethod("Conflict", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [fixture, true, null, 0]);
            if (Conflict()?.ToString()?.Contains("RunningApps.exe") != true)
                throw new Exception("Live helper under the installation directory was not detected.");
            Test(2, false);
            child.StandardInput.WriteLine("hide second");
            Expect("one");
            Test(1, true);
            Expect("save prompt");
            Test(2, false);
            child.StandardInput.WriteLine("tray");
            Expect("tray");
            Test(0, false);
            child.StandardInput.WriteLine("restore");
            Expect("restored");
            Test(1, true);
            Expect("closed");
            child.StandardInput.Close();
            if (!child.WaitForExit(5000) || Conflict() != null)
                throw new Exception("Conflict did not clear after the helper exited.");
            Console.WriteLine("Live helper detection and clearance passed.");
            Console.WriteLine("Multiple windows, zero-size helper, background flash request, save prompt, tray-only and graceful close passed.");
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(5000)) throw new Exception("Fixture did not exit.");
        }
    }

    static void Fixture()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        static Window Dialog() => new() { Width = 160, Height = 80, Top = -10000, Left = -10000,
            ShowActivated = false, Title = "Fixture" };
        var first = Dialog();
        var second = Dialog();
        bool saved = false;
        first.Closing += (_, e) =>
        {
            if (saved) return;
            e.Cancel = true;
            second.Owner = first;
            second.Show();
            Console.WriteLine("save prompt");
        };
        first.Closed += (_, _) => Console.WriteLine("closed");
        app.Startup += async (_, _) =>
        {
            // A visible but zero-sized Win32 helper must not count as an editor window.
            var helper = CreateWindowEx(0, "STATIC", "Fixture helper", 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
            if (helper == 0) throw new Exception("Failed to create helper window.");
            ShowWindow(helper, 4); // SW_SHOWNOACTIVATE
            first.Show();
            second.Show();
            Console.WriteLine("two");
            while (await Task.Run(Console.ReadLine) is { } command)
            {
                if (command == "hide second") { second.Hide(); Console.WriteLine("one"); }
                if (command == "tray") { second.Hide(); first.Hide(); Console.WriteLine("tray"); }
                if (command == "restore") { saved = true; first.Show(); Console.WriteLine("restored"); }
            }
            saved = true;
            DestroyWindow(helper);
            app.Shutdown();
        };
        app.Run();
    }
}
