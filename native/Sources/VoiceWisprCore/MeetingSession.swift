import AppKit
import Combine
import UniformTypeIdentifiers
import AVFoundation

protocol MeetingAppCapturing: Sendable {
    var hasSignal: Bool { get }
    func start(source: MeetingAudioSource, onError: @escaping @Sendable () -> Void) async throws
    func stop() async -> [Float]
}
extension MeetingAppAudio: MeetingAppCapturing {}

/// Owns the only live meeting. No implicit start, history, paste or remote formatting.
/// Keep the recognizer reserved through teardown, even if the user cancels a decode.
@MainActor
public final class MeetingSession: ObservableObject {
    public enum Phase { case idle, starting, recording, processing, cancelling }
    @Published public private(set) var phase: Phase = .idle { didSet { phaseChanged?() } }
    @Published public private(set) var notes: MeetingNotes?
    @Published public private(set) var message: String?
    @Published public private(set) var warnings = [String]()
    @Published public private(set) var progress = 0.0
    @Published public private(set) var level: Float = 0
    @Published public private(set) var title = ""
    @Published public private(set) var exported = false
    public private(set) var started = Date()
    public private(set) var appName: String?
    public var phaseChanged: (() -> Void)?
    public var busy: Bool { phase != .idle }
    public var recording: Bool { phase == .recording }
    public var unsaved: Bool { notes != nil && !exported }
    public var appSignal: Bool { appAudio.hasSignal }
    public var status: String {
        switch phase {
        case .idle: L10n.text("navigation.meetings")
        case .starting: L10n.text("meeting.starting")
        case .recording: L10n.text("meeting.recording")
        case .processing: L10n.text("meeting.processing")
        case .cancelling: L10n.text("meeting.cancelling")
        }
    }

    private let microphone: AudioCapture
    private let appAudio: any MeetingAppCapturing
    private let microphoneAllowed: @Sendable () -> Bool

    public convenience init() {
        self.init(microphone: .meeting(), appAudio: MeetingAppAudio(),
                  microphoneAllowed: { AVCaptureDevice.authorizationStatus(for: .audio) == .authorized })
    }

    init(microphone: AudioCapture, appAudio: any MeetingAppCapturing, microphoneAllowed: @escaping @Sendable () -> Bool) {
        self.microphone = microphone
        self.appAudio = appAudio
        self.microphoneAllowed = microphoneAllowed
    }

    private var task: Task<Void, Never>?
    private var deadline: Task<Void, Never>?
    private var finish: CheckedContinuation<[Float], Never>?
    private var runID: UUID?
    private var original: URL?

    public func begin(file: URL?, source: MeetingAudioSource?, consent: Bool,
               speech: any SpeechTranscribing & SpeechSessionReconciling, languages: [String]) {
        guard !busy, notes == nil, file == nil || source == nil else { return }
        guard file != nil || (consent && microphoneAllowed()) else { return }
        let id = UUID()
        runID = id
        original = file
        title = file?.deletingPathExtension().lastPathComponent ?? "Meeting " + Date.now.formatted(date: .abbreviated, time: .shortened)
        appName = source?.name
        progress = 0
        exported = false
        message = nil
        warnings = []
        phase = file == nil ? .starting : .processing
        task = Task {
            defer {
                runID = nil
                appName = nil
                if notes == nil { original = nil; title = "" }
                deadline?.cancel()
                deadline = nil
                level = 0
                task = nil
                phase = .idle
            }
            do {
                try Task.checkCancellation()
                let segments: [MeetingSegment]
                if let file {
                    guard file.isFileURL, (file.host ?? "").isEmpty || file.host == "localhost" else {
                        throw AudioFileTranscription.Failure.unreadable
                    }
                    let attributes = try? file.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .volumeIsLocalKey])
                    guard attributes?.isRegularFile == true, attributes?.isSymbolicLink == false,
                          attributes?.volumeIsLocal == true else { throw AudioFileTranscription.Failure.unreadable }
                    segments = try await MeetingTranscription.transcribe(file: file, using: speech, languages: languages) {
                        [weak self] value in await self?.report(value)
                    }
                } else {
                    let tracks = try await capture(source: source, id: id)
                    try Task.checkCancellation()
                    segments = try await recognize(tracks, speech: speech, languages: languages)
                }
                try Task.checkCancellation()
                if segments.contains(where: \.isGap) { warnings.append("meeting.gaps") }
                notes = MeetingNotes(segments: segments)
            } catch {
                guard !Task.isCancelled else { return }
                switch error {
                case AudioFileTranscription.Failure.tooLong: message = "meeting.tooLong"
                case AudioFileTranscription.Failure.noSpeech: message = "meeting.noSpeech"
                case AudioFileTranscription.Failure.unreadable: message = "meeting.unreadable"
                default: message = "meeting.failed"
                }
            }
        }
    }

    private typealias Track = (source: MeetingSource, samples: [Float])
    private func capture(source: MeetingAudioSource?, id: UUID) async throws -> [Track] {
        guard microphoneAllowed() else { warnings.append("meeting.micFailed"); throw CancellationError() }
        if let source {
            do {
                try await appAudio.start(source: source) { [weak self] in
                    Task { @MainActor in self?.interrupted(id, key: "meeting.appInterrupted") }
                }
            } catch {
                _ = await appAudio.stop()
                if !Task.isCancelled { warnings.append("meeting.appFailed") }
                throw error
            }
        }
        do {
            try Task.checkCancellation()
            guard microphoneAllowed() else { throw CancellationError() }
            try microphone.start(onSamples: { _ in }, onLevel: { [weak self] value in
                Task { @MainActor in
                    guard let self, self.runID == id, self.recording else { return }
                    self.level = value
                }
            }, onError: { [weak self] _ in
                Task { @MainActor in self?.interrupted(id, key: "meeting.micInterrupted") }
            }, onCompletion: { [weak self] in
                Task { @MainActor in self?.interrupted(id, key: "meeting.ended") }
            })
        } catch {
            _ = await appAudio.stop()
            if !Task.isCancelled { warnings.append("meeting.micFailed") }
            throw error
        }
        let mic = await withCheckedContinuation { continuation in
            finish = continuation
            started = Date()
            deadline = Task { [weak self] in
                do { try await Task.sleep(for: .seconds(MeetingTranscription.maximumDuration)) }
                catch { return }
                self?.interrupted(id, key: "meeting.ended")
            }
            phase = .recording
        }
        let app = await appAudio.stop()
        return source == nil ? [(.microphone, mic)] : [(.microphone, mic), (.app, app)]
    }

    private func interrupted(_ id: UUID, key: String) {
        guard runID == id, recording || phase == .starting else { return }
        warnings.append(key)
        stopCapture()
    }

    public func microphoneAccessLost() {
        if let runID { interrupted(runID, key: "meeting.micInterrupted") }
    }

    public func stopCapture() {
        if phase == .starting { cancel(); return }
        guard recording, let finish else { return }
        self.finish = nil
        deadline?.cancel()
        let samples = microphone.stop()
        phase = .processing
        finish.resume(returning: samples)
    }

    public func cancel() {
        guard busy else { return }
        task?.cancel()
        if recording { stopCapture() }
        phase = .cancelling
    }

    public func waitForShutdown() async { await task?.value }

    private func report(_ value: Double) { progress = value }

    private func recognize(_ tracks: [Track], speech: any SpeechTranscribing & SpeechSessionReconciling,
                           languages: [String]) async throws -> [MeetingSegment] {
        var segments = [MeetingSegment]()
        var failed = false
        for (index, track) in tracks.enumerated() {
            try Task.checkCancellation()
            do {
                let part = try await MeetingTranscription.transcribe(samples: track.samples, source: track.source,
                    using: speech, languages: languages) { [weak self] value in
                        await self?.report((Double(index) + value) / Double(tracks.count))
                    }
                segments.append(contentsOf: part)
            } catch {
                try Task.checkCancellation()
                if tracks.count == 1 { throw error }
                switch error {
                case AudioFileTranscription.Failure.noSpeech: break
                default: failed = true
                }
                warnings.append(track.source == .app ? "meeting.noApp" : "meeting.noMic")
            }
        }
        guard !segments.isEmpty else {
            if failed { throw AudioFileTranscription.Failure.unreadable }
            throw AudioFileTranscription.Failure.noSpeech
        }
        return segments
    }

    public func clear() {
        guard !busy else { return }
        notes = nil
        original = nil
        title = ""
        appName = nil
        warnings = []
        message = nil
        exported = false
    }

    public var markdown: String? {
        guard let notes else { return nil }
        let warning = warnings.map { "> " + L10n.text($0) + "\n\n" }.joined()
        return warning + notes.markdown(title: title, german: L10n.language == .de)
    }

    public func copy() {
        guard let markdown else { return }
        let board = NSPasteboard.general
        board.clearContents()
        message = board.setString(markdown, forType: .string) ? "audioFile.copied" : "audioFile.copyFailed"
    }

    public func save() {
        guard let markdown else { return }
        let panel = NSSavePanel()
        panel.allowedContentTypes = [UTType(filenameExtension: "md") ?? .plainText]
        panel.nameFieldStringValue = "Meeting.md"
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            guard url.pathExtension.lowercased() == "md",
                  url.resolvingSymlinksInPath() != original?.resolvingSymlinksInPath() else {
                message = "meeting.useMarkdown"
                return
            }
            try MeetingExport.write(markdown, to: url)
            exported = true
            message = "audioFile.saved"
        } catch { message = "audioFile.saveFailed" }
    }
}
