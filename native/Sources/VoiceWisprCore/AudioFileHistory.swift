import Foundation
import UniformTypeIdentifiers

public struct AudioFileHistoryEntry: Codable, Identifiable, Equatable, Sendable {
    public let id: UUID
    public let name: String
    public let text: String
    public let createdAt: Date
    public let originalBookmark: Data?

    public init(id: UUID, name: String, text: String, createdAt: Date = .now, originalBookmark: Data?) {
        self.id = id
        self.name = name
        self.text = text
        self.createdAt = createdAt
        self.originalBookmark = originalBookmark
    }

    public var availableOriginal: URL? {
        guard let originalBookmark else { return nil }
        var stale = false
        guard let url = try? URL(resolvingBookmarkData: originalBookmark, options: [.withoutUI, .withoutMounting],
                                 relativeTo: nil, bookmarkDataIsStale: &stale),
              url.isFileURL, (try? url.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true
        else { return nil }
        return url
    }
}

/// Stores text and local bookmarks. The input media stays at its original location.
public actor AudioFileHistoryStore {
    private let file: URL

    public init(file: URL) { self.file = file }

    public func entries() throws -> [AudioFileHistoryEntry] {
        guard FileManager.default.fileExists(atPath: file.path) else { return [] }
        return try JSONDecoder().decode([AudioFileHistoryEntry].self, from: SettingsStore.boundedData(from: file))
    }

    public func insert(_ entry: AudioFileHistoryEntry) throws {
        let stored = try entries()
        try write([entry] + stored.filter { $0.id != entry.id })
    }

    public func remove(_ id: UUID) throws {
        let results = try entries()
        let remaining = results.filter { $0.id != id }
        if remaining.count != results.count { try write(remaining) }
    }

    private func write(_ entries: [AudioFileHistoryEntry]) throws {
        let data = try JSONEncoder().encode(entries)
        guard data.count <= SettingsStore.maximumFileBytes else { throw CocoaError(.fileWriteOutOfSpace) }
        let manager = FileManager.default
        let directory = file.deletingLastPathComponent()
        try manager.createDirectory(at: directory, withIntermediateDirectories: true)
        let staging = directory.appendingPathComponent(".audio-history-" + UUID().uuidString)
        defer { try? manager.removeItem(at: staging) }
        guard manager.createFile(atPath: staging.path, contents: data, attributes: [.posixPermissions: 0o600]) else {
            throw CocoaError(.fileWriteUnknown)
        }
        if manager.fileExists(atPath: file.path) {
            _ = try manager.replaceItemAt(file, withItemAt: staging, options: .usingNewMetadataOnly)
        } else {
            try manager.moveItem(at: staging, to: file)
        }
    }
}

public enum AudioFileSelection {
    public static func queueAdditions(_ urls: [URL], pending: [URL], limit: Int = 32) -> [URL] {
        let available = max(0, limit - pending.count)
        var seen = Set(pending)
        var additions: [URL] = []
        for url in urls {
            if additions.count == available { break }
            if let file = importableURL(url), seen.insert(file).inserted { additions.append(file) }
        }
        return additions
    }

    private static func importableURL(_ url: URL) -> URL? {
        guard url.isFileURL else { return nil }
        let normalized = url.standardizedFileURL.resolvingSymlinksInPath()
        guard let values = try? normalized.resourceValues(forKeys: [.isRegularFileKey, .contentTypeKey]),
              values.isRegularFile == true,
              let type = values.contentType ?? UTType(filenameExtension: normalized.pathExtension),
              AudioFileTranscription.supportedContentTypes.contains(where: { type.conforms(to: $0) })
        else { return nil }
        return normalized
    }
}
