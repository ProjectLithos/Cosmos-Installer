<#
.SYNOPSIS
Updates, tests, builds and runs the CosmosOS installer through two QEMU boots.
.DESCRIPTION
Extracts the 0.6.0 ZIP into the existing installer directory, integrates it
into the dedicated Gen3 worktree, runs the regression tests, and publishes
DevKernel into a fresh output directory. Creates a fresh marked virtual disk.
The first QEMU boots the installation ISO into the normal shell; the user
types install and completes setup. After QEMU exits, the script checks the
token-bound completion receipt and basic disk signatures before launching a
second QEMU with fresh firmware variables, the same disk and NO ISO or
authorization media. A failed build, test, or incomplete install stops the
sequence. Physical disks are never attached.
.PARAMETER ZipPath
Path to the release ZIP. Defaults to the script's directory or Documents\Downloads.
.PARAMETER InstallerRoot
Existing installer extraction directory; defaults to the user's standard path.
.PARAMETER CosmosRoot
Dedicated Gen3 worktree; defaults to InstallerDevKernel.
.PARAMETER SizeMiB
Size of the fresh disposable disk in whole MiB, 512 through 2048.
.PARAMETER ExpectedLayout
Optional layout assertion: Any, Single or Split. A mismatch stops disk-only boot.
.PARAMETER Qemu
Full path to qemu-system-x86_64.exe.
.PARAMETER OvmfCode
Full path to x64 non-Secure-Boot EDK2 code firmware.
.PARAMETER OvmfVars
Full path to the compatible EDK2 variables template.
.PARAMETER Python
Optional full path or command name for Python 3, to run the independent
GPT/FAT32 inspector after receipt verification. No Python is required by default.
.EXAMPLE
.\Run-CosmosOS-Installer.ps1
#>
[CmdletBinding()]
param(
    [string]$ZipPath,
    [string]$InstallerRoot = 'C:\OSDev\Gen3PRs\CosmosOS-Installer',
    [string]$CosmosRoot = 'C:\OSDev\Gen3PRs\InstallerDevKernel',
    [ValidateRange(512,2048)][int]$SizeMiB = 1024,
    [ValidateSet('Any','Single','Split')][string]$ExpectedLayout = 'Any',
    [string]$Qemu = 'C:\Program Files\qemu\qemu-system-x86_64.exe',
    [string]$OvmfCode = 'C:\Program Files\qemu\share\edk2-x86_64-code.fd',
    [string]$OvmfVars = 'C:\Program Files\qemu\share\edk2-i386-vars.fd',
    [string]$Python
)

$ErrorActionPreference = 'Stop'
if ($ExpectedLayout -eq 'Split' -and $SizeMiB -lt 770) { throw 'Split layout requires at least 770 MiB.' }
$release = '0-6-0'
$archiveName = "CosmosOS-Installer-$release.zip"

function Show-Step {
    <#
    .SYNOPSIS
    Reports the current pipeline stage without implying the stage has passed.
    .PARAMETER Number
    Stage number from one through eight.
    .PARAMETER Message
    Human-readable description of the current stage.
    #>
    param([int]$Number,[string]$Message)
    Write-Host ""
    Write-Host "[$Number/8] $Message" -ForegroundColor Cyan
    Write-Progress -Activity 'CosmosOS installer test pipeline' -Status $Message -PercentComplete ([int](100 * ($Number - 1) / 8))
}

function Invoke-DotNet {
    <#
    .SYNOPSIS
    Runs a .NET command synchronously and throws on a nonzero native exit code.
    .PARAMETER CommandArguments
    Individual command-line arguments, preserving paths containing spaces.
    #>
    param([string[]]$CommandArguments)
    & $dotnetExe @CommandArguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet failed (exit code $LASTEXITCODE): $($CommandArguments[0])"
    }
}

function Assert-ReleaseArchive {
    <#
    .SYNOPSIS
    Checks the exact release marker and allowed archive paths before extraction.
    .PARAMETER Path
    Release ZIP to inspect without changing the destination.
    #>
    param([string]$Path)
    if (-not ('System.IO.Compression.ZipFile' -as [type])) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
    }
    $allowed = @(
        '.gitignore','LICENSE','README.md','release-version.txt','Run-CosmosOS-Installer.ps1',
        'src/InstallerGpt.cs','src/InstallerPlan.cs','src/InstallerWizard.cs','src/UefiInstaller.cs',
        'integration/InstallerCommands.cs','tests/Installer.Tests.csproj','tests/Program.cs',
        'tests/test_verify_gpt.py','tools/Apply-DevKernel.ps1','tools/New-TestDisk.ps1',
        'tools/Run-Qemu.ps1','tools/verify_gpt.py',
        'tools/Initialize-InstallerDisk.ps1','tools/Assert-CompletedDisk.ps1',
        'tests/HostSetup.Tests.ps1',
        'host/Cosmos.Installer.Host/Cosmos.Installer.Host.csproj',
        'host/Cosmos.Installer.Host/MainForm.Designer.cs',
        'host/Cosmos.Installer.Host/MainForm.cs',
        'host/Cosmos.Installer.Host/MainForm.resx',
        'host/Cosmos.Installer.Host/Program.cs',
        'host/Cosmos.Installer.Host.Core/BootVerifier.cs',
        'host/Cosmos.Installer.Host.Core/Cosmos.Installer.Host.Core.csproj',
        'host/Cosmos.Installer.Host.Core/InstallationWorkflow.cs',
        'host/Cosmos.Installer.Host.Core/InstallerRequest.cs',
        'host/Cosmos.Installer.Host.Core/RawDisk.cs',
        'host/Cosmos.Installer.Host.Tests/Cosmos.Installer.Host.Tests.csproj',
        'host/Cosmos.Installer.Host.Tests/Program.cs',
        'host/CosmosOS-Installer.sln'
    )
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $seen = @{}
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName -cnotin $allowed -or $seen.ContainsKey($entry.FullName)) {
                throw "Unexpected or duplicate archive entry: $($entry.FullName)"
            }
            $seen[$entry.FullName] = $true
        }
        if ($seen.Count -ne $allowed.Count) { throw 'Incomplete installer release archive.' }
        $versionEntry = $archive.GetEntry('release-version.txt')
        $reader = [IO.StreamReader]::new($versionEntry.Open())
        try {
            if ($reader.ReadToEnd().Trim() -cne '0.6.0') {
                throw 'This runner requires the 0.6.0 release archive.'
            }
        } finally { $reader.Dispose() }
    } finally { $archive.Dispose() }
}

# Resolve dependencies before modifying files or launching a VM.
if (!$ZipPath) {
    $besideScript = Join-Path $PSScriptRoot $archiveName
    $downloads = Join-Path (Join-Path $env:USERPROFILE 'Documents\Downloads') $archiveName
    $standardDownloads = Join-Path (Join-Path $env:USERPROFILE 'Downloads') $archiveName
    if (Test-Path -LiteralPath $besideScript -PathType Leaf) { $ZipPath = $besideScript }
    elseif (Test-Path -LiteralPath $downloads -PathType Leaf) { $ZipPath = $downloads }
    else { $ZipPath = $standardDownloads }
}
$ZipPath = (Resolve-Path -LiteralPath $ZipPath).Path
$CosmosRoot = (Resolve-Path -LiteralPath $CosmosRoot).Path
$Qemu = (Resolve-Path -LiteralPath $Qemu).Path
$OvmfCode = (Resolve-Path -LiteralPath $OvmfCode).Path
$OvmfVars = (Resolve-Path -LiteralPath $OvmfVars).Path
$dotnetExe = (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
if ($Python) { $Python = (Get-Command $Python -CommandType Application -ErrorAction Stop).Source }
if (!(Test-Path -LiteralPath (Join-Path $CosmosRoot 'examples\DevKernel\DevKernel.csproj') -PathType Leaf)) {
    throw 'CosmosRoot must be the dedicated InstallerDevKernel Gen3 worktree.'
}
$InstallerRoot = [IO.Path]::GetFullPath($InstallerRoot)
if ($InstallerRoot.TrimEnd([char[]]@([char]92,[char]47)) -eq $CosmosRoot.TrimEnd([char[]]@([char]92,[char]47))) {
    throw 'InstallerRoot and CosmosRoot must be separate directories.'
}
$oldVersionPrefix = $env:VersionPrefix
$runDirectory = $null
try {
    Show-Step 1 'Extract the release into the existing installer directory'
    Assert-ReleaseArchive -Path $ZipPath
    Expand-Archive -LiteralPath $ZipPath -DestinationPath $InstallerRoot -Force
    $releaseMarker = Join-Path $InstallerRoot 'release-version.txt'
    if (!(Test-Path -LiteralPath $releaseMarker -PathType Leaf) -or
        [IO.File]::ReadAllText($releaseMarker).Trim() -cne '0.6.0') {
        throw 'This runner requires the 0.6.0 release archive.'
    }

    Show-Step 2 'Integrate installer into the dedicated DevKernel worktree'
    & (Join-Path $InstallerRoot 'tools\Apply-DevKernel.ps1') -CosmosRoot $CosmosRoot

    Show-Step 3 'Run installer regression tests'
    Push-Location -LiteralPath $InstallerRoot
    try {
        Invoke-DotNet -CommandArguments @('run','--project',(Join-Path $InstallerRoot 'tests\Installer.Tests.csproj'),"-p:CosmosRoot=$CosmosRoot")
    } finally { Pop-Location }

    Show-Step 4 'Publish x64 DevKernel to a fresh output directory'
    $runName = 'run-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
    $runBase = Join-Path $InstallerRoot 'test-output'
    New-Item -ItemType Directory -Force -Path $runBase | Out-Null
    $runDirectory = Join-Path $runBase $runName
    if (Test-Path -LiteralPath $runDirectory) { throw 'Run directory already exists.' }
    New-Item -ItemType Directory -Path $runDirectory | Out-Null
    $publishDirectory = Join-Path $runDirectory 'publish'
    $globalPath = Join-Path $CosmosRoot 'global.json'
    if (Test-Path -LiteralPath $globalPath -PathType Leaf) {
        $global = Get-Content -LiteralPath $globalPath -Raw | ConvertFrom-Json
        $sdkVersion = $global.'msbuild-sdks'.'Cosmos.Sdk'
        if ($sdkVersion -is [string] -and $sdkVersion.Length -gt 0) { $env:VersionPrefix = $sdkVersion }
    }
    Push-Location -LiteralPath $CosmosRoot
    try {
        Invoke-DotNet -CommandArguments @('publish','.\examples\DevKernel\DevKernel.csproj','-c','Debug','-r','linux-x64','-p:DefineConstants=ARCH_X64','-p:CosmosArch=x64','-o',$publishDirectory)
    } finally { Pop-Location }
    $iso = Join-Path $publishDirectory 'DevKernel.iso'
    if (!(Test-Path -LiteralPath $iso -PathType Leaf)) { throw "Publish did not produce the expected ISO: $iso" }

    Show-Step 5 "Create a new $SizeMiB MiB disposable test disk"
    & (Join-Path $InstallerRoot 'tools\New-TestDisk.ps1') -SizeMiB $SizeMiB -OutputDirectory $runDirectory

    Show-Step 6 'QEMU 1 of 2 - boot the installation ISO'
    Write-Host 'At the CosmosOS shell, type install. Complete the wizard and wait for INSTALL PASS; then close QEMU.' -ForegroundColor Yellow
    if ($ExpectedLayout -ne 'Any') { Write-Host "Select the $ExpectedLayout partition layout in the wizard." -ForegroundColor Yellow }
    & (Join-Path $InstallerRoot 'tools\Run-Qemu.ps1') -Mode Install -OvmfCode $OvmfCode -OvmfVars $OvmfVars -Iso $iso -Qemu $Qemu -OutputDirectory $runDirectory

    Show-Step 7 'Verify the completed installation before attempting disk-only boot'
    & (Join-Path $InstallerRoot 'tools\Assert-CompletedDisk.ps1') -OutputDirectory $runDirectory -SizeMiB $SizeMiB -ExpectedLayout $ExpectedLayout
    if ($Python) {
        & $Python (Join-Path $InstallerRoot 'tools\verify_gpt.py') (Join-Path $runDirectory 'installer-test.raw') --require-settings --require-completion --require-regional-settings --expected-layout ($ExpectedLayout.ToLowerInvariant()) | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Independent disk inspection failed. Boot skipped.' }
    }

    Show-Step 8 'QEMU 2 of 2 - boot the same hard disk without the ISO'
    Write-Host 'No installation media is attached. Verify that CosmosOS reaches its shell; then close QEMU.' -ForegroundColor Yellow
    & (Join-Path $InstallerRoot 'tools\Run-Qemu.ps1') -Mode Boot -OvmfCode $OvmfCode -OvmfVars $OvmfVars -Qemu $Qemu -OutputDirectory $runDirectory
    Write-Host 'Both QEMU sessions finished. Confirm that the second session successfully reached the installed shell.' -ForegroundColor Green
} finally {
    Write-Progress -Activity 'CosmosOS installer test pipeline' -Completed
    if ($null -eq $oldVersionPrefix) { Remove-Item Env:VersionPrefix -ErrorAction SilentlyContinue }
    else { $env:VersionPrefix = $oldVersionPrefix }
    if ($runDirectory) { Write-Host "Test artifacts and serial logs: $runDirectory" }
}
