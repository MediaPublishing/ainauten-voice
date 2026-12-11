import AppKit
import SwiftUI
import UniformTypeIdentifiers
import VoiceWisprCore

struct AudioFileView: View {
    @ObservedObject var model: AppModel
    @State private var selectedID: UUID?
    @State private var removal: AudioFileHistoryEntry?
    @State private var actionMessage: LocalizedMessage?
    @State private var dropTargeted = false

    private var selected: AudioFileHistoryEntry? {
        model.audioFileResults.first { $0.id == selectedID } ?? model.audioFileResults.first
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text(L10n.text("audioFile.description")).fixedSize(horizontal: false, vertical: true)
            if model.swissEnabled {
                Text(L10n.text("audioFile.swiss")).foregroundStyle(.secondary)
            }
            dropZone
            if let message = model.audioFileMessage {
                Text(message.text).foregroundStyle(.secondary)
            }
            if !model.audioFileJobs.isEmpty {
                VStack(alignment: .leading, spacing: 8) {
                    Text(L10n.text("audioFile.queue")).font(.headline).accessibilityAddTraits(.isHeader)
                    ForEach(model.audioFileJobs, content: jobRow)
                }
            }
            if let selected {
                transcript(selected)
                history
            }
        }
        .alert(L10n.text("audioFile.removeTitle"), isPresented: Binding(
            get: { removal != nil },
            set: { if !$0 { removal = nil } }
        ), presenting: removal) { entry in
            Button(L10n.text("audioFile.remove"), role: .destructive) {
                model.removeAudioFileResult(entry.id)
                removal = nil
            }
            Button(L10n.text("common.cancel"), role: .cancel) {}
        } message: { _ in
            Text(L10n.text("audioFile.removeHelp"))
        }
    }

    private var dropZone: some View {
        HStack(spacing: 14) {
            Image(systemName: "tray.and.arrow.down").font(.title3).foregroundStyle(.secondary)
                .accessibilityHidden(true)
            Text(L10n.text("audioFile.drop")).foregroundStyle(.secondary)
            Spacer()
            Button(L10n.text("audioFile.choose"), action: chooseFiles)
                .buttonStyle(.borderedProminent)
        }
        .padding(14)
        .background(dropTargeted ? Color.accentColor.opacity(0.14) : Color.secondary.opacity(0.06),
                    in: RoundedRectangle(cornerRadius: 8))
        .overlay {
            RoundedRectangle(cornerRadius: 8)
                .stroke(dropTargeted ? Color.accentColor : Color.secondary.opacity(0.35),
                        style: StrokeStyle(lineWidth: 1, dash: [5, 4]))
                .allowsHitTesting(false)
        }
        .dropDestination(for: URL.self) { urls, _ in submit(urls) } isTargeted: { dropTargeted = $0 }
    }

    private func jobRow(_ job: AudioFileJob) -> some View {
        HStack {
            Text(job.url.lastPathComponent).lineLimit(1)
            Spacer()
            switch job.state {
            case .queued: Text(L10n.text("audioFile.queued")).foregroundStyle(.secondary)
            case .reading: ProgressView(L10n.text("audioFile.reading")).controlSize(.small)
            case .recognizing: ProgressView(L10n.text("audioFile.recognizing")).controlSize(.small)
            case .cancelling: Text(L10n.text("audioFile.cancelling")).foregroundStyle(.secondary)
            case .saving: ProgressView(L10n.text("audioFile.saving")).controlSize(.small)
            case .failed(let key): Text(L10n.text(key)).foregroundStyle(.secondary)
            }
            if job.state != .cancelling && job.state != .saving {
                WindowCloseButton(label: L10n.text(job.state.isPending ? "common.cancel" : "error.dismiss")) {
                    model.cancelAudioFile(job.id)
                }
            }
        }
    }

    private var history: some View {
        let currentID = selected?.id
        return LazyVStack(alignment: .leading, spacing: 6) {
            Text(L10n.text("audioFile.history")).font(.headline).accessibilityAddTraits(.isHeader)
            if !model.historyEnabled {
                Text(L10n.text("audioFile.historyPaused")).foregroundStyle(.secondary)
            }
            ForEach(model.audioFileResults) { entry in
                HStack(spacing: 8) {
                    Button {
                        selectedID = entry.id
                        actionMessage = nil
                    } label: {
                        HStack {
                            Text(entry.name).lineLimit(1)
                            Spacer()
                            Text(entry.createdAt, format: .dateTime.day().month().year().hour().minute())
                                .foregroundStyle(.secondary)
                        }
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .pointerAwareFocus()
                    .accessibilityAddTraits(entry.id == currentID ? [.isSelected] : [])
                    if entry.availableOriginal != nil {
                        originalButton(entry, action: .open)
                        originalButton(entry, action: .finder)
                    }
                }
                .padding(.horizontal, 9)
                .padding(.vertical, 5)
                .background(entry.id == currentID ? Color.accentColor.opacity(0.13) : .clear,
                            in: RoundedRectangle(cornerRadius: 6))
            }
        }
    }

    private enum OriginalAction {
        case open, finder

        var label: String { self == .open ? "audioFile.openOriginal" : "audioFile.finder" }
        var icon: String { self == .open ? "arrow.up.right.square" : "folder" }
    }

    private func originalButton(_ entry: AudioFileHistoryEntry, action: OriginalAction) -> some View {
        Button { actOnOriginal(entry, action: action) } label: {
            Image(systemName: action.icon).frame(width: 18, height: 16)
        }
        .help(L10n.text(action.label))
        .accessibilityLabel(L10n.text(action.label) + " · " + entry.name)
    }

    private func transcript(_ entry: AudioFileHistoryEntry) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                if entry.availableOriginal != nil {
                    Button(entry.name) { actOnOriginal(entry, action: .open) }
                        .buttonStyle(.link)
                        .font(.headline)
                        .help(L10n.text("audioFile.openOriginal"))
                    originalButton(entry, action: .finder)
                } else {
                    Text(entry.name).font(.headline).textSelection(.enabled)
                }
            }
            HStack {
                Button(L10n.text("common.copy")) { copyTranscript(entry) }
                Button(L10n.text("audioFile.export")) { exportTranscript(entry) }
                Spacer()
                Button { removal = entry } label: {
                    Image(systemName: "trash")
                }
                .help(L10n.text("audioFile.remove"))
                .accessibilityLabel(L10n.text("audioFile.remove"))
            }
            if let actionMessage { Text(actionMessage.text).foregroundStyle(.secondary) }
            VStack(alignment: .leading, spacing: 8) {
                Text(L10n.text("audioFile.transcript")).font(.headline).accessibilityAddTraits(.isHeader)
                Text(entry.text).textSelection(.enabled)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(16)
            .background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
        }
    }

    private func chooseFiles() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = AudioFileTranscription.supportedContentTypes
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = true
        if panel.runModal() == .OK { _ = submit(panel.urls) }
    }

    private func submit(_ urls: [URL]) -> Bool {
        guard model.enqueueAudioFiles(urls) else { return false }
        selectedID = nil
        actionMessage = nil
        return true
    }

    private func actOnOriginal(_ entry: AudioFileHistoryEntry, action: OriginalAction) {
        guard let url = entry.availableOriginal else {
            actionMessage = .key("audioFile.originalMissing", [])
            return
        }
        switch action {
        case .finder:
            NSWorkspace.shared.activateFileViewerSelecting([url])
        case .open:
            if !NSWorkspace.shared.open(url) {
                actionMessage = .key("audioFile.openFailed", [])
            }
        }
    }

    private func copyTranscript(_ entry: AudioFileHistoryEntry) {
        NSPasteboard.general.clearContents()
        let copied = NSPasteboard.general.setString(entry.text, forType: .string)
        actionMessage = .key(copied ? "audioFile.copied" : "audioFile.copyFailed", [])
    }

    private func exportTranscript(_ entry: AudioFileHistoryEntry) {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.plainText]
        panel.nameFieldStringValue = URL(fileURLWithPath: entry.name).deletingPathExtension().lastPathComponent + ".txt"
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            try entry.text.write(to: url, atomically: true, encoding: .utf8)
            actionMessage = .key("audioFile.saved", [])
        } catch {
            actionMessage = .key("audioFile.saveFailed", [])
        }
    }
}
