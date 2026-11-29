import AppKit
import BaddelCore
import Foundation

/// Downloads, verifies and installs a newer Baddel on macOS.
///
/// The only thing ever installed is the project's installer package, and only
/// after every one of these holds for the downloaded file:
///
/// 1. it is the file GitHub lists for that release: same size, same SHA-256;
/// 2. macOS says it is signed with a Developer ID Installer certificate of the
///    team compiled in here (`teamID`), and that Apple notarized it;
/// 3. Gatekeeper's installer assessment accepts it;
/// 4. it contains exactly what a Baddel installer contains: the package
///    identifier and version expected, `/Applications/Baddel.app` and nothing
///    else, and no scripts.
///
/// Installing is then handed to the system's Installer, which asks for the
/// administrator password itself. Baddel runs nothing with elevated rights and
/// never replaces its own files. Settings and clipboard history live elsewhere
/// and are not touched.
public enum MacUpdater {
    /// HEALTH 360 AI LTD.
    public static let teamID = "7NGNGSXQK5"
    public static let packageIdentifier = "app.baddel.Baddel.pkg"

    public enum Failure: String, Error, Equatable, Sendable {
        case downloadFailed
        case cancelled
        case wrongSizeOrHash
        case notSigned
        case wrongSigner
        case notNotarized
        case rejectedByGatekeeper
        case unexpectedContents
        case wrongVersion
        case couldNotOpenInstaller
    }

    /// `~/Library/Application Support/Baddel/Updates`, or `BADDEL_UPDATES_DIR`
    /// (used by checks so they never touch the real folder).
    public static var directory: URL {
        if let override = ProcessInfo.processInfo.environment["BADDEL_UPDATES_DIR"], !override.isEmpty {
            return URL(fileURLWithPath: override, isDirectory: true)
        }
        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support")
        return support.appendingPathComponent("Baddel/Updates", isDirectory: true)
    }

    // MARK: - Verification

    private static func run(_ tool: String, _ arguments: [String]) -> (status: Int32, output: String) {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: tool)
        process.arguments = arguments
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = pipe
        do { try process.run() } catch { return (-1, "") }
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        return (process.terminationStatus, String(decoding: data, as: UTF8.self))
    }

    /// Everything that must be true of a package before it is opened. Checks
    /// 2 to 4 of the type's description; pass `package` to include check 1.
    public static func verify(_ file: URL, version: String, package: UpdatePackage? = nil) -> Result<Void, Failure> {
        if let package, !UpdateFile.matches(file, package: package) { return .failure(.wrongSizeOrHash) }

        let signature = run("/usr/sbin/pkgutil", ["--check-signature", file.path])
        guard signature.status == 0,
              signature.output.contains("signed by a developer certificate issued by Apple for distribution") else {
            return .failure(.notSigned)
        }
        // The leaf certificate is the first one listed.
        let leaf = signature.output.components(separatedBy: "\n").first { $0.contains("1. ") } ?? ""
        guard leaf.contains("Developer ID Installer: "), leaf.hasSuffix("(\(teamID))") else { return .failure(.wrongSigner) }
        guard signature.output.contains("Notarization: trusted by the Apple notary service") else { return .failure(.notNotarized) }

        let gatekeeper = run("/usr/sbin/spctl", ["--assess", "--type", "install", "-vv", file.path])
        guard gatekeeper.status == 0, gatekeeper.output.contains(": accepted"),
              gatekeeper.output.contains("source=Notarized Developer ID"),
              gatekeeper.output.contains("(\(teamID))") else { return .failure(.rejectedByGatekeeper) }

        let scratch = FileManager.default.temporaryDirectory.appendingPathComponent("baddel-update-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: scratch) }
        guard run("/usr/sbin/pkgutil", ["--expand", file.path, scratch.path]).status == 0,
              let components = try? FileManager.default.contentsOfDirectory(atPath: scratch.path) else {
            return .failure(.unexpectedContents)
        }
        // One component, no scripts, installing only the app.
        let packages = components.filter { $0.hasSuffix(".pkg") }
        guard packages.count == 1 else { return .failure(.unexpectedContents) }
        let component = scratch.appendingPathComponent(packages[0])
        guard !FileManager.default.fileExists(atPath: component.appendingPathComponent("Scripts").path),
              let info = try? String(contentsOf: component.appendingPathComponent("PackageInfo"), encoding: .utf8),
              !info.contains("<preinstall"), !info.contains("<postinstall"),
              info.contains("identifier=\"\(packageIdentifier)\""), info.contains("install-location=\"/\"") else {
            return .failure(.unexpectedContents)
        }
        let listing = run("/usr/bin/lsbom", ["-s", component.appendingPathComponent("Bom").path])
        // Extended attributes travel in the archive as "._name" companions of
        // the entry they belong to; each is judged by that entry's path.
        let paths = listing.output.split(separator: "\n").map { line -> String in
            var parts = line.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
            if let last = parts.last, last.hasPrefix("._"), last.count > 2 { parts[parts.count - 1] = String(last.dropFirst(2)) }
            return parts.joined(separator: "/")
        }
        guard listing.status == 0, !paths.isEmpty,
              paths.allSatisfy({ $0 == "." || $0 == "./Applications" || $0 == "./Applications/Baddel.app" || $0.hasPrefix("./Applications/Baddel.app/") }),
              paths.contains("./Applications/Baddel.app/Contents/MacOS/Baddel") else {
            return .failure(.unexpectedContents)
        }
        guard info.contains(" version=\"\(version)\"") else { return .failure(.wrongVersion) }
        return .success(())
    }

    // MARK: - Download

    /// One download, with progress, that can be cancelled. The file is written
    /// under a `.partial` name and only gets its real name once it is complete.
    public final class Download: NSObject, URLSessionDownloadDelegate {
        private let package: UpdatePackage
        private let directory: URL
        private let progress: (Double) -> Void
        private let completion: (Result<URL, Failure>) -> Void
        private var session: URLSession?
        private var task: URLSessionDownloadTask?
        private var finished = false

        public init(
            _ package: UpdatePackage, into directory: URL = MacUpdater.directory,
            progress: @escaping (Double) -> Void, completion: @escaping (Result<URL, Failure>) -> Void
        ) {
            self.package = package
            self.directory = directory
            self.progress = progress
            self.completion = completion
        }

        public func start() {
            // Only this release's own file on the official releases page is fetched.
            guard package.url.hasPrefix(UpdateCheck.officialReleasePrefix + "download/"), let url = URL(string: package.url),
                  !package.fileName.contains("/") else { return finish(.failure(.downloadFailed)) }
            try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
            let configuration = URLSessionConfiguration.ephemeral
            configuration.httpCookieStorage = nil
            configuration.httpShouldSetCookies = false
            configuration.timeoutIntervalForRequest = 30
            let session = URLSession(configuration: configuration, delegate: self, delegateQueue: nil)
            self.session = session
            var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData)
            request.setValue("Baddel-updater", forHTTPHeaderField: "User-Agent")
            task = session.downloadTask(with: request)
            task?.resume()
        }

        public func cancel() {
            task?.cancel()
            finish(.failure(.cancelled))
        }

        private func finish(_ result: Result<URL, Failure>) {
            DispatchQueue.main.async {
                guard !self.finished else { return }
                self.finished = true
                self.session?.invalidateAndCancel()
                self.completion(result)
            }
        }

        public func urlSession(
            _ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytesWritten: Int64,
            totalBytesWritten: Int64, totalBytesExpectedToWrite: Int64
        ) {
            // A server that sends more than the release says is cut off.
            if totalBytesWritten > Int64(package.size) { downloadTask.cancel(); return finish(.failure(.wrongSizeOrHash)) }
            let fraction = min(Double(totalBytesWritten) / Double(max(package.size, 1)), 1)
            DispatchQueue.main.async { if !self.finished { self.progress(fraction) } }
        }

        public func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
            guard (downloadTask.response as? HTTPURLResponse)?.statusCode == 200 else { return finish(.failure(.downloadFailed)) }
            let partial = directory.appendingPathComponent(package.fileName + UpdateState.partialSuffix)
            let final = directory.appendingPathComponent(package.fileName)
            try? FileManager.default.removeItem(at: partial)
            do { try FileManager.default.moveItem(at: location, to: partial) } catch { return finish(.failure(.downloadFailed)) }
            guard UpdateFile.matches(partial, package: package) else {
                try? FileManager.default.removeItem(at: partial)
                return finish(.failure(.wrongSizeOrHash))
            }
            try? FileManager.default.removeItem(at: final)
            do { try FileManager.default.moveItem(at: partial, to: final) } catch { return finish(.failure(.downloadFailed)) }
            finish(.success(final))
        }

        public func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
            if let error = error as NSError? {
                finish(.failure(error.code == NSURLErrorCancelled ? .cancelled : .downloadFailed))
            }
        }
    }

    // MARK: - Installing and recovery

    /// Verifies the downloaded package once more, records that installation is
    /// starting, and opens the package in the system's Installer. The record
    /// lets the next start tell a finished update from an abandoned one.
    ///
    /// This runs the package checks and waits for the Installer to open, which
    /// takes seconds: call it off the main thread.
    public static func handOff(
        _ file: URL, package: UpdatePackage, runningVersion: String, channel: UpdateChannel, directory: URL = MacUpdater.directory,
        open: ((URL) -> Bool)? = nil
    ) -> Result<Void, Failure> {
        if case .failure(let failure) = verify(file, version: package.version, package: package) { return .failure(failure) }
        let state = UpdateState(package: package, stage: .installing, from: runningVersion, channel: channel)
        // A check passes its own `open`, so that no Installer window appears.
        if let open {
            try? state.save(to: directory)
            return open(file) ? .success(()) : .failure(.couldNotOpenInstaller)
        }
        try? state.save(to: directory)
        let installer = URL(fileURLWithPath: "/System/Library/CoreServices/Installer.app")
        let configuration = NSWorkspace.OpenConfiguration()
        var opened = false
        let done = DispatchSemaphore(value: 0)
        NSWorkspace.shared.open([file], withApplicationAt: installer, configuration: configuration) { _, error in
            opened = error == nil
            done.signal()
        }
        _ = done.wait(timeout: .now() + 10)
        return opened ? .success(()) : .failure(.couldNotOpenInstaller)
    }

    /// The two slow steps as the app runs them: on a background queue, with the
    /// answer delivered on the main thread. The app's windows and its shortcut
    /// keep working while a package is being checked.
    public static func resolvePendingInBackground(
        runningVersion: String, channel: UpdateChannel, directory: URL = MacUpdater.directory,
        completion: @escaping (UpdateState.Resolution) -> Void
    ) {
        DispatchQueue.global(qos: .utility).async {
            let resolution = resolvePending(runningVersion: runningVersion, channel: channel, directory: directory)
            DispatchQueue.main.async { completion(resolution) }
        }
    }

    public static func handOffInBackground(
        _ file: URL, package: UpdatePackage, runningVersion: String, channel: UpdateChannel, directory: URL = MacUpdater.directory,
        open: ((URL) -> Bool)? = nil, completion: @escaping (Result<Void, Failure>) -> Void
    ) {
        DispatchQueue.global(qos: .userInitiated).async {
            let result = handOff(file, package: package, runningVersion: runningVersion, channel: channel, directory: directory, open: open)
            DispatchQueue.main.async { completion(result) }
        }
    }

    /// Starts a small watcher that reopens Baddel from Applications once the
    /// Installer has quit. It runs nothing else. It never opens Baddel while the
    /// Installer is still running (the Installer would only ask to close it
    /// again), and gives up after an hour.
    public static func reopenAfterInstaller() {
        let script = """
            n=0
            sleep 3
            while /usr/bin/pgrep -x Installer >/dev/null 2>&1; do
                [ $n -ge 3600 ] && exit 0
                sleep 1
                n=$((n+1))
            done
            [ -d /Applications/Baddel.app ] && /usr/bin/open /Applications/Baddel.app
            """
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        process.arguments = ["-c", script]
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try? process.run()
    }

    /// Called at start: removes unfinished downloads, and says whether an update
    /// was completed, can be offered again, or left nothing behind.
    ///
    /// A waiting package is offered again only if it still is the file the
    /// release described when it was downloaded (the recorded size and SHA-256),
    /// was offered on the channel selected now, and passes the full package
    /// check again. The check takes seconds: call this off the main thread.
    public static func resolvePending(
        runningVersion: String, channel: UpdateChannel, directory: URL = MacUpdater.directory
    ) -> UpdateState.Resolution {
        UpdateState.resolve(in: directory, runningVersion: runningVersion, channel: channel, kind: .macosInstaller) { file, state in
            guard let package = state.package(kind: .macosInstaller) else { return false }
            if case .success = verify(file, version: state.version, package: package) { return true }
            return false
        }
    }
}
