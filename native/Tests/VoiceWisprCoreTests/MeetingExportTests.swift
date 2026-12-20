import XCTest
@testable import VoiceWisprCore

final class MeetingExportTests: XCTestCase {
    func testMarkdownPrivateAndAtomicAcrossReplacements() throws {
        let fm = FileManager.default
        let folder = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try fm.createDirectory(at: folder, withIntermediateDirectories: false)
        defer { try? fm.removeItem(at: folder) }
        let target = folder.appendingPathComponent("Gespräch.md")
        for text in ["Erste Fassung", "Zürich und Köln"] {
            try MeetingExport.write(text, to: target)
            let contents = try String(contentsOf: target, encoding: .utf8)
            let attributes = try fm.attributesOfItem(atPath: target.path)
            XCTAssertEqual(contents, text)
            XCTAssertEqual(attributes[.posixPermissions] as? Int, 0o600)
        }
        let files = try fm.contentsOfDirectory(atPath: folder.path)
        XCTAssertEqual(files.count, 1)
        let original = folder.appendingPathComponent("Gespräch.wav")
        XCTAssertThrowsError(try MeetingExport.write("ignored", to: original))
        XCTAssertFalse(fm.fileExists(atPath: original.path))
    }

    func testDoesNotWriteThroughLink() throws {
        let fm = FileManager.default
        let folder = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try fm.createDirectory(at: folder, withIntermediateDirectories: false)
        defer { try? fm.removeItem(at: folder) }
        let original = folder.appendingPathComponent("Original.md")
        try Data("keep".utf8).write(to: original)
        let link = folder.appendingPathComponent("Link.md")
        try fm.createSymbolicLink(at: link, withDestinationURL: original)
        try MeetingExport.write("new", to: link)
        let oldText = try String(contentsOf: original, encoding: .utf8)
        XCTAssertEqual(oldText, "keep")
    }
}
