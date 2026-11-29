using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Baddel.Core;

namespace Baddel.Linux.Clipboard;

/// <summary>
/// Turns what a clipboard offers (a list of types, and a way to fetch one) into the one
/// form that is kept, in the order the macOS history uses: files, then an image, then text.
/// The same rules serve X11 and Wayland, whose type names overlap.
/// </summary>
public static class ClipboardOffer
{
    /// <summary>
    /// The marker KDE's Klipper honours, set by KeePassXC and other password managers when
    /// they copy a secret (its value is "secret"). A copy that offers it is never read.
    /// Linux has no other common marker; applications that set none are recorded.
    /// </summary>
    public const string PasswordManagerHint = "x-kde-passwordManagerHint";

    public static readonly string[] FileTypes = { "x-special/gnome-copied-files", "text/uri-list" };
    public static readonly string[] ImageTypes = { "image/png", "image/jpeg", "image/gif", "image/bmp", "image/webp", "image/tiff" };

    /// <summary>Text types, best first. <c>STRING</c> is ISO 8859-1 by definition; the others are UTF-8.</summary>
    public static readonly string[] TextTypes = { "text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "STRING" };

    public static bool IsConcealed(IEnumerable<string> types) => types.Contains(PasswordManagerHint, StringComparer.Ordinal);

    /// <summary>
    /// Reads the one form worth keeping. <paramref name="fetch"/> gets a type and the most
    /// bytes that are acceptable, and returns <c>null</c> if the data is unavailable or larger.
    /// Returns <c>null</c> for a concealed copy, and when nothing usable is offered.
    /// </summary>
    public static ClipCapture? Read(IReadOnlyCollection<string> types, Func<string, int, byte[]?> fetch)
    {
        if (IsConcealed(types)) return null;

        foreach (var type in FileTypes.Where(types.Contains))
        {
            if (fetch(type, 1024 * 1024) is { } list && ParseFiles(type, list) is { Count: > 0 } paths) return ClipCapture.ForFiles(paths);
        }
        foreach (var type in ImageTypes.Where(types.Contains))
        {
            if (fetch(type, ClipboardStore.MaxImageBytes) is { Length: > 0 } image) return ClipCapture.ForImage(image, type);
        }
        foreach (var type in TextTypes.Where(types.Contains))
        {
            if (fetch(type, ClipboardStore.MaxTextBytes) is { } bytes && Decode(type, bytes) is { Length: > 0 } text) return ClipCapture.ForText(text);
        }
        return null;
    }

    /// <summary>Text as the clipboard holds it. Bytes that are not valid UTF-8 are refused rather than altered.</summary>
    public static string? Decode(string type, byte[] bytes)
    {
        // Some X11 programs send a terminating NUL with the text.
        var length = bytes.Length > 0 && bytes[^1] == 0 ? bytes.Length - 1 : bytes.Length;
        if (type == "STRING") return Encoding.Latin1.GetString(bytes, 0, length);
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes, 0, length);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// Local paths from <c>text/uri-list</c> or GNOME's <c>x-special/gnome-copied-files</c>
    /// (a first line "copy" or "cut", then URIs). Only <c>file:</c> URIs on this computer
    /// count; a list with anything else (a web link, say) is not a file copy.
    /// </summary>
    public static IReadOnlyList<string>? ParseFiles(string type, byte[] data)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(data).TrimEnd('\0');
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).ToList();
        if (type == "x-special/gnome-copied-files")
        {
            if (lines.Count == 0 || lines[0] is not ("copy" or "cut")) return null;
            lines.RemoveAt(0);
        }
        var paths = new List<string>();
        foreach (var line in lines)
        {
            if (line.StartsWith('#')) continue;
            if (LocalPath(line) is not { } path) return null;
            paths.Add(path);
        }
        return paths.Count > 0 ? paths : null;
    }

    public static string? LocalPath(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeFile) return null;
        if (parsed.Host.Length > 0 && parsed.Host != "localhost") return null;
        var path = Uri.UnescapeDataString(parsed.AbsolutePath);
        return path.StartsWith('/') && !path.Contains('\0') ? path : null;
    }

    /// <summary>A path as a <c>file://</c> URI, with every byte outside the unreserved set percent-encoded.</summary>
    public static string FileUri(string path)
    {
        var builder = new StringBuilder("file://");
        foreach (var b in Encoding.UTF8.GetBytes(path))
        {
            var c = (char)b;
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.' or '_' or '~' or '/') builder.Append(c);
            else builder.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }
}
