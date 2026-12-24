import AVFoundation
import XCTest
@testable import VoiceWisprCore

private actor MeetingSpeechFixture: SpeechTranscribing, SpeechSessionReconciling, SpeechLanguageConfiguring {
    /// nil simulates a window that the recognizer rejects.
    let responses: [[TranscriptWord]?]
    var lengths: [Int] = []
    var progress: [Double] = []
    var languages: [String] = []
    var configuredID: UUID?
    var prepared = false

    init(_ responses: [[TranscriptWord]?]) { self.responses = responses }
    func configureLanguages(_ languages: [String], sessionID: UUID) {
        self.languages = languages
        configuredID = sessionID
    }
    func prepare() { prepared = true }
    func report(_ value: Double) { progress.append(value) }
    func transcribe(samples: [Float], sessionID: UUID, index: Int, offset: Double) throws -> TranscriptSegment {
        throw SpeechDecoderError.failed
    }
    func reconcile(samples: [Float], sessionID: UUID) throws -> TranscriptSegment {
        guard prepared, sessionID == configuredID, lengths.count < responses.count else { throw SpeechDecoderError.failed }
        let response = responses[lengths.count]
        lengths.append(samples.count)
        guard let words = response else { throw SpeechLanguageError.mismatch }
        return TranscriptSegment(sessionID: sessionID, index: 0,
                                 text: words.map(\.text).joined(separator: " "), words: words)
    }
}

final class MeetingTranscriptionTests: XCTestCase {
    func testResampledImportRetainsSourceAndSentenceTiming() async throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString + ".wav")
        defer { try? FileManager.default.removeItem(at: url) }
        do {
            let format = try XCTUnwrap(AVAudioFormat(standardFormatWithSampleRate: 48_000, channels: 1))
            let buffer = try XCTUnwrap(AVAudioPCMBuffer(pcmFormat: format, frameCapacity: 192_000))
            buffer.frameLength = buffer.frameCapacity
            let pcm = try XCTUnwrap(buffer.floatChannelData)
            for i in 0..<Int(buffer.frameLength) { pcm[0][i] = 0.2 * sin(Float(i) * 0.06) }
            let file = try AVAudioFile(forWriting: url, settings: format.settings)
            try file.write(from: buffer)
        }
        let speech = MeetingSpeechFixture([[
            .init(text: "Grüße", start: 0.1, end: 0.4),
            .init(text: "aus", start: 0.5, end: 0.7),
            .init(text: "Zürich.", start: 0.8, end: 1.1),
            .init(text: "Übermorgen.", start: 3.1, end: 3.8)
        ]])
        let result = try await MeetingTranscription.transcribe(file: url, using: speech, languages: ["de"]) {
            await speech.report($0)
        }
        XCTAssertEqual(result.map(\.source), [.file, .file])
        XCTAssertEqual(result.map(\.text), ["Grüße aus Zürich.", "Übermorgen."])
        XCTAssertEqual(result.map(\.startSeconds), [0, 3])
        let lengths = await speech.lengths
        let languages = await speech.languages
        let progress = await speech.progress
        XCTAssertEqual(languages, ["de"])
        XCTAssertLessThanOrEqual(abs((lengths.first ?? 0) - 64_000), 2)
        XCTAssertEqual(progress, [0, 1])
    }

    func testSkipsSilentWindowAndPreservesOriginalTimeline() async throws {
        let speech = MeetingSpeechFixture([[.init(text: "Jetzt.", start: 0.6, end: 0.9)]])
        let samples = [Float](repeating: 0, count: 51 * 16_000) +
            [Float](repeating: 0.05, count: 16_000) + [Float](repeating: 0, count: 4 * 16_000)
        let result = try await MeetingTranscription.transcribe(samples: samples, source: .app,
                                                               using: speech, languages: ["de"]) { await speech.report($0) }
        let lengths = await speech.lengths
        let progress = await speech.progress
        XCTAssertEqual(lengths, [2 * 16_000])
        XCTAssertEqual(result.map(\.startSeconds), [51])
        XCTAssertEqual(result.map(\.source), [.app])
        XCTAssertEqual(progress.count, 3)
        XCTAssertEqual(progress, progress.sorted())
        XCTAssertEqual(progress.last, 1)
    }

    func testSeamDoesNotDuplicateOrLoseDriftingWords() async throws {
        let speech = MeetingSpeechFixture([
            [.init(text: "Anfang.", start: 0.1, end: 0.5),
             .init(text: "Claude", start: 44.72, end: 45.12),
             .init(text: "prüft", start: 45.22, end: 45.4)],
            [.init(text: "Claude", start: 2.9, end: 3.2),
             .init(text: "prüft", start: 3.2, end: 3.5),
             .init(text: "die", start: 3.6, end: 3.8),
             .init(text: "Cloud.", start: 3.9, end: 4.2)]
        ])
        let result = try await MeetingTranscription.transcribe(
            samples: [Float](repeating: 0.1, count: 50 * 16_000), source: .microphone,
            using: speech, languages: ["de"], progress: { _ in })
        XCTAssertEqual(result.map(\.text), ["Anfang.", "Claude prüft die Cloud."])
        XCTAssertEqual(result.map(\.startSeconds), [0, 44])
        let lengths = await speech.lengths
        XCTAssertEqual(lengths, [48 * 16_000, 8 * 16_000])
    }

    func testContinuousSpeechRetainsOmittedContextBeforeSharedWord() async throws {
        let speech = MeetingSpeechFixture([
            [.init(text: "dem", start: 44.8, end: 44.96),
             .init(text: "roten", start: 44.96, end: 45.36),
             .init(text: "Leuchtturm.", start: 45.36, end: 46.32),
             .init(text: "Am", start: 46.32, end: 46.48)],
            [.init(text: "Am", start: 4.32, end: 4.48),
             .init(text: "Abend.", start: 4.48, end: 4.9)]
        ])
        let result = try await MeetingTranscription.transcribe(
            samples: [Float](repeating: 0.1, count: 50 * 16_000), source: .file,
            using: speech, languages: ["de"], progress: { _ in })
        XCTAssertEqual(result.map(\.text).joined(separator: " "), "dem roten Leuchtturm. Am Abend.")
    }

    func testContextRequiresSharedAcousticWordAndNoConflictingReading() async throws {
        for (start, word) in [(4.7, "Am"), (4.32, "Im"), (3.1, "Am")] {
            let speech = MeetingSpeechFixture([
                [.init(text: "Start", start: 44.5, end: 44.9),
                 .init(text: "unsicher", start: 45.0, end: 45.9),
                 .init(text: "Am", start: 46.32, end: 46.48)],
                [.init(text: word, start: start, end: start + 0.16)]
            ])
            let result = try await MeetingTranscription.transcribe(
                samples: [Float](repeating: 0.1, count: 50 * 16_000), source: .app,
                using: speech, languages: ["de"], progress: { _ in })
            XCTAssertEqual(result.map(\.text).joined(separator: " "), "Start " + word)
        }
    }

    func testRejectedWindowKeepsTheRestOfTheMeetingAndMarksTheGap() async throws {
        let speech = MeetingSpeechFixture([
            [.init(text: "Anfang.", start: 0.1, end: 0.5)],
            nil,
            [.init(text: "Schluss.", start: 10, end: 10.5)]
        ])
        let result = try await MeetingTranscription.transcribe(
            samples: [Float](repeating: 0.1, count: 130 * 16_000), source: .microphone,
            using: speech, languages: ["de"], progress: { _ in })
        let lengths = await speech.lengths
        XCTAssertEqual(lengths.count, 3)
        XCTAssertEqual(result.map(\.isGap), [false, true, false])
        XCTAssertEqual(result.map(\.text), ["Anfang.", L10n.text("meeting.gap"), "Schluss."])
        XCTAssertEqual(result[1].startSeconds, 45)
        let notes = MeetingNotes(segments: result)
        XCTAssertEqual(notes.segments.count, 3)
        XCTAssertFalse((notes.highlights + notes.tasks + notes.decisions).contains { $0.text.contains(L10n.text("meeting.gap")) })
    }

    func testMeetingWithoutAnyRecognizedWindowStillFails() async throws {
        do {
            _ = try await MeetingTranscription.transcribe(
                samples: [Float](repeating: 0.1, count: 50 * 16_000), source: .microphone,
                using: MeetingSpeechFixture([nil, nil]), languages: ["de"], progress: { _ in })
            XCTFail("Expected the recognition error")
        } catch SpeechLanguageError.mismatch {}
    }

    func testCancellationStopsBeforeNextChunk() async throws {
        let speech = MeetingSpeechFixture([[.init(text: "Probe", start: 0.1, end: 0.4)]])
        let job = Task {
            try await MeetingTranscription.transcribe(
                samples: [Float](repeating: 0.1, count: 50 * 16_000), source: .app,
                using: speech, languages: ["de"]) { progress in
                    if progress > 0 { withUnsafeCurrentTask { $0?.cancel() } }
                }
        }
        do { _ = try await job.value; XCTFail("Expected cancellation") }
        catch is CancellationError {}
        let lengths = await speech.lengths
        XCTAssertEqual(lengths.count, 1)
    }

    func testSilentInputsDoNotStartRecognitionOrCreateNotes() async throws {
        let speech = MeetingSpeechFixture([])
        do {
            _ = try await MeetingTranscription.transcribe(
                samples: [Float](repeating: 0, count: 16_000), source: .microphone,
                using: speech, languages: ["de"], progress: { _ in })
            XCTFail("Expected silence")
        } catch AudioFileTranscription.Failure.noSpeech {}
        let prepared = await speech.prepared
        XCTAssertFalse(prepared)
    }

    func testRoundedWordAtEndOfFileIsKeptOnce() async throws {
        let speech = MeetingSpeechFixture([[.init(text: "Tschüss.", start: 1.0, end: 1.0)]])
        let result = try await MeetingTranscription.transcribe(
            samples: [Float](repeating: 0.1, count: 16_000), source: .file,
            using: speech, languages: ["de"], progress: { _ in })
        XCTAssertEqual(result.map(\.text), ["Tschüss."])
        XCTAssertEqual(result.map(\.startSeconds), [0])
    }

    func testInvalidTimingsCannotBecomeTimestamps() async throws {
        for time in [Double.infinity, Double.nan, -1, 1e20] {
            let speech = MeetingSpeechFixture([[.init(text: "Probe", start: time, end: time)]])
            do {
                _ = try await MeetingTranscription.transcribe(
                    samples: [Float](repeating: 0.1, count: 16_000), source: .microphone,
                    using: speech, languages: ["de"], progress: { _ in })
                XCTFail("Expected invalid timestamp rejection")
            } catch AudioFileTranscription.Failure.unreadable {}
        }
    }

    func testSeparateDurationLimitsAndLocalFilesOnly() async throws {
        XCTAssertEqual(AudioFileTranscription.maximumDuration, 20 * 60)
        XCTAssertEqual(MeetingTranscription.maximumDuration, 90 * 60)
        let remote = try XCTUnwrap(URL(string: "https://example.invalid/audio.wav"))
        do {
            _ = try await MeetingTranscription.transcribe(file: remote, using: MeetingSpeechFixture([]),
                                                          languages: ["de"], progress: { _ in })
            XCTFail("Expected local file only")
        } catch AudioFileTranscription.Failure.unreadable {}
    }
}
