using System;
using System.IO;
using System.Linq;
using Baddel.Core;
using Baddel.Linux;
using Xunit;

namespace Baddel.Linux.Tests;

/// <summary>
/// Updating a per-user installation with the real <c>linux/install.sh</c>, inside a
/// throwaway home folder. The "program" is a script that only reports a version.
/// </summary>
public class UpdaterTests
{
    private const UnixFileMode Executable = (UnixFileMode)0b111_101_101;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static string InstallScript(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "linux", name);
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        throw new FileNotFoundException(name);
    }

    private static string Program(string version) =>
        $"#!/bin/sh\ncase \"$1\" in --version) echo \"Baddel {version} (Linux prototype)\";; esac\nexit 0\n";

    private static string Package(string root, string folder, string version, bool broken = false)
    {
        var path = Path.Combine(root, folder);
        Directory.CreateDirectory(Path.Combine(path, "shell"));
        File.WriteAllText(Path.Combine(path, "baddel"), broken ? "#!/bin/sh\nexit 1\n" : Program(version));
        File.SetUnixFileMode(Path.Combine(path, "baddel"), Executable);
        File.WriteAllText(Path.Combine(path, "shell", "baddel.bash"), "# script " + version + "\n");
        File.WriteAllText(Path.Combine(path, "LICENSE"), "license\n");
        File.WriteAllText(Path.Combine(path, "README.txt"), "readme " + version + "\n");
        foreach (var script in new[] { "install.sh", "uninstall.sh" })
        {
            File.Copy(InstallScript(script), Path.Combine(path, script));
            File.SetUnixFileMode(Path.Combine(path, script), Executable);
        }
        return path;
    }

    private sealed class Home : IDisposable
    {
        public readonly string Root = Directory.CreateTempSubdirectory("baddel-linux-update").FullName;
        public string Path_ => Path.Combine(Root, "home");
        public string Target => LinuxUpdater.UserInstallFolder(Path_);
        public string Updates => Path.Combine(Root, "state", "updates");
        public string Previous => Path.Combine(Updates, LinuxUpdater.PreviousName);
        public string Settings => Path.Combine(Path_, ".config", "baddel", "settings.json");
        public string Notes => Path.Combine(Path_, ".local", "opt", "notes.txt");

        public Home()
        {
            Directory.CreateDirectory(Path_);
        }

        /// <summary>Installs a version the ordinary way, with settings and an unrelated file nearby.</summary>
        public void Install(string version)
        {
            var package = Package(Root, $"Baddel-{version}-linux-x64-prototype", version);
            var install = new System.Diagnostics.ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            install.ArgumentList.Add(Path.Combine(package, "install.sh"));
            install.Environment["HOME"] = Path_;
            install.Environment.Remove("XDG_DATA_HOME");
            using var process = System.Diagnostics.Process.Start(install)!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
            File.WriteAllText(Settings, "{\"Shortcut\":\"Ctrl+Shift+space\"}");
            File.WriteAllText(Notes, "not Baddel's");
        }

        public string Installed(string file) => File.ReadAllText(Path.Combine(Target, file));

        public void AssertVersion(string version)
        {
            Assert.Contains(version, Installed("README.txt"));
            Assert.Contains(version, Installed("baddel"));
            Assert.Contains(version, Installed(Path.Combine("shell", "baddel.bash")));
            Assert.True(File.Exists(Path.Combine(Target, ".baddel-user-install")));
            Assert.True((File.GetUnixFileMode(Path.Combine(Target, "baddel")) & UnixFileMode.UserExecute) != 0);
            Assert.Equal("{\"Shortcut\":\"Ctrl+Shift+space\"}", File.ReadAllText(Settings));
            Assert.Equal("not Baddel's", File.ReadAllText(Notes));
            Assert.Equal(Path.Combine(Target, "baddel"), new FileInfo(Path.Combine(Path_, ".local", "bin", "baddel")).LinkTarget);
        }

        /// <summary>What an update leaves when it is cut off after the copy was made: the copy and the record.</summary>
        public string BeginUpdate(string from, string to)
        {
            var staged = Package(Path.Combine(Updates, LinuxUpdater.StagedName), $"Baddel-{to}-linux-x64-prototype", to);
            File.SetUnixFileMode(Updates, Private);
            CopyAll(Target, Previous);
            new UpdateState($"{to}", $"Baddel-{to}-linux-x64-prototype.tar.gz", UpdateStage.Installing, from, 1, new string('a', 64), "stable").Save(Updates);
            return staged;
        }

        public string[] UpdatesContent() =>
            Directory.Exists(Updates) ? Directory.GetFileSystemEntries(Updates).Select(e => Path.GetFileName(e)!).OrderBy(n => n, StringComparer.Ordinal).ToArray() : Array.Empty<string>();

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private static void CopyAll(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (var folder in Directory.GetDirectories(from)) CopyAll(folder, Path.Combine(to, Path.GetFileName(folder)));
    }

    [Fact]
    public void PerUserInstallationIsUpdatedAndAFailedUpdateIsPutBack()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var home = new Home();
        var next = Package(home.Root, "Baddel-9.9.9-linux-x64-prototype", "9.9.9");

        // Nothing installed by install.sh: refused, nothing created.
        Assert.NotNull(LinuxUpdater.ApplyUserInstall(next, home.Path_, "9.9.9", home.Updates));
        Assert.False(Directory.Exists(home.Target));
        Assert.False(Directory.Exists(home.Updates));

        home.Install("9.9.8");
        home.AssertVersion("9.9.8");
        Assert.Equal(LinuxInstallKind.UserInstall, LinuxUpdater.Kind(Path.Combine(home.Target, "baddel"), home.Path_, dpkgOwnsBaddel: false));
        Assert.Equal(LinuxInstallKind.Folder, LinuxUpdater.Kind(Path.Combine(next, "baddel"), home.Path_, dpkgOwnsBaddel: true));
        Assert.Equal(LinuxInstallKind.Deb, LinuxUpdater.Kind(LinuxUpdater.DebProgramPath, home.Path_, dpkgOwnsBaddel: true));
        Assert.Equal(LinuxInstallKind.Folder, LinuxUpdater.Kind(LinuxUpdater.DebProgramPath, home.Path_, dpkgOwnsBaddel: false));

        // A new version that does not start: the old one is put back, nothing is left over.
        var bad = Package(home.Root, "Baddel-9.9.9-broken", "9.9.9", broken: true);
        Assert.NotNull(LinuxUpdater.ApplyUserInstall(bad, home.Path_, "9.9.9", home.Updates));
        home.AssertVersion("9.9.8");
        Assert.Empty(home.UpdatesContent());
        Assert.Equal(Private, File.GetUnixFileMode(home.Updates));

        // A package that reports another version than the release: also put back.
        Assert.NotNull(LinuxUpdater.ApplyUserInstall(next, home.Path_, "9.9.7", home.Updates));
        home.AssertVersion("9.9.8");
        Assert.Empty(home.UpdatesContent());

        // The real update.
        Assert.Null(LinuxUpdater.ApplyUserInstall(next, home.Path_, "9.9.9", home.Updates));
        home.AssertVersion("9.9.9");
        Assert.Empty(home.UpdatesContent());
    }

    [Fact]
    public void InterruptedUpdateIsUndoneAtTheNextStartHoweverOftenThatIsInterrupted()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var home = new Home();
        home.Install("9.9.8");

        // Nothing was going on: nothing happens, nothing is created.
        Assert.Equal(LinuxUpdater.Recovery.Nothing, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        Assert.False(Directory.Exists(home.Updates));

        // Cut off while the installed files were being copied aside: the installation
        // was never touched, and the half-made copy is not taken for a whole one.
        Directory.CreateDirectory(home.Updates, Private);
        var partial = Path.Combine(home.Updates, LinuxUpdater.PartialName);
        Directory.CreateDirectory(partial);
        File.WriteAllText(Path.Combine(partial, "baddel"), "half");
        Assert.Equal(LinuxUpdater.Recovery.Nothing, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        Assert.Empty(home.UpdatesContent());
        home.AssertVersion("9.9.8");

        // Cut off in the middle of install.sh: the program is already the new one, the
        // rest is missing or old, and the marker is gone.
        var staged = home.BeginUpdate("9.9.8", "9.9.9");
        File.Copy(Path.Combine(staged, "baddel"), Path.Combine(home.Target, "baddel"), overwrite: true);
        Directory.Delete(Path.Combine(home.Target, "shell"), recursive: true);
        File.Delete(Path.Combine(home.Target, ".baddel-user-install"));
        File.WriteAllText(Path.Combine(home.Target, "baddel.new"), "half a program");
        Assert.Equal(LinuxUpdater.Recovery.RolledBack, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        home.AssertVersion("9.9.8");
        Assert.False(File.Exists(Path.Combine(home.Target, "baddel.new")));
        Assert.Empty(home.UpdatesContent());
        // Asked again: nothing left to do.
        Assert.Equal(LinuxUpdater.Recovery.Nothing, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        home.AssertVersion("9.9.8");

        // The recovery itself was cut off: the installation is half restored (emptied,
        // one restored file, one temporary file). The copy is still there, so it is done again.
        home.BeginUpdate("9.9.8", "9.9.9");
        foreach (var entry in Directory.GetFileSystemEntries(home.Target))
        {
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }
        File.Copy(Path.Combine(home.Previous, "LICENSE"), Path.Combine(home.Target, "LICENSE"));
        File.WriteAllText(Path.Combine(home.Target, "baddel.baddel-restore"), "half");
        Assert.Equal(LinuxUpdater.Recovery.RolledBack, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        home.AssertVersion("9.9.8");
        Assert.Equal(new[] { ".baddel-user-install", "LICENSE", "README.txt", "baddel", "shell", "uninstall.sh" },
            Directory.GetFileSystemEntries(home.Target).Select(e => Path.GetFileName(e)!).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Empty(home.UpdatesContent());

        // The installation folder is gone altogether: put back from the copy.
        home.BeginUpdate("9.9.8", "9.9.9");
        Directory.Delete(home.Target, recursive: true);
        Assert.Equal(LinuxUpdater.Recovery.RolledBack, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        home.AssertVersion("9.9.8");

        // Cut off right after install.sh had finished: the new version is completely
        // installed, so it stays, and only the leftovers go.
        staged = home.BeginUpdate("9.9.8", "9.9.9");
        Assert.Null(RunInstaller(staged, home.Path_));
        Assert.Equal(LinuxUpdater.Recovery.Finished, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        home.AssertVersion("9.9.9");
        Assert.Empty(home.UpdatesContent());
    }

    private static string? RunInstaller(string staged, string home)
    {
        var install = new System.Diagnostics.ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        install.ArgumentList.Add(Path.Combine(staged, "install.sh"));
        install.Environment["HOME"] = home;
        install.Environment.Remove("XDG_DATA_HOME");
        using var process = System.Diagnostics.Process.Start(install)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? null : "install.sh failed";
    }

    [Fact]
    public void ARetryNeverErasesTheCopyOfThePreviousVersionAndForeignThingsAreLeftAlone()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var home = new Home();
        home.Install("9.9.8");
        var next = Package(home.Root, "Baddel-9.9.9-linux-x64-prototype", "9.9.9");

        // An update was cut off and the installation is half new. A retry that does not
        // recover first must not replace the copy of the old version with a copy of the
        // half-new one.
        var staged = home.BeginUpdate("9.9.8", "9.9.9");
        File.Copy(Path.Combine(staged, "baddel"), Path.Combine(home.Target, "baddel"), overwrite: true);
        Assert.NotNull(LinuxUpdater.ApplyUserInstall(next, home.Path_, "9.9.9", home.Updates));
        Assert.Contains("9.9.8", File.ReadAllText(Path.Combine(home.Previous, "baddel")));
        Assert.Contains("9.9.9", home.Installed("baddel"));
        // Recovery puts the old version back; then the update goes through.
        Assert.Equal(LinuxUpdater.Recovery.RolledBack, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        home.AssertVersion("9.9.8");
        Assert.Null(LinuxUpdater.ApplyUserInstall(next, home.Path_, "9.9.9", home.Updates));
        home.AssertVersion("9.9.9");

        // Since the update was cut off, the user installed another version by hand:
        // it is not rolled back to the old copy.
        home.BeginUpdate("9.9.9", "10.0.0");
        var manual = Package(home.Root, "Baddel-10.1.0-linux-x64-prototype", "10.1.0");
        Assert.Null(RunInstaller(manual, home.Path_));
        Assert.Equal(LinuxUpdater.Recovery.LeftAsIs, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        home.AssertVersion("10.1.0");
        Assert.Empty(home.UpdatesContent());

        // Something at the copy's place that Baddel did not make: not used, not removed.
        Directory.CreateDirectory(home.Previous);
        File.WriteAllText(Path.Combine(home.Previous, "thesis.txt"), "mine");
        Assert.Equal(LinuxUpdater.Recovery.Failed, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        Assert.NotNull(LinuxUpdater.ApplyUserInstall(Package(home.Root, "Baddel-10.2.0-linux-x64-prototype", "10.2.0"), home.Path_, "10.2.0", home.Updates));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(home.Previous, "thesis.txt")));
        home.AssertVersion("10.1.0");
        Directory.Delete(home.Previous, recursive: true);

        // The copy's place is a link to somewhere else: not followed.
        var elsewhere = Path.Combine(home.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, ".baddel-user-install"), string.Empty);
        File.WriteAllText(Path.Combine(elsewhere, "keep.txt"), "mine");
        Directory.CreateSymbolicLink(home.Previous, elsewhere);
        Assert.Equal(LinuxUpdater.Recovery.Failed, LinuxUpdater.Recover(home.Path_, home.Updates).Result);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(elsewhere, "keep.txt")));
        home.AssertVersion("10.1.0");
        File.Delete(home.Previous);

        // An updates folder that others can enter is not used at all.
        File.SetUnixFileMode(home.Updates, Executable);
        Assert.NotNull(LinuxUpdater.ApplyUserInstall(Package(home.Root, "Baddel-10.3.0-linux-x64-prototype", "10.3.0"), home.Path_, "10.3.0", home.Updates));
        home.AssertVersion("10.1.0");
        Assert.Empty(home.UpdatesContent());
    }
}
