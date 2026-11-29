import AppKit
import BaddelCore
import BaddelMacKit

/// The window for one update: download with progress and Cancel, verification,
/// then a clear last step before the system's Installer takes over.
final class UpdateWindowController: NSWindowController, NSWindowDelegate {
    private let package: UpdatePackage
    private let channel: UpdateChannel
    private let label = NSTextField(wrappingLabelWithString: "")
    private let bar = NSProgressIndicator()
    private let primary = NSButton(title: "Cancel", target: nil, action: nil)
    private let secondary = NSButton(title: "Later", target: nil, action: nil)
    private var download: MacUpdater.Download?
    private var verifiedFile: URL?
    /// Called when the window is finished with, whatever the outcome.
    var onClose: (() -> Void)?

    init(package: UpdatePackage, channel: UpdateChannel, alreadyVerified file: URL? = nil) {
        self.package = package
        self.channel = channel
        let window = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 440, height: 150), styleMask: [.titled, .closable], backing: .buffered, defer: false)
        window.title = "Baddel Update"
        super.init(window: window)
        window.delegate = self
        label.preferredMaxLayoutWidth = 392
        bar.isIndeterminate = false
        bar.minValue = 0
        bar.maxValue = 1
        primary.target = self
        primary.action = #selector(primaryPressed)
        primary.keyEquivalent = "\r"
        secondary.target = self
        secondary.action = #selector(secondaryPressed)
        let buttons = NSStackView(views: [secondary, primary])
        buttons.spacing = 8
        let stack = NSStackView(views: [label, bar, buttons])
        stack.orientation = .vertical
        stack.alignment = .trailing
        stack.spacing = 14
        stack.edgeInsets = NSEdgeInsets(top: 20, left: 24, bottom: 18, right: 24)
        stack.translatesAutoresizingMaskIntoConstraints = false
        let content = NSView()
        content.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: content.leadingAnchor), stack.trailingAnchor.constraint(equalTo: content.trailingAnchor),
            stack.topAnchor.constraint(equalTo: content.topAnchor), stack.bottomAnchor.constraint(equalTo: content.bottomAnchor),
            label.widthAnchor.constraint(equalToConstant: 392), bar.widthAnchor.constraint(equalToConstant: 392),
        ])
        window.contentView = content
        if let file { showReady(file) } else { startDownload() }
        window.setContentSize(content.fittingSize)
        window.center()
    }

    required init?(coder: NSCoder) { fatalError("not used") }

    func present() {
        NSApp.activate(ignoringOtherApps: true)
        window?.makeKeyAndOrderFront(nil)
    }

    private func startDownload() {
        label.stringValue = "Downloading Baddel \(package.version)…"
        bar.isHidden = false
        bar.doubleValue = 0
        primary.title = "Cancel"
        secondary.isHidden = true
        let download = MacUpdater.Download(package, progress: { [weak self] fraction in
            self?.bar.doubleValue = fraction
        }, completion: { [weak self] result in
            guard let self else { return }
            self.download = nil
            switch result {
            case .success(let file): self.verify(file)
            case .failure(.cancelled): self.close()
            case .failure(let failure): self.showFailure(failure)
            }
        })
        self.download = download
        download.start()
    }

    private func verify(_ file: URL) {
        label.stringValue = "Checking the download: its signature, Apple’s notarization and its contents…"
        bar.isIndeterminate = true
        bar.startAnimation(nil)
        primary.isEnabled = false
        let package = self.package
        let channel = self.channel
        DispatchQueue.global(qos: .userInitiated).async {
            let result = MacUpdater.verify(file, version: package.version, package: package)
            DispatchQueue.main.async {
                self.bar.stopAnimation(nil)
                self.bar.isIndeterminate = false
                self.primary.isEnabled = true
                switch result {
                case .success:
                    // Kept as "verified": if the app quits now, the next start offers it again.
                    try? UpdateState(package: package, stage: .verified, from: AppInfo.version, channel: channel)
                        .save(to: MacUpdater.directory)
                    self.showReady(file)
                case .failure(let failure):
                    try? FileManager.default.removeItem(at: file)
                    self.showFailure(failure)
                }
            }
        }
    }

    private func showReady(_ file: URL) {
        verifiedFile = file
        bar.isHidden = true
        label.stringValue = "Baddel \(package.version) is downloaded and verified: signed by HEALTH 360 AI LTD and notarized by Apple.\n\n"
            + "The macOS Installer will open and ask for an administrator password. Baddel quits now and reopens when the Installer has finished. "
            + "Your settings and clipboard history are kept."
        primary.title = "Install Now"
        secondary.title = "Later"
        secondary.isHidden = false
        window?.setContentSize(window?.contentView?.fittingSize ?? .zero)
    }

    private func showFailure(_ failure: MacUpdater.Failure) {
        verifiedFile = nil
        bar.isHidden = true
        let reason: String
        switch failure {
        case .downloadFailed: reason = "The download did not complete. Check your connection and try again."
        case .wrongSizeOrHash: reason = "The downloaded file is not the one published for this release, so it was deleted."
        case .notSigned, .wrongSigner: reason = "The downloaded package is not signed by Baddel’s publisher, so it was deleted."
        case .notNotarized, .rejectedByGatekeeper: reason = "macOS did not accept the downloaded package, so it was deleted."
        case .unexpectedContents, .wrongVersion: reason = "The downloaded package does not contain what a Baddel update contains, so it was deleted."
        case .couldNotOpenInstaller: reason = "The Installer could not be opened. The verified package is kept; try again from the Baddel menu."
        case .cancelled: reason = "Cancelled."
        }
        label.stringValue = "Baddel \(package.version) was not installed.\n\n\(reason) Nothing was changed. (\(failure.rawValue))"
        primary.title = "Open Release Page"
        secondary.title = "Close"
        secondary.isHidden = false
        window?.setContentSize(window?.contentView?.fittingSize ?? .zero)
    }

    @objc private func primaryPressed() {
        if let download {
            download.cancel()
        } else if let file = verifiedFile {
            // Checking the package again and opening the Installer take seconds;
            // the window stays responsive while they run.
            verifiedFile = nil
            label.stringValue = "Checking the package once more and opening the Installer…"
            bar.isHidden = false
            bar.isIndeterminate = true
            bar.startAnimation(nil)
            primary.isEnabled = false
            secondary.isEnabled = false
            let package = self.package
            let channel = self.channel
            MacUpdater.handOffInBackground(file, package: package, runningVersion: AppInfo.version, channel: channel) { result in
                do {
                    self.bar.stopAnimation(nil)
                    self.bar.isIndeterminate = false
                    self.primary.isEnabled = true
                    self.secondary.isEnabled = true
                    switch result {
                    case .success:
                        MacUpdater.reopenAfterInstaller()
                        NSApp.terminate(nil)
                    case .failure(let failure):
                        if failure != .couldNotOpenInstaller {
                            try? FileManager.default.removeItem(at: file)
                            UpdateState.clear(MacUpdater.directory)
                        }
                        self.showFailure(failure)
                    }
                }
            }
        } else if let url = URL(string: package.releasePage) {
            NSWorkspace.shared.open(url)
            close()
        }
    }

    @objc private func secondaryPressed() { close() }

    func windowWillClose(_ notification: Notification) {
        download?.cancel()
        download = nil
        onClose?()
    }
}
