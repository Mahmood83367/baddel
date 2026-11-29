using System;
using System.IO;
using System.Text.Json;

namespace Baddel.Linux.Clipboard;

/// <summary>
/// The opt-in, in <c>clipboard.json</c> next to <c>settings.json</c>. Off unless the user
/// turns it on; a separate file, so <c>settings.json</c> is never rewritten by the window.
/// </summary>
public static class ClipboardSettings
{
    private sealed record Saved(bool Record);

    public static string FilePath => Path.Combine(LinuxSettings.Directory, "clipboard.json");

    public static bool Recording
    {
        get
        {
            try
            {
                return File.Exists(FilePath) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath))?.Record == true;
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    public static bool SetRecording(bool on)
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
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(new Saved(on)));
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
