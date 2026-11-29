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
    public void WaitingUpdateIsHeldToTheRecordedReleaseDigestAcrossRestart()
    {
        var directory = Directory.CreateTempSubdirectory("baddel-update-test").FullName;
        try
        {
            var name = UpdatePackageKind.WindowsPortable.FileName("0.4.0");
            var file = Path.Combine(directory, name);
            var platformChecks = 0;
            UpdateResolution Resolve(string running = "0.3.0", UpdateChannel channel = UpdateChannel.Stable, bool accepts = true) =>
                UpdateState.Resolve(directory, running, channel, UpdatePackageKind.WindowsPortable, (_, _) =>
                {
                    platformChecks++;
                    return accepts;
                }).Resolution;
            string[] Names() => Directory.GetFileSystemEntries(directory).Select(e => Path.GetFileName(e)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();

            Assert.Equal(UpdateResolution.Nothing, Resolve());

            // A download that was cut off leaves only a partial file.
            File.WriteAllText(file + UpdateState.PartialSuffix, "half");
            Assert.Equal(UpdateResolution.Nothing, Resolve());
            Assert.Empty(Names());

            // What the release said about the file when it was downloaded and verified.
            File.WriteAllText(file, "package");
            var digest = UpdateFile.Sha256(file)!.Value;
            var package = new InstallablePackage(
                UpdatePackageKind.WindowsPortable, "0.4.0", name, UpdateCheck.OfficialReleasePrefix + $"download/v0.4.0/{name}", digest.Size, digest.Hex,
                UpdateCheck.OfficialReleasePrefix + "tag/v0.4.0");
            var state = UpdateState.For(package, UpdateStage.Installing, "0.3.0", UpdateChannel.Stable);
            void Stage(UpdateState? record = null, string contents = "package")
            {
                (record ?? state).Save(directory);
                File.WriteAllText(Path.Combine(directory, (record ?? state).FileName), contents);
            }

            // Verified but not installed: offered again after a restart, with the release's own description.
            Stage();
            var resumable = UpdateState.Resolve(directory, "0.3.0", UpdateChannel.Stable, UpdatePackageKind.WindowsPortable, (_, _) => true);
            Assert.Equal(UpdateResolution.Resumable, resumable.Resolution);
            Assert.Equal(state, resumable.State);
            Assert.Equal(package, UpdateState.Load(directory)!.Package(UpdatePackageKind.WindowsPortable));
            Assert.Equal(new[] { name, UpdateState.RecordName }, Names());

            // The waiting file was replaced: it is not the file of this release, and nothing else is even asked.
            platformChecks = 0;
            Stage(contents: "another");
            Assert.Equal(UpdateResolution.Discarded, Resolve());
            Assert.Equal(0, platformChecks);
            Assert.Empty(Names());

            // A record from before the digest was kept, or with a damaged one, is never resumed.
            foreach (var incomplete in new[]
            {
                new UpdateState("0.4.0", name, UpdateStage.Verified, "0.3.0"),
                state with { Sha256 = "abc" },
                state with { Sha256 = digest.Hex.ToUpperInvariant() },
                state with { Size = 0 },
                state with { FileName = "other.zip" },
            })
            {
                Stage(incomplete);
                Assert.Equal(UpdateResolution.Discarded, Resolve());
                Assert.Empty(Names());
            }

            // Downloaded on the preview channel, then the channel was switched: not offered.
            var preview = state with { Channel = "preview" };
            Stage(preview);
            Assert.Equal(UpdateResolution.Resumable, Resolve(channel: UpdateChannel.Preview));
            Assert.Equal(UpdateResolution.Discarded, Resolve(channel: UpdateChannel.Stable));
            Assert.Empty(Names());
            Stage();
            Assert.Equal(UpdateResolution.Discarded, Resolve(channel: UpdateChannel.Preview));

            // The platform's own check refuses the waiting package.
            Stage();
            Assert.Equal(UpdateResolution.Discarded, Resolve(accepts: false));
            Assert.Empty(Names());

            // The new version is running: finished and cleaned. A work record is not the downloader's to remove.
            Stage();
            File.WriteAllText(Path.Combine(directory, UpdateState.WorkRecordName), "{}");
            Assert.Equal(UpdateResolution.Completed, Resolve("0.4.0"));
            Assert.Equal(new[] { UpdateState.WorkRecordName }, Names());
            File.Delete(Path.Combine(directory, UpdateState.WorkRecordName));

            // Records that point outside the folder, are not versions, or are not JSON.
            foreach (var bad in new[] { state with { FileName = "../evil" }, state with { Version = "latest" } })
            {
                bad.Save(directory);
                Assert.Equal(UpdateResolution.Discarded, Resolve());
            }
            File.WriteAllText(Path.Combine(directory, UpdateState.RecordName), "not json");
            Assert.Equal(UpdateResolution.Discarded, Resolve());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>A made-up installation: three files and the checksum list that vouches for them.</summary>
    private static string MakeInstall(string root, string name, string version, params (string Relative, string Content)[] extra)
    {
        var folder = Path.Combine(root, name);
        var files = new List<(string Relative, string Content)>
        {
            ("Baddel.exe", "program " + version), ("README.txt", "readme " + version), ("shell/baddel.ps1", "script " + version),
        };
        files.AddRange(extra);
        var sums = new StringBuilder();
        foreach (var (relative, content) in files)
        {
            var path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            sums.Append(UpdateFile.Sha256(path)!.Value.Hex).Append("  ").Append(relative).Append('\n');
        }
        File.WriteAllText(Path.Combine(folder, DirectorySwap.ChecksumsName), sums.ToString());
        return folder;
    }

    /// <summary>Every file under a folder with its contents, and every folder: what "left intact" is checked against.</summary>
    private static SortedDictionary<string, string> Snapshot(string folder)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(folder, entry).Replace(Path.DirectorySeparatorChar, '/');
            result[relative] = Directory.Exists(entry) ? "<folder>" : Convert.ToHexString(File.ReadAllBytes(entry));
        }
        return result;
    }

    private static void Write(string folder, string relative, string content)
    {
        var path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Read(string folder, string relative) => File.ReadAllText(Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>Things in the same folder that are not Baddel's, some with names Baddel itself might use.</summary>
    private static void AddForeignFiles(string install)
    {
        Write(install, "my-notes.txt", "mine");
        Write(install, "docs/thesis.txt", "mine too");
        Write(install, "shell/mine.ps1", "my own script");
        Write(install, ".baddel-update/keep.txt", "a folder with the name an earlier design used");
        Write(install, ".baddel-write-check", "a file with the name an earlier design used");
        Write(install, ".baddel-update-0123456789abcdef/owner", "not the token");
        Write(install, ".baddel-update-0123456789abcdef/previous/journal.txt", "R 00 Baddel.exe");
        Write(install, ".baddel-update-0123456789abcdef/previous/files/Baddel.exe", "somebody's file");
    }

    [Fact]
    public void OnlyFilesProvenToBeBaddelsAreSwappedAndPutBack()
    {
        var root = Directory.CreateTempSubdirectory("baddel-swap-test").FullName;
        try
        {
            var count = 0;
            string Incoming() => MakeInstall(root, "incoming" + count++, "new", ("NEW-FILE.txt", "added"), ("extra/deep/new.txt", "deeper"));
            var install = MakeInstall(root, "install", "old", ("OLD-ONLY.txt", "dropped by the new version"));
            AddForeignFiles(install);
            var before = Snapshot(install);
            var backup = Path.Combine(root, "backup");

            var incoming = Incoming();
            var plan = DirectorySwap.Plan(install, incoming, out var conflict);
            Assert.Null(conflict);
            Assert.NotNull(plan);
            Assert.Equal(new[] { "README.txt", "SHA256SUMS.txt", "shell/baddel.ps1", "Baddel.exe" }, plan!.Replace);
            Assert.Equal(new[] { "NEW-FILE.txt", "extra/deep/new.txt" }, plan.Add);
            Assert.Equal(new[] { "OLD-ONLY.txt" }, plan.Remove);
            Assert.Equal(new[] { "extra", "extra/deep" }, plan.NewFolders);
            // Deciding changes nothing.
            Assert.Equal(before, Snapshot(install));

            Assert.True(DirectorySwap.Apply(install, incoming, backup, plan));
            Assert.Equal("program new", Read(install, "Baddel.exe"));
            Assert.Equal("script new", Read(install, "shell/baddel.ps1"));
            Assert.Equal("added", Read(install, "NEW-FILE.txt"));
            Assert.Equal("deeper", Read(install, "extra/deep/new.txt"));
            Assert.False(File.Exists(Path.Combine(install, "OLD-ONLY.txt")));
            Assert.Equal("program old", Read(backup, "files/Baddel.exe"));
            Assert.Equal("dropped by the new version", Read(backup, "files/OLD-ONLY.txt"));
            // Everything that is not Baddel's is exactly as it was.
            var after = Snapshot(install);
            foreach (var foreign in before.Keys.Where(key => key.StartsWith(".baddel", StringComparison.Ordinal) || key.StartsWith("docs", StringComparison.Ordinal) || key is "my-notes.txt" or "shell/mine.ps1"))
            {
                Assert.Equal(before[foreign], after[foreign]);
            }

            // The new version did not start: everything goes back, and what only it had is gone.
            Assert.True(DirectorySwap.Rollback(install, backup));
            Assert.Equal(before, Snapshot(install));
            // Asked again, there is nothing left to do, and nothing is disturbed.
            Assert.True(DirectorySwap.Rollback(install, backup));
            Assert.Equal(before, Snapshot(install));
            Directory.Delete(backup, recursive: true);

            // Refusals: each leaves the folder exactly as it was.
            void Refused(string expectedConflict, Action arrange, Action restore)
            {
                arrange();
                var arranged = Snapshot(install);
                Assert.Null(DirectorySwap.Plan(install, Incoming(), out var found));
                Assert.Equal(expectedConflict, found);
                Assert.Equal(arranged, Snapshot(install));
                restore();
                Assert.Equal(before, Snapshot(install));
            }
            // A file of the installed version that somebody edited.
            Refused("README.txt", () => Write(install, "README.txt", "my own notes"), () => Write(install, "README.txt", "readme old"));
            // Somebody's file where the new version would add one.
            Refused("NEW-FILE.txt", () => Write(install, "NEW-FILE.txt", "mine"), () => File.Delete(Path.Combine(install, "NEW-FILE.txt")));
            // A folder where the new version would put a file.
            Refused("NEW-FILE.txt", () => Directory.CreateDirectory(Path.Combine(install, "NEW-FILE.txt")), () => Directory.Delete(Path.Combine(install, "NEW-FILE.txt")));
            // A file where the new version would need a folder.
            Refused("extra/deep/new.txt", () => Write(install, "extra", "mine"), () => File.Delete(Path.Combine(install, "extra")));
            // No checksum list of the installed version: Baddel cannot tell its files from others.
            var list = Read(install, DirectorySwap.ChecksumsName);
            Refused(DirectorySwap.ChecksumsName, () => File.Delete(Path.Combine(install, DirectorySwap.ChecksumsName)), () => Write(install, DirectorySwap.ChecksumsName, list));
            // A checksum list that belongs to something else.
            Refused("README.txt", () => Write(install, DirectorySwap.ChecksumsName, new string('a', 64) + "  setup.exe\n"), () => Write(install, DirectorySwap.ChecksumsName, list));

            // After a swap, somebody replaces a file the update had put in place. Putting
            // the old version back leaves that file alone and says the job is not complete.
            incoming = Incoming();
            plan = DirectorySwap.Plan(install, incoming, out _);
            Assert.True(DirectorySwap.Apply(install, incoming, backup, plan!));
            Write(install, "README.txt", "somebody's file now");
            Write(install, "NEW-FILE.txt", "also somebody's");
            Assert.False(DirectorySwap.Rollback(install, backup));
            Assert.Equal("somebody's file now", Read(install, "README.txt"));
            Assert.Equal("also somebody's", Read(install, "NEW-FILE.txt"));
            Assert.Equal("readme old", Read(backup, "files/README.txt"));
            Assert.Equal("program old", Read(install, "Baddel.exe"));
            Assert.Equal("script old", Read(install, "shell/baddel.ps1"));
            Assert.Equal("my own script", Read(install, "shell/mine.ps1"));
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
        var release = new FakeRelease();
        System.Diagnostics.Process? running = null;
        try
        {
            var install = MakeInstall(release.Root, "install", "old");
            var program = Path.Combine(install, "Baddel.exe");
            File.Copy(Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe", program, overwrite: true);
            var oldBytes = File.ReadAllBytes(program);
            // The checksum list has to vouch for the program that is really there.
            File.WriteAllText(Path.Combine(install, DirectorySwap.ChecksumsName),
                string.Join('\n', new[] { "Baddel.exe", "README.txt", "shell/baddel.ps1" }.Select(f => UpdateFile.Sha256(Path.Combine(install, f.Replace('/', Path.DirectorySeparatorChar)))!.Value.Hex + "  " + f)) + "\n");
            AddForeignFiles(install);
            var before = Snapshot(install);
            running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program, "/c ping -n 60 127.0.0.1")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            })!;
            Thread.Sleep(500);
            Assert.False(running.HasExited);
            var zip = release.WriteZip();

            Assert.NotNull(PortableUpdate.Stage(zip, install, release.Updates, release.Package).Folder);
            UpdateState.For(release.Package, UpdateStage.Installing, "0.3.0", UpdateChannel.Stable).Save(release.Updates);
            File.Copy(zip, Path.Combine(release.Updates, release.Package.FileName));
            Assert.True(PortableUpdate.Swap(install, release.Updates));
            Assert.Equal("program new", File.ReadAllText(program));
            var work = PortableUpdate.OwnedWorkFolder(install, release.Updates)!;
            Assert.Equal(oldBytes, File.ReadAllBytes(Path.Combine(work, PortableUpdate.PreviousName, DirectorySwap.KeptName, "Baddel.exe")));
            Assert.False(running.HasExited);

            // The new version did not start: put back while the old one is still running.
            Assert.True(PortableUpdate.Undo(install, release.Updates));
            Assert.Equal(before, Snapshot(install));
            Assert.False(running.HasExited);

            // Again, and this time the new version starts while the old one has not quite gone.
            Assert.NotNull(PortableUpdate.Stage(zip, install, release.Updates, release.Package).Folder);
            Assert.True(PortableUpdate.Swap(install, release.Updates));
            work = PortableUpdate.OwnedWorkFolder(install, release.Updates)!;
            Assert.Equal(PortableStart.Finished, PortableUpdate.AtStart(install, release.Updates, FakeRelease.Version, UpdateChannel.Stable, UpdatePackageKind.WindowsPortable));
            // Still running: its file cannot be deleted yet. That is not an error, and it is
            // never mistaken for an update that was cut off.
            Assert.True(File.Exists(Path.Combine(work, PortableUpdate.PreviousName, DirectorySwap.KeptName, "Baddel.exe")));
            Assert.Equal(PortableStart.Nothing, PortableUpdate.AtStart(install, release.Updates, FakeRelease.Version, UpdateChannel.Stable, UpdatePackageKind.WindowsPortable));
            // The running app's retry while the old version is still there: nothing is undone.
            Assert.False(PortableUpdate.RemoveFinishedLeftovers(install, release.Updates));
            Assert.Equal("program new", File.ReadAllText(program));

            running.Kill(entireProcessTree: true);
            running.WaitForExit();
            Thread.Sleep(300);
            // The retry finishes it, without waiting for the next start.
            Assert.True(PortableUpdate.RemoveFinishedLeftovers(install, release.Updates));
            Assert.Equal(PortableStart.Nothing, PortableUpdate.AtStart(install, release.Updates, FakeRelease.Version, UpdateChannel.Stable, UpdatePackageKind.WindowsPortable));
            Assert.False(Directory.Exists(work));
            Assert.Empty(release.UpdatesContent());
            Assert.Equal("program new", File.ReadAllText(program));
            Assert.Equal("mine", Read(install, "my-notes.txt"));
            Assert.Equal("somebody's file", Read(install, ".baddel-update-0123456789abcdef/previous/files/Baddel.exe"));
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
            release.Delete();
        }
    }

    [Fact]
    public void PortableCopyInASharedFolderLeavesEveryForeignFileAndFolderIntact()
    {
        var release = new FakeRelease();
        try
        {
            var install = MakeInstall(release.Root, "install", "old");
            AddForeignFiles(install);
            var before = Snapshot(install);
            var zip = release.WriteZip();
            var package = release.Package;
            var state = UpdateState.For(package, UpdateStage.Installing, "0.3.0", UpdateChannel.Stable);
            PortableStart AtStart(string running) =>
                PortableUpdate.AtStart(install, release.Updates, running, UpdateChannel.Stable, UpdatePackageKind.WindowsPortable);
            string[] WorkFolders() => Directory.GetDirectories(install, PortableUpdate.WorkFolderPrefix + "*").Select(d => Path.GetFileName(d)!).OrderBy(n => n).ToArray();
            SortedDictionary<string, string> Foreign() =>
                new(Snapshot(install).Where(e => before.ContainsKey(e.Key) && !(e.Key is "Baddel.exe" or "README.txt" or "SHA256SUMS.txt" or "shell/baddel.ps1")).ToDictionary(e => e.Key, e => e.Value), StringComparer.Ordinal);
            var foreignBefore = Foreign();

            // The write probe creates and removes only a file of its own.
            Assert.True(PortableUpdate.CanWrite(install));
            Assert.Equal(before, Snapshot(install));
            Assert.False(PortableUpdate.CanWrite(Path.Combine(install, "no-such-folder")));

            // A start with nothing going on does not touch folders that merely look like Baddel's.
            Assert.Equal(PortableStart.Nothing, AtStart("0.3.0"));
            Assert.Equal(before, Snapshot(install));
            Assert.Null(PortableUpdate.OwnedWorkFolder(install, release.Updates));

            // Not even when a record names one of them: the token inside does not match.
            Directory.CreateDirectory(release.Updates);
            foreach (var forged in new[]
            {
                "{\"folder\":\".baddel-update-0123456789abcdef\",\"token\":\"" + new string('a', 64) + "\"}",
                "{\"folder\":\".baddel-update\",\"token\":\"" + new string('a', 64) + "\"}",
                "{\"folder\":\"docs\",\"token\":\"mine too\"}",
                "{\"folder\":\"..\",\"token\":\"" + new string('a', 64) + "\"}",
                "{\"folder\":\".baddel-update-0123456789abcdef\",\"token\":\"not the token\"}",
                "not json",
            })
            {
                File.WriteAllText(Path.Combine(release.Updates, UpdateState.WorkRecordName), forged);
                Assert.Null(PortableUpdate.OwnedWorkFolder(install, release.Updates));
                Assert.Equal(PortableStart.Nothing, AtStart("0.3.0"));
                Assert.False(PortableUpdate.Undo(install, release.Updates));
                Assert.False(PortableUpdate.Swap(install, release.Updates));
                Assert.Equal(before, Snapshot(install));
            }
            File.Delete(Path.Combine(release.Updates, UpdateState.WorkRecordName));

            // Staging makes a new folder of its own next to them.
            var staged = PortableUpdate.Stage(zip, install, release.Updates, package);
            Assert.NotNull(staged.Folder);
            var work = PortableUpdate.OwnedWorkFolder(install, release.Updates);
            Assert.NotNull(work);
            Assert.Equal(2, WorkFolders().Length);
            Assert.NotEqual(".baddel-update-0123456789abcdef", Path.GetFileName(work));
            Assert.Equal(foreignBefore, Foreign());

            // Staging again before anything was swapped replaces only that own folder.
            Assert.NotNull(PortableUpdate.Stage(zip, install, release.Updates, package).Folder);
            Assert.False(Directory.Exists(work));
            Assert.Equal(2, WorkFolders().Length);

            // The swap is made and then cut off. Another update must not start over the
            // old files that are set aside.
            state.Save(release.Updates);
            File.Copy(zip, Path.Combine(release.Updates, package.FileName));
            Assert.True(PortableUpdate.Swap(install, release.Updates));
            work = PortableUpdate.OwnedWorkFolder(install, release.Updates)!;
            var refused = PortableUpdate.Stage(zip, install, release.Updates, package);
            Assert.Null(refused.Folder);
            Assert.Equal("unfinishedUpdate", refused.Refusal);
            Assert.False(PortableUpdate.Swap(install, release.Updates));
            Assert.Equal("program old", Read(work, "previous/files/Baddel.exe"));
            Assert.Equal(foreignBefore, Foreign());
            // The leftovers retry of a running app never removes or undoes a swap that was cut off.
            var cutOff = Snapshot(install);
            Assert.False(PortableUpdate.RemoveFinishedLeftovers(install, release.Updates));
            Assert.Equal(cutOff, Snapshot(install));
            Assert.Equal(work, PortableUpdate.OwnedWorkFolder(install, release.Updates));

            // The next start of the old version puts everything back.
            Assert.Equal(PortableStart.RolledBack, AtStart("0.3.0"));
            Assert.Equal(before, Snapshot(install));

            // This time it goes through, and the new version cleans up after itself only.
            Assert.NotNull(PortableUpdate.Stage(zip, install, release.Updates, package).Folder);
            state.Save(release.Updates);
            Assert.True(PortableUpdate.Swap(install, release.Updates));
            Assert.Equal(PortableStart.Finished, AtStart(FakeRelease.Version));
            Assert.Equal("program new", Read(install, "Baddel.exe"));
            Assert.Equal(foreignBefore, Foreign());
            Assert.Equal(new[] { ".baddel-update-0123456789abcdef" }, WorkFolders());
            Assert.Empty(release.UpdatesContent());
            Assert.Equal(before.Keys, Snapshot(install).Keys);
        }
        finally
        {
            release.Delete();
        }
    }

    [Fact]
    public void AFileInTheWayStopsTheUpdateBeforeAnythingChanges()
    {
        var release = new FakeRelease();
        try
        {
            var install = MakeInstall(release.Root, "install", "old");
            AddForeignFiles(install);
            Write(install, "README.txt", "the user's own readme, under Baddel's name");
            var before = Snapshot(install);
            var zip = release.WriteZip();

            var staged = PortableUpdate.Stage(zip, install, release.Updates, release.Package);
            Assert.Null(staged.Folder);
            Assert.Equal("foreignFile", staged.Refusal);
            Assert.Equal("README.txt", staged.Conflict);
            Assert.Equal(before, Snapshot(install));
            Assert.Empty(release.UpdatesContent());
            Assert.False(PortableUpdate.Swap(install, release.Updates));
            Assert.Equal(before, Snapshot(install));
        }
        finally
        {
            release.Delete();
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

        /// <summary>The package as the release describes it.</summary>
        public InstallablePackage Package => new(
            UpdatePackageKind.WindowsPortable, Version, UpdatePackageKind.WindowsPortable.FileName(Version), ZipUrl, Zip.Length,
            Convert.ToHexString(SHA256.HashData(Zip)).ToLowerInvariant(), UpdateCheck.OfficialReleasePrefix + $"tag/v{Version}");

        /// <summary>The package as a file outside the updates folder.</summary>
        public string WriteZip()
        {
            var path = Path.Combine(Root, "downloaded-" + Package.FileName);
            File.WriteAllBytes(path, Zip);
            return path;
        }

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

            Assert.NotNull(PortableUpdate.Stage(prepared.File!, install, release.Updates, package).Folder);
            UpdateState.For(package, UpdateStage.Installing, "0.3.0", UpdateChannel.Stable).Save(release.Updates);
            Assert.True(PortableUpdate.Swap(install, release.Updates));
            var work = PortableUpdate.OwnedWorkFolder(install, release.Updates)!;
            Assert.Equal("program new", File.ReadAllText(Path.Combine(install, "Baddel.exe")));
            Assert.Equal("script new", File.ReadAllText(Path.Combine(install, "shell", "baddel.ps1")));
            Assert.Equal("program old", Read(work, "previous/files/Baddel.exe"));

            // The new version starts and finds the record.
            Assert.Equal(PortableStart.Finished, PortableUpdate.AtStart(install, release.Updates, FakeRelease.Version, UpdateChannel.Stable, UpdatePackageKind.WindowsPortable));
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
            var install = MakeInstall(release.Root, "install", "old");
            var before = Snapshot(install);
            PortableStart AtStart(string running = "0.3.0", UpdateChannel channel = UpdateChannel.Stable) =>
                PortableUpdate.AtStart(install, release.Updates, running, channel, UpdatePackageKind.WindowsPortable);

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
            Assert.Equal(PortableStart.Nothing, AtStart());
            Assert.Empty(release.UpdatesContent());

            // Downloaded and verified, then the app quits before installing: offered again at the next start.
            var prepared = await Prepare(flow, package);
            Assert.Null(prepared.Failure);
            Assert.Equal(package, UpdateState.Load(release.Updates)!.Package(UpdatePackageKind.WindowsPortable));
            Assert.Equal(PortableStart.ReadyToInstall, AtStart());
            // Asking again confirms the manifest again and uses the file that is already there.
            release.Transport.Requested.Clear();
            Assert.Null((await Prepare(flow, package)).Failure);
            Assert.Equal(new[] { release.ManifestUrl, release.SignatureUrl }, release.Transport.Requested);

            // The channel is switched while it waits: not offered on the other channel.
            Assert.Equal(PortableStart.Nothing, AtStart(channel: UpdateChannel.Preview));
            Assert.Empty(release.UpdatesContent());

            // The verified package is changed on disk while it waits: discarded.
            prepared = await Prepare(flow, package);
            File.AppendAllText(prepared.File!, "x");
            Assert.Equal(PortableStart.Nothing, AtStart());
            Assert.Empty(release.UpdatesContent());

            // The swap is cut off before the program itself was exchanged: the old version
            // is the one that starts next, and it puts its files back.
            prepared = await Prepare(flow, package);
            var staged = PortableUpdate.Stage(prepared.File!, install, release.Updates, package).Folder;
            Assert.NotNull(staged);
            UpdateState.For(package, UpdateStage.Installing, "0.3.0", UpdateChannel.Stable).Save(release.Updates);
            Assert.True(PortableUpdate.Swap(install, release.Updates));
            var work = PortableUpdate.OwnedWorkFolder(install, release.Updates)!;
            File.Move(Path.Combine(install, "Baddel.exe"), Path.Combine(staged!, "Baddel.exe"));
            File.Move(Path.Combine(work, PortableUpdate.PreviousName, DirectorySwap.KeptName, "Baddel.exe"), Path.Combine(install, "Baddel.exe"));
            Assert.Equal("readme new", File.ReadAllText(Path.Combine(install, "README.txt")));
            Assert.Equal(PortableStart.RolledBack, AtStart());
            Assert.Equal(before, Snapshot(install));
            // The verified package survives a rollback, so installing can be tried again.
            Assert.Equal(PortableStart.ReadyToInstall, AtStart());
            Assert.Equal(UpdateStage.Verified, UpdateState.Load(release.Updates)!.Stage);

            // The new version does not start: the caller rolls back, and the old version is whole again.
            Assert.NotNull(PortableUpdate.Stage(prepared.File!, install, release.Updates, package).Folder);
            Assert.True(PortableUpdate.Swap(install, release.Updates));
            Assert.Equal("program new", File.ReadAllText(Path.Combine(install, "Baddel.exe")));
            Assert.True(PortableUpdate.Undo(install, release.Updates));
            Assert.Equal(before, Snapshot(install));
            Assert.Null(PortableUpdate.OwnedWorkFolder(install, release.Updates));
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
            var install = MakeInstall(release.Root, "install", "old");
            var before = Snapshot(install);
            var zip = release.WriteZip();
            var package = release.Package;
            Assert.NotNull(PortableUpdate.Stage(zip, install, release.Updates, package).Folder);
            // Changed after verification, before staging.
            File.AppendAllText(zip, "x");
            Assert.Equal("packageMismatch", PortableUpdate.Stage(zip, install, release.Updates, package).Refusal);
            // Right bytes, but the folder inside is another version's.
            File.WriteAllBytes(zip, release.Zip);
            Assert.Equal("badPackage", PortableUpdate.Stage(zip, install, release.Updates, package with { Version = "9.9.7" }).Refusal);
            Assert.Null(PortableUpdate.OwnedWorkFolder(install, release.Updates));
            Assert.Equal(before, Snapshot(install));
            Assert.Empty(release.UpdatesContent());
            // Unpacking never writes into a folder that already exists.
            Directory.CreateDirectory(Path.Combine(release.Root, "taken"));
            Assert.Null(PortableUpdate.Unpack(zip, Path.Combine(release.Root, "taken"), package));
            Assert.NotNull(PortableUpdate.Unpack(zip, Path.Combine(release.Root, "free"), package));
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
