using System;
using System.IO;
using System.Text.Json;

namespace Baddel.Linux.Clipboard;

/// <summary>
/// The clipboard history switch and its shortcut, in <c>clipboard.json</c> next to
/// <c>settings.json</c>. History is off until the user turns it on. A separate file, so
/// <c>settings.json</c> is never rewritten by the windows.
/// </summary>
public static class ClipboardSettings
{
    /// <summary>The shortcut that opens Clipboard History when none is stored: the Linux form of the Mac's ⌥⇧V.</summary>
    public const string DefaultShortcut = "Alt+Shift+v";

    private sealed record Saved(bool Record, string? Shortcut = null);

    public static string FilePath => Path.Combine(LinuxSettings.Directory, "clipboard.json");

    private static Saved Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath)) ?? new Saved(false) : new Saved(false);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Saved(false);
        }
    }

    public static bool Recording => Load().Record;

    /// <summary>The Clipboard History shortcut, such as "Alt+Shift+v"; an empty string means none.</summary>
    public static string Shortcut => Load().Shortcut ?? DefaultShortcut;

    public static bool SetRecording(bool on) => Save(Load() with { Record = on });

    public static bool SetShortcut(string shortcut) => Save(Load() with { Shortcut = shortcut.Trim() });

    private static bool Save(Saved saved)
    {
        try
        {
            Directory.CreateDirectory(LinuxSettings.Directory);
            var temporary = FilePath + ".tmp";
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(saved));
            }
            File.Move(temporary, FilePath, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
