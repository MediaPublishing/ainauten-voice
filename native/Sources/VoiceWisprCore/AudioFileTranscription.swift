import AVFoundation
import Foundation
import UniformTypeIdentifiers

/// Offline import. PCM stays in memory, bounded separately for files and meetings.
public enum AudioFileTranscription {
    // Audio containers and video containers whose audio track AVAudioFile can decode.
    public static let supportedContentTypes: [UTType] = [.audio, .mpeg4Movie, .quickTimeMovie]
    public static let maximumDuration = 20 * 60
    private static let sampleRate = 16_000

    public enum Failure: Error {
        case unreadable, tooLong, noSpeech
    }

    public static func transcribe(
        _ url: URL,
        using speech: any SpeechTranscribing & SpeechSessionReconciling,
        languages: [String],
        didDecode: @Sendable () async -> Void = {}
    ) async throws -> String {
        let samples = try decode(url)
        await didDecode()
        try Task.checkCancellation()
        let id = UUID()
        if let configurable = speech as? any SpeechLanguageConfiguring {
            await configurable.configureLanguages(languages, sessionID: id)
        }
        try await speech.prepare()
        let result: TranscriptSegment
        do {
            result = try await speech.reconcile(samples: samples, sessionID: id)
        } catch SpeechInputError.tooShort {
            throw Failure.noSpeech
        }
        try Task.checkCancellation()
        let text = result.text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { throw Failure.noSpeech }
        return text
    }

    static func decode(_ url: URL, maximumDuration: Int = Self.maximumDuration) throws -> [Float] {
        try decodePCM(url, durationLimit: min(maximumDuration, Self.maximumDuration))
    }

    static func decodeMeeting(_ url: URL) throws -> [Float] {
        try decodePCM(url, durationLimit: MeetingTranscription.maximumDuration)
    }

    private static func decodePCM(_ url: URL, durationLimit: Int) throws -> [Float] {
        try Task.checkCancellation()
        guard url.isFileURL else { throw Failure.unreadable }
        guard durationLimit > 0 else { throw Failure.tooLong }
        let file: AVAudioFile
        do {
            file = try AVAudioFile(forReading: url, commonFormat: .pcmFormatFloat32, interleaved: false)
        } catch {
            throw Failure.unreadable
        }
        let source = file.processingFormat
        let frames = file.length
        guard frames >= 0 else { throw Failure.unreadable }
        guard (8_000...384_000).contains(source.sampleRate), (1...32).contains(source.channelCount) else {
            throw Failure.unreadable
        }
        let limit = durationLimit * sampleRate
        // Compressed streams can include encoder padding, so also enforce the limit on decoded PCM.
        guard Double(frames) / source.sampleRate <= Double(durationLimit) else { throw Failure.tooLong }
        guard let target = AVAudioFormat(standardFormatWithSampleRate: Double(sampleRate), channels: 1),
              let converter = AVAudioConverter(from: source, to: target),
              let input = AVAudioPCMBuffer(pcmFormat: source, frameCapacity: 8_192),
              let output = AVAudioPCMBuffer(pcmFormat: target, frameCapacity: 8_192)
        else { throw Failure.unreadable }
        // For stereo, use the system's channel layout mix rather than selecting one side.
        converter.downmix = true
        var samples = [Float]()
        samples.reserveCapacity(min(limit, Int(Double(frames) / source.sampleRate * Double(sampleRate))))
        var readFailed = false
        while true {
            try Task.checkCancellation()
            output.frameLength = 0
            let status = converter.convert(to: output, error: nil) { requestedFrames, inputStatus in
                let remaining = frames - file.framePosition
                guard remaining > 0 else {
                    inputStatus.pointee = .endOfStream
                    return nil
                }
                do {
                    let count = min(Int64(requestedFrames), Int64(input.frameCapacity), remaining)
                    try file.read(into: input, frameCount: AVAudioFrameCount(count))
                    inputStatus.pointee = input.frameLength == 0 ? .endOfStream : .haveData
                    return input.frameLength == 0 ? nil : input
                } catch {
                    readFailed = true
                    inputStatus.pointee = .endOfStream
                    return nil
                }
            }
            guard !readFailed, status != .error, let pcm = output.floatChannelData?[0] else {
                throw Failure.unreadable
            }
            let count = Int(output.frameLength)
            guard count <= limit - samples.count else { throw Failure.tooLong }
            for sample in UnsafeBufferPointer(start: pcm, count: count) {
                samples.append(sample.isFinite ? sample : 0)
            }
            if status == .endOfStream { break }
            guard status == .haveData || count > 0 else { throw Failure.unreadable }
        }
        guard samples.contains(where: { abs($0) >= 0.0001 }) else { throw Failure.noSpeech }
        return samples
    }
}
