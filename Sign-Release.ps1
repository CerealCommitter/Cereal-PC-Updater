[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Fa-f0-9]{40}$')][string]$Thumbprint,
    [Parameter(Mandatory)][ValidatePattern('^https?://')][string]$TimestampServer,
    [string]$SignToolPath
)
$ErrorActionPreference = 'Stop'
$target = Join-Path $PSScriptRoot 'dist\CerealPCUpdater.exe'
$cert = Get-ChildItem -Path Cert:\CurrentUser\My,Cert:\LocalMachine\My -CodeSigningCert |
    Where-Object { $_.Thumbprint -eq $Thumbprint -and $_.HasPrivateKey -and
        $_.NotBefore -le (Get-Date) -and $_.NotAfter -gt (Get-Date) } |
    Select-Object -First 1
if (-not $cert) { throw 'No valid matching code signing certificate with a private key.' }
if (-not (Test-Path -LiteralPath $target -PathType Leaf)) { throw 'Publish the release to dist first.' }
$copy = Join-Path $PSScriptRoot ("dist\Signing-" + [guid]::NewGuid().ToString('N') + ".exe")
try {
    Copy-Item -LiteralPath $target -Destination $copy
    if ($SignToolPath) {
        $store = @()
        if ($cert.PSParentPath -like '*LocalMachine\My') { $store += '/sm' }
        & $SignToolPath sign @store /sha1 $Thumbprint /fd SHA256 /tr $TimestampServer /td SHA256 $copy
        if ($LASTEXITCODE -ne 0) { throw "SignTool failed with code $LASTEXITCODE." }
    } else {
        $signed = Set-AuthenticodeSignature -FilePath $copy -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $TimestampServer
        if ($signed.Status -ne 'Valid') { throw $signed.StatusMessage }
    }
    $check = Get-AuthenticodeSignature -LiteralPath $copy
    if ($check.Status -ne 'Valid' -or
        $check.SignerCertificate.Thumbprint -ne $Thumbprint -or -not $check.TimeStamperCertificate) {
        throw "Signature or timestamp verification failed. $($check.StatusMessage)"
    }
    [System.IO.File]::Replace($copy, $target, [System.Management.Automation.Language.NullString]::Value)
    Get-AuthenticodeSignature -LiteralPath $target
} finally {
    if (Test-Path -LiteralPath $copy) { Remove-Item -LiteralPath $copy }
}
