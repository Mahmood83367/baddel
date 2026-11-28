using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Baddel.Core;

/// <summary>The files a release offers, one per way of installing Baddel.</summary>
public enum UpdatePackageKind
{
    /// <summary><c>Baddel-&lt;version&gt;-macos-universal.pkg</c></summary>
    MacosInstaller,
    /// <summary><c>Baddel-&lt;version&gt;-windows-x64.zip</c></summary>
    WindowsPortable,
    /// <summary><c>baddel_&lt;version&gt;_amd64.deb</c></summary>
    LinuxDeb,
    /// <summary><c>Baddel-&lt;version&gt;-linux-x64-prototype.tar.gz</c></summary>
    LinuxArchive,
}

public static class UpdatePackageKindExtensions
{
    public static string FileName(this UpdatePackageKind kind, string version) => kind switch
    {
        UpdatePackageKind.MacosInstaller => $"Baddel-{version}-macos-universal.pkg",
        UpdatePackageKind.WindowsPortable => $"Baddel-{version}-windows-x64.zip",
        UpdatePackageKind.LinuxDeb => $"baddel_{version}_amd64.deb",
        _ => $"Baddel-{version}-linux-x64-prototype.tar.gz",
    };

    /// <summary>Whether the operating system can check who published this file.</summary>
    public static bool HasPlatformSignature(this UpdatePackageKind kind) => kind == UpdatePackageKind.MacosInstaller;

    /// <summary>The manifest's platform name for this kind of file.</summary>
    public static string ManifestPlatform(this UpdatePackageKind kind) => kind switch
    {
        UpdatePackageKind.MacosInstaller => "macos",
        UpdatePackageKind.WindowsPortable => "windows",
        UpdatePackageKind.LinuxDeb => "linux-deb",
        _ => "linux",
    };
}

/// <summary>One downloadable file of a release, as an in-app update needs to know it.</summary>
public sealed record InstallablePackage(
    UpdatePackageKind Kind, string Version, string FileName, string Url, long Size, string Sha256, string ReleasePage);

public enum UpdateOfferKind
{
    UpToDate,
    Installable,
    ManualOnly,
}

/// <param name="Latest">The newest version on the channel, if any.</param>
/// <param name="Reason">For <see cref="UpdateOfferKind.ManualOnly"/>: a stable code.</param>
public sealed record UpdateOfferResult(
    UpdateOfferKind Kind, string? Latest = null, InstallablePackage? Package = null, string? ReleasePage = null, string? Reason = null);

/// <summary>
/// The rules that decide whether a release can be installed from inside the app.
/// The macOS implementation is <c>UpdateInstall.swift</c>; both run
/// <c>shared/fixtures/update-offers.json</c>.
///
/// Trust never comes from the download location alone. A macOS installer package
/// is checked by macOS against the publisher's Developer ID. The Windows ZIP and
/// the Linux packages carry no publisher signature the system could check, so
/// they are only installed when an update manifest signed with a trusted update
/// key names exactly that file, size and SHA-256.
/// </summary>
public static class UpdateOffer
{
    public static string ManifestName(UpdateChannel channel) => $"baddel-update-{channel.ToString().ToLowerInvariant()}.json";

    public static string SignatureName(UpdateChannel channel) => ManifestName(channel) + ".sig";

    public static UpdateOfferResult? Evaluate(
        string releasesJson, string current, UpdateChannel channel, UpdatePackageKind kind, bool canVerifyManifests)
    {
        var currentVersion = SemanticVersion.Parse(current);
        if (currentVersion is null) return null;
        try
        {
            using var document = JsonDocument.Parse(releasesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            SemanticVersion? newest = null;
            JsonElement newestRelease = default;
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (release.GetProperty("draft").GetBoolean()) continue;
                var url = release.GetProperty("html_url").GetString() ?? string.Empty;
                if (!url.StartsWith(UpdateCheck.OfficialReleasePrefix, StringComparison.Ordinal)) continue;
                var version = SemanticVersion.Parse(release.GetProperty("tag_name").GetString() ?? string.Empty);
                if (version is null) continue;
                var preview = release.GetProperty("prerelease").GetBoolean() || version.IsPrerelease;
                if (channel == UpdateChannel.Stable && preview) continue;
                if (newest is null || newest.CompareTo(version) < 0)
                {
                    newest = version;
                    newestRelease = release;
                }
            }
            if (newest is null) return new UpdateOfferResult(UpdateOfferKind.UpToDate);
            if (currentVersion.CompareTo(newest) >= 0) return new UpdateOfferResult(UpdateOfferKind.UpToDate, newest.ToString());

            var latest = newest.ToString();
            var page = newestRelease.GetProperty("html_url").GetString()!;
            var tag = newestRelease.GetProperty("tag_name").GetString()!;
            UpdateOfferResult Manual(string reason) => new(UpdateOfferKind.ManualOnly, latest, null, page, reason);

            var wanted = kind.FileName(latest);
            var names = new HashSet<string>(StringComparer.Ordinal);
            JsonElement? asset = null;
            if (newestRelease.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var candidate in assets.EnumerateArray())
                {
                    var name = candidate.GetProperty("name").GetString() ?? string.Empty;
                    names.Add(name);
                    if (name == wanted && asset is null) asset = candidate;
                }
            }
            if (asset is not { } found) return Manual("noPackageForThisSystem");
            // The file must be this release's own download, with a size and GitHub's SHA-256.
            var expectedUrl = UpdateCheck.OfficialReleasePrefix + "download/" + tag + "/" + wanted;
            if (found.GetProperty("browser_download_url").GetString() != expectedUrl) return Manual("untrustedLocation");
            var size = found.GetProperty("size").GetInt64();
            var digest = found.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : string.Empty;
            if (size <= 0 || !digest.StartsWith("sha256:", StringComparison.Ordinal)) return Manual("noChecksum");
            var sha256 = digest["sha256:".Length..].ToLowerInvariant();
            if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)) return Manual("noChecksum");

            if (!kind.HasPlatformSignature())
            {
                // No publisher signature the system could check: a signed manifest is required.
                if (!canVerifyManifests) return Manual("noTrustedUpdateKey");
                if (!names.Contains(ManifestName(channel)) || !names.Contains(SignatureName(channel))) return Manual("noSignedManifest");
            }
            return new UpdateOfferResult(
                UpdateOfferKind.Installable, latest, new InstallablePackage(kind, latest, wanted, expectedUrl, size, sha256, page), page);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Why an update cannot be installed from inside the app, in words.</summary>
    public static string Describe(string? reason) => reason switch
    {
        "noPackageForThisSystem" => "This release has no package for this kind of installation.",
        "untrustedLocation" => "The release's download is not in the expected place.",
        "noChecksum" => "The release does not state a size and SHA-256 for its download.",
        "noTrustedUpdateKey" =>
            "This build has no update signing key to check a download against, so it does not install updates itself.",
        "noSignedManifest" => "This release carries no signed update manifest.",
        _ => "This release cannot be installed from inside Baddel.",
    };

    /// <summary>Why a manifest was refused, in words.</summary>
    public static string Describe(ManifestFailure failure) => failure switch
    {
        ManifestFailure.NoTrustedKey => "this build has no update signing key",
        ManifestFailure.BadSignature => "the update manifest is not signed by a trusted key",
        ManifestFailure.Malformed or ManifestFailure.UnsupportedSchema => "the update manifest cannot be read",
        ManifestFailure.WrongChannel => "the update manifest is for another channel",
        ManifestFailure.NotNewer => "the update manifest is not for a newer version",
        ManifestFailure.NoPackageForThisSystem => "the update manifest has no package for this system",
        ManifestFailure.UntrustedLocation => "the update manifest points outside the official releases",
        _ => "the download is not the file the update manifest describes",
    };

    /// <summary>
    /// For a package that depends on a manifest: the manifest must be validly signed,
    /// for this channel, newer than the running version, and must name exactly the
    /// file the release offers. Returns <c>null</c> when all of that holds.
    /// </summary>
    public static ManifestFailure? Confirm(
        InstallablePackage package, byte[] manifest, byte[] signatureDer, IReadOnlyList<byte[]> trustedKeys, UpdateChannel channel,
        string current, string arch, string osVersion)
    {
        var (verified, failure) = UpdateManifest.Verified(manifest, signatureDer, trustedKeys, channel, current);
        if (verified is null) return failure ?? ManifestFailure.Malformed;
        if (verified.Version != package.Version) return ManifestFailure.NotNewer;
        var entry = verified.Package(package.Kind.ManifestPlatform(), arch, osVersion);
        if (entry is null) return ManifestFailure.NoPackageForThisSystem;
        if (entry.Url != package.Url) return ManifestFailure.UntrustedLocation;
        if (entry.Size != package.Size || !entry.Sha256.Equals(package.Sha256, StringComparison.OrdinalIgnoreCase)) return ManifestFailure.HashMismatch;
        return null;
    }
}

/// <summary>
/// Checks a downloaded file against the size and SHA-256 it must have. The file is
/// read as a stream, so a large package is never held in memory.
/// </summary>
public static class UpdateFile
{
    public static (string Hex, long Size)? Sha256(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var hash = SHA256.HashData(stream);
            return (Convert.ToHexString(hash).ToLowerInvariant(), stream.Length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool Matches(string path, InstallablePackage package) =>
        Sha256(path) is { } actual && actual.Size == package.Size && actual.Hex == package.Sha256;
}

public enum UpdateStage
{
    /// <summary>The package is downloaded and verified; installation has not started.</summary>
    Verified,
    /// <summary>The package was handed to the installer, or the swap was started.</summary>
    Installing,
}

public enum UpdateResolution
{
    Nothing,
    /// <summary>The running version is the one that was being installed, or newer.</summary>
    Completed,
    /// <summary>The package is still there and intact; installing can be offered again.</summary>
    Resumable,
    /// <summary>The record or its package is unusable and was removed.</summary>
    Discarded,
}

/// <summary>
/// What is known about an update in progress, kept in a small file so that an
/// interrupted download or installation can be picked up or cleaned up at the next
/// start. It records a version and a file name, nothing else.
/// </summary>
public sealed record UpdateState(string Version, string FileName, UpdateStage Stage, string From)
{
    public const string RecordName = "state.json";
    public const string PartialSuffix = ".partial";

    private sealed record Stored(string version, string fileName, string stage, string from);

    public static UpdateState? Load(string directory)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(Path.Combine(directory, RecordName)));
            if (stored is null || stored.version is null || stored.fileName is null) return null;
            if (!Enum.TryParse<UpdateStage>(stored.stage, true, out var stage)) return null;
            return new UpdateState(stored.version, stored.fileName, stage, stored.from ?? string.Empty);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, RecordName + ".tmp");
        File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(Version, FileName, Stage.ToString().ToLowerInvariant(), From)));
        File.Move(temporary, Path.Combine(directory, RecordName), overwrite: true);
    }

    /// <summary>
    /// Removes everything the updater keeps in its folder: the record, the package,
    /// staging folders and unfinished downloads. Nothing else lives there.
    /// </summary>
    public static void Clear(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            try
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Called at start. Unfinished downloads are always removed. A recorded update
    /// is finished if the running version has reached it, offered again if its
    /// verified package is still intact, and discarded otherwise.
    /// </summary>
    public static (UpdateResolution Resolution, UpdateState? State) Resolve(
        string directory, string runningVersion, Func<string, UpdateState, bool> isIntact)
    {
        if (!Directory.Exists(directory)) return (UpdateResolution.Nothing, null);
        foreach (var partial in Directory.EnumerateFiles(directory, "*" + PartialSuffix))
        {
            try { File.Delete(partial); } catch (IOException) { }
        }
        if (!File.Exists(Path.Combine(directory, RecordName))) return (UpdateResolution.Nothing, null);
        var state = Load(directory);
        var target = state is null ? null : SemanticVersion.Parse(state.Version);
        var running = SemanticVersion.Parse(runningVersion);
        if (state is null || target is null || running is null
            || state.FileName.Contains('/') || state.FileName.Contains('\\') || state.FileName.StartsWith('.'))
        {
            Clear(directory);
            return (UpdateResolution.Discarded, null);
        }
        if (running.CompareTo(target) >= 0)
        {
            Clear(directory);
            return (UpdateResolution.Completed, state);
        }
        var package = Path.Combine(directory, state.FileName);
        if (!File.Exists(package) || !isIntact(package, state))
        {
            Clear(directory);
            return (UpdateResolution.Discarded, null);
        }
        return (UpdateResolution.Resumable, state);
    }
}

/// <summary>
/// Replaces the files of a portable installation with a new version, keeping the
/// old files until the new version has started. Used where Baddel owns its own
/// folder: the extracted Windows ZIP and the per-user Linux installation. A
/// package manager's files are never touched this way.
///
/// The old files are moved aside, not deleted: on Windows a running program can be
/// renamed but not overwritten. If anything fails half-way, what was moved is
/// moved back, so the folder is either entirely the old version or entirely the
/// new one.
/// </summary>
public static class DirectorySwap
{
    /// <summary>
    /// Extracts a ZIP that holds exactly one top-level folder and returns that
    /// folder. Entries that would land outside the target are refused.
    /// </summary>
    public static string? ExtractSingleFolderZip(string zipPath, string targetDirectory)
    {
        try
        {
            Directory.CreateDirectory(targetDirectory);
            var root = Path.GetFullPath(targetDirectory) + Path.DirectorySeparatorChar;
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                var destination = Path.GetFullPath(Path.Combine(targetDirectory, entry.FullName));
                if (!destination.StartsWith(root, StringComparison.Ordinal)) return null;
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, overwrite: false);
            }
            var folders = Directory.GetDirectories(targetDirectory);
            return folders.Length == 1 && Directory.GetFiles(targetDirectory).Length == 0 ? folders[0] : null;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Checks the <c>SHA256SUMS.txt</c> inside an extracted package: every listed
    /// file is present with that hash.
    /// </summary>
    public static bool InnerChecksumsHold(string folder)
    {
        var sums = Path.Combine(folder, "SHA256SUMS.txt");
        if (!File.Exists(sums)) return false;
        var listed = 0;
        foreach (var line in File.ReadAllLines(sums))
        {
            if (line.Trim().Length == 0) continue;
            var parts = line.Split("  ", 2);
            if (parts.Length != 2 || parts[1].Contains("..")) return false;
            var actual = UpdateFile.Sha256(Path.Combine(folder, parts[1].Replace('/', Path.DirectorySeparatorChar)));
            if (actual is null || !actual.Value.Hex.Equals(parts[0], StringComparison.OrdinalIgnoreCase)) return false;
            listed++;
        }
        return listed > 0;
    }

    /// <summary>In the backup folder: the names the new version added, one per line.</summary>
    private const string AddedList = ".baddel-added";

    /// <summary>Renames a file or a folder; both must be on the same volume.</summary>
    private static void MoveEntry(string from, string to)
    {
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to);
    }

    /// <summary>
    /// Extracts a gzip-compressed tar archive that holds exactly one top-level
    /// folder and returns that folder. Only regular files and folders are
    /// accepted: a link, a device or an entry outside the target refuses the whole
    /// archive.
    /// </summary>
    public static string? ExtractSingleFolderTarGz(string archivePath, string targetDirectory)
    {
        try
        {
            Directory.CreateDirectory(targetDirectory);
            var root = Path.GetFullPath(targetDirectory) + Path.DirectorySeparatorChar;
            using var file = File.OpenRead(archivePath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new System.Formats.Tar.TarReader(gzip);
            while (reader.GetNextEntry() is { } entry)
            {
                var destination = Path.GetFullPath(Path.Combine(targetDirectory, entry.Name));
                if (!(destination + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.Ordinal)) return null;
                switch (entry.EntryType)
                {
                    case System.Formats.Tar.TarEntryType.Directory:
                        Directory.CreateDirectory(destination);
                        break;
                    case System.Formats.Tar.TarEntryType.RegularFile or System.Formats.Tar.TarEntryType.V7RegularFile:
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        entry.ExtractToFile(destination, overwrite: false);
                        break;
                    case System.Formats.Tar.TarEntryType.ExtendedAttributes or System.Formats.Tar.TarEntryType.GlobalExtendedAttributes:
                        break;
                    default:
                        return null;
                }
            }
            var folders = Directory.GetDirectories(targetDirectory);
            return folders.Length == 1 && Directory.GetFiles(targetDirectory).Length == 0 ? folders[0] : null;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Moves every top-level entry of <paramref name="newFolder"/> into
    /// <paramref name="installFolder"/>, first moving the entry it replaces into
    /// <paramref name="backupFolder"/>. Returns <c>false</c>, with everything put
    /// back, if any step fails.
    /// </summary>
    public static bool Apply(string installFolder, string newFolder, string backupFolder)
    {
        var moved = new List<(string From, string To)>();
        try
        {
            Directory.CreateDirectory(backupFolder);
            foreach (var entry in Directory.EnumerateFileSystemEntries(newFolder).ToList())
            {
                var name = Path.GetFileName(entry);
                var installed = Path.Combine(installFolder, name);
                if (File.Exists(installed) || Directory.Exists(installed))
                {
                    var kept = Path.Combine(backupFolder, name);
                    MoveEntry(installed, kept);
                    moved.Add((kept, installed));
                }
                else
                {
                    // Something the old version did not have: noted, so a rollback removes it.
                    File.AppendAllText(Path.Combine(backupFolder, AddedList), name + "\n");
                }
                MoveEntry(entry, installed);
                moved.Add((installed, entry));
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            for (var index = moved.Count - 1; index >= 0; index--)
            {
                try { MoveEntry(moved[index].From, moved[index].To); }
                catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
            }
            return false;
        }
    }

    /// <summary>
    /// Puts the old version back: every entry kept in the backup folder returns to
    /// the installation folder, replacing what the update put there.
    /// </summary>
    public static bool Rollback(string installFolder, string backupFolder)
    {
        if (!Directory.Exists(backupFolder)) return false;
        try
        {
            var addedList = Path.Combine(backupFolder, AddedList);
            if (File.Exists(addedList))
            {
                foreach (var name in File.ReadAllLines(addedList))
                {
                    if (name.Length == 0 || name.Contains('/') || name.Contains('\\') || name.StartsWith('.')) continue;
                    var added = Path.Combine(installFolder, name);
                    if (Directory.Exists(added)) Directory.Delete(added, recursive: true);
                    else File.Delete(added);
                }
                File.Delete(addedList);
            }
            foreach (var kept in Directory.EnumerateFileSystemEntries(backupFolder).ToList())
            {
                var installed = Path.Combine(installFolder, Path.GetFileName(kept));
                var aside = installed + ".failed-update";
                if (File.Exists(installed) || Directory.Exists(installed)) MoveEntry(installed, aside);
                MoveEntry(kept, installed);
                try
                {
                    if (Directory.Exists(aside)) Directory.Delete(aside, recursive: true);
                    else if (File.Exists(aside)) File.Delete(aside);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // A file still in use is left under its ".failed-update" name.
                }
            }
            Directory.Delete(backupFolder, recursive: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The new version has started: the old files are no longer needed.</summary>
    public static void Commit(string backupFolder)
    {
        try
        {
            if (Directory.Exists(backupFolder)) Directory.Delete(backupFolder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next start.
        }
    }
}

public enum PortableStart
{
    Nothing,
    /// <summary>A verified package is waiting; installing can be offered.</summary>
    ReadyToInstall,
    /// <summary>The new version is running; the old files were removed.</summary>
    Finished,
    /// <summary>An installation was cut off; the old version was put back.</summary>
    RolledBack,
}

/// <summary>
/// The steps of updating a portable installation, in the order they happen:
/// <see cref="Stage"/> unpacks the verified package into a work folder inside the
/// installation folder (the same volume, so files can be renamed into place),
/// <see cref="Swap"/> exchanges old and new, the caller checks that the new
/// version starts and calls <see cref="Undo"/> if it does not, and the new
/// version's <see cref="AtStart"/> removes the old files.
/// </summary>
public static class PortableUpdate
{
    public const string WorkFolderName = ".baddel-update";
    public const string NewName = "new";
    public const string PreviousName = "previous";
    private const string FinishedMarker = "finished";

    /// <summary>
    /// Checks the package once more, unpacks it, and checks what came out: one
    /// folder named after the release, whose own checksum list holds. Returns the
    /// unpacked folder, or <c>null</c> with the work folder removed.
    /// </summary>
    public static string? Stage(string packageFile, string workFolder, InstallablePackage package)
    {
        if (!UpdateFile.Matches(packageFile, package)) return null;
        DeleteFolder(workFolder);
        string? folder;
        string expected;
        switch (package.Kind)
        {
            case UpdatePackageKind.WindowsPortable:
                folder = DirectorySwap.ExtractSingleFolderZip(packageFile, Path.Combine(workFolder, NewName));
                expected = Path.GetFileNameWithoutExtension(package.Kind.FileName(package.Version));
                break;
            case UpdatePackageKind.LinuxArchive:
                folder = DirectorySwap.ExtractSingleFolderTarGz(packageFile, Path.Combine(workFolder, NewName));
                expected = package.Kind.FileName(package.Version)[..^".tar.gz".Length];
                break;
            default:
                return null;
        }
        if (folder is null || Path.GetFileName(folder) != expected || !DirectorySwap.InnerChecksumsHold(folder))
        {
            DeleteFolder(workFolder);
            return null;
        }
        return folder;
    }

    /// <summary>Exchanges the installed files for the staged ones, keeping the old ones in the work folder.</summary>
    public static bool Swap(string installFolder, string workFolder)
    {
        var staged = StagedFolder(workFolder);
        return staged is not null && DirectorySwap.Apply(installFolder, staged, Path.Combine(workFolder, PreviousName));
    }

    /// <summary>Puts the old version back and removes the work folder.</summary>
    public static bool Undo(string installFolder, string workFolder)
    {
        var restored = DirectorySwap.Rollback(installFolder, Path.Combine(workFolder, PreviousName));
        if (restored) DeleteFolder(workFolder);
        return restored;
    }

    /// <summary>
    /// Called when the app starts, before anything else about updates. Finishes a
    /// completed update, puts the old version back after one that was cut off, and
    /// removes downloads that are unfinished or no longer intact.
    /// </summary>
    public static PortableStart AtStart(
        string installFolder, string updatesDirectory, string runningVersion, Func<string, UpdateState, bool> isIntact)
    {
        var work = Path.Combine(installFolder, WorkFolderName);
        var previous = Path.Combine(work, PreviousName);
        var marker = Path.Combine(work, FinishedMarker);
        var (resolution, state) = UpdateState.Resolve(updatesDirectory, runningVersion, isIntact);
        try
        {
            if (resolution == UpdateResolution.Completed)
            {
                // Entries a cut-off swap had not moved yet are moved now.
                if (StagedFolder(work) is { } staged && Directory.Exists(previous)) DirectorySwap.Apply(installFolder, staged, previous);
                if (Directory.Exists(work)) File.WriteAllText(marker, string.Empty);
                RemoveFinished(work);
                return PortableStart.Finished;
            }
            if (File.Exists(marker))
            {
                // A finished update whose old files could not be removed last time.
                RemoveFinished(work);
                return resolution == UpdateResolution.Resumable ? PortableStart.ReadyToInstall : PortableStart.Nothing;
            }
            if (Directory.Exists(previous))
            {
                // The swap was cut off: the old files go back where they were.
                Undo(installFolder, work);
                if (resolution == UpdateResolution.Resumable && state is not null)
                {
                    (state with { Stage = UpdateStage.Verified }).Save(updatesDirectory);
                }
                return PortableStart.RolledBack;
            }
            DeleteFolder(work);
            return resolution == UpdateResolution.Resumable ? PortableStart.ReadyToInstall : PortableStart.Nothing;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return PortableStart.Nothing;
        }
    }

    /// <summary>
    /// Removes the work folder of a finished update, the old files first. If one
    /// of them is still in use, the marker stays, so the next start tries again
    /// and never mistakes the leftovers for an update that was cut off.
    /// </summary>
    private static void RemoveFinished(string workFolder)
    {
        var previous = Path.Combine(workFolder, PreviousName);
        DeleteFolder(previous);
        if (!Directory.Exists(previous)) DeleteFolder(workFolder);
    }

    private static string? StagedFolder(string workFolder)
    {
        var parent = Path.Combine(workFolder, NewName);
        if (!Directory.Exists(parent)) return null;
        var folders = Directory.GetDirectories(parent);
        return folders.Length == 1 ? folders[0] : null;
    }

    public static void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next start.
        }
    }
}
