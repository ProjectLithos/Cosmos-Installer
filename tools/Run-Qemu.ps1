<#
.SYNOPSIS
Launches the installation ISO or boots the installed test image with x64 UEFI.
.DESCRIPTION
Requires the marked test image, prepares fresh firmware variables and starts
QEMU. Install mode supplies a separate host authorization image; boot mode omits both the CD and authorization image for independent boot.
.PARAMETER Mode
Install boots the ISO; Boot starts only the target image.
.PARAMETER OvmfCode
Path to a compatible non-Secure-Boot OVMF code image.
.PARAMETER OvmfVars
Path to the matching OVMF variables template, copied before launch.
.PARAMETER Iso
Path to the installer-enabled DevKernel ISO, required in Install mode only.
.PARAMETER Qemu
QEMU executable name or absolute path.
.PARAMETER OutputDirectory
Directory containing the token and receiving logs.
.PARAMETER DiskPath
Optional explicitly selected raw image. Defaults to installer-test.raw in OutputDirectory.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateSet('Install','Boot')][string]$Mode,
    [Parameter(Mandatory=$true)][string]$OvmfCode,
    [Parameter(Mandatory=$true)][string]$OvmfVars,
    [string]$Iso,
    [string]$Qemu = 'qemu-system-x86_64',
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'test-output'),
    [string]$DiskPath
)
$ErrorActionPreference = 'Stop'
$folder = (Resolve-Path -LiteralPath $OutputDirectory).Path
if (!$DiskPath) { $DiskPath = Join-Path $folder 'installer-test.raw' }
$diskItem = Get-Item -LiteralPath $DiskPath
if ($diskItem -isnot [IO.FileInfo] -or ($diskItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $diskItem.Extension -notin @('.raw','.img')) { throw 'Target must be a regular raw image file.' }
$disk = $diskItem.FullName
$tokenFile = Join-Path $folder 'installer-token.txt'
if (!(Test-Path -LiteralPath $disk -PathType Leaf) -or !(Test-Path -LiteralPath $tokenFile -PathType Leaf)) {
    throw 'Run New-TestDisk.ps1 first. A regular marked image and token are required.'
}
$length = (Get-Item -LiteralPath $disk).Length
if ($length -lt 512MB -or $length -gt 2GB -or ($length % 1MB) -ne 0) {
    throw 'Expected a whole-MiB image from 512 MiB through 2048 MiB.'
}
$token = [IO.File]::ReadAllText($tokenFile)
if ($token -notmatch '^[0-9a-f]{32}$') { throw 'Invalid test disk token.' }
$f = [IO.File]::OpenRead($disk)
try {
    $f.Position = 128 * 512
    $marker = New-Object byte[] ("COSMOS-INSTALL-V1:$token".Length)
    if ($f.Read($marker,0,$marker.Length) -ne $marker.Length -or [Text.Encoding]::ASCII.GetString($marker) -ne "COSMOS-INSTALL-V1:$token") {
        throw 'Disk marker does not match the generated token.'
    }
} finally { $f.Dispose() }
$code = (Resolve-Path -LiteralPath $OvmfCode).Path
$varsTemplate = (Resolve-Path -LiteralPath $OvmfVars).Path
$vars = Join-Path $folder ('ovmf-' + $Mode.ToLowerInvariant() + '-vars.fd')
if (Test-Path -LiteralPath $vars) { throw 'Firmware variables already exist. Move them aside to start with fresh firmware.' }
if ($Mode -eq 'Install') {
    if (!$Iso) { throw 'Specify the installer-enabled DevKernel ISO with -Iso.' }
    $isoPath = (Resolve-Path -LiteralPath $Iso).Path
} elseif ($Iso) { throw 'Boot mode deliberately accepts no ISO.' }
foreach ($path in @($disk,$code,$vars,$isoPath)) {
    if ($path -and $path.Contains(',')) { throw 'QEMU image paths cannot contain commas in this script.' }
}
Copy-Item -LiteralPath $varsTemplate -Destination $vars
$log = Join-Path $folder ($Mode.ToLowerInvariant() + '-serial.log')
$argsList = @('-machine','q35','-cpu','max','-m','1024','-smp','2',
    '-drive',"if=pflash,format=raw,readonly=on,file=$code",
    '-drive',"if=pflash,format=raw,file=$vars",
    '-drive',"if=none,id=target,format=raw,file=$disk",
    '-device','ide-hd,drive=target,bus=ide.1,bootindex=2',
    '-serial',"file:$log",'-no-reboot','-nic','none')
$authorizationImage = $null
$authorizationCreated = $false
try {
    if ($Mode -eq 'Install') {
        $authorizationImage = Join-Path $folder ('authorization-' + [Guid]::NewGuid().ToString('N') + '.raw')
        $auth = [IO.File]::Open($authorizationImage,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        $authorizationCreated = $true
        try {
            $auth.SetLength(1MB)
            $blocks = ([long]($length / 512)).ToString([Globalization.CultureInfo]::InvariantCulture)
            $bytes = [Text.Encoding]::ASCII.GetBytes("COSMOS-AUTH-V1:${token}:$blocks")
            $auth.Write($bytes,0,$bytes.Length)
            $auth.Flush($true)
        } finally { $auth.Dispose() }
        $argsList += @('-drive',"if=none,id=installcd,format=raw,media=cdrom,readonly=on,file=$isoPath",
                       '-device','ide-cd,drive=installcd,bus=ide.0,bootindex=1',
                       '-drive',"if=none,id=authorization,format=raw,snapshot=on,file=$authorizationImage",
                       '-device','ide-hd,drive=authorization,bus=ide.2')
        Write-Host "Boot reaches the normal shell. Type install to start the wizard."
    } else { Write-Host 'Booting from virtual disk only; fresh firmware variables, no CD attached.' }
    & $Qemu @argsList | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "QEMU exited with code $LASTEXITCODE" }
} finally {
    if ($authorizationCreated -and $authorizationImage -and (Test-Path -LiteralPath $authorizationImage -PathType Leaf)) {
        Remove-Item -LiteralPath $authorizationImage
    }
}
