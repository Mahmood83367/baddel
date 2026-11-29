using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace Baddel.Windows;

/// <summary>
/// Starting Baddel when the user signs in to Windows: one value named "Baddel" in the
/// user's own <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> key, the standard
/// per-user mechanism that Windows Settings › Apps › Startup and Task Manager › Startup
/// apps list and can switch off. Nothing is written for other users and no administrator
/// right is needed.
///
/// The Settings window, the installer's option and <c>Baddel.exe --start-at-sign-in</c>
/// all use this class, so there is only ever one entry. A second copy of Baddel started
/// at sign-in would exit anyway (the app is single-instance), but none is created.
/// </summary>
public static class StartAtSignIn
{
    public const string ValueName = "Baddel";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public enum State
    {
        /// <summary>No entry.</summary>
        Off,
        /// <summary>The entry starts this copy of Baddel.</summary>
        On,
        /// <summary>The entry starts another copy (a portable folder, or an earlier location).</summary>
        OtherCopy,
        /// <summary>The entry exists but was switched off in Windows Settings or Task Manager.</summary>
        TurnedOffInWindows,
    }

    /// <summary>The command written for an executable: its full path, quoted.</summary>
    public static string Command(string executable) => "\"" + Path.GetFullPath(executable) + "\"";

    /// <summary>The executable an entry's command starts, or <c>null</c> if it cannot be read.</summary>
    public static string? TargetOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var text = command.Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }
        var space = text.IndexOf(' ');
        return space > 0 ? text[..space] : text;
    }

    public static State Read(string executable, RegistryKey? root = null)
    {
        root ??= Registry.CurrentUser;
        using var run = root.OpenSubKey(RunKey);
        if (run?.GetValue(ValueName) is not string command) return State.Off;
        if (IsTurnedOffInWindows(root)) return State.TurnedOffInWindows;
        var target = TargetOf(command);
        return target is not null && string.Equals(Path.GetFullPath(target), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase)
            ? State.On
            : State.OtherCopy;
    }

    /// <summary>
    /// Makes this copy start at sign-in. Replaces Baddel's own entry if it pointed
    /// elsewhere, and clears Windows' "turned off" mark for that entry, because turning
    /// it on here is the user's newer choice. Touches no other value.
    /// </summary>
    public static void Enable(string executable, RegistryKey? root = null)
    {
        root ??= Registry.CurrentUser;
        using (var run = root.CreateSubKey(RunKey, writable: true))
        {
            run.SetValue(ValueName, Command(executable), RegistryValueKind.String);
        }
        using var approved = root.OpenSubKey(ApprovedKey, writable: true);
        if (approved?.GetValue(ValueName) is not null) approved.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>Removes Baddel's entry, whichever copy it starts.</summary>
    public static void Disable(RegistryKey? root = null)
    {
        root ??= Registry.CurrentUser;
        using (var run = root.OpenSubKey(RunKey, writable: true))
        {
            run?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        using var approved = root.OpenSubKey(ApprovedKey, writable: true);
        approved?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>
    /// Removes the entry only if it starts this copy. Used when this copy is uninstalled,
    /// so that an entry belonging to another copy (a portable folder) is left alone.
    /// </summary>
    public static bool DisableIfThisCopy(string executable, RegistryKey? root = null)
    {
        var state = Read(executable, root);
        if (state is not (State.On or State.TurnedOffInWindows)) return false;
        root ??= Registry.CurrentUser;
        using var run = root.OpenSubKey(RunKey);
        var target = TargetOf(run?.GetValue(ValueName) as string);
        if (target is null || !string.Equals(Path.GetFullPath(target), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase)) return false;
        Disable(root);
        return true;
    }

    /// <summary>
    /// Windows keeps a "turned off" mark per entry in StartupApproved: a 12-byte value whose
    /// first byte is odd when the entry is disabled.
    /// </summary>
    private static bool IsTurnedOffInWindows(RegistryKey root)
    {
        using var approved = root.OpenSubKey(ApprovedKey);
        return approved?.GetValue(ValueName) is byte[] { Length: > 0 } mark && (mark[0] & 1) == 1;
    }

    /// <summary>
    /// Shortcuts to Baddel in the user's Startup folder, which the 0.3.0 README suggested
    /// for portable copies. They are reported, never removed: they are the user's files.
    /// </summary>
    public static string[] StartupFolderShortcuts(string? folder = null)
    {
        folder ??= Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return Array.Empty<string>();
        var marker = Encoding.Unicode.GetBytes("Baddel.exe");
        var markerAscii = Encoding.ASCII.GetBytes("Baddel.exe");
        return Directory.GetFiles(folder, "*.lnk")
            .Where(file =>
            {
                try
                {
                    var bytes = File.ReadAllBytes(file);
                    return bytes.Length < 1_000_000 && (Contains(bytes, marker) || Contains(bytes, markerAscii));
                }
                catch (IOException)
                {
                    return false;
                }
                catch (UnauthorizedAccessException)
                {
                    return false;
                }
            })
            .ToArray();
    }

    private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;

    /// <summary>One line for <c>--start-at-sign-in status</c> and for the Settings window.</summary>
    public static string Describe(State state) => state switch
    {
        State.On => "on",
        State.OtherCopy => "on, but for another copy of Baddel",
        State.TurnedOffInWindows => "off (turned off in Windows Settings › Apps › Startup)",
        _ => "off",
    };
}
