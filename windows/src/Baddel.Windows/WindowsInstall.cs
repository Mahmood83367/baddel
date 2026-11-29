using System.IO;

namespace Baddel.Windows;

/// <summary>How this copy of Baddel came onto the computer.</summary>
public static class WindowsInstall
{
    /// <summary>
    /// A copy installed by the Baddel installer: its folder holds the uninstaller the
    /// installer wrote (unins000.exe and its log). Such a folder belongs to the installer;
    /// a portable folder (an extracted ZIP) has neither file.
    /// </summary>
    public static bool IsInstalledCopy(string folder) =>
        File.Exists(Path.Combine(folder, "unins000.exe")) && File.Exists(Path.Combine(folder, "unins000.dat"));
}
