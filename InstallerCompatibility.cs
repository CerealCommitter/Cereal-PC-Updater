using System.Text.RegularExpressions;

namespace ComputerUpdater;

// A newer catalog version isn't necessarily an in-place upgrade for this
// installation. Scope and technology can change between publisher releases.
internal static class InstallerCompatibility
{
    internal static bool PhotoCraft(Entry item) => item.Package == "ArtCraft.PhotoCraft" && item.Target == "0.25.0";
    internal static string PhotoCraftScopeAdvice(Entry item) => item.InstallScope == "user"
        ? "PhotoCraft is installed for your account. WinGet doesn’t offer a per-user installer for 0.25.0. Check the publisher’s instructions to keep your current installation."
        : "WinGet couldn’t confirm an all-users PhotoCraft installation. Scan again or use the publisher’s installer with the existing installation scope.";
    internal static bool NeedsCheck(Entry item) => item.Ready && item.UpdateId == "" &&
        (PhotoCraft(item) || item.Package is "ArtCraft.CraftLauncher" or "Docker.DockerDesktop" or "Microsoft.PowerShell");

    internal static void Manual(Entry item, string reason)
    {
        if (item.Target != "") item.ManualVersion = item.Target;
        item.Target = "";
        item.Chosen = false;
        item.State = "Review";
        if (!item.Source.Split('\n').Contains(reason)) item.Source += "\n" + reason;
    }

    internal static string Advice(string id) => id switch
    {
        "Docker.DockerDesktop" => "Use Check for updates inside Docker Desktop to keep your current installation mode.",
        "ArtCraft.CraftLauncher" => "Check for updates in ArtCraft Launcher. Ask ArtCraft about migration before switching installation modes.",
        "Microsoft.PowerShell" => "Check Microsoft’s PowerShell installation options. Installing MSIX separately may leave the original MSI copy installed.",
        "Microsoft.WSL" => "Open item details and choose Update with WSL, or run wsl --update in Windows Terminal.",
        _ => "Check the publisher’s update options."
    };

    internal static string? Instructions(string id) => id switch
    {
        "Docker.DockerDesktop" => "https://docs.docker.com/desktop/setup/install/windows-install/#installation-modes",
        "ArtCraft.CraftLauncher" or "ArtCraft.PhotoCraft" => "https://getartcraft.com/faq",
        "Microsoft.PowerShell" => "https://learn.microsoft.com/powershell/scripting/install/install-powershell-on-windows",
        "Microsoft.WSL" => "https://learn.microsoft.com/windows/wsl/basic-commands#update-wsl",
        _ => null
    };

    internal sealed record Finding(Entry? Item, string Message);

    static string Failure(Exception ex) => ex is TimeoutException or OperationCanceledException
        ? "WinGet timed out." : ex.Message;

    internal static async Task<List<Finding>> Check(List<Entry> inventory)
    {
        // Publisher feeds can update the same rows in parallel (including
        // PowerShell). Probe copies, then merge findings after all feeds finish.
        var originals = inventory.Where(NeedsCheck).ToList();
        var apps = originals.Select(item => item.Copy()).ToList();
        if (apps.Count == 0) return [];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try { await Scanner.CheckScopes(apps, timeout.Token); }
        catch (Exception ex) { return [new(null, $"WinGet couldn’t check installed app scopes. {Failure(ex)}")]; }
        var findings = await Task.WhenAll(apps.Select(async (item, index) =>
        {
            try
            {
                async Task<bool?> Available(string scope, string type)
                {
                    string[] args = ["show", "--source", "winget", "--id", item.Package, "--exact", "--version", item.Target,
                        "--scope", scope, "--output-locale", "en-US", "--disable-interactivity"];
                    if (type != "") args = [.. args, "--installer-type", type];
                    return ParseShow(await Scanner.Run(Scanner.Winget, 10, timeout.Token, args));
                }
                var reason = await Reason(item, Available);
                return reason == null ? null : new Finding(originals[index], reason);
            }
            catch (Exception ex) { return new Finding(null, $"WinGet couldn’t check installer compatibility for {item.Package}. {Failure(ex)}"); }
        }));
        return findings.OfType<Finding>().ToList();
    }

    internal static bool? ParseShow(string output)
    {
        var lines = output.ReplaceLineEndings("\n").Split('\n');
        var start = Array.FindLastIndex(lines, x => x.Trim() == "Installer:");
        if (start < 0) return null;
        foreach (var line in lines.Skip(start + 1))
        {
            if (line.TrimStart().StartsWith("Installer Type:", StringComparison.OrdinalIgnoreCase)) return true;
            if (line.TrimStart().StartsWith("No applicable installer found", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return null;
    }

    internal static async Task<string?> Reason(Entry item, Func<string, string, Task<bool?>> available)
    {
        string scope = item.InstallScope;
        if (PhotoCraft(item))
            return scope == "machine" ? null : PhotoCraftScopeAdvice(item);
        if (scope is not ("machine" or "user")) return null;
        if (item.Package == "Microsoft.PowerShell")
        {
            if (scope != "machine" || !Regex.IsMatch(item.Name, @"^PowerShell 7(?:\.\d+){0,3}-(x64|x86|arm64)$", RegexOptions.IgnoreCase))
                return null;
            if (await available(scope, "wix") == false && await available(scope, "msi") == false &&
                (await available(scope, "msix") == true || await available("user", "msix") == true))
                return "WinGet offers MSIX but no matching MSI upgrade for this PowerShell installation. " + Advice(item.Package);
            return null;
        }
        if (item.Package is not ("Docker.DockerDesktop" or "ArtCraft.CraftLauncher")) return null;
        string other = scope == "machine" ? "user" : "machine";
        if (await available(scope, "") != false || await available(other, "") != true) return null;
        var mismatch = scope == "machine"
            ? "Installed for everyone. WinGet only offers a per-user installer."
            : "Installed for your account. WinGet only offers an all-users installer.";
        return mismatch + " " + Advice(item.Package);
    }
}
