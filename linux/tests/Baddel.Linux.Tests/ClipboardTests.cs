using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Baddel.Linux.Clipboard;
using Xunit;
using Baddel.Core;

namespace Baddel.Linux.Tests;

/// <summary>
/// The clipboard history store and the rules for what a clipboard offers. Synthetic text,
/// bytes and temporary files only; nothing here reads the device's clipboard.
/// </summary>
public sealed class ClipboardTests : IDisposable
{
    private readonly DirectoryInfo work = Directory.CreateTempSubdirectory("baddel-clipboard-test");

    private ClipboardStore NewStore() => new(Path.Combine(work.FullName, "store"));

    public void Dispose() => work.Delete(recursive: true);

    [Fact]
    public void HistoryIsOffUntilTurnedOn()
    {
        var previous = Environment.GetEnvironmentVariable("BADDEL_SETTINGS_DIR");
        Environment.SetEnvironmentVariable("BADDEL_SETTINGS_DIR", Path.Combine(work.FullName, "settings"));
        try
        {
            Assert.False(ClipboardSettings.Recording);
            Assert.True(ClipboardSettings.SetRecording(true));
            Assert.True(ClipboardSettings.Recording);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(ClipboardSettings.FilePath));
            Assert.True(ClipboardSettings.SetRecording(false));
            Assert.False(ClipboardSettings.Recording);
            File.WriteAllText(ClipboardSettings.FilePath, "garbage");
            Assert.False(ClipboardSettings.Recording);
            // settings.json is never written by this switch.
            Assert.False(File.Exists(Path.Combine(work.FullName, "settings", "settings.json")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BADDEL_SETTINGS_DIR", previous);
        }
    }

    // What a clipboard offers ----------------------------------------------------------------

    private static ClipCapture? Read(Dictionary<string, byte[]> offered) =>
        ClipboardOffer.Read(offered.Keys.ToList(), (type, max) => offered.TryGetValue(type, out var bytes) && bytes.Length <= max ? bytes : null);

    [Fact]
    public void APasswordManagersMarkerMeansNothingIsRead()
    {
        var asked = new List<string>();
        var types = new[] { "text/plain;charset=utf-8", ClipboardOffer.PasswordManagerHint };
        Assert.Null(ClipboardOffer.Read(types, (type, _) =>
        {
            asked.Add(type);
            return Encoding.UTF8.GetBytes("synthetic secret");
        }));
        Assert.Empty(asked);
    }

    [Fact]
    public void FilesComeBeforeImagesAndImagesBeforeText()
    {
        var uri = Encoding.UTF8.GetBytes("file:///tmp/a%20b.txt\r\nfile:///tmp/%D9%85%D9%84%D9%81.txt\r\n");
        var png = new byte[] { 0x89, 0x50 };
        var text = Encoding.UTF8.GetBytes("text");
        Assert.Equal(new[] { "/tmp/a b.txt", "/tmp/ملف.txt" }, Read(new() { ["text/uri-list"] = uri, ["image/png"] = png, ["UTF8_STRING"] = text })!.Paths);
        Assert.Equal(ClipKind.Image, Read(new() { ["image/png"] = png, ["UTF8_STRING"] = text })!.Kind);
        Assert.Equal("text", Read(new() { ["UTF8_STRING"] = text })!.Text);
        Assert.Equal("image/jpeg", Read(new() { ["image/jpeg"] = png })!.ImageType);
    }

    [Fact]
    public void FileListsMustBeLocalFiles()
    {
        Assert.Equal(new[] { "/home/user/doc.txt" }, ClipboardOffer.ParseFiles("x-special/gnome-copied-files", Encoding.UTF8.GetBytes("copy\nfile:///home/user/doc.txt")));
        Assert.Equal(new[] { "/home/user/doc.txt" }, ClipboardOffer.ParseFiles("x-special/gnome-copied-files", Encoding.UTF8.GetBytes("cut\nfile:///home/user/doc.txt\n")));
        Assert.Null(ClipboardOffer.ParseFiles("x-special/gnome-copied-files", Encoding.UTF8.GetBytes("file:///home/user/doc.txt")));
        Assert.Equal(new[] { "/x" }, ClipboardOffer.ParseFiles("text/uri-list", Encoding.UTF8.GetBytes("# comment\r\nfile://localhost/x\r\n")));
        // A web link, another computer, or a mixed list is not a file copy; the text is recorded instead.
        Assert.Null(ClipboardOffer.ParseFiles("text/uri-list", Encoding.UTF8.GetBytes("https://example.com/\r\n")));
        Assert.Null(ClipboardOffer.ParseFiles("text/uri-list", Encoding.UTF8.GetBytes("file://otherhost/x\r\n")));
        Assert.Null(ClipboardOffer.ParseFiles("text/uri-list", Encoding.UTF8.GetBytes("file:///a\r\nhttps://example.com/\r\n")));
        var link = Read(new() { ["text/uri-list"] = Encoding.UTF8.GetBytes("https://example.com/\r\n"), ["text/plain"] = Encoding.UTF8.GetBytes("https://example.com/") });
        Assert.Equal(ClipKind.Text, link!.Kind);
        // Paths survive the round trip through a URI, whatever their characters.
        foreach (var path in new[] { "/tmp/a b.txt", "/tmp/ملف ثانٍ.txt", "/tmp/100% #1?.txt", "/tmp/emoji 😀.png" })
        {
            Assert.Equal(path, ClipboardOffer.LocalPath(ClipboardOffer.FileUri(path)));
        }
    }

    [Fact]
    public void TextIsDecodedStrictly()
    {
        Assert.Equal("مرحبا", ClipboardOffer.Decode("UTF8_STRING", Encoding.UTF8.GetBytes("مرحبا\0")));
        Assert.Equal("café", ClipboardOffer.Decode("STRING", new byte[] { 0x63, 0x61, 0x66, 0xE9 }));
        Assert.Null(ClipboardOffer.Decode("text/plain;charset=utf-8", new byte[] { 0x63, 0xE9 }));
        // Invalid UTF-8 in the best type falls back to the next one rather than being altered.
        Assert.Equal("ok", Read(new() { ["text/plain;charset=utf-8"] = new byte[] { 0xFF }, ["UTF8_STRING"] = Encoding.UTF8.GetBytes("ok") })!.Text);
    }

    [Fact]
    public void WaylandRequestsAreEncodedAsTheProtocolSays()
    {
        // wl_display.get_registry(new_id 2): object 1, opcode 1, size 12.
        Assert.Equal(new byte[] { 1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0 }, WaylandDataControl.Encode(1, 1, 2u));
        // A string carries its length with the NUL and is padded to four bytes.
        var offer = WaylandDataControl.Encode(5, 0, "text/plain");
        Assert.Equal(8 + 4 + 12, offer.Length);
        Assert.Equal(11, BitConverter.ToInt32(offer, 8));
        Assert.Equal("text/plain\0\0", Encoding.UTF8.GetString(offer, 12, 12));
        Assert.Equal((uint)offer.Length << 16, BitConverter.ToUInt32(offer, 4));
        // wl_registry.bind(name, interface, version, new_id).
        var bind = WaylandDataControl.Encode(2, 0, 7u, WaylandDataControl.ExtManager, 1u, 9u);
        Assert.Equal(7u, BitConverter.ToUInt32(bind, 8));
        Assert.Equal((uint)WaylandDataControl.ExtManager.Length + 1, BitConverter.ToUInt32(bind, 12));
        Assert.Equal(9u, BitConverter.ToUInt32(bind, bind.Length - 4));
        Assert.Equal(0, bind.Length % 4);
    }
}
