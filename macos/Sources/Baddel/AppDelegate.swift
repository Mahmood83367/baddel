import AppKit
import BaddelCore
import BaddelMacKit

final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    private let settings = Settings.shared
    private let hotKeys = HotKeyCenter()
    private let clipboardHotKey = HotKeyCenter(id: 2)
    private let clipboardShortcut = Shortcut(keyCode: 9, carbonModifiers: Shortcut.default.carbonModifiers)
    private var coordinator: CorrectionCoordinator?
    private var statusItem: NSStatusItem?
    private lazy var permissionWindow = PermissionWindowController()
    private lazy var preferencesWindow = PreferencesWindowController()
    private lazy var clipboardHistory: ClipboardHistory = {
        let files = FileManager.default
        let support = files.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? files.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support")
        return ClipboardHistory(directory: support.appendingPathComponent("Baddel/Clipboard", isDirectory: true))
    }()
    private lazy var clipboardWindow = ClipboardWindowController(history: clipboardHistory)

    private let shortcutItem = NSMenuItem(title: "", action: nil, keyEquivalent: "")
    private let accessItem = NSMenuItem(title: "", action: #selector(showPermission), keyEquivalent: "")
    private let undoItem = NSMenuItem(title: "Undo Last Correction", action: #selector(undoLast), keyEquivalent: "")
    private let updateItem = NSMenuItem(title: "Check for Updates…", action: #selector(checkForUpdates), keyEquivalent: "")

    func applicationDidFinishLaunching(_ notification: Notification) {
        let store: LayoutStore
        do {
            store = try BaddelResources.loadLayouts()
        } catch {
            let alert = NSAlert()
            alert.messageText = "Baddel can't find its keyboard layout data."
            alert.informativeText = "Reinstall the app, or set BADDEL_LAYOUTS_DIR to the shared/layouts folder."
            alert.runModal()
            NSApp.terminate(nil)
            return
        }

        let coordinator = CorrectionCoordinator(store: store, settings: settings)
        coordinator.onNeedsPermission = { [weak self] in self?.showPermission() }
        coordinator.onUndoAvailabilityChanged = { [weak self] available in self?.undoItem.isEnabled = available }
        self.coordinator = coordinator

        hotKeys.onPress = { [weak coordinator] isRepeat in coordinator?.hotKeyPressed(isRepeat: isRepeat) }
        hotKeys.onRelease = { [weak coordinator] in coordinator?.hotKeyReleased() }
        hotKeys.register(settings.shortcut)
        // The shortcut is shared with terminal apps by letting go of it while
        // one of them is in front. Only the frontmost app's identity is used.
        NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didActivateApplicationNotification, object: nil, queue: .main
        ) { [weak self] _ in self?.shareShortcutWithFrontApp() }
        shareShortcutWithFrontApp()
        clipboardHistory.setRecording(ClipboardWindowController.recordsHistory)
        clipboardHotKey.onPress = { [weak self] isRepeat in if !isRepeat { self?.showClipboard() } }
        clipboardHotKey.register(clipboardShortcut)

        PreferencesWindowController.customLayouts = store.layouts.values.filter { $0.id.hasPrefix(LayoutStore.customPrefix) }
        buildMenu()
        if !AccessibilityPermission.isGranted { showPermission() }
        refreshPendingUpdate()
        checkAutomaticallyIfDue()
        Timer.scheduledTimer(withTimeInterval: 60 * 60, repeats: true) { [weak self] _ in self?.checkAutomaticallyIfDue() }
    }

    private func buildMenu() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let image = NSImage(systemSymbolName: "keyboard", accessibilityDescription: "Baddel") {
            item.button?.image = image
        } else {
            item.button?.title = "بدّل"
        }
        let menu = NSMenu()
        menu.delegate = self
        menu.autoenablesItems = false
        shortcutItem.isEnabled = false
        accessItem.target = self
        undoItem.target = self
        undoItem.isEnabled = false
        menu.addItem(shortcutItem)
        menu.addItem(accessItem)
        menu.addItem(.separator())
        menu.addItem(undoItem)
        let clipboardTitle = clipboardHotKey.isRegistered
            ? "Clipboard History… (\(clipboardShortcut.displayString))" : "Clipboard History…"
        let clipboard = NSMenuItem(title: clipboardTitle, action: #selector(showClipboard), keyEquivalent: "")
        clipboard.target = self
        menu.addItem(clipboard)
        menu.addItem(.separator())
        let preferences = NSMenuItem(title: "Settings…", action: #selector(showPreferences), keyEquivalent: ",")
        preferences.target = self
        menu.addItem(preferences)
        updateItem.target = self
        menu.addItem(updateItem)
        let about = NSMenuItem(title: "About Baddel", action: #selector(showAbout), keyEquivalent: "")
        about.target = self
        menu.addItem(about)
        menu.addItem(NSMenuItem(title: "Quit Baddel", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q"))
        item.menu = menu
        statusItem = item
        menuNeedsUpdate(menu)
    }

    /// Releases the shortcut while a terminal app is frontmost and pass-through
    /// is active, and holds it otherwise.
    private func shareShortcutWithFrontApp() {
        guard !recordingShortcut else { return }
        let front = NSWorkspace.shared.frontmostApplication?.bundleIdentifier
        let pass = TerminalSharing.isActive(settings: settings) && TerminalSharing.isTerminal(bundleID: front, settings: settings)
        // Coming to a terminal drops any press that was still waiting to run.
        if TerminalSharing.isTerminal(bundleID: front, settings: settings) { coordinator?.settingsChanged() }
        if pass {
            if hotKeys.isRegistered { hotKeys.unregister() }
            passedToTerminal = true
        } else {
            if passedToTerminal || !hotKeys.isRegistered { hotKeys.register(settings.shortcut) }
            passedToTerminal = false
        }
    }

    private var passedToTerminal = false
    private var recordingShortcut = false

    func menuNeedsUpdate(_ menu: NSMenu) {
        shortcutItem.title = hotKeys.isRegistered
            ? "Fix text: \(settings.shortcut.displayString)  (press twice for the whole field)"
            : passedToTerminal
            ? "Fix text: \(settings.shortcut.displayString)  (handled by the terminal in front)"
            : "Shortcut \(settings.shortcut.displayString) is unavailable — choose another in Settings"
        accessItem.title = AccessibilityPermission.isGranted
            ? "Accessibility access: granted"
            : "Grant Accessibility Access…"
    }

    @objc private func showPermission() {
        permissionWindow.present()
    }

    @objc private func showClipboard() {
        clipboardWindow.present()
    }

    @objc private func showPreferences() {
        preferencesWindow.applyShortcut = { [weak self] shortcut in self?.hotKeys.register(shortcut) ?? false }
        preferencesWindow.suspendHotKey = { [weak self] suspended in
            guard let self else { return }
            // While recording, the current shortcut must reach the recorder.
            self.recordingShortcut = suspended
            if suspended { self.hotKeys.unregister() } else if !self.hotKeys.isRegistered {
                self.hotKeys.register(self.settings.shortcut)
            }
        }
        preferencesWindow.onSettingsChanged = { [weak self] in
            self?.coordinator?.settingsChanged()
            self?.shareShortcutWithFrontApp()
            self?.updateChannelMayHaveChanged()
        }
        preferencesWindow.present()
    }

    // Updates ---------------------------------------------------------------

    /// Manual check: asks GitHub for the release list. A newer release can be
    /// installed from here when its installer package is published; otherwise
    /// its release page is offered. Nothing is installed without being asked.
    @objc private func checkForUpdates() {
        if resolvingPending != 0 {
            afterResolvingPending = { [weak self] in self?.checkForUpdates() }
            return
        }
        if let ready = readyUpdate {
            presentUpdate(ready.package, verified: ready.file)
            return
        }
        let channel = settings.updateChannel
        UpdateChecker.offer(current: AppInfo.version, channel: channel) { [weak self] offer in
            guard let self else { return }
            self.noteOffer(offer)
            let alert = NSAlert()
            var install: UpdatePackage?
            var page: String?
            switch offer {
            case nil:
                alert.messageText = "Couldn't check for updates"
                alert.informativeText = "The release list could not be read. Check your connection and try again."
            case .installable(let package):
                install = package
                page = package.releasePage
                alert.messageText = "Baddel \(package.version) is available"
                alert.informativeText = "You have \(AppInfo.version). Baddel can download the installer, check that it is signed by its "
                    + "publisher and notarized by Apple, and hand it to the macOS Installer."
                alert.addButton(withTitle: "Install Update")
                alert.addButton(withTitle: "Release Notes")
                alert.addButton(withTitle: "Later")
            case .manualOnly(let version, let releasePage, let reason):
                page = releasePage
                alert.messageText = "Baddel \(version) is available"
                alert.informativeText = "You have \(AppInfo.version). This release cannot be installed from inside Baddel "
                    + "(\(reason)). Open the release page to download it and check its SHA-256."
                alert.addButton(withTitle: "Open Release Page")
                alert.addButton(withTitle: "Later")
            case .upToDate(let latest):
                if let latest {
                    alert.messageText = "Baddel is up to date"
                    alert.informativeText = "You have \(AppInfo.version). The newest \(channel == .stable ? "stable release" : "release") is \(latest)."
                } else {
                    alert.messageText = "No \(channel == .stable ? "stable release" : "release") yet"
                    alert.informativeText = "You have \(AppInfo.version). To hear about previews, choose "
                        + "\"Stable releases and previews\" in Settings."
                }
            }
            NSApp.activate(ignoringOtherApps: true)
            let answer = alert.runModal()
            if let install, answer == .alertFirstButtonReturn {
                self.presentUpdate(install, verified: nil)
            } else if let page, let url = URL(string: page),
                      (install == nil && answer == .alertFirstButtonReturn) || (install != nil && answer == .alertSecondButtonReturn) {
                NSWorkspace.shared.open(url)
            }
        }
    }

    private var updateWindow: UpdateWindowController?
    /// A package that is already downloaded and verified, waiting to be installed.
    private var readyUpdate: (package: UpdatePackage, file: URL)?

    private func presentUpdate(_ package: UpdatePackage, verified file: URL?) {
        updateWindow?.close()
        let window = UpdateWindowController(package: package, channel: settings.updateChannel, alreadyVerified: file)
        window.onClose = { [weak self] in
            self?.updateWindow = nil
            self?.refreshPendingUpdate()
        }
        updateWindow = window
        window.present()
    }

    private func noteOffer(_ offer: UpdateOffer?) {
        guard readyUpdate == nil else { return }
        switch offer {
        case .installable(let package): updateItem.title = "Install Baddel \(package.version)…"
        case .manualOnly(let version, _, _): updateItem.title = "Baddel \(version) is available…"
        default: updateItem.title = "Check for Updates…"
        }
    }

    /// At start, after the update window closes, and when the update channel
    /// changes: finish, offer again or clean up whatever an earlier update left
    /// behind. Checking a waiting package takes seconds (its hash, signature and
    /// notarization), so it runs in the background; until it has answered,
    /// nothing else about updates starts.
    private func refreshPendingUpdate() {
        readyUpdate = nil
        resolvingPending += 1
        let generation = resolvingPending
        let channel = settings.updateChannel
        pendingChannel = channel
        MacUpdater.resolvePendingInBackground(runningVersion: AppInfo.version, channel: channel) { [weak self] resolution in
            do {
                guard let self, generation == self.resolvingPending else { return }
                self.resolvingPending = 0
                switch resolution {
                case .completed(let version):
                    self.updateItem.title = "Check for Updates…"
                    self.justUpdatedTo = version
                case .resumable(let state):
                    if let package = state.package(kind: .macosInstaller) {
                        self.readyUpdate = (package, MacUpdater.directory.appendingPathComponent(state.fileName))
                        self.updateItem.title = "Install Baddel \(state.version)…"
                    }
                case .discarded:
                    self.updateItem.title = "Check for Updates…"
                case .nothing:
                    break
                }
                let waiting = self.afterResolvingPending
                self.afterResolvingPending = nil
                waiting?()
            }
        }
    }

    /// Not zero while a waiting update is being checked in the background.
    private var resolvingPending = 0
    /// What the user asked for while that check was running.
    private var afterResolvingPending: (() -> Void)?

    /// A package downloaded for one channel is not offered on another: changing
    /// the channel in Settings drops whatever was waiting.
    private func updateChannelMayHaveChanged() {
        guard settings.updateChannel != pendingChannel else { return }
        pendingChannel = settings.updateChannel
        updateWindow?.close()
        backgroundDownload?.cancel()
        backgroundDownload = nil
        refreshPendingUpdate()
    }

    /// The channel the waiting update was last checked against.
    private var pendingChannel: UpdateChannel?

    /// Set when this start is the first one after an update.
    private(set) var justUpdatedTo: String?

    /// The opt-in daily check. It only changes the menu item; it shows no
    /// window. With "download updates automatically" also on, a newer installer
    /// is downloaded and verified in the background, and then waits to be
    /// installed: installing always asks first.
    private func checkAutomaticallyIfDue() {
        guard settings.checksForUpdatesAutomatically, resolvingPending == 0 else { return }
        if let last = settings.lastAutomaticUpdateCheck, Date().timeIntervalSince(last) < 24 * 60 * 60 { return }
        settings.lastAutomaticUpdateCheck = Date()
        let channel = settings.updateChannel
        UpdateChecker.offer(current: AppInfo.version, channel: channel) { [weak self] offer in
            guard let self else { return }
            self.noteOffer(offer)
            guard self.settings.downloadsUpdatesAutomatically, self.readyUpdate == nil, self.updateWindow == nil,
                  case .installable(let package) = offer else { return }
            let download = MacUpdater.Download(package, progress: { _ in }, completion: { [weak self] result in
                self?.backgroundDownload = nil
                guard case .success(let file) = result else { return }
                DispatchQueue.global(qos: .utility).async {
                    guard case .success = MacUpdater.verify(file, version: package.version, package: package) else {
                        try? FileManager.default.removeItem(at: file)
                        return
                    }
                    try? UpdateState(package: package, stage: .verified, from: AppInfo.version, channel: channel)
                        .save(to: MacUpdater.directory)
                    DispatchQueue.main.async { self?.refreshPendingUpdate() }
                }
            })
            self.backgroundDownload = download
            download.start()
        }
    }

    private var backgroundDownload: MacUpdater.Download?

    /// The standard About panel, with the copyright and license notice.
    @objc private func showAbout() {
        let credits = NSAttributedString(
            string: """
                Fixes text typed with the wrong keyboard layout (Arabic / English).

                Released under the MIT License. The full license text is in the LICENSE file \
                distributed with this app. Copies and forks that redistribute Baddel must keep \
                this copyright notice and the license notice.

                \(AppInfo.projectURL)
                """,
            attributes: [.font: NSFont.systemFont(ofSize: 11), .foregroundColor: NSColor.labelColor])
        NSApp.activate(ignoringOtherApps: true)
        NSApp.orderFrontStandardAboutPanel(options: [
            .applicationName: "Baddel",
            .applicationVersion: AppInfo.version,
            .version: "",
            .credits: credits,
            NSApplication.AboutPanelOptionKey(rawValue: "Copyright"): AppInfo.copyright,
        ])
    }

    @objc private func undoLast() {
        coordinator?.undoLast()
    }
}

enum AppInfo {
    static let copyright = "Copyright (c) 2026 Mahmood"
    static let projectURL = "https://github.com/Mahmood83367/baddel"
    static var version: String {
        Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "development build"
    }
}
