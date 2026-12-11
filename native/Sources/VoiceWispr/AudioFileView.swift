import AppKit
import SwiftUI
import UniformTypeIdentifiers
import VoiceWisprCore

struct AudioFileView: View {
    @ObservedObject var model: AppModel
    @State private var actionMessage: LocalizedMessage?

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text(L10n.text("audioFile.description"))
                .fixedSize(horizontal: false, vertical: true)
            if model.swissEnabled {
                Text(L10n.text("audioFile.swiss")).foregroundStyle(.secondary)
            }
            HStack {
                Button(L10n.text("audioFile.choose"), action: chooseFile)
                    .buttonStyle(.borderedProminent)
                    .disabled(model.audioFileBusy)
                if model.audioFileBusy {
                    Button(L10n.text("common.cancel"), action: model.cancelAudioFile)
                }
            }
            if let name = model.audioFileName {
                Text(name).font(.headline).textSelection(.enabled)
            }
            if let message = model.audioFileMessage {
                if model.audioFileBusy {
                    ProgressView(message.text)
                } else {
                    Text(message.text).foregroundStyle(.secondary)
                }
            }
            if !model.audioFileText.isEmpty {
                HStack {
                    Button(L10n.text("common.copy"), action: copyTranscript)
                    Button(L10n.text("audioFile.export"), action: exportTranscript)
                }
                if let actionMessage { Text(actionMessage.text).foregroundStyle(.secondary) }
                VStack(alignment: .leading, spacing: 8) {
                    Text(L10n.text("audioFile.transcript")).font(.headline)
                        .accessibilityAddTraits(.isHeader)
                    Text(model.audioFileText).textSelection(.enabled)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(16)
                .background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
            }
        }
    }

    private func chooseFile() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = AudioFileTranscription.supportedContentTypes
        panel.canChooseDirectories = false
        guard panel.runModal() == .OK, let url = panel.url else { return }
        actionMessage = nil
        model.transcribeAudioFile(url)
    }

    private func copyTranscript() {
        NSPasteboard.general.clearContents()
        let copied = NSPasteboard.general.setString(model.audioFileText, forType: .string)
        actionMessage = .key(copied ? "audioFile.copied" : "audioFile.copyFailed", [])
    }

    private func exportTranscript() {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.plainText]
        panel.nameFieldStringValue = model.audioFileName.map {
            (URL(fileURLWithPath: $0).deletingPathExtension().lastPathComponent) + ".txt"
        } ?? "Transkript.txt"
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            try model.audioFileText.write(to: url, atomically: true, encoding: .utf8)
            actionMessage = .key("audioFile.saved", [])
        } catch {
            actionMessage = .key("audioFile.saveFailed", [])
        }
    }
}
