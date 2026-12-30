// SPDX-License-Identifier: BSD-3-Clause
using System;
using System.IO;
using Cosmos.Kernel.System.Diagnostics;
using DevKernel.Installer;
using DevKernel.Shell;

namespace DevKernel.Commands;

/// <summary>Registers and handles the experimental DevKernel installation command.</summary>
internal static class InstallerCommands
{
    /// <summary>Registers installer and read-only preflight commands and their argument requirements with the shell.</summary>
    /// <param name="shell">Command shell receiving the installation command.</param>
    public static void Register(CommandShell shell)
    {
        shell.Register("Installation", new ShellCommand
        {
            Name = "install",
            Usage = "install [sata-device test-disk-token]",
            Description = "Start the CosmosOS installation wizard",
            MinArgs = 0,
            MaxArgs = 2,
            Execute = ExecuteInstall
        });
        shell.Register("Installation", new ShellCommand
        {
            Name = "installcheck",
            Usage = "installcheck <sata-device> <test-disk-token>",
            Description = "Check a marked test disk without writing to it",
            MinArgs = 2,
            MaxArgs = 2,
            Execute = ExecuteCheck
        });
    }

    /// <summary>Loads settings on an installed disk boot; installation media always returns to the normal shell.</summary>
    /// <param name="context">Primary DevKernel shell session before other virtual consoles open.</param>
    public static void Startup(ShellContext context)
    {
        try
        {
            if (InstallerWizard.HasInstallationMedia())
            {
                Console.WriteLine("Installation media detected. Type install when ready.");
                return;
            }
            string path = "/mnt/" + InstallerSettings.FileName;
            if (File.Exists(path))
            {
                using FileStream input = File.OpenRead(path);
                if (input.Length > InstallerSettings.MaximumBytes)
                {
                    throw new IOException("Installed settings file too large.");
                }
                byte[] settingsBytes = new byte[(int)input.Length];
                input.ReadExactly(settingsBytes);
                InstallerSettings settings = InstallerSettings.Decode(settingsBytes);
                context.Shell.Execute(context, "layout " + settings.Keyboard);
                context.Prompt = settings.Name;
                Console.WriteLine("Installed settings loaded: " + settings.Name + " (" + settings.Keyboard + ").");
                Console.WriteLine("Saved language preference: " + settings.Language + " (UI remains English).");
                Console.WriteLine("Saved time zone preference: " + settings.TimeZone + " (clock unchanged).");
            }
        }
        catch (Exception ex)
        {
            Terminal.Error("INSTALLER STARTUP: " + ex.Message);
        }
    }

    /// <summary>Invokes the wizard with the shell's own keyboard layout command.</summary>
    /// <param name="context">Current shell session.</param>
    private static void RunWizard(ShellContext context)
    {
        InstallerSettings? settings = InstallerWizard.Run(layout => context.Shell.Execute(context, "layout " + layout), ReportProgress);
        if (settings != null)
        {
            context.Prompt = settings.Name;
        }
    }

    /// <summary>Runs read-only target preflight and reports whether installation may be attempted.</summary>
    /// <param name="context">Current shell session context.</param>
    /// <param name="args">Target device name and authorization token.</param>
    private static void ExecuteCheck(ShellContext context, CommandArgs args)
    {
        if (!Guid.TryParseExact(args[1], "N", out Guid token))
        {
            args.PrintUsage();
            return;
        }
        try
        {
            ulong bytes = UefiInstaller.CheckTarget(args[0], token);
            Console.WriteLine("CHECK PASS: " + (bytes / 1048576) + " MiB target; no disk writes. ISO payload is checked during install.");
        }
        catch (Exception ex)
        {
            Terminal.Error("CHECK FAIL: " + ex.Message);
        }
    }

    /// <summary>Parses the installation token, runs the installer and reports any failure to the terminal.</summary>
    /// <param name="context">Shell session context; the installer does not modify its working directory.</param>
    /// <param name="args">Validated shell arguments containing the target device name and token.</param>
    private static void ExecuteInstall(ShellContext context, CommandArgs args)
    {
        if (args.Count == 0)
        {
            try
            {
                RunWizard(context);
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
            return;
        }
        if (args.Count != 2 || !Guid.TryParseExact(args[1], "N", out Guid token))
        {
            args.PrintUsage();
            return;
        }
        try
        {
            UefiInstaller.Install(args[0], token, ReportProgress);
        }
        catch (Exception ex)
        {
            ReportFailure(ex);
        }
    }
    /// <summary>Reports installer progress to the terminal and kernel diagnostic log.</summary>
    /// <param name="message">Progress or stage message to report.</param>
    private static void ReportProgress(string message)
    {
        int percentEnd = message.IndexOf('%');
        if (percentEnd > 0 && int.TryParse(message.Substring(0, percentEnd), out int percent) &&
            percent >= 0 && percent <= 100)
        {
            int filled = percent / 5;
            Console.WriteLine("[" + new string('#', filled) + new string('-', 20 - filled) + "] " + message);
        }
        else
        {
            Console.WriteLine(message);
        }
        Log.WriteString("[Installer] " + message + "\n");
    }

    /// <summary>Reports installation failure to the terminal and kernel diagnostic log.</summary>
    /// <param name="error">Exception describing the failed installation operation.</param>
    private static void ReportFailure(Exception error)
    {
        string message = "INSTALL FAIL: " + error.Message;
        Terminal.Error(message);
        Log.WriteString("[Installer] " + message + "\n");
    }
}
