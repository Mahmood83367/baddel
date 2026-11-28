using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Baddel.Core;
using Xunit;

namespace Baddel.Core.Tests;

/// <summary>Runs <c>shared/fixtures/update-offers.json</c>, the same file the Swift test suite runs.</summary>
public class UpdateInstallTests
{
    private static readonly string Fixtures = Path.Combine(SharedFixtureTests.FindShared(), "fixtures");

    [Fact]
    public void SharedOffers()
    {
        var cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(Fixtures, "update-offers.json"))).RootElement.GetProperty("cases");
        Assert.True(cases.GetArrayLength() > 15);
        foreach (var c in cases.EnumerateArray())
        {
            var name = c.GetProperty("name").GetString()!;
            var offer = UpdateOffer.Evaluate(
                c.GetProperty("releases").GetRawText(), c.GetProperty("current").GetString()!,
                UpdateCheck.ParseChannel(c.GetProperty("channel").GetString())!.Value,
                Enum.Parse<UpdatePackageKind>(c.GetProperty("kind").GetString()!, true), c.GetProperty("canVerifyManifests").GetBoolean());
            Assert.True(offer is not null, name);
            var expect = c.GetProperty("expect");
            if (expect.TryGetProperty("installable", out var installable))
            {
                Assert.True(offer!.Kind == UpdateOfferKind.Installable, name);
                Assert.Equal(installable.GetProperty("version").GetString(), offer.Package!.Version);
                Assert.Equal(installable.GetProperty("fileName").GetString(), offer.Package.FileName);
                Assert.Equal(installable.GetProperty("url").GetString(), offer.Package.Url);
                Assert.Equal(installable.GetProperty("size").GetInt64(), offer.Package.Size);
                Assert.Equal(installable.GetProperty("sha256").GetString(), offer.Package.Sha256);
            }
            else if (expect.TryGetProperty("manualOnly", out var manual))
            {
                Assert.True(offer!.Kind == UpdateOfferKind.ManualOnly, name);
                Assert.Equal(manual.GetProperty("version").GetString(), offer.Latest);
                Assert.True(manual.GetProperty("reason").GetString() == offer.Reason, $"{name}: {offer.Reason}");
                Assert.StartsWith(UpdateCheck.OfficialReleasePrefix, offer.ReleasePage);
            }
            else
            {
                Assert.True(offer!.Kind == UpdateOfferKind.UpToDate, name);
            }
        }
    }

    /// <summary>
    /// A package that depends on a manifest is confirmed only when a validly signed
    /// manifest names exactly that file. Uses the throwaway key of the fixture.
    /// </summary>
    [Fact]
    public void ManifestMustNameExactlyTheOfferedFile()
    {
        var m = JsonDocument.Parse(File.ReadAllText(Path.Combine(Fixtures, "updates.json"))).RootElement.GetProperty("manifest");
        var data = File.ReadAllBytes(Path.Combine(Fixtures, m.GetProperty("file").GetString()!));
        var signature = Convert.FromBase64String(m.GetProperty("signatureBase64").GetString()!);
        var key = new[] { Convert.FromBase64String(m.GetProperty("publicKeyBase64").GetString()!) };
        var other = new[] { Convert.FromBase64String(m.GetProperty("otherPublicKeyBase64").GetString()!) };
        var version = m.GetProperty("version").GetString()!;
        var name = UpdatePackageKind.WindowsPortable.FileName(version);
        var package = new InstallablePackage(
            UpdatePackageKind.WindowsPortable, version, name, UpdateCheck.OfficialReleasePrefix + $"download/v{version}/{name}", 3,
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", UpdateCheck.OfficialReleasePrefix + $"tag/v{version}");

        ManifestFailure? Confirm(InstallablePackage p, byte[]? bytes = null, IReadOnlyList<byte[]>? keys = null, UpdateChannel channel = UpdateChannel.Preview, string current = "0.2.0") =>
            UpdateOffer.Confirm(p, bytes ?? data, signature, keys ?? key, channel, current, "x64", "10.0.26200");

        Assert.Null(Confirm(package));
        Assert.Equal(ManifestFailure.NoTrustedKey, Confirm(package, keys: Array.Empty<byte[]>()));
        Assert.Equal(ManifestFailure.BadSignature, Confirm(package, keys: other));
        var tampered = (byte[])data.Clone();
        tampered[tampered.Length / 2] ^= 0x01;
        Assert.Equal(ManifestFailure.BadSignature, Confirm(package, bytes: tampered));
        Assert.Equal(ManifestFailure.WrongChannel, Confirm(package, channel: UpdateChannel.Stable));
        Assert.Equal(ManifestFailure.NotNewer, Confirm(package, current: "10.0.0"));
        // The release offers a different file than the manifest describes.
        Assert.Equal(ManifestFailure.HashMismatch, Confirm(package with { Sha256 = new string('0', 64) }));
        Assert.Equal(ManifestFailure.HashMismatch, Confirm(package with { Size = 4 }));
        Assert.Equal(ManifestFailure.UntrustedLocation, Confirm(package with { Url = package.Url.Replace("v" + version, "v0.0.1") }));
        Assert.Equal(ManifestFailure.NotNewer, Confirm(package with { Version = "9.9.8" }));
        // The manifest has no Linux package at all.
        Assert.Equal(ManifestFailure.NoPackageForThisSystem, Confirm(package with { Kind = UpdatePackageKind.LinuxDeb }));
    }

    [Fact]
    public void DownloadedFileMustMatchSizeAndHash()
    {
        var directory = Directory.CreateTempSubdirectory("baddel-update-test");
        try
        {
            var good = Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251)).ToArray();
            var file = Path.Combine(directory.FullName, "package");
            File.WriteAllBytes(file, good);
            var actual = UpdateFile.Sha256(file)!.Value;
            var package = new InstallablePackage(UpdatePackageKind.WindowsPortable, "9.9.9", "p.zip", "u", actual.Size, actual.Hex, "r");
            Assert.True(UpdateFile.Matches(file, package));

            var changed = (byte[])good.Clone();
            changed[150_000] ^= 1;
            File.WriteAllBytes(file, changed);
            Assert.False(UpdateFile.Matches(file, package));
            File.WriteAllBytes(file, good[..^1]);
            Assert.False(UpdateFile.Matches(file, package));
            File.WriteAllBytes(file, good.Append((byte)0).ToArray());
            Assert.False(UpdateFile.Matches(file, package));
            Assert.False(UpdateFile.Matches(Path.Combine(directory.FullName, "missing"), package));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void InterruptedUpdateIsResolvedAtStart()
    {
        var directory = Directory.CreateTempSubdirectory("baddel-update-test").FullName;
        try
        {
            bool Intact(string path, UpdateState _) => File.ReadAllText(path) == "package";
            string[] Names() => Directory.GetFileSystemEntries(directory).Select(Path.GetFileName).OrderBy(n => n).ToArray()!;

            Assert.Equal(UpdateResolution.Nothing, UpdateState.Resolve(directory, "0.3.0", Intact).Resolution);

            // A download that was cut off leaves only a partial file.
            File.WriteAllText(Path.Combine(directory, "Baddel-0.4.0.zip.partial"), "half");
            Assert.Equal(UpdateResolution.Nothing, UpdateState.Resolve(directory, "0.3.0", Intact).Resolution);
            Assert.Empty(Names());

            // Verified but not installed: offered again.
            var state = new UpdateState("0.4.0", "Baddel-0.4.0.zip", UpdateStage.Installing, "0.3.0");
            state.Save(directory);
            File.WriteAllText(Path.Combine(directory, "Baddel-0.4.0.zip"), "package");
            var resumable = UpdateState.Resolve(directory, "0.3.0", Intact);
            Assert.Equal(UpdateResolution.Resumable, resumable.Resolution);
            Assert.Equal(state, resumable.State);

            // Damaged while waiting: discarded.
            File.WriteAllText(Path.Combine(directory, "Baddel-0.4.0.zip"), "tampered");
            Assert.Equal(UpdateResolution.Discarded, UpdateState.Resolve(directory, "0.3.0", Intact).Resolution);
            Assert.Empty(Names());

            // The new version is running: finished and cleaned.
            state.Save(directory);
            File.WriteAllText(Path.Combine(directory, "Baddel-0.4.0.zip"), "package");
            Assert.Equal(UpdateResolution.Completed, UpdateState.Resolve(directory, "0.4.0", Intact).Resolution);
            Assert.Empty(Names());

            // Records that point outside the folder, are not versions, or are not JSON.
            foreach (var bad in new[] { new UpdateState("0.4.0", "../evil", UpdateStage.Verified, "0.3.0"), new UpdateState("latest", "x.zip", UpdateStage.Verified, "0.3.0") })
            {
                bad.Save(directory);
                Assert.Equal(UpdateResolution.Discarded, UpdateState.Resolve(directory, "0.3.0", (_, _) => true).Resolution);
            }
            File.WriteAllText(Path.Combine(directory, UpdateState.RecordName), "not json");
            Assert.Equal(UpdateResolution.Discarded, UpdateState.Resolve(directory, "0.3.0", (_, _) => true).Resolution);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string MakeInstall(string root, string name, string version)
    {
        var folder = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(folder, "shell"));
        File.WriteAllText(Path.Combine(folder, "Baddel.exe"), "program " + version);
        File.WriteAllText(Path.Combine(folder, "README.txt"), "readme " + version);
        File.WriteAllText(Path.Combine(folder, "shell", "baddel.ps1"), "script " + version);
        return folder;
    }

    [Fact]
    public void PortableInstallIsSwappedCommittedAndRolledBack()
    {
        var root = Directory.CreateTempSubdirectory("baddel-swap-test").FullName;
        try
        {
            var install = MakeInstall(root, "install", "old");
            File.WriteAllText(Path.Combine(install, "my-notes.txt"), "mine");
            var incoming = MakeInstall(root, "incoming", "new");
            File.WriteAllText(Path.Combine(incoming, "NEW-FILE.txt"), "added");
            var backup = Path.Combine(root, "backup");

            Assert.True(DirectorySwap.Apply(install, incoming, backup));
            Assert.Equal("program new", File.ReadAllText(Path.Combine(install, "Baddel.exe")));
            Assert.Equal("script new", File.ReadAllText(Path.Combine(install, "shell", "baddel.ps1")));
            Assert.Equal("added", File.ReadAllText(Path.Combine(install, "NEW-FILE.txt")));
            // A file the update does not ship is left where it is.
            Assert.Equal("mine", File.ReadAllText(Path.Combine(install, "my-notes.txt")));
            Assert.Equal("program old", File.ReadAllText(Path.Combine(backup, "Baddel.exe")));

            // The new version did not start: everything goes back.
            Assert.True(DirectorySwap.Rollback(install, backup));
            Assert.Equal("program old", File.ReadAllText(Path.Combine(install, "Baddel.exe")));
            Assert.Equal("readme old", File.ReadAllText(Path.Combine(install, "README.txt")));
            Assert.Equal("script old", File.ReadAllText(Path.Combine(install, "shell", "baddel.ps1")));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(install, "my-notes.txt")));
            // What only the new version had is gone again.
            Assert.False(File.Exists(Path.Combine(install, "NEW-FILE.txt")));
            Assert.False(Directory.Exists(backup));
            Assert.False(DirectorySwap.Rollback(install, backup));

            // Again, and this time it started: the old files are dropped.
            incoming = MakeInstall(root, "incoming2", "new");
            Assert.True(DirectorySwap.Apply(install, incoming, backup));
            DirectorySwap.Commit(backup);
            Assert.False(Directory.Exists(backup));
            Assert.Equal("program new", File.ReadAllText(Path.Combine(install, "Baddel.exe")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The Windows case the swap is built around: the program being replaced is
    /// running. Its file can be moved aside and back, but not deleted until it exits.
    /// </summary>
    [Fact]
    public void RunningProgramIsMovedAsideAndRemovedOnlyAfterItExits()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("baddel-running-test").FullName;
        System.Diagnostics.Process? running = null;
        try
        {
            var install = MakeInstall(root, "install", "old");
            var program = Path.Combine(install, "Baddel.exe");
            File.Copy(Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe", program, overwrite: true);
            var oldBytes = File.ReadAllBytes(program);
            running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program, "/c ping -n 60 127.0.0.1")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            })!;
            Thread.Sleep(500);
            Assert.False(running.HasExited);
            var backup = Path.Combine(root, "backup");

            Assert.True(DirectorySwap.Apply(install, MakeInstall(root, "incoming", "new"), backup));
            Assert.Equal("program new", File.ReadAllText(program));
            Assert.Equal(oldBytes, File.ReadAllBytes(Path.Combine(backup, "Baddel.exe")));
            Assert.False(running.HasExited);

            Assert.True(DirectorySwap.Rollback(install, backup));
            Assert.Equal(oldBytes, File.ReadAllBytes(program));
            Assert.False(running.HasExited);

            Assert.True(DirectorySwap.Apply(install, MakeInstall(root, "incoming2", "new"), backup));
            // Still running: the old file cannot be deleted yet, and that is not an error.
            DirectorySwap.Commit(backup);
            Assert.True(File.Exists(Path.Combine(backup, "Baddel.exe")));
            Assert.Equal("program new", File.ReadAllText(program));

            running.Kill(entireProcessTree: true);
            running.WaitForExit();
            Thread.Sleep(300);
            DirectorySwap.Commit(backup);
            Assert.False(Directory.Exists(backup));
        }
        finally
        {
            try
            {
                if (running is { HasExited: false }) running.Kill(entireProcessTree: true);
                running?.WaitForExit(5000);
                Thread.Sleep(300);
            }
            catch (InvalidOperationException)
            {
            }
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PackageArchiveIsExtractedSafelyAndItsChecksumsAreChecked()
    {
        var root = Directory.CreateTempSubdirectory("baddel-zip-test").FullName;
        try
        {
            var source = MakeInstall(root, "Baddel-9.9.9-windows-x64", "new");
            var sums = new StringBuilder();
            foreach (var file in new[] { "Baddel.exe", "README.txt", "shell/baddel.ps1" })
            {
                sums.Append(UpdateFile.Sha256(Path.Combine(source, file.Replace('/', Path.DirectorySeparatorChar)))!.Value.Hex).Append("  ").Append(file).Append('\n');
            }
            File.WriteAllText(Path.Combine(source, "SHA256SUMS.txt"), sums.ToString());
            var zip = Path.Combine(root, "package.zip");
            ZipFile.CreateFromDirectory(source, zip, CompressionLevel.Fastest, includeBaseDirectory: true);

            var folder = DirectorySwap.ExtractSingleFolderZip(zip, Path.Combine(root, "staging"));
            Assert.NotNull(folder);
            Assert.Equal("Baddel-9.9.9-windows-x64", Path.GetFileName(folder));
            Assert.True(DirectorySwap.InnerChecksumsHold(folder!));
            File.AppendAllText(Path.Combine(folder!, "Baddel.exe"), "x");
            Assert.False(DirectorySwap.InnerChecksumsHold(folder!));

            // An entry that climbs out of the target folder is refused.
            var evil = Path.Combine(root, "evil.zip");
            using (var archive = ZipFile.Open(evil, ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry("../outside.txt").Open());
                writer.Write("escaped");
            }
            Assert.Null(DirectorySwap.ExtractSingleFolderZip(evil, Path.Combine(root, "staging2")));
            Assert.False(File.Exists(Path.Combine(root, "outside.txt")));

            // Loose files, or more than one folder, are not a Baddel package.
            var loose = Path.Combine(root, "loose.zip");
            using (var archive = ZipFile.Open(loose, ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry("Baddel.exe").Open());
                writer.Write("program");
            }
            Assert.Null(DirectorySwap.ExtractSingleFolderZip(loose, Path.Combine(root, "staging3")));
            Assert.Null(DirectorySwap.ExtractSingleFolderZip(Path.Combine(root, "missing.zip"), Path.Combine(root, "staging4")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The whole flow, with a release that exists only in this test ---------------

    /// <summary>Serves a made-up release from memory. No request leaves the process.</summary>
    private sealed class FakeTransport : IUpdateTransport
    {
        public readonly Dictionary<string, byte[]> Files = new();
        public readonly List<string> Requested = new();
        /// <summary>When set, the body of this URL stops with an error after that many bytes.</summary>
        public (string Url, int After)? CutOff;

        public Task<Stream?> OpenAsync(string url, CancellationToken cancellation)
        {
            Requested.Add(url);
            if (!Files.TryGetValue(url, out var data)) return Task.FromResult<Stream?>(null);
            if (CutOff is { } cut && cut.Url == url) return Task.FromResult<Stream?>(new BrokenStream(data, cut.After));
            return Task.FromResult<Stream?>(new MemoryStream(data));
        }
    }

    private sealed class BrokenStream : MemoryStream
    {
        private readonly int limit;

        public BrokenStream(byte[] data, int limit) : base(data) => this.limit = limit;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= limit) throw new IOException("connection lost");
            return base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, limit - Position)], cancellationToken);
        }
    }

    /// <summary>
    /// A made-up release 9.9.9 with a Windows package, its manifest, and a
    /// signature from a key that is generated here and thrown away with the test.
    /// </summary>
    private sealed class FakeRelease
    {
        public const string Version = "9.9.9";
        public readonly string Root = Directory.CreateTempSubdirectory("baddel-flow-test").FullName;
        public readonly FakeTransport Transport = new();
        public readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public readonly byte[] Zip;
        public readonly string ZipUrl;
        public readonly string ManifestUrl;
        public readonly string SignatureUrl;
        public string Updates => Path.Combine(Root, "updates");

        public FakeRelease(string channel = "stable", string manifestVersion = Version)
        {
            var name = UpdatePackageKind.WindowsPortable.FileName(Version);
            var source = MakeInstall(Root, Path.GetFileNameWithoutExtension(name), "new");
            var sums = new StringBuilder();
            foreach (var file in new[] { "Baddel.exe", "README.txt", "shell/baddel.ps1" })
            {
                sums.Append(UpdateFile.Sha256(Path.Combine(source, file.Replace('/', Path.DirectorySeparatorChar)))!.Value.Hex).Append("  ").Append(file).Append('\n');
            }
            File.WriteAllText(Path.Combine(source, "SHA256SUMS.txt"), sums.ToString());
            var zipPath = Path.Combine(Root, name);
            ZipFile.CreateFromDirectory(source, zipPath, CompressionLevel.Fastest, includeBaseDirectory: true);
            Directory.Delete(source, recursive: true);
            Zip = File.ReadAllBytes(zipPath);
            File.Delete(zipPath);

            var download = UpdateCheck.OfficialReleasePrefix + $"download/v{Version}/";
            ZipUrl = download + name;
            ManifestUrl = download + $"baddel-update-{channel}.json";
            SignatureUrl = ManifestUrl + ".sig";
            var sha = Convert.ToHexString(SHA256.HashData(Zip)).ToLowerInvariant();
            var manifest = Encoding.UTF8.GetBytes(
                $"{{\"schema\":1,\"channel\":\"{channel}\",\"version\":\"{manifestVersion}\",\"packages\":["
                + $"{{\"platform\":\"windows\",\"arch\":\"x64\",\"minOS\":\"10.0\",\"url\":\"{ZipUrl}\",\"sha256\":\"{sha}\",\"size\":{Zip.Length}}}]}}");
            var releases = Encoding.UTF8.GetBytes(
                $"[{{\"tag_name\":\"v{Version}\",\"draft\":false,\"prerelease\":false,"
                + $"\"html_url\":\"{UpdateCheck.OfficialReleasePrefix}tag/v{Version}\",\"assets\":["
                + $"{{\"name\":\"{name}\",\"size\":{Zip.Length},\"digest\":\"sha256:{sha}\",\"browser_download_url\":\"{ZipUrl}\"}},"
                + $"{{\"name\":\"baddel-update-{channel}.json\",\"size\":{manifest.Length},\"browser_download_url\":\"{ManifestUrl}\"}},"
                + $"{{\"name\":\"baddel-update-{channel}.json.sig\",\"size\":72,\"browser_download_url\":\"{SignatureUrl}\"}}]}}]");
            Transport.Files[UpdateCheck.ReleasesApi] = releases;
            Transport.Files[ZipUrl] = Zip;
            Transport.Files[ManifestUrl] = manifest;
            Transport.Files[SignatureUrl] = Key.SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }

        public byte[][] Keys => new[] { Key.ExportSubjectPublicKeyInfo() };

        public UpdateFlow Flow(IReadOnlyList<byte[]>? keys = null, string current = "0.3.0") => new(Transport, keys ?? Keys, current, Updates);

        public async Task<InstallablePackage> Offered(UpdateFlow flow, UpdateChannel channel = UpdateChannel.Stable)
        {
            var offer = await flow.OfferAsync(channel, UpdatePackageKind.WindowsPortable);
            Assert.NotNull(offer);
            Assert.True(offer!.Kind == UpdateOfferKind.Installable, offer.Reason);
            return offer.Package!;
        }

        public string[] UpdatesContent() =>
            Directory.Exists(Updates) ? Directory.GetFileSystemEntries(Updates).Select(e => Path.GetFileName(e)!).OrderBy(n => n).ToArray() : Array.Empty<string>();

        public void Delete() => Directory.Delete(Root, recursive: true);
    }

    private static Task<PreparedUpdate> Prepare(UpdateFlow flow, InstallablePackage package, UpdateChannel channel = UpdateChannel.Stable, CancellationToken cancellation = default) =>
        flow.PrepareAsync(package, channel, "x64", "10.0.26200", null, cancellation);

    [Fact]
    public async Task SuccessfulUpgradeFromDownloadToTheNewVersionRunning()
    {
        var release = new FakeRelease();
        try
        {
            var flow = release.Flow();
            var package = await release.Offered(flow);
            var prepared = await Prepare(flow, package);
            Assert.Null(prepared.Failure);
            Assert.Equal(release.Zip, File.ReadAllBytes(prepared.File!));
            Assert.Equal(new[] { package.FileName, UpdateState.RecordName }, release.UpdatesContent());
            Assert.Equal(UpdateStage.Verified, UpdateState.Load(release.Updates)!.Stage);
            // Only the release list, the manifest, its signature and the package were requested.
            Assert.Equal(new[] { UpdateCheck.ReleasesApi, release.ManifestUrl, release.SignatureUrl, release.ZipUrl }, release.Transport.Requested);

            // An installation with settings next to it, as the portable app keeps none inside.
            var install = MakeInstall(release.Root, "install", "old");
            var settings = Path.Combine(release.Root, "settings.json");
            File.WriteAllText(settings, "{\"Shortcut\":\"Ctrl+Shift+Space\"}");
            var work = Path.Combine(install, PortableUpdate.WorkFolderName);

            var staged = PortableUpdate.Stage(prepared.File!, work, package);
            Assert.NotNull(staged);
            new UpdateState(package.Version, package.FileName, UpdateStage.Installing, "0.3.0").Save(release.Updates);
            Assert.True(PortableUpdate.Swap(install, work));
            Assert.Equal("program new", File.ReadAllText(Path.Combine(install, "Baddel.exe")));
            Assert.Equal("script new", File.ReadAllText(Path.Combine(install, "shell", "baddel.ps1")));
            Assert.Equal("program old", File.ReadAllText(Path.Combine(work, PortableUpdate.PreviousName, "Baddel.exe")));

            // The new version starts and finds the record.
            Assert.Equal(PortableStart.Finished, PortableUpdate.AtStart(install, release.Updates, FakeRelease.Version, (_, _) => true));
            Assert.False(Directory.Exists(work));
            Assert.Empty(release.UpdatesContent());
            Assert.Equal("{\"Shortcut\":\"Ctrl+Shift+Space\"}", File.ReadAllText(settings));
            Assert.Equal(new[] { "Baddel.exe", "README.txt", "SHA256SUMS.txt", "shell" }, Directory.GetFileSystemEntries(install).Select(e => Path.GetFileName(e)!).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        }
        finally
        {
            release.Delete();
        }
    }

    [Fact]
    public async Task ModifiedPackageIsRefusedAndLeavesNothingBehind()
    {
        var release = new FakeRelease();
        try
        {
            var flow = release.Flow();
            var package = await release.Offered(flow);

            // Same size, one byte different.
            var changed = (byte[])release.Zip.Clone();
            changed[changed.Length / 2] ^= 0x20;
            release.Transport.Files[release.ZipUrl] = changed;
            Assert.Equal(UpdateFailure.PackageMismatch, (await Prepare(flow, package)).Failure);
            Assert.Empty(release.UpdatesContent());

            // Longer than the release says: stopped at the stated size.
            release.Transport.Files[release.ZipUrl] = release.Zip.Concat(new byte[500_000]).ToArray();
            Assert.Equal(UpdateFailure.PackageMismatch, (await Prepare(flow, package)).Failure);
            Assert.Empty(release.UpdatesContent());

            // Shorter.
            release.Transport.Files[release.ZipUrl] = release.Zip[..^10];
            Assert.Equal(UpdateFailure.PackageMismatch, (await Prepare(flow, package)).Failure);
            Assert.Empty(release.UpdatesContent());

            // A package swapped together with the release list's checksum, but not in
            // the signed manifest: refused before anything is downloaded.
            var other = release.Zip.Reverse().ToArray();
            var swapped = package with { Sha256 = Convert.ToHexString(SHA256.HashData(other)).ToLowerInvariant() };
            release.Transport.Files[release.ZipUrl] = other;
            release.Transport.Requested.Clear();
            var refused = await Prepare(flow, swapped);
            Assert.Equal(UpdateFailure.Manifest, refused.Failure);
            Assert.Equal(ManifestFailure.HashMismatch, refused.ManifestFailure);
            Assert.DoesNotContain(release.ZipUrl, release.Transport.Requested);
        }
        finally
        {
            release.Delete();
        }
    }

    [Fact]
    public async Task ModifiedOrForeignManifestIsRefusedBeforeAnyDownload()
    {
        var release = new FakeRelease();
        try
        {
            var flow = release.Flow();
            var package = await release.Offered(flow);
            release.Transport.Requested.Clear();

            async Task Refused(UpdateFlow subject, ManifestFailure expected)
            {
                var result = await Prepare(subject, package);
                Assert.Equal(UpdateFailure.Manifest, result.Failure);
                Assert.Equal(expected, result.ManifestFailure);
                Assert.DoesNotContain(release.ZipUrl, release.Transport.Requested);
                Assert.Empty(release.UpdatesContent());
            }

            // One byte of the manifest changed.
            var original = release.Transport.Files[release.ManifestUrl];
            var changed = (byte[])original.Clone();
            changed[changed.Length - 5] ^= 0x01;
            release.Transport.Files[release.ManifestUrl] = changed;
            await Refused(flow, ManifestFailure.BadSignature);
            release.Transport.Files[release.ManifestUrl] = original;

            // Signed, but by a key this app does not trust.
            using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            await Refused(release.Flow(new[] { stranger.ExportSubjectPublicKeyInfo() }), ManifestFailure.BadSignature);

            // The signature file is damaged.
            var signature = release.Transport.Files[release.SignatureUrl];
            release.Transport.Files[release.SignatureUrl] = signature.Reverse().ToArray();
            await Refused(flow, ManifestFailure.BadSignature);
            release.Transport.Files[release.SignatureUrl] = signature;

            // The app as shipped today: no trusted key at all. Nothing is even offered.
            var shipped = release.Flow(UpdateManifest.TrustedKeys);
            var offer = await shipped.OfferAsync(UpdateChannel.Stable, UpdatePackageKind.WindowsPortable);
            Assert.Equal(UpdateOfferKind.ManualOnly, offer!.Kind);
            Assert.Equal("noTrustedUpdateKey", offer.Reason);
            await Refused(shipped, ManifestFailure.NoTrustedKey);

            // The manifest or its signature is missing from the release.
            release.Transport.Files.Remove(release.SignatureUrl);
            Assert.Equal(UpdateFailure.Network, (await Prepare(flow, package)).Failure);
            Assert.DoesNotContain(release.ZipUrl, release.Transport.Requested);
        }
        finally
        {
            release.Delete();
        }
    }

    [Fact]
    public async Task WrongChannelAndWrongVersionAreRefused()
    {
        // A validly signed manifest of the preview channel, offered to the stable channel.
        var preview = new FakeRelease(channel: "preview");
        try
        {
            var flow = preview.Flow();
            var package = await preview.Offered(flow, UpdateChannel.Preview);
            Assert.Null((await Prepare(flow, package, UpdateChannel.Preview)).Failure);
            // Served under the stable name, it is still a preview manifest.
            preview.Transport.Files[preview.ManifestUrl.Replace("preview", "stable")] = preview.Transport.Files[preview.ManifestUrl];
            preview.Transport.Files[preview.SignatureUrl.Replace("preview", "stable")] = preview.Transport.Files[preview.SignatureUrl];
            var refused = await Prepare(flow, package, UpdateChannel.Stable);
            Assert.Equal(ManifestFailure.WrongChannel, refused.ManifestFailure);
        }
        finally
        {
            preview.Delete();
        }

        // A validly signed manifest for another version than the release claims.
        var mismatched = new FakeRelease(manifestVersion: "9.9.8");
        try
        {
            var flow = mismatched.Flow();
            var refused = await Prepare(flow, await mismatched.Offered(flow));
            Assert.Equal(ManifestFailure.NotNewer, refused.ManifestFailure);
        }
        finally
        {
            mismatched.Delete();
        }

        // A validly signed manifest that is not newer than the running version: a downgrade.
        var old = new FakeRelease();
        try
        {
            var package = await old.Offered(old.Flow());
            var refused = await Prepare(old.Flow(current: "10.0.0"), package);
            Assert.Equal(ManifestFailure.NotNewer, refused.ManifestFailure);
            var offer = await old.Flow(current: "10.0.0").OfferAsync(UpdateChannel.Stable, UpdatePackageKind.WindowsPortable);
            Assert.Equal(UpdateOfferKind.UpToDate, offer!.Kind);
            // The same version is not an update either.
            Assert.Equal(UpdateOfferKind.UpToDate, (await old.Flow(current: "9.9.9").OfferAsync(UpdateChannel.Stable, UpdatePackageKind.WindowsPortable))!.Kind);
        }
        finally
        {
            old.Delete();
        }

        // A validly signed manifest whose version is not a version.
        var invalid = new FakeRelease(manifestVersion: "latest");
        try
        {
            var flow = invalid.Flow();
            Assert.Equal(ManifestFailure.Malformed, (await Prepare(flow, await invalid.Offered(flow))).ManifestFailure);
        }
        finally
        {
            invalid.Delete();
        }
    }

    [Fact]
    public async Task InterruptedDownloadAndInterruptedInstallationAreRecovered()
    {
        var release = new FakeRelease();
        try
        {
            var flow = release.Flow();
            var package = await release.Offered(flow);
            bool Intact(string path, UpdateState state) => UpdateFile.Matches(path, package);

            // The connection drops half-way.
            release.Transport.CutOff = (release.ZipUrl, release.Zip.Length / 2);
            Assert.Equal(UpdateFailure.Network, (await Prepare(flow, package)).Failure);
            Assert.Empty(release.UpdatesContent());
            release.Transport.CutOff = null;

            // The user cancels.
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                Assert.Equal(UpdateFailure.Cancelled, (await Prepare(flow, package, cancellation: cancelled.Token)).Failure);
                Assert.Empty(release.UpdatesContent());
            }

            // The app is killed during a download: only a partial file remains, and the next start removes it.
            Directory.CreateDirectory(release.Updates);
            File.WriteAllBytes(Path.Combine(release.Updates, package.FileName + UpdateState.PartialSuffix), release.Zip[..100]);
            var install = MakeInstall(release.Root, "install", "old");
            Assert.Equal(PortableStart.Nothing, PortableUpdate.AtStart(install, release.Updates, "0.3.0", Intact));
            Assert.Empty(release.UpdatesContent());

            // Downloaded and verified, then the app quits before installing: offered again at the next start.
            var prepared = await Prepare(flow, package);
            Assert.Null(prepared.Failure);
            Assert.Equal(PortableStart.ReadyToInstall, PortableUpdate.AtStart(install, release.Updates, "0.3.0", Intact));
            // Asking again confirms the manifest again and uses the file that is already there.
            release.Transport.Requested.Clear();
            Assert.Null((await Prepare(flow, package)).Failure);
            Assert.Equal(new[] { release.ManifestUrl, release.SignatureUrl }, release.Transport.Requested);

            // The verified package is changed on disk while it waits: discarded.
            File.AppendAllText(prepared.File!, "x");
            Assert.Equal(PortableStart.Nothing, PortableUpdate.AtStart(install, release.Updates, "0.3.0", Intact));
            Assert.Empty(release.UpdatesContent());

            // The swap is cut off after the old files were moved aside: the old version is put back.
            prepared = await Prepare(flow, package);
            var work = Path.Combine(install, PortableUpdate.WorkFolderName);
            Assert.NotNull(PortableUpdate.Stage(prepared.File!, work, package));
            new UpdateState(package.Version, package.FileName, UpdateStage.Installing, "0.3.0").Save(release.Updates);
            var previous = Path.Combine(work, PortableUpdate.PreviousName);
            Directory.CreateDirectory(previous);
            File.Move(Path.Combine(install, "README.txt"), Path.Combine(previous, "README.txt"));
            Directory.Move(Path.Combine(install, "shell"), Path.Combine(previous, "shell"));
            File.WriteAllText(Path.Combine(install, "README.txt"), "readme new");
            Assert.Equal(PortableStart.RolledBack, PortableUpdate.AtStart(install, release.Updates, "0.3.0", Intact));
            Assert.Equal("readme old", File.ReadAllText(Path.Combine(install, "README.txt")));
            Assert.Equal("script old", File.ReadAllText(Path.Combine(install, "shell", "baddel.ps1")));
            Assert.Equal("program old", File.ReadAllText(Path.Combine(install, "Baddel.exe")));
            Assert.False(Directory.Exists(work));
            // The verified package survives a rollback, so installing can be tried again.
            Assert.Equal(PortableStart.ReadyToInstall, PortableUpdate.AtStart(install, release.Updates, "0.3.0", Intact));

            // The new version does not start: the caller rolls back, and the old version is whole again.
            Assert.NotNull(PortableUpdate.Stage(prepared.File!, work, package));
            Assert.True(PortableUpdate.Swap(install, work));
            Assert.Equal("program new", File.ReadAllText(Path.Combine(install, "Baddel.exe")));
            Assert.True(PortableUpdate.Undo(install, work));
            Assert.Equal("program old", File.ReadAllText(Path.Combine(install, "Baddel.exe")));
            Assert.Equal("readme old", File.ReadAllText(Path.Combine(install, "README.txt")));
            Assert.False(Directory.Exists(work));
        }
        finally
        {
            release.Delete();
        }
    }

    [Fact]
    public void StagingRefusesAPackageThatIsNotThisRelease()
    {
        var release = new FakeRelease();
        try
        {
            var name = UpdatePackageKind.WindowsPortable.FileName(FakeRelease.Version);
            var zip = Path.Combine(release.Root, name);
            File.WriteAllBytes(zip, release.Zip);
            var package = new InstallablePackage(UpdatePackageKind.WindowsPortable, FakeRelease.Version, name, release.ZipUrl, release.Zip.Length,
                Convert.ToHexString(SHA256.HashData(release.Zip)).ToLowerInvariant(), "page");
            Assert.NotNull(PortableUpdate.Stage(zip, Path.Combine(release.Root, "work1"), package));
            // Changed after verification, before staging.
            File.AppendAllText(zip, "x");
            Assert.Null(PortableUpdate.Stage(zip, Path.Combine(release.Root, "work2"), package));
            Assert.False(Directory.Exists(Path.Combine(release.Root, "work2")));
            // Right bytes, but the folder inside is another version's.
            File.WriteAllBytes(zip, release.Zip);
            Assert.Null(PortableUpdate.Stage(zip, Path.Combine(release.Root, "work3"), package with { Version = "9.9.7" }));
            Assert.False(Directory.Exists(Path.Combine(release.Root, "work3")));
        }
        finally
        {
            release.Delete();
        }
    }

    [Fact]
    public void TarArchiveIsExtractedSafely()
    {
        var root = Directory.CreateTempSubdirectory("baddel-tar-test").FullName;
        try
        {
            string Tar(string name, Action<System.Formats.Tar.TarWriter> write)
            {
                var path = Path.Combine(root, name);
                using var file = File.Create(path);
                using var gzip = new GZipStream(file, CompressionLevel.Fastest);
                using var writer = new System.Formats.Tar.TarWriter(gzip, System.Formats.Tar.TarEntryFormat.Gnu);
                write(writer);
                return path;
            }
            void AddFile(System.Formats.Tar.TarWriter writer, string name, string content)
            {
                var entry = new System.Formats.Tar.GnuTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) };
                writer.WriteEntry(entry);
            }

            var good = Tar("good.tar.gz", writer =>
            {
                writer.WriteEntry(new System.Formats.Tar.GnuTarEntry(System.Formats.Tar.TarEntryType.Directory, "Baddel-9.9.9-linux-x64-prototype/"));
                AddFile(writer, "Baddel-9.9.9-linux-x64-prototype/baddel", "program");
                AddFile(writer, "Baddel-9.9.9-linux-x64-prototype/shell/baddel.bash", "script");
            });
            var folder = DirectorySwap.ExtractSingleFolderTarGz(good, Path.Combine(root, "out1"));
            Assert.NotNull(folder);
            Assert.Equal("program", File.ReadAllText(Path.Combine(folder!, "baddel")));
            Assert.Equal("script", File.ReadAllText(Path.Combine(folder!, "shell", "baddel.bash")));

            var climbing = Tar("climbing.tar.gz", writer => AddFile(writer, "../outside.txt", "escaped"));
            Assert.Null(DirectorySwap.ExtractSingleFolderTarGz(climbing, Path.Combine(root, "out2")));
            Assert.False(File.Exists(Path.Combine(root, "outside.txt")));

            var link = Tar("link.tar.gz", writer =>
            {
                AddFile(writer, "Baddel/baddel", "program");
                writer.WriteEntry(new System.Formats.Tar.GnuTarEntry(System.Formats.Tar.TarEntryType.SymbolicLink, "Baddel/link") { LinkName = "/etc/passwd" });
            });
            Assert.Null(DirectorySwap.ExtractSingleFolderTarGz(link, Path.Combine(root, "out3")));

            var loose = Tar("loose.tar.gz", writer => AddFile(writer, "baddel", "program"));
            Assert.Null(DirectorySwap.ExtractSingleFolderTarGz(loose, Path.Combine(root, "out4")));
            File.WriteAllText(Path.Combine(root, "not-an-archive.tar.gz"), "plain text");
            Assert.Null(DirectorySwap.ExtractSingleFolderTarGz(Path.Combine(root, "not-an-archive.tar.gz"), Path.Combine(root, "out5")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
