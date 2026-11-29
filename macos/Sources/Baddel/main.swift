import AppKit
import BaddelCore
import Carbon.HIToolbox

import BaddelMacKit

// `Baddel --fix-text …` and `Baddel --fix-draft FILE` correct text for a shell
// line editor or for Claude Code's external editor, then exit. See
// `TextFixCommand` and `docs/TERMINAL.md`.
if TextFixCommand.handles(CommandLine.arguments) {
    exit(TextFixCommand.run(CommandLine.arguments))
}

// `Baddel --terminal-key zsh|bash|pwsh|claude|status` says how the shortcut set
// in Settings reaches a terminal: what a shell binds, what Claude Code calls
// the key, or why it cannot be delivered. The shell integration asks this once
// when it loads. See `TerminalSharing`.
if let index = CommandLine.arguments.firstIndex(of: "--terminal-key") {
    exit(TerminalKeyCommand.run(CommandLine.arguments.dropFirst(index + 1).first ?? "status"))
}

// `Baddel --self-check` verifies the pieces that need no user interaction and
// exits: layout data loads and the system accepts the configured shortcut.
if CommandLine.arguments.contains("--self-check") {
    let layouts = (try? BaddelResources.loadLayouts())?.layouts.keys.sorted() ?? []
    let registered = HotKeyCenter().register(Settings.shared.shortcut)
    print("layouts=\(layouts.joined(separator: ","))")
    print("shortcut=\(Settings.shared.shortcut.displayString) registered=\(registered)")
    print("accessibilityTrusted=\(AccessibilityPermission.isGranted)")
    print("version=\(AppInfo.version) \(AppInfo.copyright)")
    exit(layouts.count >= 3 && registered ? 0 : 1)
}

// `Baddel --check-updates [stable|preview]` performs the same check as the
// menu item and prints the result.
if let index = CommandLine.arguments.firstIndex(of: "--check-updates") {
    let channel = CommandLine.arguments.dropFirst(index + 1).first.flatMap(UpdateChannel.init(rawValue:)) ?? .stable
    var finished = false
    UpdateChecker.check(current: AppInfo.version == "development build" ? "0.0.0" : AppInfo.version, channel: channel) { outcome in
        switch outcome {
        case .failed:
            print("updateCheck=failed")
        case .result(let result):
            print("channel=\(result.channel.rawValue) current=\(result.current) latest=\(result.latest ?? "none") "
                + "updateAvailable=\(result.updateAvailable) page=\(result.releasePage ?? "-")")
        }
        print("automaticInstallationPossible=\(UpdateManifest.automaticInstallationPossible)")
        finished = true
    }
    let deadline = Date().addingTimeInterval(20)
    while !finished, Date() < deadline { RunLoop.main.run(until: Date().addingTimeInterval(0.05)) }
    exit(finished ? 0 : 1)
}

// Update commands, for checks and for looking at what the app would do. None
// of them installs anything, and only --update-handoff opens the Installer.
//   Baddel --update-offer [stable|preview] [--as-version V]
//       what "Check for Updates" would offer a Baddel of version V
//   Baddel --update-fetch [stable|preview] [--as-version V]
//       downloads that offer into the updates folder and runs every check on it
//   Baddel --update-verify FILE VERSION
//       runs the package checks on a file already on disk
//   Baddel --update-pending
//       what a start would make of the updates folder
//   Baddel --update-responsiveness
//       runs the start-up recovery and the hand-off (without opening the
//       Installer) the way the app does, and reports the longest time the main
//       thread was kept from running while they worked
//   Baddel --update-handoff [--as-version V]
//       for a practical check: takes the package --update-fetch left ready,
//       checks it again and opens it in the macOS Installer exactly as Install
//       Now does, starts the watcher that reopens Baddel from Applications when
//       the Installer quits, and exits. Nothing is installed unless a person
//       goes through the Installer and enters an administrator password.
if CommandLine.arguments.contains("--update-handoff") {
    let rest = CommandLine.arguments
    func value(after flag: String) -> String? { rest.firstIndex(of: flag).flatMap { rest.indices.contains($0 + 1) ? rest[$0 + 1] : nil } }
    let version = value(after: "--as-version") ?? "0.0.1"
    guard case .resumable(let state) = MacUpdater.resolvePending(runningVersion: version, channel: .stable),
          let package = state.package(kind: .macosInstaller) else {
        print("handOff=nothingReady")
        exit(1)
    }
    var finished = false
    var opened = false
    MacUpdater.handOffInBackground(
        MacUpdater.directory.appendingPathComponent(state.fileName), package: package, runningVersion: version, channel: .stable
    ) { result in
        switch result {
        case .success:
            MacUpdater.reopenAfterInstaller()
            opened = true
            print("handOff=opened version=\(package.version) file=\(package.fileName)")
        case .failure(let failure):
            print("handOff=refused:\(failure.rawValue)")
        }
        finished = true
    }
    let deadline = Date().addingTimeInterval(120)
    while !finished, Date() < deadline { RunLoop.main.run(until: Date().addingTimeInterval(0.05)) }
    exit(opened ? 0 : 1)
}

if CommandLine.arguments.contains("--update-responsiveness") {
    let rest = CommandLine.arguments
    func value(after flag: String) -> String? { rest.firstIndex(of: flag).flatMap { rest.indices.contains($0 + 1) ? rest[$0 + 1] : nil } }
    let version = value(after: "--as-version") ?? "0.0.1"
    var longest = 0.0
    var last = Date()
    let beat = Timer(timeInterval: 0.005, repeats: true) { _ in
        longest = max(longest, Date().timeIntervalSince(last))
        last = Date()
    }
    RunLoop.main.add(beat, forMode: .common)
    var finished = false
    let started = Date()
    MacUpdater.resolvePendingInBackground(runningVersion: version, channel: .stable) { resolution in
        let recovery = Date().timeIntervalSince(started)
        guard case .resumable(let state) = resolution, let package = state.package(kind: .macosInstaller) else {
            print("recovery=\(resolution) nothingToHandOff")
            finished = true
            return
        }
        let handOffStarted = Date()
        let file = MacUpdater.directory.appendingPathComponent(state.fileName)
        MacUpdater.handOffInBackground(file, package: package, runningVersion: version, channel: .stable, open: { _ in true }) { result in
            let outcome: String
            switch result {
            case .success: outcome = "ready"
            case .failure(let failure): outcome = "refused:\(failure.rawValue)"
            }
            print(String(
                format: "recovery=resumable recoverySeconds=%.2f handOff=%@ handOffSeconds=%.2f longestMainThreadStallMs=%.0f",
                recovery, outcome, Date().timeIntervalSince(handOffStarted), longest * 1000))
            finished = true
        }
    }
    let deadline = Date().addingTimeInterval(120)
    while !finished, Date() < deadline { RunLoop.main.run(until: Date().addingTimeInterval(0.002)) }
    exit(finished ? 0 : 1)
}

if let index = CommandLine.arguments.firstIndex(where: { ["--update-offer", "--update-fetch", "--update-verify", "--update-pending"].contains($0) }) {
    let arguments = CommandLine.arguments
    let command = arguments[index]
    let rest = Array(arguments.dropFirst(index + 1))
    func value(after flag: String) -> String? { rest.firstIndex(of: flag).flatMap { rest.indices.contains($0 + 1) ? rest[$0 + 1] : nil } }
    let version = value(after: "--as-version") ?? (AppInfo.version == "development build" ? "0.0.0" : AppInfo.version)
    let channel = rest.first.flatMap(UpdateChannel.init(rawValue:)) ?? .stable
    func describe(_ offer: UpdateOffer?) {
        switch offer {
        case nil: print("offer=failed")
        case .upToDate(let latest): print("offer=upToDate current=\(version) latest=\(latest ?? "none")")
        case .manualOnly(let latest, let page, let reason): print("offer=manualOnly current=\(version) latest=\(latest) reason=\(reason) page=\(page)")
        case .installable(let p): print("offer=installable current=\(version) latest=\(p.version) file=\(p.fileName) size=\(p.size) sha256=\(p.sha256) url=\(p.url)")
        }
    }
    switch command {
    case "--update-verify":
        guard rest.count >= 2 else { print("usage: --update-verify FILE VERSION"); exit(2) }
        switch MacUpdater.verify(URL(fileURLWithPath: rest[0]), version: rest[1]) {
        case .success: print("verify=accepted"); exit(0)
        case .failure(let failure): print("verify=refused reason=\(failure.rawValue)"); exit(1)
        }
    case "--update-pending":
        // `--channel stable|preview` stands for the channel selected in Settings.
        let selected = value(after: "--channel").flatMap(UpdateChannel.init(rawValue:)) ?? .stable
        print("pending=\(MacUpdater.resolvePending(runningVersion: version, channel: selected))")
        exit(0)
    default:
        var finished = false
        var status: Int32 = 1
        UpdateChecker.offer(current: version, channel: channel) { offer in
            describe(offer)
            guard command == "--update-fetch", case .installable(let package) = offer else {
                status = offer == nil ? 1 : 0
                finished = true
                return
            }
            var last = -1
            let download = MacUpdater.Download(package, progress: { fraction in
                let step = Int(fraction * 4)
                if step != last { last = step; print("download=\(step * 25)%") }
            }, completion: { result in
                switch result {
                case .failure(let failure): print("download=failed reason=\(failure.rawValue)")
                case .success(let file):
                    print("download=complete file=\(file.lastPathComponent)")
                    switch MacUpdater.verify(file, version: package.version, package: package) {
                    case .success:
                        try? UpdateState(package: package, stage: .verified, from: version, channel: channel)
                            .save(to: MacUpdater.directory)
                        print("verify=accepted readyToInstall=\(package.version)")
                        status = 0
                    case .failure(let failure):
                        try? FileManager.default.removeItem(at: file)
                        print("verify=refused reason=\(failure.rawValue)")
                    }
                }
                finished = true
            })
            download.start()
            objc_setAssociatedObject(NSApplication.shared, "baddel-download", download, .OBJC_ASSOCIATION_RETAIN)
        }
        let deadline = Date().addingTimeInterval(180)
        while !finished, Date() < deadline { RunLoop.main.run(until: Date().addingTimeInterval(0.05)) }
        exit(finished ? status : 1)
    }
}

// `Baddel --login-item status|enable|disable` reports or changes "Open at
// login" exactly as the Settings checkbox does, and prints what macOS reports.
// Enabling is refused unless this is the copy in /Applications.
if let index = CommandLine.arguments.firstIndex(of: "--login-item") {
    let action = CommandLine.arguments.dropFirst(index + 1).first ?? "status"
    print("installedCopy=\(LoginItem.isInstalledCopy) path=\(Bundle.main.bundleURL.path == LoginItem.canonicalPath ? "canonical" : "other")")
    switch action {
    case "enable", "disable":
        switch LoginItem.set(action == "enable") {
        case .success(let state): print("\(action)=ok state=\(state.rawValue)")
        case .failure(let failure): print("\(action)=refused reason=\(failure) state=\(LoginItem.state.rawValue)")
        }
    default:
        print("state=\(LoginItem.state.rawValue)")
    }
    exit(0)
}

// `Baddel --reset-accessibility-entry` does what the "Remove Old Entry…" button
// does after its confirmation: it removes Baddel's own entry from the
// Accessibility list. It only ever removes a permission. Used by the checks.
if CommandLine.arguments.contains("--reset-accessibility-entry") {
    let removed = AccessibilityEntry.reset()
    print("accessibilityEntryReset=\(removed)")
    exit(removed ? 0 : 1)
}

// `Baddel --hotkey-coexistence-check` registers two hot keys the way the app
// does (correction = id 1, clipboard = id 2) on two throwaway combinations,
// presses each once, and checks that each press reaches only its own handler.
// It does not use, or interfere with, the real shortcuts.
if CommandLine.arguments.contains("--hotkey-coexistence-check") {
    let first = HotKeyCenter(id: 1), second = HotKeyCenter(id: 2)
    let modifiers = UInt32(controlKey | optionKey | cmdKey | shiftKey)
    let keyA = UInt32(kVK_ANSI_9), keyB = UInt32(kVK_ANSI_0)
    var hits: [Int] = []
    first.onPress = { _ in hits.append(1) }
    second.onPress = { _ in hits.append(2) }
    let registered = first.register(Shortcut(keyCode: keyA, carbonModifiers: modifiers))
        && second.register(Shortcut(keyCode: keyB, carbonModifiers: modifiers))
    print("bothRegistered=\(registered)")
    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)
    func press(_ key: UInt32) {
        // Posted from a background thread, with a pause between down and up, the
        // way a separate process would press the key.
        DispatchQueue.global().async {
            let source = CGEventSource(stateID: .hidSystemState)
            for down in [true, false] {
                let event = CGEvent(keyboardEventSource: source, virtualKey: CGKeyCode(key), keyDown: down)
                event?.flags = [.maskControl, .maskAlternate, .maskCommand, .maskShift]
                event?.post(tap: .cghidEventTap)
                Thread.sleep(forTimeInterval: 0.04)
            }
        }
    }
    DispatchQueue.main.asyncAfter(deadline: .now() + 0.4) { press(keyB) }
    DispatchQueue.main.asyncAfter(deadline: .now() + 0.9) { press(keyA) }
    DispatchQueue.main.asyncAfter(deadline: .now() + 1.4) { press(keyB) }
    DispatchQueue.main.asyncAfter(deadline: .now() + 2.2) {
        print("handlerOrder=\(hits.map(String.init).joined(separator: ","))")
        let ok = registered && hits == [2, 1, 2]
        print(ok ? "result=PASS each press reached only its own handler" : "result=FAIL")
        exit(ok ? 0 : 1)
    }
    app.run()
}

let application = NSApplication.shared
let delegate = AppDelegate()
application.delegate = delegate
// Menu bar utility: no Dock icon, never steals focus on launch.
application.setActivationPolicy(.accessory)
application.run()
