// SPDX-License-Identifier: BSD-3-Clause
namespace Cosmos.Installer.Host.Core;

/// <summary>Selected host-side installation inputs.</summary>
/// <param name="IsoPath">Installer-enabled CosmosOS ISO.</param>
/// <param name="DiskPath">New or existing raw virtual disk path.</param>
/// <param name="UseExistingDisk">Whether to validate an existing blank disk.</param>
/// <param name="SizeMiB">Expected disk size in whole MiB.</param>
/// <param name="QemuPath">QEMU x64 executable.</param>
/// <param name="FirmwareCode">Read-only x64 UEFI code image.</param>
/// <param name="FirmwareVariables">Template for disposable firmware variables.</param>
/// <param name="RunDirectory">Fresh directory for tokens, firmware copies and logs.</param>
public sealed record InstallerRequest(
    string IsoPath, string DiskPath, bool UseExistingDisk, int SizeMiB,
    string QemuPath, string FirmwareCode, string FirmwareVariables, string RunDirectory);

/// <summary>Prepared target and its independently generated authorization token.</summary>
/// <param name="Path">Actual raw disk image path.</param>
/// <param name="SizeMiB">Verified size.</param>
/// <param name="Token">Fresh authorization identifier.</param>
public sealed record PreparedDisk(string Path, int SizeMiB, Guid Token);

/// <summary>Current host workflow stage, not a guest installation percentage.</summary>
/// <param name="Percent">Overall host progress from zero to 100.</param>
/// <param name="Message">Human-readable stage or result.</param>
/// <param name="WaitingForGuest">Whether QEMU is running and the host can wait.</param>
public sealed record HostProgress(int Percent, string Message, bool WaitingForGuest = false);
