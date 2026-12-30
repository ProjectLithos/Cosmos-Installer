# CosmosOS Installer 0.6.0 — Windows Forms host and interactive Gen3 installer

Design and development: Dave Gordon.

## Install an existing CosmosOS build using the native Windows Forms app

Release 0.6.0 replaces the interactive PowerShell host setup from 0.5.0
with a **native Windows Forms C# application**. It prepares disks and
launches QEMU directly using managed C# file and process APIs; it does
not invoke PowerShell or any other setup script. The tested 0.4.0 guest
installer engine is unchanged.

### Requirements

- Windows x64 and QEMU with compatible x64 non-Secure-Boot EDK2/OVMF firmware.
- An existing installer-enabled CosmosOS x64 UEFI ISO. For example, use
  the DevKernel.iso previously produced by the development runner.
  An arbitrary ISO without the CosmosOS install command is not supported.
- A blank or new local raw .raw or .img virtual disk (512–2048 MiB).
  Physical devices, nonblank images, QCOW2, VHD/VHDX and linked disk
  files/directories are refused.
- To build the app from source: Visual Studio with the .NET desktop
  development workload and .NET 10 SDK. The self-contained published
  executable does not require a .NET SDK or runtime on the end user's PC.

### Open in Visual Studio

Extract the ZIP into the usual folder:
`C:\OSDev\Gen3PRs\CosmosOS-Installer`.

1. Open `host/CosmosOS-Installer.sln` in Visual Studio.
2. Set **Cosmos.Installer.Host** as the startup project.
3. Open MainForm.cs in the Windows Forms Designer (View Designer).
4. Build and run with F5. No setup PowerShell script is used.

The form and designer are separate partial C# files. The source is also
structured as a reusable host core with independent tests.

### Publish an executable

From the extracted installer directory, use Visual Studio Publish or run
this command once in a developer terminal (not required to launch a
published installer):

```powershell
dotnet publish .\host\Cosmos.Installer.Host\Cosmos.Installer.Host.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\host-publish
```

Double-click `host-publish/CosmosOS.Installer.exe` to start the GUI.
The published executable is not contained in this source archive;
the Windows SDK and publish operation must run on a supported machine.

### Installation workflow

1. Browse to the actual CosmosOS installer-enabled ISO.
2. Choose **Use an existing blank image** or **Create a new image**.
   Browse for the existing raw image (capacity detected automatically),
   or select a new filename and size in MiB.
3. Check the QEMU executable and UEFI code/variables paths; defaults
   match the tested Windows QEMU installation and can be edited.
4. Click **Start installation**, review the exact source and destination,
   and confirm. The default confirmation button is No.
5. The app scans the full existing image under exclusive file access
   before any writes; nonzero data, including previous markers, is refused.
   New files are opened with CreateNew. The target is then explicitly
   zero-filled, flushed and marked with a fresh authorization token.
   No Windows disk partitioning or filesystem formatting is performed.
6. QEMU starts with the selected ISO, the selected raw disk and the separate
   authorization image. Type `install` manually in the guest, follow its
   wizard, then close QEMU after INSTALL PASS.
7. The app checks the exact authorization/completion markers, protective
   MBR, both GPT header/entry-array CRCs, mirrored arrays and partition
   bounds before launching the second QEMU session from the same disk,
   without ISO or authorization media.
8. Close QEMU after verifying the installed CosmosOS shell.

Host progress is measured during blank checking and initialization;
the bar indicates waiting while QEMU runs, not guest installation
percentage. The app remains responsive, prevents accidental closing
while working, and preserves partial or cancelled disks and logs.
The **Open logs** button opens the unique run directory under
`%LOCALAPPDATA%\CosmosOS\Installer\Runs`. Never modify or attach the
selected disk concurrently in another application. A valid receipt/GPT
is a boot gate, not proof that firmware actually booted or a full
filesystem audit.

### Host regression tests

Run the package-free C# test project independently of Windows Forms:

```powershell
dotnet run --project .\host\Cosmos.Installer.Host.Tests\Cosmos.Installer.Host.Tests.csproj
```

The tests create only temporary disposable images (about 770 MiB peak),
exercise both disk preparation paths, reject nonblank/previously marked
images and overwrite attempts, check CRC/receipt verification for single and split layouts and verify
the two QEMU argument lists. They do not launch QEMU.

## What is implemented

An interactive x64 UEFI installer built into the existing DevKernel ISO.
DevKernel always starts its normal shell. Type `install` to open the wizard when the installation CD and separate host-generated authorization image are present. The installed settings still load automatically on independent boot.

1. Welcome: install or exit to shell.
2. Keyboard selection: US, UK, German, French, Spanish, Turkish, US Dvorak.
   The actual existing Gen3 `layout` command applies the choice immediately.
3. Disk selection: show storage candidates and capacity; only the uniquely
   authorized blank, unmounted, marked SATA image is eligible.
4. Partition selection: use the entire disk for one boot/system FAT32 ESP, or
   set a boot/system size in MiB and use the remainder for a separate FAT32
   data partition. Both partitions in split mode must be at least 384 MiB.
   The wizard also offers a calculated near-even default split.
5. Preferred language/region and time zone: saved for later Gen3 support.
6. Computer name: 1–24 ASCII letters, digits and internal hyphens.
7. Review: display the target, exact plan (whole MiB, remaining KiB/bytes and exact sectors),
   keyboard, regional preferences and computer name. Type `INSTALL sata0` (use actual selected name)
   to confirm; any other input cancels without installer disk writes.
8. Installation: GPT, FAT32, kernel, Limine, configuration and settings;
   flush, remount read-only and verify every installed boot/settings file.
9. Completion: close QEMU, boot without ISO or authorization image.

The settings file is written as `cosmos.cfg` on the ESP. On independent
disk boot, the startup hook loads it from DevKernel's normal `/mnt` FAT
automount, reapplies the selected keyboard and sets the primary shell prompt.
The V2 settings record preserves language and time zone preferences, displayed
on boot, but does not change OS language or clock rules. V1 remains readable
with default en-US/UTC preferences.
This is not yet a network-hostname implementation. The optional data
partition is formatted and mounted read-only for verification during setup;
automatic mounting of that partition on installed boot is deferred.

English is the only installer language at this stage. System-wide localisation,
actual time zone conversion, arbitrary manual partition editing, existing-partition reuse, dual boot,
other filesystems, accounts, packaging as a standalone library, ARM64,
BIOS, physical hardware and storage-wide exclusive device reservation are
not implemented. Saved regional preferences are explicitly informational, not applied OS settings.

## Safety and authorization

Use **only a disposable QEMU VM**. This prototype is not intended for physical
storage. It needs a 512–2048 MiB whole-MiB SATA image (512-byte sectors)
prepared by the Windows Forms app (or New-TestDisk.ps1 for development).
The target's original marker at LBA 128 must
match a separate authorization record created from the host-side token file.

The Windows Forms host and Run-Qemu.ps1 both supply a temporary 1 MiB raw authorization
image on a separate SATA port in install mode, using QEMU snapshot mode
to protect the host authorization file from guest writes. This is not a
security boundary against a malicious guest; it is an independent
development safeguard against accidental disk selection. The wizard never
retrieves its authorization token from the target disk. It checks the
record, device geometry, token, lack of discovered partitions and mounts,
and blank GPT and prospective partition boot sectors. Ambiguity is refused.
It repeats verification before writing. The user does not type a token.

Boot mode attaches neither installation CD nor authorization image. The
authorization image is removed after QEMU exits. Old test images are never
overwritten by New-TestDisk.ps1. If an installation fails after disk writes,
preserve the image and logs and use a new directory to retry. Do not resize
an installed image. No general disk sanitization or physical-disk detection
is claimed. The lock serializes installer invocations, not unrelated
kernel storage access. Do not use other shells, disk commands, hotplug or
network services during installation.

## Development build-and-test workflow (separate from normal host setup)

Extract the release ZIP into the usual installer directory. This optional
script is for developers building and testing the guest OS, not normal
installation from the WinForms app. In PowerShell:

```powershell
cd C:\OSDev\Gen3PRs\CosmosOS-Installer
.\Run-CosmosOS-Installer.ps1
```

The script uses the existing C:\OSDev\Gen3PRs\CosmosOS-Installer directory
and dedicated InstallerDevKernel checkout by default. It locates the release
ZIP beside itself or in Documents\Downloads / Downloads. It validates the
release contents, extracts, integrates, tests, publishes into a fresh run
directory, and creates a fresh 1 GiB disk. No prior test disks are overwritten.

The first QEMU reaches the normal shell. Type `install`, complete the wizard
and close QEMU only after INSTALL PASS. The installer records a zero-padded,
token-bound completion receipt at LBA 129, in the reserved test-image gap
outside the partitions, only after payload verification and target unmount.
After QEMU exits the host verifies that receipt, original marker, disk size,
protective MBR and both GPT signatures/IDs. It refuses to launch the second VM
if the installation was cancelled or incomplete. The second QEMU has no ISO
or authorization media and uses fresh firmware variables. Close it after
checking the installed shell. All artifacts and serial logs remain in the
version-independent test-output/run-... folder.

Optional parameters include -ZipPath, -InstallerRoot, -CosmosRoot,
-SizeMiB (512–2048), -ExpectedLayout (Any, Single, Split), -Qemu, -OvmfCode, -OvmfVars and -Python.
When -Python is specified, the independent GPT/FAT32 validator also runs
before disk-only boot, requiring the V2 regional record. No Python installation is required for the receipt
gate. The host runner does not claim that a normal QEMU exit proves the
OS reached its shell: verify the second boot visually.

## Manual update of existing workspace (Windows PowerShell)

Always extract into the same folder, preserving earlier test images.

```powershell
Expand-Archive "$env:USERPROFILE\Documents\Downloads\CosmosOS-Installer-0-6-0.zip" -DestinationPath C:\OSDev\Gen3PRs\CosmosOS-Installer -Force
cd C:\OSDev\Gen3PRs\CosmosOS-Installer
.\tools\Apply-DevKernel.ps1 -CosmosRoot C:\OSDev\Gen3PRs\InstallerDevKernel
dotnet run --project .\tests\Installer.Tests.csproj -p:CosmosRoot=C:\OSDev\Gen3PRs\InstallerDevKernel
```

The integration script checks the original source hashes for 0.1.0 through
0.3.2, copies the source files, retains development commands and adds
the startup hook before virtual consoles open. Unexpected modified installer
files or changed startup/command-registry anchors are refused before copying.
No NuGet rebuild is required if the existing Gen3 packages remain valid.

```powershell
cd C:\OSDev\Gen3PRs\InstallerDevKernel
dotnet publish .\examples\DevKernel\DevKernel.csproj -c Debug -r linux-x64 -p:DefineConstants=ARCH_X64 -p:CosmosArch=x64 -o .\output-x64
```

If the Cosmos SDK requires an explicit package version, preserve the already
working environment from 0.2.0. The test project's assembly/file versions
are explicit, to avoid date-based version-number errors.

## First interactive VM test

```powershell
cd C:\OSDev\Gen3PRs\CosmosOS-Installer
$out = Join-Path (Get-Location) "test-output-0-6-0"
.\tools\New-TestDisk.ps1 -SizeMiB 1024 -OutputDirectory $out
$code = 'C:\Program Files\qemu\share\edk2-x86_64-code.fd'
$vars = 'C:\Program Files\qemu\share\edk2-i386-vars.fd'
$qemu = 'C:\Program Files\qemu\qemu-system-x86_64.exe'
$iso = 'C:\OSDev\Gen3PRs\InstallerDevKernel\output-x64\DevKernel.iso'
.\tools\Run-Qemu.ps1 -Mode Install -OvmfCode $code -OvmfVars $vars -Iso $iso -Qemu $qemu -OutputDirectory $out
```

Type `install` in the shell, select install, choose UK (or your preferred layout), select the eligible
1 GiB target, choose either the whole-disk layout or split layout with
512 MiB boot/system, choose language and time zone preferences, enter a name such as `cosmos-pc`, review, and type
`INSTALL sata0` (or the exact selected disk name). No token typing.

For cancellation testing, choose 0 at a menu or press Enter at the final
review; no partitioning or formatting occurs. An already selected keyboard
layout remains active in the running console, even after cancellation.
To repeat a boot of the same unmodified test image, close QEMU and preserve
the old firmware variables/logs under different names.

After INSTALL PASS close QEMU and optionally run the read-only inspector:

```powershell
python .\tools\verify_gpt.py (Join-Path $out "installer-test.raw") --require-settings --require-completion
.\tools\Run-Qemu.ps1 -Mode Boot -OvmfCode $code -OvmfVars $vars -Qemu $qemu -OutputDirectory $out
```

The expected independent boot reaches the chosen shell prompt, reports
installed settings loaded, and `layout` reports the selected layout.
`diskinfo` should report only the installed disk, with GPT. For split mode,
the partition-listing shell command should show both partitions. Preserve
install-serial.log and boot-serial.log. The old `install <disk> <token>` and
`installcheck <disk> <token>` remain available for regression debugging.

## Source layout

- src/InstallerPlan.cs: validated layout, settings and authorization parsing.
- src/InstallerGpt.cs: verified protective MBR and mirrored GPT writer.
- src/UefiInstaller.cs: source validation, FAT32 formatting, copy/readback.
- src/InstallerWizard.cs: interactive selection, confirmation and orchestration.
- integration/InstallerCommands.cs: shell registration, startup and settings.
- tests/Program.cs: dependency-free C# regression assertions.
- tools/verify_gpt.py: independent, read-only disk image inspection.

All authored C# methods, constructors and public members have XML comments.
Python functions and PowerShell scripts have documentation as well.

## Verification scope

0.1.2 was verified on Dave's Windows x64 QEMU environment, including
self-installation and independent disk boot. 0.2.0 added variable sizes,
read-only preflight and progress; its Python validator tests passed.
The unchanged 0.4.0 guest engine has 124 expected C# test assertions covering the previous suite plus
partition plans, mirrored entries, no-write refusals, confirmation,
settings, independent authorization completion receipt, split boundaries and V2 regional preferences. Eighteen Python synthetic-image tests
pass, including split FAT32 layout, settings, missing settings and corrupt
data boot sector and missing/corrupt completion receipts. These tests exercise the host inspector, not the C#
installer. Dave reported 0.3.2 and 0.4.0 working on Windows/QEMU.
On 30 December 2026, Dave also reported the native 0.6.0 Windows Forms
host application working on his Windows environment. The exact individual
installation choices and C# test output were not supplied with that report.
The delivery environment has no .NET SDK, PowerShell or QEMU.
The current Gen3 shell, keyboard, storage and boot APIs were inspected from
the upstream gen3 branch, but the user's exact local revision is not mounted.

The BSD-3-Clause license is provisional, chosen to match the Gen3 ecosystem.

### SATA timeout diagnostics (0.3.2)

The host now writes zeros across the entire new raw image and flushes it
before launching QEMU, rather than merely extending its length.
This avoids deferring host-file initialization to guest writes.
It is a mitigation, not a confirmed diagnosis of the SATA timeout.
GPT progress and failures now include the requested block operation,
device, starting LBA and sector count (where applicable) in the terminal
and kernel diagnostic log. The driver's timeout is unchanged. Failed
writes and flushes are not retried; use a fresh test image for another
attempt and retain the failed image and serial log.

### Test both partition layouts (0.4.0)

Run the same runner twice (four QEMU sessions total), in separate fresh run directories:

```powershell
.\Run-CosmosOS-Installer.ps1 -ExpectedLayout Single
.\Run-CosmosOS-Installer.ps1 -ExpectedLayout Split
```

Select layout 1 for the first run and layout 2 for the second. In split
mode accept the suggested system size or enter a custom size, for example
512 MiB. The host gate checks the expected partition type and mirrored
first entry sectors before independent boot. Add `-Python python` if Python 3
is available to verify both GPT copies and CRCs, boot files, V2 settings,
and the data FAT32 geometry. Select UK keyboard, English (UK), Europe/London,
and a name such as Zeb. Check that the installed boot reports the saved
preferences and restores the shell name and keyboard. The installer remains
manual, and each runner starts QEMU exactly twice on a successful install.

### 0.6.0 implementation and verification notes

- host/CosmosOS-Installer.sln: Visual Studio solution.
- host/Cosmos.Installer.Host: Windows Forms executable, including
  designer-editable MainForm.cs and MainForm.Designer.cs.
- host/Cosmos.Installer.Host.Core: C# disk preparation, authorization,
  process orchestration and GPT completion verification.
- host/Cosmos.Installer.Host.Tests: package-free C# host regressions.
- Run-CosmosOS-Installer.ps1 and the tools/ PowerShell scripts remain
  exclusively for the existing development build-and-test workflow.
  The old interactive Setup-CosmosOS-Installer.ps1 is no longer part
  of this release and is not used by the application.

All authored C# methods and procedures have XML documentation.
The tested guest source and project files remain byte-for-byte unchanged
from 0.4.0. Dave confirmed the 0.6.0 Windows Forms application worked
on 30 December 2026. The Python image inspector's 18 tests passed.
The package-free C# host test suite contains 20 expected assertions; its
individual results have not been reported. This is a user-confirmed
working host application, not a claim of exhaustive QEMU test coverage.
No compiled executable is included in the source release.
