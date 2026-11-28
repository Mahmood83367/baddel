using System;
using System.IO;
using Baddel.Linux;
using Xunit;

namespace Baddel.Linux.Tests;

/// <summary>
/// Updating a per-user installation with the real <c>linux/install.sh</c>, inside a
/// throwaway home folder. The "program" is a script that only reports a version.
/// </summary>
public class UpdaterTests
{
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

    private static string Package(string root, string folder, string version, bool broken = false)
    {
        var path = Path.Combine(root, folder);
        Directory.CreateDirectory(Path.Combine(path, "shell"));
        File.WriteAllText(Path.Combine(path, "baddel"), broken
            ? "#!/bin/sh\nexit 1\n"
            : $"#!/bin/sh\ncase \"$1\" in --version) echo \"Baddel {version} (Linux prototype)\";; esac\nexit 0\n");
        File.SetUnixFileMode(Path.Combine(path, "baddel"), (UnixFileMode)0b111_101_101);
        File.WriteAllText(Path.Combine(path, "shell", "baddel.bash"), "# script " + version + "\n");
        File.WriteAllText(Path.Combine(path, "LICENSE"), "license\n");
        File.WriteAllText(Path.Combine(path, "README.txt"), "readme " + version + "\n");
        foreach (var script in new[] { "install.sh", "uninstall.sh" })
        {
            File.Copy(InstallScript(script), Path.Combine(path, script));
            File.SetUnixFileMode(Path.Combine(path, script), (UnixFileMode)0b111_101_101);
        }
        return path;
    }

    [Fact]
    public void PerUserInstallationIsUpdatedAndAFailedUpdateIsPutBack()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("baddel-linux-update").FullName;
        try
        {
            var home = Path.Combine(root, "home");
            Directory.CreateDirectory(home);
            var target = LinuxUpdater.UserInstallFolder(home);
            var backup = Path.Combine(root, "previous");

            // Nothing installed by install.sh: refused, nothing created.
            var next = Package(root, "Baddel-9.9.9-linux-x64-prototype", "9.9.9");
            Assert.NotNull(LinuxUpdater.ApplyUserInstall(next, home, "9.9.9", backup));
            Assert.False(Directory.Exists(target));

            // Version 9.9.8 installed the ordinary way, with settings next to it.
            var old = Package(root, "Baddel-9.9.8-linux-x64-prototype", "9.9.8");
            var install = new System.Diagnostics.ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            install.ArgumentList.Add(Path.Combine(old, "install.sh"));
            install.Environment["HOME"] = home;
            install.Environment.Remove("XDG_DATA_HOME");
            using (var process = System.Diagnostics.Process.Start(install)!)
            {
                process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                Assert.Equal(0, process.ExitCode);
            }
            var settings = Path.Combine(home, ".config", "baddel", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            File.WriteAllText(settings, "{\"Shortcut\":\"Ctrl+Shift+space\"}");
            Assert.Contains("9.9.8", File.ReadAllText(Path.Combine(target, "README.txt")));

            Assert.Equal(LinuxInstallKind.UserInstall, LinuxUpdater.Kind(Path.Combine(target, "baddel"), home, dpkgOwnsBaddel: false));
            Assert.Equal(LinuxInstallKind.Folder, LinuxUpdater.Kind(Path.Combine(old, "baddel"), home, dpkgOwnsBaddel: true));
            Assert.Equal(LinuxInstallKind.Deb, LinuxUpdater.Kind(LinuxUpdater.DebProgramPath, home, dpkgOwnsBaddel: true));
            Assert.Equal(LinuxInstallKind.Folder, LinuxUpdater.Kind(LinuxUpdater.DebProgramPath, home, dpkgOwnsBaddel: false));

            // A new version that does not start: the old one is put back.
            var bad = Package(root, "Baddel-9.9.9-broken", "9.9.9", broken: true);
            Assert.NotNull(LinuxUpdater.ApplyUserInstall(bad, home, "9.9.9", backup));
            Assert.Contains("9.9.8", File.ReadAllText(Path.Combine(target, "README.txt")));
            Assert.Contains("9.9.8", File.ReadAllText(Path.Combine(target, "baddel")));
            Assert.Contains("9.9.8", File.ReadAllText(Path.Combine(target, "shell", "baddel.bash")));
            Assert.True(File.Exists(Path.Combine(target, ".baddel-user-install")));
            Assert.True((File.GetUnixFileMode(Path.Combine(target, "baddel")) & UnixFileMode.UserExecute) != 0);
            Assert.False(Directory.Exists(backup));

            // A package that reports another version than the release: also put back.
            Assert.NotNull(LinuxUpdater.ApplyUserInstall(next, home, "9.9.7", backup));
            Assert.Contains("9.9.8", File.ReadAllText(Path.Combine(target, "README.txt")));

            // The real update.
            Assert.Null(LinuxUpdater.ApplyUserInstall(next, home, "9.9.9", backup));
            Assert.Contains("9.9.9", File.ReadAllText(Path.Combine(target, "README.txt")));
            Assert.Contains("9.9.9", File.ReadAllText(Path.Combine(target, "shell", "baddel.bash")));
            Assert.False(Directory.Exists(backup));
            Assert.Equal("{\"Shortcut\":\"Ctrl+Shift+space\"}", File.ReadAllText(settings));
            Assert.Equal(Path.Combine(target, "baddel"), new FileInfo(Path.Combine(home, ".local", "bin", "baddel")).LinkTarget);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
