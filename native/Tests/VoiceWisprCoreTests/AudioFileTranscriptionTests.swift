import AVFoundation
@testable import VoiceWisprCore
import UniformTypeIdentifiers
import XCTest

final class AudioFileTranscriptionTests: XCTestCase {
    func testFilePickerAcceptsAudioAndSupportedVideoContainers() throws {
        let allowed = AudioFileTranscription.supportedContentTypes
        for suffix in ["mp3", "wav", "m4a", "flac", "aiff", "caf", "mp4", "mov"] {
            let type = try XCTUnwrap(UTType(filenameExtension: suffix), suffix)
            XCTAssertTrue(allowed.contains { type.conforms(to: $0) }, suffix)
        }
        XCTAssertFalse(allowed.contains { UTType.pdf.conforms(to: $0) })
    }

    func testStereoWAVIsResampledAndBothChannelsContribute() throws {
        try withStereoWAV(left: 0, right: 0.4) { url in
            let samples = try AudioFileTranscription.decode(url)
            XCTAssertLessThanOrEqual(abs(samples.count - 16_000), 2)
            XCTAssertGreaterThan(samples.dropFirst(100).max() ?? 0, 0.1)
        }
        try withStereoWAV(left: 0.4, right: 0) { url in
            let samples = try AudioFileTranscription.decode(url)
            XCTAssertGreaterThan(samples.dropFirst(100).max() ?? 0, 0.1)
        }
    }

    func testDurationLimitRejectsBeforeRecognition() throws {
        try withStereoWAV(left: 0.4, right: 0, frames: 48_001) { url in
            XCTAssertThrowsError(try AudioFileTranscription.decode(url, maximumDuration: 1)) {
                guard case AudioFileTranscription.Failure.tooLong = $0 else {
                    return XCTFail("Wrong failure: \($0)")
                }
            }
        }
    }

    func testSilenceAndInvalidFileHaveDistinctFailures() throws {
        try withStereoWAV(left: 0, right: 0) { url in
            XCTAssertThrowsError(try AudioFileTranscription.decode(url)) {
                guard case AudioFileTranscription.Failure.noSpeech = $0 else {
                    return XCTFail("Wrong failure: \($0)")
                }
            }
        }
        try withTemporaryFile { url in
            try Data("invalid".utf8).write(to: url)
            XCTAssertThrowsError(try AudioFileTranscription.decode(url)) {
                guard case AudioFileTranscription.Failure.unreadable = $0 else {
                    return XCTFail("Wrong failure: \($0)")
                }
            }
        }
    }

    private func withStereoWAV(
        left: Float,
        right: Float,
        frames: AVAudioFrameCount = 48_000,
        run: (URL) throws -> Void
    ) throws {
        try withTemporaryFile { url in
            let format = try XCTUnwrap(AVAudioFormat(standardFormatWithSampleRate: 48_000, channels: 2))
            let buffer = try XCTUnwrap(AVAudioPCMBuffer(pcmFormat: format, frameCapacity: frames))
            buffer.frameLength = frames
            let channels = try XCTUnwrap(buffer.floatChannelData)
            for index in 0..<Int(frames) {
                let wave = sin(Float(index) * 0.0576)
                channels[0][index] = left * wave
                channels[1][index] = right * wave
            }
            do {
                let file = try AVAudioFile(forWriting: url, settings: format.settings)
                try file.write(from: buffer)
            }
            try run(url)
        }
    }

    private func withTemporaryFile(_ run: (URL) throws -> Void) throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString + ".wav")
        defer { try? FileManager.default.removeItem(at: url) }
        try run(url)
    }
}
