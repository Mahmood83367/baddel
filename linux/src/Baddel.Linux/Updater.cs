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

    /// <summary>What this copy can do about an update: its kind, the package it takes, and an obstacle if any.</summary>
    public sealed record Situation(LinuxInstallKind Kind, UpdatePackageKind PackageKind, string Home);

    public static Situation Here()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var kind = Kind(Environment.ProcessPath, home, File.Exists("/var/lib/dpkg/info/baddel.list"));
        return new Situation(kind, kind == LinuxInstallKind.Deb ? UpdatePackageKind.LinuxDeb : UpdatePackageKind.LinuxArchive, home);
    }

    /// <summary>Why the offer cannot be installed from inside Baddel here, or null.</summary>
    public static string? Obstacle(UpdateOfferResult offer, Situation here) =>
        offer.Kind == UpdateOfferKind.ManualOnly
            ? UpdateOffer.Describe(offer.Reason)
            : here.Kind == LinuxInstallKind.Folder
                ? "This copy runs from a folder that Baddel did not install, so it is not replaced."
                : null;

    public static string Describe(PreparedUpdate prepared) => prepared.Failure switch
    {
        UpdateFailure.Cancelled => "Cancelled. Nothing was installed.",
        UpdateFailure.Network => "The update could not be downloaded. Nothing was installed.",
        UpdateFailure.Manifest => $"The update was refused: {UpdateOffer.Describe(prepared.ManifestFailure ?? ManifestFailure.Malformed)}. Nothing was installed.",
        UpdateFailure.PackageMismatch => "The download is not the file this release describes, so it was deleted. Nothing was installed.",
        _ => "The download could not be saved. Nothing was installed.",
    };

    /// <summary>The program that runs PackageKit's command-line client, if this system has it.</summary>
    public static string? PackageKit() => FindOnPath("pkcon");

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);

    /// <summary>
    /// Installs a verified, downloaded update in the way that belongs to this copy, and
    /// starts the new version if Baddel was running. Returns whether it is installed and
    /// what to tell the user.
    ///
    /// A per-user installation runs the new version's own install.sh, keeping a copy of the
    /// old one until the new one answers (see <see cref="ApplyUserInstall"/>). A .deb is
    /// handed to the package manager through PackageKit, whose own authorization dialog
    /// asks for the administrator's approval; Baddel never runs anything as root itself.
    /// Without PackageKit, the command to run is given instead.
    /// </summary>
    public static (bool Installed, string Message) InstallPrepared(
        PreparedUpdate prepared, InstallablePackage package, Situation here, UpdateChannel channel, string version)
    {
        var wasRunning = TriggerChannel.Send("ping");
        if (here.Kind == LinuxInstallKind.Deb)
        {
            var manual = $"Install it with your package manager:  sudo apt install {prepared.File}";
            if (PackageKit() is not { } pkcon)
            {
                return (false, "This Baddel was installed from a .deb, which your package manager owns, and PackageKit is not available here. " + manual);
            }
            var code = RunAttached(pkcon, "--noninteractive", "install-local", prepared.File!);
            if (code != 0) return (false, $"The package manager did not install it (PackageKit exit {code}). " + manual);
            UpdateState.Clear(Directory);
            return (true, $"Baddel {package.Version} was installed by your package manager." + Restart(wasRunning, "/usr/bin/baddel"));
        }

        var stagedParent = Path.Combine(Directory, StagedName);
        PortableUpdate.DeleteFolder(stagedParent);
        var staged = PortableUpdate.Unpack(prepared.File!, stagedParent, package);
        if (staged is null)
        {
            PortableUpdate.DeleteFolder(stagedParent);
            UpdateState.Clear(Directory);
            return (false, "The package did not pass its checks after unpacking, so it was deleted. Nothing was installed.");
        }
        // Written before anything is changed, so a later start knows what was going on.
        UpdateState.For(package, UpdateStage.Installing, version, channel).Save(Directory);
        var error = ApplyUserInstall(staged, here.Home, package.Version, Directory);
        if (error is not null) return (false, error);
        UpdateState.Clear(Directory);
        PortableUpdate.DeleteFolder(stagedParent);
        return (true, $"Baddel {package.Version} is installed. Your settings and Start at login are unchanged."
            + Restart(wasRunning, Path.Combine(UserInstallFolder(here.Home), "baddel")));
    }

    /// <summary>Starts the new Baddel when the old one was running (installing stopped it), detached from this process.</summary>
    private static string Restart(bool wasRunning, string program)
    {
        if (!wasRunning) return string.Empty;
        TriggerChannel.Send("quit");
        for (var attempt = 0; attempt < 30 && TriggerChannel.Send("ping"); attempt++) Thread.Sleep(100);
        try
        {
            var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
            const string script = "if command -v setsid >/dev/null 2>&1; then setsid -f \"$0\" >/dev/null 2>&1 </dev/null; else \"$0\" >/dev/null 2>&1 </dev/null & fi";
            foreach (var argument in new[] { "-c", script, program }) info.ArgumentList.Add(argument);
            using var process = Process.Start(info);
            process?.WaitForExit(5000);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return " Start it again from your applications menu.";
        }
        for (var attempt = 0; attempt < 50 && !TriggerChannel.Send("ping"); attempt++) Thread.Sleep(100);
        return TriggerChannel.Send("ping") ? " Baddel was started again." : " Start it again from your applications menu.";
    }

    /// <summary>Runs a program in this terminal (so PackageKit can ask for authorization there or in a dialog).</summary>
    private static int RunAttached(string program, params string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo(program) { UseShellExecute = false };
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
            using var process = Process.Start(info);
            if (process is null) return -1;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return -1;
        }
    }

    public static int Run(string[] arguments, string version)
    {
        var channel = UpdateCheck.ParseChannel(arguments.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))) ?? UpdateChannel.Stable;
        var assumeYes = arguments.Contains("--yes");
        var here = Here();

        if (here.Kind == LinuxInstallKind.UserInstall && !EnsurePrivate(Directory))
        {
            Console.Error.WriteLine($"{Directory} is not a private folder of yours, so Baddel does not keep an update there. Nothing was changed.");
            return 1;
        }
        // An update that was cut off earlier is dealt with before anything new starts.
        var (recovery, recovered) = Recover(here.Home, Directory);
        if (recovered is not null) Console.WriteLine(recovered);
        if (recovery == Recovery.Failed) return 1;

        using var transport = new HttpUpdateTransport(version);
        var flow = new UpdateFlow(transport, UpdateTrust.Keys, version, Directory);
        var offer = flow.OfferAsync(channel, here.PackageKind).GetAwaiter().GetResult();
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
        if (Obstacle(offer, here) is { } obstacle || offer.Package is not { } package)
        {
            Console.WriteLine(Obstacle(offer, here));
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
        if (prepared.Failure is not null)
        {
            Console.Error.WriteLine(Describe(prepared));
            return 1;
        }
        Console.WriteLine($"Downloaded and verified: {prepared.File}");

        if (!assumeYes)
        {
            Console.Write(here.Kind == LinuxInstallKind.Deb
                ? PackageKit() is null
                    ? "Show how to install it with your package manager? [y/N] "
                    : "Hand it to your package manager (PackageKit) now? Your system asks for an administrator's approval. [y/N] "
                : $"Install it now into {UserInstallFolder(here.Home)}? A running Baddel is restarted. [y/N] ");
            if (Console.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes")) return 0;
        }
        var (installed, message) = InstallPrepared(prepared, package, here, channel, version);
        (installed ? Console.Out : Console.Error).WriteLine(message);
        return installed ? 0 : 1;
    }

    public const string PreviousName = "previous";
    public const string PartialName = "previous.partial";
    public const string StagedName = "staged";
    private const string InstallMarker = ".baddel-user-install";

    public enum Recovery
    {
        Nothing,
        /// <summary>The interrupted update had in fact completed; its leftovers were removed.</summary>
        Finished,
        /// <summary>The previous version was put back.</summary>
        RolledBack,
        /// <summary>Somebody installed another version since; it and nothing else was kept.</summary>
        LeftAsIs,
        /// <summary>Could not be completed now; the copy of the previous version is kept for the next try.</summary>
        Failed,
    }

    private static bool IsRealFolder(string path) => System.IO.Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null;

    /// <summary>An installation as <c>install.sh</c> makes it: a real folder with its marker file.</summary>
    public static bool IsUserInstall(string target)
    {
        var marker = Path.Combine(target, InstallMarker);
        return IsRealFolder(target) && File.Exists(marker) && new FileInfo(marker).LinkTarget is null;
    }

    /// <summary>
    /// The updater's folder must be a real folder that only the current user can
    /// enter, the same rule as for the trigger socket's folder. It is created that
    /// way if it does not exist.
    /// </summary>
    private static bool EnsurePrivate(string directory)
    {
        try
        {
            if (!System.IO.Directory.Exists(directory) && !File.Exists(directory))
            {
                var parent = Path.GetDirectoryName(Path.GetFullPath(directory));
                if (parent is not null) System.IO.Directory.CreateDirectory(parent);
                System.IO.Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            return TriggerChannel.IsPrivateDirectory(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ReportedVersion(string target, string home)
    {
        var program = Path.Combine(target, "baddel");
        if (!File.Exists(program) || new FileInfo(program).LinkTarget is not null) return null;
        if (RunTool(program, new[] { "--version" }, home, out var output) != 0) return null;
        return output.Split('\n')[0].Split(' ').ElementAtOrDefault(1);
    }

    /// <summary>Whether every file of the unpacked package, except its installer and checksum list, is installed unchanged.</summary>
    private static bool HoldsPackage(string target, string stagedFolder, string relative = "")
    {
        var from = relative.Length == 0 ? stagedFolder : Path.Combine(stagedFolder, relative);
        foreach (var file in System.IO.Directory.GetFiles(from))
        {
            var name = Path.GetFileName(file);
            if (relative.Length == 0 && name is "install.sh" or "SHA256SUMS.txt") continue;
            var installed = Path.Combine(target, relative, name);
            if (!File.Exists(installed) || UpdateFile.Sha256(installed)?.Hex != UpdateFile.Sha256(file)?.Hex) return false;
        }
        foreach (var folder in System.IO.Directory.GetDirectories(from))
        {
            if (!HoldsPackage(target, stagedFolder, Path.Combine(relative, Path.GetFileName(folder)))) return false;
        }
        return true;
    }

    private static string? OnlyFolderIn(string parent)
    {
        if (!IsRealFolder(parent)) return null;
        var folders = System.IO.Directory.GetDirectories(parent);
        return folders.Length == 1 ? folders[0] : null;
    }

    /// <summary>
    /// Deals with a per-user update that was cut off: by a crash, a closed
    /// terminal, or power loss. Called at every start of <c>baddel --update</c>
    /// and of Baddel itself, and by <see cref="ApplyUserInstall"/> when its own
    /// installation fails. It can be interrupted and called again any number of
    /// times: the copy of the previous version is removed only as the very last
    /// step, after the installation is whole again.
    ///
    /// - A copy that was never completed is removed; the installation had not been touched.
    /// - If the new version is completely installed after all, the leftovers are removed.
    /// - If another version than the old or the new one is installed and runs,
    ///   somebody installed it since; it is left exactly as it is.
    /// - Otherwise the previous version is put back from the copy.
    /// </summary>
    public static (Recovery Result, string? Message) Recover(string home, string directory)
    {
        var previous = Path.Combine(directory, PreviousName);
        var partial = Path.Combine(directory, PartialName);
        try
        {
            if (!System.IO.Directory.Exists(directory)) return (Recovery.Nothing, null);
            if (!TriggerChannel.IsPrivateDirectory(directory))
            {
                return System.IO.Directory.Exists(previous) || File.Exists(previous)
                    ? (Recovery.Failed, $"{directory} is not a private folder of yours, so Baddel does not use what is in it.")
                    : (Recovery.Nothing, null);
            }
            if (IsRealFolder(partial)) System.IO.Directory.Delete(partial, recursive: true);
            if (!System.IO.Directory.Exists(previous) && !File.Exists(previous)) return (Recovery.Nothing, null);
            if (!IsUserInstall(previous))
            {
                return (Recovery.Failed, $"{previous} is not a copy Baddel made of its installation. It was left alone.");
            }
            var target = UserInstallFolder(home);
            if (File.Exists(target) || (System.IO.Directory.Exists(target) && !IsRealFolder(target)))
            {
                return (Recovery.Failed, $"{target} is not a folder. The copy of the previous version is kept in {previous}.");
            }

            var state = UpdateState.Load(directory);
            var reported = IsUserInstall(target) ? ReportedVersion(target, home) : null;
            var stagedFolder = OnlyFolderIn(Path.Combine(directory, StagedName));
            void Forget()
            {
                System.IO.Directory.Delete(previous, recursive: true);
                PortableUpdate.DeleteFolder(Path.Combine(directory, StagedName));
                UpdateState.Clear(directory);
            }

            if (state is not null && reported == state.Version && stagedFolder is not null && HoldsPackage(target, stagedFolder))
            {
                Forget();
                return (Recovery.Finished, $"An update to Baddel {state.Version} had been interrupted, but it is completely installed. Its leftovers were removed.");
            }
            if (reported is not null && SemanticVersion.Parse(reported) is not null && state is not null
                && reported != state.Version && reported != state.From)
            {
                Forget();
                return (Recovery.LeftAsIs, $"An update had been interrupted, but Baddel {reported} has been installed since. It was left as it is.");
            }

            System.IO.Directory.CreateDirectory(target);
            MirrorTree(previous, target);
            if (!IsUserInstall(target)) return (Recovery.Failed, $"The previous version could not be put back. A copy of it is kept in {previous}.");
            Forget();
            return (Recovery.RolledBack, "An update had been interrupted. The previous version was put back; your settings were not touched.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (Recovery.Failed, $"An interrupted update could not be undone now. A copy of the previous version is kept in {previous}.");
        }
    }

    /// <summary>For the ordinary start of Baddel: does nothing unless an update was cut off.</summary>
    public static void RecoverAtStart()
    {
        try
        {
            if (!System.IO.Directory.Exists(Path.Combine(Directory, PreviousName)) && !System.IO.Directory.Exists(Path.Combine(Directory, PartialName))) return;
            var (_, message) = Recover(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Directory);
            if (message is not null) Console.Error.WriteLine(message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Runs the new version's <c>install.sh</c> for the per-user installation under
    /// <paramref name="home"/>. Before that, the installed files are copied into
    /// the updater's private folder; the copy becomes valid in one step (a
    /// rename), so a half-made copy is never taken for a whole one. An existing
    /// copy means an earlier update was cut off: it is never overwritten, and this
    /// method refuses until <see cref="Recover"/> has dealt with it. If the
    /// installer fails, or what is installed afterwards is not the new version,
    /// the copy is put back. Returns <c>null</c> on success.
    /// </summary>
    public static string? ApplyUserInstall(string stagedFolder, string home, string version, string directory)
    {
        var target = UserInstallFolder(home);
        var installer = Path.Combine(stagedFolder, "install.sh");
        if (!File.Exists(installer) || !File.Exists(Path.Combine(stagedFolder, "baddel")))
        {
            return "The package is not a Baddel archive with an installer. Nothing was changed.";
        }
        if (!IsUserInstall(target)) return $"{target} is not an installation made by install.sh. Nothing was changed.";
        if (!EnsurePrivate(directory)) return $"{directory} is not a private folder of yours. Nothing was changed.";
        var previous = Path.Combine(directory, PreviousName);
        var partial = Path.Combine(directory, PartialName);
        if (System.IO.Directory.Exists(previous) || File.Exists(previous))
        {
            return "An earlier update was interrupted and has not been undone yet. Nothing was changed; run baddel --update again.";
        }
        try
        {
            if (File.Exists(partial) || (System.IO.Directory.Exists(partial) && !IsRealFolder(partial)))
            {
                return $"{partial} is in the way and is not Baddel's. Nothing was changed.";
            }
            if (System.IO.Directory.Exists(partial)) System.IO.Directory.Delete(partial, recursive: true);
            CopyTree(target, partial);
            System.IO.Directory.Move(partial, previous);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "The installed version could not be copied aside first. Nothing was changed.";
        }

        var installed = RunTool("/bin/sh", new[] { installer }, home, out _) == 0;
        if (installed && IsUserInstall(target) && ReportedVersion(target, home) == version && HoldsPackage(target, stagedFolder))
        {
            PortableUpdate.DeleteFolder(previous);
            return null;
        }
        var (result, _) = Recover(home, directory);
        return result == Recovery.RolledBack
            ? "The new version did not install or did not start, so the previous version was put back."
            : $"The new version did not install, and the previous version could not be put back yet. A copy of it is kept in {previous}; run baddel --update again.";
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

    /// <summary>
    /// Makes <paramref name="to"/> hold exactly what <paramref name="from"/> holds.
    /// Each file arrives under a temporary name and is renamed into place, so a
    /// file is never half-written and a program that is running can be replaced.
    /// What <paramref name="from"/> does not have is removed afterwards.
    /// </summary>
    private static void MirrorTree(string from, string to)
    {
        System.IO.Directory.CreateDirectory(to);
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in System.IO.Directory.GetFiles(from))
        {
            if (new FileInfo(file).LinkTarget is not null) continue;
            var name = Path.GetFileName(file);
            wanted.Add(name);
            var destination = Path.Combine(to, name);
            if (System.IO.Directory.Exists(destination) && new DirectoryInfo(destination).LinkTarget is null) System.IO.Directory.Delete(destination, recursive: true);
            var temporary = destination + ".baddel-restore";
            File.Copy(file, temporary, overwrite: true);
            File.Move(temporary, destination, overwrite: true);
        }
        foreach (var folder in System.IO.Directory.GetDirectories(from))
        {
            if (new DirectoryInfo(folder).LinkTarget is not null) continue;
            var name = Path.GetFileName(folder);
            wanted.Add(name);
            var destination = Path.Combine(to, name);
            if (File.Exists(destination) || new DirectoryInfo(destination).LinkTarget is not null) File.Delete(destination);
            MirrorTree(folder, destination);
        }
        foreach (var entry in System.IO.Directory.GetFileSystemEntries(to))
        {
            if (wanted.Contains(Path.GetFileName(entry))) continue;
            if (System.IO.Directory.Exists(entry) && new DirectoryInfo(entry).LinkTarget is null) System.IO.Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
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
