<p align="center">
  <img src="assets/CerealCommitter.png" width="148" alt="CerealCommitter">
</p>

<h1 align="center">Cereal PC Updater</h1>

<p align="center">
  Check applications, Windows, drivers and games from one Windows desktop app.
</p>

<p align="center">
  <a href="https://github.com/CerealCommitter/Cereal-PC-Updater/releases/latest/download/CerealPCUpdater.exe"><strong>Download for Windows x64</strong></a> ·
  <a href="https://github.com/CerealCommitter/Cereal-PC-Updater/releases/latest">Release notes and checksum</a> ·
  <a href="docs/guide.md">User guide</a> ·
  <a href="docs/build.md">Build and test</a>
</p>

![Cereal PC Updater showing available updates on a sample PC](docs/overview.png)

## Get started

**Requirements:** Windows 11 x64 and the x64 .NET 11 Desktop Runtime, which the app can help install. Windows 10 and Windows on Arm have not been tested.

1. Download **CerealPCUpdater.exe** from [GitHub Releases](https://github.com/CerealCommitter/Cereal-PC-Updater/releases/latest). It is a portable, unsigned Windows x64 application, so Windows may warn about it or block it. [Verify the checksum](#verify-your-download) before opening it, then see [Windows blocks the download](docs/guide.md#windows-blocks-the-download).
2. Open the file as a normal user. If the x64 **.NET 11 Desktop Runtime** is missing, the app asks before downloading Microsoft’s installer. You can cancel or [install the runtime manually](https://dotnet.microsoft.com/en-us/download/dotnet/11.0).
3. Accept the [disclaimer](#disclaimer) before the first scan. Let the scan finish. Double-click a row to see its source and installed version. The scan does not install updates.
4. Save your work. Choose **Update** for one item, **Update selected** for checked rows or **Update all on PC** for all automatic offers, including those hidden by search. Review the list before confirming.

**One Windows approval can authorize every item marked Administrator in a batch.** Individual installers may still ask for input. PC update results stay open after verification so you can review failures, retry eligible items and close the window yourself.

By default, if an app is in use, the updater continues with the rest of the batch and [checks the app again at the end](docs/guide.md#running-applications). For example, if a Git Bash session is open, you can finish your work and close it while other updates run. Apps still in use stay marked **Skipped** for you to retry later.

If a previous WinGet installer is still running, the updater warns you before you confirm another app update. Choose **Show installer** to check for a prompt when a window is available, then **Check again** after setup finishes. [Learn how to track a waiting update](docs/guide.md#tracking-an-update).

If WinGet lists an update that doesn’t match your installation, check **Manual** for the reason and publisher instructions. Windows Subsystem for Linux updates use Microsoft’s `wsl --update` command with administrator approval, including in batches. [Learn about installer compatibility and individual retries](docs/guide.md#when-winget-lists-an-incompatible-update).

## What gets checked?

| Area | Coverage |
| --- | --- |
| Applications | WinGet packages plus selected publisher feeds. Install matching offers or review vendor releases. |
| Windows and drivers | Applicable updates from Windows Update, including separately offered ones marked **Optional**, with installed versions and patch information where available. |
| Hardware | Local inventory and selected NVIDIA and ASRock release comparisons. Some updates require a manual review. |
| Games and launchers | Steam and Epic libraries, client status and supported launcher components. Other detected clients include Ubisoft Connect and Xbox. [See game support](docs/guide.md#games). |

The full scan uses Windows PowerShell, WinGet from App Installer, Windows Update and an internet connection. Coverage depends on available catalogs and the software installed on your PC. **Inventory** means an item was found. **Review** means it needs a closer look. Open **Activity** for errors.

## Updating Cereal PC Updater

Select **Check for updates** next to the version in the lower-left sidebar. It compares your copy with the latest stable GitHub release. If there is a newer version, choose **Download and install**. The app downloads it from GitHub, verifies it, replaces itself in the same folder and restarts. Versions before v1.0.2 need one manual download: close the app and replace the executable. **Scan for updates** at the top checks the PC itself.

### Verify your download

Run this in PowerShell from the download folder and compare the result with the checksum for the same release.

```powershell
Get-FileHash .\CerealPCUpdater.exe -Algorithm SHA256
```

## Privacy and permissions

Inventory and results are processed locally. Scans contact the relevant catalogs, launcher services and publishers. Some checks include hardware models or software identifiers. The updater’s own version check contacts GitHub. Sign in through the launcher or its supported client. Keep diagnostic logs private.

**Advanced Steam Integration is optional and off by default.** It opens a local developer port that other software on the PC could use to control your signed-in Steam session. Fully exit Steam to close it. Read the [setup instructions and limitations](docs/guide.md#advanced-steam-integration) before enabling it.

[User guide](docs/guide.md) · [Troubleshooting](docs/guide.md#troubleshooting) · [Build instructions](docs/build.md) · [Report a problem](https://github.com/CerealCommitter/Cereal-PC-Updater/issues/new/choose) (GitHub account required) · [Security](SECURITY.md) · [Third-party notices](THIRD-PARTY-NOTICES.md)

## Disclaimer

**Use Cereal PC Updater at your own risk. You are solely responsible for anything it does or changes on your PC, including software, operating system or hardware corruption or damage.** It is provided "as is", without warranty of any kind. To the maximum extent permitted by law, CerealCommitter and contributors are not liable for any claim, damage or loss arising from the app or its use, including data loss, failed updates, system or driver problems, downtime, or issues with games and accounts.

Since v1.0.1, the app asks you to agree to this on first launch, before the app scans or updates anything. If the .NET runtime is missing, its setup prompt comes first and includes a short version of the same notice.

You are responsible for reviewing updates before you approve them and for backing up your data. Updates come from Microsoft, publishers and other third parties, who are responsible for their own software. The full terms are in the [MIT License](LICENSE).

## License

The code is released under the [MIT License](LICENSE): you can use, modify, and share it, as long as the copyright notice stays with it. It comes with no warranty.

Not covered by the license:

- The CerealCommitter logo (`assets/CerealCommitter.png`, `assets/app.ico`, and the copies in the screenshots and built into `CerealPCUpdater.exe`). It remains © CerealCommitter. If you reuse the code, use your own logo.
- Third-party components and names. The .NET component built into the executable has its own [notice](THIRD-PARTY-NOTICES.md). Product names and trademarks belong to their respective owners.

Screenshots use sample inventory. Cereal PC Updater is an independent project by CerealCommitter. It is not affiliated with Microsoft, Valve, Epic Games or the other publishers it checks.
