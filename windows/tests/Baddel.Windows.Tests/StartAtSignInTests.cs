using System;
using System.IO;
using Baddel.Windows;
using Microsoft.Win32;
using Xunit;

namespace Baddel.Windows.Tests;

/// <summary>
/// The start-at-sign-in entry, against a throwaway registry branch under
/// HKCU\Software\BaddelTests (never the real Run key) and temporary files.
/// </summary>
public sealed class StartAtSignInTests : IDisposable
{
    private readonly string branch = @"Software\BaddelTests\" + Guid.NewGuid().ToString("N");
    private readonly RegistryKey root;
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("baddel-signin-test");

    public StartAtSignInTests()
    {
        root = Registry.CurrentUser.CreateSubKey(branch)!;
    }

    public void Dispose()
    {
        root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(branch, throwOnMissingSubKey: false);
        folder.Delete(recursive: true);
    }

    private RegistryKey Run => root.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")!;

    [Fact]
    public void OneEntryForThisCopyThatCanBeTurnedOffAgain()
    {
        var installed = Path.Combine(folder.FullName, "Programs", "Baddel", "Baddel.exe");
        Assert.Equal(StartAtSignIn.State.Off, StartAtSignIn.Read(installed, root));
        StartAtSignIn.Enable(installed, root);
        StartAtSignIn.Enable(installed, root);
        Assert.Equal(StartAtSignIn.State.On, StartAtSignIn.Read(installed, root));
        Assert.Equal("\"" + installed + "\"", Run.GetValue(StartAtSignIn.ValueName));
        Assert.Single(Run.GetValueNames());
        StartAtSignIn.Disable(root);
        Assert.Equal(StartAtSignIn.State.Off, StartAtSignIn.Read(installed, root));
        Assert.Empty(Run.GetValueNames());
    }

    [Fact]
    public void AnotherCopysEntryIsReportedAndOnlyReplacedOnRequest()
    {
        var portable = Path.Combine(folder.FullName, "portable", "Baddel.exe");
        var installed = Path.Combine(folder.FullName, "installed", "Baddel.exe");
        StartAtSignIn.Enable(portable, root);
        Assert.Equal(StartAtSignIn.State.OtherCopy, StartAtSignIn.Read(installed, root));
        // Uninstalling the installed copy leaves the portable copy's entry alone.
        Assert.False(StartAtSignIn.DisableIfThisCopy(installed, root));
        Assert.Equal(StartAtSignIn.State.On, StartAtSignIn.Read(portable, root));
        StartAtSignIn.Enable(installed, root);
        Assert.Equal(StartAtSignIn.State.On, StartAtSignIn.Read(installed, root));
        Assert.Single(Run.GetValueNames());
        Assert.True(StartAtSignIn.DisableIfThisCopy(installed, root));
        Assert.Equal(StartAtSignIn.State.Off, StartAtSignIn.Read(installed, root));
    }

    [Fact]
    public void WindowsTurnedOffMarkIsRespectedAndClearedOnlyByTurningItOn()
    {
        var exe = Path.Combine(folder.FullName, "Baddel.exe");
        StartAtSignIn.Enable(exe, root);
        using (var approved = root.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run")!)
        {
            approved.SetValue(StartAtSignIn.ValueName, new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
            approved.SetValue("SomethingElse", new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
        }
        Assert.Equal(StartAtSignIn.State.TurnedOffInWindows, StartAtSignIn.Read(exe, root));
        StartAtSignIn.Enable(exe, root);
        Assert.Equal(StartAtSignIn.State.On, StartAtSignIn.Read(exe, root));
        using var after = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run")!;
        Assert.Null(after.GetValue(StartAtSignIn.ValueName));
        // Other programs' marks are not touched.
        Assert.NotNull(after.GetValue("SomethingElse"));
    }

    [Fact]
    public void CommandsAreQuotedAndReadBack()
    {
        Assert.Equal(@"C:\Program Files\B\Baddel.exe", StartAtSignIn.TargetOf("\"C:\\Program Files\\B\\Baddel.exe\" --x"));
        Assert.Equal(@"C:\B\Baddel.exe", StartAtSignIn.TargetOf(@"C:\B\Baddel.exe --x"));
        Assert.Null(StartAtSignIn.TargetOf("   "));
        Assert.Null(StartAtSignIn.TargetOf("\"unterminated"));
    }

    [Fact]
    public void StartupFolderShortcutsToBaddelAreFoundAndOthersAreNot()
    {
        File.WriteAllBytes(Path.Combine(folder.FullName, "Baddel.lnk"), System.Text.Encoding.Unicode.GetBytes("xx C:\\Tools\\Baddel.exe xx"));
        File.WriteAllBytes(Path.Combine(folder.FullName, "Other.lnk"), System.Text.Encoding.Unicode.GetBytes("xx C:\\Tools\\Other.exe xx"));
        File.WriteAllText(Path.Combine(folder.FullName, "notes.txt"), "Baddel.exe");
        var found = StartAtSignIn.StartupFolderShortcuts(folder.FullName);
        Assert.Single(found);
        Assert.EndsWith("Baddel.lnk", found[0]);
        Assert.True(File.Exists(found[0]));
    }

    [Fact]
    public void AnInstalledCopyIsRecognisedByTheInstallersUninstaller()
    {
        Assert.False(WindowsInstall.IsInstalledCopy(folder.FullName));
        File.WriteAllText(Path.Combine(folder.FullName, "unins000.exe"), string.Empty);
        Assert.False(WindowsInstall.IsInstalledCopy(folder.FullName));
        File.WriteAllText(Path.Combine(folder.FullName, "unins000.dat"), string.Empty);
        Assert.True(WindowsInstall.IsInstalledCopy(folder.FullName));
    }
}
