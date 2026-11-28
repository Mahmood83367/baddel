using System;
using System.Diagnostics;
using System.IO;
using Baddel.Core;

namespace Baddel.Windows;

/// <summary>
/// Replaces a portable Baddel folder with a verified package, with the previous
/// version put back if the new one does not start. The decisions about which
/// files may be touched are in <see cref="PortableUpdate"/> and
/// <see cref="DirectorySwap"/>; this adds the steps that need a real program:
/// asking the new executable whether it starts, and starting it.
/// </summary>
public static class PortableInstaller
{
    /// <summary>
    /// Updates the installation in <paramref name="folder"/>. Only files that the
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
