// SPDX-License-Identifier: BSD-3-Clause
using System.Windows.Forms;
using System.Diagnostics;
using Cosmos.Installer.Host.Core;

namespace Cosmos.Installer.Host;

/// <summary>Native Windows Forms host setup for selecting and installing a CosmosOS ISO.</summary>
public partial class MainForm : Form
{
    private bool busy;
    private string? lastRunDirectory;

    /// <summary>Initializes the designer-authored form and default Windows QEMU paths.</summary>
    public MainForm()
    {
        InitializeComponent();
        string qemuFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "qemu");
        qemuText.Text = Path.Combine(qemuFolder, "qemu-system-x86_64.exe");
        codeText.Text = Path.Combine(qemuFolder, "share", "edk2-x86_64-code.fd");
        varsText.Text = Path.Combine(qemuFolder, "share", "edk2-i386-vars.fd");
        diskText.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "CosmosOS-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".raw");
        UpdateDiskMode();
    }

    /// <summary>Updates capacity controls when existing/new disk selection changes.</summary>
    /// <param name="sender">Radio button that changed.</param>
    /// <param name="e">Event arguments.</param>
    private void DiskModeChanged(object? sender, EventArgs e) => UpdateDiskMode();

    /// <summary>Enables size entry for new images or displays detected capacity for existing images.</summary>
    private void UpdateDiskMode()
    {
        sizeInput.Enabled = !busy && newDisk.Checked;
        sizeHint.Text = newDisk.Checked ? "512–2048 MiB (whole MiB)" : "Capacity detected from selected file";
        if (!newDisk.Checked) DetectExistingCapacity();
    }

    /// <summary>Attempts to display the size of an existing raw image without modifying it.</summary>
    private void DetectExistingCapacity()
    {
        try
        {
            sizeInput.Value = RawDisk.ReadSizeMiB(diskText.Text.Trim());
            sizeHint.Text = $"Detected capacity: {sizeInput.Value:N0} MiB";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            sizeHint.Text = "Choose a valid 512–2048 MiB raw image";
        }
    }

    /// <summary>Refreshes the detected size after editing the disk path.</summary>
    /// <param name="sender">Disk path field.</param>
    /// <param name="e">Event arguments.</param>
    private void DiskPathChanged(object? sender, EventArgs e)
    {
        if (existingDisk.Checked) DetectExistingCapacity();
    }

    /// <summary>Opens a file picker for the OS installation ISO.</summary>
    /// <param name="sender">Browse button.</param>
    /// <param name="e">Event arguments.</param>
    private void BrowseIso(object? sender, EventArgs e) => BrowseFile(isoText, "Select the CosmosOS installation ISO", "ISO images (*.iso)|*.iso");

    /// <summary>Opens the appropriate existing-image or new-image filename picker.</summary>
    /// <param name="sender">Disk browse button.</param>
    /// <param name="e">Event arguments.</param>
    private void BrowseDisk(object? sender, EventArgs e)
    {
        if (existingDisk.Checked)
        {
            BrowseFile(diskText, "Select a blank raw QEMU disk", "Raw disk images (*.raw;*.img)|*.raw;*.img");
            DetectExistingCapacity();
            return;
        }
        using var dialog = new SaveFileDialog {
            Title = "Choose a new virtual disk filename", Filter = "RAW image (*.raw)|*.raw|IMG image (*.img)|*.img",
            DefaultExt = "raw", AddExtension = true, OverwritePrompt = true, CheckPathExists = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) diskText.Text = dialog.FileName;
    }

    /// <summary>Opens a picker for the QEMU executable.</summary>
    /// <param name="sender">Browse button.</param>
    /// <param name="e">Event arguments.</param>
    private void BrowseQemu(object? sender, EventArgs e) => BrowseFile(qemuText, "Select qemu-system-x86_64.exe", "Executables (*.exe)|*.exe");

    /// <summary>Opens a picker for the UEFI code image.</summary>
    /// <param name="sender">Browse button.</param>
    /// <param name="e">Event arguments.</param>
    private void BrowseCode(object? sender, EventArgs e) => BrowseFile(codeText, "Select x64 UEFI code firmware", "Firmware (*.fd)|*.fd|All files (*.*)|*.*");

    /// <summary>Opens a picker for the UEFI variables template.</summary>
    /// <param name="sender">Browse button.</param>
    /// <param name="e">Event arguments.</param>
    private void BrowseVars(object? sender, EventArgs e) => BrowseFile(varsText, "Select UEFI variables template", "Firmware (*.fd)|*.fd|All files (*.*)|*.*");

    /// <summary>Copies a chosen existing filename to the appropriate input field.</summary>
    /// <param name="textBox">Destination path field.</param>
    /// <param name="title">Dialog title.</param>
    /// <param name="filter">Allowed file extensions.</param>
    private void BrowseFile(TextBox textBox, string title, string filter)
    {
        using var dialog = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(this) == DialogResult.OK) textBox.Text = dialog.FileName;
    }

    /// <summary>Builds and validates a snapshot of the selected input values.</summary>
    /// <returns>Normalized installation request.</returns>
    private InstallerRequest CreateRequest()
    {
        string run = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CosmosOS", "Installer", "Runs", $"run-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        string disk = RawDisk.ImagePath(diskText.Text.Trim());
        int capacity = existingDisk.Checked ? RawDisk.ReadSizeMiB(disk) : (int)sizeInput.Value;
        var request = new InstallerRequest(RawDisk.LocalPath(isoText.Text.Trim()), disk, existingDisk.Checked, capacity,
            RawDisk.LocalPath(qemuText.Text.Trim()), RawDisk.LocalPath(codeText.Text.Trim()), RawDisk.LocalPath(varsText.Text.Trim()), run);
        InstallationWorkflow.Validate(request);
        return request;
    }

    /// <summary>Confirms the exact target, runs host work in the background and reports the outcome.</summary>
    /// <param name="sender">Start installation button.</param>
    /// <param name="e">Event arguments.</param>
    private async void StartInstallation(object? sender, EventArgs e)
    {
        if (busy) return;
        InstallerRequest request;
        try { request = CreateRequest(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Check installation settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string action = request.UseExistingDisk
            ? "The entire existing image will be checked. Nonzero data is refused without writes."
            : "A new image will be created. Existing files will not be overwritten.";
        string details = $"Operating system:\n{request.IsoPath}\n\nVirtual disk:\n{request.DiskPath}\n\n" +
            $"Capacity: {request.SizeMiB:N0} MiB\n\n{action}\n\nPrepare disk and open QEMU?";
        if (MessageBox.Show(this, details, "Confirm installation target", MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        lastRunDirectory = request.RunDirectory;
        SetBusy(true);
        progressBar.Value = 0;
        statusText.Text = "Preparing selected disk…";
        var progress = new Progress<HostProgress>(ReportProgress);
        try
        {
            await Task.Run(() => InstallationWorkflow.RunAsync(request, progress));
            statusText.Text = "Both QEMU sessions ended. Confirm the installed shell booted successfully.";
            MessageBox.Show(this, "Both QEMU sessions ended. Check that the second session reached the installed CosmosOS shell.",
                "Installation workflow finished", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            statusText.Text = "Installation stopped. Any created disk and logs have been preserved.";
            MessageBox.Show(this, ex.Message, "Installation stopped", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            progressBar.Style = ProgressBarStyle.Continuous;
            SetBusy(false);
        }
    }

    /// <summary>Updates the host progress bar and status on the Windows Forms UI thread.</summary>
    /// <param name="progress">Latest host stage.</param>
    private void ReportProgress(HostProgress progress)
    {
        if (!busy) return;
        progressBar.Style = progress.WaitingForGuest ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        progressBar.Value = Math.Clamp(progress.Percent, 0, 100);
        statusText.Text = progress.Message;
    }

    /// <summary>Prevents changing installation inputs while a QEMU workflow is active.</summary>
    /// <param name="value">Whether the workflow is running.</param>
    private void SetBusy(bool value)
    {
        busy = value;
        foreach (Control control in new Control[] {
            isoText, diskText, qemuText, codeText, varsText, existingDisk, newDisk,
            isoBrowse, diskBrowse, qemuBrowse, codeBrowse, varsBrowse, installButton, closeButton })
            control.Enabled = !value;
        logsButton.Enabled = !value && lastRunDirectory != null && Directory.Exists(lastRunDirectory);
        UpdateDiskMode();
    }

    /// <summary>Opens the run folder containing serial logs and authorization data.</summary>
    /// <param name="sender">Logs button.</param>
    /// <param name="e">Event arguments.</param>
    private void OpenLogs(object? sender, EventArgs e)
    {
        if (lastRunDirectory == null || !Directory.Exists(lastRunDirectory)) return;
        try { Process.Start(new ProcessStartInfo(lastRunDirectory) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Unable to open log folder"); }
    }

    /// <summary>Closes the setup window when no installation is active.</summary>
    /// <param name="sender">Close button.</param>
    /// <param name="e">Event arguments.</param>
    private void CloseSetup(object? sender, EventArgs e) => Close();

    /// <summary>Prevents accidental host application shutdown while preparation or QEMU is active.</summary>
    /// <param name="e">Form closing event and cancellation state.</param>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (busy && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            MessageBox.Show(this, "Wait for disk preparation or close the active QEMU window first.",
                "Installation is running", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        base.OnFormClosing(e);
    }
}
