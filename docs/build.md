# Build and test Cereal PC Updater

Run these commands in PowerShell 7 from the repository root on Windows x64. Use a regular user account for the tests.


Use the Windows x64 .NET 11 SDK with Visual Studio C++ x64 build tools and a Windows SDK. The publish step builds the static native startup host and packages the managed app with the SDK single-file bundler. The startup host resolves the machine-wide runtime under Program Files and runs the managed bundle in memory. No managed DLLs are extracted to a temporary directory. Use the published build to test first launch. A development build uses the standard SDK host.

```powershell
dotnet build
dotnet run --project tests/SteamTransport/SteamTransport.csproj
dotnet run --project tests/RunningApps/RunningApps.csproj
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o dist
Start-Process -FilePath .\dist\CerealPCUpdater.exe -ArgumentList --test -Wait
Start-Process -FilePath .\dist\CerealPCUpdater.exe -ArgumentList --capture -Wait
Get-Content ui.local.txt
# PowerShell 7
.\tests\Startup\test.ps1
```

Run the RunningApps test as a normal Windows user. It exercises real window detection, multiple windows, a zero-size helper window, a background taskbar flash request, a simulated save prompt, a tray-only state and a normal exit using its own child process.

The native tests exercise missing runtimes, a base-only runtime, cancellation and setup outcomes. Add `-DownloadTest` to verify the actual Microsoft download. The test binary excludes the functions that run setup and relaunch the app. Recheck the SDK bundle marker on SDK changes. When servicing the release, refresh the installer name, versioned HTTPS path, exact length and SHA-256 together in `bootstrap/setup.cpp` and rerun the download test. The current pin is the Windows Desktop Runtime 11.0.1 x64 installer.

Installed copies update from the latest stable GitHub release. Attach the executable as `CerealPCUpdater.exe` and give it the same version as the tag in both `ComputerUpdater.csproj` and `bootstrap/app.rc`. The app rejects a file whose version doesn’t match. The new version must call `SelfUpdate.Opened` when its window loads, otherwise the previous version restores itself. Finish signing before uploading.

For a signed release, close the app and run `./Sign-Release.ps1 -Thumbprint <certificate-thumbprint> -TimestampServer <timestamp-service-url>` after publishing. The script uses an existing code signing certificate with its private key in the Windows personal store, signs a temporary copy, verifies the signer and timestamp, then replaces the release. For RFC 3161 timestamps, supply `-SignToolPath` with the full path to the Windows SDK signtool.exe. Builds remain unsigned until signing and verification succeed.

**--test** runs offline with synthetic fixtures. **--capture** also runs a read-only scan of public sources, local inventory and WinGet scopes first. Both exercise parser edge cases, filtering, launcher isolation, refreshes and confirmation cancellation. The batch tests start a non-elevated simulator to check helper communication, queue continuation, retry and restart handling. Neither mode installs updates or requests elevation. Diagnostic images use sample data, and ui.local.txt contains test results and scan totals. Keep local captures and diagnostic files private.

## Preparing a release

1. Keep the three-part version in `ComputerUpdater.csproj` and the version resource in `bootstrap/app.rc` in sync. Commit the release, create the matching Git tag `vMAJOR.MINOR.PATCH`, then publish from a clean checkout of that tag. The managed assembly then records the commit in its informational version. Never attach a build made before the commit.
2. Run the checks above against the final Windows x64 executable. Test real installers, administrator approval and first launch separately on a disposable Windows system before relying on those flows.
3. After any signing step, generate the checksum using `Get-FileHash .\dist\CerealPCUpdater.exe -Algorithm SHA256`. Attach the executable and its checksum to the matching GitHub release.
4. Publish as a stable release. The in-app checker reads the latest stable tag from `CerealCommitter/Cereal-PC-Updater` and offers to download and install that release. Check the public download and compare its checksum with the local file.
