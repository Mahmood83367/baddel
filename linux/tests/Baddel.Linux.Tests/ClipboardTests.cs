using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Baddel.Linux.Clipboard;
using Xunit;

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
    public void RecordsTextExactlyNewestFirstAndKeepsItAcrossReloads()
    {
        var store = NewStore();
        var arabic = "مرحبا بالعالم – Baddel ١٢٣ 😀\r\nسطر ثانٍ‏";
        Assert.Equal(AddOutcome.Added, store.Add(ClipCapture.ForText("hello")));
        Assert.Equal(AddOutcome.Added, store.Add(ClipCapture.ForText(arabic)));

        var reopened = new ClipboardStore(store.Root).Load();
        Assert.Equal(new[] { arabic, "hello" }, reopened.Select(entry => entry.Text));
        Assert.Equal("مرحبا بالعالم – Baddel ١٢٣ 😀 سطر ثانٍ‏", reopened[0].Title);
        Assert.Equal(arabic, store.Resolve(reopened[0].Id).Text);
    }

    [Fact]
    public void TheFolderAndEveryFileAreOwnerOnly()
    {
        var store = NewStore();
        store.Add(ClipCapture.ForText("synthetic"));
        store.Add(ClipCapture.ForImage(new byte[] { 1, 2, 3 }, "image/png"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(store.Root));
        foreach (var file in Directory.GetFiles(store.Root, "*", SearchOption.AllDirectories))
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    [Fact]
    public void AFolderOthersCanEnterIsNotUsed()
    {
        var root = Path.Combine(work.FullName, "open");
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        var store = new ClipboardStore(root);
        Assert.Equal(AddOutcome.Failed, store.Add(ClipCapture.ForText("synthetic")));
        Assert.Empty(Directory.GetFiles(root));

        var link = Path.Combine(work.FullName, "link");
        var target = Path.Combine(work.FullName, "target");
        Directory.CreateDirectory(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateSymbolicLink(link, target);
        Assert.Equal(AddOutcome.Failed, new ClipboardStore(link).Add(ClipCapture.ForText("synthetic")));
    }

    [Fact]
    public void TheSameCopyMovesItsEntryToTheTopInsteadOfAddingAnother()
    {
        var store = NewStore();
        store.Add(ClipCapture.ForText("one"));
        store.Add(ClipCapture.ForImage(new byte[] { 9, 9, 9 }, "image/png"));
        store.Add(ClipCapture.ForText("two"));
        Assert.Equal(AddOutcome.MovedToTop, store.Add(ClipCapture.ForText("one")));
        Assert.Equal(AddOutcome.MovedToTop, store.Add(ClipCapture.ForImage(new byte[] { 9, 9, 9 }, "image/png")));
        var entries = store.Load();
        Assert.Equal(new[] { ClipKind.Image, ClipKind.Text, ClipKind.Text }, entries.Select(entry => entry.Kind));
        Assert.Equal(new[] { "one", "two" }, entries.Where(entry => entry.Kind == ClipKind.Text).Select(entry => entry.Text));
        Assert.Single(Directory.GetFiles(Path.Combine(store.Root, "images")));
        // Different text is a different copy, however similar.
        Assert.Equal(AddOutcome.Added, store.Add(ClipCapture.ForText("one ")));
    }

    [Fact]
    public void LimitsAreThoseOfTheMacHistory()
    {
        var store = NewStore();
        Assert.Equal(AddOutcome.Skipped, store.Add(ClipCapture.ForText(string.Empty)));
        Assert.Equal(AddOutcome.Skipped, store.Add(ClipCapture.ForText(new string('x', ClipboardStore.MaxTextBytes + 1))));
        // The limit is in UTF-8 bytes: 2 bytes per Arabic letter.
        Assert.Equal(AddOutcome.Skipped, store.Add(ClipCapture.ForText(new string('ب', ClipboardStore.MaxTextBytes / 2 + 1))));
        Assert.Equal(AddOutcome.Added, store.Add(ClipCapture.ForText(new string('ب', ClipboardStore.MaxTextBytes / 2))));
        Assert.Equal(AddOutcome.Skipped, store.Add(ClipCapture.ForImage(new byte[ClipboardStore.MaxImageBytes + 1], "image/png")));
        Assert.Equal(AddOutcome.Skipped, store.Add(ClipCapture.ForFiles(Array.Empty<string>())));

        for (var number = 0; number < ClipboardStore.MaxRecent + 5; number++) store.Add(ClipCapture.ForText($"copy {number}"));
        var entries = store.Load();
        Assert.Equal(ClipboardStore.MaxRecent, entries.Count);
        Assert.Equal("copy 104", entries[0].Text);
        Assert.Equal("copy 5", entries[^1].Text);
    }

    [Fact]
    public void ImagesTogetherStayUnder64MegabytesAndDroppedImageDataIsDeleted()
    {
        var store = NewStore();
        var size = 7 * 1024 * 1024;
        for (byte number = 0; number < 10; number++)
        {
            var image = new byte[size];
            image[0] = number;
            Assert.Equal(AddOutcome.Added, store.Add(ClipCapture.ForImage(image, "image/png")));
        }
        var entries = store.Load();
        Assert.Equal(9, entries.Count);
        Assert.Equal(9, Directory.GetFiles(Path.Combine(store.Root, "images")).Length);
        Assert.True(Directory.GetFiles(Path.Combine(store.Root, "images")).Sum(file => new FileInfo(file).Length) <= ClipboardStore.MaxStoredImageBytes);
        var image0 = store.Resolve(entries[0].Id);
        Assert.Equal(9, File.ReadAllBytes(image0.ImagePath!)[0]);
    }

    [Fact]
    public void AMissingFileIsReportedNotRestored()
    {
        var store = NewStore();
        var file = Path.Combine(work.FullName, "gone.txt");
        File.WriteAllText(file, "synthetic");
        store.Add(ClipCapture.ForFiles(new[] { file }));
        var entry = store.Load()[0];
        Assert.Equal(new[] { file }, store.Resolve(entry.Id).Paths);

        File.Delete(file);
        var error = Assert.Throws<ClipboardException>(() => store.Resolve(entry.Id));
        Assert.Equal("An original file is missing or unavailable.", error.Message);
        Assert.Equal("An original file is missing or unavailable.", Assert.Throws<ClipboardException>(() => store.Keep(entry.Id)).Message);
        Assert.Null(store.Load()[0].Copies);
        Assert.False(Directory.Exists(Path.Combine(store.Root, "kept", entry.Id.ToString("N"))));
    }

    [Fact]
    public void AKeptFileCopySurvivesItsOriginalAndClearRecent()
    {
        var store = NewStore();
        var folder = Path.Combine(work.FullName, "originals");
        Directory.CreateDirectory(Path.Combine(folder, "a folder", "inside"));
        var file = Path.Combine(folder, "ملف تجريبي.txt");
        File.WriteAllText(file, "synthetic kept");
        File.WriteAllText(Path.Combine(folder, "a folder", "inside", "deep.txt"), "deep");
        var directory = Path.Combine(folder, "a folder");
        store.Add(ClipCapture.ForFiles(new[] { file, directory }));
        store.Add(ClipCapture.ForText("recent"));
        var entry = store.Load().Single(item => item.Kind == ClipKind.Files);

        store.Keep(entry.Id);
        var kept = store.Load().Single(item => item.Kind == ClipKind.Files);
        Assert.True(kept.IsKept);
        Directory.Delete(folder, recursive: true);

        var restored = store.Resolve(kept.Id).Paths!;
        Assert.Equal("synthetic kept", File.ReadAllText(restored[0]));
        Assert.Equal("deep", File.ReadAllText(Path.Combine(restored[1], "inside", "deep.txt")));
        Assert.StartsWith(Path.Combine(store.Root, "kept"), restored[0]);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(restored[0]));

        // Keeping twice is refused; Clear Recent leaves the kept entry; Delete removes its copy.
        Assert.Throws<ClipboardException>(() => store.Keep(kept.Id));
        store.ClearRecent();
        Assert.Equal(new[] { kept.Id }, store.Load().Select(item => item.Id));
        for (var number = 0; number < ClipboardStore.MaxRecent + 1; number++) store.Add(ClipCapture.ForText($"copy {number}"));
        Assert.Contains(store.Load(), item => item.Id == kept.Id);
        store.Remove(kept.Id);
        Assert.False(Directory.Exists(Path.Combine(store.Root, "kept", kept.Id.ToString("N"))));
    }

    [Fact]
    public void RemoveAndClearRecentDeleteImageData()
    {
        var store = NewStore();
        store.Add(ClipCapture.ForImage(new byte[] { 1 }, "image/png"));
        store.Add(ClipCapture.ForImage(new byte[] { 2 }, "image/jpeg"));
        var images = Path.Combine(store.Root, "images");
        Assert.Equal(2, Directory.GetFiles(images).Length);
        store.Remove(store.Load()[0].Id);
        Assert.Single(Directory.GetFiles(images));
        store.ClearRecent();
        Assert.Empty(Directory.GetFiles(images));
        Assert.Empty(store.Load());
    }

    [Fact]
    public void ADamagedHistoryFileReadsAsEmpty()
    {
        var store = NewStore();
        store.Add(ClipCapture.ForText("synthetic"));
        File.WriteAllText(Path.Combine(store.Root, "history.json"), "{ not json");
        Assert.Empty(store.Load());
    }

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
