using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Baddel.Core;

namespace Baddel.Linux;

/// <summary>How this copy of Baddel got onto the computer, which decides who may replace it.</summary>
public enum LinuxInstallKind
{
    /// <summary>Installed from the .deb: the files belong to the package manager.</summary>
    Deb,
    /// <summary>Installed by <c>install.sh</c> into <c>~/.local/opt/baddel</c>.</summary>
    UserInstall,
    /// <summary>Run from an unpacked folder, or built from source.</summary>
    Folder,
}

/// <summary>
/// <c>baddel --update</c>. What it may do depends on who owns the installed files:
///
/// - A Debian package belongs to the package manager. Baddel downloads and verifies
///   the new <c>.deb</c> and prints the command to install it; it never runs the
///   package manager and never asks for root.
/// - A per-user installation belongs to <c>install.sh</c>. Baddel unpacks the
///   verified archive and runs the new version's own <c>install.sh</c>, keeping a
///   copy of the old files until the new version has answered.
/// - A copy run from a folder is not replaced; the release page is shown.
///
/// Linux packages carry no publisher signature the system checks, so a download is
/// only accepted when a signed update manifest names exactly that file.
/// </summary>
public static class LinuxUpdater
{
    public const string DebProgramPath = "/opt/baddel/baddel";

    /// <summary>The updater's own folder: <c>$XDG_STATE_HOME/baddel/updates</c>, or the one named by <c>BADDEL_UPDATES_DIR</c>.</summary>
    public static string Directory =>
        Environment.GetEnvironmentVariable("BADDEL_UPDATES_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(
                Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } state
                    ? state
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state"),
                "baddel", "updates");

    public static string UserInstallFolder(string home) => Path.Combine(home, ".local", "opt", "baddel");

    public static LinuxInstallKind Kind(string? programPath, string home, bool dpkgOwnsBaddel)
    {
        if (programPath is null) return LinuxInstallKind.Folder;
        var user = UserInstallFolder(home);
        if (programPath == Path.Combine(user, "baddel") && File.Exists(Path.Combine(user, ".baddel-user-install")))
        {
            return LinuxInstallKind.UserInstall;
        }
        return programPath == DebProgramPath && dpkgOwnsBaddel ? LinuxInstallKind.Deb : LinuxInstallKind.Folder;
    }

    public static int Run(string[] arguments, string version)
    {
        var channel = UpdateCheck.ParseChannel(arguments.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))) ?? UpdateChannel.Stable;
        var assumeYes = arguments.Contains("--yes");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var kind = Kind(Environment.ProcessPath, home, File.Exists("/var/lib/dpkg/info/baddel.list"));
        var packageKind = kind == LinuxInstallKind.Deb ? UpdatePackageKind.LinuxDeb : UpdatePackageKind.LinuxArchive;

        using var transport = new HttpUpdateTransport(version);
        var flow = new UpdateFlow(transport, UpdateManifest.TrustedKeys, version, Directory);
        var offer = flow.OfferAsync(channel, packageKind).GetAwaiter().GetResult();
        if (offer is null)
        {
            Console.Error.WriteLine("The release list could not be read. Check your connection and try again.");
            return 1;
        }
        if (offer.Kind == UpdateOfferKind.UpToDate)
        {
            Console.WriteLine(offer.Latest is null
                ? $"There is no release on the {channel.ToString().ToLowerInvariant()} channel yet. You have {version}."
                : $"Baddel is up to date. You have {version}; the newest is {offer.Latest}.");
            return 0;
        }
        Console.WriteLine($"Baddel {offer.Latest} is available. You have {version}.");
        var obstacle = offer.Kind == UpdateOfferKind.ManualOnly
            ? UpdateOffer.Describe(offer.Reason)
            : kind == LinuxInstallKind.Folder
                ? "This copy runs from a folder that Baddel did not install, so it is not replaced."
                : null;
        if (obstacle is not null || offer.Package is not { } package)
        {
            Console.WriteLine(obstacle);
            Console.WriteLine($"Download it from: {offer.ReleasePage}");
            return 0;
        }

        if (!assumeYes)
        {
            Console.Write($"Download and verify Baddel {package.Version} now? [y/N] ");
            if (Console.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes")) return 0;
        }
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        var prepared = flow.PrepareAsync(package, channel, "x64", Environment.OSVersion.Version.ToString(2), null, cancel.Token).GetAwaiter().GetResult();
        if (prepared.Failure is { } failure)
        {
            Console.Error.WriteLine(failure switch
            {
                UpdateFailure.Cancelled => "Cancelled. Nothing was installed.",
                UpdateFailure.Network => "The update could not be downloaded. Nothing was installed.",
                UpdateFailure.Manifest => $"The update was refused: {UpdateOffer.Describe(prepared.ManifestFailure ?? ManifestFailure.Malformed)}. Nothing was installed.",
                UpdateFailure.PackageMismatch => "The download is not the file this release describes, so it was deleted. Nothing was installed.",
                _ => "The download could not be saved. Nothing was installed.",
            });
            return 1;
        }
        Console.WriteLine($"Downloaded and verified: {prepared.File}");

        if (kind == LinuxInstallKind.Deb)
        {
            // The package manager owns the installed files; it installs the update.
            Console.WriteLine("This Baddel was installed from a .deb. Install the update with your package manager:");
            Console.WriteLine($"  sudo apt install {prepared.File}");
            Console.WriteLine("Baddel does not run that for you. Your settings are kept.");
            return 0;
        }

        if (!assumeYes)
        {
            Console.Write($"Install it now into {UserInstallFolder(home)}? A running Baddel is stopped. [y/N] ");
            if (Console.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes")) return 0;
        }
        var staged = PortableUpdate.Stage(prepared.File!, Path.Combine(Directory, "work"), package);
        if (staged is null)
        {
            UpdateState.Clear(Directory);
            Console.Error.WriteLine("The package did not pass its checks after unpacking, so it was deleted. Nothing was installed.");
            return 1;
        }
        new UpdateState(package.Version, package.FileName, UpdateStage.Installing, version).Save(Directory);
        var error = ApplyUserInstall(staged, home, package.Version, Path.Combine(Directory, "previous"));
        UpdateState.Clear(Directory);
        if (error is not null)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        Console.WriteLine($"Baddel {package.Version} is installed. Your settings and Start at login are unchanged.");
        Console.WriteLine("If Baddel was running it was stopped; start it again with: baddel");
        return 0;
    }

    /// <summary>
    /// Runs the new version's <c>install.sh</c> for the per-user installation under
    /// <paramref name="home"/>, after copying the installed files aside. If the
    /// installer fails, or the installed program does not report the expected
    /// version, the copy is put back. Returns <c>null</c> on success.
    /// </summary>
    public static string? ApplyUserInstall(string stagedFolder, string home, string version, string backupFolder)
    {
        var target = UserInstallFolder(home);
        var installer = Path.Combine(stagedFolder, "install.sh");
        if (!File.Exists(installer) || !File.Exists(Path.Combine(stagedFolder, "baddel")))
        {
            return "The package is not a Baddel archive with an installer. Nothing was changed.";
        }
        if (!File.Exists(Path.Combine(target, ".baddel-user-install")) || new DirectoryInfo(target).LinkTarget is not null)
        {
            return $"{target} is not an installation made by install.sh. Nothing was changed.";
        }
        try
        {
            PortableUpdate.DeleteFolder(backupFolder);
            CopyTree(target, backupFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "The installed version could not be copied aside first. Nothing was changed.";
        }

        var installed = RunTool("/bin/sh", new[] { installer }, home, out _) == 0;
        var reported = string.Empty;
        if (installed) RunTool(Path.Combine(target, "baddel"), new[] { "--version" }, home, out reported);
        if (installed && reported.Split('\n')[0].Split(' ').ElementAtOrDefault(1) == version)
        {
            PortableUpdate.DeleteFolder(backupFolder);
            return null;
        }
        try
        {
            // Put the copy back, file by file over what the installer left.
            foreach (var entry in System.IO.Directory.EnumerateFileSystemEntries(target).ToList())
            {
                if (System.IO.Directory.Exists(entry)) System.IO.Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
            CopyTree(backupFolder, target);
            PortableUpdate.DeleteFolder(backupFolder);
            return "The new version did not install or did not start, so the previous version was put back.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"The new version did not install, and the previous version could not be put back. A copy of it is in {backupFolder}.";
        }
    }

    private static void CopyTree(string from, string to)
    {
        System.IO.Directory.CreateDirectory(to);
        foreach (var file in System.IO.Directory.GetFiles(from))
        {
            // A link is never followed out of the folder.
            if (new FileInfo(file).LinkTarget is not null) continue;
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var folder in System.IO.Directory.GetDirectories(from))
        {
            if (new DirectoryInfo(folder).LinkTarget is not null) continue;
            CopyTree(folder, Path.Combine(to, Path.GetFileName(folder)));
        }
    }

    private static int RunTool(string program, IEnumerable<string> arguments, string home, out string output)
    {
        output = string.Empty;
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            start.Environment["HOME"] = home;
            using var process = Process.Start(start);
            if (process is null) return -1;
            var errors = process.StandardError.ReadToEndAsync();
            output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(60_000))
            {
                process.Kill();
                return -1;
            }
            errors.Wait(1000);
            return process.ExitCode;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return -1;
        }
    }
}
