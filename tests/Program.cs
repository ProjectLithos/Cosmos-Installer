// SPDX-License-Identifier: BSD-3-Clause
using System.Buffers.Binary;
using System.Text;
using DevKernel.Installer;
using Cosmos.Kernel.HAL.Devices.Storage;

/// <summary>Runs the installer GPT regression tests without an external test framework.</summary>
internal static class Program
{
    /// <summary>Number of successful assertions in the current test run.</summary>
    private static int s_passed;

    /// <summary>Executes the GPT test suite and prints the resulting pass count.</summary>
    /// <exception cref="Exception">An assertion fails.</exception>
    private static void Main()
    {
        Guid token = Guid.Parse("79eea0a1-71c3-4aed-a7ef-c5ac9c296213");
        s_passed = 0;
        Check(InstallerGpt.Crc32(Encoding.ASCII.GetBytes("123456789")) == 0xCBF43926, "standard CRC32 vector");
        var disk = NewDisk(token);
        Refuses(() => InstallerGpt.Write(disk, Guid.NewGuid()), "wrong token refused");
        Check(disk.Writes == 0, "wrong token performs no writes");
        var invalid = NewDisk(token);
        var dirty = new byte[512]; dirty[0] = 1;
        invalid.WriteBlock(1, 1, dirty); invalid.Writes = 0;
        Refuses(() => InstallerGpt.Write(invalid, token), "existing primary metadata refused");
        Check(invalid.Writes == 0, "existing primary metadata performs no writes");
        invalid = NewDisk(token); invalid.WriteBlock(invalid.BlockCount - 1, 1, dirty); invalid.Writes = 0;
        Refuses(() => InstallerGpt.Write(invalid, token), "existing backup metadata refused");
        Check(invalid.Writes == 0, "existing backup metadata performs no writes");
        invalid = NewDisk(token); invalid.WriteBlock(InstallerGpt.FirstPartitionLba, 1, dirty);
        Refuses(() => InstallerGpt.Write(invalid, token), "existing partition boot sector refused");
        var badGeometry = new SparseDisk { BlockCount = 1000 };
        Refuses(() => InstallerGpt.Write(badGeometry, token), "wrong disk size refused");
        InstallerGpt.Write(disk, token);
        byte[] mbr = Read(disk,0,1);
        Check(mbr[450] == 0xEE && mbr[510] == 0x55 && mbr[511] == 0xAA, "protective MBR");
        byte[] p = Read(disk,1,1), q = Read(disk,disk.BlockCount - 1,1);
        Check(Encoding.ASCII.GetString(p,0,8) == "EFI PART" && Encoding.ASCII.GetString(q,0,8) == "EFI PART", "both GPT signatures");
        Check(U64(p,24)==1 && U64(p,32)==disk.BlockCount-1 && U64(q,24)==disk.BlockCount-1 && U64(q,32)==1,"reciprocal header locations");
        byte[] entries = Read(disk,2,32), backup = Read(disk,disk.BlockCount-33,32);
        Check(entries.AsSpan().SequenceEqual(backup), "mirrored entry arrays");
        Check(new Guid(entries.AsSpan(0,16)) == Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b"),"ESP partition GUID");
        Check(U64(entries,32)==InstallerGpt.FirstPartitionLba && U64(entries,40)==InstallerGpt.GetLastPartitionLba(disk.BlockCount),"partition extent");
        Check(U32(p,88)==InstallerGpt.Crc32(entries) && U32(q,88)==U32(p,88),"entry CRCs");
        foreach (byte[] h in new[] {p,q})
        {
            uint expected=U32(h,16); h.AsSpan(16,4).Clear();
            Check(expected==InstallerGpt.Crc32(h.AsSpan(0,92)),"header CRC");
        }
        Check(disk.Flushed,"disk cache flushed");
        disk.Writes=0;
        Refuses(() => InstallerGpt.Write(disk,token),"repeat installation refused");
        Check(disk.Writes==0,"repeat installation performs no writes");
        var corrupt = NewDisk(token); corrupt.CorruptReadback=true;
        Refuses(() => InstallerGpt.Write(corrupt,token),"write readback corruption detected");
        foreach (ulong blocks in new[] { 1050624ul, 2097152ul, 4194304ul })
        {
            var larger = NewDisk(token, blocks);
            InstallerGpt.ValidateTarget(larger, token);
            Check(larger.Writes == 0, "read-only preflight performs no writes at " + blocks);
            InstallerGpt.Write(larger, token);
            byte[] largerMbr = Read(larger, 0, 1);
            byte[] primary = Read(larger, 1, 1);
            byte[] secondary = Read(larger, blocks - 1, 1);
            byte[] table = Read(larger, 2, 32);
            Check(U32(largerMbr, 458) == blocks - 1, "variable MBR coverage at " + blocks);
            Check(U64(primary, 32) == blocks - 1 && U64(secondary, 24) == blocks - 1 &&
                U64(secondary, 72) == blocks - 33, "variable GPT header locations at " + blocks);
            Check(U64(primary, 48) == blocks - 34 && U64(secondary, 48) == blocks - 34 &&
                U64(table, 32) == 2048 && U64(table, 40) == blocks - 34, "variable ESP extent at " + blocks);
            Check(table.AsSpan().SequenceEqual(Read(larger, blocks - 33, 32)), "variable GPT mirror at " + blocks);
            Check(U32(primary, 88) == InstallerGpt.Crc32(table), "variable entry CRC at " + blocks);
            larger.Writes = 0;
            Refuses(() => InstallerGpt.Write(larger, token), "variable repeat refused at " + blocks);
            Check(larger.Writes == 0, "variable repeat performs no writes at " + blocks);
        }
        foreach (ulong blocks in new[] { 0ul, 1048575ul, 1048577ul, 4194305ul, ulong.MaxValue })
        {
            Check(!InstallerGpt.IsSupportedGeometry(blocks, 512), "unsupported geometry: " + blocks);
            var outside = blocks > InstallerGpt.MarkerLba ? NewDisk(token, blocks) : new SparseDisk { BlockCount = blocks };
            Refuses(() => InstallerGpt.Write(outside, token), "unsupported capacity refused: " + blocks);
            Check(outside.Writes == 0, "unsupported capacity performs no writes: " + blocks);
        }
        Check(!InstallerGpt.IsSupportedGeometry(InstallerGpt.DiskBlocks, 4096), "unsupported sector size refused");
        var wrongSector = new SparseDisk { BlockSize = 4096 };
        Refuses(() => InstallerGpt.Write(wrongSector, token), "wrong sector geometry refused before I/O");
        Check(wrongSector.Writes == 0, "wrong sector geometry performs no writes");
        var dirtyLarge = NewDisk(token, 2097152);
        dirtyLarge.WriteBlock(dirtyLarge.BlockCount - 33, 1, dirty);
        dirtyLarge.Writes = 0;
        Refuses(() => InstallerGpt.Write(dirtyLarge, token), "variable backup entries refused");
        Check(dirtyLarge.Writes == 0, "variable backup entries refusal performs no writes");
        var split = new InstallerPlan(2097152, 512);
        Check(split.HasData && split.EspBlocks == 1048576 && split.DataFirst == 1050624, "two-partition aligned layout");
        Check(split.DataFirst + split.DataBlocks == split.DiskBlocks - 33, "data ends before backup GPT");
        Refuses(() => new InstallerPlan(InstallerGpt.DiskBlocks, 384), "small split refused");
        Refuses(() => new InstallerPlan(2097152, 383), "small ESP refused");
        Refuses(() => new InstallerPlan(2097152, 700), "small data partition refused");
        var splitDisk = NewDisk(token, split.DiskBlocks);
        InstallerGpt.Write(splitDisk, token, split);
        byte[] splitTable = Read(splitDisk, 2, 32);
        Check(U64(splitTable,40) == split.EspLast && U64(splitTable,160) == split.DataFirst &&
            U64(splitTable,168) == split.DiskBlocks - 34, "two GPT entries have expected extents");
        Check(new Guid(splitTable.AsSpan(128,16)) == Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"), "data partition GUID");
        Check(splitTable.AsSpan().SequenceEqual(Read(splitDisk,split.DiskBlocks-33,32)), "split backup table matches");
        var dirt = NewDisk(token, split.DiskBlocks);
        dirt.WriteBlock(split.DataFirst, 1, dirty);
        dirt.Writes = 0;
        Refuses(() => InstallerGpt.Write(dirt, token, split), "existing data boot sector refused");
        Check(dirt.Writes == 0, "data boot sector refusal performs no writes");
        var wrongPlan = NewDisk(token);
        Refuses(() => InstallerGpt.Write(wrongPlan, token, split), "plan geometry mismatch refused");
        Check(wrongPlan.Writes == 0, "wrong plan performs no writes");

        Check(InstallerPlan.IsConfirmed("INSTALL sata0", "sata0"), "explicit destination confirmation accepted");
        Check(!InstallerPlan.IsConfirmed("INSTALL sata1", "sata0") &&
            !InstallerPlan.IsConfirmed("1", "sata0") && !InstallerPlan.IsConfirmed(null, "sata0"), "ambiguous confirmation rejected");
        var settings = new InstallerSettings("gb", "Test-PC");
        var decoded = InstallerSettings.Decode(settings.Encode());
        Check(decoded.Keyboard == "gb" && decoded.Name == "Test-PC", "installed settings roundtrip");
        Refuses(() => new InstallerSettings("bad", "cosmos"), "unsupported keyboard refused");
        Refuses(() => new InstallerSettings("gb", "bad\nname"), "configuration injection refused");
        Refuses(() => InstallerSettings.Decode(new byte[129]), "oversized settings refused");
        Check(!InstallerSettings.IsName("-bad") && !InstallerSettings.IsName("bad-") &&
            !InstallerSettings.IsName(""), "invalid computer names refused");

        Check(InstallerPlan.MaximumSplitSystemMiB(769ul * 2048) == 0, "769 MiB cannot split");
        Check(InstallerPlan.MaximumSplitSystemMiB(770ul * 2048) == 384, "770 MiB supports minimum split");
        Check(InstallerPlan.MaximumSplitSystemMiB(2097152) == 638, "1 GiB maximum split ESP is 638 MiB");
        Check(InstallerPlan.SuggestedSplitSystemMiB(2097152) == 511, "1 GiB suggested split is 511 MiB");
        Check(InstallerPlan.SuggestedSplitSystemMiB(770ul * 2048) == 384, "minimum viable split suggestion");
        Check(InstallerPlan.SuggestedSplitSystemMiB(InstallerGpt.DiskBlocks) == 0, "no suggestion on small disk");
        var edgeSplit = new InstallerPlan(770ul * 2048, 384);
        Check(edgeSplit.DataBlocks >= 384ul * 2048 && edgeSplit.EspBlocks == 384ul * 2048, "minimum split geometry valid");
        Refuses(() => new InstallerPlan(770ul * 2048, 385), "oversized minimum split rejected");
        var regional = new InstallerSettings("gb", "Zeb", "en-GB", "Europe/London");
        var regionalDecoded = InstallerSettings.Decode(regional.Encode());
        Check(regionalDecoded.Language == "en-GB" && regionalDecoded.TimeZone == "Europe/London" &&
            regionalDecoded.Keyboard == "gb" && regionalDecoded.Name == "Zeb", "regional settings roundtrip");
        Check(regional.Encode().AsSpan().SequenceEqual(Encoding.ASCII.GetBytes("COSMOS-SETUP-V2\ngb\nZeb\nen-GB\nEurope/London\n")), "V2 exact canonical encoding");
        var legacySettings = InstallerSettings.Decode(Encoding.ASCII.GetBytes("COSMOS-SETUP-V1\ngb\nZeb\n"));
        Check(legacySettings.Keyboard == "gb" && legacySettings.Name == "Zeb" && legacySettings.Language == "en-US" && legacySettings.TimeZone == "UTC", "V1 backwards compatibility");
        Refuses(() => new InstallerSettings("gb", "Zeb", "xx-XX", "UTC"), "unsupported language refused");
        Refuses(() => new InstallerSettings("gb", "Zeb", "en-GB", "Mars/Olympus"), "unsupported timezone refused");
        Refuses(() => InstallerSettings.Decode(Encoding.ASCII.GetBytes("COSMOS-SETUP-V2\ngb\nZeb\nen-GB\nUTC\nextra\n")), "extra settings line refused");
        Refuses(() => InstallerSettings.Decode(Encoding.ASCII.GetBytes("COSMOS-SETUP-V2\ngb\nZeb\nen-GB\nUTC")), "missing final newline refused");
        Refuses(() => new InstallerSettings("gb", "Zeb", "en-GB", "UTC\n"), "timezone injection refused");

        byte[] auth = new byte[512];
        Encoding.ASCII.GetBytes("COSMOS-AUTH-V1:" + token.ToString("N") + ":2097152").CopyTo(auth, 0);
        InstallerAuthorization? authorization = InstallerAuthorization.Decode(auth);
        Check(authorization != null && authorization.Token == token && authorization.Blocks == 2097152, "independent authorization decoded");
        Check(InstallerAuthorization.Decode(InstallerGpt.Marker(token)) == null, "target marker cannot authorize itself");
        auth[511] = 1;
        Refuses(() => InstallerAuthorization.Decode(auth), "authorization padding rejected");
        Refuses(() => new InstallerAuthorization(Guid.Empty, 2097152), "empty authorization token rejected");
        Refuses(() => new InstallerAuthorization(token, 1000), "invalid authorized geometry rejected");
        var pending = NewDisk(token);
        Refuses(() => InstallerGpt.RecordCompletion(pending, token), "completion refused before GPT");
        Check(pending.Writes == 0, "premature completion performs no writes");
        pending.WriteBlock(InstallerGpt.CompletionLba, 1, dirty);
        pending.Writes = 0;
        Refuses(() => InstallerGpt.Write(pending, token), "preexisting completion sector refused");
        Check(pending.Writes == 0, "preexisting completion refusal performs no writes");
        var completed = NewDisk(token);
        InstallerGpt.Write(completed, token);
        Check(Read(completed, InstallerGpt.CompletionLba, 1).AsSpan().SequenceEqual(new byte[512]), "GPT alone does not record completion");
        completed.Writes = 0;
        Refuses(() => InstallerGpt.RecordCompletion(completed, Guid.NewGuid()), "wrong completion token refused");
        Check(completed.Writes == 0, "wrong completion token performs no writes");
        int flushesBeforeCompletion = completed.Flushes;
        InstallerGpt.RecordCompletion(completed, token);
        Check(Read(completed, InstallerGpt.CompletionLba, 1).AsSpan().SequenceEqual(InstallerGpt.CompletionMarker(token)), "token-bound completion recorded");
        Check(completed.Writes == 1 && completed.Flushes == flushesBeforeCompletion + 1, "completion sector written and flushed");
        completed.Writes = 0;
        Refuses(() => InstallerGpt.RecordCompletion(completed, token), "existing completion receipt refused");
        Check(completed.Writes == 0, "repeat completion performs no writes");
        var timeoutRead = NewDisk(token);
        timeoutRead.TimeoutReadLba = InstallerGpt.MarkerLba;
        RefusesWithMessage(() => InstallerGpt.Write(timeoutRead, token), "Read test LBA 128 count 1: SATA: command completion timeout.", "read timeout reports LBA");
        Check(timeoutRead.Writes == 0, "read timeout performs no writes");
        var timeoutWrite = NewDisk(token, 2097152);
        timeoutWrite.TimeoutWriteLba = timeoutWrite.BlockCount - 33;
        RefusesWithMessage(() => InstallerGpt.Write(timeoutWrite, token), "Write test LBA 2097119 count 32: SATA: command completion timeout.", "backup entry timeout reports LBA and count");
        Check(timeoutWrite.Writes == 1, "write timeout stops without retry or further writes");
        var timeoutFlush = NewDisk(token);
        timeoutFlush.TimeoutFlush = true;
        RefusesWithMessage(() => InstallerGpt.Write(timeoutFlush, token), "Flush test: SATA: command completion timeout.", "flush timeout reports device");
        Check(timeoutFlush.Flushes == 1 && timeoutFlush.Writes == 5, "flush timeout does not retry");
        Check(Read(timeoutFlush, InstallerGpt.CompletionLba, 1).AsSpan().SequenceEqual(new byte[512]), "flush timeout leaves receipt absent");
        Console.WriteLine($"PASS: {s_passed} tests.");

    }

    /// <summary>Records a successful assertion or stops the test run on a failure.</summary>
    /// <param name="b">Condition expected to be true.</param>
    /// <param name="name">Human-readable description of the assertion.</param>
    /// <exception cref="Exception">The condition is false.</exception>
    private static void Check(bool b, string name)
    {
        if (!b)
        {
            throw new Exception("FAIL: " + name);
        }
        Console.WriteLine("PASS: " + name);
        s_passed++;
    }

    /// <summary>Asserts that an installer operation rejects its invalid input with an I/O exception.</summary>
    /// <param name="action">Operation expected to fail.</param>
    /// <param name="name">Human-readable description of the assertion.</param>
    /// <exception cref="Exception">The operation unexpectedly succeeds or throws a different exception.</exception>
    private static void Refuses(Action action, string name)
    {
        bool refused = false;
        try
        {
            action();
        }
        catch (IOException)
        {
            refused = true;
        }
        Check(refused, name);
    }

    /// <summary>Checks that a failed operation preserves the expected diagnostic message.</summary>
    /// <param name="action">Operation expected to fail.</param>
    /// <param name="expected">Required diagnostic message substring.</param>
    /// <param name="name">Human-readable assertion name.</param>
    private static void RefusesWithMessage(Action action, string expected, string name)
    {
        bool matched = false;
        try
        {
            action();
        }
        catch (IOException ex)
        {
            matched = ex.Message.Contains(expected, StringComparison.Ordinal);
        }
        Check(matched, name);
    }

    /// <summary>Prepares a sparse test disk containing an authorization marker and resets its write counter.</summary>
    /// <param name="token">Token to encode into the prepared disk.</param>
    /// <param name="blocks">Logical block count to report for geometry tests.</param>
    /// <returns>A marked test disk with no recorded installer writes.</returns>
    private static SparseDisk NewDisk(Guid token, ulong blocks = InstallerGpt.DiskBlocks)
    {
        var d = new SparseDisk { BlockCount = blocks };
        d.WriteBlock(InstallerGpt.MarkerLba, 1, InstallerGpt.Marker(token));
        d.Writes = 0;
        return d;
    }

    /// <summary>Reads whole sectors from a test disk into a new byte array.</summary>
    /// <param name="disk">Sparse test disk to inspect.</param>
    /// <param name="lba">Starting logical block address.</param>
    /// <param name="sectors">Number of 512-byte sectors to read.</param>
    /// <returns>Bytes read from the requested sectors.</returns>
    private static byte[] Read(SparseDisk disk, ulong lba, int sectors)
    {
        byte[] b = new byte[sectors * 512]; disk.ReadBlock(lba, (ulong)sectors, b); return b;
    }

    /// <summary>Decodes a little-endian unsigned 64-bit field from test metadata.</summary>
    /// <param name="a">Source byte array.</param>
    /// <param name="o">Starting byte offset.</param>
    /// <returns>Decoded unsigned 64-bit value.</returns>
    private static ulong U64(byte[] a, int o) => BinaryPrimitives.ReadUInt64LittleEndian(a.AsSpan(o));

    /// <summary>Decodes a little-endian unsigned 32-bit field from test metadata.</summary>
    /// <param name="a">Source byte array.</param>
    /// <param name="o">Starting byte offset.</param>
    /// <returns>Decoded unsigned 32-bit value.</returns>
    private static uint U32(byte[] a, int o) => BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(o));
}

/// <summary>Simulates a block device using sparse in-memory 512-byte sectors for GPT testing.</summary>
sealed class SparseDisk : IBlockDevice
{
    /// <summary>Materialized sectors indexed by their logical block addresses; unwritten sectors read as zero.</summary>
    private readonly Dictionary<ulong,byte[]> sectors = new();
    /// <summary>Configurable logical block count reported to the installer.</summary>
    public ulong BlockCount { get; init; } = InstallerGpt.DiskBlocks;
    /// <summary>Configurable reported block size in bytes; the fixture stores only 512-byte sectors.</summary>
    public ulong BlockSize { get; init; } = 512;
    /// <summary>Fixed device name for the test fixture.</summary>
    public string Name => "test";
    /// <summary>Number of block-write calls made since the test last reset the counter.</summary>
    public int Writes { get; set; }
    /// <summary>Whether the installer called the device flush operation.</summary>
    public bool Flushed => Flushes > 0;
    /// <summary>Number of disk flush operations requested by the caller.</summary>
    public int Flushes { get; private set; }
    /// <summary>Injects a metadata readback fault after the first flush when enabled.</summary>
    public bool CorruptReadback { get; set; }
    /// <summary>Starting LBA at which reads throw a simulated SATA timeout.</summary>
    public ulong? TimeoutReadLba { get; set; }
    /// <summary>Starting LBA at which writes throw a simulated SATA timeout.</summary>
    public ulong? TimeoutWriteLba { get; set; }
    /// <summary>Whether a requested flush throws a simulated SATA timeout.</summary>
    public bool TimeoutFlush { get; set; }
    /// <summary>Reads materialized sectors or zero-filled unwritten sectors, optionally injecting a readback fault.</summary>
    /// <param name="lba">First logical block address.</param>
    /// <param name="count">Number of sectors to read.</param>
    /// <param name="data">Destination buffer with room for the requested sectors.</param>
    public void ReadBlock(ulong lba, ulong count, Span<byte> data)
    {
        if (TimeoutReadLba == lba)
        {
            throw new InvalidOperationException("SATA: command completion timeout.");
        }
        for (ulong i=0;i<count;i++)
        {
            Span<byte> part=data.Slice((int)i*512,512);
            if (sectors.TryGetValue(lba+i,out byte[]? s))
            {
                s.CopyTo(part);
            }
            else
            {
                part.Clear();
            }
        }
        if (CorruptReadback && Flushed && lba==0)
        {
            data[0]^=1;
        }
    }
    /// <summary>Copies the requested sectors into sparse storage and increments the write-call counter.</summary>
    /// <param name="lba">First logical block address.</param>
    /// <param name="count">Number of sectors to write.</param>
    /// <param name="data">Source buffer containing the sector bytes.</param>
    public void WriteBlock(ulong lba, ulong count, ReadOnlySpan<byte> data)
    {
        Writes++;
        if (TimeoutWriteLba == lba)
        {
            throw new InvalidOperationException("SATA: command completion timeout.");
        }
        for (ulong i=0;i<count;i++)
        {
            sectors[lba+i]=data.Slice((int)i*512,512).ToArray();
        }
    }
    /// <summary>Records that the caller requested a device-cache flush.</summary>
    public void Flush()
    {
        Flushes++;
        if (TimeoutFlush)
        {
            throw new InvalidOperationException("SATA: command completion timeout.");
        }
    }
}
