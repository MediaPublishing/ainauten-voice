import AppKit
import SwiftUI
import VoiceWisprCore

struct MeetingView: View {
    @ObservedObject var model: AppModel
    @ObservedObject var session: MeetingSession
    @State private var agreed = false
    @State private var includeApp = false
    @State private var sources = [MeetingAudioSource]()
    @State private var sourceID = ""
    @State private var reloadID = UUID()
    @State private var refreshing = false
    @State private var confirmDiscard = false
    @State private var transcript = false
    @State private var query = ""
    @State private var targeted = false
    @State private var dropFailed = false

    private var selected: MeetingAudioSource? { sources.first { $0.id == sourceID } }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            ForEach(session.warnings, id: \.self) { key in
                Label(L10n.text(key), systemImage: "exclamationmark.triangle")
                    .foregroundStyle(.orange).fixedSize(horizontal: false, vertical: true)
            }
            if let message = session.message {
                Text(L10n.text(message)).fixedSize(horizontal: false, vertical: true)
            }
            if session.busy {
                active
            } else if let notes = session.notes {
                results(notes)
            } else {
                introduction
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .alert(L10n.text("meeting.discardTitle"), isPresented: $confirmDiscard) {
            Button(L10n.text("meeting.discard"), role: .destructive) {
                if session.busy { session.cancel() } else { session.clear() }
            }
            Button(L10n.text("common.cancel"), role: .cancel) {}
        } message: { Text(L10n.text("meeting.discardHelp")) }
        .onDisappear { resetInput() }
    }

    private var introduction: some View {
        Group {
            Text(L10n.text("meeting.intro")).fixedSize(horizontal: false, vertical: true)
            if model.swissEnabled { Text(L10n.text("audioFile.swiss")).foregroundStyle(.secondary) }
            if !model.meetingAvailable {
                Text(L10n.text("meeting.wait")).foregroundStyle(.secondary)
                if !(model.swissEnabled ? model.swissReady : model.baseModelsReady) {
                    Button(L10n.text("navigation.setup")) { model.navigate(to: .setup) }
                }
            }
            VStack(alignment: .leading, spacing: 13) {
                Label(L10n.text("meeting.live"), systemImage: "mic").font(.headline)
                if !model.microphoneGranted {
                    Button(L10n.text("meeting.allowMic")) { model.requestMicrophone() }
                }
                if #available(macOS 14.2, *) {
                    Toggle(L10n.text("meeting.includeApp"), isOn: $includeApp)
                        .onChange(of: includeApp) { _, _ in reloadSources() }
                    if includeApp { audioSources }
                } else {
                    Text(L10n.text("meeting.requires")).foregroundStyle(.secondary)
                }
                Toggle(L10n.text("meeting.consent"), isOn: $agreed)
                    .fixedSize(horizontal: false, vertical: true)
                Button {
                    guard agreed, !includeApp || selected != nil else { return }
                    model.startMeeting(source: includeApp ? selected : nil, consent: agreed)
                    resetInput()
                } label: {
                    Label(L10n.text("meeting.record"), systemImage: "record.circle")
                }
                .buttonStyle(.borderedProminent)
                .disabled(!model.meetingAvailable || !agreed || !model.microphoneGranted || (includeApp && selected == nil))
            }
            .padding(16).frame(maxWidth: .infinity, alignment: .leading)
            .background(Color.accentColor.opacity(0.065), in: RoundedRectangle(cornerRadius: 10))
            VStack(alignment: .leading, spacing: 8) {
                Label(L10n.text("meeting.existing"), systemImage: "doc.badge.plus").font(.headline)
                if dropFailed { Text(L10n.text("meeting.dropFailed")).foregroundStyle(.orange) }
                Text(L10n.text("meeting.importHelp")).foregroundStyle(.secondary)
                Button(L10n.text("meeting.choose"), action: choose).disabled(!model.meetingAvailable)
            }
            .padding(16).frame(maxWidth: .infinity, alignment: .leading)
            .background(targeted ? Color.accentColor.opacity(0.15) : Color.secondary.opacity(0.065),
                        in: RoundedRectangle(cornerRadius: 10))
            .dropDestination(for: URL.self) { urls, _ in
                guard model.meetingAvailable, urls.count == 1, let file = urls.first, file.isFileURL else {
                    dropFailed = true
                    return false
                }
                model.startMeeting(file: file)
                resetInput()
                return session.busy
            } isTargeted: { targeted = $0 }
            Label(L10n.text("meeting.privacy"), systemImage: "lock").foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            if let link = URL(string: "https://github.com/scosman/Biscotti") {
                Link(L10n.text("meeting.credit"), destination: link).font(.caption)
            }
        }
    }

    private var audioSources: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Picker(L10n.text("meeting.select"), selection: $sourceID) {
                    Text(L10n.text("meeting.select")).tag("")
                    ForEach(sources) { choice in
                        Text(verbatim: "\(choice.name) (\(choice.pid))").tag(choice.id)
                    }
                }.labelsHidden().disabled(refreshing)
                Button(action: reloadSources) {
                    Image(systemName: "arrow.clockwise").accessibilityLabel(L10n.text("meeting.refresh"))
                }.disabled(refreshing).help(L10n.text("meeting.refresh"))
            }
            if sources.isEmpty && !refreshing { Text(L10n.text("meeting.noSources")) }
            Text(L10n.text("meeting.appInfo")).font(.callout).foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private func reloadSources() {
        let id = UUID()
        reloadID = id
        sources = []
        sourceID = ""
        refreshing = includeApp
        guard includeApp else { return }
        Task { @MainActor in
            let list = await Task.detached(priority: .userInitiated) { MeetingAppAudio.sources() }.value
            guard reloadID == id, includeApp else { return }
            sources = list
            refreshing = false
        }
    }

    private func resetInput() {
        agreed = false
        includeApp = false
        sources = []
        sourceID = ""
        reloadID = UUID()
        refreshing = false
        transcript = false
        query = ""
        dropFailed = false
    }

    private func choose() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = AudioFileTranscription.supportedContentTypes
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        panel.resolvesAliases = false
        guard panel.runModal() == .OK, let file = panel.url else { return }
        model.startMeeting(file: file)
        resetInput()
    }

    private var active: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(verbatim: session.title).font(.headline).lineLimit(2)
            if session.recording {
                TimelineView(.periodic(from: .now, by: 1)) { context in
                    let duration = max(0, Int(context.date.timeIntervalSince(session.started)))
                    HStack {
                        Label(session.status, systemImage: "record.circle.fill").foregroundStyle(.red)
                        Spacer()
                        Text(MeetingNotes.timestamp(duration)).monospacedDigit().font(.title2)
                    }
                    if let appName = session.appName {
                        Label(L10n.text(session.appSignal ? "meeting.signal" : "meeting.waitSignal", appName),
                              systemImage: session.appSignal ? "speaker.wave.2" : "speaker.slash")
                    }
                }
                ProgressView(value: Double(session.level)) { Text(L10n.text("meeting.microphone")) }
                Button { session.stopCapture() } label: {
                    Label(L10n.text("meeting.stop"), systemImage: "stop.fill")
                }.buttonStyle(.borderedProminent).tint(.red)
                Text(L10n.text("meeting.stopHint")).foregroundStyle(.secondary)
            } else {
                Text(session.status)
                if session.progress == 0 { ProgressView().controlSize(.small) }
                else { ProgressView(value: session.progress) }
            }
            if session.phase != .cancelling {
                Button(L10n.text("meeting.discard"), role: .destructive) { confirmDiscard = true }
            }
        }.padding(16).background(Color.secondary.opacity(0.065), in: RoundedRectangle(cornerRadius: 10))
    }

    private func results(_ notes: MeetingNotes) -> some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(verbatim: session.title).font(.headline).lineLimit(2)
            HStack {
                Button(L10n.text("meeting.save")) { session.save() }.buttonStyle(.borderedProminent)
                Button(L10n.text("meeting.copy")) { session.copy() }
                Spacer()
                Button {
                    if session.unsaved { confirmDiscard = true } else { session.clear() }
                } label: { Image(systemName: "trash").accessibilityLabel(L10n.text("meeting.discard")) }
                    .help(L10n.text("meeting.discard"))
            }
            Text(L10n.text("meeting.review")).font(.callout).foregroundStyle(.secondary)
            Picker("", selection: $transcript) {
                Text(L10n.text("meeting.notes")).tag(false)
                Text(L10n.text("meeting.transcript")).tag(true)
            }.pickerStyle(.segmented).labelsHidden()
            if transcript {
                let matches = notes.matching(query)
                HStack {
                    TextField(L10n.text("meeting.search"), text: $query)
                    if !query.isEmpty {
                        Button { query = "" } label: {
                            Image(systemName: "xmark.circle.fill").accessibilityLabel(L10n.text("meeting.clearSearch"))
                        }.buttonStyle(.plain)
                    }
                }
                if matches.isEmpty { Text(L10n.text("meeting.noMatches")).foregroundStyle(.secondary) }
                rows(matches)
            } else if notes.highlights.isEmpty && notes.tasks.isEmpty && notes.decisions.isEmpty {
                Text(L10n.text("meeting.short"))
                rows(notes.segments)
            } else {
                excerpts("meeting.decisions", notes.decisions)
                excerpts("meeting.tasks", notes.tasks)
                excerpts("meeting.highlights", notes.additionalHighlights)
            }
        }
    }

    @ViewBuilder private func excerpts(_ key: String, _ segments: [MeetingSegment]) -> some View {
        if !segments.isEmpty {
            Text(L10n.text(key)).font(.headline).accessibilityAddTraits(.isHeader)
            rows(segments)
        }
    }

    private func rows(_ items: [MeetingSegment]) -> some View {
        LazyVStack(alignment: .leading, spacing: 12) {
            ForEach(items) { item in
                VStack(alignment: .leading, spacing: 4) {
                    HStack(spacing: 7) {
                        Text(MeetingNotes.timestamp(item.startSeconds)).monospacedDigit()
                        Text(L10n.text("meeting.\(item.source.rawValue)"))
                            .fontWeight(.medium)
                            .padding(.horizontal, 6).padding(.vertical, 2)
                            .background(Color.secondary.opacity(0.1), in: Capsule())
                    }.font(.callout).foregroundStyle(.secondary)
                    Text(verbatim: item.text).fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
                }
            }
        }
    }
}
