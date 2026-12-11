import Foundation

struct AudioFileJob: Identifiable {
    enum State: Equatable {
        case queued, reading, recognizing, cancelling, saving, failed(String)

        var isPending: Bool {
            if case .failed = self { return false }
            return true
        }
    }

    let id = UUID()
    let url: URL
    var state = State.queued
}
