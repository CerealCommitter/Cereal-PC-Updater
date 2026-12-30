# Run with PowerShell 7 on a developer PC. The fixture cannot launch an installer.
param([switch]$DownloadTest, [string]$Exe = '.\dist\CerealPCUpdater.exe')
$ErrorActionPreference = 'Stop'
$exePath = (Resolve-Path -LiteralPath $Exe).Path
Push-Location (Join-Path $PSScriptRoot '..\..')
try {
    $sdk = (Get-ChildItem "$env:ProgramFiles\dotnet\packs\Microsoft.NETCore.App.Host.win-x64\11.0.*\runtimes\win-x64\native\apphost.exe" |
        Sort-Object { [version]$_.Directory.Parent.Parent.Parent.Name } | Select-Object -Last 1).FullName
    if (-not $sdk) { throw 'Install the x64 .NET 11 SDK to build startup tests.' }
    & .\bootstrap\build.cmd .\obj\startup-tests $sdk test
    if ($LASTEXITCODE) { throw 'Native test build failed.' }
    $fixture = '.\obj\startup-tests\StartupTests.exe'
    $bytes = [IO.File]::ReadAllBytes($exePath)
    $index = [Convert]::ToHexString($bytes).IndexOf('8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE')
    if ($index -lt 16) { throw 'Missing .NET single-file marker.' }
    $offset = [BitConverter]::ToInt64($bytes, $index / 2 - 8)
    if ($offset -le 0 -or $offset -ge $bytes.Length) { throw 'Invalid .NET bundle offset.' }
    foreach ($mode in '--missing-test','--core-only-test') {
        & $fixture $mode $exePath $offset 2> .\obj\startup-tests\host-errors.txt
        if ($LASTEXITCODE) { throw "Failed runtime detection $mode" }
        if ($mode -eq '--core-only-test' -and !(Select-String -LiteralPath .\obj\startup-tests\host-errors.txt -Pattern 'Microsoft.WindowsDesktop.App' -Quiet)) {
            throw 'Core-only fixture did not reach the Desktop Runtime check.'
        }
    }
    $options = if ($DownloadTest) { '--download-test' }
    & $fixture $options
    if ($LASTEXITCODE) { throw 'Startup dialog or verification tests failed.' }
} finally {
    Pop-Location
}
