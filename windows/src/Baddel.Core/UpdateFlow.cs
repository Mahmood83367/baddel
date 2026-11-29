using System.Net;

namespace Baddel.Core;

/// <summary>How the updater reaches the network. Tests supply their own.</summary>
public interface IUpdateTransport
{
    /// <summary>Opens the body of an anonymous GET, or returns <c>null</c> when it is not a 200.</summary>
    Task<Stream?> OpenAsync(string url, CancellationToken cancellation);
}

/// <summary>
/// The real transport: anonymous HTTPS requests without cookies. Only the public
/// release list and files of this project's own releases are ever requested.
/// </summary>
public sealed class HttpUpdateTransport : IUpdateTransport, IDisposable
{
    private readonly HttpClient client;

    public HttpUpdateTransport(string currentVersion)
    {
        // GitHub answers a release download with a redirect to its file storage.
        var handler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = true, MaxAutomaticRedirections = 5 };
        client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Baddel/" + currentVersion);
    }

    public async Task<Stream?> OpenAsync(string url, CancellationToken cancellation)
    {
        var original = url;
        url = UpdateTrust.Rewrite(url);
        if (!url.StartsWith("https://", StringComparison.Ordinal) && (UpdateTrust.TestOrigin is not { } origin || !url.StartsWith(origin + "/", StringComparison.Ordinal))) return null;
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (original == UpdateCheck.ReleasesApi) request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            response.Dispose();
            return null;
        }
        return await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
    }

    public void Dispose() => client.Dispose();
}

public enum UpdateFailure
{
    /// <summary>The release list, the manifest or the package could not be read.</summary>
    Network,
    Cancelled,
    /// <summary>The signed manifest was missing, wrongly signed, or names another file.</summary>
    Manifest,
    /// <summary>The downloaded file is not the one the release describes.</summary>
    PackageMismatch,
    /// <summary>The folder for downloads could not be written.</summary>
    Storage,
}

/// <param name="File">The verified package on disk, when <see cref="Failure"/> is <c>null</c>.</param>
public sealed record PreparedUpdate(
    InstallablePackage? Package, string? File, UpdateFailure? Failure, ManifestFailure? ManifestFailure = null);

/// <summary>
/// Finds, downloads and verifies an update. It installs nothing: what it leaves is
/// a package in the updates folder that has passed every check, and a record that
/// says so. Installing is the platform's step.
/// </summary>
public sealed class UpdateFlow
{
    private const int SmallFileLimit = 4 * 1024 * 1024;

    private readonly IUpdateTransport transport;
    private readonly IReadOnlyList<byte[]> trustedKeys;
    private readonly string current;
    private readonly string directory;

    /// <param name="trustedKeys">The keys compiled into the app, <see cref="UpdateManifest.TrustedKeys"/>.</param>
    /// <param name="directory">The updater's own folder; nothing else is kept there.</param>
    public UpdateFlow(IUpdateTransport transport, IReadOnlyList<byte[]> trustedKeys, string current, string directory)
    {
        this.transport = transport;
        this.trustedKeys = trustedKeys;
        this.current = current;
        this.directory = directory;
    }

    /// <summary>What the newest release on the channel offers this kind of installation.</summary>
    public async Task<UpdateOfferResult?> OfferAsync(UpdateChannel channel, UpdatePackageKind kind, CancellationToken cancellation = default)
    {
        byte[]? releases;
        try
        {
            releases = await ReadSmallAsync(UpdateCheck.ReleasesApi, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        if (releases is null) return null;
        return UpdateOffer.Evaluate(System.Text.Encoding.UTF8.GetString(releases), current, channel, kind, trustedKeys.Count > 0);
    }

    /// <summary>
    /// Downloads an offered package and checks it. A package the operating system
    /// cannot attribute to the publisher is first confirmed against the signed
    /// manifest of its release. The download goes to a <c>.partial</c> file that is
    /// removed on any failure; only a file with the expected size and SHA-256 gets
    /// its real name.
    /// </summary>
    public async Task<PreparedUpdate> PrepareAsync(
        InstallablePackage package, UpdateChannel channel, string arch, string osVersion,
        IProgress<(long Received, long Total)>? progress = null, CancellationToken cancellation = default)
    {
        string? partial = null;
        try
        {
            if (!package.Kind.HasPlatformSignature())
            {
                var prefix = package.Url[..(package.Url.LastIndexOf('/') + 1)];
                var manifest = await ReadSmallAsync(prefix + UpdateOffer.ManifestName(channel), cancellation).ConfigureAwait(false);
                var signature = await ReadSmallAsync(prefix + UpdateOffer.SignatureName(channel), cancellation).ConfigureAwait(false);
                if (manifest is null || signature is null) return new PreparedUpdate(package, null, UpdateFailure.Network);
                if (UpdateOffer.Confirm(package, manifest, signature, trustedKeys, channel, current, arch, osVersion) is { } refused)
                {
                    return new PreparedUpdate(package, null, UpdateFailure.Manifest, refused);
                }
            }

            var final = Path.Combine(directory, package.FileName);
            if (File.Exists(final) && UpdateFile.Matches(final, package))
            {
                // Downloaded earlier and still exactly the file the release describes.
                UpdateState.For(package, UpdateStage.Verified, current, channel).Save(directory);
                return new PreparedUpdate(package, final, null);
            }
            UpdateState.Clear(directory);
            Directory.CreateDirectory(directory);
            partial = final + UpdateState.PartialSuffix;
            await using (var body = await transport.OpenAsync(package.Url, cancellation).ConfigureAwait(false))
            {
                if (body is null) return new PreparedUpdate(package, null, UpdateFailure.Network);
                await using var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
                var buffer = new byte[128 * 1024];
                long received = 0;
                while (true)
                {
                    int read;
                    try
                    {
                        read = await body.ReadAsync(buffer, cancellation).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        // The connection was lost part-way.
                        output.Close();
                        File.Delete(partial);
                        return new PreparedUpdate(package, null, UpdateFailure.Network);
                    }
                    if (read == 0) break;
                    received += read;
                    // Never store more than the release says the file holds.
                    if (received > package.Size)
                    {
                        output.Close();
                        File.Delete(partial);
                        return new PreparedUpdate(package, null, UpdateFailure.PackageMismatch);
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                    progress?.Report((received, package.Size));
                }
            }
            if (!UpdateFile.Matches(partial, package))
            {
                File.Delete(partial);
                return new PreparedUpdate(package, null, UpdateFailure.PackageMismatch);
            }
            File.Move(partial, final, overwrite: true);
            UpdateState.For(package, UpdateStage.Verified, current, channel).Save(directory);
            return new PreparedUpdate(package, final, null);
        }
        catch (OperationCanceledException)
        {
            Remove(partial);
            return new PreparedUpdate(package, null, UpdateFailure.Cancelled);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            Remove(partial);
            return new PreparedUpdate(package, null, exception is HttpRequestException ? UpdateFailure.Network : UpdateFailure.Storage);
        }
        catch (UnauthorizedAccessException)
        {
            Remove(partial);
            return new PreparedUpdate(package, null, UpdateFailure.Storage);
        }
    }

    private static void Remove(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private async Task<byte[]?> ReadSmallAsync(string url, CancellationToken cancellation)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await using var body = await transport.OpenAsync(url, timeout.Token).ConfigureAwait(false);
            if (body is null) return null;
            using var memory = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (true)
            {
                var read = await body.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (memory.Length + read > SmallFileLimit) return null;
                memory.Write(buffer, 0, read);
            }
            return memory.ToArray();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            return null;
        }
    }
}
