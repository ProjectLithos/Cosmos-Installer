// SPDX-License-Identifier: BSD-3-Clause
using System.Buffers.Binary;

namespace Cosmos.Installer.Host.Core;

/// <summary>Read-only verification of the guest completion receipt and exact mirrored GPT layout.</summary>
public static class BootVerifier
{
    private static readonly Guid EspType = new("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    private static readonly Guid DataType = new("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");

    /// <summary>Checks the original marker before attaching a disk to QEMU.</summary>
    /// <param name="disk">Host-prepared disk.</param>
    public static void VerifyAuthorization(PreparedDisk disk)
    {
        using FileStream stream = Open(disk);
        Require(RawDisk.ReadSectors(stream, 128, 1).AsSpan().SequenceEqual(RawDisk.Marker(disk.Token)), "Authorization marker mismatch.");
    }

    /// <summary>Checks both GPT copies and the token-bound receipt before a disk-only boot.</summary>
    /// <param name="disk">Original host-prepared target.</param>
    /// <returns>Single or Split partition layout.</returns>
    public static string VerifyCompletion(PreparedDisk disk)
    {
        using FileStream stream = Open(disk);
        Require(RawDisk.ReadSectors(stream, 128, 1).AsSpan().SequenceEqual(RawDisk.Marker(disk.Token)), "Original authorization marker mismatch.");
        Require(RawDisk.ReadSectors(stream, 129, 1).AsSpan().SequenceEqual(RawDisk.Marker(disk.Token, true)),
            "No verified INSTALL PASS receipt. Disk-only boot skipped; the disk is preserved.");
        long blocks = stream.Length / 512;
        byte[] mbr = RawDisk.ReadSectors(stream, 0, 1);
        Require(mbr[450] == 0xee && mbr[510] == 0x55 && mbr[511] == 0xaa &&
            U32(mbr, 454) == 1 && U32(mbr, 458) == blocks - 1, "Invalid protective MBR.");
        byte[] primary = VerifyHeader(stream, 1, blocks - 1, 2, disk.Token);
        byte[] backup = VerifyHeader(stream, blocks - 1, 1, blocks - 33, disk.Token);
        Require(primary.AsSpan().SequenceEqual(backup), "GPT copies disagree.");
        Guid espId = new(primary.AsSpan(16, 16));
        ulong first = U64(primary, 32);
        ulong last = U64(primary, 40);
        ulong lastUsable = (ulong)blocks - 34;
        Require(new Guid(primary.AsSpan(0, 16)) == EspType && espId != Guid.Empty && espId != disk.Token &&
            first == 2048 && last >= first && last <= lastUsable, "Invalid EFI system partition.");
        if (primary.AsSpan(128, 128).IndexOfAnyExcept((byte)0) < 0)
        {
            Require(last == lastUsable && primary.AsSpan(128).IndexOfAnyExcept((byte)0) < 0, "Unexpected single partition geometry.");
            return "Single";
        }
        Guid dataId = new(primary.AsSpan(144, 16));
        ulong dataFirst = U64(primary, 160);
        ulong dataLast = U64(primary, 168);
        Require(new Guid(primary.AsSpan(128, 16)) == DataType && dataId != Guid.Empty && dataId != espId && dataId != disk.Token &&
            dataFirst == last + 1 && dataFirst % 2048 == 0 && dataLast == lastUsable && dataFirst <= dataLast &&
            last - first + 1 >= 384ul * 2048 && dataLast - dataFirst + 1 >= 384ul * 2048 &&
            primary.AsSpan(256).IndexOfAnyExcept((byte)0) < 0, "Invalid split partition geometry.");
        return "Split";
    }

    /// <summary>Opens the ordinary image read-only and checks its confirmed length.</summary>
    /// <param name="disk">Host-prepared target.</param>
    /// <returns>Read-only stream owned by the caller.</returns>
    private static FileStream Open(PreparedDisk disk)
    {
        string path = RawDisk.RegularFile(RawDisk.ImagePath(disk.Path)).FullName;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length == (long)disk.SizeMiB * RawDisk.MiB) return stream;
        stream.Dispose();
        throw new IOException("Target capacity changed.");
    }

    /// <summary>Checks GPT header fields, CRCs, identity and returns its entry array.</summary>
    /// <param name="stream">Open image.</param>
    /// <param name="own">Header LBA.</param>
    /// <param name="other">Alternate header LBA.</param>
    /// <param name="table">Entry array LBA.</param>
    /// <param name="token">Expected disk identity.</param>
    /// <returns>Validated partition table.</returns>
    private static byte[] VerifyHeader(FileStream stream, long own, long other, long table, Guid token)
    {
        byte[] header = RawDisk.ReadSectors(stream, own, 1);
        Require(header.AsSpan(0, 8).SequenceEqual("EFI PART"u8) && U32(header, 8) == 0x10000 &&
            U32(header, 12) == 92 && U32(header, 20) == 0 && U64(header, 24) == (ulong)own &&
            U64(header, 32) == (ulong)other && U64(header, 40) == 34 &&
            U64(header, 48) == (ulong)(stream.Length / 512 - 34) && new Guid(header.AsSpan(56, 16)) == token &&
            U64(header, 72) == (ulong)table && U32(header, 80) == 128 && U32(header, 84) == 128, "Invalid GPT header.");
        uint crc = U32(header, 16);
        header.AsSpan(16, 4).Clear();
        Require(Crc32(header.AsSpan(0, 92)) == crc, "GPT header CRC mismatch.");
        byte[] entries = RawDisk.ReadSectors(stream, table, 32);
        Require(Crc32(entries) == U32(header, 88), "GPT entry CRC mismatch.");
        return entries;
    }

    /// <summary>Computes the IEEE reflected CRC32 used by GPT.</summary>
    /// <param name="data">Input bytes.</param>
    /// <returns>CRC32 checksum.</returns>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
        }
        return ~crc;
    }

    /// <summary>Reads a little-endian unsigned 32-bit field.</summary>
    /// <param name="data">Source bytes.</param>
    /// <param name="offset">Field start.</param>
    /// <returns>Field value.</returns>
    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));

    /// <summary>Reads a little-endian unsigned 64-bit field.</summary>
    /// <param name="data">Source bytes.</param>
    /// <param name="offset">Field start.</param>
    /// <returns>Field value.</returns>
    private static ulong U64(byte[] data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset, 8));

    /// <summary>Rejects an invalid image condition.</summary>
    /// <param name="condition">Expected invariant.</param>
    /// <param name="message">Failure description.</param>
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new IOException(message);
    }
}
