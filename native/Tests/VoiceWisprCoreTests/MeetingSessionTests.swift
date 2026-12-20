import XCTest
@testable import VoiceWisprCore

private final class SessionMicrophone: AudioCaptureDriving, @unchecked Sendable {
    private let lock = NSLock()
    private var started = 0
    private var stopped = 0
    var starts: Int { lock.withLock { started } }
    var stops: Int { lock.withLock { stopped } }

    func start(buffer: AudioCaptureBuffer, onSamples: @escaping AudioCapture.SamplesHandler,
               onLevel: @escaping AudioCapture.LevelHandler, onError: @escaping AudioCapture.ErrorHandler,
               onCompletion: (@Sendable () -> Void)?) throws {
        let audio = buffer.append([Float](repeating: 0.1, count: 16_000))
        onSamples(audio.samples)
        lock.withLock { started += 1 }
    }

    func stop() { lock.withLock { stopped += 1 } }
}

private actor SessionAppAudio: MeetingAppCapturing {
    enum Mode { case audible, silent, denied, pending }
    let mode: Mode
    nonisolated let hasSignal: Bool
    private(set) var starts = 0
    private(set) var stops = 0

    init(_ mode: Mode) {
        self.mode = mode
        hasSignal = mode == .audible
    }

    func start(source: MeetingAudioSource, onError: @escaping @Sendable () -> Void) async throws {
        starts += 1
        switch mode {
        case .denied: throw CocoaError(.fileReadNoPermission)
        case .pending: try await Task.sleep(for: .seconds(5))
        case .audible, .silent: break
        }
    }

    func stop() async -> [Float] {
        stops += 1
        return [Float](repeating: hasSignal ? 0.2 : 0, count: 16_000)
    }
}

private actor SessionSpeech: SpeechTranscribing, SpeechSessionReconciling {
    private let delayed: Bool
    private(set) var calls = 0
    init(delayed: Bool = false) { self.delayed = delayed }
    func prepare() {}
    func transcribe(samples: [Float], sessionID: UUID, index: Int, offset: Double) throws -> TranscriptSegment {
        throw SpeechDecoderError.failed
    }

    func reconcile(samples: [Float], sessionID: UUID) async throws -> TranscriptSegment {
        calls += 1
        // Simulate a decoder that returns its current result even on cancellation.
        if delayed { try? await Task.sleep(for: .seconds(5)) }
        let text = samples.first == 0.2 ? "Basel." : "Zürich."
        return TranscriptSegment(sessionID: sessionID, index: 0, text: text,
                                 words: [.init(text: text, start: 0.1, end: 0.4)])
    }
}

@MainActor private struct SessionFixture {
    private enum WaitFailure: Error { case timedOut(MeetingSession.Phase) }
    let driver = SessionMicrophone()
    let app: SessionAppAudio
    let speech: SessionSpeech
    let session: MeetingSession
    let source: MeetingAudioSource

    init(mode: SessionAppAudio.Mode = .audible, allowed: Bool = true, delayed: Bool = false) throws {
        source = try XCTUnwrap(MeetingAudioSource(objectID: 12, pid: 999_999, bundleID: "org.example.Conference",
                                                 displayName: "Conference", launched: nil, outputActive: true))
        app = SessionAppAudio(mode)
        speech = SessionSpeech(delayed: delayed)
        let mic = AudioCapture(driver: driver, microphoneAuthorized: { true })
        session = MeetingSession(microphone: mic, appAudio: app, microphoneAllowed: { allowed })
    }

    func begin(consent: Bool = true) {
        session.begin(file: nil, source: source, consent: consent, speech: speech, languages: ["de"])
    }

    func waitFor(_ reached: () async -> Bool) async throws {
        let deadline = ContinuousClock.now + .seconds(2)
        while !(await reached()) {
            guard ContinuousClock.now < deadline else {
                let phase = session.phase
                session.cancel()
                throw WaitFailure.timedOut(phase)
            }
            try await Task.sleep(for: .milliseconds(5))
        }
    }
}

final class MeetingSessionTests: XCTestCase {
    @MainActor func testLiveCaptureRequiresBothConsentAndMicrophonePermissionBeforeAppTap() async throws {
        for (consent, allowed) in [(false, true), (true, false)] {
            let f = try SessionFixture(allowed: allowed)
            f.begin(consent: consent)
            XCTAssertFalse(f.session.busy)
            f.session.cancel()
            await f.session.waitForShutdown()
            let starts = await f.app.starts
            XCTAssertEqual(starts, 0)
            XCTAssertEqual(f.driver.starts, 0)
            XCTAssertNil(f.session.notes)
        }
    }

    @MainActor func testDeniedAppAudioDoesNotFallBackToRecording() async throws {
        let f = try SessionFixture(mode: .denied)
        f.begin()
        try await f.waitFor { !f.session.busy }
        XCTAssertTrue(f.session.warnings.contains("meeting.appFailed"))
        XCTAssertEqual(f.driver.starts, 0)
        XCTAssertNil(f.session.notes)
        XCTAssertNil(f.session.appName)
        XCTAssertTrue(f.session.title.isEmpty)
    }

    @MainActor func testPendingStartStopsOnDiscardOrLostAccessWithoutStartingMicrophone() async throws {
        for lostAccess in [false, true] {
            let f = try SessionFixture(mode: .pending)
            f.begin()
            try await f.waitFor { await f.app.starts == 1 }
            XCTAssertEqual(f.session.phase, .starting)
            if lostAccess { f.session.microphoneAccessLost() } else { f.session.cancel() }
            try await f.waitFor { !f.session.busy }
            let stops = await f.app.stops
            XCTAssertEqual(stops, 1)
            XCTAssertEqual(f.driver.starts, 0)
            XCTAssertNil(f.session.markdown)
            XCTAssertTrue(f.session.title.isEmpty)
            XCTAssertNil(f.session.appName)
        }
    }

    @MainActor func testLosingPermissionStopsBothTracksOnceAndRetainsLabeledPartialNotes() async throws {
        let f = try SessionFixture()
        f.begin()
        try await f.waitFor { f.session.recording && f.driver.starts == 1 }
        f.session.microphoneAccessLost()
        f.session.microphoneAccessLost()
        try await f.waitFor { !f.session.busy && f.driver.stops == 1 }
        let stops = await f.app.stops
        XCTAssertEqual(stops, 1)
        let notes = try XCTUnwrap(f.session.notes)
        XCTAssertEqual(notes.segments.map(\.source), [.microphone, .app])
        XCTAssertEqual(notes.segments.map(\.text), ["Zürich.", "Basel."])
        XCTAssertEqual(f.session.warnings, ["meeting.micInterrupted"])
        let markdown = try XCTUnwrap(f.session.markdown)
        XCTAssertTrue(markdown.hasPrefix("> " + L10n.text("meeting.micInterrupted")))
    }

    @MainActor func testSilentAppWarnsAndUnsavedNotesBlockReplacementUntilDiscard() async throws {
        let f = try SessionFixture(mode: .silent)
        f.begin()
        XCTAssertTrue(f.session.busy)
        try await f.waitFor { f.session.recording && f.driver.starts == 1 }
        f.session.stopCapture()
        await f.session.waitForShutdown()
        XCTAssertFalse(f.session.busy)
        XCTAssertTrue(f.session.unsaved)
        let original = try XCTUnwrap(f.session.markdown)
        XCTAssertTrue(original.hasPrefix("> " + L10n.text("meeting.noApp")))
        XCTAssertTrue(original.contains("Zürich."))
        f.begin()
        XCTAssertFalse(f.session.busy)
        XCTAssertEqual(f.session.markdown, original)
        f.session.clear()
        XCTAssertFalse(f.session.unsaved)
        XCTAssertNil(f.session.markdown)
        XCTAssertTrue(f.session.warnings.isEmpty)
        XCTAssertTrue(f.session.title.isEmpty)
    }

    @MainActor func testDiscardDuringCaptureOrRecognitionCannotPublishLateResults() async throws {
        for decoding in [false, true] {
            let f = try SessionFixture(delayed: decoding)
            f.begin()
            try await f.waitFor { f.session.recording && f.driver.starts == 1 }
            if decoding {
                f.session.stopCapture()
                try await f.waitFor { await f.speech.calls == 1 }
                XCTAssertEqual(f.session.phase, .processing)
            }
            f.session.cancel()
            XCTAssertTrue(f.session.busy)
            await f.session.waitForShutdown()
            XCTAssertFalse(f.session.busy)
            XCTAssertFalse(f.session.unsaved)
            XCTAssertNil(f.session.notes)
            XCTAssertNil(f.session.appName)
            XCTAssertTrue(f.session.title.isEmpty)
            let calls = await f.speech.calls
            XCTAssertEqual(calls, decoding ? 1 : 0)
        }
    }
}
