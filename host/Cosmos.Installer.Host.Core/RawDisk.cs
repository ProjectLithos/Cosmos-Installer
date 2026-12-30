// SPDX-License-Identifier: BSD-3-Clause
using System.Text;

namespace Cosmos.Installer.Host.Core;

/// <summary>Validates and prepares a disposable raw disk without accessing physical devices.</summary>
public static class RawDisk
{
    /// <summary>Bytes per MiB.</summary>
    public const int MiB = 1024 * 1024;
    /// <summary>Minimum supported image capacity in MiB.</summary>
    public const int MinimumMiB = 512;
    /// <summary>Maximum supported image capacity in MiB.</summary>
    public const int MaximumMiB = 2048;
    private const int SectorSize = 512;

    /// <summary>Checks a fully qualified ordinary local path, refusing device and UNC paths.</summary>
    /// <param name="path">Selected path.</param>
    /// <returns>Normalized path.</returns>
    public static string LocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.Contains(',') ||
            (OperatingSystem.IsWindows() && path.IndexOf(':', 2) >= 0))
            throw new IOException("Choose a fully qualified local file path without commas or device/UNC syntax.");
        string full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            string name = Path.GetFileName(full).Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
                 (name[3] is >= '1' and <= '9' or '¹' or '²' or '³')))
                throw new IOException("Windows device names are not valid image paths.");
        }
        return full;
    }

    /// <summary>Checks that an existing file is not a directory or reparse point.</summary>
    /// <param name="path">Selected existing file.</param>
    /// <returns>File information for the normalized path.</returns>
    public static FileInfo RegularFile(string path)
    {
        var file = new FileInfo(LocalPath(path));
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("Expected an ordinary existing file: " + path);
        return file;
    }

    /// <summary>Validates a raw image filename and its ordinary parent directory.</summary>
    /// <param name="path">Selected image filename.</param>
    /// <returns>Normalized path.</returns>
    public static string ImagePath(string path)
    {
        string result = LocalPath(path);
        string extension = Path.GetExtension(result);
        if (!extension.Equals(".raw", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".img", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Only raw .raw and .img virtual disk files are supported.");
        string parent = Path.GetDirectoryName(result) ?? throw new IOException("Missing image parent directory.");
        // Refuse linked ancestors as well as linked image files.
        for (DirectoryInfo? directory = new(parent); directory != null; directory = directory.Parent)
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Image parent must be an existing ordinary directory: " + directory.FullName);
        return result;
    }

    /// <summary>Reads the capacity of an existing raw image without changing it.</summary>
    /// <param name="path">Existing raw image path.</param>
    /// <returns>Whole MiB capacity.</returns>
    public static int ReadSizeMiB(string path)
    {
        long length = RegularFile(ImagePath(path)).Length;
        if (length < (long)MinimumMiB * MiB || length > (long)MaximumMiB * MiB || length % MiB != 0)
            throw new IOException("Image must be 512–2048 MiB in whole MiB units.");
        return (int)(length / MiB);
    }

    /// <summary>Constructs an exact zero-padded authorization or completion sector.</summary>
    /// <param name="token">Original host authorization token.</param>
    /// <param name="complete">Selects completion marker rather than original marker.</param>
    /// <returns>One 512-byte sector.</returns>
    public static byte[] Marker(Guid token, bool complete = false)
    {
        byte[] sector = new byte[SectorSize];
        Encoding.ASCII.GetBytes((complete ? "COSMOS-INSTALL-COMPLETE-V1:" : "COSMOS-INSTALL-V1:") + token.ToString("N")).CopyTo(sector, 0);
        return sector;
    }

    /// <summary>Scans existing images before any writes, explicitly initializes zeros and creates the token.</summary>
    /// <param name="path">Target raw image filename.</param>
    /// <param name="existing">True to initialize a pre-existing completely blank image.</param>
    /// <param name="sizeMiB">Confirmed size in MiB.</param>
    /// <param name="runDirectory">Fresh run directory holding the token.</param>
    /// <param name="progress">Optional host progress receiver.</param>
    /// <returns>Prepared target and token.</returns>
    public static PreparedDisk Prepare(string path, bool existing, int sizeMiB, string runDirectory, IProgress<HostProgress>? progress = null)
    {
        if (sizeMiB is < MinimumMiB or > MaximumMiB) throw new IOException("Disk size must be 512–2048 MiB.");
        string image = ImagePath(path);
        string tokenPath = Path.Combine(LocalPath(runDirectory), "installer-token.txt");
        if (File.Exists(tokenPath)) throw new IOException("Run already contains an authorization token.");
        if (existing && ReadSizeMiB(image) != sizeMiB) throw new IOException("Existing image size changed after selection.");
        long bytes = (long)sizeMiB * MiB;
        var token = Guid.NewGuid();
        using var file = new FileStream(image, existing ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4 * MiB, FileOptions.SequentialScan);
        byte[] zeros = new byte[4 * MiB];
        if (existing)
        {
            if (file.Length != bytes) throw new IOException("Existing image size changed after selection.");
            byte[] buffer = new byte[zeros.Length];
            long scanned = 0;
            progress?.Report(new(0, "Checking existing disk for any nonzero data…"));
            while (scanned < bytes)
            {
                int count = (int)Math.Min(buffer.Length, bytes - scanned);
                file.ReadExactly(buffer.AsSpan(0, count));
                if (buffer.AsSpan(0, count).IndexOfAnyExcept((byte)0) >= 0)
                    throw new IOException($"Existing disk contains data near byte {scanned:N0}. No disk writes were performed.");
                scanned += count;
                if (scanned % (64L * MiB) == 0 || scanned == bytes)
                    progress?.Report(new((int)(25 * scanned / bytes), $"Checking disk: {scanned / MiB:N0} / {sizeMiB:N0} MiB"));
            }
        }
        file.Position = 0;
        long written = 0;
        int start = existing ? 25 : 0;
        while (written < bytes)
        {
            int count = (int)Math.Min(zeros.Length, bytes - written);
            file.Write(zeros, 0, count);
            written += count;
            if (written % (64L * MiB) == 0 || written == bytes)
                progress?.Report(new(start + (int)((45 - start) * written / bytes), $"Initializing disk: {written / MiB:N0} / {sizeMiB:N0} MiB"));
        }
        file.Position = 128L * SectorSize;
        file.Write(Marker(token));
        file.Flush(flushToDisk: true);
        using (var sidecar = new FileStream(tokenPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            sidecar.Write(Encoding.ASCII.GetBytes(token.ToString("N")));
            sidecar.Flush(flushToDisk: true);
        }
        progress?.Report(new(50, "Disk initialized and authorization saved."));
        return new PreparedDisk(image, sizeMiB, token);
    }

    /// <summary>Reads an exact range of 512-byte sectors from an open image.</summary>
    /// <param name="stream">Readable file stream.</param>
    /// <param name="lba">Starting block.</param>
    /// <param name="count">Number of complete sectors.</param>
    /// <returns>Read sector bytes.</returns>
    public static byte[] ReadSectors(FileStream stream, long lba, int count)
    {
        long offset = checked(lba * SectorSize);
        int length = checked(count * SectorSize);
        if (lba < 0 || count <= 0 || offset > stream.Length - length) throw new IOException("Sector range is outside the image.");
        byte[] data = new byte[length];
        stream.Position = offset;
        stream.ReadExactly(data);
        return data;
    }
}
