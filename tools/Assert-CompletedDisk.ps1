<#
.SYNOPSIS
Checks the installation receipt and key GPT fields before disk-only boot.
.PARAMETER OutputDirectory
Run directory containing the original token.
.PARAMETER SizeMiB
Expected capacity in whole MiB.
.PARAMETER ExpectedLayout
Optional Single or Split layout assertion; Any accepts either.
.PARAMETER DiskPath
Optional explicitly selected raw image, otherwise the run directory image.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [Parameter(Mandatory=$true)][int]$SizeMiB,
    [ValidateSet('Any','Single','Split')][string]$ExpectedLayout = 'Any',
    [string]$DiskPath
)
$ErrorActionPreference = 'Stop'
function Read-Sector {
    <#
    .SYNOPSIS
    Reads exactly one sector from an already open read-only image.
    .PARAMETER Stream
    File stream opened with read access.
    .PARAMETER Lba
    Logical block address in 512-byte units.
    .OUTPUTS
    A 512-byte array; throws on short reads.
    #>
    param([IO.FileStream]$Stream,[long]$Lba)
    $Stream.Position = $Lba * 512
    $bytes = New-Object byte[] 512
    $offset = 0
    while ($offset -lt 512) {
        $read = $Stream.Read($bytes,$offset,512-$offset)
        if ($read -le 0) { throw "Short disk read at LBA $Lba." }
        $offset += $read
    }
    return ,$bytes
}

function Assert-CompletedImage {
    <#
    .SYNOPSIS
    Rejects a cancelled or incomplete install before disk-only QEMU boot.
    .DESCRIPTION
    Checks the current image size, the original host token, the guest's
    exact zero-padded completion receipt and the protective MBR and both
    GPT signatures. The receipt is written by the guest only after verified
    file readback and a flush. This is a boot gate, not a full GPT/FAT audit
    or proof of actual firmware boot.
    .PARAMETER Directory
    Fresh run directory containing the test image and token file.
    .PARAMETER ExpectedSizeMiB
    Capacity originally requested for the test image.
    .PARAMETER Layout
    Expected test partition layout (Any, Single or Split).
    .PARAMETER DiskPath
    Explicit selected raw image or default in the run directory.
    #>
    param([string]$Directory,[int]$ExpectedSizeMiB,[string]$Layout,[string]$DiskPath)
    if (!$DiskPath) { $DiskPath = Join-Path $Directory 'installer-test.raw' }
    $token = [IO.File]::ReadAllText((Join-Path $Directory 'installer-token.txt'))
    if ($token -notmatch '^[0-9a-f]{32}$') { throw 'Invalid original test token.' }
    $f = [IO.File]::Open($diskPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ($f.Length -ne ([long]$ExpectedSizeMiB * 1MB)) { throw 'Test disk size changed.' }
        $blocks = [long]($f.Length / 512)
        $original = Read-Sector -Stream $f -Lba 128
        $receipt = Read-Sector -Stream $f -Lba 129
        $expectedOriginal = New-Object byte[] 512
        $expectedReceipt = New-Object byte[] 512
        [Text.Encoding]::ASCII.GetBytes("COSMOS-INSTALL-V1:$token").CopyTo($expectedOriginal,0)
        [Text.Encoding]::ASCII.GetBytes("COSMOS-INSTALL-COMPLETE-V1:$token").CopyTo($expectedReceipt,0)
        if ([Convert]::ToBase64String($original) -cne [Convert]::ToBase64String($expectedOriginal)) {
            throw 'Original authorization marker changed.'
        }
        if ([Convert]::ToBase64String($receipt) -cne [Convert]::ToBase64String($expectedReceipt)) {
            throw 'No verified INSTALL PASS receipt. Installation may have been cancelled, interrupted or failed. The disk is preserved; second QEMU boot skipped.'
        }
        $mbr = Read-Sector -Stream $f -Lba 0
        $primary = Read-Sector -Stream $f -Lba 1
        $backup = Read-Sector -Stream $f -Lba ($blocks - 1)
        if ($mbr[450] -ne 0xEE -or $mbr[510] -ne 0x55 -or $mbr[511] -ne 0xAA -or
            [Text.Encoding]::ASCII.GetString($primary,0,8) -cne 'EFI PART' -or
            [Text.Encoding]::ASCII.GetString($backup,0,8) -cne 'EFI PART') {
            throw 'Completion receipt exists but disk signatures are invalid. Boot skipped.'
        }
        $primaryId = [Guid]::new([byte[]]($primary[56..71]))
        $backupId = [Guid]::new([byte[]]($backup[56..71]))
        if ($primaryId.ToString('N') -cne $token -or $backupId -ne $primaryId) {
            throw 'GPT disk identifiers do not agree with the original test token.'
        }
        $entries = Read-Sector -Stream $f -Lba 2
        $backupEntries = Read-Sector -Stream $f -Lba ($blocks - 33)
        if ([Convert]::ToBase64String($entries) -cne [Convert]::ToBase64String($backupEntries)) {
            throw 'Primary and backup first GPT entry sectors disagree.'
        }
        $espType = [Guid]::new([byte[]]($entries[0..15]))
        $dataType = [Guid]::new([byte[]]($entries[128..143]))
        if ($espType -ne [Guid]'c12a7328-f81f-11d2-ba4b-00a0c93ec93b') {
            throw 'Expected EFI system partition is absent.'
        }
        if ($dataType -eq [Guid]::Empty) { $actualLayout = 'Single' }
        elseif ($dataType -eq [Guid]'ebd0a0a2-b9e5-4433-87c0-68b6b72699c7') { $actualLayout = 'Split' }
        else { throw 'Unexpected second partition type.' }
        if ($Layout -ne 'Any' -and $actualLayout -ne $Layout) {
            throw "Expected $Layout layout but installed $actualLayout. Disk preserved; boot skipped."
        }
        Write-Host "PASS: Installed partition layout: $actualLayout" -ForegroundColor Green
    } finally { $f.Dispose() }
    Write-Host 'PASS: Installation receipt and disk signatures verified.' -ForegroundColor Green
}

Assert-CompletedImage -Directory $OutputDirectory -ExpectedSizeMiB $SizeMiB -Layout $ExpectedLayout -DiskPath $DiskPath
