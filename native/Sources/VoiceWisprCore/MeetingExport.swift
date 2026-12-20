import Foundation
import Darwin

/// Create a private file first. A failed write must not truncate the user's previous export.
enum MeetingExport {
    static func write(_ markdown: String, to url: URL) throws {
        guard url.isFileURL, url.pathExtension.lowercased() == "md" else { throw CocoaError(.fileWriteInvalidFileName) }
        let directory = url.deletingLastPathComponent()
        let temp = directory.appendingPathComponent(".voice-\(UUID().uuidString).tmp")
        let descriptor = open(temp.path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard descriptor >= 0 else { throw CocoaError(.fileWriteNoPermission) }
        let output = FileHandle(fileDescriptor: descriptor, closeOnDealloc: true)
        do {
            try output.write(contentsOf: Data(markdown.utf8))
            try output.close()
            guard rename(temp.path, url.path) == 0 else { throw CocoaError(.fileWriteUnknown) }
        } catch {
            try? output.close()
            try? FileManager.default.removeItem(at: temp)
            throw error
        }
    }
}
