<#
.SYNOPSIS
Prepares a new or completely blank raw QEMU image for the CosmosOS installer.
.DESCRIPTION
Existing images are scanned in full under exclusive access before any bytes
are changed. Nonzero contents are refused, including old installer markers.
A successful preparation explicitly writes zeros over the complete image,
writes a new authorization marker and flushes it to disk. No partitioning
or filesystem formatting is performed on the host. Only ordinary .raw or
.img files are supported; physical drives and linked files are refused.
.PARAMETER DiskPath
Path to the existing or proposed raw image file (not a device path).
.PARAMETER OutputDirectory
Existing private run directory for the newly generated token.
.PARAMETER Existing
Validate and initialize a pre-existing blank raw image rather than create one.
.PARAMETER SizeMiB
Requested capacity for a new image; if explicitly supplied with Existing,
requires that the existing image still has the selected capacity.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$DiskPath,
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [switch]$Existing,
    [ValidateRange(512,2048)][int]$SizeMiB = 1024
)
$ErrorActionPreference = 'Stop'
$outputItem = Get-Item -LiteralPath $OutputDirectory
if ($outputItem -isnot [IO.DirectoryInfo] -or ($outputItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'OutputDirectory must be a regular directory.'
}
$folder = $outputItem.FullName
$tokenPath = Join-Path $folder 'installer-token.txt'
if (Test-Path -LiteralPath $tokenPath) { throw 'Authorization token already exists; use a fresh run directory.' }
$disk = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DiskPath)
if ([IO.Path]::GetExtension($disk) -notin @('.raw','.img') -or $disk.Contains(',') -or
    $disk.StartsWith('\\.\') -or $disk.StartsWith('\\?\')) {
    throw 'Only ordinary .raw or .img paths without commas are supported.'
}
if ($Existing) {
    $item = Get-Item -LiteralPath $disk
    if ($item -isnot [IO.FileInfo] -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Existing disk must be a regular file, not a device, link or directory.'
    }
    $disk = $item.FullName
    $mode = [IO.FileMode]::Open
} else {
    if (Test-Path -LiteralPath $disk) { throw 'New disk path already exists. No existing file will be overwritten.' }
    if (!(Test-Path -LiteralPath (Split-Path -Parent $disk) -PathType Container)) {
        throw 'The selected disk parent directory does not exist.'
    }
    $mode = [IO.FileMode]::CreateNew
}
$token = [Guid]::NewGuid().ToString('N')
$f = [IO.File]::Open($disk,$mode,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try {
    $total = [long]$SizeMiB * 1MB
    $zeros = New-Object byte[] (4MB)
    if ($Existing) {
        $total = $f.Length
        if ($total -lt 512MB -or $total -gt 2GB -or ($total % 1MB) -ne 0) {
            throw 'Existing image must be 512–2048 MiB, in whole MiB.'
        }
        if ($PSBoundParameters.ContainsKey('SizeMiB') -and $total -ne ([long]$SizeMiB * 1MB)) {
            throw 'Existing disk capacity changed after selection. No disk bytes have been changed.'
        }
        $buffer = New-Object byte[] $zeros.Length
        $zeroFull = [Convert]::ToBase64String($zeros)
        $checked = [long]0
        Write-Host 'Checking every byte of the existing disk before allowing initialization...'
        while ($checked -lt $total) {
            $count = [int][Math]::Min([long]$buffer.Length,($total - $checked))
            $offset = 0
            while ($offset -lt $count) {
                $read = $f.Read($buffer,$offset,$count-$offset)
                if ($read -le 0) { throw 'Unexpected short disk read. No disk bytes have been changed.' }
                $offset += $read
            }
            $expected = if ($count -eq $zeros.Length) { $zeroFull } else { [Convert]::ToBase64String($zeros,0,$count) }
            if ([Convert]::ToBase64String($buffer,0,$count) -cne $expected) {
                throw "Existing image contains nonzero data at or after byte $checked. No disk bytes have been changed."
            }
            $checked += $count
            Write-Progress -Activity 'Checking existing disk' -PercentComplete ([int](100*$checked/$total))
        }
        Write-Progress -Activity 'Checking existing disk' -Completed
    }
    $f.Position = 0
    $written = [long]0
    Write-Host "Initializing $($total / 1MB) MiB raw disk on the host..."
    while ($written -lt $total) {
        $count = [int][Math]::Min([long]$zeros.Length,($total-$written))
        $f.Write($zeros,0,$count)
        $written += $count
        if (($written % 64MB) -eq 0 -or $written -eq $total) {
            Write-Progress -Activity 'Initializing raw disk' -Status "$($written / 1MB) / $($total / 1MB) MiB" -PercentComplete ([int](100*$written/$total))
        }
    }
    $f.Position = 128 * 512
    $bytes = [Text.Encoding]::ASCII.GetBytes("COSMOS-INSTALL-V1:$token")
    $f.Write($bytes,0,$bytes.Length)
    $f.Flush($true)
    # Create the sidecar without ever replacing an existing token.
    $tf = [IO.File]::Open($tokenPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try {
        $tokenBytes = [Text.Encoding]::ASCII.GetBytes($token)
        $tf.Write($tokenBytes,0,$tokenBytes.Length)
        $tf.Flush($true)
    } finally { $tf.Dispose() }
} finally {
    $f.Dispose()
    Write-Progress -Activity 'Checking existing disk' -Completed
    Write-Progress -Activity 'Initializing raw disk' -Completed
}
Write-Host "PASS: Prepared virtual disk: $disk" -ForegroundColor Green
