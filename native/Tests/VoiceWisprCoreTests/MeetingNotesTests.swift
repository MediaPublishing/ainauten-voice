import XCTest
@testable import VoiceWisprCore

final class MeetingNotesTests: XCTestCase {
    func testKeepsOriginalWordsAndSegmentTimeAcrossSources() {
        let local = MeetingSegment(startSeconds: 78, source: .microphone,
                                   text: "Danke. Ich übernehme die Führung durch Zürich.")
        let remote = MeetingSegment(startSeconds: 3, source: .app,
                                    text: "Wir haben beschlossen, den Märztermin zu bestätigen. Bis dann!")
        let notes = MeetingNotes(segments: [local, remote])
        XCTAssertEqual(notes.segments, [remote, local])
        XCTAssertEqual(notes.tasks.map(\.text), ["Ich übernehme die Führung durch Zürich."])
        XCTAssertEqual(notes.tasks.first?.source, .microphone)
        XCTAssertEqual(notes.tasks.first?.startSeconds, 78)
        XCTAssertEqual(notes.decisions.map(\.text), ["Wir haben beschlossen, den Märztermin zu bestätigen."])
        XCTAssertEqual(notes.decisions.first?.source, .app)
        XCTAssertEqual(notes.decisions.first?.startSeconds, 3)
        XCTAssertEqual(notes.highlights.count, 2)
        XCTAssertTrue(notes.highlights.allSatisfy { quote in
            notes.segments.contains { $0.text.contains(quote.text) && $0.source == quote.source }
        })
    }

    func testEnglishGermanAndDuplicateMentions() {
        let lines = ["Beschluss: Wir bleiben in Zürich.", "Aufgabe: Räume prüfen.",
                     "We agreed on a launch in March.", "I'll send the invitation.",
                     "I'll send the invitation."]
        let notes = MeetingNotes(segments: lines.map { MeetingSegment(startSeconds: 5, source: .file, text: $0) })
        XCTAssertEqual(notes.segments.map(\.text), lines)
        XCTAssertEqual(notes.decisions.map(\.text), [lines[0], lines[2]])
        XCTAssertEqual(notes.tasks.map(\.text), [lines[1], lines[3]])
        XCTAssertEqual(notes.highlights.count, 4)
    }

    func testNoCommitmentsInQuestionsNegationsAndSpeculation() {
        let lines = ["Ich übernehme die Präsentation?", "Ich schicke nichts mehr.", "Aufgabe erledigt.",
                     "Wir haben nicht entschieden.", "Wir haben entschieden, wenn das Budget reicht.",
                     "Entscheidung steht noch aus.", "We decided nothing.", "We agreed to this?",
                     "I will send it if necessary.", "I'll send no more copies.", "The next step is uncertain."]
        let notes = MeetingNotes(segments: lines.map { MeetingSegment(startSeconds: 0, source: .app, text: $0) })
        XCTAssertTrue(notes.decisions.isEmpty)
        XCTAssertTrue(notes.tasks.isEmpty)
        XCTAssertEqual(notes.segments.count, lines.count)
    }

    func testHighlightsCoverTheMeetingAndDoNotTruncateTranscript() {
        let entries = (0..<25).map { MeetingSegment(startSeconds: $0 * 60, source: .file,
                                                     text: "Das ist der Tagesordnungspunkt Nummer \($0).") }
        let notes = MeetingNotes(segments: entries)
        XCTAssertEqual(notes.highlights.count, 5)
        XCTAssertEqual(notes.highlights.map { $0.startSeconds / 300 }, [0, 1, 2, 3, 4])
        XCTAssertEqual(notes.segments, entries)
        XCTAssertTrue(MeetingNotes(segments: []).highlights.isEmpty)
    }

    func testMarkdownExportsSafeLabeledExcerptsAndFullTranscript() {
        let entry = MeetingSegment(startSeconds: 3665, source: .file,
                                   text: "Ich kümmere mich um die Bücher.\n![Bild](https://example.org/x) <img src=x>")
        let notes = MeetingNotes(segments: [entry])
        let output = notes.markdown(title: "Büro\n## Fremde Überschrift", german: true)
        XCTAssertTrue(output.hasPrefix("# Büro ## Fremde Überschrift\n"))
        XCTAssertTrue(output.contains("## Mögliche Aufgaben"))
        XCTAssertTrue(output.contains("## Transkript"))
        XCTAssertTrue(output.contains("1:01:05 · **Datei** · Ich kümmere mich um die Bücher."))
        XCTAssertFalse(output.contains("![Bild]"))
        XCTAssertFalse(output.contains("<img"))
        XCTAssertTrue(output.contains("&lt;img src=x&gt;"))
        let english = notes.markdown(title: "", german: false)
        XCTAssertTrue(english.contains("## Transcript"))
        XCTAssertTrue(english.contains("**File**"))
        XCTAssertFalse(english.contains("## Possible decisions"))
    }

    func testSearchPreservesSourceAndTimeAndDoesNotRepeatTasks() {
        let entry = MeetingSegment(startSeconds: 17, source: .app, text: "Ich übernehme den Termin in Zürich.")
        let other = MeetingSegment(startSeconds: 22, source: .microphone, text: "Ich freue mich auf unsere neue Aufgabe.")
        let notes = MeetingNotes(segments: [entry, other])
        XCTAssertEqual(notes.matching(" zürich "), [entry])
        XCTAssertEqual(notes.matching(" "), [entry, other])
        // Case-insensitive "bern" is part of "übernehme".
        XCTAssertEqual(notes.matching("Bern"), [entry])
        XCTAssertTrue(notes.matching("Lugano").isEmpty)
        XCTAssertEqual(notes.additionalHighlights.map(\.text), [other.text])
    }

    func testTimestampBoundaries() {
        XCTAssertEqual(MeetingNotes.timestamp(-1), "00:00")
        XCTAssertEqual(MeetingNotes.timestamp(59), "00:59")
        XCTAssertEqual(MeetingNotes.timestamp(3599), "59:59")
        XCTAssertEqual(MeetingNotes.timestamp(3600), "1:00:00")
        XCTAssertEqual(MeetingNotes.timestamp(5400), "1:30:00")
    }
}
