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

    public static UpdateFlow Flow(IUpdateTransport transport) =>
        new(transport, UpdateManifest.TrustedKeys, Program.Version, Directory);

    /// <summary>Why this copy cannot be replaced where it is, or <c>null</c> if it can.</summary>
    public static string? WhyNotInPlace()
    {
        if (InstallFolder is not { } folder || !File.Exists(Path.Combine(folder, "Baddel.exe")))
        {
            return "This copy of Baddel is not running from its own folder, so it cannot replace itself.";
        }
        try
        {
            var probe = Path.Combine(folder, ".baddel-write-check");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "Baddel cannot write to its own folder, so it cannot replace itself there.";
        }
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
    public static string? Install(string packageFile, InstallablePackage package)
    {
        if (WhyNotInPlace() is { } obstacle) return obstacle;
        var folder = InstallFolder!;
        var work = Path.Combine(folder, PortableUpdate.WorkFolderName);
        var staged = PortableUpdate.Stage(packageFile, work, package);
        if (staged is null || !File.Exists(Path.Combine(staged, "Baddel.exe")))
        {
            PortableUpdate.DeleteFolder(work);
            UpdateState.Clear(Directory);
            return "The downloaded package did not pass its checks after unpacking, so it was deleted. Nothing was installed.";
        }
        var state = new UpdateState(package.Version, package.FileName, UpdateStage.Installing, Program.Version);
        state.Save(Directory);
        if (!PortableUpdate.Swap(folder, work))
        {
            PortableUpdate.DeleteFolder(work);
            (state with { Stage = UpdateStage.Verified }).Save(Directory);
            return "Baddel's files could not be replaced (is the folder open in another program?). Nothing was changed.";
        }
        var executable = Path.Combine(folder, "Baddel.exe");
        if (!Starts(executable, package.Version))
        {
            var restored = PortableUpdate.Undo(folder, work);
            UpdateState.Clear(Directory);
            return restored
                ? "The new version did not start, so the previous version was put back. Nothing else changed."
                : "The new version did not start, and the previous version could not be put back completely. "
                  + "Download Baddel again from the release page and extract it over this folder.";
        }
        try
        {
            Process.Start(new ProcessStartInfo(executable, "--after-update") { UseShellExecute = false, WorkingDirectory = folder });
            return null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            var restored = PortableUpdate.Undo(folder, work);
            UpdateState.Clear(Directory);
            return restored
                ? "The new version could not be started, so the previous version was put back."
                : "The new version could not be started. Download Baddel again from the release page.";
        }
    }

    /// <summary>Runs the new executable in its probe mode: it must start and report the expected version.</summary>
    private static bool Starts(string executable, string version)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(executable, "--update-probe " + version)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null) return false;
            if (!process.WaitForExit(30_000))
            {
                process.Kill();
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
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
