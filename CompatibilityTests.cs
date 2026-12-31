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
            var source = app.Source;
            InstallerCompatibility.Manual(app, reason!);
            Check(app.Source == source, "Repeated findings must not duplicate guidance");
            Check(!app.Chosen && !app.Ready && app.NeedsReview && app.Latest == target && app.Source.Contains(reason!),
                "Show incompatible releases under Manual with version and reason");
        }
        var photo = Offer("ArtCraft.PhotoCraft", "PhotoCraft", "0.23.1", "0.25.0", "machine");
        Check(await InstallerCompatibility.Reason(photo, (_, _) => Supported(null)) == null &&
            NeedsInstallerCheck([photo]), "Only a confirmed machine copy can keep the all-users scope");
        var args = Scanner.UpgradeCommand(photo).ArgumentList;
        Check(args.TakeLast(6).SequenceEqual(["--scope", "machine", "--installer-type", "wix", "--custom", "ALLUSERS=1"]),
            "Preserve PhotoCraft's verified all-users installation");
        foreach (var scope in new[] { "", "user" })
        {
            photo.InstallScope = scope;
            var reason = await InstallerCompatibility.Reason(photo, (_, _) => Supported(null));
            Check(reason != null && reason.Contains(scope == "user" ? "installed for your account" : "couldn’t confirm") &&
                !NeedsInstallerCheck([photo]) && !EligibleUserUpdate(photo), "Do not queue an unsupported PhotoCraft scope");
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
            UpdateErrors.NeedsManualReview("0x8A150113") && UpdateErrors.NeedsManualReview("0x8A150114") &&
            !UpdateErrors.NeedsManualReview(msi), "Differentiate incompatible offers from installer failures");
        var linux = Offer("Microsoft.WSL", "Windows Subsystem for Linux", "2.7.11.0", "3.0.5", "user");
        var job = BatchSession.Job.From(linux);
        var native = Scanner.WslCommand(job);
        Check(native.FileName == System.IO.Path.Combine(Environment.SystemDirectory, "wsl.exe") &&
            native.ArgumentList.SequenceEqual(["--update"]) && !native.UseShellExecute && native.CreateNoWindow &&
            native.RedirectStandardOutput && native.RedirectStandardError && native.Environment["WSL_UTF8"] == "1" &&
            linux.NeedsAdmin && job.IsWsl && job.Valid, "WSL requires approval even with a per-user registration");
        try { Scanner.UpgradeCommand(linux); throw new Exception("WSL must never fall back to WinGet"); }
        catch (InvalidOperationException) { }
        try { Scanner.WslCommand(BatchSession.Job.From(photo)); throw new Exception("WSL fallback accepted a different package"); }
        catch (InvalidOperationException) { }
        Check(!(job with { Version = "--install" }).Valid && !(job with { Update = Guid.NewGuid() + ".1" }).Valid,
            "No command arguments or Windows Update identities in a WSL job");
        Scanner.CheckWslOffer(job, "WSL version: 2.7.11.0");
        foreach (var report in new[] { "", "Kernel version: 6.6.7", "WSL version: 3.0.5.0", "WSL version: 3.0.6.0" })
        {
            try { Scanner.CheckWslOffer(job, report); throw new Exception("Attempt to update missing or current WSL"); }
            catch (BatchSkippedException) { }
        }
        foreach (var error in new[] { "0x80073D28 Found Windows Subsystem for Linux", "0x8A150006 Installer failed with exit code: 0x80073d28" })
            Check(UpdateErrors.Describe(linux, error, "").Contains("administrator privileges") &&
                !UpdateErrors.Describe(photo, error, "").Contains("wsl --update"), "Explain package elevation errors");
        Check(!Scanner.WslResult(0, "") && Scanner.WslResult(3010, "") &&
            Scanner.WslResult(unchecked((int)0x80070BC2), ""), "Recognize native WSL restart requests");
        foreach (var code in new[] { 1641, unchecked((int)0x80070669) })
        {
            try { Scanner.WslResult(code, ""); throw new Exception("Missed WSL restart in progress"); }
            catch (RestartInitiatedException) { }
        }
        foreach (var code in new[] { 1223, 1602, unchecked((int)0x800704C7), unchecked((int)0x80070642) })
        {
            try { Scanner.WslResult(code, ""); throw new Exception("Missed WSL cancellation"); }
            catch (BatchSkippedException ex) when (ex.Voluntary) { }
        }
        try { Scanner.WslResult(1, "test error"); throw new Exception("WSL failure lost its diagnostic"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("test error")) { }
        Check(!Scanner.VerifyWsl(linux, "WSL version: 2.7.11.0\nKernel version: 6.6.7") &&
            !Scanner.VerifyWsl(linux, "Kernel version: 6.6.7") &&
            Scanner.VerifyWsl(linux.Copy(), "WSL バージョン: 3.0.5.0") &&
            Scanner.VerifyWsl(linux.Copy(), "W\0S\0L\0 version: 3.0.5.0"), "Only verify the WSL release itself");
        var original = items;
        var previousSuccess = lastSuccess;
        try
        {
            foreach (var manual in new[] { true, false })
            {
                var wsl = linux.Copy();
                if (manual) InstallerCompatibility.Manual(wsl, "Use WSL");
                Check(RunningApplications.NoLocation(wsl), "Warn when WSL's installation directory is unknown");
                wsl.InstallDir = @"C:\Program Files\WSL";
                Check(RunningApplications.Conflict(wsl, helpersOnly: true,
                    snapshot: [new(1, 0, 1, @"C:\Program Files\WSL\wslhost.exe")]) is { Count: 1 },
                    "Check WSL helpers for both manual and automatic offers");
                items = [wsl];
                bool sent = false;
                Task<bool> Update(Entry _, InstallProgress progress) { sent = true; return Task.FromResult(false); }
                Task<string> Report() => Task.FromResult("WSL version: 3.0.6.0\r\nKernel version: 6.6.7");
                void CheckOffer() => Check(wsl.Ready != manual && wsl.NeedsReview == manual &&
                    wsl.Latest == "3.0.5" && Scanner.CanUpdateWsl(wsl) && !lastResults!.Retry.IsVisible,
                    "Preserve the original offer and never retry native WSL via WinGet");
                Check(BatchSession.Job.From(wsl) == job && wsl.NeedsAdmin, "Manual and automatic WSL share the same approved job");
                static Task<string> NoCatalog() => throw new Exception("WSL verification must not use WinGet");
                await RunUpdates([wsl], Update, NoCatalog, prepare: (_, _) => Task.FromResult(AppDecision.Cancel), readWsl: Report);
                CheckOffer();
                await RunUpdates([wsl], Update, Report, prepare: (_, _) =>
                {
                    tracking!.Cancel();
                    return Task.FromResult(AppDecision.Proceed);
                }, readWsl: Report);
                Check(!sent, "Canceled before dispatch");
                CheckOffer();
                foreach (var error in new Exception[] { new BatchSkippedException("Canceled", voluntary: true),
                    new InvalidOperationException("0x8A150010 test") })
                {
                    await RunUpdates([wsl], (_, _) => Task.FromException<bool>(error), NoCatalog, readWsl: Report);
                    CheckOffer();
                }
                await RunUpdates([wsl], Update, NoCatalog, readWsl: Report);
                Check(sent && wsl.Current == "3.0.6.0" && !wsl.Ready && !wsl.NeedsReview &&
                    wsl.ManualVersion == "" && lastResults!.Window.Title == "Updates complete", "Verify newer native WSL releases");
            }
            var pending = linux.Copy();
            InstallerCompatibility.Manual(pending, "Use WSL");
            items = [pending];
            await RunUpdates([pending], (_, _) => Task.FromResult(false), () => Task.FromResult(""), readWsl: () => Task.FromResult("WSL version: 2.7.11.0"));
            Check(pending.AwaitingCheck && pending.Latest == "3.0.5" && !Scanner.CanUpdateWsl(pending) &&
                !pending.Ready && !lastResults!.Retry.IsVisible, "Do not count unchanged WSL as verified");
            foreach (var code in new[] { "0x8A150010", "0x8A150014", "0x8A150113", "0x8A150114" })
            foreach (var scope in new[] { "", "user", "machine" })
            {
                var rejected = Offer("Fixture.App", "App", "1.0", "2.0", scope);
                Exception error = scope == "machine" ? new BatchInstallException(code, "Rejected") : new InvalidOperationException(code);
                items = [rejected];
                await RunUpdates([rejected], (_, _) => Task.FromException<bool>(error), () => Task.FromResult(""));
                bool retry = scope != "" && code is "0x8A150010" or "0x8A150014";
                Check(rejected.Ready == retry && rejected.NeedsReview != retry && rejected.Latest == "2.0" &&
                    lastResults!.Retry.IsVisible == retry, $"Unexpected retry for {scope} {code}");
            }
        }
        finally
        {
            lastResults?.Window.Close();
            lastResults = null;
            lastSuccess = previousSuccess;
            items = original;
            ShowSummary();
        }
        Note("Installer compatibility, PhotoCraft scope and WSL command tests passed");
    }
}
