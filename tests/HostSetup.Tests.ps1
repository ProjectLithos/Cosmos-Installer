<#
.SYNOPSIS
Exercises host disk preparation without launching QEMU.
.DESCRIPTION
Uses only freshly created disposable files in a unique temporary directory.
Needs approximately 512 MiB of free storage, plus filesystem overhead.
Tests existing blank preparation, nonblank refusal, existing-size mismatch,
new creation, refusal to overwrite, and exact marker/token correspondence.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$init = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools\Initialize-InstallerDisk.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('cosmos-host-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$count = 0

function Assert-True {
    <#
    .SYNOPSIS
    Records a passed condition or stops on failure.
    .PARAMETER Condition
    Expected true condition.
    .PARAMETER Name
    Assertion description.
    #>
    param([bool]$Condition,[string]$Name)
    if (!$Condition) { throw "FAIL: $Name" }
    $script:count++
    Write-Host "PASS: $Name" -ForegroundColor Green
}

function Assert-Refused {
    <#
    .SYNOPSIS
    Requires an operation to throw a matching error.
    .PARAMETER Action
    Operation to execute.
    .PARAMETER Match
    Expected error message substring.
    .PARAMETER Name
    Assertion description.
    #>
    param([scriptblock]$Action,[string]$Match,[string]$Name)
    $matched = $false
    try { & $Action } catch { $matched = $_.Exception.Message.Contains($Match) }
    Assert-True -Condition $matched -Name $Name
}

function Assert-Marker {
    <#
    .SYNOPSIS
    Verifies image capacity and the precise zero-padded authorization sector.
    .PARAMETER Disk
    Prepared raw file.
    .PARAMETER Directory
    Fresh directory containing its token.
    #>
    param([string]$Disk,[string]$Directory)
    $token = [IO.File]::ReadAllText((Join-Path $Directory 'installer-token.txt'))
    Assert-True -Condition ($token -cmatch '^[0-9a-f]{32}$') -Name 'canonical token'
    $expected = New-Object byte[] 512
    [Text.Encoding]::ASCII.GetBytes("COSMOS-INSTALL-V1:$token").CopyTo($expected,0)
    $f = [IO.File]::OpenRead($Disk)
    try {
        Assert-True -Condition ($f.Length -eq 512MB) -Name 'expected disk size'
        $f.Position = 128 * 512
        $actual = New-Object byte[] 512
        $read = 0
        while ($read -lt 512) {
            $n = $f.Read($actual,$read,512-$read)
            if ($n -le 0) { throw 'Unexpected short marker read.' }
            $read += $n
        }
        Assert-True -Condition ([Convert]::ToBase64String($actual) -ceq [Convert]::ToBase64String($expected)) -Name 'precise authorization sector'
    } finally { $f.Dispose() }
}

try {
    $existing = Join-Path $root 'existing.img'
    $existingRun = Join-Path $root 'existing-run'
    $badRun = Join-Path $root 'bad-run'
    $newRun = Join-Path $root 'new-run'
    $newDisk = Join-Path $root 'new.raw'
    foreach ($folder in @($existingRun,$badRun,$newRun)) { New-Item -ItemType Directory -Path $folder | Out-Null }
    $f = [IO.File]::Open($existing,[IO.FileMode]::CreateNew,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        $f.SetLength(512MB)
        $f.Position = $f.Length-1
        $f.WriteByte(123)
        $f.Flush($true)
    } finally { $f.Dispose() }

    Assert-Refused -Action { & $init -DiskPath $existing -OutputDirectory $badRun -Existing -SizeMiB 513 } -Match 'capacity changed' -Name 'changed capacity refused'
    Assert-Refused -Action { & $init -DiskPath $existing -OutputDirectory $badRun -Existing -SizeMiB 512 } -Match 'nonzero data' -Name 'nonzero data at end refused'
    Assert-True -Condition (!(Test-Path -LiteralPath (Join-Path $badRun 'installer-token.txt'))) -Name 'refusal creates no token'
    $f = [IO.File]::Open($existing,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        $f.Position = $f.Length-1
        Assert-True -Condition ($f.ReadByte() -eq 123) -Name 'refusal preserves existing contents'
        $f.Position = $f.Length-1
        $f.WriteByte(0)
        $f.Flush($true)
    } finally { $f.Dispose() }
    & $init -DiskPath $existing -OutputDirectory $existingRun -Existing -SizeMiB 512
    Assert-Marker -Disk $existing -Directory $existingRun
    Assert-Refused -Action { & $init -DiskPath $existing -OutputDirectory $badRun -Existing -SizeMiB 512 } -Match 'nonzero data' -Name 'previously authorized image refused'
    Remove-Item -LiteralPath $existing
    & $init -DiskPath $newDisk -OutputDirectory $newRun -SizeMiB 512
    Assert-Marker -Disk $newDisk -Directory $newRun
    Assert-Refused -Action { & $init -DiskPath $newDisk -OutputDirectory $badRun -SizeMiB 512 } -Match 'already exists' -Name 'new creation never overwrites'
    Assert-True -Condition (!(Test-Path -LiteralPath (Join-Path $badRun 'installer-token.txt'))) -Name 'refused operations never generate a token'
    Write-Host "PASS: $count host setup assertions."
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
