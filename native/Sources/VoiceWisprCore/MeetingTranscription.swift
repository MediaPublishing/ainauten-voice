import Foundation

/// Local recognition only. Both sources use the same 16 kHz mono timeline.
/// A meeting never enters the formatter, dictation history or paste pipeline.
public enum MeetingTranscription {
    public static let maximumDuration = 90 * 60
    private static let rate = 16_000
    private typealias Failure = AudioFileTranscription.Failure

    public static func transcribe(
        file: URL,
        using speech: any SpeechTranscribing & SpeechSessionReconciling,
        languages: [String],
        progress: @Sendable (Double) async -> Void
    ) async throws -> [MeetingSegment] {
        let samples = try AudioFileTranscription.decodeMeeting(file)
        return try await transcribe(samples: samples, source: .file, using: speech,
                                    languages: languages, progress: progress)
    }

    public static func transcribe(
        samples: [Float],
        source: MeetingSource,
        using speech: any SpeechTranscribing & SpeechSessionReconciling,
        languages: [String],
        progress: @Sendable (Double) async -> Void
    ) async throws -> [MeetingSegment] {
        try Task.checkCancellation()
        guard samples.count <= maximumDuration * rate else { throw Failure.tooLong }
        guard !samples.isEmpty else { throw Failure.noSpeech }
        await progress(0)
        try Task.checkCancellation()
        // Pause-aligned cuts can shift by 5 s. Including both context windows,
        // even the longest call stays below the Swiss recognizer's 60 s split.
        let blocks = ReconciliationBlocks.plan(samples, coreSeconds: 45, contextSeconds: 3)
        let id = UUID()
        var ready = false
        var previous: [ProcessingPipeline.SeamWord] = []
        var words: [TranscriptWord] = []
        var result: [MeetingSegment] = []
        var failure: Error?
        for block in blocks {
            try Task.checkCancellation()
            if let range = audibleRange(samples, block: block) {
                if !ready {
                    if let configurable = speech as? any SpeechLanguageConfiguring {
                        await configurable.configureLanguages(languages, sessionID: id)
                    }
                    try await speech.prepare()
                    ready = true
                }
                try Task.checkCancellation()
                do {
                    let segment = try await decode(samples, range: range, using: speech, sessionID: id)
                    let selection = try ProcessingPipeline.selectSeamWords(
                        segment: segment, bounds: block.commit, requiresTimings: true, previous: previous)
                    words += omittedPrefix(previous, decoded: segment.words, selected: selection.words)
                    words += selection.words
                    previous = selection.window
                } catch SpeechInputError.tooShort {
                    previous = []
                } catch {
                    try Task.checkCancellation()
                    if error is CancellationError { throw error }
                    // The recording exists only in memory. One rejected window must
                    // not discard an entire meeting, so mark the gap and continue.
                    failure = failure ?? error
                    result += paragraphs(words, source: source)
                    words = []
                    previous = []
                    if result.last?.isGap != true {
                        result.append(MeetingSegment(gapAt: block.commit.lowerBound / rate, source: source))
                    }
                }
            } else {
                previous = []
            }
            await progress(Double(block.commit.upperBound) / Double(samples.count))
            try Task.checkCancellation()
        }
        result += paragraphs(words, source: source)
        guard result.contains(where: { !$0.isGap }) else { throw failure ?? Failure.noSpeech }
        return result
    }

    private static func decode(_ samples: [Float], range: Range<Int>, using speech: any SpeechSessionReconciling,
                               sessionID id: UUID) async throws -> TranscriptSegment {
        let pcm = Array(samples[range])
        guard pcm.allSatisfy(\.isFinite) else { throw Failure.unreadable }
        let decoded = try await speech.reconcile(samples: pcm, sessionID: id)
        try Task.checkCancellation()
        let offset = Double(range.lowerBound) / Double(rate)
        let duration = Double(range.count) / Double(rate)
        guard decoded.sessionID == id, decoded.words.allSatisfy({
            $0.start.isFinite && $0.end.isFinite && $0.start >= 0 &&
            $0.start <= $0.end && $0.end <= duration + 0.5
        }) else { throw Failure.unreadable }
        // Convert timestamps back to the untrimmed track before assigning
        // ownership. A context word belongs to just one adjacent block.
        // A rounded timestamp at EOF must still fall inside the last
        // half-open sample range, or the final word would disappear.
        let lastSample = Double(range.upperBound - 1) / Double(rate)
        return TranscriptSegment(sessionID: id, index: decoded.index, text: decoded.text,
            words: decoded.words.map { word in
                TranscriptWord(text: word.text, start: min(word.start + offset, lastSample),
                               end: min(word.end + offset, lastSample))
            })
    }

    // A decoder can skip the entire start of a window in continuous speech.
    // Recover only the uncommitted prefix before a shared, time-overlapping
    // first word. Never blend two competing readings of the same audio.
    private static func omittedPrefix(_ previous: [ProcessingPipeline.SeamWord],
                                      decoded: [TranscriptWord], selected: [TranscriptWord]) -> [TranscriptWord] {
        guard let first = decoded.first, let kept = selected.first,
              first.start == kept.start, first.end == kept.end, first.text == kept.text else { return [] }
        let pending = previous.drop(while: { $0.committed })
        let token = first.text.lowercased().trimmingCharacters(in: .punctuationCharacters)
        guard !token.isEmpty, let anchor = pending.firstIndex(where: {
            !$0.committed && min($0.word.end, first.end) > max($0.word.start, first.start) &&
                $0.word.text.lowercased().trimmingCharacters(in: .punctuationCharacters) == token
        }) else { return [] }
        let prefix = pending[..<anchor]
        guard prefix.allSatisfy({ !$0.committed && $0.word.end <= first.start + 0.001 }) else { return [] }
        return prefix.map(\.word)
    }

    // Only trim quiet edges, never remove pauses from the timeline. Keep a half
    // second around soft speech and the full context at a continuous cut.
    private static func audibleRange(_ samples: [Float], block: ReconciliationBlocks.Block) -> Range<Int>? {
        let core = samples[block.commit]
        guard let first = core.firstIndex(where: { abs($0) >= 0.0001 }),
              let last = core.lastIndex(where: { abs($0) >= 0.0001 }) else { return nil }
        let padding = rate / 2
        let start = first - padding <= block.commit.lowerBound ? block.audio.lowerBound : first - padding
        let end = last + 1 + padding >= block.commit.upperBound ? block.audio.upperBound : last + 1 + padding
        return start..<end
    }

    private static func paragraphs(_ words: [TranscriptWord], source: MeetingSource) -> [MeetingSegment] {
        var results: [MeetingSegment] = []
        var group: [TranscriptWord] = []
        func flush() {
            guard let first = group.first else { return }
            let text = group.map(\.text).joined(separator: " ").trimmingCharacters(in: .whitespacesAndNewlines)
            if !text.isEmpty {
                results.append(MeetingSegment(startSeconds: Int(first.start), source: source, text: text))
            }
            group.removeAll(keepingCapacity: true)
        }
        for word in words {
            if let first = group.first, let last = group.last,
               word.start - last.end >= 1.2 || word.start - first.start >= 20 ||
                (last.text.last?.isSentenceTerminator == true && word.start - first.start >= 5) {
                flush()
            }
            group.append(word)
        }
        flush()
        return results
    }
}

private extension Character {
    var isSentenceTerminator: Bool { ".!?…".contains(self) }
}
