using System;
using System.IO;
using System.Linq;
using Baddel.Core;
using Xunit;

namespace Baddel.Core.Tests;

/// <summary>
/// The clipboard history store, shared by the Linux and Windows apps: limits, the same
/// copy moving to the top, Keep File Copy, missing files and private storage. Synthetic
/// text, bytes and temporary files only; nothing here reads a clipboard.
/// </summary>
public sealed class ClipboardHistoryTests : IDisposable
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
        Assert.True(ClipboardStore.IsOwnerOnlyFolder(store.Root));
        if (OperatingSystem.IsWindows())
        {
            // Only the current user, and not inherited from the parent; files take that list.
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            foreach (var file in Directory.GetFiles(store.Root, "*", SearchOption.AllDirectories))
            {
                var rules = new FileInfo(file).GetAccessControl().GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
                Assert.All(rules.Cast<System.Security.AccessControl.FileSystemAccessRule>(), rule => Assert.Equal(user, rule.IdentityReference));
            }
            return;
        }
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
        // On Windows a plain folder inherits its parent's list (administrators, SYSTEM).
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }
        var store = new ClipboardStore(root);
        Assert.Equal(AddOutcome.Failed, store.Add(ClipCapture.ForText("synthetic")));
        Assert.Empty(Directory.GetFiles(root));
        // Creating links needs a privilege on Windows; the link case is checked elsewhere.
        if (OperatingSystem.IsWindows()) return;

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
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(restored[0]));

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

}
