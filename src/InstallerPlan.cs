// SPDX-License-Identifier: BSD-3-Clause
using System;
using System.IO;
using System.Globalization;
using System.Text;

namespace DevKernel.Installer;

/// <summary>Validated layout for a FAT32 boot/system partition and optional FAT32 data partition.</summary>
public sealed class InstallerPlan
{
    /// <summary>Minimum partition size in MiB, leaving room for FAT32 overhead and boot payload.</summary>
    public const int MinimumPartitionMiB = 384;
    /// <summary>Total disk logical block count.</summary>
    public ulong DiskBlocks { get; }
    /// <summary>Inclusive final logical block of the boot/system ESP.</summary>
    public ulong EspLast { get; }
    /// <summary>Number of logical blocks in the boot/system ESP.</summary>
    public ulong EspBlocks => EspLast - InstallerGpt.FirstPartitionLba + 1;
    /// <summary>True when a separate data partition is requested.</summary>
    public bool HasData { get; }
    /// <summary>First block of the optional data partition, or zero when absent.</summary>
    public ulong DataFirst => HasData ? EspLast + 1 : 0;
    /// <summary>Number of logical blocks in the optional data partition.</summary>
    public ulong DataBlocks => HasData ? DiskBlocks - 33 - DataFirst : 0;

    /// <summary>Calculates the largest whole-MiB ESP that leaves a valid data partition, or zero if splitting is impossible.</summary>
    /// <param name="blocks">Total disk logical block count.</param>
    /// <returns>Maximum system partition size in MiB, or zero for an unsupported split.</returns>
    public static int MaximumSplitSystemMiB(ulong blocks)
    {
        if (!InstallerGpt.IsSupportedGeometry(blocks, 512))
        {
            return 0;
        }
        ulong usable = InstallerGpt.GetPartitionBlocks(blocks);
        ulong minimum = (ulong)MinimumPartitionMiB * 2048;
        return usable >= 2 * minimum ? (int)((usable - minimum) / 2048) : 0;
    }

    /// <summary>Chooses a near-even split within the permitted whole-MiB range.</summary>
    /// <param name="blocks">Total disk logical block count.</param>
    /// <returns>Suggested size in MiB, or zero when splitting is impossible.</returns>
    public static int SuggestedSplitSystemMiB(ulong blocks)
    {
        int maximum = MaximumSplitSystemMiB(blocks);
        return maximum == 0 ? 0 : Math.Clamp((int)(InstallerGpt.GetPartitionBlocks(blocks) / 4096), MinimumPartitionMiB, maximum);
    }

    /// <summary>Requires the final destructive-action confirmation to explicitly name the selected disk.</summary>
    /// <param name="input">Text entered at the final review screen, or null on end of input.</param>
    /// <param name="deviceName">Exact selected device name.</param>
    /// <returns>True only for the requested confirmation phrase, ignoring case and outer whitespace.</returns>
    public static bool IsConfirmed(string? input, string deviceName) =>
        string.Equals(input?.Trim(), "INSTALL " + deviceName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Calculates the exact aligned layout before any writes; zero requests a single partition.</summary>
    /// <param name="blocks">Total disk logical block count.</param>
    /// <param name="systemMiB">Size of the ESP in whole MiB, or zero for all usable space.</param>
    /// <exception cref="IOException">The disk size or requested partition sizes are unsupported.</exception>
    public InstallerPlan(ulong blocks, int systemMiB)
    {
        DiskBlocks = blocks;
        ulong last = InstallerGpt.GetLastPartitionLba(blocks);
        if (systemMiB == 0)
        {
            EspLast = last;
            return;
        }
        if (systemMiB < MinimumPartitionMiB || systemMiB > MaximumSplitSystemMiB(blocks))
        {
            throw new IOException("Split requires both partitions to have at least 384 MiB.");
        }
        ulong end = InstallerGpt.FirstPartitionLba + (ulong)systemMiB * 2048 - 1;
        if (end >= last || last - end < (ulong)MinimumPartitionMiB * 2048)
        {
            throw new IOException("Data partition must also have at least 384 MiB.");
        }
        EspLast = end;
        HasData = true;
    }
}

/// <summary>Validated and serializable shell settings and saved regional preferences.</summary>
public sealed class InstallerSettings
{
    /// <summary>File name for the small, verified installed settings record.</summary>
    public const string FileName = "cosmos.cfg";
    /// <summary>Selected supported keyboard layout identifier.</summary>
    public string Keyboard { get; }
    /// <summary>Selected computer name used as the installed shell prompt.</summary>
    public string Name { get; }

    /// <summary>Maximum settings file size in bytes, including both supported record versions.</summary>
    public const int MaximumBytes = 128;
    /// <summary>Preferred language/region identifier; informational until Gen3 supports system localisation.</summary>
    public string Language { get; }
    /// <summary>Preferred IANA time zone identifier; informational until Gen3 supports system time zones.</summary>
    public string TimeZone { get; }

    /// <summary>Creates settings only when all selected values are supported.</summary>
    /// <param name="keyboard">Supported layout identifier.</param>
    /// <param name="name">ASCII name, 1 to 24 characters, letters, digits and internal hyphens only.</param>
    /// <param name="language">Preferred language and region, defaulting to US English.</param>
    /// <param name="timeZone">Preferred time zone identifier, defaulting to UTC.</param>
    /// <exception cref="IOException">An unsupported preference, layout or invalid name was supplied.</exception>
    public InstallerSettings(string keyboard, string name, string language = "en-US", string timeZone = "UTC")
    {
        if (!IsKeyboard(keyboard) || !IsName(name) || !IsLanguage(language) || !IsTimeZone(timeZone))
        {
            throw new IOException("Invalid keyboard, computer name, language or time zone.");
        }
        Keyboard = keyboard;
        Name = name;
        Language = language;
        TimeZone = timeZone;
    }

    /// <summary>Checks the supported Gen3 keyboard layout identifiers.</summary>
    /// <param name="value">Layout identifier.</param>
    /// <returns>True for an available layout.</returns>
    public static bool IsKeyboard(string value) =>
        value is "us" or "gb" or "de" or "fr" or "es" or "tr" or "dvorak";

    /// <summary>Checks the allowed saved language and region identifiers.</summary>
    /// <param name="value">Proposed language/region identifier.</param>
    /// <returns>True for a supported preference.</returns>
    public static bool IsLanguage(string value) =>
        value is "en-US" or "en-GB" or "de-DE" or "fr-FR" or "es-ES" or "tr-TR";

    /// <summary>Checks the bounded list of saved time zone preferences.</summary>
    /// <param name="value">Proposed time zone identifier.</param>
    /// <returns>True for an allowed preference; this does not apply time zone rules.</returns>
    public static bool IsTimeZone(string value) =>
        value is "UTC" or "Europe/London" or "Europe/Berlin" or "Europe/Paris" or "Europe/Madrid" or
            "Europe/Istanbul" or "America/New_York" or "America/Chicago" or "America/Denver" or
            "America/Los_Angeles" or "Asia/Kolkata" or "Asia/Shanghai" or "Asia/Manila" or
            "Asia/Tokyo" or "Australia/Sydney";

    /// <summary>Checks a computer name without allowing controls, separators or configuration injection.</summary>
    /// <param name="value">Proposed shell name.</param>
    /// <returns>True for a valid ASCII name.</returns>
    public static bool IsName(string value)
    {
        if (value.Length == 0 || value.Length > 24 || value[0] == '-' || value[^1] == '-')
        {
            return false;
        }
        foreach (char c in value)
        {
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-'))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Encodes the canonical V2 settings record as ASCII bytes.</summary>
    /// <returns>Settings record for the installed ESP.</returns>
    public byte[] Encode() => Encoding.ASCII.GetBytes("COSMOS-SETUP-V2\n" + Keyboard + "\n" + Name + "\n" + Language + "\n" + TimeZone + "\n");

    /// <summary>Parses the exact settings format and revalidates all values.</summary>
    /// <param name="bytes">Raw settings file read from the ESP.</param>
    /// <returns>Validated settings.</returns>
    /// <exception cref="IOException">The record is malformed or contains unsupported values.</exception>
    public static InstallerSettings Decode(byte[] bytes)
    {
        if (bytes.Length > MaximumBytes)
        {
            throw new IOException("Settings record too large.");
        }
        string[] lines = Encoding.ASCII.GetString(bytes).Split('\n');
        bool legacy = lines.Length == 4 && lines[0] == "COSMOS-SETUP-V1" && lines[3] == "";
        bool current = lines.Length == 6 && lines[0] == "COSMOS-SETUP-V2" && lines[5] == "";
        if (!legacy && !current)
        {
            throw new IOException("Invalid settings record.");
        }
        var settings = legacy ? new InstallerSettings(lines[1], lines[2]) :
            new InstallerSettings(lines[1], lines[2], lines[3], lines[4]);
        byte[] canonical = legacy ? Encoding.ASCII.GetBytes("COSMOS-SETUP-V1\n" + settings.Keyboard + "\n" + settings.Name + "\n") : settings.Encode();
        if (!bytes.AsSpan().SequenceEqual(canonical))
        {
            throw new IOException("Settings record is not canonical ASCII.");
        }
        return settings;
    }
}

/// <summary>Independent host-generated authorization record, carried on a separate 1 MiB image.</summary>
public sealed class InstallerAuthorization
{
    /// <summary>Exact capacity in logical sectors of the separate authorization device.</summary>
    public const ulong ImageBlocks = 2048;
    /// <summary>Target disk authorization token.</summary>
    public Guid Token { get; }
    /// <summary>Authorized target disk block count.</summary>
    public ulong Blocks { get; }

    /// <summary>Creates an authorization record after validating the token and capacity.</summary>
    /// <param name="token">Nonempty host-generated disk token.</param>
    /// <param name="blocks">Target disk capacity in 512-byte blocks.</param>
    /// <exception cref="IOException">The token or capacity is invalid.</exception>
    public InstallerAuthorization(Guid token, ulong blocks)
    {
        if (token == Guid.Empty || !InstallerGpt.IsSupportedGeometry(blocks, 512))
        {
            throw new IOException("Invalid installation authorization.");
        }
        Token = token;
        Blocks = blocks;
    }

    /// <summary>Parses a zero-padded, canonical authorization sector, or returns null for unrelated media.</summary>
    /// <param name="sector">Exactly one 512-byte sector from a separate candidate image.</param>
    /// <returns>Validated independent authorization or null if no matching signature.</returns>
    /// <exception cref="IOException">A recognized authorization record is malformed.</exception>
    public static InstallerAuthorization? Decode(byte[] sector)
    {
        const string prefix = "COSMOS-AUTH-V1:";
        if (sector.Length != 512)
        {
            throw new IOException("Invalid authorization sector size.");
        }
        string value = Encoding.ASCII.GetString(sector);
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }
        int end = value.IndexOf('\0');
        if (end < 0)
        {
            throw new IOException("Unterminated authorization record.");
        }
        string[] parts = value.Substring(0, end).Split(':');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[1], "N", out Guid token) || !ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong blocks))
        {
            throw new IOException("Invalid authorization record.");
        }
        var authorization = new InstallerAuthorization(token, blocks);
        string canonical = prefix + token.ToString("N") + ":" + blocks.ToString(CultureInfo.InvariantCulture);
        if (value.Substring(0, end) != canonical)
        {
            throw new IOException("Noncanonical authorization record.");
        }
        for (int i = end; i < sector.Length; i++)
        {
            if (sector[i] != 0)
            {
                throw new IOException("Invalid authorization padding.");
            }
        }
        return authorization;
    }
}
