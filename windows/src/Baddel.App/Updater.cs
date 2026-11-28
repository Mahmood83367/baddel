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
    public static string? Install(string packageFile, InstallablePackage package, UpdateChannel channel) =>
        WhyNotInPlace() ?? Install(InstallFolder!, Directory, packageFile, package, channel, Program.Version, start: true);

    /// <summary>
    /// The same for any installation folder and updates folder. Only files that the
    /// installed <c>SHA256SUMS.txt</c> proves to be Baddel's are replaced; anything
    /// else in the folder is left exactly as it is, and a file in the way stops the
    /// update before it changes anything.
    /// </summary>
    public static string? Install(
        string folder, string updates, string packageFile, InstallablePackage package, UpdateChannel channel, string currentVersion, bool start)
    {
        var staged = PortableUpdate.Stage(packageFile, folder, updates, package);
        if (staged.Folder is null)
        {
            switch (staged.Refusal)
            {
                case "unfinishedUpdate":
                    return "An earlier update of this folder was interrupted and has not been undone yet. Restart Baddel, then try again.";
                case "foreignFile":
                    return $"The update was not installed, because Baddel cannot tell whether \"{staged.Conflict}\" in its folder is its own file: "
                        + "it is not an unchanged file of the installed version. Nothing was changed. Download the new version from the "
                        + "release page and extract it into a folder of its own.";
                case "notWritable":
                    return "Baddel cannot write to its own folder, so nothing was changed.";
                default:
                    UpdateState.Clear(updates);
                    return "The downloaded package did not pass its checks after unpacking, so it was deleted. Nothing was installed.";
            }
        }
        var state = UpdateState.For(package, UpdateStage.Installing, currentVersion, channel);
        state.Save(updates);
        if (!PortableUpdate.Swap(folder, updates))
        {
            // Swap puts back whatever it had moved before it reports failure.
            PortableUpdate.Undo(folder, updates);
            (state with { Stage = UpdateStage.Verified }).Save(updates);
            return "Baddel's files could not be replaced (is one of them open in another program?). The previous version is in place.";
        }
        var executable = Path.Combine(folder, "Baddel.exe");
        if (!Starts(executable, package.Version))
        {
            var restored = PortableUpdate.Undo(folder, updates);
            UpdateState.Clear(updates);
            return restored
                ? "The new version did not start, so the previous version was put back. Nothing else changed."
                : "The new version did not start, and the previous version could not be put back completely. "
                  + "Its files are kept in the folder whose name starts with .baddel-update- inside Baddel's folder; restart Baddel to try again.";
        }
        if (!start) return null;
        try
        {
            Process.Start(new ProcessStartInfo(executable, "--after-update") { UseShellExecute = false, WorkingDirectory = folder });
            return null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            var restored = PortableUpdate.Undo(folder, updates);
            UpdateState.Clear(updates);
            return restored
                ? "The new version could not be started, so the previous version was put back."
                : "The new version could not be started. Restart Baddel to put the previous version back.";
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
