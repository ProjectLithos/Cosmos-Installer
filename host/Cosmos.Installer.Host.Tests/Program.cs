// SPDX-License-Identifier: BSD-3-Clause
using System.Buffers.Binary;
using Cosmos.Installer.Host.Core;

/// <summary>Package-free host regression runner, using only disposable temporary images.</summary>
internal static class Program
{
    private static int passed;

    /// <summary>Tests argument isolation, blank-image safety, authorization and completion gate.</summary>
    private static void Main()
    {
        string root = Path.Combine(Path.GetTempPath(), "cosmos-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string disk = Path.Combine(root, "existing.img");
            string run = Directory.CreateDirectory(Path.Combine(root, "run")).FullName;
            string unused = Directory.CreateDirectory(Path.Combine(root, "unused")).FullName;
            string newRun = Directory.CreateDirectory(Path.Combine(root, "new")).FullName;
            using (var file = new FileStream(disk, FileMode.CreateNew, FileAccess.Write))
            {
                file.SetLength(512L * RawDisk.MiB);
                file.Position = file.Length - 1;
                file.WriteByte(123);
            }
            Check(RawDisk.ReadSizeMiB(disk) == 512, "detect existing capacity");
            Refuse(() => RawDisk.Prepare(disk, true, 513, unused), "changed capacity refused");
            Refuse(() => RawDisk.Prepare(disk, true, 512, unused), "nonzero byte at end refused");
            Check(!File.Exists(Path.Combine(unused, "installer-token.txt")), "refusal generates no token");
            using (var file = new FileStream(disk, FileMode.Open, FileAccess.ReadWrite))
            {
                file.Position = file.Length - 1;
                Check(file.ReadByte() == 123, "nonzero contents preserved");
                file.Position = file.Length - 1;
                file.WriteByte(0);
            }
            PreparedDisk prepared = RawDisk.Prepare(disk, true, 512, run);
            BootVerifier.VerifyAuthorization(prepared);
            Check(File.ReadAllText(Path.Combine(run, "installer-token.txt")) == prepared.Token.ToString("N"), "exact token and marker");
            Refuse(() => RawDisk.Prepare(disk, true, 512, unused), "already marked disk refused");
            Refuse(() => BootVerifier.VerifyCompletion(prepared), "missing receipt stops disk-only boot");
            WriteSyntheticGpt(prepared);
            Check(BootVerifier.VerifyCompletion(prepared) == "Single", "valid completion and mirrored GPT accepted");
            using (var file = new FileStream(disk, FileMode.Open, FileAccess.ReadWrite))
            {
                file.Position = 512 + 16;
                int original = file.ReadByte();
                file.Position = 512 + 16;
                file.WriteByte((byte)(original ^ 0xff));
            }
            Refuse(() => BootVerifier.VerifyCompletion(prepared), "corrupt GPT header rejected");
            Check(BootVerifier.Crc32("123456789"u8) == 0xcbf43926, "standard CRC32");
            File.Delete(disk);

            string newDisk = Path.Combine(root, "new file.raw");
            PreparedDisk fresh = RawDisk.Prepare(newDisk, false, 512, newRun);
            BootVerifier.VerifyAuthorization(fresh);
            Check(new FileInfo(newDisk).Length == 512L * RawDisk.MiB, "new image exact capacity");
            Refuse(() => RawDisk.Prepare(newDisk, false, 512, unused), "new mode cannot overwrite file");
            Refuse(() => RawDisk.ImagePath(Path.Combine(root, "bad.qcow2")), "nonraw format refused");
            var request = new InstallerRequest(Path.Combine(root, "OS image.iso"), newDisk, false, 512,
                Path.Combine(root, "qemu.exe"), Path.Combine(root, "firmware code.fd"), Path.Combine(root, "template.fd"), newRun);
            string vars = Path.Combine(newRun, "vars.fd");
            string log = Path.Combine(newRun, "serial.log");
            string auth = Path.Combine(newRun, "auth.raw");
            IReadOnlyList<string> install = InstallationWorkflow.BuildArguments(request, fresh, vars, log, auth);
            IReadOnlyList<string> boot = InstallationWorkflow.BuildArguments(request, fresh, vars, log, null);
            Check(install.Any(x => x.Contains("id=installcd") && x.EndsWith(request.IsoPath)), "install ISO passed as one argument");
            Check(install.Any(x => x.Contains("id=authorization") && x.Contains("snapshot=on")), "separate protected authorization image");
            Check(boot.All(x => !x.Contains("installcd") && !x.Contains("authorization") && !x.Contains(request.IsoPath)), "boot omits ISO and authorization disk");
            Check(boot.Any(x => x.EndsWith(newDisk)) && install.Any(x => x.EndsWith(newDisk)), "both sessions use selected disk");
            File.Delete(newDisk);
            string splitPath = Path.Combine(root, "split.raw");
            var split = new PreparedDisk(splitPath, 770, Guid.NewGuid());
            using (var file = new FileStream(splitPath, FileMode.CreateNew, FileAccess.Write))
            {
                file.SetLength((long)split.SizeMiB * RawDisk.MiB);
                WriteAt(file, 128, RawDisk.Marker(split.Token));
            }
            WriteSyntheticGpt(split, split: true);
            Check(BootVerifier.VerifyCompletion(split) == "Split", "valid split completion and GPT accepted");
            using (var file = new FileStream(splitPath, FileMode.Open, FileAccess.Write))
            {
                file.Position = ((long)split.SizeMiB * RawDisk.MiB / 512 - 33) * 512;
                file.WriteByte(0);
            }
            Refuse(() => BootVerifier.VerifyCompletion(split), "corrupted backup entries rejected");
            Console.WriteLine($"PASS: {passed} host assertions.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>Writes a synthetic whole-disk GPT fixture with valid CRCs and receipt.</summary>
    /// <param name="disk">Prepared temporary image to populate.</param>
    /// <param name="split">Whether to include a separate data partition.</param>
    private static void WriteSyntheticGpt(PreparedDisk disk, bool split = false)
    {
        long blocks = (long)disk.SizeMiB * RawDisk.MiB / 512;
        byte[] table = new byte[16384];
        new Guid("c12a7328-f81f-11d2-ba4b-00a0c93ec93b").ToByteArray().CopyTo(table, 0);
        Guid.NewGuid().ToByteArray().CopyTo(table, 16);
        Put64(table, 32, 2048);
        long espLast = split ? 2048 + 384L * 2048 - 1 : blocks - 34;
        Put64(table, 40, espLast);
        if (split)
        {
            new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7").ToByteArray().CopyTo(table, 128);
            Guid.NewGuid().ToByteArray().CopyTo(table, 144);
            Put64(table, 160, espLast + 1);
            Put64(table, 168, blocks - 34);
        }
        byte[] mbr = new byte[512];
        mbr[450] = 0xee; mbr[510] = 0x55; mbr[511] = 0xaa;
        Put32(mbr, 454, 1); Put32(mbr, 458, (uint)(blocks - 1));
        using var file = new FileStream(disk.Path, FileMode.Open, FileAccess.Write, FileShare.None);
        WriteAt(file, 0, mbr);
        WriteAt(file, 1, Header(disk.Token, blocks, 1, blocks - 1, 2, table));
        WriteAt(file, 2, table);
        WriteAt(file, blocks - 33, table);
        WriteAt(file, blocks - 1, Header(disk.Token, blocks, blocks - 1, 1, blocks - 33, table));
        WriteAt(file, 129, RawDisk.Marker(disk.Token, true));
        file.Flush(true);
    }

    /// <summary>Builds a synthetic GPT header for the test fixture.</summary>
    /// <param name="token">Disk identity.</param>
    /// <param name="blocks">Total sector count.</param>
    /// <param name="own">Header location.</param>
    /// <param name="other">Alternate header location.</param>
    /// <param name="tableLba">Entry-array location.</param>
    /// <param name="table">Entry bytes.</param>
    /// <returns>GPT header sector.</returns>
    private static byte[] Header(Guid token, long blocks, long own, long other, long tableLba, byte[] table)
    {
        byte[] header = new byte[512];
        "EFI PART"u8.CopyTo(header);
        Put32(header, 8, 0x10000); Put32(header, 12, 92);
        Put64(header, 24, own); Put64(header, 32, other); Put64(header, 40, 34); Put64(header, 48, blocks - 34);
        token.ToByteArray().CopyTo(header, 56);
        Put64(header, 72, tableLba); Put32(header, 80, 128); Put32(header, 84, 128);
        Put32(header, 88, BootVerifier.Crc32(table)); Put32(header, 16, BootVerifier.Crc32(header.AsSpan(0, 92)));
        return header;
    }

    /// <summary>Writes a test sector range.</summary>
    /// <param name="file">Open fixture file.</param>
    /// <param name="lba">Start sector.</param>
    /// <param name="bytes">Payload bytes.</param>
    private static void WriteAt(FileStream file, long lba, byte[] bytes)
    {
        file.Position = lba * 512;
        file.Write(bytes);
    }

    /// <summary>Writes a little-endian unsigned field.</summary>
    /// <param name="data">Destination bytes.</param>
    /// <param name="offset">Field offset.</param>
    /// <param name="value">32-bit value.</param>
    private static void Put32(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset, 4), value);

    /// <summary>Writes a little-endian 64-bit field.</summary>
    /// <param name="data">Destination bytes.</param>
    /// <param name="offset">Field offset.</param>
    /// <param name="value">Nonnegative 64-bit value.</param>
    private static void Put64(byte[] data, int offset, long value) => BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset, 8), (ulong)value);

    /// <summary>Requires a true invariant and records an assertion.</summary>
    /// <param name="condition">Expected condition.</param>
    /// <param name="name">Assertion name.</param>
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        passed++;
        Console.WriteLine("PASS: " + name);
    }

    /// <summary>Requires a file operation to fail with an I/O exception.</summary>
    /// <param name="action">Attempted operation.</param>
    /// <param name="name">Assertion name.</param>
    private static void Refuse(Action action, string name)
    {
        bool refused = false;
        try { action(); } catch (IOException) { refused = true; }
        Check(refused, name);
    }
}
