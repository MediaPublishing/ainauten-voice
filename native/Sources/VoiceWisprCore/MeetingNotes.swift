import Foundation

public enum MeetingSource: String, Codable, Sendable {
    case microphone, app, file
}

public struct MeetingSegment: Identifiable, Hashable, Codable, Sendable {
    public let id: UUID
    public let startSeconds: Int
    public let source: MeetingSource
    public let text: String
    /// Marks audio that could not be recognized. Never an excerpt or a task.
    public let isGap: Bool

    public init(startSeconds: Int, source: MeetingSource, text: String) {
        id = UUID()
        self.startSeconds = max(0, startSeconds)
        self.source = source
        self.text = text
        isGap = false
    }

    init(gapAt startSeconds: Int, source: MeetingSource) {
        id = UUID()
        self.startSeconds = max(0, startSeconds)
        self.source = source
        text = L10n.text("meeting.gap")
        isGap = true
    }
}

/// Literal excerpts, with the start time of the audio segment, not a speaker
/// identity or a word-level alignment. No transcript leaves this process.
public struct MeetingNotes: Sendable {
    public let segments: [MeetingSegment]
    public let highlights: [MeetingSegment]
    public let tasks: [MeetingSegment]
    public let decisions: [MeetingSegment]

    /// A short call can consist entirely of decisions and tasks. Do not
    /// repeat those excerpts a second time in the overview.
    public var additionalHighlights: [MeetingSegment] {
        let categorized = Set((tasks + decisions).map(\.id))
        return highlights.filter { !categorized.contains($0.id) }
    }

    public func matching(_ query: String) -> [MeetingSegment] {
        let term = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !term.isEmpty else { return segments }
        return segments.filter { $0.text.localizedStandardContains(term) }
    }

    public init(segments: [MeetingSegment]) {
        self.segments = segments.sorted { $0.startSeconds < $1.startSeconds }
        var candidates: [(quote: MeetingSegment, score: Int)] = []
        var tasks: [MeetingSegment] = [], decisions: [MeetingSegment] = []
        var seen = Set<String>()
        for segment in self.segments where !segment.isGap {
            let text = segment.text
            text.enumerateSubstrings(in: text.startIndex..., options: .bySentences) { sentence, _, _, _ in
                guard let excerpt = sentence?.trimmingCharacters(in: .whitespacesAndNewlines),
                      !excerpt.isEmpty, seen.insert(excerpt.lowercased()).inserted else { return }
                let quote = MeetingSegment(startSeconds: segment.startSeconds, source: segment.source, text: excerpt)
                let words = excerpt.lowercased().replacingOccurrences(of: "’", with: "'")
                    .replacingOccurrences(of: "n't", with: " not")
                    .split { !$0.isLetter && !$0.isNumber }.map(String.init)
                let kind = Self.classify(excerpt, words: words)
                if kind == .task { tasks.append(quote) }
                if kind == .decision { decisions.append(quote) }
                if (kind != nil || words.count >= 5) && excerpt.count <= 320 {
                    let score = (kind == nil ? 0 : 20) + min(words.count, 15)
                    candidates.append((quote, score))
                }
            }
        }
        self.tasks = tasks
        self.decisions = decisions
        // Select one substantive quote per part of the conversation so a long
        // introduction cannot crowd out the closing decisions.
        let parts = min(5, candidates.count)
        highlights = (0..<parts).compactMap { part in
            let start = part * candidates.count / parts
            let end = (part + 1) * candidates.count / parts
            return candidates[start..<end].max { $0.score < $1.score }?.quote
        }
    }

    private enum Kind { case task, decision }
    private static let uncertain: Set<String> = [
        "nicht", "nie", "kein", "keine", "keinen", "keiner", "vielleicht", "falls", "wenn", "würde",
        "könnte", "nichts", "no", "not", "never", "nothing", "maybe", "if", "unless", "might", "would", "could"
    ]

    private static func classify(_ sentence: String, words: [String]) -> Kind? {
        guard !sentence.contains("?"), !sentence.contains("？"), uncertain.isDisjoint(with: words),
              words.count >= 3 else { return nil }
        // A bare noun such as "Entscheidung" could also introduce an open question.
        if let colon = sentence.firstIndex(of: ":") {
            switch sentence[..<colon].lowercased().trimmingCharacters(in: .whitespaces) {
            case "beschluss", "entscheidung", "decision": return .decision
            case "aufgabe", "nächster schritt", "to-do", "todo", "action item", "next step": return .task
            default: break
            }
        }
        let key = words.joined(separator: " ")
        if ["wir haben beschlossen ", "wir haben entschieden ", "wir einigen uns auf ", "wir beschließen ",
            "we decided ", "we have decided ", "we agreed to ", "we agreed on "]
            .contains(where: key.hasPrefix) { return .decision }
        if ["ich übernehme ", "ich kümmere mich um ", "ich schicke ", "ich sende ", "ich erstelle ",
            "i will send ", "i will prepare ", "i will take care of ", "i ll send ", "i ll prepare "]
            .contains(where: key.hasPrefix) { return .task }
        return nil
    }

    public static func timestamp(_ seconds: Int) -> String {
        let time = max(seconds, 0)
        let tail = String(format: "%02d:%02d", time / 60 % 60, time % 60)
        return time < 3600 ? tail : "\(time / 3600):" + tail
    }

    public func markdown(title: String, german: Bool) -> String {
        let heading = Self.plain(title)
        var lines = ["# " + (heading.isEmpty ? "Meeting" : heading)]
        func section(_ label: String, _ entries: [MeetingSegment]) {
            guard !entries.isEmpty else { return }
            lines += ["", "## " + label, ""]
            for entry in entries {
                let source: String
                switch entry.source {
                case .microphone: source = german ? "Mikrofon" : "Microphone"
                case .app: source = german ? "App-Ton" : "App audio"
                case .file: source = german ? "Datei" : "File"
                }
                lines.append("- \(Self.timestamp(entry.startSeconds)) · **\(source)** · \(Self.plain(entry.text))")
            }
        }
        section(german ? "Überblick" : "Highlights", additionalHighlights)
        section(german ? "Mögliche Beschlüsse" : "Possible decisions", decisions)
        section(german ? "Mögliche Aufgaben" : "Possible tasks", tasks)
        section(german ? "Transkript" : "Transcript", segments)
        return lines.joined(separator: "\n") + "\n"
    }

    // Untrusted titles and speech must not create headings, links, remote images or HTML.
    private static func plain(_ text: String) -> String {
        var result = ""
        for character in text.split(whereSeparator: \.isWhitespace).joined(separator: " ") {
            switch character {
            case "&": result += "&amp;"
            case "<": result += "&lt;"
            case ">": result += "&gt;"
            case "\\", "[", "]", "*", "_", "`", "~", "|":
                result.append("\\")
                result.append(character)
            default: result.append(character)
            }
        }
        return result
    }
}
