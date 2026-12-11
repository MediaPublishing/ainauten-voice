import Foundation
@testable import VoiceWisprCore
import XCTest

final class AudioFileHistoryTests: XCTestCase {
    func testHistoryReloadsAndDeletionKeepsOriginal() async throws {
        let folder = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: folder) }
        let original = folder.appendingPathComponent("recording.mp4")
        try Data("synthetic fixture".utf8).write(to: original)
        let bookmark = try original.bookmarkData(options: .minimalBookmark)
        let file = folder.appendingPathComponent("history.json")
        let store = AudioFileHistoryStore(file: file)
        let entry = AudioFileHistoryEntry(id: UUID(), name: original.lastPathComponent, text: "Example", originalBookmark: bookmark)
        let newer = AudioFileHistoryEntry(id: UUID(), name: "another.wav", text: "Second", originalBookmark: nil)
        try await store.insert(entry)
        try await store.insert(newer)
        let restarted = AudioFileHistoryStore(file: file)
        let loaded = try await restarted.entries()
        XCTAssertEqual(loaded, [newer, entry])
        XCTAssertEqual(loaded.last?.availableOriginal?.resolvingSymlinksInPath(), original.resolvingSymlinksInPath())
        let attributes = try FileManager.default.attributesOfItem(atPath: file.path)
        XCTAssertEqual(attributes[.posixPermissions] as? Int, 0o600)
        try await restarted.remove(entry.id)
        let remaining = try await restarted.entries()
        XCTAssertEqual(remaining, [newer])
        XCTAssertTrue(FileManager.default.fileExists(atPath: original.path))
        try FileManager.default.removeItem(at: original)
        XCTAssertNil(entry.availableOriginal)
    }

    func testQueueKeepsOrderRejectsUnsupportedFilesAndDeduplicates() throws {
        let folder = try temporaryDirectory()
        defer { try? FileManager.default.removeItem(at: folder) }
        let mp4 = folder.appendingPathComponent("first.mp4")
        let mp3 = folder.appendingPathComponent("second.mp3")
        let wav = folder.appendingPathComponent("already-queued.wav")
        let pdf = folder.appendingPathComponent("document.pdf")
        for testFile in [mp4, mp3, wav, pdf] { try Data([0]).write(to: testFile) }
        let urls = [wav, mp4, mp4, folder, pdf, URL(string: "https://example.test/audio.mp3")!, mp3]
        let results = AudioFileSelection.queueAdditions(urls, pending: [wav.resolvingSymlinksInPath()])
        XCTAssertEqual(results.map(\.lastPathComponent), ["first.mp4", "second.mp3"])
        let capped = AudioFileSelection.queueAdditions(urls, pending: [wav.resolvingSymlinksInPath()], limit: 2)
        XCTAssertEqual(capped.map(\.lastPathComponent), ["first.mp4"])
    }

    private func temporaryDirectory() throws -> URL {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }
}
