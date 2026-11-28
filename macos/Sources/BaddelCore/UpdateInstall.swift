import Foundation
#if canImport(CryptoKit)
import CryptoKit
#endif

/// What an in-app update needs to know about one downloadable file, and the
/// rules that decide whether a release can be installed from inside the app.
///
/// The Windows and Linux implementation is `UpdateInstall.cs`; both run
/// `shared/fixtures/update-offers.json`.
///
/// Trust comes from one of two places, never from the download location alone:
///
/// - **The platform's own signature.** A macOS installer package signed with
///   the project's Developer ID and notarized by Apple is checked by macOS
///   itself, against a team identifier compiled into the app.
/// - **A signed update manifest** (`UpdateManifest`). Packages that carry no
///   publisher signature the system can check (the Windows ZIP, the Linux
///   packages) are only installed when a manifest signed with a trusted update
///   key names exactly that file, size and SHA-256.
public struct UpdatePackage: Equatable, Sendable {
    public enum Kind: String, Sendable, CaseIterable {
        /// `Baddel-<version>-macos-universal.pkg`
        case macosInstaller
        /// `Baddel-<version>-windows-x64.zip`
        case windowsPortable
        /// `baddel_<version>_amd64.deb`
        case linuxDeb
        /// `Baddel-<version>-linux-x64-prototype.tar.gz`
        case linuxArchive

        public func fileName(version: String) -> String {
            switch self {
            case .macosInstaller: return "Baddel-\(version)-macos-universal.pkg"
            case .windowsPortable: return "Baddel-\(version)-windows-x64.zip"
            case .linuxDeb: return "baddel_\(version)_amd64.deb"
            case .linuxArchive: return "Baddel-\(version)-linux-x64-prototype.tar.gz"
            }
        }

        /// Whether the operating system can check who published this file.
        public var hasPlatformSignature: Bool { self == .macosInstaller }

        /// The manifest's platform name for this kind of file.
        public var manifestPlatform: String {
            switch self {
            case .macosInstaller: return "macos"
            case .windowsPortable: return "windows"
            case .linuxDeb: return "linux-deb"
            case .linuxArchive: return "linux"
            }
        }
    }

    public let kind: Kind
    public let version: String
    public let fileName: String
    public let url: String
    public let size: Int
    /// Lower-case hexadecimal SHA-256.
    public let sha256: String
    public let releasePage: String

    public init(kind: Kind, version: String, fileName: String, url: String, size: Int, sha256: String, releasePage: String) {
        self.kind = kind
        self.version = version
        self.fileName = fileName
        self.url = url
        self.size = size
        self.sha256 = sha256
        self.releasePage = releasePage
    }
}

public enum UpdateOffer: Equatable, Sendable {
    /// Nothing newer on this channel.
    case upToDate(latest: String?)
    /// A newer release exists and its package can be installed from the app.
    case installable(UpdatePackage)
    /// A newer release exists but cannot be installed from the app; the reason
    /// is a stable code. The release page is always offered instead.
    case manualOnly(version: String, releasePage: String, reason: String)

    private struct Release: Decodable {
        struct Asset: Decodable {
            let name: String
            let size: Int
            let digest: String?
            let browserDownloadUrl: String
            enum CodingKeys: String, CodingKey { case name, size, digest, browserDownloadUrl = "browser_download_url" }
        }
        let tagName: String
        let prerelease: Bool
        let draft: Bool
        let htmlUrl: String
        let assets: [Asset]?
        enum CodingKeys: String, CodingKey { case tagName = "tag_name", prerelease, draft, htmlUrl = "html_url", assets }
    }

    /// Names of the signed manifest and its signature among a release's files.
    public static func manifestName(channel: UpdateChannel) -> String { "baddel-update-\(channel.rawValue).json" }
    public static func signatureName(channel: UpdateChannel) -> String { manifestName(channel: channel) + ".sig" }

    /// Looks at the release list and says what, if anything, can be installed.
    ///
    /// - Parameter canVerifyManifests: whether this build has a trusted update
    ///   key. Without one, a package that depends on a signed manifest is
    ///   reported as `manualOnly`.
    public static func evaluate(
        releasesJSON: Data, current: String, channel: UpdateChannel, kind: UpdatePackage.Kind, canVerifyManifests: Bool
    ) -> UpdateOffer? {
        guard let currentVersion = SemanticVersion(current),
              let releases = try? JSONDecoder().decode([Release].self, from: releasesJSON) else { return nil }
        let candidates = releases.compactMap { release -> (SemanticVersion, Release)? in
            guard !release.draft, release.htmlUrl.hasPrefix(UpdateCheck.officialReleasePrefix),
                  let version = SemanticVersion(release.tagName) else { return nil }
            let preview = release.prerelease || version.isPrerelease
            return channel == .stable && preview ? nil : (version, release)
        }
        guard let (version, release) = candidates.max(by: { $0.0 < $1.0 }) else { return .upToDate(latest: nil) }
        guard currentVersion < version else { return .upToDate(latest: version.description) }

        func manual(_ reason: String) -> UpdateOffer {
            .manualOnly(version: version.description, releasePage: release.htmlUrl, reason: reason)
        }
        let wanted = kind.fileName(version: version.description)
        guard let asset = release.assets?.first(where: { $0.name == wanted }) else { return manual("noPackageForThisSystem") }
        // The file must be this release's own download, with a size and GitHub's SHA-256.
        let expectedURL = UpdateCheck.officialReleasePrefix + "download/" + release.tagName + "/" + wanted
        guard asset.browserDownloadUrl == expectedURL else { return manual("untrustedLocation") }
        guard asset.size > 0, let digest = asset.digest, digest.hasPrefix("sha256:") else { return manual("noChecksum") }
        let sha256 = String(digest.dropFirst("sha256:".count)).lowercased()
        guard sha256.count == 64, sha256.allSatisfy({ $0.isHexDigit }) else { return manual("noChecksum") }

        if !kind.hasPlatformSignature {
            // No publisher signature the system could check: a signed manifest is required.
            guard canVerifyManifests else { return manual("noTrustedUpdateKey") }
            let names = Set(release.assets?.map(\.name) ?? [])
            guard names.contains(manifestName(channel: channel)), names.contains(signatureName(channel: channel)) else {
                return manual("noSignedManifest")
            }
        }
        return .installable(UpdatePackage(
            kind: kind, version: version.description, fileName: wanted, url: expectedURL, size: asset.size,
            sha256: sha256, releasePage: release.htmlUrl))
    }

    /// For a package that depends on a manifest: the manifest must be validly
    /// signed, for this channel, newer than the running version, and must name
    /// exactly the file the release offers.
    public static func confirm(
        _ package: UpdatePackage, manifest: Data, signatureDER: Data, trustedKeys: [Data], channel: UpdateChannel,
        current: String, arch: String, osVersion: String
    ) -> Result<UpdatePackage, UpdateManifest.Failure> {
        switch UpdateManifest.verified(
            manifest: manifest, signatureDER: signatureDER, trustedKeys: trustedKeys, channel: channel, current: current) {
        case .failure(let failure):
            return .failure(failure)
        case .success(let verified):
            guard verified.version == package.version else { return .failure(.notNewer) }
            switch verified.package(platform: package.kind.manifestPlatform, arch: arch, osVersion: osVersion) {
            case .failure(let failure):
                return .failure(failure)
            case .success(let entry):
                guard entry.url == package.url else { return .failure(.untrustedLocation) }
                guard entry.size == package.size, entry.sha256.lowercased() == package.sha256 else { return .failure(.hashMismatch) }
                return .success(package)
            }
        }
    }
}

/// Checks a downloaded file against the size and SHA-256 it must have. The file
/// is read in pieces, so a large package is never held in memory.
public enum UpdateFile {
    public static func sha256(of url: URL) -> (hex: String, size: Int)? {
        #if canImport(CryptoKit)
        guard let handle = try? FileHandle(forReadingFrom: url) else { return nil }
        defer { try? handle.close() }
        var hasher = SHA256()
        var size = 0
        do {
            // `read(upToCount:)` answers nil or empty data at the end of the file.
            while let chunk = try handle.read(upToCount: 1 << 20), !chunk.isEmpty {
                hasher.update(data: chunk)
                size += chunk.count
            }
        } catch {
            return nil
        }
        return (hasher.finalize().map { String(format: "%02x", $0) }.joined(), size)
        #else
        return nil
        #endif
    }

    public static func matches(_ url: URL, package: UpdatePackage) -> Bool {
        guard let actual = sha256(of: url) else { return false }
        return actual.size == package.size && actual.hex == package.sha256
    }
}

/// What is known about an update in progress, kept in a small file so that an
/// interrupted download or installation can be picked up or cleaned up at the
/// next start. It records a version and a file name, nothing else.
public struct UpdateState: Codable, Equatable, Sendable {
    public enum Stage: String, Codable, Sendable {
        /// The package is downloaded and verified; installation has not started.
        case verified
        /// The package was handed to the installer (or the swap was started).
        case installing
    }

    public var version: String
    public var fileName: String
    public var stage: Stage
    /// The version that was running when the update started.
    public var from: String
    /// What the release said the file is, recorded when the download passed
    /// its checks. After a restart the waiting file is held to exactly this;
    /// it is never trusted for what it happens to contain by then.
    public var size: Int?
    public var sha256: String?
    /// The update channel the release was offered on.
    public var channel: String?

    public static let fileName = "state.json"
    public static let partialSuffix = ".partial"

    public init(version: String, fileName: String, stage: Stage, from: String, size: Int? = nil, sha256: String? = nil, channel: String? = nil) {
        self.version = version
        self.fileName = fileName
        self.stage = stage
        self.from = from
        self.size = size
        self.sha256 = sha256
        self.channel = channel
    }

    /// The record of a package that has just passed its checks.
    public init(package: UpdatePackage, stage: Stage, from: String, channel: UpdateChannel) {
        self.init(
            version: package.version, fileName: package.fileName, stage: stage, from: from,
            size: package.size, sha256: package.sha256, channel: channel.rawValue)
    }

    /// The package this record describes, if the record is complete: the file
    /// name is the release's own name for that version, and a size and a
    /// SHA-256 were recorded.
    public func package(kind: UpdatePackage.Kind) -> UpdatePackage? {
        guard let size, size > 0, let sha256, sha256.count == 64, sha256.allSatisfy({ $0.isHexDigit && !$0.isUppercase }),
              fileName == kind.fileName(version: version) else { return nil }
        return UpdatePackage(
            kind: kind, version: version, fileName: fileName,
            url: UpdateCheck.officialReleasePrefix + "download/v\(version)/\(fileName)", size: size, sha256: sha256,
            releasePage: UpdateCheck.officialReleasePrefix + "tag/v\(version)")
    }

    public enum Resolution: Equatable, Sendable {
        case nothing
        /// The running version is the one that was being installed (or newer).
        case completed(version: String)
        /// The package is still there and intact; installing can be offered again.
        case resumable(UpdateState)
        /// The record or its package is unusable and was removed.
        case discarded
    }

    public static func load(from directory: URL) -> UpdateState? {
        guard let data = try? Data(contentsOf: directory.appendingPathComponent(fileName)) else { return nil }
        return try? JSONDecoder().decode(UpdateState.self, from: data)
    }

    public func save(to directory: URL) throws {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        try JSONEncoder().encode(self).write(to: directory.appendingPathComponent(Self.fileName), options: .atomic)
    }

    /// Removes everything the updater keeps in its folder: the record, the
    /// package and unfinished downloads. Nothing else lives there.
    public static func clear(_ directory: URL) {
        let fileManager = FileManager.default
        for name in (try? fileManager.contentsOfDirectory(atPath: directory.path)) ?? [] {
            try? fileManager.removeItem(at: directory.appendingPathComponent(name))
        }
    }

    /// Called at start. Unfinished downloads are always removed. A recorded
    /// update is finished if the running version has reached it. It is offered
    /// again only if all of this holds: the record carries the release's size
    /// and SHA-256, it was offered on the channel that is selected now, the
    /// waiting file still has exactly that size and SHA-256, and the platform's
    /// own check (`isIntact`) accepts it. Otherwise it is discarded.
    public static func resolve(
        in directory: URL, runningVersion: String, channel: UpdateChannel, kind: UpdatePackage.Kind,
        isIntact: (URL, UpdateState) -> Bool
    ) -> Resolution {
        let fileManager = FileManager.default
        for name in (try? fileManager.contentsOfDirectory(atPath: directory.path)) ?? [] where name.hasSuffix(partialSuffix) {
            try? fileManager.removeItem(at: directory.appendingPathComponent(name))
        }
        guard fileManager.fileExists(atPath: directory.appendingPathComponent(fileName).path) else { return .nothing }
        guard let state = load(from: directory), let target = SemanticVersion(state.version),
              let running = SemanticVersion(runningVersion),
              !state.fileName.contains("/"), !state.fileName.hasPrefix(".") else {
            clear(directory)
            return .discarded
        }
        if running >= target {
            clear(directory)
            return .completed(version: state.version)
        }
        let package = directory.appendingPathComponent(state.fileName)
        guard let expected = state.package(kind: kind), state.channel == channel.rawValue,
              fileManager.fileExists(atPath: package.path), UpdateFile.matches(package, package: expected),
              isIntact(package, state) else {
            clear(directory)
            return .discarded
        }
        return .resumable(state)
    }
}
