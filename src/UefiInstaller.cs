// SPDX-License-Identifier: BSD-3-Clause
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using Cosmos.Kernel.HAL.Devices.Storage;
using Cosmos.Kernel.System.FileSystem;
using Cosmos.Kernel.System.FileSystem.Fat;
using Cosmos.Kernel.System.FileSystem.Iso9660;
using Cosmos.Kernel.System.Storage;

namespace DevKernel.Installer;

/// <summary>Installs the running DevKernel ISO onto a prepared virtual disk. x64 UEFI only.</summary>
public static class UefiInstaller
{
    /// <summary>Temporary read-only mount point for the installation ISO.</summary>
    private const string SourceMount = "/installcd";
    /// <summary>Temporary mount point for the installation destination.</summary>
    private const string TargetMount = "/installtarget";
    /// <summary>Expected DevKernel ELF path within the mounted installation ISO.</summary>
    private const string KernelSource = SourceMount + "/boot/DevKernel.elf";
    /// <summary>Destination path of the installed ELF on the EFI System Partition.</summary>
    private const string KernelDestination = TargetMount + "/boot/kernel.elf";
    /// <summary>UEFI removable-media fallback path for the x64 Limine executable.</summary>
    private const string EfiDestination = TargetMount + "/EFI/BOOT/BOOTX64.EFI";
    /// <summary>Limine configuration that loads the installed kernel from the boot partition.</summary>
    private const string Configuration = "timeout: 0\n/Cosmos DevKernel (installed)\n    protocol: limine\n    path: boot():/boot/kernel.elf\n";
    /// <summary>Serializes installer invocations; does not reserve the device against unrelated storage operations.</summary>
    private static readonly object Gate = new();

    /// <summary>Installs DevKernel and Limine from the boot ISO onto a prepared SATA test disk, then verifies the deployed files.</summary>
    /// <param name="deviceName">Exact Cosmos block-device name of the disposable destination.</param>
    /// <param name="token">Authorization token matching the prepared test disk.</param>
    /// <param name="progress">Callback invoked synchronously with progress and verification messages.</param>
    /// <exception cref="IOException">Device selection, payload validation, partitioning, formatting, mounting, copying or verification fails.</exception>
    /// <remarks>Only x64 UEFI and the prepared 512–2048 MiB test disk are supported. Installation is destructive and failures may leave a partially written image. Other storage operations must remain idle.</remarks>
    public static void Install(string deviceName, Guid token, Action<string> progress)
    {
        Install(deviceName, token, 0, new InstallerSettings("us", "cosmos"), progress);
    }

    /// <summary>Installs the kernel, bootloader, optional data volume and verified settings.</summary>
    /// <param name="deviceName">Explicitly selected destination name.</param>
    /// <param name="token">Independent authorization token.</param>
    /// <param name="systemMiB">Boot/system partition size in MiB, or zero for whole-disk mode.</param>
    /// <param name="settings">Validated installed keyboard, computer name and regional preferences.</param>
    /// <param name="progress">Synchronous completed-stage reporter.</param>
    /// <exception cref="IOException">Preflight, storage, source or readback validation fails.</exception>
    public static void Install(string deviceName, Guid token, int systemMiB, InstallerSettings settings, Action<string> progress)
    {
        lock (Gate)
        {
            var (target, cd) = ResolveTarget(deviceName, token);
            var plan = new InstallerPlan(target.BlockCount, systemMiB);
            InstallerGpt.ValidatePlan(target, plan);
            byte[] installedSettings = settings.Encode();
            progress("10%: Target geometry, token and empty metadata validated.");

            // Use the partition overload so mount tracking is tied to the source device.
            VfsManager.RegisterFileSystem("installeriso", new Iso9660FileSystemType());
            var cdPartitions = StorageManager.GetPartitions(cd);
            if (cdPartitions.Count != 1 ||
                !VfsManager.TryMount("installeriso", cdPartitions[0], MountFlags.ReadOnly, SourceMount, out _))
            {
                throw new IOException("Could not mount the installation ISO.");
            }
            bool mounted = false;
            try
            {
                string efi = FindEfi();
                long kernelLength = ValidateElf(KernelSource);
                long efiLength = ValidatePe(efi);
                if (kernelLength > 350L * 1024 * 1024 || efiLength > 16L * 1024 * 1024)
                {
                    throw new IOException("Installation payload is too large for prototype.");
                }
                progress("25%: Source ELF and EFI executable validated.");
                bool stillPresent = false;
                foreach (IBlockDevice device in StorageManager.Devices)
                {
                    if (ReferenceEquals(device, target))
                    {
                        stillPresent = true;
                    }
                }
                if (!stillPresent || StorageManager.GetPartitions(target).Count != 0)
                {
                    throw new IOException("Target changed during preflight.");
                }
                foreach (VfsMount mount in VfsManager.Mounts)
                {
                    if (mount.Partition == null || ReferenceEquals(mount.Partition.Host, target))
                    {
                        throw new IOException("A target-backed or unknown mount appeared during preflight.");
                    }
                }

                InstallerGpt.Write(target, token, plan, progress);
                progress("40%: Primary and backup GPT written and read back.");
                StorageManager.RescanPartitions(target);
                var parts = StorageManager.GetPartitions(target);
                if (parts.Count != (plan.HasData ? 2 : 1) || parts[0].StartSector != InstallerGpt.FirstPartitionLba ||
                    parts[0].BlockCount != plan.EspBlocks ||
                    (plan.HasData && (parts[1].StartSector != plan.DataFirst || parts[1].BlockCount != plan.DataBlocks)))
                {
                    throw new IOException("Partition rescan did not match installed GPT.");
                }
                if (plan.HasData)
                {
                    Partition data = parts[1];
                    if (!VfsManager.TryFormat("fat", data, new FatFormatOptions
                    {
                        Type = FatType.Fat32, SectorsPerCluster = 8, VolumeLabel = "COSMOSDATA "
                    }))
                    {
                        throw new IOException("Data FAT32 formatting failed.");
                    }
                    target.Flush();
                    if (!VfsManager.TryMount("fat", data, MountFlags.ReadOnly, TargetMount, out _))
                    {
                        throw new IOException("Cannot verify the formatted data partition.");
                    }
                    mounted = true;
                    if (!VfsManager.TryUnmount(TargetMount))
                    {
                        throw new IOException("Data partition unmount failed.");
                    }
                    mounted = false;
                    progress("50%: FAT32 data partition formatted and remounted.");
                }
                Partition esp = parts[0];
                if (!VfsManager.TryFormat("fat", esp, new FatFormatOptions
                {
                    Type = FatType.Fat32, SectorsPerCluster = 8, VolumeLabel = "COSMOS     "
                }))
                {
                    throw new IOException("FAT32 formatting failed.");
                }
                if (!VfsManager.TryMount("fat", esp, MountFlags.None, TargetMount, out _))
                {
                    throw new IOException("Cannot mount destination FAT32 ESP.");
                }
                mounted = true;
                progress("55%: FAT32 ESP formatted and mounted.");
                var config = Encoding.ASCII.GetBytes(Configuration);
                Directory.CreateDirectory(TargetMount + "/EFI");
                Directory.CreateDirectory(TargetMount + "/EFI/BOOT");
                Directory.CreateDirectory(TargetMount + "/boot");
                Copy(KernelSource, KernelDestination);
                progress("70%: Kernel copied.");
                File.WriteAllBytes(TargetMount + "/limine.conf", config);
                File.WriteAllBytes(TargetMount + "/" + InstallerSettings.FileName, installedSettings);
                // Bootloader is written last, only after kernel and configuration.
                Copy(efi, EfiDestination);
                progress("80%: Bootloader and configuration copied.");
                if (!VfsManager.TryUnmount(TargetMount))
                {
                    throw new IOException("Target unmount failed.");
                }
                mounted = false;
                target.Flush();
                if (!VfsManager.TryMount("fat", esp, MountFlags.ReadOnly, TargetMount, out _))
                {
                    throw new IOException("Cannot remount target for verification.");
                }
                mounted = true;
                progress("85%: Destination flushed and remounted read-only.");
                VerifyFile(KernelSource, KernelDestination);
                VerifyFile(efi, EfiDestination);
                if (!File.ReadAllBytes(TargetMount + "/limine.conf").AsSpan().SequenceEqual(config))
                {
                    throw new IOException("Configuration readback mismatch.");
                }
                if (!File.ReadAllBytes(TargetMount + "/" + InstallerSettings.FileName).AsSpan().SequenceEqual(installedSettings))
                {
                    throw new IOException("Installed settings readback mismatch.");
                }
                if (!VfsManager.TryUnmount(TargetMount))
                {
                    throw new IOException("Verification unmount failed.");
                }
                mounted = false;
                target.Flush();
                InstallerGpt.RecordCompletion(target, token);
                progress("100%: Installation verified.");
                progress("INSTALL PASS: flushed, remounted and verified all boot files. Shut down and boot without ISO.");
            }
            finally
            {
                try
                {
                    if (mounted)
                    {
                        VfsManager.TryUnmount(TargetMount);
                    }
                }
                finally
                {
                    VfsManager.TryUnmount(SourceMount);
                }
            }
        }
    }

    /// <summary>Checks the selected target without partitioning, formatting or mounting it.</summary>
    /// <param name="deviceName">Exact name of the candidate SATA test disk.</param>
    /// <param name="token">Authorization token from the prepared image.</param>
    /// <returns>Capacity of the validated target in bytes.</returns>
    /// <exception cref="IOException">A target, source device, mount or metadata check fails.</exception>
    /// <remarks>Does not verify ISO file contents or reserve the disk; installation repeats all checks.</remarks>
    public static ulong CheckTarget(string deviceName, Guid token)
    {
        lock (Gate)
        {
            var (target, _) = ResolveTarget(deviceName, token);
            return target.BlockCount * target.BlockSize;
        }
    }

    /// <summary>Resolves uniquely named devices and validates target geometry, mounts and authorization.</summary>
    /// <param name="deviceName">Exact target device name.</param>
    /// <param name="token">Prepared disk authorization token.</param>
    /// <returns>The validated target and separate source CD block devices.</returns>
    /// <exception cref="IOException">Device selection, mount or target validation fails.</exception>
    private static (IBlockDevice Target, IBlockDevice Source) ResolveTarget(string deviceName, Guid token)
    {
        IBlockDevice? target = null;
        IBlockDevice? cd = null;
        foreach (IBlockDevice device in StorageManager.Devices)
        {
            if (device.Name == deviceName)
            {
                if (target != null)
                {
                    throw new IOException("Ambiguous target.");
                }
                target = device;
            }
            if (device.Name.StartsWith("cdrom", StringComparison.Ordinal))
            {
                if (cd != null)
                {
                    throw new IOException("Attach exactly one installation CD.");
                }
                cd = device;
            }
        }
        if (target == null || cd == null || ReferenceEquals(cd, target))
        {
            throw new IOException("An installation CD and a separately named target are required.");
        }
        if (!target.Name.StartsWith("sata", StringComparison.Ordinal))
        {
            throw new IOException("Prototype accepts a marked QEMU SATA disk only.");
        }
        if (StorageManager.GetPartitions(target).Count != 0)
        {
            throw new IOException("Target already has partitions.");
        }
        foreach (VfsMount mount in VfsManager.Mounts)
        {
            if (mount.Partition == null || ReferenceEquals(mount.Partition.Host, target))
            {
                throw new IOException("Unknown or target-backed mount exists. Unmount before installation.");
            }
        }
        if (VfsManager.TryGetMount(SourceMount, out _) || VfsManager.TryGetMount(TargetMount, out _))
        {
            throw new IOException("Installer mount point is busy.");
        }
        InstallerGpt.ValidateTarget(target, token);
        return (target, cd);
    }

    /// <summary>Searches supported locations on the mounted ISO for the x64 EFI bootloader.</summary>
    /// <returns>Absolute VFS path of the first existing EFI executable candidate.</returns>
    /// <exception cref="IOException">No supported EFI executable path exists on the installation ISO.</exception>
    private static string FindEfi()
    {
        foreach (string candidate in new[] { "/EFI/BOOT/BOOTX64.EFI", "/EFI/BOOT/bootx64.efi", "/efi/boot/bootx64.efi", "/installer/BOOTX64.EFI" })
        {
            if (File.Exists(SourceMount + candidate))
            {
                return SourceMount + candidate;
            }
        }
        throw new IOException("BOOTX64.EFI absent from ISO. See README: supply the matching Limine EFI binary in isoFiles/installer.");
    }

    /// <summary>Checks that a source file begins with the expected little-endian x64 ELF header.</summary>
    /// <param name="path">Absolute VFS path of the kernel executable.</param>
    /// <returns>Length of the source file, in bytes.</returns>
    /// <exception cref="IOException">The header is invalid, truncated, or the file cannot be read.</exception>
    /// <remarks>This is a basic architecture check, not a full ELF loader or authenticity verification.</remarks>
    private static long ValidateElf(string path)
    {
        using FileStream f = File.OpenRead(path);
        byte[] h = new byte[64];
        f.ReadExactly(h);
        if (h[0] != 0x7F || h[1] != 'E' || h[2] != 'L' || h[3] != 'F' ||
            h[4] != 2 || h[5] != 1 || BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(18)) != 62)
        {
            throw new IOException("Source is not a little-endian x64 ELF.");
        }
        return f.Length;
    }
    /// <summary>Checks the DOS and PE headers for an x64 PE32+ UEFI application.</summary>
    /// <param name="path">Absolute VFS path of the EFI executable.</param>
    /// <returns>Length of the source file, in bytes.</returns>
    /// <exception cref="IOException">The headers are invalid, truncated, or the file cannot be read.</exception>
    /// <remarks>This check does not verify the executable's signature or provenance.</remarks>
    private static long ValidatePe(string path)
    {
        using FileStream f = File.OpenRead(path);
        byte[] h = new byte[64];
        f.ReadExactly(h);
        int pe = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(60));
        if (h[0] != 'M' || h[1] != 'Z' || pe < 64 || pe > f.Length - 94)
        {
            throw new IOException("Invalid EFI PE header.");
        }
        f.Position = pe;
        byte[] p = new byte[94];
        f.ReadExactly(p);
        if (BinaryPrimitives.ReadUInt32LittleEndian(p) != 0x4550 ||
            BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4)) != 0x8664 ||
            BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(24)) != 0x20B ||
            BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(92)) != 10)
        {
            throw new IOException("Source EFI binary is not an x64 UEFI application.");
        }
        return f.Length;
    }
    /// <summary>Copies a source file to a newly created destination using a bounded buffer, then flushes the output stream.</summary>
    /// <param name="source">Absolute VFS path of the existing input file.</param>
    /// <param name="destination">Absolute VFS path of the new file; it must not already exist.</param>
    /// <exception cref="IOException">The file cannot be opened, created, copied or flushed.</exception>
    private static void Copy(string source, string destination)
    {
        using FileStream input = File.OpenRead(source);
        using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write);
        input.CopyTo(output, 64 * 1024);
        output.Flush();
    }
    /// <summary>Checks that the source and installed files have equal lengths and identical bytes.</summary>
    /// <param name="source">Absolute VFS path of the original input file.</param>
    /// <param name="destination">Absolute VFS path of the deployed file to inspect.</param>
    /// <exception cref="IOException">File lengths or content differ, or a file cannot be read completely.</exception>
    private static void VerifyFile(string source, string destination)
    {
        using FileStream input = File.OpenRead(source);
        using FileStream output = File.OpenRead(destination);
        if (input.Length != output.Length)
        {
            throw new IOException("Length mismatch: " + destination);
        }
        byte[] a = new byte[64 * 1024], b = new byte[a.Length];
        long left = input.Length;
        while (left > 0)
        {
            int count = (int)Math.Min(left, a.Length);
            input.ReadExactly(a.AsSpan(0, count));
            output.ReadExactly(b.AsSpan(0, count));
            if (!a.AsSpan(0, count).SequenceEqual(b.AsSpan(0, count)))
            {
                throw new IOException("Content mismatch: " + destination);
            }
            left -= count;
        }
    }
}
