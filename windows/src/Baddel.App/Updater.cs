using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Baddel.Core;
using Baddel.Windows;

namespace Baddel.App;

/// <summary>
/// Installing an update on Windows. Baddel for Windows is a portable folder, so an
/// update replaces the files of that folder and nothing else: no installer runs,
/// nothing is written to the registry, and no administrator right is asked for.
/// Settings live in <c>%APPDATA%\Baddel</c> and are not touched.
///
/// The ZIP is not Authenticode-signed, so Windows cannot say who published it.
/// It is therefore only installed when an update manifest signed with a key
/// compiled into this app names exactly that file (see <see cref="UpdateOffer"/>).
/// </summary>
internal static class WindowsUpdater
{
    public const string Arch = "x64";

    public static string Directory => Path.Combine(AppSettings.Directory, "Updates");

    public static string? InstallFolder => Path.GetDirectoryName(Environment.ProcessPath);

    public static string OsVersion => Environment.OSVersion.Version.ToString(3);

    /// <summary>
    /// What this copy is updated with: an installed copy (the installer's uninstaller is in
    /// its folder) with the installer of the new version; a portable copy with the ZIP,
    /// whose files replace its own.
    /// </summary>
    public static UpdatePackageKind Kind =>
        InstallFolder is { } folder && WindowsInstall.IsInstalledCopy(folder) ? UpdatePackageKind.WindowsSetup : UpdatePackageKind.WindowsPortable;

    public static UpdateFlow Flow(IUpdateTransport transport) =>
        new(transport, UpdateTrust.Keys, Program.Version, Directory);

    /// <summary>
    /// Whether an update replaces this copy's own files itself (a portable copy, from the
    /// ZIP). An installed copy never does: its files are replaced by the new installer.
    /// </summary>
    public static bool ReplacesOwnFiles => Kind == UpdatePackageKind.WindowsPortable;

    /// <summary>Why this copy cannot install an update, or <c>null</c> if it can.</summary>
    public static string? WhyCannotInstall()
    {
        if (InstallFolder is not { } folder || !File.Exists(Path.Combine(folder, "Baddel.exe")))
        {
            return "This copy of Baddel is not running from its own folder, so it cannot replace itself.";
        }
        // An installed copy is updated by the new installer, which replaces its files itself.
        if (WindowsInstall.IsInstalledCopy(folder)) return null;
        if (DirectorySwap.ReadChecksums(folder) is null)
        {
            return "The file SHA256SUMS.txt that came with Baddel is not next to it, so Baddel cannot tell its own files "
                + "from others in this folder and does not replace anything here.";
        }
        return PortableUpdate.CanWrite(folder) ? null : "Baddel cannot write to its own folder, so it cannot replace itself there.";
    }

    public static string Describe(PreparedUpdate prepared) => prepared.Failure switch
    {
        UpdateFailure.Network => "The update could not be downloaded. Check your connection and try again.",
        UpdateFailure.Manifest =>
            $"The update was refused: {UpdateOffer.Describe(prepared.ManifestFailure ?? ManifestFailure.Malformed)}.",
        UpdateFailure.PackageMismatch => "The download is not the file this release describes, so it was deleted.",
        UpdateFailure.Storage => "The download could not be saved.",
        _ => "The update was cancelled.",
    };

    /// <summary>
    /// Replaces this installation with the verified package and starts the new
    /// version. Returns <c>null</c> when the new version is starting (the caller
    /// then exits), or what went wrong, with the previous version back in place.
    /// </summary>
    public static string? Install(string packageFile, InstallablePackage package, UpdateChannel channel)
    {
        if (WhyCannotInstall() is { } obstacle) return obstacle;
        // An installed copy is only ever updated by its installer, and a portable copy only
        // by the ZIP: an installed copy never overwrites its own program files.
        if (package.Kind != Kind)
        {
            return "This update is not the kind of package this copy of Baddel is updated with, so nothing was installed.";
        }
        if (package.Kind != UpdatePackageKind.WindowsSetup)
        {
            return PortableInstaller.Install(InstallFolder!, Directory, packageFile, package, channel, Program.Version, start: true);
        }
        // The installer checked against the release once more right before it runs.
        if (!UpdateFile.Matches(packageFile, package))
        {
            UpdateState.Clear(Directory);
            try
            {
                File.Delete(packageFile);
            }
            catch (IOException)
            {
            }
            return "The downloaded installer is not the file this release describes, so it was deleted. Nothing was installed.";
        }
        UpdateState.For(package, UpdateStage.Installing, Program.Version, channel).Save(Directory);
        try
        {
            // Per-user and silent apart from its progress window: it asks nothing more, needs
            // no administrator right, closes this Baddel, and starts the new one when it is
            // done; if it fails it puts the old files back and starts this version again.
            var info = new ProcessStartInfo(packageFile) { UseShellExecute = false };
            foreach (var argument in new[] { "/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CURRENTUSER", "/CLOSEAPPLICATIONS", "/RELAUNCH" })
            {
                info.ArgumentList.Add(argument);
            }
            Process.Start(info)?.Dispose();
            return null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            UpdateState.For(package, UpdateStage.Verified, Program.Version, channel).Save(Directory);
            return "The installer could not be started. Nothing was changed.";
        }
    }
}

/// <summary>Shows a download's progress, with a Cancel button.</summary>
internal sealed class UpdateProgressForm : Form
{
    private readonly ProgressBar bar = new() { Width = 360, Minimum = 0, Maximum = 1000 };
    private readonly Label label = new() { AutoSize = true };
    private readonly CancellationTokenSource source = new();
    private bool finished;

    public UpdateProgressForm(string version)
    {
        Text = "Baddel";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        label.Text = $"Downloading Baddel {version}…";
        var cancel = new Button { Text = "Cancel", AutoSize = true };
        cancel.Click += (_, _) => Close();
        var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
        panel.Controls.Add(label);
        panel.Controls.Add(bar);
        panel.Controls.Add(cancel);
        Controls.Add(panel);

        Reporter = new Progress<(long Received, long Total)>(update =>
        {
            if (IsDisposed || finished || update.Total <= 0) return;
            bar.Value = (int)Math.Clamp(update.Received * 1000 / update.Total, 0, 1000);
            label.Text = $"Downloading Baddel {version}: {update.Received / 1048576.0:0.0} of {update.Total / 1048576.0:0.0} MB";
        });
        FormClosing += (_, _) =>
        {
            if (!finished) source.Cancel();
        };
    }

    public IProgress<(long Received, long Total)> Reporter { get; }

    public CancellationToken Cancellation => source.Token;

    /// <summary>The download ended by itself; closing now is not a cancellation.</summary>
    public void Finish()
    {
        finished = true;
        if (!IsDisposed) Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) source.Dispose();
        base.Dispose(disposing);
    }
}
