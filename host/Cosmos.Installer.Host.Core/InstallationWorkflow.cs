// SPDX-License-Identifier: BSD-3-Clause
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Cosmos.Installer.Host.Core;

/// <summary>Executes the host installation workflow entirely in managed C#.</summary>
public static class InstallationWorkflow
{
    /// <summary>Validates selected ISO, target, QEMU, firmware and fresh run path before preparation.</summary>
    /// <param name="request">User-confirmed host inputs.</param>
    public static void Validate(InstallerRequest request)
    {
        var iso = RawDisk.RegularFile(request.IsoPath);
        if (!iso.Extension.Equals(".iso", StringComparison.OrdinalIgnoreCase) || iso.Length == 0)
            throw new IOException("Select a nonempty installer-enabled CosmosOS ISO.");
        string disk = RawDisk.ImagePath(request.DiskPath);
        var qemu = RawDisk.RegularFile(request.QemuPath);
        var code = RawDisk.RegularFile(request.FirmwareCode);
        var vars = RawDisk.RegularFile(request.FirmwareVariables);
        if (code.Length == 0 || vars.Length == 0 || qemu.Length == 0) throw new IOException("A QEMU or firmware file is empty.");
        if (new[] { iso.FullName, qemu.FullName, code.FullName, vars.FullName }.Any(p => p.Equals(disk, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The destination must not be an input file.");
        if (request.SizeMiB is < RawDisk.MinimumMiB or > RawDisk.MaximumMiB) throw new IOException("Unsupported disk size.");
        if (request.UseExistingDisk)
        {
            if (RawDisk.ReadSizeMiB(disk) != request.SizeMiB) throw new IOException("Disk size changed after selection.");
        }
        else if (File.Exists(disk) || Directory.Exists(disk)) throw new IOException("The new disk path already exists.");
        string run = RawDisk.LocalPath(request.RunDirectory);
        if (Directory.Exists(run) || File.Exists(run)) throw new IOException("Choose a new run directory.");
    }

    /// <summary>Prepares the image, launches installation QEMU, verifies completion and launches disk-only QEMU.</summary>
    /// <param name="request">Confirmed host inputs.</param>
    /// <param name="progress">Host progress receiver, optionally marshaled to the UI thread.</param>
    /// <returns>A task completing when the second QEMU session exits.</returns>
    public static async Task RunAsync(InstallerRequest request, IProgress<HostProgress>? progress = null)
    {
        Validate(request);
        Directory.CreateDirectory(request.RunDirectory);
        PreparedDisk disk = RawDisk.Prepare(request.DiskPath, request.UseExistingDisk, request.SizeMiB, request.RunDirectory, progress);
        progress?.Report(new(55, "QEMU 1 of 2: type install at the CosmosOS shell. Close QEMU after INSTALL PASS.", true));
        await LaunchAsync(request, disk, install: true).ConfigureAwait(false);
        progress?.Report(new(75, "Checking the guest completion receipt and mirrored GPT."));
        string layout = BootVerifier.VerifyCompletion(disk);
        progress?.Report(new(85, $"Verified {layout} partition layout. QEMU 2 of 2: booting the installed disk without ISO.", true));
        await LaunchAsync(request, disk, install: false).ConfigureAwait(false);
        progress?.Report(new(100, "Both QEMU sessions ended. Confirm the second session reached the installed shell."));
    }

    /// <summary>Builds QEMU arguments from the proven x64 UEFI/SATA configuration, without invoking a shell.</summary>
    /// <param name="request">Selected ISO and firmware settings.</param>
    /// <param name="disk">Prepared target.</param>
    /// <param name="variablesPath">Run-specific mutable firmware copy.</param>
    /// <param name="logPath">Serial log file.</param>
    /// <param name="authorizationPath">Separate authorization image for install; null for disk-only boot.</param>
    /// <returns>Individually quoted process argument values.</returns>
    public static IReadOnlyList<string> BuildArguments(InstallerRequest request, PreparedDisk disk,
        string variablesPath, string logPath, string? authorizationPath)
    {
        var args = new List<string> {
            "-machine", "q35", "-cpu", "max", "-m", "1024", "-smp", "2",
            "-drive", $"if=pflash,format=raw,readonly=on,file={RawDisk.LocalPath(request.FirmwareCode)}",
            "-drive", $"if=pflash,format=raw,file={RawDisk.LocalPath(variablesPath)}",
            "-drive", $"if=none,id=target,format=raw,file={RawDisk.LocalPath(disk.Path)}",
            "-device", "ide-hd,drive=target,bus=ide.1,bootindex=2",
            "-serial", $"file:{RawDisk.LocalPath(logPath)}", "-no-reboot", "-nic", "none"
        };
        if (authorizationPath != null)
        {
            args.AddRange(new[] {
                "-drive", $"if=none,id=installcd,format=raw,media=cdrom,readonly=on,file={RawDisk.LocalPath(request.IsoPath)}",
                "-device", "ide-cd,drive=installcd,bus=ide.0,bootindex=1",
                "-drive", $"if=none,id=authorization,format=raw,snapshot=on,file={RawDisk.LocalPath(authorizationPath)}",
                "-device", "ide-hd,drive=authorization,bus=ide.2"
            });
        }
        return args;
    }

    /// <summary>Starts a QEMU session and asynchronously waits for its exit.</summary>
    /// <param name="request">Selected host configuration.</param>
    /// <param name="disk">Host-prepared target.</param>
    /// <param name="install">True to attach the ISO and authorization disk.</param>
    /// <returns>Task completing after a successful QEMU process exit.</returns>
    private static async Task LaunchAsync(InstallerRequest request, PreparedDisk disk, bool install)
    {
        BootVerifier.VerifyAuthorization(disk);
        if (!install) BootVerifier.VerifyCompletion(disk);
        string mode = install ? "install" : "boot";
        string vars = Path.Combine(request.RunDirectory, $"ovmf-{mode}-vars.fd");
        string log = Path.Combine(request.RunDirectory, $"{mode}-serial.log");
        File.Copy(RawDisk.RegularFile(request.FirmwareVariables).FullName, vars, overwrite: false);
        string? auth = null;
        bool created = false;
        try
        {
            if (install)
            {
                auth = Path.Combine(request.RunDirectory, "authorization-" + Guid.NewGuid().ToString("N") + ".raw");
                using var stream = new FileStream(auth, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                stream.SetLength(RawDisk.MiB);
                long sectors = (long)disk.SizeMiB * RawDisk.MiB / 512;
                stream.Write(Encoding.ASCII.GetBytes($"COSMOS-AUTH-V1:{disk.Token:N}:{sectors.ToString(CultureInfo.InvariantCulture)}"));
                stream.Flush(flushToDisk: true);
            }
            var config = new ProcessStartInfo(RawDisk.RegularFile(request.QemuPath).FullName) { UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in BuildArguments(request, disk, vars, log, auth)) config.ArgumentList.Add(arg);
            using Process process = Process.Start(config) ?? throw new IOException("Could not start QEMU.");
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException($"QEMU exited with code {process.ExitCode}.");
        }
        finally
        {
            if (created && auth != null) File.Delete(auth);
        }
    }
}
