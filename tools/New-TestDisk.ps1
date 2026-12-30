<#
.SYNOPSIS
Creates a marked, disposable 512–2048 MiB raw disk image for the installer.
.DESCRIPTION
Fully initializes the raw image with zeros before writing the authorization token.
Avoids deferred host-file initialization during guest writes.
Refuses to overwrite existing images and tokens. Use only with QEMU.
.PARAMETER OutputDirectory
Directory where the new image and token will be stored.
.PARAMETER SizeMiB
Size of the disposable image in whole MiB (512 through 2048).
.EXAMPLE
.\tools\New-TestDisk.ps1
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'test-output'),
    [ValidateRange(512,2048)][int]$SizeMiB = 512
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$folder = (Resolve-Path -LiteralPath $OutputDirectory).Path
$disk = Join-Path $folder 'installer-test.raw'
$tokenPath = Join-Path $folder 'installer-token.txt'
if ((Test-Path -LiteralPath $disk) -or (Test-Path -LiteralPath $tokenPath)) {
    throw 'Test image/token already exists. Use a new output directory; existing data will not be overwritten.'
}
& (Join-Path $PSScriptRoot 'Initialize-InstallerDisk.ps1') -DiskPath $disk -OutputDirectory $folder -SizeMiB $SizeMiB
Write-Host "Run the QEMU installer launcher, then type install at the shell. Authorization is automatic."
