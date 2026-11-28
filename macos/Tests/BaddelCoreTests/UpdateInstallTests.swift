import XCTest
@testable import BaddelCore

/// Runs `shared/fixtures/update-offers.json`, which the .NET test suite runs as well.
final class UpdateInstallTests: XCTestCase {
    private struct Fixture: Decodable {
        struct Case: Decodable {
            struct Expect: Decodable {
                struct Installable: Decodable { let version, fileName, url, sha256: String; let size: Int }
                struct Manual: Decodable { let version, reason: String }
                let installable: Installable?
                let manualOnly: Manual?
            }
            let name: String, current: String, channel: UpdateChannel, kind: String, canVerifyManifests: Bool
            let expect: Expect
        }
        let cases: [Case]
    }

    func testSharedOffers() throws {
        let url = Shared.directory.appendingPathComponent("fixtures/update-offers.json")
        let data = try Data(contentsOf: url)
        let fixture = try JSONDecoder().decode(Fixture.self, from: data)
        let raw = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? [String: Any])
        let rawCases = try XCTUnwrap(raw["cases"] as? [[String: Any]])
        XCTAssertGreaterThan(fixture.cases.count, 15)
        for (c, rawCase) in zip(fixture.cases, rawCases) {
            let releases = try JSONSerialization.data(withJSONObject: rawCase["releases"]!)
            let offer = UpdateOffer.evaluate(
                releasesJSON: releases, current: c.current, channel: c.channel,
                kind: UpdatePackage.Kind(rawValue: c.kind)!, canVerifyManifests: c.canVerifyManifests)
            switch offer {
            case .installable(let package):
                let expected = try XCTUnwrap(c.expect.installable, c.name)
                XCTAssertEqual(package.version, expected.version, c.name)
                XCTAssertEqual(package.fileName, expected.fileName, c.name)
                XCTAssertEqual(package.url, expected.url, c.name)
                XCTAssertEqual(package.size, expected.size, c.name)
                XCTAssertEqual(package.sha256, expected.sha256, c.name)
            case .manualOnly(let version, let page, let reason):
                let expected = try XCTUnwrap(c.expect.manualOnly, c.name)
                XCTAssertEqual(version, expected.version, c.name)
                XCTAssertEqual(reason, expected.reason, c.name)
                XCTAssertTrue(page.hasPrefix(UpdateCheck.officialReleasePrefix), c.name)
            case .upToDate:
                XCTAssertNil(c.expect.installable, c.name)
                XCTAssertNil(c.expect.manualOnly, c.name)
            case nil:
                XCTFail("no result: \(c.name)")
            }
        }
    }

    private func package(_ data: Data, version: String = "9.9.9") -> UpdatePackage {
        let scratch = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try! data.write(to: scratch)
        defer { try? FileManager.default.removeItem(at: scratch) }
        let actual = UpdateFile.sha256(of: scratch)!
        return UpdatePackage(
            kind: .macosInstaller, version: version, fileName: "Baddel-\(version)-macos-universal.pkg",
            url: UpdateCheck.officialReleasePrefix + "download/v\(version)/Baddel-\(version)-macos-universal.pkg",
            size: actual.size, sha256: actual.hex, releasePage: UpdateCheck.officialReleasePrefix + "tag/v\(version)")
    }

    func testDownloadedFileMustMatchSizeAndHash() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("baddel-update-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let good = Data((0..<300_000).map { UInt8($0 % 251) })
        let expected = package(good)
        let file = directory.appendingPathComponent("package")
        try good.write(to: file)
        XCTAssertTrue(UpdateFile.matches(file, package: expected))
        XCTAssertEqual(UpdateFile.sha256(of: file)?.size, 300_000)

        var changed = good
        changed[150_000] ^= 1
        try changed.write(to: file)
        XCTAssertFalse(UpdateFile.matches(file, package: expected), "one changed byte")
        try good.dropLast().write(to: file)
        XCTAssertFalse(UpdateFile.matches(file, package: expected), "cut short")
        try (good + Data([0])).write(to: file)
        XCTAssertFalse(UpdateFile.matches(file, package: expected), "one byte appended")
        XCTAssertFalse(UpdateFile.matches(directory.appendingPathComponent("missing"), package: expected))
    }

    func testInterruptedUpdateIsResolvedAtStart() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("baddel-update-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: directory) }
        let intact: (URL, UpdateState) -> Bool = { url, _ in (try? Data(contentsOf: url)) == Data("package".utf8) }
        func names() -> [String] { ((try? FileManager.default.contentsOfDirectory(atPath: directory.path)) ?? []).sorted() }

        // Nothing recorded.
        XCTAssertEqual(UpdateState.resolve(in: directory, runningVersion: "0.3.0", isIntact: intact), .nothing)

        // A download that was cut off leaves only a partial file: removed, nothing to resume.
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        try Data("half".utf8).write(to: directory.appendingPathComponent("Baddel-0.4.0.pkg.partial"))
        XCTAssertEqual(UpdateState.resolve(in: directory, runningVersion: "0.3.0", isIntact: intact), .nothing)
        XCTAssertEqual(names(), [])

        // Verified but not installed (the app quit, or the installer was cancelled): offered again.
        let state = UpdateState(version: "0.4.0", fileName: "Baddel-0.4.0.pkg", stage: .installing, from: "0.3.0")
        try state.save(to: directory)
        try Data("package".utf8).write(to: directory.appendingPathComponent("Baddel-0.4.0.pkg"))
        XCTAssertEqual(UpdateState.resolve(in: directory, runningVersion: "0.3.0", isIntact: intact), .resumable(state))
        XCTAssertEqual(names(), ["Baddel-0.4.0.pkg", "state.json"])

        // The package was damaged while waiting: discarded, never offered.
        try Data("tampered".utf8).write(to: directory.appendingPathComponent("Baddel-0.4.0.pkg"))
        XCTAssertEqual(UpdateState.resolve(in: directory, runningVersion: "0.3.0", isIntact: intact), .discarded)
        XCTAssertEqual(names(), [])

        // The new version is running: finished, and the folder is emptied.
        try state.save(to: directory)
        try Data("package".utf8).write(to: directory.appendingPathComponent("Baddel-0.4.0.pkg"))
        XCTAssertEqual(UpdateState.resolve(in: directory, runningVersion: "0.4.0", isIntact: intact), .completed(version: "0.4.0"))
        XCTAssertEqual(names(), [])

        // A record that names a file outside the folder, or is not a version, is thrown away.
        for bad in [UpdateState(version: "0.4.0", fileName: "../evil", stage: .verified, from: "0.3.0"),
                    UpdateState(version: "latest", fileName: "x.pkg", stage: .verified, from: "0.3.0")] {
            try bad.save(to: directory)
            XCTAssertEqual(UpdateState.resolve(in: directory, runningVersion: "0.3.0", isIntact: { _, _ in true }), .discarded)
        }
        try Data("not json".utf8).write(to: directory.appendingPathComponent(UpdateState.fileName))
        XCTAssertEqual(UpdateState.resolve(in: directory, runningVersion: "0.3.0", isIntact: { _, _ in true }), .discarded)
    }
}
