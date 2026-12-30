// SPDX-License-Identifier: BSD-3-Clause
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using Cosmos.Kernel.HAL.Devices.Storage;

namespace DevKernel.Installer;

/// <summary>Prototype GPT writer: a FAT32 EFI System Partition and optional data partition on a marked 512 MiB–2 GiB test disk.</summary>
public static class InstallerGpt
{
    /// <summary>Minimum and default capacity of the disposable test disk, in 512-byte logical blocks (512 MiB).</summary>
    public const ulong DiskBlocks = 1048576;
    /// <summary>Logical block holding the host-generated installation authorization marker.</summary>
    public const ulong MarkerLba = 128;
    /// <summary>Reserved test-image sector holding the installation-completed receipt.</summary>
    public const ulong CompletionLba = 129;
    /// <summary>First logical block of the EFI System Partition, aligned to 1 MiB.</summary>
    public const ulong FirstPartitionLba = 2048;
    /// <summary>Maximum supported capacity in 512-byte logical blocks (2 GiB).</summary>
    public const ulong MaximumDiskBlocks = 4194304;
    /// <summary>Capacity alignment, in logical blocks (1 MiB).</summary>
    public const ulong DiskAlignmentBlocks = 2048;

    /// <summary>Checks whether a disk geometry is within the supported prototype range.</summary>
    /// <param name="blockCount">Total logical block count.</param>
    /// <param name="blockSize">Logical block size in bytes.</param>
    /// <returns>True for 512-byte sectors and whole MiB capacities from 512 MiB to 2 GiB.</returns>
    public static bool IsSupportedGeometry(ulong blockCount, ulong blockSize) =>
        blockSize == 512 && blockCount >= DiskBlocks && blockCount <= MaximumDiskBlocks &&
        blockCount % DiskAlignmentBlocks == 0;

    /// <summary>Calculates the last usable disk block, leaving the backup GPT untouched.</summary>
    /// <param name="blockCount">Total count of 512-byte logical blocks.</param>
    /// <returns>Last usable block of the disk.</returns>
    /// <exception cref="IOException">The capacity is outside the supported prototype range.</exception>
    public static ulong GetLastPartitionLba(ulong blockCount)
    {
        if (!IsSupportedGeometry(blockCount, 512))
        {
            throw new IOException("Unsupported target capacity.");
        }
        return blockCount - 34;
    }

    /// <summary>Calculates the number of logical blocks in the sole EFI System Partition.</summary>
    /// <param name="blockCount">Total count of 512-byte logical blocks.</param>
    /// <returns>Inclusive ESP length in logical blocks.</returns>
    /// <exception cref="IOException">The capacity is unsupported.</exception>
    public static ulong GetPartitionBlocks(ulong blockCount) => GetLastPartitionLba(blockCount) - FirstPartitionLba + 1;
    /// <summary>Required sector size, in bytes.</summary>
    private const int SectorSize = 512;
    /// <summary>Number of sectors occupied by each 128-entry GPT partition array.</summary>
    private const int EntrySectors = 32;
    /// <summary>UEFI-defined partition type identifier for an EFI System Partition.</summary>
    private static readonly Guid EspType = new("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");

    /// <summary>GPT Basic Data partition type used for a separate FAT32 data volume.</summary>
    private static readonly Guid DataType = new("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");

    /// <summary>Builds the exact sector-sized authorization marker expected on a prepared test disk.</summary>
    /// <param name="token">Unique installation token generated when preparing the test image.</param>
    /// <returns>A zero-padded 512-byte sector containing the ASCII marker and token.</returns>
    public static byte[] Marker(Guid token)
    {
        byte[] sector = new byte[SectorSize];
        Encoding.ASCII.GetBytes("COSMOS-INSTALL-V1:" + token.ToString("N")).CopyTo(sector, 0);
        return sector;
    }

    /// <summary>Encodes a token-bound completion receipt for the host test runner.</summary>
    /// <param name="token">Original host-generated installation token.</param>
    /// <returns>Exact zero-padded 512-byte completion sector.</returns>
    internal static byte[] CompletionMarker(Guid token)
    {
        byte[] sector = new byte[SectorSize];
        Encoding.ASCII.GetBytes("COSMOS-INSTALL-COMPLETE-V1:" + token.ToString("N")).CopyTo(sector, 0);
        return sector;
    }

    /// <summary>Records successful installation after the engine has verified and unmounted the installed files.</summary>
    /// <param name="disk">Previously authorized and partitioned disposable destination.</param>
    /// <param name="token">Original host authorization token.</param>
    /// <exception cref="IOException">Invalid geometry, unexpected marker or GPT, existing receipt, or write/readback failure.</exception>
    /// <remarks>Only the installation engine calls this after payload verification. This is a test-run receipt, not a general bootability guarantee.</remarks>
    internal static void RecordCompletion(IBlockDevice disk, Guid token)
    {
        if (token == Guid.Empty || !IsSupportedGeometry(disk.BlockCount, disk.BlockSize))
        {
            throw new IOException("Invalid completion target.");
        }
        Verify(disk, MarkerLba, Marker(token));
        byte[] sector = new byte[SectorSize];
        ReadSectors(disk, 1, 1, sector);
        if (Encoding.ASCII.GetString(sector, 0, 8) != "EFI PART" ||
            new Guid(sector.AsSpan(56, 16)) != token)
        {
            throw new IOException("Completion target GPT does not match authorization.");
        }
        ReadSectors(disk, CompletionLba, 1, sector);
        RequireZero(sector);
        byte[] receipt = CompletionMarker(token);
        WriteSectors(disk, CompletionLba, 1, receipt);
        FlushDisk(disk);
        Verify(disk, CompletionLba, receipt);
    }

    /// <summary>Verifies the disk's geometry, authorization marker and reserved metadata before any write.</summary>
    /// <param name="disk">Candidate block device to inspect.</param>
    /// <param name="token">Non-empty token matching the prepared test image.</param>
    /// <exception cref="IOException">The geometry, marker or checked blank metadata is invalid, or disk I/O fails.</exception>
    /// <remarks>This check does not establish that the whole disk is empty or that it is virtual. It performs no writes.</remarks>
    public static void ValidateTarget(IBlockDevice disk, Guid token)
    {
        if (token == Guid.Empty || !IsSupportedGeometry(disk.BlockCount, disk.BlockSize))
        {
            throw new IOException("Expected a marked 512–2048 MiB disk with 512-byte sectors and whole MiB capacity.");
        }
        byte[] marker = new byte[SectorSize];
        ReadSectors(disk, MarkerLba, 1, marker);
        if (!marker.AsSpan().SequenceEqual(Marker(token)))
        {
            throw new IOException("Test disk marker/token mismatch.");
        }
        ReadSectors(disk, CompletionLba, 1, marker);
        RequireZero(marker);
        byte[] reserved = new byte[34 * SectorSize];
        ReadSectors(disk, 0, 34, reserved);
        RequireZero(reserved);
        ReadSectors(disk, disk.BlockCount - 33, 33, reserved.AsSpan(0, 33 * SectorSize));
        RequireZero(reserved.AsSpan(0, 33 * SectorSize));
        // The first partition's boot sector must also be blank.
        ReadSectors(disk, FirstPartitionLba, 1, marker);
        RequireZero(marker);
    }

    /// <summary>Writes a protective MBR and mirrored GPT describing a single EFI System Partition, then verifies the written sectors.</summary>
    /// <param name="disk">Prepared test disk with the required geometry and marker.</param>
    /// <param name="token">Installation authorization token, also used as the GPT disk identifier.</param>
    /// <exception cref="IOException">Validation, block I/O or metadata readback fails.</exception>
    /// <remarks>A failed write may leave incomplete disk metadata. This method does not format the partition.</remarks>
    public static void Write(IBlockDevice disk, Guid token)
    {
        Write(disk, token, new InstallerPlan(disk.BlockCount, 0));
    }

    /// <summary>Writes and checks a prevalidated one- or two-partition GPT.</summary>
    /// <param name="disk">Prepared destination block device.</param>
    /// <param name="token">Independent target authorization token.</param>
    /// <param name="plan">Validated partition plan matching the destination geometry.</param>
    /// <exception cref="IOException">Target, geometry, existing metadata or readback validation fails.</exception>
    /// <param name="report">Optional progress callback identifying each GPT stage before it begins.</param>
    public static void Write(IBlockDevice disk, Guid token, InstallerPlan plan, Action<string>? report = null)
    {
        report?.Invoke("GPT: Revalidating target metadata.");
        ValidateTarget(disk, token);
        ValidatePlan(disk, plan);
        ulong blocks = disk.BlockCount;
        ulong last = GetLastPartitionLba(blocks);
        byte[] entries = new byte[EntrySectors * SectorSize];
        EspType.ToByteArray().CopyTo(entries, 0);
        byte[] partitionId = token.ToByteArray();
        partitionId[15] ^= 1; // distinct GUID, retains UUID version and variant
        partitionId.CopyTo(entries, 16);
        U64(entries, 32, FirstPartitionLba);
        U64(entries, 40, plan.EspLast);
        Encoding.Unicode.GetBytes("Cosmos EFI").CopyTo(entries, 56);
        if (plan.HasData)
        {
            DataType.ToByteArray().CopyTo(entries, 128);
            byte[] dataId = token.ToByteArray();
            dataId[15] ^= 2;
            dataId.CopyTo(entries, 144);
            U64(entries, 160, plan.DataFirst);
            U64(entries, 168, last);
            Encoding.Unicode.GetBytes("Cosmos Data").CopyTo(entries, 184);
        }
        uint entriesCrc = Crc32(entries);
        byte[] primary = Header(1, blocks - 1, 2, last, token, entriesCrc);
        byte[] backup = Header(blocks - 1, 1, blocks - 33, last, token, entriesCrc);
        byte[] mbr = new byte[SectorSize];
        mbr[447] = 0; mbr[448] = 2; mbr[449] = 0;
        mbr[450] = 0xEE; mbr[451] = 0xFF; mbr[452] = 0xFF; mbr[453] = 0xFF;
        U32(mbr, 454, 1);
        U32(mbr, 458, (uint)(blocks - 1));
        mbr[510] = 0x55; mbr[511] = 0xAA;
        // Backup first, then primary; don't advertise the protective MBR until both are written.
        report?.Invoke("GPT: Writing backup entries at LBA " + (blocks - 33) + ".");
        WriteSectors(disk, blocks - 33, EntrySectors, entries);
        report?.Invoke("GPT: Writing backup header at LBA " + (blocks - 1) + ".");
        WriteSectors(disk, blocks - 1, 1, backup);
        report?.Invoke("GPT: Writing primary entries at LBA 2.");
        WriteSectors(disk, 2, EntrySectors, entries);
        report?.Invoke("GPT: Writing primary header at LBA 1.");
        WriteSectors(disk, 1, 1, primary);
        report?.Invoke("GPT: Writing protective MBR at LBA 0.");
        WriteSectors(disk, 0, 1, mbr);
        report?.Invoke("GPT: Flushing cache.");
        FlushDisk(disk);
        report?.Invoke("GPT: Reading back both metadata copies.");
        Verify(disk, 0, mbr);
        Verify(disk, 1, primary);
        Verify(disk, 2, entries);
        Verify(disk, blocks - 33, entries);
        Verify(disk, blocks - 1, backup);
    }

    /// <summary>Rejects changed geometry and any nonblank prospective data boot sector before writing GPT.</summary>
    /// <param name="disk">Destination with validated target metadata.</param>
    /// <param name="plan">Requested partition plan.</param>
    /// <exception cref="IOException">Geometry changed or prospective data boot sector contains existing data.</exception>
    public static void ValidatePlan(IBlockDevice disk, InstallerPlan plan)
    {
        if (disk.BlockCount != plan.DiskBlocks || !IsSupportedGeometry(disk.BlockCount, disk.BlockSize))
        {
            throw new IOException("Partition plan no longer matches target geometry.");
        }
        if (plan.HasData)
        {
            byte[] sector = new byte[SectorSize];
            ReadSectors(disk, plan.DataFirst, 1, sector);
            RequireZero(sector);
        }
    }

    /// <summary>Builds a zero-padded GPT header sector and calculates its header CRC32.</summary>
    /// <param name="current">Logical block address occupied by this header.</param>
    /// <param name="alternate">Logical block address of the other GPT header.</param>
    /// <param name="entriesLba">First logical block of this header's partition entry array.</param>
    /// <param name="last">Last usable logical block before backup GPT metadata.</param>
    /// <param name="diskId">Unique GPT disk identifier.</param>
    /// <param name="entriesCrc">CRC32 of the complete partition entry array.</param>
    /// <returns>The encoded 512-byte GPT header sector.</returns>
    private static byte[] Header(ulong current, ulong alternate, ulong entriesLba, ulong last, Guid diskId, uint entriesCrc)
    {
        byte[] header = new byte[SectorSize];
        Encoding.ASCII.GetBytes("EFI PART").CopyTo(header, 0);
        U32(header, 8, 0x10000);
        U32(header, 12, 92);
        U64(header, 24, current);
        U64(header, 32, alternate);
        U64(header, 40, 34);
        U64(header, 48, last);
        diskId.ToByteArray().CopyTo(header, 56);
        U64(header, 72, entriesLba);
        U32(header, 80, 128);
        U32(header, 84, 128);
        U32(header, 88, entriesCrc);
        U32(header, 16, Crc32(header.AsSpan(0, 92)));
        return header;
    }

    /// <summary>Calculates the reflected IEEE CRC32 checksum used by GPT.</summary>
    /// <param name="bytes">Bytes included in the checksum calculation.</param>
    /// <returns>The unsigned 32-bit checksum of the supplied bytes.</returns>
    public static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0u);
            }
        }
        return ~crc;
    }

    /// <summary>Reads a sector range and preserves device and LBA context on driver failure.</summary>
    /// <param name="disk">Target block device.</param>
    /// <param name="lba">First requested logical block.</param>
    /// <param name="count">Number of requested logical blocks.</param>
    /// <param name="data">Buffer receiving the complete sector range.</param>
    /// <exception cref="IOException">The block device failed to complete the read.</exception>
    private static void ReadSectors(IBlockDevice disk, ulong lba, ulong count, Span<byte> data)
    {
        try
        {
            disk.ReadBlock(lba, count, data);
        }
        catch (Exception ex) when (ex is IOException || ex is InvalidOperationException)
        {
            throw new IOException("Read " + disk.Name + " LBA " + lba + " count " + count + ": " + ex.Message, ex);
        }
    }

    /// <summary>Writes a sector range once and preserves device and LBA context on driver failure.</summary>
    /// <param name="disk">Target block device.</param>
    /// <param name="lba">First requested logical block.</param>
    /// <param name="count">Number of requested logical blocks.</param>
    /// <param name="data">Complete sector range to write.</param>
    /// <exception cref="IOException">The block device failed to complete the write; no retry is attempted.</exception>
    private static void WriteSectors(IBlockDevice disk, ulong lba, ulong count, ReadOnlySpan<byte> data)
    {
        try
        {
            disk.WriteBlock(lba, count, data);
        }
        catch (Exception ex) when (ex is IOException || ex is InvalidOperationException)
        {
            throw new IOException("Write " + disk.Name + " LBA " + lba + " count " + count + ": " + ex.Message, ex);
        }
    }

    /// <summary>Flushes the device cache once, preserving the device name on failure.</summary>
    /// <param name="disk">Target block device.</param>
    /// <exception cref="IOException">The device cache flush failed; no retry is attempted.</exception>
    private static void FlushDisk(IBlockDevice disk)
    {
        try
        {
            disk.Flush();
        }
        catch (Exception ex) when (ex is IOException || ex is InvalidOperationException)
        {
            throw new IOException("Flush " + disk.Name + ": " + ex.Message, ex);
        }
    }

    /// <summary>Reads previously written whole sectors and compares them byte for byte.</summary>
    /// <param name="disk">Block device containing the written metadata.</param>
    /// <param name="lba">Starting logical block address.</param>
    /// <param name="expected">Expected sector-aligned contents.</param>
    /// <exception cref="IOException">Disk I/O fails or the readback differs from the expected bytes.</exception>
    private static void Verify(IBlockDevice disk, ulong lba, byte[] expected)
    {
        byte[] actual = new byte[expected.Length];
        ReadSectors(disk, lba, (ulong)(expected.Length / SectorSize), actual);
        if (!actual.AsSpan().SequenceEqual(expected))
        {
            throw new IOException("GPT readback mismatch at LBA " + lba);
        }
    }
    /// <summary>Rejects an inspected metadata range if any byte is nonzero.</summary>
    /// <param name="bytes">Metadata bytes that must be blank.</param>
    /// <exception cref="IOException">At least one byte is nonzero.</exception>
    private static void RequireZero(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            if (b != 0)
            {
                throw new IOException("Target contains existing partition or boot metadata.");
            }
        }
    }
    /// <summary>Encodes an unsigned 32-bit value in little-endian byte order.</summary>
    /// <param name="b">Destination byte array.</param>
    /// <param name="offset">Starting byte offset within the array.</param>
    /// <param name="value">Value to encode.</param>
    /// <exception cref="ArgumentOutOfRangeException">The requested four-byte range lies outside the array.</exception>
    private static void U32(byte[] b, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(offset, 4), value);
    /// <summary>Encodes an unsigned 64-bit value in little-endian byte order.</summary>
    /// <param name="b">Destination byte array.</param>
    /// <param name="offset">Starting byte offset within the array.</param>
    /// <param name="value">Value to encode.</param>
    /// <exception cref="ArgumentOutOfRangeException">The requested eight-byte range lies outside the array.</exception>
    private static void U64(byte[] b, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(offset, 8), value);
}
