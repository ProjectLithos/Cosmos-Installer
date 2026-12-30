// SPDX-License-Identifier: BSD-3-Clause
using System.Windows.Forms;
namespace Cosmos.Installer.Host;

/// <summary>Native Windows Forms entry point.</summary>
internal static class Program
{
    /// <summary>Initializes Windows Forms and opens the host setup window.</summary>
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
