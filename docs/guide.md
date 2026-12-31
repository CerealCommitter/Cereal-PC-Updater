# Cereal PC Updater user guide

[Download the Windows x64 release](https://github.com/CerealCommitter/Cereal-PC-Updater/releases/latest) · [Overview](../README.md) · [Troubleshooting](#troubleshooting)

## Getting started

Save **CerealPCUpdater.exe** in a folder you control. Launch it as your normal Windows user. Keep Windows PowerShell, App Installer with WinGet, and Windows Update available for the full scan.

### Windows blocks the download

The app is unsigned, so Windows cannot confirm its publisher. First [compare the file's SHA-256 checksum](../README.md#verify-your-download) with the one on the same GitHub release. If it does not match, delete the file.

- **Microsoft Defender SmartScreen** may show **Windows protected your PC**. If the checksum matches and you choose to trust the app, select **More info**, then **Run anyway**. Managed PCs may not offer that option.
- **Smart App Control** on Windows 11 can block unsigned apps, and it has no exception for a single app. We do not recommend turning it off to run this updater. On a PC where it blocks the app, wait for a signed release.

### First launch

If the machine-wide x64 .NET 11 Desktop Runtime is missing, a Windows dialog offers **Download and install**, **Microsoft download page** and **Cancel**. Cancel is the default. No runtime download starts until you choose to install. The automatic option downloads about 60 MiB from Microsoft, verifies the file against a pinned SHA-256 digest and trusted Microsoft signature, and starts Microsoft setup. Windows may ask for administrator approval. The shared runtime stays installed for other apps.

After setup, the updater checks for the runtime again and opens automatically. If setup requires a restart, restart Windows yourself and reopen the updater. For offline PCs, install the [x64 .NET 11 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) separately. The prompt is disabled for administrator helpers, diagnostic commands and elevated sessions. An existing compatible runtime skips setup entirely.

### User agreement

Since v1.0.1, the app shows a responsibility agreement the first time you open the app. Tick the box and choose **Agree and continue** to use it. **Exit**, Esc or closing the window quits before the app scans or updates anything. If you installed the .NET runtime from the earlier setup prompt, it stays installed. Your answer is saved for your Windows account in %LOCALAPPDATA%\ComputerUpdater\agreement.json, and you are asked again only if the terms change or that file is removed. See the [disclaimer](../README.md#disclaimer).

### Checking the updater itself

Click **Check for updates** next to the version at the bottom of the sidebar. This sends a request to GitHub’s public Releases API without sending your inventory. You’ll see the installed and latest stable versions. Since v1.0.2, choose **Download and install** to update. The app downloads the new version into its own folder, checks the size, SHA-256 and version against the GitHub release, replaces itself under the same file name and restarts. If a check fails or the new version can’t start, the current version stays. The previous version is removed once the new one opens. **View release on GitHub** opens the release notes and download in your browser.

If the app is in a folder that needs administrator access, such as Program Files, move it to a folder you can edit or replace the file yourself. Close other open copies of the app and let any scan finish before updating.

Preview builds are excluded. If an update is running or another dialog is open when the check finishes, the result appears beside the version instead of in a new window. Check again when you are done to install it.

### Scanning your PC

1. Open the app as your normal user. A full scan starts automatically. It checks installed applications against WinGet and supported publisher feeds, searches Windows Update for applicable patches, optional updates and drivers, and checks supported hardware, launchers and game libraries. The scan installs nothing. Check **Activity** for any sources that failed. Problems are marked **Issue** and shown in red.
2. Choose **Scan for updates** to run another full scan. Public and local checks run immediately. **Skip Windows check** lets the other sources finish if Windows Update stalls. The app waits up to two minutes for the standard Windows search and two more for optional updates and avoids starting duplicate searches. Use **Accounts** to see whether Steam and Epic are signed in, open their sign-in or connect Legendary for account-specific game checks. The status comes from local launcher records and updates while the window is open. It never shows account names. The classic Epic launcher doesn’t report its sign-in here.
3. **Automatic** lists upgrades that **Update all** installs. On Overview, **Windows** shows patches, optional updates and drivers offered by Windows Update, including any waiting for a restart or another check. They also count as automatic or manual. **Games** shows pending game updates. **Launchers** shows pending client and launcher component updates, including Ubisoft Connect Services. **Manual** lists what **Update all** leaves to you: newer publisher releases, uncertain builds, repair requests, incomplete checks and optional Windows updates. The Games page calls this tab **Review**. Double-click a row for the details and source. The Games sidebar count excludes launchers and their components.
4. Click **Update** to confirm a single package. **Update all on PC** covers the entire automatic list, including rows hidden by search. The corresponding buttons inside categories cover just that category. **Update selected** can include checked rows from multiple categories. Review the confirmation list and save work before installing.

### When WinGet lists an incompatible update

WinGet can list a newer version even when it has no installer for your copy. For Docker Desktop and ArtCraft Launcher, the updater checks whether WinGet offers an installer for the same Windows account or for everyone on the PC. For a machine-wide PowerShell 7 MSI installation, it checks for an MSI upgrade before treating an MSIX release as an automatic update.

When these checks identify a mismatch, the version stays visible under **Manual**. Open the row to read the reason and follow **Publisher instructions**. The updater won’t uninstall a copy, change who it’s installed for or switch package formats to make the update work.

Some installers don’t specify whether they’re for one account or everyone. If WinGet finds no match using the batch settings, try **Retry failed** when only that app failed. If several failed, choose **Update** on each row individually. A single update lets WinGet detect the installation, except when PhotoCraft requires an all-users installer. If WinGet still finds no match, the offer moves to **Manual** until the next scan.

- For PhotoCraft 0.25.0, the updater checks that the existing installation is for everyone and requests the same setting from the MSI. This applies to individual and batch updates.

### Windows Subsystem for Linux

Save Linux and Docker work first. WinGet can list WSL for your account even when Windows requires administrator privileges to install the update (error `0x80073D28`). **Update**, **Update with WSL** in item details and **Update all** use [Microsoft’s WSL update command](https://learn.microsoft.com/windows/wsl/basic-commands#update-wsl) with administrator approval. In a batch, WSL shares the administrator approval with the other selected administrator updates.

The helper checks `wsl --version` first. If it cannot confirm an older installed version, it skips the command. Otherwise, `wsl.exe --update` requests the latest WSL release, which may differ from WinGet’s offer. Packages inside Linux distributions stay unchanged. The updater verifies the installed version separately from WinGet. It must have increased and reached at least the listed version.

If verification is inconclusive, check `wsl --version` in Windows Terminal and scan again. To retry a canceled or failed WSL update, open its details and choose **Update with WSL**. For a manual update, open Windows Terminal as administrator, run `wsl --update`, then check `wsl --version`.

### Tracking an update

![Example download progress with speed and time remaining](progress.png)

The **PC updates** window follows each item through installation and version checks. The window and main banner show a percentage for the current phase when WinGet or Windows Update reports one. The updater also reads downloaded bytes from Windows Delivery Optimization for the matching URL and checks the active installer’s progress bar. Percentages can reset between download, removal and installation. When a phase has no measurable total, the bar animates and elapsed time remains visible.

- **Run in background** or the window’s close button hides progress while updates continue. Choose **View progress** on the main banner to return.
- **Show installer** brings an ordinary setup window forward when available.
- **Stop after this** skips the rest of the queue without interrupting the active installer.
- **Stop waiting** lets you leave a stalled update and skips the remaining queue. The active installer may continue. Check its status before trying again.

Before you confirm one or more WinGet updates, the updater looks for active installers in your Windows session, including setups left running after **Stop waiting**. If you see **Another installer is running**, check the name, start time and process ID. Use **Show installer** to look for prompts, then **Check again** once setup finishes. **Cancel** keeps your selection. **Continue anyway** takes you to the usual confirmation and may leave WinGet waiting. Avoid starting the same update twice.

During preparation, **Git installer is running** means a separate setup was detected. If WinGet reports that it’s waiting and Git is the only matching WinGet setup, the message changes to **Waiting for Git installer to finish**. The updater pauses its stall timer during the wait and rechecks automatically. It never stops the other installer.

If several installers are running, the updater prioritizes one with an accessible window. Use **Show other installer** to bring it forward. If Windows prevents the updater from restoring that window, try Alt+Tab or the taskbar. Silent installers may have no window. These checks can miss protected processes, installations under a different administrator account and other Windows sessions. They cannot confirm which process holds a lock.

After 20 seconds without a progress change, the updater reports how long it has been waiting or shows recent installer activity. For WinGet apps, **Possible stall** appears when a measured, incomplete download stops advancing for 90 seconds or an observed installer shows no progress or significant activity for 90 seconds. The updater samples CPU time and I/O every three seconds and ignores console hosts. The administrator helper reports activity for elevated batches. Windows Update, drivers, unmeasured downloads and setups without an observable installer process show a waiting message without a stall alarm.

Check the installer for prompts and save your work. If setup offers **Cancel**, you can cancel there and let the updater continue once setup exits. The updater never starts a second installation over one it is still tracking.

After the queue finishes, the updater checks installed versions and Windows offers together. The results window returns even if you ran updates in the background. Review each item, then choose **Close** or press Esc to dismiss the results. Starting another confirmed PC update replaces the previous results window. The previous summary remains in **Activity**. A fully verified batch also leaves a timestamp above the banner.

When download byte counts are available, the window and main banner show recent speed and estimated time left for the current download. The estimate excludes installation and the rest of the queue. It disappears when progress stalls and resets when the transfer restarts.

The updater flashes the taskbar and plays a system alert when it detects a minimized installer or a Windows approval prompt. Detection is best effort. A Windows prompt in your session can belong to another app. Check the requesting program, path and publisher before approving. Unsigned builds may show Unknown publisher. Decline any request you cannot identify. Windows handles UAC separately. Check the taskbar or Alt+Tab if you cannot see a prompt.

### Running applications

Before a WinGet application update, the updater looks for running programs in the app’s installation folder in your Windows session. For example, it can identify Git Bash sessions started by Claude Code. Save your work and close the affected terminals when convenient. Detection depends on readable paths and process information. If the updater can’t identify an application path, it warns you before installation. Close that app yourself before continuing.

**Skip and continue when apps are in use** is on by default for batches. A blocked app moves to the end of the queue. The updater allows at least ten seconds after the last deferral before checking again. It installs the app under the original approval only if the conflict has cleared. Apps still in use appear as **Skipped** with a reason. Close them and use **Retry skipped** in the results. Already launched installers are never automatically retried.

Uncheck that option to decide on each conflict. **Skip and continue** leaves that app out until you explicitly retry. **Cancel remaining updates**, Esc or closing the prompt stops the queue. A single update always prompts about a detected conflict. **Close and update** requests a normal exit only with your permission. The updater never forces an app to quit or sends a close request to the app that started a helper. **Try without closing** lets the installer handle a running app. Save first because the installer may close the app itself or fail.

Multiple windows, elevated apps and apps without a safe exit request need manual closure. When running in the background, the updater signals the taskbar for a decision or a completed batch, including unsuccessful results. A background decision prompt also plays the Windows alert sound. After saving work or dismissing a prompt, **Check again** can offer another normal close request.

If the app stays open, check for a save prompt or close it manually, then select **Check again**. For Greenshot, right-click its system tray icon and choose **Exit**. Apps without a reliable executable match can still require manual closure during setup. If installation fails, the results show a short explanation and **Activity** shows the technical details.

### Batch approval

**One Windows approval covers all updates marked Administrator in the confirmation list.** Review the names, IDs and versions before approving. Clear an item or a whole group to exclude it. Items under **Will be skipped** are excluded from the install count. The updater checks WinGet’s machine and user scopes before confirming a batch. Machine-wide apps, Windows patches and drivers run first through one temporary administrator helper. Declining approval skips that group without another request. The helper exits after the group finishes or the queue stops. Apps marked **Your account** run in the normal session. A batch containing only user apps needs no administrator helper.

An installer may still ask for permissions, license acceptance, sign-in or other input. For apps installed through WinGet, the batch skips offers without a unique installation scope. Scan again or update that app individually. The helper checks each machine package against a fresh listing and uses the exact approved IDs and versions. WSL uses the separate version check described above. The helper never receives shell commands or installer paths.

The queue continues after ordinary failures. The summary reports verified, failed, skipped and unconfirmed items. **Retry failed**, **Retry skipped** or **Retry updates** opens a fresh confirmation for matching offers that remain available. Canceling before installation or using **Stop after this** keeps the unstarted items available to retry. If an installer could still be running or a restart is needed, check its status and scan again before retrying. A retry is a new batch with its own approval. If the helper disconnects during a job, the queue stops. Check the installer and scan again before retrying. Updates that need a restart to finish are grouped into one notice while compatible jobs continue. The queue stops if Windows is already restarting or requires a restart before installation. Save work, restart Windows yourself and scan again. Until then, updates that need a restart show **Restart required** and the banner reminds you, even after another scan. Cereal PC Updater never requests an automatic reboot.

The updater checks completed apps against one fresh WinGet listing. Installed Windows and driver offers are checked against a new Windows Update search. If that search fails or still lists the update, the updater tries again for about a minute. It stops waiting for any search that takes over two minutes. A network driver can briefly drop the connection. Unconfirmed items keep the last known version and requested target until the next scan. Choose **Scan for updates** to refresh all other inventory records and sources.

## Games

![Sample launcher status and game library](games.png)

**Games → Refresh games** checks both libraries without repeating the Windows scan or prompting for sign-in. Steam and Epic cards show client status and most recent available self-check or release comparison. The library refresh time records when this app read the libraries. Check **Activity** for failures. An incomplete check can leave missing games or unknown versions.

Filter by **Steam** or **Epic** and use **Updates** or **Review**. The Games table excludes recognized launchers. Additional cards appear for installed clients such as Ubisoft Connect, Xbox, Origin, EA app, Battle.net and GOG Galaxy. The PC scan supplies installed versions and WinGet offers. Open these clients to check their game libraries. Steam-managed launcher components appear on the corresponding card. Steam and Epic manage their own downloads. Their installer packages appear separately in Applications and are excluded from every automatic action.

Launcher cards, inventory rows and details use the same status labels. **Client current** means the matched source reported no newer client. **Update available** indicates a newer release or launcher upgrade offer. **Check in app** means the launcher needs a manual check. A pending game or Steam component does not change the client badge.

Startup, **Scan for updates** and **Refresh games** compare two additional clients when installed.

- **Ubisoft Connect** shows the installed client and the release in Ubisoft’s Windows installer metadata. The updater requests only the first 256 KiB and never runs that file. **Patch ready** means Ubisoft has already downloaded a newer client patch. Open Ubisoft Connect to apply it. If the public check fails, **Downloaded** identifies a locally verified newer patch. A matching WinGet offer can use a four-part installer version for the same three-part client release.
- **Xbox** shows the installed version alongside the public Microsoft Store listing for this PC’s region and architecture. **Ahead of Store** means the installed app is newer than the listing. No downgrade is offered. Open **Store** to check availability for your account.

**Ubisoft Connect Services** is a separate Steam component. Steam can require content changes while keeping the installed build number. **Content update** shows that matching target under **Available**. **Not reported** means Steam has supplied no target build.

Choose **Update** or **Resume** beside a pending game. Steam offers direct setup on your first request. For Epic, **Update only** opens the Epic library and uses Windows accessibility to invoke a visible, enabled English download control for that one title. If the launcher hides its controls, the title is ambiguous, or the game is off screen, start the download in the launcher. **Update and play** sends a launch request for the exact game ID and can start the game immediately or after required downloads. This option requires a recognized ID. The updater never selects it automatically. **Refresh games** reads the resulting status. A request alone cannot confirm a completed download.

- **Steam** reads local manifests across registered library folders. Entries include shared components and tools. **No update flagged** describes local state. Open Steam online and refresh to catch newly scheduled downloads. The installed branch determines build IDs. The app displays the recorded Steam update preference when recognized. Use **View in Steam** in item details to request a game's library page, or **Downloads** to manage its queue. At startup and on refresh the updater checks the installed client against the public stable Windows manifest from Valve without signing in. The card shows the check time. Beta channels are skipped.
- **Epic** reads the new EGLv2 installation index and cached game names, or the classic launcher’s installed and staged manifests. EGLv2 checks must match the installed launcher version or the game’s full product ID and installed build. The updater uses recent checks from up to five launcher sessions. The launcher’s own version comes from the settings Epic downloads about every 15 minutes while it is open. The updater compares them with the version check in Epic’s log, which can be deleted while Epic stays open. Unreal Engine, its plugins and add-ons are not listed as games. Open Epic online and refresh to pick up new results. **Check Epic** indicates a missing online comparison. A different account build is listed for review because version names do not reliably establish release order. Launcher checks and classic-client EGLv2 upgrade offers come from local Epic files and expire after 24 hours. Dismissing a prompt leaves the recorded offer visible until Epic withdraws it or the evidence expires. Use Open Epic to review the upgrade. Open Epic Settings to look for **Restart and Update**. The Epic button opens the library where you can search for the title.
- **Optional Epic game comparisons** use the third-party [Legendary CLI](https://github.com/derrod/legendary/releases). In **Accounts** choose a trusted copy of legendary.exe. Confirm the file path and displayed SHA-256 digest against a trusted source. The digest is checked again before execution. It detects file changes and cannot establish publisher identity. Use **Sign in** if needed, finish the separate authorization process, then return to **Refresh games**. For titles without fresh native checks, the updater asks Legendary for Windows library versions and compares them by Epic app ID. Different build strings require confirmation in the launcher. The executable selection lasts until you disconnect or quit. Legendary manages its own sign-in and local cache. Disconnecting stops these checks without logging Legendary out.

The updater does not change launcher manifests or download game files. The launcher formats can change. If an entry is missing, check Activity and the launcher's own library.

### Advanced Steam Integration

1. In Cereal PC Updater, open **Games** and click **Update** beside a Steam game. Read the local access warning and select **Enable and queue**. You can also change this preference with **Advanced** on the Steam card. Both advanced mode and daily scheduling default to off.
2. If Steam is running normally, **Restart Steam and queue** asks Steam to exit, reopens it in advanced mode and requests the selected games. Save your work first. The updater checks for running games and downloads before requesting a restart. It never forces Steam to close or changes its shortcuts. Sign in only in Steam.
3. Choose **Update** on a game, or **Update Steam games** at the bottom of Games. The batch includes all eligible Steam games, even those hidden by search. Launcher components are excluded from game batches and daily game scheduling. Update them individually from **Overview → Launchers**. Clear any unwanted titles before choosing **Queue selected**. Use **Open Downloads manually** to manage the queue yourself without changing the advanced setting.
4. The **Steam updates** window follows manual requests about once a second. It shows the queue, elapsed time, download and installation progress, plus speed and estimated download time when Steam supplies them. If live data is unavailable, it uses local records that may update less often. The percentage applies to the current stage. Downloading can finish before Steam applies and verifies files. Choose **Run in background** to keep tracking. Use **Steam progress** in the header to return even during a PC update, or **Progress** beside an updating game. Progress changes preserve table sorting and selection. After a resume request the updater allows up to a minute for a stale paused record to refresh. The window closes automatically after all installed builds are confirmed. If Steam installs a different build than it first planned, such as a newer release, that counts as finished. Pauses and errors bring the window back for review. Closing it while another download is active backgrounds tracking. Use **Show launchers** to expand the cards on shorter screens. Steam Downloads stays available if another app occupies the developer port. Epic games use individual row actions. **Stop waiting** ends the current launcher request loop. Check the launcher for downloads already requested before trying again. Keep the game visible in the Epic library so the updater can find its Update button.
5. Optional daily scheduling runs once during the selected hour in local time while Cereal PC Updater is running. It checks known manifests for pending games, skips paused and on-launch games and waits while Steam reports a game is running. It can start a closed Steam client. A standard Steam session blocks the connection. Check Activity for skipped or unsuccessful attempts. Preferences are saved under %LOCALAPPDATA%\ComputerUpdater\steam.json.

**Local access warning.** This uses an unofficial Steam client interface that may change. Starting Steam in advanced mode opens a developer port on this PC. Other local software could control the signed-in session. The updater checks the port owner, Valve signature, local addresses and Steam UI context. Those checks apply only to the updater. Disable advanced mode and fully exit Steam to close the port, then launch Steam normally. Closing Cereal PC Updater alone leaves Steam running.

## What the indicators mean

- **Update** outside Games means WinGet or Windows Update offered an upgrade. WinGet uses the configured winget catalog and its refresh policy. The app requests the exact ID and offered version. Packages with additional agreements or prompts may need manual installation. Windows updates are checked again by identity and revision before installation.
- **Review** indicates a newer publisher release outside automatic coverage or an uncertain installed version. These rows appear under **Manual**, or **Review** on the Games page. Check the appropriate vendor app or site. Chrome is compared with the newest fully published stable build, so small early rollouts are not flagged. Google may take several days to offer that build to every PC. Direct comparisons use stable releases of Chrome, Firefox, PowerShell, GitHub CLI, PowerToys and uv where recognized. Windows 11 GeForce checks use NVIDIA Game Ready releases. NVIDIA drivers show NVIDIA’s own version number, such as 621.01. The details also show the longer Windows number for the same driver. ASRock checks use supported retail board product pages. These checks never download installers directly.
- **Optional** outside Games means Windows returned the update only when asked for optional ones, such as an early fix that a later monthly update will include. Other previews and drivers that Windows returns in its standard search are marked **Update**, even if Settings calls them optional. It appears under **Manual** and in the Overview **Windows** tab. **Update all** and the select-all box leave it out. Clearing the select-all box clears it too. Choose **Update** on its row or tick it to install it.
- **Checked** means the matched source reported no newer version. Catalog delays, staged releases and alternate channels can affect results.
- **Inventory** means a local record. Windows Update offers appear separately. Windows patches use the name from Microsoft Support or the local update history, and **View KB** opens the article when Microsoft has one. The app cannot determine currency for every device, firmware image or application. Multiple registrations, devices and packages can represent the same product. Portable apps and some patches may be absent.

Online scans contact the configured update services and applicable manufacturers. Direct hardware checks request model-specific information. To show readable names, the scan requests the Microsoft Support page for each Windows update listed by KB number. Scan results stay in memory during normal use. There is no central fleet server.

## Troubleshooting

| What you see | What to do |
| --- | --- |
| Apps missing or a scan incomplete | Each page counts only the failed checks that affect it. **Overview** counts them all. Open **Activity** and **Scan coverage**. Check that `winget --version` works in PowerShell and that Windows Update is reachable. Retry the scan after resolving any source errors. |
| Windows blocks CerealPCUpdater.exe | Verify the checksum, then follow [Windows blocks the download](#windows-blocks-the-download). |
| No progress during an installation | Check for Windows approval, a minimized setup window or an open application. Use **Show installer** when available. Some installers never report percentages. |
| An installer finished but the version is unconfirmed | Restart if requested. Run a new scan and check the application’s own version before retrying. |
| An update is still pending in Steam or Epic | Open the signed-in launcher, check its queue and refresh Games. Some client or game updates require interaction in that launcher. |
| GitHub update check unavailable | Check your connection and try later, or open [Releases](https://github.com/CerealCommitter/Cereal-PC-Updater/releases). A failed check leaves the installed version unchanged. |

For a reproducible problem, [open an issue](https://github.com/CerealCommitter/Cereal-PC-Updater/issues/new/choose). A GitHub account is required. Report vulnerabilities [privately](../SECURITY.md). Include the app version, Windows build, update source and steps. Remove personal paths, account IDs, machine names and tokens from screenshots or logs.
