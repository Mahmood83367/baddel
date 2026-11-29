using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Baddel.Core;

public enum ClipKind
{
    Text,
    Image,
    Files,
}

/// <summary>One recorded copy. Text and paths are the user's own data and never leave this folder.</summary>
public sealed class ClipEntry
{
    public Guid Id { get; set; }
    public DateTimeOffset Date { get; set; }
    public ClipKind Kind { get; set; }
    public string? Text { get; set; }

    /// <summary>File name inside the store's <c>images</c> folder, its MIME type and SHA-256.</summary>
    public string? ImageFile { get; set; }
    public string? ImageType { get; set; }
    public string? ImageSha256 { get; set; }

    /// <summary>Absolute paths of the copied files, as they were copied.</summary>
    public List<string>? Originals { get; set; }

    /// <summary>After Keep File Copy: the kept copies, relative to the store's <c>kept</c> folder.</summary>
    public List<string>? Copies { get; set; }

    [JsonIgnore]
    public bool IsKept => Kind == ClipKind.Files && Copies is not null;

    /// <summary>What the list shows and what search looks at: the text on one line, or the file names.</summary>
    [JsonIgnore]
    public string Title => Kind switch
    {
        ClipKind.Text => string.Join(" ", (Text ?? string.Empty).Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None)),
        ClipKind.Image => "Image",
        _ => string.Join(", ", (Originals ?? new List<string>()).Select(path => Path.GetFileName(path.TrimEnd('/')))),
    };
}

/// <summary>What a clipboard offered, reduced to the one form that is kept.</summary>
public sealed record ClipCapture(ClipKind Kind, string? Text = null, byte[]? Image = null, string? ImageType = null, IReadOnlyList<string>? Paths = null)
{
    public static ClipCapture ForText(string text) => new(ClipKind.Text, Text: text);
    public static ClipCapture ForImage(byte[] data, string type) => new(ClipKind.Image, Image: data, ImageType: type);
    public static ClipCapture ForFiles(IReadOnlyList<string> paths) => new(ClipKind.Files, Paths: paths);
}

/// <summary>What Copy puts back on the clipboard.</summary>
public sealed record ClipRestore(ClipKind Kind, string? Text = null, string? ImagePath = null, string? ImageType = null, IReadOnlyList<string>? Paths = null);

public enum AddOutcome
{
    Added,
    /// <summary>The same content was already in the history; that entry moved to the top.</summary>
    MovedToTop,
    /// <summary>Empty, or over the size limit for its kind.</summary>
    Skipped,
    Failed,
}

public sealed class ClipboardException : Exception
{
    public ClipboardException(string message)
        : base(message)
    {
    }

    public static ClipboardException MissingFile() => new("An original file is missing or unavailable.");
    public static ClipboardException UnavailableItem() => new("This clipboard item is no longer available.");
}

/// <summary>
/// The local clipboard history: a list of recent copies in <c>history.json</c>, image data
/// in <c>images</c>, and files kept with Keep File Copy in <c>kept</c>. Everything is under
/// one folder (normally <c>$XDG_DATA_HOME/baddel/clipboard</c>) that only its owner can
/// enter; every file in it is readable by its owner only.
///
/// The limits and the meaning of Keep File Copy are those of the macOS history: up to 100
/// recent entries, text up to 256 KB, an image up to 8 MB and all images together up to
/// 64 MB; a kept entry is not removed by Clear Recent and does not count towards the limit.
///
/// The recorder and the history window are separate processes; each change is made under
/// an exclusive lock on <c>lock</c>, on the list as it is on disk at that moment.
/// </summary>
public sealed class ClipboardStore
{
    public const int MaxRecent = 100;
    public const int MaxTextBytes = 256 * 1024;
    public const int MaxImageBytes = 8 * 1024 * 1024;
    public const long MaxStoredImageBytes = 64L * 1024 * 1024;

    private const UnixFileMode OwnerOnlyFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public ClipboardStore(string root)
    {
        Root = root;
    }

    public string Root { get; }

    private string HistoryFile => Path.Combine(Root, "history.json");
    private string Images => Path.Combine(Root, "images");
    private string Kept => Path.Combine(Root, "kept");

    /// <summary>
    /// <c>BADDEL_CLIPBOARD_DIR</c> if set (for checks); on Windows
    /// <c>%LOCALAPPDATA%\Baddel\Clipboard</c>; elsewhere <c>$XDG_DATA_HOME/baddel/clipboard</c>,
    /// normally <c>~/.local/share/baddel/clipboard</c>.
    /// </summary>
    public static string DefaultRoot =>
        Environment.GetEnvironmentVariable("BADDEL_CLIPBOARD_DIR") is { Length: > 0 } custom
            ? custom
            : OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Baddel", "Clipboard")
                : Path.Combine(
                Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } data && Path.IsPathRooted(data)
                    ? data
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
                "baddel", "clipboard");

    /// <summary>When <c>history.json</c> last changed, so a window can tell that it should reload.</summary>
    public DateTime LastWrite => File.Exists(HistoryFile) ? File.GetLastWriteTimeUtc(HistoryFile) : DateTime.MinValue;

    public IReadOnlyList<ClipEntry> Load()
    {
        try
        {
            if (!File.Exists(HistoryFile) || !IsOwnerOnlyFolder(Root)) return Array.Empty<ClipEntry>();
            return JsonSerializer.Deserialize<List<ClipEntry>>(File.ReadAllText(HistoryFile), Json) ?? new List<ClipEntry>();
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return Array.Empty<ClipEntry>();
        }
    }

    public string ImagePath(ClipEntry entry) => Path.Combine(Images, entry.ImageFile ?? "missing");

    /// <summary>Records a new copy at the top. A copy that is already in the history moves that entry to the top instead.</summary>
    public AddOutcome Add(ClipCapture capture, DateTimeOffset? now = null)
    {
        var date = now ?? DateTimeOffset.Now;
        switch (capture.Kind)
        {
            case ClipKind.Text when string.IsNullOrEmpty(capture.Text) || Encoding.UTF8.GetByteCount(capture.Text) > MaxTextBytes:
            case ClipKind.Image when capture.Image is null || capture.Image.Length == 0 || capture.Image.Length > MaxImageBytes || string.IsNullOrEmpty(capture.ImageType):
            case ClipKind.Files when capture.Paths is null || capture.Paths.Count == 0:
                return AddOutcome.Skipped;
        }
        var imageHash = capture.Image is { } bytes ? Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() : null;
        return WithLock(() =>
        {
            var entries = Load().ToList();
            var same = entries.FindIndex(entry => entry.Kind == capture.Kind && capture.Kind switch
            {
                ClipKind.Text => entry.Text == capture.Text,
                ClipKind.Image => entry.ImageSha256 == imageHash && entry.ImageType == capture.ImageType,
                _ => entry.Originals is { } originals && originals.SequenceEqual(capture.Paths!),
            });
            if (same >= 0)
            {
                var existing = entries[same];
                entries.RemoveAt(same);
                existing.Date = date;
                entries.Insert(0, existing);
                return Commit(entries) ? AddOutcome.MovedToTop : AddOutcome.Failed;
            }

            var entry = new ClipEntry { Id = Guid.NewGuid(), Date = date, Kind = capture.Kind };
            string? newImage = null;
            switch (capture.Kind)
            {
                case ClipKind.Text:
                    entry.Text = capture.Text;
                    break;
                case ClipKind.Image:
                    entry.ImageFile = entry.Id.ToString("N") + Extension(capture.ImageType!);
                    entry.ImageType = capture.ImageType;
                    entry.ImageSha256 = imageHash;
                    newImage = Path.Combine(Images, entry.ImageFile);
                    if (!EnsureFolder(Images) || !WriteOwnerOnly(newImage, capture.Image!)) return AddOutcome.Failed;
                    break;
                default:
                    entry.Originals = capture.Paths!.ToList();
                    break;
            }
            entries.Insert(0, entry);
            if (Commit(Pruned(entries))) return AddOutcome.Added;
            if (newImage is not null) TryDelete(newImage);
            return AddOutcome.Failed;
        }, AddOutcome.Failed);
    }

    public void Remove(Guid id)
    {
        if (!WithLock(() => Commit(Load().Where(entry => entry.Id != id).ToList()), false)) throw new ClipboardException("The clipboard history could not be saved.");
    }

    /// <summary>Removes every entry that has not been kept as a file copy.</summary>
    public void ClearRecent()
    {
        if (!WithLock(() => Commit(Load().Where(entry => entry.IsKept).ToList()), false)) throw new ClipboardException("The clipboard history could not be saved.");
    }

    /// <summary>
    /// Keep File Copy: copies the files of a file entry into the store, so that the entry
    /// keeps working after the originals are moved or deleted. Fails, and changes nothing,
    /// if any original is missing.
    /// </summary>
    public void Keep(Guid id)
    {
        ClipboardException? failure = null;
        var saved = WithLock(() =>
        {
            var entries = Load().ToList();
            var index = entries.FindIndex(entry => entry.Id == id);
            if (index < 0 || entries[index] is not { Kind: ClipKind.Files, Copies: null, Originals: { } originals })
            {
                failure = ClipboardException.UnavailableItem();
                return false;
            }
            var relative = id.ToString("N");
            var folder = Path.Combine(Kept, relative);
            var copies = new List<string>();
            try
            {
                foreach (var original in originals)
                {
                    if (!File.Exists(original) && !Directory.Exists(original))
                    {
                        failure = ClipboardException.MissingFile();
                        return false;
                    }
                }
                if (!EnsureFolder(Kept) || Directory.Exists(folder) || File.Exists(folder)) throw new IOException("kept folder");
                CreateInside(folder);
                for (var position = 0; position < originals.Count; position++)
                {
                    var source = originals[position];
                    var info = new FileInfo(source);
                    // A link is copied as what it points to, as on macOS.
                    var resolved = info.LinkTarget is not null ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? source : source;
                    var name = Path.GetFileName(source.TrimEnd('/'));
                    var parent = Path.Combine(folder, position.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    CreateInside(parent);
                    var target = Path.Combine(parent, name);
                    if (Directory.Exists(resolved)) CopyFolder(resolved, target);
                    else CopyFile(resolved, target);
                    copies.Add($"{relative}/{position}/{name}");
                }
                entries[index].Copies = copies;
                if (Commit(entries)) return true;
                throw new IOException("commit");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                TryDeleteFolder(folder);
                failure ??= exception is FileNotFoundException or DirectoryNotFoundException
                    ? ClipboardException.MissingFile()
                    : new ClipboardException("The files could not be copied.");
                return false;
            }
        }, false);
        if (!saved) throw failure ?? new ClipboardException("The files could not be copied.");
    }

    /// <summary>
    /// What Copy needs to put an entry back. A file entry whose files are gone is refused with
    /// a message, rather than putting a reference to nothing on the clipboard.
    /// </summary>
    public ClipRestore Resolve(Guid id)
    {
        var entry = Load().FirstOrDefault(item => item.Id == id) ?? throw ClipboardException.UnavailableItem();
        switch (entry.Kind)
        {
            case ClipKind.Text:
                return new ClipRestore(ClipKind.Text, Text: entry.Text);
            case ClipKind.Image:
                var image = ImagePath(entry);
                if (!File.Exists(image)) throw ClipboardException.UnavailableItem();
                return new ClipRestore(ClipKind.Image, ImagePath: image, ImageType: entry.ImageType);
            default:
                var paths = entry.Copies is { } copies
                    ? copies.Select(copy => Path.Combine(Kept, copy.Replace('/', Path.DirectorySeparatorChar))).ToList()
                    : entry.Originals ?? new List<string>();
                if (paths.Count == 0 || !paths.All(path => File.Exists(path) || Directory.Exists(path)))
                {
                    throw entry.Copies is null ? ClipboardException.MissingFile() : ClipboardException.UnavailableItem();
                }
                return new ClipRestore(ClipKind.Files, Paths: paths);
        }
    }

    private List<ClipEntry> Pruned(List<ClipEntry> entries)
    {
        long imageBytes = 0;
        var recent = 0;
        var result = new List<ClipEntry>();
        foreach (var entry in entries)
        {
            if (entry.IsKept)
            {
                result.Add(entry);
                continue;
            }
            if (recent >= MaxRecent) continue;
            if (entry.Kind == ClipKind.Image)
            {
                var path = ImagePath(entry);
                var size = File.Exists(path) ? new FileInfo(path).Length : 0;
                if (imageBytes + size > MaxStoredImageBytes) continue;
                imageBytes += size;
            }
            recent++;
            result.Add(entry);
        }
        return result;
    }

    /// <summary>Writes the list, then deletes the image data and kept copies of entries that are no longer in it.</summary>
    private bool Commit(List<ClipEntry> entries)
    {
        var previous = Load();
        if (!EnsureFolder(Root)) return false;
        if (!WriteOwnerOnly(HistoryFile, JsonSerializer.SerializeToUtf8Bytes(entries, Json))) return false;
        var keep = entries.Select(entry => entry.Id).ToHashSet();
        foreach (var gone in previous.Where(entry => !keep.Contains(entry.Id)))
        {
            if (gone.Kind == ClipKind.Image && gone.ImageFile is { } file && IsPlainName(file)) TryDelete(Path.Combine(Images, file));
            if (gone.IsKept) TryDeleteFolder(Path.Combine(Kept, gone.Id.ToString("N")));
        }
        return true;
    }

    /// <summary>Runs a change under the store's lock; <paramref name="failed"/> if the store or the lock is unavailable.</summary>
    private T WithLock<T>(Func<T> action, T failed)
    {
        if (!EnsureFolder(Root)) return failed;
        var path = Path.Combine(Root, "lock");
        var deadline = Environment.TickCount64 + 3000;
        while (true)
        {
            FileStream handle;
            try
            {
                // On Linux .NET takes an exclusive advisory lock (flock) for FileShare.None.
                handle = new FileStream(path, PrivateFile(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (IOException)
            {
                if (Environment.TickCount64 >= deadline) return failed;
                Thread.Sleep(20);
                continue;
            }
            using (handle)
            {
                return action();
            }
        }
    }

    /// <summary>Creates the folder owner-only, or accepts an existing one only if it is a real, owner-only folder.</summary>
    public static bool EnsureFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path) && !File.Exists(path))
            {
                var parent = Path.GetDirectoryName(Path.GetFullPath(path));
                if (parent is not null) Directory.CreateDirectory(parent);
                CreatePrivateFolder(path);
            }
            return IsOwnerOnlyFolder(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// A folder only its owner can enter. On Linux and macOS: mode 0700. On Windows: an
    /// access list that does not inherit from the parent and grants only the current user,
    /// so other accounts, services and administrators without taking ownership get nothing.
    /// Files created inside take that list.
    /// </summary>
    private static void CreatePrivateFolder(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path, OwnerOnlyFolder);
            return;
        }
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("no user");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }

    public static bool IsOwnerOnlyFolder(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            if (!OperatingSystem.IsWindows()) return File.GetUnixFileMode(path) == OwnerOnlyFolder;
            var user = WindowsIdentity.GetCurrent().User;
            var security = info.GetAccessControl();
            if (!security.AreAccessRulesProtected) return false;
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType == AccessControlType.Allow && !rule.IdentityReference.Equals(user)) return false;
            }
            return rules.Count > 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>File options for a new file readable by its owner only (0600; on Windows the folder's access list).</summary>
    private static FileStreamOptions PrivateFile(FileMode mode, FileAccess access, FileShare share = FileShare.Read)
    {
        var options = new FileStreamOptions { Mode = mode, Access = access, Share = share };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnlyFile;
        return options;
    }

    /// <summary>Writes a file readable by its owner only, through a temporary name, so a reader never sees half of it.</summary>
    private static bool WriteOwnerOnly(string path, byte[] data)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, PrivateFile(FileMode.CreateNew, FileAccess.Write)))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return false;
        }
    }

    private static void CopyFile(string source, string target)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read);
        using var output = new FileStream(target, PrivateFile(FileMode.CreateNew, FileAccess.Write));
        input.CopyTo(output);
        // An executable stays executable, for its owner only.
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(source) & UnixFileMode.UserExecute) != 0)
        {
            File.SetUnixFileMode(target, OwnerOnlyFile | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Copies a folder. Links inside it are not followed out of it, and not copied.</summary>
    private static void CopyFolder(string source, string target)
    {
        CreateInside(target);
        foreach (var file in Directory.GetFiles(source))
        {
            if (new FileInfo(file).LinkTarget is not null) continue;
            CopyFile(file, Path.Combine(target, Path.GetFileName(file)));
        }
        foreach (var folder in Directory.GetDirectories(source))
        {
            if (new DirectoryInfo(folder).LinkTarget is not null) continue;
            CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)));
        }
    }

    /// <summary>A folder inside the store: 0700, or on Windows the store's own access list, inherited.</summary>
    private static void CreateInside(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, OwnerOnlyFolder);
    }

    private static bool IsPlainName(string name) => name.Length > 0 && name == Path.GetFileName(name) && name is not "." and not "..";

    private static string Extension(string type) => type switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "image/bmp" => ".bmp",
        "image/tiff" => ".tiff",
        "image/webp" => ".webp",
        _ => ".img",
    };

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null) Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}

