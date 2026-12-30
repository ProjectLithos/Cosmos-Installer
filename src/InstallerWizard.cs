// SPDX-License-Identifier: BSD-3-Clause
using System;
using System.Collections.Generic;
using System.IO;
using Cosmos.Kernel.HAL.Devices.Storage;
using Cosmos.Kernel.System.Storage;

namespace DevKernel.Installer;

/// <summary>Interactive, text-mode installer for the prepared QEMU installation environment.</summary>
public static class InstallerWizard
{
    /// <summary>Prevents two wizard sessions from competing for the same installation.</summary>
    private static readonly object WizardGate = new();

    /// <summary>Detects an installation CD without touching disk contents.</summary>
    /// <returns>True when at least one optical source device is present.</returns>
    public static bool HasInstallationMedia()
    {
        foreach (IBlockDevice device in StorageManager.Devices)
        {
            if (device.Name.StartsWith("cdrom", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Reads the separate authorization image, never the destination disk's token.</summary>
    /// <returns>Unique validated authorization record, or null if no authorization media exists.</returns>
    /// <exception cref="IOException">Authorization data is malformed or multiple authorization images are attached.</exception>
    public static InstallerAuthorization? FindAuthorization()
    {
        InstallerAuthorization? authorization = null;
        foreach (IBlockDevice device in StorageManager.Devices)
        {
            if (!device.Name.StartsWith("sata", StringComparison.Ordinal) ||
                device.BlockSize != 512 || device.BlockCount != InstallerAuthorization.ImageBlocks)
            {
                continue;
            }
            byte[] sector = new byte[512];
            device.ReadBlock(0, 1, sector);
            InstallerAuthorization? candidate = InstallerAuthorization.Decode(sector);
            if (candidate == null)
            {
                continue;
            }
            if (authorization != null)
            {
                throw new IOException("Multiple authorization images attached.");
            }
            authorization = candidate;
        }
        return authorization;
    }

    /// <summary>Runs the installation wizard; all configuration steps are read-only until explicit confirmation.</summary>
    /// <param name="setKeyboard">Applies the chosen existing Gen3 keyboard layout to the running console.</param>
    /// <returns>Installed settings on success, or null on cancellation.</returns>
    /// <exception cref="IOException">Authorization, validation or installation fails.</exception>
    /// <param name="progress">Reports engine progress to the console and diagnostic log.</param>
    public static InstallerSettings? Run(Action<string> setKeyboard, Action<string> progress)
    {
        lock (WizardGate)
        {
            Console.WriteLine("========================================");
            Console.WriteLine("         COSMOSOS INSTALLER 0.4.0");
            Console.WriteLine("========================================");
            Console.WriteLine("1. Install CosmosOS (x64 UEFI)");
            Console.WriteLine("0. Exit to shell");
            if (ReadChoice(1) != 1)
            {
                return null;
            }
            InstallerAuthorization authorization = FindAuthorization() ??
                throw new IOException("No host authorization image. Launch using Run-Qemu.ps1 -Mode Install.");
            if (!HasInstallationMedia())
            {
                throw new IOException("No installation CD attached.");
            }

            Console.WriteLine();
            Console.WriteLine("Keyboard layout (English installer)");
            string[] keyboards = { "us", "gb", "de", "fr", "es", "tr", "dvorak" };
            string[] descriptions = { "US English", "UK English", "German", "French", "Spanish", "Turkish", "US Dvorak" };
            for (int i = 0; i < keyboards.Length; i++)
            {
                Console.WriteLine((i + 1) + ". " + descriptions[i]);
            }
            Console.WriteLine("0. Cancel");
            int keyboardChoice = ReadChoice(keyboards.Length);
            if (keyboardChoice == 0)
            {
                return null;
            }
            string keyboard = keyboards[keyboardChoice - 1];
            setKeyboard(keyboard);
            Console.WriteLine("Keyboard layout set for this session.");
            Console.WriteLine();

            Console.WriteLine("Select installation disk:");
            var eligible = new List<IBlockDevice>();
            foreach (IBlockDevice device in StorageManager.Devices)
            {
                if (device.Name.StartsWith("cdrom", StringComparison.Ordinal) ||
                    (device.BlockSize == 512 && device.BlockCount == InstallerAuthorization.ImageBlocks))
                {
                    continue;
                }
                Console.Write(device.Name + " - " + (device.BlockSize == 512 ? (device.BlockCount / 2048) + " MiB" : "unsupported sector size"));
                if (device.BlockSize != 512 || device.BlockCount != authorization.Blocks)
                {
                    Console.WriteLine(" [not authorized]");
                    continue;
                }
                try
                {
                    UefiInstaller.CheckTarget(device.Name, authorization.Token);
                    eligible.Add(device);
                    Console.WriteLine(" [select " + eligible.Count + "]");
                }
                catch (IOException)
                {
                    Console.WriteLine(" [unavailable: authorization, partitions or mount check failed]");
                }
            }
            if (eligible.Count == 0)
            {
                throw new IOException("No eligible destination. Existing partitions and unmarked disks are not modified.");
            }
            if (eligible.Count != 1)
            {
                throw new IOException("Ambiguous authorization: multiple targets match the same token.");
            }
            Console.WriteLine("0. Cancel");
            int diskChoice = ReadChoice(eligible.Count);
            if (diskChoice == 0)
            {
                return null;
            }
            IBlockDevice selected = eligible[diskChoice - 1];
            Console.WriteLine();
            Console.WriteLine("Partition layout:");
            Console.WriteLine("1. Use entire disk: FAT32 boot/system partition");
            int maximumSplit = InstallerPlan.MaximumSplitSystemMiB(selected.BlockCount);
            bool canSplit = maximumSplit > 0;
            if (canSplit)
            {
                Console.WriteLine("2. FAT32 boot/system + separate FAT32 data partition");
            }
            Console.WriteLine("Existing partitions / other filesystems: not supported yet.");
            Console.WriteLine("0. Cancel");
            int layout = ReadChoice(canSplit ? 2 : 1);
            if (layout == 0)
            {
                return null;
            }
            int systemMiB = 0;
            if (layout == 2)
            {
                int max = maximumSplit;
                int suggested = InstallerPlan.SuggestedSplitSystemMiB(selected.BlockCount);
                while (true)
                {
                    Console.WriteLine("System partition size in MiB (384-" + max + ", Enter = " + suggested + ", 0 cancels):");
                    string? input = Console.ReadLine();
                    if (input == null || input.Trim() == "0")
                    {
                        return null;
                    }
                    if (input.Trim().Length == 0)
                    {
                        systemMiB = suggested;
                        break;
                    }
                    if (int.TryParse(input.Trim(), out systemMiB) && systemMiB >= 384 && systemMiB <= max)
                    {
                        break;
                    }
                    Console.WriteLine("Invalid size. Both partitions must have at least 384 MiB.");
                }
            }
            var plan = new InstallerPlan(selected.BlockCount, systemMiB);
            InstallerGpt.ValidatePlan(selected, plan);
            Console.WriteLine();
            Console.WriteLine("Preferred language / region (saved preference; UI remains English):");
            string[] languages = { "en-US", "en-GB", "de-DE", "fr-FR", "es-ES", "tr-TR" };
            string[] languageLabels = { "English (US)", "English (UK)", "German", "French", "Spanish", "Turkish" };
            string? language = ChoosePreference(languages, languageLabels);
            if (language == null)
            {
                return null;
            }
            Console.WriteLine();
            Console.WriteLine("Preferred time zone (saved preference; clock remains unchanged):");
            string[] zones = { "UTC", "Europe/London", "Europe/Berlin", "Europe/Paris", "Europe/Madrid",
                "Europe/Istanbul", "America/New_York", "America/Chicago", "America/Denver", "America/Los_Angeles",
                "Asia/Kolkata", "Asia/Shanghai", "Asia/Manila", "Asia/Tokyo", "Australia/Sydney" };
            string? timeZone = ChoosePreference(zones, zones);
            if (timeZone == null)
            {
                return null;
            }
            Console.WriteLine();
            InstallerSettings settings;
            while (true)
            {
                Console.WriteLine("Computer name (Enter = cosmos, 0 = cancel):");
                string? name = Console.ReadLine();
                if (name == null || name.Trim() == "0")
                {
                    return null;
                }
                name = name.Trim();
                if (name.Length == 0)
                {
                    name = "cosmos";
                }
                if (InstallerSettings.IsName(name))
                {
                    settings = new InstallerSettings(keyboard, name, language, timeZone);
                    break;
                }
                Console.WriteLine("Use 1-24 ASCII letters, digits and internal hyphens.");
            }
            Console.WriteLine();
            Console.WriteLine("Review installation:");
            Console.WriteLine("Target: " + selected.Name + " (" + (selected.BlockCount / 2048) + " MiB)");
            Console.WriteLine("Boot/system ESP: " + DescribeSize(plan.EspBlocks) + " (FAT32)");
            if (plan.HasData)
            {
                Console.WriteLine("Data: " + DescribeSize(plan.DataBlocks) + " (FAT32)");
            }
            Console.WriteLine("Partition map: GPT / UEFI x64; " + (plan.HasData ? "2 partitions" : "1 partition"));
            Console.WriteLine("Reserved/alignment space: " + DescribeSize(plan.DiskBlocks - plan.EspBlocks - plan.DataBlocks));
            Console.WriteLine("Keyboard: " + settings.Keyboard);
            Console.WriteLine("Computer name (shell prompt): " + settings.Name);
            Console.WriteLine("Preferred language: " + settings.Language + " (saved only)");
            Console.WriteLine("Preferred time zone: " + settings.TimeZone + " (saved only)");
            Console.WriteLine("WARNING: selected disk will be partitioned and formatted.");
            Console.WriteLine("Type INSTALL " + selected.Name + " exactly to confirm, or press Enter to cancel:");
            if (!InstallerPlan.IsConfirmed(Console.ReadLine(), selected.Name))
            {
                Console.WriteLine("Installation cancelled; no disk writes.");
                return null;
            }

            InstallerAuthorization? current = FindAuthorization();
            if (current == null || current.Token != authorization.Token || current.Blocks != authorization.Blocks)
            {
                throw new IOException("Authorization changed before installation.");
            }
            bool present = false;
            foreach (IBlockDevice device in StorageManager.Devices)
            {
                if (ReferenceEquals(device, selected))
                {
                    present = true;
                }
            }
            if (!present || selected.BlockCount != plan.DiskBlocks)
            {
                throw new IOException("Selected disk changed before installation.");
            }
            UefiInstaller.Install(selected.Name, authorization.Token, systemMiB, settings, progress);
            Console.WriteLine("Installation complete. Close QEMU and boot again without the installation media.");
            return settings;
        }
    }

    /// <summary>Displays a numbered list of regional preferences and returns the selected identifier.</summary>
    /// <param name="values">Persisted identifiers in display order.</param>
    /// <param name="labels">Human-readable descriptions matching the identifiers.</param>
    /// <returns>Selected identifier, or null when cancelled.</returns>
    private static string? ChoosePreference(string[] values, string[] labels)
    {
        for (int i = 0; i < values.Length; i++)
        {
            Console.WriteLine((i + 1) + ". " + labels[i]);
        }
        Console.WriteLine("0. Cancel");
        int choice = ReadChoice(values.Length);
        return choice == 0 ? null : values[choice - 1];
    }

    /// <summary>Formats a sector count as whole MiB followed by the remaining KiB and exact sector count.</summary>
    /// <param name="blocks">Count of 512-byte logical blocks.</param>
    /// <returns>Readable capacity and exact sector count.</returns>
    private static string DescribeSize(ulong blocks)
    {
        return (blocks / 2048) + " MiB + " + ((blocks % 2048) / 2) + " KiB" +
            (blocks % 2 == 0 ? "" : " + 512 B") + " (" + blocks + " sectors)";
    }

    /// <summary>Reads a numbered menu choice, with zero or end of input cancelling the operation.</summary>
    /// <param name="maximum">Highest accepted menu number.</param>
    /// <returns>A number from zero through the maximum.</returns>
    private static int ReadChoice(int maximum)
    {
        while (true)
        {
            Console.Write("Choice: ");
            string? input = Console.ReadLine();
            if (input == null)
            {
                return 0;
            }
            if (int.TryParse(input.Trim(), out int choice) && choice >= 0 && choice <= maximum)
            {
                return choice;
            }
            Console.WriteLine("Enter a listed number, or 0 to cancel.");
        }
    }
}
