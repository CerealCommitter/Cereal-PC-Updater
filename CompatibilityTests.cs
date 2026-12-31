namespace ComputerUpdater;

public partial class MainWindow
{
    async Task CompatibilityTests()
    {
        static void Check(bool result, string message)
        {
            if (!result) throw new InvalidOperationException(message);
        }
        static Entry Offer(string id, string name, string version, string target, string scope) =>
            new() { Package = id, Name = name, Group = "Applications", Current = version,
                Target = target, InstallScope = scope, Chosen = true, State = "Update" };
        static Task<bool?> Supported(bool? value) => Task.FromResult(value);
        Check(InstallerCompatibility.ParseShow("Installer:\r\n  No applicable installer found; see logs for more details.") == false &&
            InstallerCompatibility.ParseShow("Installer:\n  Installer Type: wix") == true &&
            InstallerCompatibility.ParseShow("Description: No applicable installer found") == null,
            "Only interpret WinGet installer data");
        var docker = Offer("Docker.DockerDesktop", "Docker Desktop", "4.85.0", "4.103.0", "user");
        var craft = Offer("ArtCraft.CraftLauncher", "ArtCraft Launcher", "0.19.2", "0.21.3", "machine");
        var shell = Offer("Microsoft.PowerShell", "PowerShell 7.6.11.0-x64", "7.6.11.0", "7.7.1.0", "machine");
        foreach (var app in new[] { docker, craft, shell })
        {
            var reason = await InstallerCompatibility.Reason(app, (scope, type) =>
                Supported(app == shell ? type == "msix" : scope != app.InstallScope));
            Check(reason != null && await InstallerCompatibility.Reason(app, (_, _) => Supported(true)) == null &&
                await InstallerCompatibility.Reason(app, (_, _) => Supported(null)) == null, "Require positive mismatch evidence for " + app.Name);
            var target = app.Target;
            InstallerCompatibility.Manual(app, reason!);
            Check(!app.Chosen && !app.Ready && app.NeedsReview && app.Latest == target && app.Source.Contains(reason!),
                "Show incompatible releases under Manual with version and reason");
        }
        var photo = Offer("ArtCraft.PhotoCraft", "PhotoCraft", "0.23.1", "0.25.0", "machine");
        var args = Scanner.UpgradeCommand(photo).ArgumentList;
        Check(args.TakeLast(6).SequenceEqual(["--scope", "machine", "--installer-type", "wix", "--custom", "ALLUSERS=1"]),
            "Preserve PhotoCraft's verified all-users installation");
        foreach (var scope in new[] { "", "user" })
        {
            photo.InstallScope = scope;
            try { Scanner.UpgradeCommand(photo); throw new Exception("Unconfirmed scope authorized an all-users change"); }
            catch (BatchSkippedException) { }
        }
        photo.Target = "0.26.0";
        Check(!Scanner.UpgradeCommand(photo).ArgumentList.Contains("--custom"), "Do not pass MSI properties to an unknown release");
        const string msi = "0x8A150006 Installer failed with exit code: 1603";
        Check(UpdateErrors.Describe(photo, msi, "Already installed for everyone. Pass ALLUSERS=1").Contains("Everyone") &&
            !UpdateErrors.Describe(photo, msi, "").Contains("Everyone"), "Require MSI scope evidence");
        Check(!UpdateErrors.Describe(shell, "0x8A150014 No installed package found", "").Contains("already be installed") &&
            UpdateErrors.NeedsManualReview("0x8A150010 No applicable installer found") &&
            UpdateErrors.NeedsManualReview("0x8A150014 No installed package found") &&
            !UpdateErrors.NeedsManualReview(msi), "Differentiate incompatible offers from installer failures");
        var linux = Offer("Microsoft.WSL", "Windows Subsystem for Linux", "2.7.11.0", "3.0.5", "user");
        var native = Scanner.WslCommand(linux);
        Check(native.FileName == System.IO.Path.Combine(Environment.SystemDirectory, "wsl.exe") &&
            native.ArgumentList.SequenceEqual(["--update"]) && !native.UseShellExecute &&
            Scanner.UpgradeCommand(linux).ArgumentList.First() == "upgrade", "Keep the native WSL command separate from WinGet");
        try { Scanner.WslCommand(photo); throw new Exception("WSL fallback accepted a different package"); }
        catch (InvalidOperationException) { }
        Note("Installer compatibility, PhotoCraft scope and WSL command tests passed");
    }
}
