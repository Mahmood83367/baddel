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
    /// <summary><c>Baddel-&lt;version&gt;-windows-x64-setup.exe</c>, for a copy the installer installed.</summary>
    WindowsSetup,
}

public static class UpdatePackageKindExtensions
{
    public static string FileName(this UpdatePackageKind kind, string version) => kind switch
    {
        UpdatePackageKind.MacosInstaller => $"Baddel-{version}-macos-universal.pkg",
        UpdatePackageKind.WindowsPortable => $"Baddel-{version}-windows-x64.zip",
        UpdatePackageKind.LinuxDeb => $"baddel_{version}_amd64.deb",
        UpdatePackageKind.WindowsSetup => $"Baddel-{version}-windows-x64-setup.exe",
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
        UpdatePackageKind.WindowsSetup => "windows-setup",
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
/// start. Besides the version and the file name it keeps what the release said the
/// file is (size and SHA-256) and the channel it was offered on, written when the
/// download passed its checks. After a restart the waiting file is held to exactly
/// that; it is never trusted for what it happens to contain by then.
/// </summary>
public sealed record UpdateState(
    string Version, string FileName, UpdateStage Stage, string From, long Size = 0, string Sha256 = "", string Channel = "")
{
    public const string RecordName = "state.json";
    public const string PartialSuffix = ".partial";
    /// <summary>The record of a portable update's work folder; see <see cref="PortableUpdate"/>.</summary>
    public const string WorkRecordName = "work.json";

    private sealed record Stored(string? version, string? fileName, string? stage, string? from, long? size, string? sha256, string? channel);

    /// <summary>The record of a package that has just passed its checks.</summary>
    public static UpdateState For(InstallablePackage package, UpdateStage stage, string from, UpdateChannel channel) =>
        new(package.Version, package.FileName, stage, from, package.Size, package.Sha256, channel.ToString().ToLowerInvariant());

    /// <summary>
    /// The package this record describes, if the record is complete: the file name
    /// is the release's own name for that version, and a size and a SHA-256 were
    /// recorded.
    /// </summary>
    public InstallablePackage? Package(UpdatePackageKind kind)
    {
        if (Size <= 0 || Sha256.Length != 64 || !Sha256.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))) return null;
        if (SemanticVersion.Parse(Version) is null || FileName != kind.FileName(Version)) return null;
        return new InstallablePackage(
            kind, Version, FileName, UpdateCheck.OfficialReleasePrefix + $"download/v{Version}/{FileName}", Size, Sha256,
            UpdateCheck.OfficialReleasePrefix + $"tag/v{Version}");
    }

    public static UpdateState? Load(string directory)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(Path.Combine(directory, RecordName)));
            if (stored is null || stored.version is null || stored.fileName is null) return null;
            if (!Enum.TryParse<UpdateStage>(stored.stage, true, out var stage)) return null;
            return new UpdateState(
                stored.version, stored.fileName, stage, stored.from ?? string.Empty, stored.size ?? 0, stored.sha256 ?? string.Empty,
                stored.channel ?? string.Empty);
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
        File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(Version, FileName, Stage.ToString().ToLowerInvariant(), From, Size, Sha256, Channel)));
        File.Move(temporary, Path.Combine(directory, RecordName), overwrite: true);
    }

    /// <summary>
    /// Removes the record, the package and unfinished downloads: the files in the
    /// updater's folder. Folders in it, and the record of a portable update's work
    /// folder, belong to an installation in progress and are left to the code
    /// that owns them.
    /// </summary>
    public static void Clear(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            if (Path.GetFileName(file) == WorkRecordName) continue;
            try
            {
                File.Delete(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Called at start. Unfinished downloads are always removed. A recorded update
    /// is finished if the running version has reached it. It is offered again only
    /// if all of this holds: the record carries the release's size and SHA-256, it
    /// was offered on the channel that is selected now, the waiting file still has
    /// exactly that size and SHA-256, and the platform's own check accepts it.
    /// Otherwise it is discarded.
    /// </summary>
    public static (UpdateResolution Resolution, UpdateState? State) Resolve(
        string directory, string runningVersion, UpdateChannel channel, UpdatePackageKind kind, Func<string, UpdateState, bool> isIntact)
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
        var file = Path.Combine(directory, state.FileName);
        if (state.Package(kind) is not { } expected || state.Channel != channel.ToString().ToLowerInvariant()
            || !File.Exists(file) || !UpdateFile.Matches(file, expected) || !isIntact(file, state))
        {
            Clear(directory);
            return (UpdateResolution.Discarded, null);
        }
        return (UpdateResolution.Resumable, state);
    }
}

/// <summary>What a swap will do, decided before anything is moved.</summary>
/// <param name="Replace">Files of the old version that the new version also has.</param>
/// <param name="Add">Files only the new version has.</param>
/// <param name="Remove">Files only the old version had.</param>
/// <param name="NewFolders">Folders that do not exist yet and will be created.</param>
/// <param name="NewHashes">The SHA-256 of every file the new version brings.</param>
public sealed record SwapPlan(
    IReadOnlyList<string> Replace, IReadOnlyList<string> Add, IReadOnlyList<string> Remove, IReadOnlyList<string> NewFolders,
    IReadOnlyDictionary<string, string> NewHashes);

/// <summary>
/// Replaces the files of a portable installation with a new version, keeping the
/// old files until the new version has started.
///
/// The installation folder may hold other things: Baddel may have been unpacked
/// next to someone's documents. So a swap never works on the folder as a whole.
/// It works on a list of files, and only on files it can prove are Baddel's: a
/// file is replaced or removed only if the installed <c>SHA256SUMS.txt</c> lists
/// it and its contents still have the listed SHA-256. If a file the new version
/// needs to write is in the way and cannot be proven to be Baddel's, nothing is
/// changed at all (<see cref="Plan"/> returns <c>null</c>).
///
/// Old files are moved aside, never deleted: on Windows a running program can be
/// renamed but not overwritten. What was moved is written down first, so a swap
/// that is cut off can be undone later, any number of times.
/// </summary>
public static class DirectorySwap
{
    public const string ChecksumsName = "SHA256SUMS.txt";
    public const string JournalName = "journal.txt";
    public const string KeptName = "files";
    private const string DiscardedName = "discarded";
    private static readonly string[] MainPrograms = { "Baddel.exe", "baddel" };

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

    private static bool IsSafeRelative(string relative) =>
        relative.Length > 0 && !relative.Contains('\\') && !relative.Contains(':')
        && relative.Split('/').All(part => part.Length > 0 && part != "." && part != "..");

    private static string At(string folder, string relative) => Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    private static string? HashOf(string path) => UpdateFile.Sha256(path)?.Hex;

    /// <summary>
    /// Reads a <c>SHA256SUMS.txt</c>: relative path to lower-case SHA-256. Returns
    /// <c>null</c> if the file is missing, empty or not in that form.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? ReadChecksums(string folder)
    {
        try
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in File.ReadAllLines(Path.Combine(folder, ChecksumsName)))
            {
                if (line.Trim().Length == 0) continue;
                var parts = line.Split("  ", 2);
                if (parts.Length != 2 || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit) || !IsSafeRelative(parts[1])) return null;
                if (parts[1] == ChecksumsName) return null;
                result[parts[1]] = parts[0].ToLowerInvariant();
            }
            return result.Count > 0 ? result : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Checks the <c>SHA256SUMS.txt</c> inside an unpacked package: every listed
    /// file is present, is a regular file, and has that hash.
    /// </summary>
    public static bool InnerChecksumsHold(string folder)
    {
        if (ReadChecksums(folder) is not { } listed) return false;
        foreach (var (relative, hash) in listed)
        {
            var path = At(folder, relative);
            if (!File.Exists(path) || IsLink(path) || HashOf(path) != hash) return false;
        }
        return true;
    }

    /// <summary>
    /// Decides what a swap would do, and whether it may happen. Returns
    /// <c>null</c>, with the offending path in <paramref name="conflict"/>, when
    /// the installed files cannot be told apart from other files: there is no
    /// usable installed <c>SHA256SUMS.txt</c>, or a path the new version needs is
    /// taken by a folder, a link, or a file that is not an unchanged file of the
    /// installed version.
    /// </summary>
    public static SwapPlan? Plan(string installFolder, string newFolder, out string? conflict)
    {
        conflict = ChecksumsName;
        var incoming = ReadChecksums(newFolder);
        var installed = ReadChecksums(installFolder);
        var incomingList = At(newFolder, ChecksumsName);
        if (incoming is null || installed is null || HashOf(incomingList) is not { } listHash || IsLink(At(installFolder, ChecksumsName))) return null;

        var hashes = new Dictionary<string, string>(incoming, StringComparer.Ordinal) { [ChecksumsName] = listHash };
        var replace = new List<string>();
        var add = new List<string>();
        var folders = new List<string>();
        // The main program goes last: while the old program is the one that starts,
        // an interrupted swap is recognised and undone.
        foreach (var relative in hashes.Keys.OrderBy(name => MainPrograms.Contains(name) ? 1 : 0).ThenBy(name => name, StringComparer.Ordinal))
        {
            conflict = relative;
            var path = At(installFolder, relative);
            if (Directory.Exists(path)) return null;
            if (File.Exists(path))
            {
                if (IsLink(path)) return null;
                // The installed list itself is Baddel's if it vouches for the files around it.
                if (relative != ChecksumsName && !(installed.TryGetValue(relative, out var known) && HashOf(path) == known)) return null;
                replace.Add(relative);
                continue;
            }
            // Every folder on the way is a real folder, or does not exist yet.
            var parts = relative.Split('/');
            for (var depth = 1; depth < parts.Length; depth++)
            {
                var folder = string.Join('/', parts[..depth]);
                var folderPath = At(installFolder, folder);
                if (File.Exists(folderPath)) return null;
                if (Directory.Exists(folderPath))
                {
                    if (new DirectoryInfo(folderPath).LinkTarget is not null) return null;
                }
                else if (!folders.Contains(folder))
                {
                    folders.Add(folder);
                }
            }
            add.Add(relative);
        }
        // The program that is running must be among the files being replaced.
        if (!replace.Any(name => MainPrograms.Contains(name)))
        {
            conflict = MainPrograms[0];
            return null;
        }
        var remove = new List<string>();
        foreach (var (relative, known) in installed)
        {
            if (hashes.ContainsKey(relative)) continue;
            var path = At(installFolder, relative);
            // A file of the old version that was changed, or is not there, is left alone.
            if (File.Exists(path) && !IsLink(path) && HashOf(path) == known) remove.Add(relative);
        }
        conflict = null;
        return new SwapPlan(replace, add, remove, folders, hashes);
    }

    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to, overwrite: false);
    }

    /// <summary>
    /// Carries out a plan: writes it into <paramref name="backupFolder"/>, then, one
    /// file at a time, moves the old file there and the new file into place. If a
    /// step fails, everything is put back and <c>false</c> is returned.
    /// </summary>
    public static bool Apply(string installFolder, string newFolder, string backupFolder, SwapPlan plan)
    {
        try
        {
            var kept = Path.Combine(backupFolder, KeptName);
            Directory.CreateDirectory(kept);
            var lines = new List<string>();
            lines.AddRange(plan.NewFolders.Select(folder => $"M - {folder}"));
            lines.AddRange(plan.Remove.Select(relative => $"D - {relative}"));
            lines.AddRange(plan.Add.Select(relative => $"A {plan.NewHashes[relative]} {relative}"));
            lines.AddRange(plan.Replace.Select(relative => $"R {plan.NewHashes[relative]} {relative}"));
            var journal = Path.Combine(backupFolder, JournalName);
            File.WriteAllLines(journal + ".tmp", lines);
            File.Move(journal + ".tmp", journal, overwrite: false);

            foreach (var relative in plan.Remove) Move(At(installFolder, relative), At(kept, relative));
            foreach (var relative in plan.Add) Move(At(newFolder, relative), At(installFolder, relative));
            foreach (var relative in plan.Replace)
            {
                Move(At(installFolder, relative), At(kept, relative));
                Move(At(newFolder, relative), At(installFolder, relative));
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            Rollback(installFolder, backupFolder);
            return false;
        }
    }

    /// <summary>
    /// Puts the old version back, from what <see cref="Apply"/> wrote down. A file
    /// the update put in place is taken out only if it still is that file (its
    /// SHA-256); anything else found at such a path is left where it is. Safe to
    /// call again after being interrupted. Returns <c>true</c> once every old
    /// file is back in its place.
    /// </summary>
    public static bool Rollback(string installFolder, string backupFolder)
    {
        var journal = Path.Combine(backupFolder, JournalName);
        if (!File.Exists(journal)) return false;
        try
        {
            var kept = Path.Combine(backupFolder, KeptName);
            var discarded = Path.Combine(backupFolder, DiscardedName);
            var complete = true;
            var created = new List<string>();
            foreach (var line in File.ReadAllLines(journal))
            {
                var parts = line.Split(' ', 3);
                if (parts.Length != 3 || !IsSafeRelative(parts[2])) continue;
                var (kind, hash, relative) = (parts[0], parts[1], parts[2]);
                var installed = At(installFolder, relative);
                var old = At(kept, relative);
                if (kind == "M")
                {
                    created.Add(relative);
                    continue;
                }
                // "R" and "D": nothing to do if the old file was never moved, or is back already.
                if (kind != "A" && !File.Exists(old)) continue;
                if (File.Exists(installed))
                {
                    if (kind == "D" || IsLink(installed) || HashOf(installed) != hash)
                    {
                        // Not what the update put there. It stays, and so does the old file in the backup.
                        if (kind != "A") complete = false;
                        continue;
                    }
                    var aside = At(discarded, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                    File.Move(installed, aside, overwrite: true);
                }
                if (kind != "A") Move(old, installed);
            }
            // Folders the update created are removed again if nothing is in them.
            foreach (var folder in created.OrderByDescending(name => name.Length))
            {
                var path = At(installFolder, folder);
                if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path, recursive: false);
            }
            return complete && (!Directory.Exists(kept) || !Directory.EnumerateFiles(kept, "*", SearchOption.AllDirectories).Any());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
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

/// <param name="Folder">The unpacked new version, when staging succeeded.</param>
/// <param name="Refusal">Otherwise why not: <c>packageMismatch</c>, <c>unfinishedUpdate</c>,
/// <c>notWritable</c>, <c>badPackage</c>, or <c>foreignFile</c> with <paramref name="Conflict"/>.</param>
public sealed record StageResult(string? Folder, string? Refusal = null, string? Conflict = null);

/// <summary>
/// The steps of updating a portable installation, in the order they happen:
/// <see cref="Stage"/> unpacks the verified package into a work folder inside the
/// installation folder (the same volume, so files can be renamed into place),
/// <see cref="Swap"/> exchanges old and new, the caller checks that the new
/// version starts and calls <see cref="Undo"/> if it does not, and the new
/// version's <see cref="AtStart"/> removes the old files.
///
/// The work folder is the only thing this code ever deletes as a whole, so it must
/// be provably its own. It gets a random name when it is created, and that name
/// and a random token are written to <c>work.json</c> in the updater's folder in
/// the user's own application data; the same token is written inside the work
/// folder. A folder is treated as the work folder only if all three agree. A
/// folder that merely has a Baddel-looking name is never touched.
/// </summary>
public static class PortableUpdate
{
    public const string WorkFolderPrefix = ".baddel-update-";
    public const string NewName = "new";
    public const string PreviousName = "previous";
    public const string OwnerName = "owner";
    private const string FinishedMarker = "finished";

    private sealed record WorkRecord(string? folder, string? token);

    /// <summary>
    /// Whether files can be created in a folder. The probe has a random name, is
    /// created only if nothing has that name, and removes itself when closed; no
    /// existing file is opened, written or deleted.
    /// </summary>
    public static bool CanWrite(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, ".baddel-probe-" + Guid.NewGuid().ToString("N"));
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The work folder of this installation, if one exists and is provably this
    /// updater's: named in <c>work.json</c>, directly inside the installation
    /// folder, a real folder, and carrying the same token.
    /// </summary>
    public static string? OwnedWorkFolder(string installFolder, string updatesDirectory)
    {
        try
        {
            var record = JsonSerializer.Deserialize<WorkRecord>(File.ReadAllText(Path.Combine(updatesDirectory, UpdateState.WorkRecordName)));
            if (record?.folder is not { } name || record.token is not { Length: >= 32 } token) return null;
            if (!name.StartsWith(WorkFolderPrefix, StringComparison.Ordinal) || name.Length <= WorkFolderPrefix.Length
                || !name[WorkFolderPrefix.Length..].All(Uri.IsHexDigit))
            {
                return null;
            }
            var folder = Path.Combine(installFolder, name);
            if (!Directory.Exists(folder) || new DirectoryInfo(folder).LinkTarget is not null) return null;
            var owner = Path.Combine(folder, OwnerName);
            return File.Exists(owner) && File.ReadAllText(owner) == token ? folder : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether an owned work folder holds old files that have not been put back or dropped.</summary>
    private static bool HoldsBackup(string workFolder) =>
        File.Exists(Path.Combine(workFolder, PreviousName, DirectorySwap.JournalName)) && !File.Exists(Path.Combine(workFolder, FinishedMarker));

    /// <summary>
    /// Checks a package, unpacks it into <paramref name="targetFolder"/>, which
    /// must not exist yet, and checks what came out: one folder named after the
    /// release, whose own checksum list holds. Returns the unpacked folder.
    /// </summary>
    public static string? Unpack(string packageFile, string targetFolder, InstallablePackage package)
    {
        if (!UpdateFile.Matches(packageFile, package) || Directory.Exists(targetFolder) || File.Exists(targetFolder)) return null;
        string? folder;
        string expected;
        switch (package.Kind)
        {
            case UpdatePackageKind.WindowsPortable:
                folder = DirectorySwap.ExtractSingleFolderZip(packageFile, targetFolder);
                expected = Path.GetFileNameWithoutExtension(package.Kind.FileName(package.Version));
                break;
            case UpdatePackageKind.LinuxArchive:
                folder = DirectorySwap.ExtractSingleFolderTarGz(packageFile, targetFolder);
                expected = package.Kind.FileName(package.Version)[..^".tar.gz".Length];
                break;
            default:
                return null;
        }
        return folder is not null && Path.GetFileName(folder) == expected && DirectorySwap.InnerChecksumsHold(folder) ? folder : null;
    }

    /// <summary>
    /// Prepares an update of the installation in <paramref name="installFolder"/>:
    /// creates the work folder, unpacks the verified package into it, and makes
    /// sure the swap could be carried out without touching a file that is not
    /// Baddel's. Nothing in the installation is changed. An earlier update whose
    /// old files are still set aside is never overwritten: it has to be finished
    /// or undone first (<see cref="AtStart"/>).
    /// </summary>
    public static StageResult Stage(string packageFile, string installFolder, string updatesDirectory, InstallablePackage package)
    {
        if (!UpdateFile.Matches(packageFile, package)) return new StageResult(null, "packageMismatch");
        if (OwnedWorkFolder(installFolder, updatesDirectory) is { } earlier)
        {
            if (HoldsBackup(earlier)) return new StageResult(null, "unfinishedUpdate");
            if (!DeleteWork(earlier, updatesDirectory)) return new StageResult(null, "notWritable");
        }
        try
        {
            string name;
            string work;
            do
            {
                name = WorkFolderPrefix + Guid.NewGuid().ToString("N")[..16];
                work = Path.Combine(installFolder, name);
            }
            while (Directory.Exists(work) || File.Exists(work));
            var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

            // The record first: a folder is only ever treated as the work folder through it.
            Directory.CreateDirectory(updatesDirectory);
            var record = Path.Combine(updatesDirectory, UpdateState.WorkRecordName);
            File.WriteAllText(record + ".tmp", JsonSerializer.Serialize(new WorkRecord(name, token)));
            File.Move(record + ".tmp", record, overwrite: true);
            Directory.CreateDirectory(work);
            using (var owner = new FileStream(Path.Combine(work, OwnerName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owner.Write(System.Text.Encoding.ASCII.GetBytes(token));
            }

            var folder = Unpack(packageFile, Path.Combine(work, NewName), package);
            if (folder is null)
            {
                DeleteWork(work, updatesDirectory);
                return new StageResult(null, "badPackage");
            }
            if (DirectorySwap.Plan(installFolder, folder, out var conflict) is null)
            {
                DeleteWork(work, updatesDirectory);
                return new StageResult(null, "foreignFile", conflict);
            }
            return new StageResult(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new StageResult(null, "notWritable");
        }
    }

    /// <summary>Exchanges the installed files for the staged ones, keeping the old ones in the work folder.</summary>
    public static bool Swap(string installFolder, string updatesDirectory)
    {
        if (OwnedWorkFolder(installFolder, updatesDirectory) is not { } work || HoldsBackup(work)) return false;
        if (StagedFolder(work) is not { } staged || DirectorySwap.Plan(installFolder, staged, out _) is not { } plan) return false;
        return DirectorySwap.Apply(installFolder, staged, Path.Combine(work, PreviousName), plan);
    }

    /// <summary>Puts the old version back and, once it is all back, removes the work folder.</summary>
    public static bool Undo(string installFolder, string updatesDirectory)
    {
        if (OwnedWorkFolder(installFolder, updatesDirectory) is not { } work) return false;
        if (!DirectorySwap.Rollback(installFolder, Path.Combine(work, PreviousName))) return false;
        DeleteWork(work, updatesDirectory);
        return true;
    }

    /// <summary>
    /// Called when the app starts, before anything else about updates. Finishes a
    /// completed update, puts the old version back after one that was cut off, and
    /// removes downloads that are unfinished or no longer intact. Only the work
    /// folder this updater can prove is its own is ever touched.
    /// </summary>
    public static PortableStart AtStart(
        string installFolder, string updatesDirectory, string runningVersion, UpdateChannel channel, UpdatePackageKind kind)
    {
        var (resolution, state) = UpdateState.Resolve(updatesDirectory, runningVersion, channel, kind, (_, _) => true);
        var waiting = resolution == UpdateResolution.Resumable ? PortableStart.ReadyToInstall : PortableStart.Nothing;
        try
        {
            if (OwnedWorkFolder(installFolder, updatesDirectory) is not { } work)
            {
                return resolution == UpdateResolution.Completed ? PortableStart.Finished : waiting;
            }
            var marker = Path.Combine(work, FinishedMarker);
            if (resolution == UpdateResolution.Completed || File.Exists(marker))
            {
                // The new version is running. The marker outlives a removal that fails
                // because an old file is still in use, so the leftovers are never
                // mistaken for an update that was cut off.
                if (!File.Exists(marker)) File.WriteAllText(marker, string.Empty);
                DeleteWork(work, updatesDirectory);
                return resolution == UpdateResolution.Completed ? PortableStart.Finished : waiting;
            }
            if (HoldsBackup(work))
            {
                // The swap was cut off: the old files go back where they were. If
                // they cannot all go back now, they stay set aside for the next start.
                if (!DirectorySwap.Rollback(installFolder, Path.Combine(work, PreviousName))) return PortableStart.Nothing;
                DeleteWork(work, updatesDirectory);
                if (resolution == UpdateResolution.Resumable && state is not null)
                {
                    (state with { Stage = UpdateStage.Verified }).Save(updatesDirectory);
                }
                return PortableStart.RolledBack;
            }
            DeleteWork(work, updatesDirectory);
            return waiting;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return PortableStart.Nothing;
        }
    }

    /// <summary>
    /// Removes the old files of an update that has finished: the owned work folder,
    /// and only if it carries the marker <see cref="AtStart"/> writes once the new
    /// version is running. Never undoes anything. Returns <c>true</c> when no owned
    /// work folder is left.
    /// </summary>
    public static bool RemoveFinishedLeftovers(string installFolder, string updatesDirectory)
    {
        if (OwnedWorkFolder(installFolder, updatesDirectory) is not { } work) return true;
        return File.Exists(Path.Combine(work, FinishedMarker)) && DeleteWork(work, updatesDirectory);
    }

    private static string? StagedFolder(string workFolder)
    {
        var parent = Path.Combine(workFolder, NewName);
        if (!Directory.Exists(parent)) return null;
        var folders = Directory.GetDirectories(parent);
        return folders.Length == 1 ? folders[0] : null;
    }

    /// <summary>
    /// Removes a work folder that <see cref="OwnedWorkFolder"/> returned, the token
    /// last, and then its record. If something in it is still in use, the token
    /// and the record stay, so the next start can finish the removal.
    /// </summary>
    private static bool DeleteWork(string workFolder, string updatesDirectory)
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(workFolder).ToList())
            {
                var name = Path.GetFileName(entry);
                if (name is OwnerName or FinishedMarker) continue;
                if (Directory.Exists(entry) && new DirectoryInfo(entry).LinkTarget is null) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
            File.Delete(Path.Combine(workFolder, FinishedMarker));
            File.Delete(Path.Combine(workFolder, OwnerName));
            Directory.Delete(workFolder, recursive: false);
            File.Delete(Path.Combine(updatesDirectory, UpdateState.WorkRecordName));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Removes a folder in the updater's own data folder. Never used on an installation folder.</summary>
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
