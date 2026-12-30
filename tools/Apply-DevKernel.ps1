<#
.SYNOPSIS
Integrates or updates the installer prototype in a dedicated Gen3 checkout.
.DESCRIPTION
Copies the installer source files and adds the installer registration to
DevKernel, and hooks the installer startup before the extra consoles open. Existing files are replaced only when their SHA256 hash matches
a known pristine earlier release or the incoming version. Unexpected edits are refused.
.PARAMETER CosmosRoot
Path to the Gen3 worktree containing examples/DevKernel.
.EXAMPLE
.\tools\Apply-DevKernel.ps1 -CosmosRoot C:\OSDev\Gen3PRs\InstallerDevKernel
#>
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$CosmosRoot)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $CosmosRoot).Path
$dev = Join-Path $root 'examples/DevKernel'
$registry = Join-Path $dev 'Commands/CommandRegistry.cs'
if (!(Test-Path -LiteralPath (Join-Path $dev 'DevKernel.csproj')) -or !(Test-Path -LiteralPath $registry)) {
    throw 'Expected a Gen3 checkout with examples/DevKernel.'
}
$source = Split-Path -Parent $PSScriptRoot
$files = @{
    'Installer/InstallerGpt.cs' = 'src/InstallerGpt.cs'
    'Installer/UefiInstaller.cs' = 'src/UefiInstaller.cs'
    'Commands/InstallerCommands.cs' = 'integration/InstallerCommands.cs'
    'Installer/InstallerPlan.cs' = 'src/InstallerPlan.cs'
    'Installer/InstallerWizard.cs' = 'src/InstallerWizard.cs'
}
# Known pristine 0.1.0 through 0.3.2 integration files may be replaced by this update.
$previousHashes = @{
    'Installer/InstallerWizard.cs' = @('7e322332bf37b3d77aef166dc3f5cb1127ce195be79979effb3cf5c59b5c72d5', '0c5ff7cb98cb528603a262f3aaf3676ff93334a1a2c2a01a98c14d8d049beffe', 'eca5e8ac3d6187b70ba7ad3f822bc4d8ee37f2293bc832fd8c8af1d2d9d035b6')
    'Installer/InstallerPlan.cs' = @('5a10928d41ba3cdf017405df425fc5b95fdec99c0787fe8d9d8156caae9b8e21', '5a10928d41ba3cdf017405df425fc5b95fdec99c0787fe8d9d8156caae9b8e21', '5a10928d41ba3cdf017405df425fc5b95fdec99c0787fe8d9d8156caae9b8e21')
    'Installer/InstallerGpt.cs' = @('e40cac8636308c331e9bcddaefcc5c8606451de253c0c3198082c6a3470dbc1b', '2bf6cffea9d817fcab79a76282185b422b556914143f5dda01e03ed9af3ae50b', '7ddb2930735277b9c0d8b0b5b861a1eb734b2e80b26727ec7e39e5d86078eedf', 'bd87dc6d73ceedbfe7a7866e57423da36c7eec0d3917fe06f76970bf6bb9b9b1', '2e7c269fc9162861b5abec44979fcf420b96f1f34f3559fa0504d302574a0d9c', '3489e6968a5edde822b068d9a1a2395e4e00b1212a1cda49c72c13b813ee3824', '42e57b3516650f871cff0479b6564088defa9a8b8dc98f58913ab8f04f5fb34c')
    'Installer/UefiInstaller.cs' = @('64513d7f722dca607681fcd4222854f6097d2bc5b8fc9cd0e19604e86e3cc3f4', '092cd6f2840328da9b671bb6f8718f1b765ce724f474efa40d552a0a62159039', 'd04827ca1702d71ab2ba1162653c045e4712f26925871f6b96e3700397ca3d92', '2ba83e5ef5614ad2b573260360f24399ed8d4d414c9e5b6478b7e8cbef1a9070', '29ce9eef6f191040f39c8a00dcbfdd4816d0fc1b1ddcc38f78d4efd23f208060', 'd0c290d4bdf9c56fbc5a760d33257862d994782e57311c07174957294e8b04ab', '7418089536089f48610382550a1056cac70b4ccad2629ea337d363aa13d4868a')
    'Commands/InstallerCommands.cs' = @('ab9e7db9beec1b2425035cd3b2b611d66855882898375eb4eaa58f65a23f5675', '0e0a58702bc6583e0ee696c06e745f592e7b5b54ed97c120a162d59c8a6fa7fd', '55d95eda397b014e2cb4b8defd3096f1678d39d250615d4b7be555bc7e8a3c61', '21332d8a8c0c2362283280ffd85a70006285feb4f1b330c75611094d774b0d65', '73323e0f6fbecb6a090356439987353ea1326850d9ba1ddc8205916800f13d04', '23d09d6cfc38d5a22adf792fb259fb5762ac447619a436d5eed47f344a9746a3', 'a24687c639e173d42231f1632289e81e74d1383d789ba8925e998b3403bb6621')
}
$kernel = Join-Path $dev 'Kernel.cs'
$kernelText = [IO.File]::ReadAllText($kernel)
$startupAnchor = '        OpenVirtualConsoles();'
$startup = '        InstallerCommands.Startup(_shell);'
if (!$kernelText.Contains($startup) -and ([regex]::Matches($kernelText,[regex]::Escape($startupAnchor))).Count -ne 1) {
    throw 'Kernel startup changed upstream. No files copied; inspect manually.'
}
$old = [IO.File]::ReadAllText($registry)
$anchor = '        DiskCommands.Register(shell);'
$registration = '        InstallerCommands.Register(shell);'
if (!$old.Contains($registration) -and ([regex]::Matches($old,[regex]::Escape($anchor))).Count -ne 1) {
    throw 'Command registry changed upstream. No files copied; inspect manually.'
}
foreach ($dest in $files.Keys) {
    $target = Join-Path $dev $dest
    $from = Join-Path $source $files[$dest]
    if (Test-Path -LiteralPath $target) {
        $actualHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        $newHash = (Get-FileHash -LiteralPath $from -Algorithm SHA256).Hash
        if ($actualHash -ne $newHash -and $actualHash -notin $previousHashes[$dest]) {
            throw "Refusing to overwrite modified file: $target"
        }
    }
}
foreach ($dest in $files.Keys) {
    $target = Join-Path $dev $dest
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
    Copy-Item -LiteralPath (Join-Path $source $files[$dest]) -Destination $target
}
if (!$old.Contains($registration)) {
    $nl = if ($old.Contains("`r`n")) { "`r`n" } else { "`n" }
    [IO.File]::WriteAllText($registry, $old.Replace($anchor, $anchor + $nl + $registration), [Text.UTF8Encoding]::new($false))
}
if (!$kernelText.Contains($startup)) {
    $nl = if ($kernelText.Contains("`r`n")) { "`r`n" } else { "`n" }
    [IO.File]::WriteAllText($kernel, $kernelText.Replace($startupAnchor, $startup + $nl + $startupAnchor), [Text.UTF8Encoding]::new($false))
}
Write-Host "PASS: Installer integrated into $dev" -ForegroundColor Green
Write-Host 'Build DevKernel using your usual Gen3 build procedure.'
