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
$token = [Guid]::NewGuid().ToString('N')
$f = [IO.File]::Open($disk,[IO.FileMode]::CreateNew,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try {
    $total = [long]$SizeMiB * 1MB
    $zeros = New-Object byte[] (4MB)
    $written = [long]0
    Write-Host "Initializing $SizeMiB MiB raw disk on the host..."
    while ($written -lt $total) {
        $count = [int][Math]::Min([long]$zeros.Length, ($total - $written))
        $f.Write($zeros, 0, $count)
        $written += $count
        if (($written % 64MB) -eq 0 -or $written -eq $total) {
            Write-Progress -Activity 'Initializing disposable raw disk' -Status "$($written / 1MB) / $SizeMiB MiB" -PercentComplete ([int](100 * $written / $total))
        }
    }
    $f.Position = 128 * 512
    $bytes = [Text.Encoding]::ASCII.GetBytes("COSMOS-INSTALL-V1:$token")
    $f.Write($bytes,0,$bytes.Length)
    $f.Flush($true)
} finally {
    $f.Dispose()
    Write-Progress -Activity 'Initializing disposable raw disk' -Completed
}
[IO.File]::WriteAllText($tokenPath,$token,[Text.UTF8Encoding]::new($false))
Write-Host "PASS: Created disposable virtual disk: $disk" -ForegroundColor Green
Write-Host "Token: $token"
Write-Host "Run the QEMU installer launcher, then type install at the shell. Authorization is automatic."
Write-Host "Replace sata0 with the actual $SizeMiB MiB test disk name shown by diskinfo."
