import SwiftUI
import AppKit
import AVFoundation
import ApplicationServices
import ServiceManagement
import UniformTypeIdentifiers
import VoiceWisprCore

/// Preserve tap order even when main-actor callback tasks are scheduled out of order.
private final class CaptureSampleOffsets: @unchecked Sendable {
    private let lock = NSLock()
    private var next = 0
    func reserve(_ count: Int) -> Int {
        lock.lock(); defer { lock.unlock() }
        let offset = next; next += count; return offset
    }
}

// The experimental visual path shares delivery and dictionary behaviour, but
// never starts AudioCapture, SpeechRuntime or a cloud formatter.
extension AppModel {
    var lipEnabled: Bool { LipReadingRuntime.releaseAvailable && (document.settings.lipReadingEnabled ?? false) }
    var lipLanguage: LipReadingLanguage { LipReadingLanguage(rawValue: document.settings.lipReadingLanguage ?? "en") ?? .english }
    var lipShortcut: Shortcut { document.settings.lipReadingShortcut ?? LipReadingLanguage.defaultShortcut }
    private var lipResources: URL { (Bundle.main.resourceURL ?? Bundle.main.bundleURL).appendingPathComponent("LipReading") }
    private var lipShortcutConflict: Bool {
        ([document.settings.shortcut] + (document.settings.shortcutBindings?.all ?? [])).contains(lipShortcut)
    }
    private func updateLipHotkey() {
        lipHotkey.shortcut = lipShortcut
        lipHotkey.bindings = ShortcutBindings()
        lipHotkey.cancellationEnabled = lipSession && accessibilityGranted && !shortcutCapture
        let available = !audioFileBusy && lipEnabled && lipReady && cameraGranted && accessibilityGranted && !document.settings.paused && !conflict && !lipShortcutConflict && !shortcutCapture
        lipHotkey.enabled = available && (sessionID == nil || (lipSession && state == .recording))
        if available { _ = lipHotkey.install() }
        if lipEnabled && lipShortcutConflict { lipStatus = "Dieses Kürzel wird schon fürs Diktieren verwendet. Bitte wähle ein anderes." }
    }
    func setLipEnabled(_ enabled: Bool) {
        guard !enabled || LipReadingRuntime.releaseAvailable else { lipStatus = LipReadingRuntime.securityNotice; return }
        guard !previewMode else { document.settings.lipReadingEnabled = enabled; return }
        document.settings.lipReadingEnabled = enabled
        if enabled { prepareLipReading() }
        else {
            lipPreparationID = UUID(); lipPreparation?.cancel(); lipPreparing = false; lipInstalling = false; lipReady = false
            if lipSession { cancel() }
            Task { await lipRuntime.cancel(); await lipInstaller.cancel() }
            lipStatus = "Ausgeschaltet"; updateHotkey()
        }
    }
    func setLipLanguage(_ language: LipReadingLanguage) {
        if lipSession { cancel() }
        document.settings.lipReadingLanguage = language.rawValue
        lipReady = false
        if lipEnabled { prepareLipReading() }
    }
    func requestCamera() {
        if AVCaptureDevice.authorizationStatus(for: .video) == .notDetermined {
            AVCaptureDevice.requestAccess(for: .video) { [weak self] _ in Task { @MainActor in self?.refreshPermissions() } }
        } else { NSWorkspace.shared.open(PrivacySettings.destination("Camera")) }
    }
    func prepareLipReading(install: Bool = false) {
        guard LipReadingRuntime.releaseAvailable else { lipStatus = LipReadingRuntime.securityNotice; return }
        guard lipEnabled, !quitting, !previewMode, !lipInstalling else { return }
        let id = UUID(), language = lipLanguage
        lipPreparationID = id; lipPreparation?.cancel(); lipReady = false; lipPreparing = true
        lipInstalling = install; lipStatus = install ? "Laufzeit wird eingerichtet …" : "Modell wird geladen …"
        updateHotkey()
        lipPreparation = Task {
            do {
                try Task.checkCancellation()
                // A model/language switch cannot keep an older worker alive.
                await lipRuntime.cancel()
                if install {
                    try await lipInstaller.install(language: language, root: ModelPaths.support.appendingPathComponent("LipReading"), resources: lipResources) { [weak self] label in
                        Task { @MainActor in if self?.lipPreparationID == id { self?.lipStatus = label } }
                    }
                }
                guard lipPreparationID == id, lipEnabled, !Task.isCancelled else { return }
                try await lipRuntime.prepare(language)
                guard lipPreparationID == id, lipEnabled, !Task.isCancelled else { return }
                lipReady = true
                lipStatus = language.requiresReview ? "Deutsch · Forschungsmodell geladen" : "Englisch · Bereit zum Lippenlesen"
            } catch is CancellationError {} catch {
                if lipPreparationID == id { lipStatus = error.localizedDescription; lipReady = false }
            }
            if lipPreparationID == id { lipPreparing = false; lipInstalling = false; updateHotkey() }
        }
    }
    func startLipReading() {
        guard !quitting, !audioFileBusy, !previewMode, sessionID == nil, lipEnabled, lipReady,
              cameraGranted, accessibilityGranted, !document.settings.paused, !conflict, !lipShortcutConflict else { return }
        let id = UUID(); sessionID = id; lipSession = true
        closeRecovery(); quietDeliveryFeedback = false; errorMessage = nil; originalRequested = false
        practiceSession = false; inputFocusRecovery = InputFocusRecovery.capture(); focus = FocusSnapshot.capture(); pill?.position()
        let style = document.settings.style(for: focus?.bundleID)
        historyContext = HistoryCaptureContext(date: Date(), style: style, bundleID: focus?.bundleID,
            appName: focus.flatMap { NSRunningApplication(processIdentifier: $0.pid)?.localizedName }, enabled: historyEnabled)
        state = .recording; status = "Lautlos sprechen · Kamera wird gestartet …"
        elapsed = 0; level = 0; captureReady = false; startedAt = ProcessInfo.processInfo.systemUptime
        updateHotkey()
        operation = Task {
            do {
                try await camera.start(sessionID: id, onError: { [weak self] message in
                    Task { @MainActor in
                        guard let self, self.sessionID == id else { return }
                        self.fail(message, title: "Kamera prüfen")
                    }
                }, onLimit: { [weak self] in Task { @MainActor in guard let self, self.sessionID == id else { return }; self.stop() } })
                guard sessionID == id, state == .recording else { return }
                captureReady = true; startedAt = ProcessInfo.processInfo.systemUptime
                status = "Lautlos sprechen · höchstens 30 Sekunden"
                clock = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in
                    Task { @MainActor in
                        guard let self, self.sessionID == id, self.state == .recording else { return }
                        self.elapsed = ProcessInfo.processInfo.systemUptime - self.startedAt
                        if self.elapsed >= 30 { self.stop() }
                    }
                }
            } catch is CancellationError {
                // A normal release can invalidate a camera start still queued by
                // AVFoundation. Stop owns that session; it is not a camera fault.
            } catch {
                if sessionID == id, state == .recording { fail(error.localizedDescription, title: "Kamera prüfen") }
            }
        }
    }
    private func stopLipReading(_ id: UUID) {
        captureReady = false; clock?.invalidate(); clock = nil
        state = .processing; status = "Lippen werden gelesen …"; updateHotkey()
        let initialization = operation, duration = elapsed, language = lipLanguage
        let style = document.settings.style(for: focus?.bundleID), dictionary = document.dictionary
        operation = Task {
            // Stop invalidates capture immediately, including a pending start.
            let frames = await camera.stop(sessionID: id)
            await initialization?.value
            guard sessionID == id, !Task.isCancelled else { return }
            guard frames.count >= 8 else {
                // Keep the warm model for the next attempt. A tap/release during
                // startup has no video to recognize and must not open an error.
                sessionID = nil; focus = nil; historyContext = nil; lipSession = false
                lipHotkey.reset(); lipHotkey.cancellationEnabled = false
                operation = nil; state = .paused; level = 0
                lipStatus = "Aufnahme zu kurz. Halte das Lippenlesen-Kürzel beim lautlosen Sprechen gedrückt."
                updateHotkey(); return
            }
            do {
                let original = try await lipRuntime.transcribe(frames, session: id)
                guard sessionID == id, !Task.isCancelled else { return }
                let matcher = DictionaryMatcher(dictionary)
                let replaced = matcher.replace(in: original)
                var text = replaced, fallback = false
                if style != .original && !originalRequested {
                    status = "Text wird lokal optimiert …"
                    do {
                        try await formatter.prepare()
                        text = try await formatter.format(replaced, style: style, context: "", vocabulary: matcher.topVocabulary(in: replaced))
                    } catch is CancellationError { throw CancellationError() }
                    catch { fallback = true }
                }
                guard sessionID == id, !Task.isCancelled else { return }
                if originalRequested { text = replaced; fallback = false }
                let result = DictationResult(id: id, text: text, original: original, usedFallback: fallback, duration: duration)
                results.insert(result, at: 0); results = Array(results.prefix(5))
                let outcome: DeliveryOutcome
                if language.requiresReview {
                    outcome = DeliveryOutcome(.notAttempted, reason: "Deutsche Forschungs-Beta: Prüfe den Text vor dem Einfügen. Die Erkennung ist noch ungenau.")
                } else if conflict {
                    outcome = DeliveryOutcome(.notAttempted, reason: "Wispr Flow ist wieder gestartet. Der Text bleibt verfügbar.")
                } else {
                    outcome = await DeliveryCoordinator().deliver(text: text, to: focus, allowClipboard: document.settings.usesClipboardForInsertion, recovery: inputFocusRecovery)
                }
                guard sessionID == id, !Task.isCancelled else { return }
                if let context = historyContext { recordHistory(result, context: context, delivery: outcome.status) }
                sessionID = nil; focus = nil; historyContext = nil; lipSession = false; lipHotkey.reset()
                lipHotkey.cancellationEnabled = false; hotkey.cancellationEnabled = false
                presentDelivery(outcome, result: result); updateHotkey()
            } catch is CancellationError {} catch {
                if sessionID == id { fail(error.localizedDescription, title: "Lippenlesen nicht möglich") }
            }
        }
    }
}

private struct NoSpeechDetected: LocalizedError { let errorDescription: String? }

@MainActor final class AppModel: NSObject, ObservableObject, NSWindowDelegate, NSApplicationDelegate {
    let reports = ErrorReportController()
    @Published var document = ExportDocument() { didSet {
        if !loading, !previewMode, swissEnabled, document.settings.swissNeedsFormatter != oldValue.settings.swissNeedsFormatter {
            speechProfileNeedsPreparation = true
        }
        scheduleSave(); updateHotkey()
        if document.settings.menuBarOnly != oldValue.settings.menuBarOnly { updateActivationPolicy() }
    } }
    @Published var state: PillState = .loading { didSet { updatePillVisibility(); updateStatusItem(); if state != oldValue { announceState() } } }
    @Published private var statusMessage: LocalizedMessage = .key("status.starting", [])
    private var preparationStatusMessage: LocalizedMessage = .key("status.starting", [])
    var status: String {
        get { statusMessage.text }
        set {
            statusMessage = L10n.message(newValue)
            statusRevision &+= 1
            updateStatusItem()
        }
    }
    /// A new feedback generation invalidates old timers, independent of translation.
    private var statusRevision: UInt64 = 0
    @Published var level: Float = 0
    @Published private(set) var spectrumLevels = [Float](repeating: 0, count: AudioSpectrumMeter.bandCount)
    private var spectrumMeter = AudioSpectrumMeter()
    @Published var captureReady = false
    /// Start request to the first normalized microphone block, not keydown or UI rendering.
    @Published var captureStartupMilliseconds: Double?
    /// Stable UI state for a delayed recording pipeline; views must not parse
    /// the localized status string.
    @Published private(set) var recordingDelayed = false
    @Published var elapsed: TimeInterval = 0
    @Published var results: [DictationResult] = []
    @Published private(set) var pendingDictationCount = 0
    @Published private(set) var dictationQueueFailures = 0
    @Published private(set) var queuedDrafts: [DictationResult] = []
    private var dictationQueue = DictationQueue()
    private var dictationJobs: [UUID: QueuedCaptureJob] = [:]
    private var queuedCapture: QueuedCaptureJob?
    private var dictationQueueTask: Task<Void, Never>?
    private var queuedDeliveryTask: Task<DeliveryOutcome, Never>?
    private var dictationQueueGeneration = UUID()
    private var queuedInsertionAnchor: FocusSnapshot?
    var hasQueuedWork: Bool { !dictationQueue.entries.isEmpty }
    var queuedCombinedText: String { queuedDrafts.map(\.text).joined(separator: "\n\n") }

    @Published var practiceFeedback = PracticeFeedback()
    @Published private var recoveryReasonMessage: LocalizedMessage = L10n.message("")
    var recoveryReason: String {
        get { recoveryReasonMessage.text }
        set { recoveryReasonMessage = L10n.message(newValue) }
    }
    @Published var recoverySelection: UUID?
    enum RecoveryClipboardState: String { case empty, copied, restored, unavailable, failed, changed, preserved, restoreFailed }
    @Published private var recoveryClipboardState: RecoveryClipboardState = .empty
    var recoveryClipboardStatus: String { recoveryClipboardState == .empty ? "" : L10n.text("recovery.clipboard.\(recoveryClipboardState.rawValue)") }
    @Published var recoveryCanUndo = false
    @Published var recoveryTransient = false
    @Published var recoveryTextHeight: CGFloat = 44
    @Published var recoveryCountdownRemaining: TimeInterval = 5
    @Published var recoveryCountdownPaused = false
    /// A failed attempt must not masquerade as, or copy, a previous result.
    @Published private var recoveryFailureTitleMessage: LocalizedMessage?
    var recoveryFailureTitle: String? {
        get { recoveryFailureTitleMessage?.text }
        set { recoveryFailureTitleMessage = newValue.map { L10n.message($0) } }
    }
    private var recoveryCopiedID: UUID?
    private var recoveryClipboard = ClipboardRecovery()
    private var recoveryTimer: Timer?
    private var recoveryCountdown: FeedbackCountdown?
    private var recoveryHovered = false
    @Published var downloadFraction: Double = 0
    @Published private var downloadLabelMessage: LocalizedMessage = L10n.message("")
    var downloadLabel: String {
        get { downloadLabelMessage.text }
        set { downloadLabelMessage = L10n.message(newValue) }
    }
    @Published var downloading = false
    @Published var preparing = false
    @Published var modelsReady = false
    @Published var baseModelsReady = false
    @Published private(set) var swissReady = false
    @Published private(set) var swissModelInstalled = false
    @Published private(set) var swissDownloading = false
    @Published private(set) var swissNeedsBaseModels = false
    @Published private(set) var swissDownloadFraction = 0.0
    @Published private var swissStatusMessage: LocalizedMessage = .key("swiss.modelRequired", [])
    var swissStatus: String { swissStatusMessage.text }
    var swissEnabled: Bool { document.settings.usesSwissGerman }
    var canChangeSpeechProfile: Bool { !audioFileBusy && !loading && !preparing && !downloading && sessionID == nil && !hasQueuedWork && !lipPreparing && !lipSession && !quitting }
    @Published private var fileQueueBusy = false
    let meeting = MeetingSession()
    var audioFileBusy: Bool { fileQueueBusy || meeting.busy }
    var meetingAvailable: Bool {
        canChangeSpeechProfile && !importing && !swissDownloading && !switchingWispr &&
        !shortcutCapture && !updates.installingUpdate && (swissEnabled ? swissReady : baseModelsReady)
    }
    func startMeeting(file: URL? = nil, source: MeetingAudioSource? = nil, consent: Bool = false) {
        guard meetingAvailable, !previewMode else { return }
        if file == nil {
            guard consent, AVCaptureDevice.authorizationStatus(for: .audio) == .authorized else { refreshPermissions(); return }
        }
        let route = DictationProcessingRoute(settings: document.settings, style: .original)
        let recognizer: any SpeechTranscribing & SpeechSessionReconciling = route.usesSwissGerman ? swissSpeech : speech
        meeting.begin(file: file, source: source, consent: consent, speech: recognizer, languages: route.languages)
    }
    @Published private(set) var audioFileJobs: [AudioFileJob] = []
    @Published private(set) var audioFileResults: [AudioFileHistoryEntry] = []
    @Published private(set) var audioFileMessage: LocalizedMessage?
    private let audioFileHistoryStore = AudioFileHistoryStore(file: ModelPaths.support.appendingPathComponent("audio-file-history.json"))
    private var audioFileTask: Task<Void, Never>?

    @discardableResult
    func enqueueAudioFiles(_ urls: [URL]) -> Bool {
        guard !meeting.busy, sessionID == nil, !hasQueuedWork else {
            audioFileMessage = .key("audioFile.waitForDictation", [])
            return false
        }
        guard audioFileBusy || (canChangeSpeechProfile && (swissEnabled ? swissReady : baseModelsReady)) else {
            audioFileMessage = .key("audioFile.modelsRequired", [])
            return false
        }
        let waiting = audioFileJobs.filter { $0.state.isPending }.map(\.url)
        let added = AudioFileSelection.queueAdditions(urls, pending: waiting).map { AudioFileJob(url: $0) }
        audioFileMessage = added.count == urls.count ? nil : .key("audioFile.skipped", [])
        audioFileJobs.append(contentsOf: added)
        if !audioFileBusy { startAudioFileQueue() }
        return !added.isEmpty
    }

    func cancelAudioFile(_ id: UUID) {
        guard let job = audioFileJobs.first(where: { $0.id == id }) else { return }
        switch job.state {
        case .queued, .failed:
            audioFileJobs.removeAll { $0.id == id }
        case .reading, .recognizing:
            setAudioFileState(id, .cancelling)
            audioFileTask?.cancel()
        case .cancelling, .saving:
            break
        }
    }

    func removeAudioFileResult(_ id: UUID) {
        Task {
            do {
                if !isUIPreview { try await audioFileHistoryStore.remove(id) }
                audioFileResults.removeAll { $0.id == id }
            } catch {
                audioFileMessage = .key("audioFile.historyRemoveFailed", [])
            }
        }
    }

    private func startAudioFileQueue() {
        guard !quitting, let job = audioFileJobs.first(where: { $0.state == .queued }) else {
            fileQueueBusy = false
            audioFileTask = nil
            updateHotkey()
            return
        }
        let route = DictationProcessingRoute(settings: document.settings, style: .original)
        let recognizer: any SpeechTranscribing & SpeechSessionReconciling = route.usesSwissGerman ? swissSpeech : speech
        let historyAtStart = historyEnabled
        fileQueueBusy = true
        setAudioFileState(job.id, .reading)
        updateHotkey()
        audioFileTask = Task { [weak self] in
            guard let self else { return }
            defer { startAudioFileQueue() }
            do {
                let bookmark = try? job.url.bookmarkData(options: .minimalBookmark)
                let result = try await AudioFileTranscription.transcribe(job.url, using: recognizer, languages: route.languages) { [weak self] in
                    if !Task.isCancelled { await self?.setAudioFileState(job.id, .recognizing) }
                }
                try Task.checkCancellation()
                let entry = AudioFileHistoryEntry(id: job.id, name: job.url.lastPathComponent, text: result, originalBookmark: bookmark)
                if historyAtStart, historyEnabled, !isUIPreview {
                    setAudioFileState(job.id, .saving)
                    do { try await audioFileHistoryStore.insert(entry) }
                    catch { audioFileMessage = .key("audioFile.historySaveFailed", []) }
                }
                audioFileResults.insert(entry, at: 0)
                audioFileJobs.removeAll { $0.id == job.id }
            } catch is CancellationError {
                audioFileJobs.removeAll { $0.id == job.id }
            } catch {
                let key: String
                switch error {
                case AudioFileTranscription.Failure.unreadable: key = "audioFile.unreadable"
                case AudioFileTranscription.Failure.tooLong: key = "audioFile.tooLong"
                case AudioFileTranscription.Failure.noSpeech: key = "audioFile.noSpeech"
                default: key = "audioFile.failed"
                }
                setAudioFileState(job.id, .failed(key))
            }
        }
    }

    private func setAudioFileState(_ id: UUID, _ next: AudioFileJob.State) {
        guard let index = audioFileJobs.firstIndex(where: { $0.id == id }) else { return }
        if audioFileJobs[index].state == .cancelling && next == .recognizing { return }
        audioFileJobs[index].state = next
    }
    private let swissDownloader = ModelDownloader()
    private let swissSpeech = SwissGermanSpeechRuntime()
    private var swissDownloadTask: Task<Void, Never>?
    private var swissDownloadID = UUID()
    private var speechPreparationID = UUID()
    private var speechProfileNeedsPreparation = false
    @Published var microphoneGranted = false
    @Published var accessibilityGranted = false
    @Published var cameraGranted = false
    @Published var lipReady = false
    @Published var lipPreparing = false
    @Published var lipInstalling = false
    @Published var lipSession = false
    @Published private var lipStatusMessage: LocalizedMessage = L10n.message("Noch nicht eingerichtet")
    var lipStatus: String {
        get { lipStatusMessage.text }
        set { lipStatusMessage = L10n.message(newValue) }
    }
    private let camera = CameraCapture()
    private let lipHotkey = GlobalHotkey()
    private let lipInstaller = LipReadingInstaller()
    private lazy var lipRuntime = LipReadingRuntime(resources: lipResources)
    private var lipPreparation: Task<Void, Never>?
    private var lipPreparationID = UUID()
    @Published var wisprRunning = false
    @Published var wisprInstalled = false
    @Published var importPreview = ImportPreview()
    @Published var importPreviewLoaded = false
    @Published var importRefreshing = false
    @Published var importing = false
    @Published private var importReceiptMessage: LocalizedMessage = L10n.message("")
    var importReceipt: String {
        get { importReceiptMessage.text }
        set { importReceiptMessage = L10n.message(newValue) }
    }
    @Published var importFailed = false
    @Published var importRevision = 0
    @Published private var switchReceiptMessage: LocalizedMessage = L10n.message("")
    var switchReceipt: String {
        get { switchReceiptMessage.text }
        set { switchReceiptMessage = L10n.message(newValue) }
    }
    @Published var switchingWispr = false
    @Published private var errorMessageMessage: LocalizedMessage?
    var errorMessage: String? {
        get { errorMessageMessage?.text }
        set { errorMessageMessage = newValue.map { L10n.message($0) } }
    }
    var practiceComplete: Bool { document.settings.practiceCompleted ?? document.settings.onboardingComplete }
    @Published var loginEnabled = SMAppService.mainApp.status == .enabled
    @Published var canUndoImport = false
    @Published var shortcutCapture = false { didSet { updateHotkey() } }
    @Published var settingsNavigation: SettingsNavigation?
    let updates = AppUpdateController()
    @Published var historyEntries: [HistoryEntry] = []
    @Published var latestHistory: [HistoryEntry] = []
    @Published var historyTotal = 0
    @Published var historyStatistics = HistoryStatistics()
    @Published var allHistoryStatistics = HistoryStatistics()
    @Published var historyLoading = false
    @Published private var historyErrorMessage: LocalizedMessage?
    var historyError: String? {
        get { historyErrorMessage?.text }
        set { historyErrorMessage = newValue.map { L10n.message($0) } }
    }
    @Published private var historySaveErrorMessage: LocalizedMessage?
    var historySaveError: String? {
        get { historySaveErrorMessage?.text }
        set { historySaveErrorMessage = newValue.map { L10n.message($0) } }
    }
    @Published var historyQuery = ""
    @Published var historyCollection: HistoryCollection = .all
    @Published var historyPeriod: HistoryPeriod = .all
    @Published var historyCopyID: UUID?
    @Published private var historyNoticeMessage: LocalizedMessage = L10n.message("")
    var historyNotice: String {
        get { historyNoticeMessage.text }
        set { historyNoticeMessage = L10n.message(newValue) }
    }
    var historyStore = HistoryStore(url: ModelPaths.support.appendingPathComponent("history.sqlite"))
    var historyRequestID = UUID()
    var historyReadTask: Task<Void, Never>?
    var historyWriteTask: Task<Void, Never>?
    private var historyContext: HistoryCaptureContext?
    let store = SettingsStore(url: ModelPaths.support.appendingPathComponent("settings.json"))
    let downloader = ModelDownloader()
    let speech = SpeechRuntime(modelDirectory: ModelPaths.speech)
    let formatter = LocalFormatter(modelURL: ModelPaths.formatter)
    let capture = AudioCapture()
    private let mediaPlayback = MediaPlaybackPause()
    let hotkey = GlobalHotkey()
    private var pipeline: ProcessingPipeline?
    private var focus: FocusSnapshot?
    private var inputFocusRecovery: InputFocusRecovery?
    private var sessionID: UUID?
    private var deliveryFeedbackID: UUID?
    private var quietDeliveryFeedback = false
    private var operation: Task<Void, Never>?
    private var appendTask: Task<Void, Never>?
    private var acceptedSamples = 0
    private var pendingSamples: [Int: [Float]] = [:]
    private var practiceSession = false
    private var practiceError = false
    private var practiceStopper = PracticeSession()
    private var originalRequested = false
    private var saveTask: Task<Void, Never>?
    private var downloadTask: Task<Void, Never>?
    private var clock: Timer?
    private var startedAt: TimeInterval = 0
    private var refreshClock: Timer?
    private var pill: PillWindow?
    private var settingsWindow: NSWindow?
    private var settingsOpen = false
    private var recoveryWindow: NSPanel?
    private var statusItem: NSStatusItem?
    private var pauseMenuItem: NSMenuItem?
    private var wisprMenuItem: NSMenuItem?
    private var statusSymbol = "waveform"
    private var sleepInterrupted = false
    private var memoryPressure: DispatchSourceMemoryPressure?
    private var loading = true
    private var quitting = false
    private var shutdownComplete = false
    private var previewMode = false
    #if DEBUG
    var historyPreviewEntries: [HistoryEntry] = []
    private var practiceFixture: [Float]?
    private var recoveryPreviewBoard: NSPasteboard?
    private var recoveryPreviewStarted: TimeInterval = 0
    private var recoveryPreviewGeneralCount = 0
    #endif
    var isUIPreview: Bool { previewMode }
    var practiceAudioSource: String? {
        #if DEBUG
        guard previewMode, CommandLine.arguments.contains("--preview-ui=practice") else { return nil }
        guard let path = CommandLine.arguments.first(where: { $0.hasPrefix("--practice-fixture=") })?.dropFirst("--practice-fixture=".count) else { return L10n.text("practice.noFixture") }
        let name = URL(fileURLWithPath: String(path)).lastPathComponent
        let code = name.split(separator: "-").first.map(String.init) ?? ""
        let language = ["de": "Deutsch", "en": "Englisch"][code]
        return language.map { "\($0) · \(name)" } ?? name
        #else
        return nil
        #endif
    }
    // A failed cached preview must not lock the user out of a fresh transactional import.
    var canImportWispr: Bool { !meeting.busy && !previewMode && !loading && importPreviewLoaded && !importRefreshing && !importing }
    var acceptsDictationGesture: Bool {
        state == .ready || state == .recording || state == .success || (state == .processing && hasQueuedWork && sessionID == nil) || (state == .error && sessionID == nil)
    }

    var pillLabel: String { state == .ready ? document.settings.shortcut.spokenLabel : status }
    var durationLabel: String { String(format: "%02d:%02d", Int(elapsed) / 60, Int(elapsed) % 60) }
    var conflict: Bool {
        guard wisprRunning else { return false }
        let current = [document.settings.shortcut] + (document.settings.shortcutBindings?.all ?? [])
        let imported = importPreview.shortcut.map { [$0] } ?? []
        return document.settings.importedWisprShortcut || current.contains { imported.contains($0) || importPreview.shortcutBindings.all.contains($0) }
    }
    var canCompleteSetup: Bool { PracticeSession.canFinish(modelsReady: modelsReady, microphoneGranted: microphoneGranted, accessibilityGranted: accessibilityGranted, practiceComplete: practiceComplete) }
    /// The first setup step that still needs the user, or nil when dictation can start.
    var pendingSetupStep: SetupStep? {
        if !modelsReady && !downloading && !preparing { return .models }
        if !microphoneGranted || !accessibilityGranted { return .permissions }
        if !modelsReady || !practiceComplete { return .practice }
        if conflict { return .switchover }
        return nil
    }
    func setupStepDone(_ step: SetupStep) -> Bool {
        switch step {
        case .models: modelsReady
        case .wispr: !wisprInstalled || canUndoImport || importRevision > 0
        case .language: !document.settings.languages.isEmpty
        case .permissions: microphoneGranted && accessibilityGranted
        case .practice: practiceComplete
        case .switchover: !wisprRunning
        }
    }

    func launch(preview: String? = nil) {
        previewMode = preview != nil
        meeting.phaseChanged = { [weak self] in
            self?.objectWillChange.send()
            self?.updateHotkey()
        }
        pill = PillWindow(model: self)
        #if DEBUG
        // Opt-in, content-free AppKit readback. Computer Use can reopen an app
        // when inspecting it with no windows, masking a successful close.
        if CommandLine.arguments.contains("--trace-pill-visibility") {
            var lastTrace = Data()
            Timer.scheduledTimer(withTimeInterval: 0.25, repeats: true) { [weak self] _ in
                Task { @MainActor in
                    guard let self else { return }
                    let snapshot: [String: Any] = ["state": self.state.rawValue,
                        "pillVisible": self.pill?.panel.isVisible == true,
                        "settingsVisible": self.settingsWindow?.isVisible == true,
                        "settingsOpen": self.settingsOpen, "appActive": NSApp.isActive]
                    guard let trace = try? JSONSerialization.data(withJSONObject: snapshot, options: [.sortedKeys]), trace != lastTrace else { return }
                    lastTrace = trace
                    FileHandle.standardOutput.write(Data("PILL_VISIBILITY ".utf8) + trace + Data("\n".utf8))
                }
            }
        }
        #endif
        makeMenu()
        updatePillVisibility()
        interfaceLanguageObserver = NotificationCenter.default.addObserver(forName: InterfaceLanguageStore.didChangeNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.interfaceLanguageChanged() }
        }
        reports.start(preview: previewMode)
        updates.busy = { [weak self] in
            guard let self else { return true }
            return UpdatePolicy.busy(recording: self.state == .recording,
                processing: self.state == .processing || self.hasQueuedWork || self.audioFileBusy || self.meeting.unsaved,
                setup: self.loading || self.downloading || self.swissDownloading || self.preparing || self.importing || self.switchingWispr || self.lipPreparing || self.lipInstalling || !self.document.settings.onboardingComplete)
        }
        if !previewMode { updates.start() }
        hotkey.onGesture = { [weak self] gesture in switch gesture { case .start: self?.start(); case .stop: self?.stop(); case .cancel: self?.cancel(); case .handsFree: break; case .copyLast: if self?.results.isEmpty == false { self?.copyResult(at: 0) }; case .pasteLast: self?.pasteLastResult() } }
        hotkey.onFailure = { [weak self] message in guard let self else { return }; if self.sessionID != nil { self.cancel() }; self.status = message; self.state = .error; self.resetErrorSoon() }
        lipHotkey.onGesture = { [weak self] gesture in
            switch gesture { case .start: self?.startLipReading(); case .stop: self?.stop(); case .cancel: self?.cancel(); default: break }
        }
        lipHotkey.onFailure = { [weak self] message in self?.lipStatus = message }
        if let preview {
            updateActivationPolicy()
            #if DEBUG
            if ["overview", "meetings", "history", "statistics", "dictionary", "updates", "beta", "help"].contains(preview) {
                loadHistoryPreview(empty: CommandLine.arguments.contains("--preview-empty"))
                document.settings.onboardingComplete = true; modelsReady = true; baseModelsReady = true; microphoneGranted = true; accessibilityGranted = true
                if preview == "beta", let swissPreview = CommandLine.arguments.first(where: { $0.hasPrefix("--preview-swiss=") })?.split(separator: "=").last {
                    document.settings.swissGermanEnabled = true
                    swissModelInstalled = swissPreview == "ready" || swissPreview == "error"
                    swissReady = swissPreview == "ready"; modelsReady = swissReady
                    swissNeedsBaseModels = swissPreview == "base"
                    swissDownloading = swissPreview == "downloading"; swissDownloadFraction = 0.48
                    swissStatusMessage = .key(swissPreview == "ready" ? "swiss.ready" : swissPreview == "downloading" ? "swiss.downloading" : swissPreview == "error" ? "swiss.prepareFailed" : swissPreview == "base" ? "swiss.baseRequired" : "swiss.modelRequired", [])
                }
                settingsNavigation = SettingsNavigation(section: SettingsSection.allCases.first { $0.previewName == preview } ?? .overview, setupStep: nil)
                showSettings()
            }
            #endif
            loading = false; state = PillState(rawValue: preview) ?? .ready
            status = state == .loading ? preparationStatusMessage.text : state == .processing ? "Text wird aufbereitet …" : state == .error ? "Einfügen prüfen" : state == .success ? "Eingefügt" : state == .paused ? "Pausiert" : "Bereit"
            level = 0.65; elapsed = 24
            if state == .error { results = [.init(id: UUID(), text: "Vielen Dank für die Rückmeldung.\n\nDer Entwurf wird morgen geprüft.", original: "", usedFallback: false, duration: 24)]; recoveryReason = "Das Textfeld hat sich geändert. Prüfe das Ziel und kopiere deinen Text."; showRecovery() }
            if preview == "settings" { showSettings() }
            #if DEBUG
            if preview == "dictation-layout" {
                // Isolated layout fixture. No model, microphone, event tap or stored user data.
                document.settings.onboardingComplete = true; document.settings.practiceCompleted = true
                document.settings.languages = ["de", "en"]
                document.settings.shortcut = Shortcut(keyCode: nil, modifiers: (1 << 17) | (1 << 18))
                var bindings = ShortcutBindings()
                bindings.handsFree = [Shortcut(keyCode: 49, modifiers: 1 << 23)]
                bindings.cancel = [Shortcut(keyCode: 53, modifiers: 0)]
                bindings.copyLast = [Shortcut(keyCode: 8, modifiers: (1 << 18) | (1 << 20))]
                bindings.pasteLast = [Shortcut(keyCode: 9, modifiers: (1 << 18) | (1 << 20))]
                document.settings.shortcutBindings = bindings
                modelsReady = true; baseModelsReady = true; microphoneGranted = true; accessibilityGranted = true
                state = .ready; status = "Bereit zum Diktieren"
                settingsNavigation = SettingsNavigation(section: .dictation, setupStep: nil)
                showSettings()
            }
            if preview == "clipboard" {
                // A named pasteboard proves the real copy/undo UI without
                // reading, changing, or persisting the user's clipboard.
                recoveryPreviewGeneralCount = NSPasteboard.general.changeCount
                let board = NSPasteboard.withUniqueName(); recoveryPreviewBoard = board
                let original = NSPasteboardItem(); original.setString("Vorheriger Testinhalt", forType: .string); original.setString("<b>Vorheriger Testinhalt</b>", forType: .html)
                board.writeObjects([original]); recoveryClipboard = ClipboardRecovery(board: board)
                var text = "Vielen Dank für die Rückmeldung.\n\nDer Entwurf wird morgen geprüft."
                if CommandLine.arguments.contains("--preview-long") { text = Array(repeating: text, count: 100).joined(separator: "\n\n") }
                results = [.init(id: UUID(), text: text, original: "", usedFallback: false, duration: 24)]
                if CommandLine.arguments.contains("--preview-history") { results.append(.init(id: UUID(), text: "Dies ist ein früheres Diktat.", original: "", usedFallback: false, duration: 10)) }
                recoveryReason = "Das Textfeld hat sich geändert. Prüfe das Zielfeld."
                state = .error; status = "Text verfügbar"; recoveryPreviewStarted = ProcessInfo.processInfo.systemUptime
                showRecovery(autoCopy: !CommandLine.arguments.contains("--preview-history"), activate: false)
                traceRecoveryPreview("shown")
            }
            if preview == "recording-error" {
                recoveryPreviewGeneralCount = NSPasteboard.general.changeCount
                let board = NSPasteboard.withUniqueName(); recoveryPreviewBoard = board
                let original = NSPasteboardItem(); original.setString("Vorheriger Testinhalt", forType: .string); original.setString("<b>Vorheriger Testinhalt</b>", forType: .html)
                board.writeObjects([original]); recoveryClipboard = ClipboardRecovery(board: board)
                if CommandLine.arguments.contains("--preview-history") {
                    results = [.init(id: UUID(), text: "Dies ist ein früheres Diktat.", original: "", usedFallback: false, duration: 10)]
                }
                recoveryPreviewStarted = ProcessInfo.processInfo.systemUptime
                fail(SpeechInputError.tooShort.localizedDescription, title: "Audio zu kurz")
                traceRecoveryPreview("shown")
            }
            if preview == "continuity" {
                // Real keyboard delivery to the real state machine, no audio,
                // models, persisted settings, or user pasteboard writes.
                recoveryPreviewGeneralCount = NSPasteboard.general.changeCount
                let board = NSPasteboard.withUniqueName(); recoveryPreviewBoard = board
                recoveryPreviewStarted = ProcessInfo.processInfo.systemUptime
                document.settings.shortcut = Shortcut(keyCode: 49, modifiers: (1 << 17) | (1 << 18) | (1 << 19))
                document.settings.shortcutBindings = ShortcutBindings()
                modelsReady = true; baseModelsReady = true; microphoneGranted = true; accessibilityGranted = AXIsProcessTrusted()
                state = .error; results = [.init(id: UUID(), text: "Öffentlicher Prüftext.", original: "", usedFallback: false, duration: 3)]
                recoveryReason = "Kürzelprüfung ohne Mikrofon: Control + Option + Shift + Leertaste."
                showRecovery(activate: false)
                hotkey.shortcut = document.settings.shortcut
                hotkey.bindings = document.settings.shortcutBindings ?? ShortcutBindings()
                hotkey.enabled = accessibilityGranted && acceptsDictationGesture
                _ = hotkey.install()
                traceRecoveryPreview("waiting-for-shortcut")
            }
            if preview == "practice" { loadPracticeFixture() }
            // Exercise live language changes while a modal editor is open.
            // Preview preferences are isolated; this never touches user data.
            for argument in CommandLine.arguments where argument.hasPrefix("--preview-language-switch=") {
                let parts = argument.dropFirst("--preview-language-switch=".count).split(separator: ":")
                guard parts.count == 2, let language = InterfaceLanguage(rawValue: String(parts[0])),
                      let seconds = Double(parts[1]), seconds >= 2, seconds <= 120 else { continue }
                Task { @MainActor in
                    try? await Task.sleep(for: .seconds(seconds))
                    do { try InterfaceLanguageStore.shared.setChoice(language); print("UI_LANGUAGE_PREVIEW \(language.rawValue)") }
                    catch { print("UI_LANGUAGE_PREVIEW_SAVE_FAILED") }
                }
            }
            if preview == "error", CommandLine.arguments.contains("--test-delivery") {
                // Public preview text only. Exercise actual delivery through
                // the nonactivating Pill without audio or persisted settings.
                updatePillVisibility()
                print("DELIVERY_TEST_ACCESSIBILITY \(AXIsProcessTrusted())")
                fflush(stdout)
            }
            #endif
            return
        }
        Task {
            do {
                document = try await store.load()
                if document.settings.cloudEnabled {
                    if let endpoint = URL(string: document.settings.cloudEndpoint), (try? CloudRecipient.isApproved(endpoint)) == true {} else { document.settings.cloudEnabled = false }
                }
            } catch {
                // Loading an existing profile failed: never apply the new
                // installation default to an unknown previous privacy choice.
                document.settings.clipboardCompatibility = false
                document.settings.historyEnabled = false
                errorMessage = "Einstellungen konnten nicht geladen werden: \(error.localizedDescription)"
                reports.record(component: .settings, code: .settingsLoadFailed)
            }
            do { audioFileResults = try await audioFileHistoryStore.entries() }
            catch { audioFileMessage = .key("audioFile.historyLoadFailed", []) }
            updateActivationPolicy()
            loading = false; preparing = true
            preparationStatusMessage = .key("status.modelsChecking", [])
            wisprInstalled = WisprSwitch.installedURL != nil
            refreshImportPreview()
            canUndoImport = FileManager.default.fileExists(atPath: ModelPaths.support.appendingPathComponent("wispr-import-undo.json").path)
            refreshPermissions()
            settingsNavigation = SettingsNavigation(section: document.settings.onboardingComplete ? .overview : .setup, setupStep: nil)
            refreshHistory()
            if !document.settings.onboardingComplete { showSettings() }
            let installed = (try? await downloader.installed()) == true
            preparing = false
            baseModelsReady = installed
            if installed || swissEnabled { await prepareModels() }
            if lipEnabled { prepareLipReading() }
            updateHotkey()
        }
        refreshClock = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in Task { @MainActor in self?.refreshPermissions() } }
        // About 3 GB stay resident otherwise. Free the formatter under pressure; the next dictation reloads it.
        let pressure = DispatchSource.makeMemoryPressureSource(eventMask: [.warning, .critical], queue: .main)
        pressure.setEventHandler { [weak self] in MainActor.assumeIsolated { guard let self, self.sessionID == nil, !self.hasQueuedWork else { return }; Task { await self.formatter.unload() } } }
        pressure.resume(); memoryPressure = pressure
        NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.willSleepNotification, object: nil, queue: .main) { [weak self] _ in Task { @MainActor in self?.prepareForSleep() } }
        NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { [weak self] _ in Task { @MainActor in self?.updateHotkey() } }
        // Let Electron/Chromium apps build their text-field accessibility before the first dictation.
        NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.didActivateApplicationNotification, object: nil, queue: .main) { note in
            let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
            Task { @MainActor in WebAccessibility.enable(for: app) }
        }
        NotificationCenter.default.addObserver(forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main) { [weak self] _ in Task { @MainActor in self?.pill?.position() } }
    }
    private func updateActivationPolicy() {
        let policy: NSApplication.ActivationPolicy = document.settings.menuBarOnly == true ? .accessory : .regular
        if NSApp.activationPolicy() != policy { NSApp.setActivationPolicy(policy) }
        makeMenu()
    }
    private var interfaceLanguageObserver: NSObjectProtocol?
    private func interfaceLanguageChanged() {
        objectWillChange.send()
        makeMenu()
        settingsWindow?.title = previewMode ? L10n.text("window.preview") : "AInauten Voice"
        recoveryWindow?.title = L10n.text("window.result")
        if recoveryWindow?.isVisible == true { sizeRecovery() }
    }
    private func makeMenu() {
        let mainMenu = NSMenu(), appMenu = NSMenu(), appItem = NSMenuItem()
        let settingsItem = NSMenuItem(title: L10n.text("menu.settings"), action: #selector(openSettings), keyEquivalent: ",")
        settingsItem.target = self; appMenu.addItem(settingsItem)
        let languageItem = NSMenuItem(title: L10n.text("settings.interfaceLanguage"), action: nil, keyEquivalent: "")
        let languageMenu = NSMenu(title: languageItem.title)
        languageMenu.autoenablesItems = false
        for language in InterfaceLanguage.allCases {
            let title = language == .system ? L10n.text("settings.interfaceLanguage.system") : language == .de ? "Deutsch" : "English"
            let item = NSMenuItem(title: title, action: #selector(selectInterfaceLanguage(_:)), keyEquivalent: "")
            item.target = self; item.representedObject = language.rawValue
            item.state = InterfaceLanguageStore.shared.choice == language ? .on : .off
            languageMenu.addItem(item)
        }
        languageItem.submenu = languageMenu; appMenu.addItem(languageItem)
        let updateItem = NSMenuItem(title: L10n.text("menu.checkUpdates"), action: #selector(checkUpdates), keyEquivalent: "")
        updateItem.target = self; appMenu.addItem(updateItem)
        let reportItem = NSMenuItem(title: L10n.text("menu.report"), action: #selector(openReportHelp), keyEquivalent: "")
        reportItem.target = self; appMenu.addItem(reportItem)
        appMenu.addItem(.separator())
        let menuBarOnly = document.settings.menuBarOnly == true
        let hideItem = NSMenuItem(title: L10n.text(menuBarOnly ? "window.close" : "menu.hide"),
            action: menuBarOnly ? #selector(NSWindow.performClose(_:)) : #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        hideItem.target = menuBarOnly ? nil : NSApplication.shared; appMenu.addItem(hideItem)
        appMenu.addItem(.separator())
        let quitItem = NSMenuItem(title: L10n.text("menu.quit"), action: #selector(quit), keyEquivalent: "q")
        quitItem.target = self; appMenu.addItem(quitItem); appItem.submenu = appMenu
        mainMenu.addItem(appItem)
        let fileItem = NSMenuItem(title: L10n.text("menu.file"), action: nil, keyEquivalent: ""), fileMenu = NSMenu(title: L10n.text("menu.file"))
        fileMenu.addItem(withTitle: L10n.text("window.close"), action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        fileItem.submenu = fileMenu; mainMenu.addItem(fileItem)
        let editItem = NSMenuItem(title: L10n.text("menu.edit"), action: nil, keyEquivalent: ""), editMenu = NSMenu(title: L10n.text("menu.edit"))
        for (title, selector, key) in [(L10n.text("menu.undo"), Selector(("undo:")), "z"), (L10n.text("menu.cut"), #selector(NSText.cut(_:)), "x"), (L10n.text("menu.copy"), #selector(NSText.copy(_:)), "c"), (L10n.text("menu.paste"), #selector(NSText.paste(_:)), "v"), (L10n.text("menu.selectAll"), #selector(NSText.selectAll(_:)), "a")] { editMenu.addItem(withTitle: title, action: selector, keyEquivalent: key) }
        editItem.submenu = editMenu; mainMenu.addItem(editItem)
        let windowItem = NSMenuItem(title: L10n.text("menu.window"), action: nil, keyEquivalent: ""), windowMenu = NSMenu(title: L10n.text("menu.window"))
        windowMenu.addItem(withTitle: L10n.text("window.minimize"), action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        windowItem.submenu = windowMenu; mainMenu.addItem(windowItem); NSApplication.shared.windowsMenu = windowMenu
        NSApplication.shared.mainMenu = mainMenu
        if statusItem == nil { statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength) }
        statusSymbol = ""
        let menu = NSMenu()
        for (title, selector) in [(L10n.text("menu.open"), #selector(openOverview)), (L10n.text("navigation.meetings"), #selector(openMeetings)), (L10n.text("menu.history"), #selector(openHistory)), (L10n.text("navigation.dictionary"), #selector(openDictionary)), (L10n.text("menu.results"), #selector(openResults)), (L10n.text("menu.shortcutsEnabled"), #selector(togglePause)), (L10n.text("menu.returnToWispr"), #selector(returnToWispr)), (L10n.text("menu.quitShort"), #selector(quit))] {
            let item = NSMenuItem(title: title, action: selector, keyEquivalent: ""); item.target = self; menu.addItem(item)
            if selector == #selector(togglePause) { pauseMenuItem = item }
            if selector == #selector(returnToWispr) { wisprMenuItem = item }
        }
        statusItem?.menu = menu
        updateStatusItem()
    }
    /// Paused shortcuts are otherwise invisible while the idle pill is hidden.
    private func updateStatusItem() {
        let paused = document.settings.paused
        pauseMenuItem?.state = paused ? .off : .on
        wisprMenuItem?.isHidden = !wisprInstalled
        wisprMenuItem?.isEnabled = !meeting.busy
        let symbol = meeting.recording ? "record.circle.fill" : state == .loading || audioFileBusy ? "hourglass" : paused ? "mic.slash" : "waveform"
        let menuStatus = meeting.busy ? meeting.status : audioFileBusy ? L10n.text("audioFile.dictationPaused") : status
        statusItem?.button?.toolTip = menuStatus
        statusItem?.button?.setAccessibilityLabel(menuStatus)
        if statusSymbol != symbol {
            statusSymbol = symbol
            statusItem?.button?.image = NSImage(systemSymbolName: symbol, accessibilityDescription: menuStatus)
        }
    }
    @objc private func selectInterfaceLanguage(_ sender: NSMenuItem) {
        guard let value = sender.representedObject as? String, let language = InterfaceLanguage(rawValue: value) else { return }
        do { try InterfaceLanguageStore.shared.setChoice(language) }
        catch { errorMessage = error.localizedDescription }
    }
    @objc private func openSettings() { navigate(to: .dictation) }
    @objc private func openReportHelp() { navigate(to: .help) }
    @objc private func checkUpdates() {
        navigate(to: .updates)
        updates.check()
    }
    @objc private func openOverview() { navigate(to: document.settings.onboardingComplete ? .overview : .setup) }
    @objc private func openMeetings() { navigate(to: .meetings) }
    @objc private func openHistory() { navigate(to: .history) }
    @objc private func openDictionary() { navigate(to: .dictionary); refreshHistory() }
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        #if DEBUG
        if previewMode, CommandLine.arguments.contains("--test-delivery") { return true }
        if previewMode, recoveryPreviewBoard != nil { return true }
        #endif
        openOverview(); return true
    }
    @objc private func openResults() { showRecovery(activate: true) }
    @objc private func togglePause() {
        let wasPaused = document.settings.paused
        if !wasPaused { document.settings.paused = true }
        // Rebuild the event taps as well as cancelling any stale session.
        cancel()
        hotkey.uninstall(); lipHotkey.uninstall()
        if wasPaused { document.settings.paused = false }
    }
    @objc private func returnToWispr() {
        meeting.stopCapture()
        document.settings.paused = true; cancel()
        if let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: WisprSwitch.bundleID) { NSWorkspace.shared.openApplication(at: url, configuration: .init()) }
    }
    @objc private func quit() { NSApplication.shared.terminate(nil) }
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        if shutdownComplete { return .terminateNow }
        // Sparkle's deferral delegate is not called for every installation path.
        if (hasQueuedWork || audioFileBusy || meeting.unsaved) && !updates.installingUpdate && !quitting {
            let alert = NSAlert()
            alert.messageText = L10n.text(meeting.busy || meeting.unsaved ? "meeting.quitTitle" : audioFileBusy ? "audioFile.quitTitle" : "dictation.queue.quitTitle")
            alert.informativeText = L10n.text(meeting.busy || meeting.unsaved ? "meeting.quitHelp" : audioFileBusy ? "audioFile.quitHelp" : "dictation.queue.quitHelp")
            alert.addButton(withTitle: L10n.text("dictation.queue.keepWorking"))
            alert.addButton(withTitle: L10n.text("dictation.queue.discardQuit"))
            if alert.runModal() == .alertFirstButtonReturn { return .terminateCancel }
        }
        // Never let its relaunch cancel an active recording or processing task.
        if updates.installingUpdate && updates.busy() { return .terminateCancel }
        if !quitting {
            audioFileTask?.cancel()
            meeting.cancel()
            quitting = true; cancel(); downloadTask?.cancel(); swissDownloadTask?.cancel(); speechPreparationID = UUID(); swissDownloadID = UUID(); refreshClock?.invalidate(); lipPreparation?.cancel()
            let pendingSave = saveTask, pendingHistory = historyWriteTask, pendingAudio = audioFileTask
            Task { await meeting.waitForShutdown(); await pendingAudio?.value; await lipRuntime.cancel(); await lipInstaller.cancel(); await pendingSave?.value; await pendingHistory?.value; await formatter.shutdown(); await mediaPlayback.finishPendingCommands(); shutdownComplete = true; sender.reply(toApplicationShouldTerminate: true) }
        }
        return .terminateLater
    }
    func refreshPermissions() {
        let mic = AVCaptureDevice.authorizationStatus(for: .audio) == .authorized
        let accessibility = AXIsProcessTrusted()
        let wispr = !NSRunningApplication.runningApplications(withBundleIdentifier: WisprSwitch.bundleID).isEmpty
        if !mic { meeting.microphoneAccessLost() }
        if microphoneGranted != mic { microphoneGranted = mic }
        if accessibilityGranted != accessibility { accessibilityGranted = accessibility }
        let cameraAccess = AVCaptureDevice.authorizationStatus(for: .video) == .authorized
        if cameraGranted != cameraAccess { cameraGranted = cameraAccess }
        if lipSession && (!cameraAccess || !accessibility) { cancel() }
        if wisprRunning != wispr { wisprRunning = wispr; if wispr { wisprInstalled = true } }
        if conflict && state == .recording && !practiceSession { stop() }
        // Finish setup as soon as every prerequisite holds, e.g. Accessibility granted after the probe.
        if !loading && !previewMode && !document.settings.onboardingComplete && canCompleteSetup && !conflict { markSetupComplete() }
        let actualLogin = SMAppService.mainApp.status == .enabled
        if loginEnabled != actualLogin { loginEnabled = actualLogin }
        if state == .recording, let pipeline { Task { let backlog = await pipeline.backlogSeconds(); if self.state == .recording { self.recordingDelayed = backlog > 30; if backlog > 30 { self.status = "Verarbeitung verzögert sich. Audio bleibt erhalten." } } } }
        updateHotkey()
    }
    private func updateHotkey() {
        if speechProfileNeedsPreparation, !audioFileBusy, sessionID == nil, !hasQueuedWork, !loading, !quitting {
            modelsReady = false; swissReady = false
            if !preparing, !downloading, !swissDownloading {
                speechProfileNeedsPreparation = false
                Task { await prepareModels() }
            }
        }
        updateStatusItem()
        guard !quitting else { hotkey.enabled = false; hotkey.cancellationEnabled = false; lipHotkey.enabled = false; lipHotkey.cancellationEnabled = false; return }
        #if DEBUG
        guard !previewMode || CommandLine.arguments.contains("--preview-ui=continuity") else { return }
        #else
        guard !previewMode else { return }
        #endif
        hotkey.cancellationEnabled = (sessionID != nil || hasQueuedWork) && (state == .recording || state == .processing) && accessibilityGranted && !shortcutCapture
        hotkey.shortcut = document.settings.shortcut
        hotkey.bindings = document.settings.shortcutBindings ?? ShortcutBindings()
        updateLipHotkey()
        let allowed = !audioFileBusy && !preparing && modelsReady && (!swissEnabled || swissReady) && microphoneGranted && accessibilityGranted && !lipSession && !conflict && !document.settings.paused && !shortcutCapture
        // A result panel, including manual history/partial text, never blocks
        // a new dictation. start() closes it while retaining the hold gesture.
        hotkey.enabled = allowed && acceptsDictationGesture
        if allowed { _ = hotkey.install() }
        guard !audioFileBusy, state != .recording && state != .processing && state != .success && state != .error else { return }
        let nextState: PillState = allowed ? .ready : preparing || loading ? .loading : conflict ? .conflict : document.settings.paused ? .paused : .needsSetup
        let nextStatus = allowed ? (swissEnabled ? L10n.text("swiss.ready") : "Bereit zum Diktieren") : preparing || loading ? preparationStatusMessage.text : conflict ? "Wispr Flow läuft. Bitte den Wechsel abschließen." : document.settings.paused ? "Tastenkürzel ausgeschaltet" : swissEnabled && !swissReady ? swissStatus : !modelsReady ? "Modelle einrichten" : !microphoneGranted ? "Mikrofon freigeben" : "Bedienungshilfen freigeben"
        if state != nextState { state = nextState }
        if statusMessage != L10n.message(nextStatus) { status = nextStatus }
        hotkey.enabled = allowed
    }
    func requestMicrophone() {
        if AVCaptureDevice.authorizationStatus(for: .audio) == .notDetermined {
            AVCaptureDevice.requestAccess(for: .audio) { [weak self] _ in Task { @MainActor in self?.refreshPermissions() } }
        } else { NSWorkspace.shared.open(PrivacySettings.destination("Microphone")) }
    }
    func requestAccessibility() {
        let options = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(options)
        NSWorkspace.shared.open(PrivacySettings.destination("Accessibility"))
    }
    func installModels() {
        guard !downloading, !swissDownloading, !preparing, sessionID == nil else { return }; downloading = true; errorMessage = nil
        downloadTask = Task {
            do {
                try await downloader.install { [weak self] current, total, group in
                    Task { @MainActor in self?.downloadFraction = Double(current) / Double(max(1, total)); self?.downloadLabelMessage = .key("models.progress", [L10n.text(group == "parakeet" ? "models.recognition" : "models.optimization"), ByteCountFormatter.string(fromByteCount: current, countStyle: .file), ByteCountFormatter.string(fromByteCount: total, countStyle: .file)]) }
                }
                downloading = false; baseModelsReady = true; await prepareModels()
            } catch is CancellationError { downloading = false; downloadLabel = "Download pausiert. Beim nächsten Start geht es weiter." }
            catch { downloading = false; errorMessage = error.localizedDescription }
        }
    }
    func pauseDownload() { downloadTask?.cancel(); Task { await downloader.cancel() } }
    func setSwissGermanEnabled(_ enabled: Bool) {
        guard canChangeSpeechProfile, enabled != swissEnabled else { return }
        if !enabled { pauseSwissDownload() }
        modelsReady = false; swissReady = false
        document.settings.swissGermanEnabled = enabled
        Task { await prepareModels() }
    }
    func pauseSwissDownload() {
        swissDownloadTask?.cancel()
        Task { await swissDownloader.cancel() }
    }
    func installSwissModel() {
        guard swissEnabled, canChangeSpeechProfile, !swissDownloading, !previewMode else { return }
        let token = UUID(); swissDownloadID = token
        swissDownloading = true; swissStatusMessage = .key("swiss.downloading", [])
        swissDownloadTask = Task {
            do {
                try await swissDownloader.install(groups: [SwissGermanModel.group]) { [weak self] current, total, _ in
                    Task { @MainActor in
                        guard let self, self.swissDownloadID == token, self.swissDownloading else { return }
                        self.swissDownloadFraction = Double(current) / Double(max(1, total))
                        self.swissStatusMessage = .key("swiss.progress", [ByteCountFormatter.string(fromByteCount: current, countStyle: .file), ByteCountFormatter.string(fromByteCount: total, countStyle: .file)])
                    }
                }
                guard swissDownloadID == token, !quitting else { return }
                swissDownloading = false; swissModelInstalled = true
                if swissEnabled { await prepareModels() }
            } catch {
                guard swissDownloadID == token, !quitting else { return }
                swissDownloading = false
                swissStatusMessage = error is CancellationError ? .key("swiss.paused", []) : .joined([.key("swiss.downloadFailed", []), L10n.message(error.localizedDescription)], " ")
                updateHotkey()
            }
        }
    }
    func prepareModels() async {
        guard !quitting, !audioFileBusy, sessionID == nil, !hasQueuedWork, !preparing else { return }
        let token = UUID(); speechPreparationID = token
        speechProfileNeedsPreparation = false
        let swiss = swissEnabled
        modelsReady = false; swissReady = false
        preparationStatusMessage = .key("status.speechLoading", [])
        preparing = true; state = .loading; status = preparationStatusMessage.text; updateHotkey()
        do {
            if swiss {
                swissStatusMessage = .key("swiss.checking", [])
                swissModelInstalled = try await swissDownloader.installed(groups: [SwissGermanModel.group])
                let needsFormatter = document.settings.swissNeedsFormatter
                let baseGroups: Set<String> = needsFormatter ? ["vad", "qwen"] : ["vad"]
                swissNeedsBaseModels = try await !downloader.installed(groups: baseGroups)
                guard speechPreparationID == token, !quitting else { return }
                if !swissModelInstalled || swissNeedsBaseModels {
                    swissStatusMessage = .key(swissNeedsBaseModels ? "swiss.baseRequired" : "swiss.modelRequired", [])
                    preparing = false; state = .needsSetup; updateHotkey(); return
                }
                try await swissSpeech.prepare()
                if needsFormatter { try await formatter.prepare() }
                guard speechPreparationID == token, !quitting else { return }
                swissReady = true; swissStatusMessage = .key("swiss.ready", [])
            } else {
                baseModelsReady = try await downloader.installed()
                guard speechPreparationID == token, !quitting else { return }
                if !baseModelsReady { preparing = false; state = .needsSetup; updateHotkey(); return }
                try await speech.prepare()
                guard speechPreparationID == token, !quitting else { return }
                preparationStatusMessage = .key("status.formatterLoading", []); status = preparationStatusMessage.text
                try await formatter.prepare()
            }
            guard speechPreparationID == token, !quitting else { return }
            modelsReady = true; state = .paused; status = "Bereit"
        }
        catch {
            guard speechPreparationID == token, !quitting else { return }
            modelsReady = false; swissReady = false
            if swiss { swissStatusMessage = .joined([.key("swiss.prepareFailed", []), L10n.message(error.localizedDescription)], " "); state = .needsSetup }
            else { errorMessage = error.localizedDescription; state = .error; status = "Modelle prüfen" }
            reports.record(component: .models, code: .modelLoadFailed)
        }
        preparing = false; updateHotkey()
    }
    func refreshImportPreview() {
        guard !previewMode && !importRefreshing && !importing else { return }
        importRefreshing = true
        Task {
            let preview = await Task.detached(priority: .userInitiated) { WisprMigrationService().preview() }.value
            importPreview = preview; importPreviewLoaded = true; importRefreshing = false
        }
    }
    func importWispr() {
        guard canImportWispr else { return }
        importing = true; errorMessage = nil; importReceipt = ""; importFailed = false
        let current = document
        let pendingSave = saveTask
        pendingSave?.cancel()
        Task {
            await pendingSave?.value
            loading = true
            defer { loading = false; importing = false }
            do {
                // Flush the live settings before migration. A delayed autosave must never undo an import.
                try await store.save(current)
                let result = try await store.applyWisprImport(WisprMigrationService())
                importPreview = result.preview; importPreviewLoaded = true
                guard !result.preview.isPartial else {
                    importFailed = true
                    importReceipt = "Import nicht ausgeführt. Deine bisherigen Einstellungen bleiben erhalten. Du kannst direkt erneut prüfen und importieren."
                    return
                }
                document = try await store.load()
                canUndoImport = true
                importReceiptMessage = result.interfaceSummary(savedCount: document.dictionary.count)
                importRevision += 1
                updateHotkey()
            } catch {
                importFailed = true
                importReceipt = "Der Import konnte nicht vollständig bestätigt werden. Prüfe den gespeicherten Bestand, bevor du ihn erneut startest."
                errorMessage = error.localizedDescription
                reports.record(component: .migration, code: .importFailed)
            }
        }
    }
    func undoImport() {
        guard !meeting.busy else { return }
        Task { do { saveTask?.cancel(); try await store.undoWisprImport(); canUndoImport = false; loading = true; document = try await store.load(); loading = false; importFailed = false; importReceipt = "Der Stand vor dem letzten Wispr-Import wurde wiederhergestellt."; updateHotkey() } catch { loading = false; errorMessage = error.localizedDescription } }
    }
    func switchFromWispr() {
        guard !switchingWispr, !previewMode else { return }
        switchingWispr = true
        Task {
            let outcome = await WisprSwitch().switchFromWispr()
            switchReceiptMessage = outcome.interfaceReason; switchingWispr = false; refreshPermissions()
            if outcome.status == .completed {
                document.settings.paused = false
                if canCompleteSetup { markSetupComplete() }
            }
        }
    }
    func completeSetup() {
        guard canCompleteSetup else {
            settingsNavigation = SettingsNavigation(section: .setup, setupStep: pendingSetupStep ?? .practice)
            return
        }
        markSetupComplete()
        settingsNavigation = SettingsNavigation(section: .overview, setupStep: nil)
    }
    private func markSetupComplete() {
        document.settings.finishInitialSetup()
        updateHotkey()
    }
    func startPractice() { start(practice: true) }
    private func receivedCaptureAudio(session id: UUID, offset: Int, count: Int, receivedAt: TimeInterval, requestedAt: TimeInterval) {
        guard sessionID == id, state == .recording, !captureReady, offset == 0, count > 0 else { return }
        captureReady = true
        captureStartupMilliseconds = max(0, receivedAt - requestedAt) * 1000
    }
    func start(practice: Bool = false) {
        guard !audioFileBusy else { return }
        if !practice && !previewMode { startQueuedCapture(); return }
        guard !hasQueuedWork else { return }
        let requestedAt = ProcessInfo.processInfo.systemUptime
        guard !quitting else { return }
        guard sessionID == nil else { return }
        guard !preparing, modelsReady, (!swissEnabled || swissReady), microphoneGranted else {
            if swissEnabled && !swissReady && !preparing { settingsNavigation = SettingsNavigation(section: .beta, setupStep: nil); showSettings() }
            if practice {
                let id = UUID(); practiceFeedback.begin(id)
                practiceFeedback.fail(id, message: !modelsReady ? "Die Modelle sind noch nicht bereit. Lade sie im Schritt „Modelle“." : "Die Mikrofonfreigabe fehlt. Öffne den Schritt „Freigaben“ und erlaube AInauten Voice den Zugriff.")
            }
            return
        }
        guard practice || !conflict else { status = "Wispr Flow zuerst beenden"; return }
        // Fence windowWillClose before closing: its idle-state update would
        // otherwise disable/reset the hold that has just started this session.
        let id = UUID(); sessionID = id
        closeRecovery()
        quietDeliveryFeedback = false; sleepInterrupted = false
        practiceSession = practice; originalRequested = false; acceptedSamples = 0; pendingSamples = [:]; appendTask = nil
        practiceError = false
        errorMessage = nil
        if practice { practiceFeedback.begin(id, style: document.settings.style(for: nil)) }
        practiceStopper = PracticeSession()
        let targetPID = practice ? nil : NSWorkspace.shared.frontmostApplication?.processIdentifier
        focus = nil; inputFocusRecovery = nil
        spectrumMeter = AudioSpectrumMeter()
        spectrumLevels = [Float](repeating: 0, count: AudioSpectrumMeter.bandCount)
        state = .recording; hotkey.cancellationEnabled = !practice && accessibilityGranted; level = 0; elapsed = 0; captureReady = false; captureStartupMilliseconds = nil
        updateLipHotkey()
        #if DEBUG
        if previewMode && CommandLine.arguments.contains("--preview-ui=continuity") {
            captureReady = true; status = "Kürzelprüfung ohne Mikrofon"
            traceRecoveryPreview("recording"); return
        }
        #endif
        let dictionary = document.dictionary
        let settings = document.settings
        let selectedSpeech: any SpeechTranscribing = settings.usesSwissGerman ? swissSpeech : speech
        operation = Task {
            do {
                guard sessionID == id, !Task.isCancelled else { return }
                // Keep synchronous AX queries outside the event-tap callback.
                if let targetPID {
                    inputFocusRecovery = InputFocusRecovery.capture(expectedPID: targetPID)
                    focus = await FocusSnapshot.captureWithRetry(expectedPID: targetPID)
                }
                guard sessionID == id, !Task.isCancelled else { return }
                let style = settings.style(for: focus?.bundleID)
                let route = DictationProcessingRoute(settings: settings, style: style, practice: practice)
                let languages = route.languages
                historyContext = HistoryCaptureContext(date: Date(), style: style, bundleID: focus?.bundleID,
                    appName: focus.flatMap { NSRunningApplication(processIdentifier: $0.pid)?.localizedName }, enabled: document.settings.historyEnabled ?? true)
                let selectedFormatter = try route.selectFormatter(local: formatter) {
                    guard let endpoint = URL(string: settings.cloudEndpoint) else { throw VoiceError.message("Ungültige Cloud-Adresse") }
                    let key = try CloudRecipient.authorizedKey(for: endpoint)
                    return CloudFormatter(endpoint: endpoint, model: settings.cloudModel, key: key)
                }
                let pipeline = ProcessingPipeline(speech: selectedSpeech, formatter: selectedFormatter); self.pipeline = pipeline
                // An immediate release still needs pipeline initialization so Stop can finish.
                if state != .recording {
                    try await pipeline.start(sessionID: id, style: style, dictionary: dictionary, languages: languages)
                    return
                }
                #if DEBUG
                if practice && practiceFixture != nil {
                    try await pipeline.start(sessionID: id, style: style, dictionary: dictionary, languages: languages)
                    guard sessionID == id, state == .recording else { return }
                    captureReady = true; level = 0.65; return
                }
                #endif
                await mediaPlayback.pause(for: id)
                guard sessionID == id, !Task.isCancelled else { return }
                if state != .recording {
                    try await pipeline.start(sessionID: id, style: style, dictionary: dictionary, languages: languages)
                    return
                }
                let offsets = CaptureSampleOffsets()
                try capture.start(onSamples: { [weak self] samples, level in
                    // Capture the clock on the audio callback, before actor scheduling.
                    let receivedAt = ProcessInfo.processInfo.systemUptime
                    let offset = offsets.reserve(samples.count)
                    Task { @MainActor in guard let self, self.sessionID == id, self.state == .recording else { return }; self.level = level
                        self.receivedCaptureAudio(session: id, offset: offset, count: samples.count, receivedAt: receivedAt, requestedAt: requestedAt)
                        self.pendingSamples[offset] = samples
                        while let contiguous = self.pendingSamples.removeValue(forKey: self.acceptedSamples) {
                            self.spectrumLevels = self.spectrumMeter.levels(for: contiguous)
                            self.acceptedSamples += contiguous.count
                            let prior = self.appendTask
                            let initialization = self.operation
                            self.appendTask = Task {
                                await prior?.value
                                // Capture begins immediately. Keep early PCM while
                                // model/dictionary preparation finishes in parallel.
                                await initialization?.value
                                guard self.sessionID == id, !Task.isCancelled else { return }
                                do { try await pipeline.append(samples: contiguous) } catch { if self.sessionID == id { self.fail(error.localizedDescription) } }
                            }
                        }
                    }
                }, onError: { [weak self] message in Task { @MainActor in if self?.sessionID == id { self?.fail(message) } } }, onCompletion: { [weak self] in Task { @MainActor in guard let self, self.sessionID == id else { return }; self.stop() } })
                startedAt = ProcessInfo.processInfo.systemUptime
                clock = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in Task { @MainActor in guard let self, self.sessionID == id, self.state == .recording else { return }; self.elapsed = ProcessInfo.processInfo.systemUptime - self.startedAt
                    if self.practiceSession && self.practiceStopper.shouldStop(level: self.level, elapsed: self.elapsed) { self.stop(); return }
                    if self.elapsed >= 1200 { self.stop() } else if self.elapsed >= 1140 { self.status = "Noch eine Minute bis zum Aufnahmelimit" }
                } }
                try await pipeline.start(sessionID: id, style: style, dictionary: dictionary, languages: languages)
                guard sessionID == id else { await pipeline.cancel(); return }
            } catch { if sessionID == id { fail(error.localizedDescription) } }
        }
    }
    func stop() {
        if queuedCapture != nil { stopQueuedCapture(); return }
        guard let id = sessionID, state == .recording else { return }
        if lipSession { stopLipReading(id); return }
        #if DEBUG
        if previewMode && CommandLine.arguments.contains("--preview-ui=continuity") {
            sessionID = nil; captureReady = false; hotkey.reset(); state = .ready
            traceRecoveryPreview("stopped"); return
        }
        #endif
        var captured = capture.stop(); mediaPlayback.resume(for: id); captureReady = false; clock?.invalidate(); clock = nil
        // Short recordings may contain a complete word. Let recognition decide;
        // the no-speech path below already avoids opening a recovery window.
        #if DEBUG
        if practiceSession, let practiceFixture { captured = practiceFixture }
        #endif
        state = .processing; status = "Text wird aufbereitet …"; hotkey.enabled = false; hotkey.cancellationEnabled = accessibilityGranted
        let prior = operation; let appended = appendTask; let accepted = acceptedSamples; let practice = practiceSession
        if practice { practiceFeedback.processing(id) }
        pendingSamples = [:]
        operation = Task {
            await prior?.value; await appended?.value
            guard sessionID == id, !Task.isCancelled, let pipeline else { return }
            do {
                guard !captured.isEmpty else { throw NoSpeechDetected(errorDescription: "Es wurde kein Audio aufgenommen. Starte die Probe erneut und warte, bis „Ich höre zu“ erscheint.") }
                // The tap stores PCM before dispatching UI callbacks. Reconcile its
                // immutable stop snapshot so queued callbacks cannot lose the tail.
                guard accepted <= captured.count else { throw VoiceError.message("Audioabschnitte konnten nicht sicher zusammengefügt werden.") }
                if accepted < captured.count { try await pipeline.append(samples: Array(captured.dropFirst(accepted))) }
                if originalRequested { await pipeline.requestOriginal() }
                let result = try await pipeline.finish()
                guard sessionID == id, !Task.isCancelled else { return }
                guard !result.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { throw NoSpeechDetected(errorDescription: "Keine Sprache erkannt. Bitte sprich einen ganzen Satz und versuche es erneut.") }
                // A practice run must never become the global copy/paste shortcut target.
                if !practice { results.insert(result, at: 0); results = Array(results.prefix(5)) }
                if practice && result.isComplete { document.settings.practiceCompleted = true }
                let outcome: DeliveryOutcome
                if practice { outcome = DeliveryOutcome(.notAttempted) }
                else if conflict { outcome = DeliveryOutcome(.notAttempted, reason: "Wispr Flow läuft wieder. Dein Diktat bleibt verfügbar, das Tastenkürzel ist pausiert.") }
                else if !result.isComplete { outcome = DeliveryOutcome(.notAttempted, reason: "Dieses Ergebnis ist unvollständig und wird nicht automatisch eingefügt.") }
                else if sleepInterrupted { outcome = DeliveryOutcome(.notAttempted, reason: "Der Mac ist in den Ruhezustand gegangen. Dein Diktat wurde deshalb nicht eingefügt.") }
                else { outcome = await DeliveryCoordinator().deliver(text: result.text, to: focus, allowClipboard: document.settings.usesClipboardForInsertion, recovery: inputFocusRecovery) }
                guard sessionID == id else { return }
                if !practice, let context = historyContext { recordHistory(result, context: context, delivery: outcome.status) }
                historyContext = nil
                sessionID = nil; focus = nil; hotkey.cancellationEnabled = false; self.pipeline = nil; appendTask = nil; acceptedSamples = 0; pendingSamples = [:]; practiceSession = false
                if practice {
                    practiceFeedback.finish(id, result: result)
                    practiceError = !result.isComplete
                    state = result.isComplete ? .success : .error; status = result.isComplete ? "Probediktat erkannt" : "Probediktat unvollständig"
                    if result.isComplete && canCompleteSetup && !conflict { markSetupComplete() }
                    if !result.isComplete { resetErrorSoon() }
                }
                else { presentDelivery(outcome, result: result) }
                if practice && result.isComplete {
                    let shownID = statusRevision
                    Task {
                        try? await Task.sleep(for: .seconds(1.5))
                        guard self.sessionID == nil, self.state == .success, self.statusRevision == shownID else { return }
                        self.state = .paused
                        self.updateHotkey()
                    }
                }
            } catch let partial as PartialDictationError {
                guard sessionID == id, !Task.isCancelled else { return }
                reports.record(component: .recognition, code: .processingFailed)
                if practice {
                    practiceFeedback.fail(id, message: "Die Erkennung wurde unterbrochen. Der folgende Teiltext ist unvollständig. " + partial.localizedDescription, partial: partial.result)
                    practiceError = true
                    cancel(); state = .error; status = "Probediktat prüfen"; resetErrorSoon(); return
                }
                results.insert(partial.result, at: 0); results = Array(results.prefix(5))
                if let context = historyContext { recordHistory(partial.result, context: context, delivery: .notAttempted) }
                cancel(); state = .error; status = "Teiltext anzeigen"
                recoveryReasonMessage = .joined([.key("recovery.partialPrefix", []), L10n.message(partial.localizedDescription)], " ")
                errorMessage = recoveryReason; showRecovery()
            } catch let silence as NoSpeechDetected {
                guard sessionID == id, !Task.isCancelled else { return }
                if practice { fail(silence.localizedDescription) } else { showNoSpeech() }
            } catch is CancellationError {} catch {
                if sessionID == id {
                    if !(error is SpeechInputError) { reports.record(component: .recognition, code: .processingFailed) }
                    fail(error.localizedDescription, title: error is SpeechInputError ? "Audio zu kurz" : "Aufnahme nicht erkannt")
                }
            }
        }
    }
    /// The setup page already shows probe errors; the pill must not keep floating on every Space.
    private func resetErrorSoon() {
        let shownID = statusRevision
        Task { try? await Task.sleep(for: .seconds(3)); guard self.sessionID == nil, self.state == .error, self.statusRevision == shownID, self.recoveryWindow?.isVisible != true else { return }; self.state = .paused; self.updateHotkey() }
    }
    /// Sleep must not silently drop what was already said. Finish the recording,
    /// keep processing, and show the text instead of pasting after wake.
    private func prepareForSleep() {
        meeting.stopCapture()
        mediaPlayback.discard()
        if hasQueuedWork {
            dictationQueue.suppressAutomaticDelivery()
            if queuedCapture != nil { stopQueuedCapture() }
            return
        }
        if sessionID != nil && !practiceSession && !lipSession && (state == .recording || state == .processing) {
            sleepInterrupted = true
            if state == .recording { stop() }
            return
        }
        cancel(); state = .paused; status = "Mac im Ruhezustand"
    }
    /// VoiceOver users otherwise get no feedback while focus stays in the target app.
    private func announceState() {
        let message: String? = switch state { case .recording: L10n.text("capture.recordingAX"); case .success: status; case .error: status; default: nil }
        guard let message, !message.isEmpty, !previewMode else { return }
        NSAccessibility.post(element: NSApp as Any, notification: .announcementRequested, userInfo: [.announcement: message, .priority: NSAccessibilityPriorityLevel.high.rawValue])
    }
    /// Silence is not a failure worth a window. The pill shows it briefly; the hotkey stays live.
    private func showNoSpeech() {
        cancel(); state = .error; status = "Keine Sprache erkannt"; updateHotkey()
        let noSpeechID = statusRevision
        Task { try? await Task.sleep(for: .seconds(1.5)); guard self.sessionID == nil, self.state == .error, self.statusRevision == noSpeechID else { return }; self.state = .paused; self.updateHotkey() }
    }
    func useOriginal() {
        if let entry = dictationQueue.entries.first, entry.phase == .processing,
           let pipeline = dictationJobs[entry.id]?.pipeline {
            status = "Originaltext wird abgeschlossen …"
            Task { await pipeline.requestOriginal() }
            return
        }
        guard state == .processing, sessionID != nil else { return }
        originalRequested = true; status = "Originaltext wird abgeschlossen …"
        if let pipeline { Task { await pipeline.requestOriginal() } }
    }
    func cancel() {
        cancelQueuedWork()
        let wasLipSession = lipSession
        camera.cancel(); lipHotkey.reset(); lipHotkey.cancellationEnabled = false; lipSession = false
        if practiceSession, let id = sessionID { practiceFeedback.cancel(id) }
        sessionID = nil; focus = nil; inputFocusRecovery = nil; historyContext = nil; hotkey.cancellationEnabled = false; operation?.cancel(); appendTask?.cancel(); operation = nil; appendTask = nil
        acceptedSamples = 0; pendingSamples = [:]; practiceSession = false; originalRequested = false
        _ = capture.stop(); mediaPlayback.resume(); clock?.invalidate(); clock = nil; hotkey.reset()
        if let pipeline { Task { await pipeline.cancel() } }; pipeline = nil
        state = .paused; level = 0; captureReady = false; updateHotkey()
        if wasLipSession {
            lipReady = false
            Task { await lipRuntime.cancel(); if lipEnabled && !quitting { prepareLipReading() } }
        }
    }
    private func fail(_ message: String, title: String = "Aufnahme nicht erkannt") {
        if practiceSession, let id = sessionID {
            practiceFeedback.fail(id, message: message)
            practiceError = true
            cancel(); state = .error; status = "Probediktat prüfen"; resetErrorSoon()
            return
        }
        cancel(); state = .error; status = "Aufnahme prüfen"; errorMessage = message
        recoveryReason = message
        showRecovery(activate: false, transient: true, failureTitle: title)
    }
    #if DEBUG
    /// A public synthetic WAV exercises the same stop/finish/UI path without
    /// claiming microphone or permission acceptance. Never available in release.
    private func loadPracticeFixture() {
        settingsNavigation = SettingsNavigation(section: .setup, setupStep: .practice)
        showSettings()
        Task {
            do {
                guard let path = CommandLine.arguments.first(where: { $0.hasPrefix("--practice-fixture=") }).map({ String($0.dropFirst("--practice-fixture=".count)) }) else { throw VoiceError.message("Audiotest benötigt eine synthetische WAV-Datei.") }
                let file = try AVAudioFile(forReading: URL(fileURLWithPath: path), commonFormat: .pcmFormatFloat32, interleaved: false)
                guard file.processingFormat.sampleRate == 16_000, file.processingFormat.channelCount == 1, file.length <= 16_000 * 1200,
                      let buffer = AVAudioPCMBuffer(pcmFormat: file.processingFormat, frameCapacity: AVAudioFrameCount(file.length)) else { throw VoiceError.message("Audiotest benötigt Mono mit 16 kHz, höchstens 20 Minuten.") }
                try file.read(into: buffer)
                guard let samples = buffer.floatChannelData?[0] else { throw VoiceError.message("Audiotest konnte nicht gelesen werden.") }
                practiceFixture = Array(UnsafeBufferPointer(start: samples, count: Int(buffer.frameLength)))
                document.settings.defaultStyle = CommandLine.arguments.contains("--fixture-original") ? .original : .cleaned
                await prepareModels()
                microphoneGranted = true
            } catch {
                let id = UUID(); practiceFeedback.begin(id); practiceFeedback.fail(id, message: error.localizedDescription)
            }
        }
    }
    #endif
    func copyPracticeResult() {
        guard let text = practiceFeedback.result?.text else { return }
        NSPasteboard.general.clearContents(); NSPasteboard.general.setString(text, forType: .string)
    }
    var pillActionLabel: String {
        if meeting.busy { return meeting.status }
        if audioFileBusy { return L10n.text("audioFile.dictationPaused") }
        #if DEBUG
        if previewMode, CommandLine.arguments.contains("--test-delivery") { return L10n.text("pill.action.testDelivery") }
        #endif
        if state == .error && quietDeliveryFeedback { return L10n.text("pill.action.feedback", status) }
        return state == .ready ? L10n.text("pill.action.start", document.settings.shortcut.spokenLabel) : state == .error ? L10n.text("pill.action.check") : state == .paused ? L10n.text("pill.action.enable") : L10n.text("pill.action.open", status)
    }
    func openFromPill() {
        if audioFileBusy { navigate(to: meeting.busy ? .meetings : .audioFile); return }
        #if DEBUG
        if previewMode, CommandLine.arguments.contains("--test-delivery") { pasteLastResult(); return }
        #endif
        if state == .ready { hotkey.beginHandsFree(); start(); return }
        if state == .paused { document.settings.paused = false; updateHotkey(); return }
        if state == .error {
            if practiceError { settingsNavigation = SettingsNavigation(section: .setup, setupStep: .practice); showSettings() }
            else { showRecovery(failureTitle: recoveryFailureTitle) }
            return
        }
        if state == .conflict {
            settingsNavigation = SettingsNavigation(section: .migration, setupStep: nil)
            showSettings(); return
        }
        let setupStep = pendingSetupStep
        settingsNavigation = SettingsNavigation(section: setupStep != nil ? .setup : .dictation, setupStep: setupStep)
        showSettings()
    }
    func showSettings() {
        if settingsWindow == nil {
            let available = NSScreen.main?.visibleFrame.size ?? NSSize(width: 1120, height: 892)
            let size = NSSize(width: min(1120, available.width), height: min(860, available.height - 32))
            let window = NSWindow(contentRect: NSRect(origin: .zero, size: size), styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
            window.title = previewMode ? L10n.text("window.preview") : "AInauten Voice"; window.minSize = NSSize(width: 640, height: 560); window.isReleasedWhenClosed = false; window.delegate = self
            if previewMode {
                if let size = CommandLine.arguments.first(where: { $0.hasPrefix("--window-size=") })?.dropFirst(14).split(separator: "x"), size.count == 2, let width = Double(size[0]), let height = Double(size[1]) { window.setContentSize(NSSize(width: width, height: height)) }
                if CommandLine.arguments.contains("--appearance=light") { window.appearance = NSAppearance(named: .aqua) }
                if CommandLine.arguments.contains("--appearance=dark") { window.appearance = NSAppearance(named: .darkAqua) }
            }
            window.contentView = NSHostingView(rootView: SettingsView(model: self))
            if !previewMode {
                let frameName = "VoiceWispr.Settings"
                if !window.setFrameUsingName(frameName) { window.setContentSize(size); window.center() }
                window.setFrameAutosaveName(frameName)
            } else { window.center() }
            settingsWindow = window
        }
        NSApplication.shared.activate(ignoringOtherApps: true); settingsWindow?.makeKeyAndOrderFront(nil)
        settingsOpen = true; updatePillVisibility()
    }
    func closeSettings() { settingsWindow?.performClose(nil) }
    private func updatePillVisibility() {
        let active = state == .loading || state == .recording || state == .processing || state == .success || (state == .error && recoveryWindow?.isVisible != true)
        #if DEBUG
        if previewMode, CommandLine.arguments.contains("--test-delivery") { pill?.setVisible(!quitting); return }
        #endif
        // The shortcut is the entry point. No persistent idle microphone,
        // including when Settings remains open in the background.
        pill?.setVisible(!quitting && active, loading: state == .loading)
    }
    func pasteLastResult() {
        guard sessionID == nil, !hasQueuedWork, !conflict, let result = results.first else { return }
        guard result.isComplete else { recoveryReason = "Dieser Teiltext wird nicht automatisch eingefügt."; showRecovery(); return }
        let target = FocusSnapshot.capture()
        let recovery = target == nil ? InputFocusRecovery.capture() : nil
        #if DEBUG
        // Computer Use may address a background window without activating it.
        // Never let the public diagnostic insert into an unintended app.
        if previewMode, CommandLine.arguments.contains("--test-delivery"),
           !["com.apple.TextEdit", "com.google.Chrome"].contains(target?.bundleID ?? "") {
            print("DELIVERY_TEST_TARGET_MISMATCH \(target?.bundleID ?? "unavailable")"); fflush(stdout); return
        }
        if previewMode, CommandLine.arguments.contains("--test-delivery") {
            // A background AX click may leave a different window frontmost.
            // Require the explicitly named public test window, not merely an
            // allowed app (which might currently show a sign-in form).
            let prefix = "--test-delivery-target-title="
            let expected = CommandLine.arguments.first(where: { $0.hasPrefix(prefix) }).map { String($0.dropFirst(prefix.count)) }
            var title: CFTypeRef?
            if let target { _ = AXUIElementCopyAttributeValue(target.window, kAXTitleAttribute as CFString, &title) }
            guard let expected, !expected.isEmpty, let actual = title as? String, actual.contains(expected) else {
                print("DELIVERY_TEST_WINDOW_MISMATCH"); fflush(stdout); return
            }
        }
        #endif
        let id = UUID(); sessionID = id
        closeRecovery(); state = .processing; status = "Text wird eingefügt …"; updateHotkey()
        operation = Task {
            #if DEBUG
            let measurementStart = ProcessInfo.processInfo.systemUptime
            #endif
            let outcome = await DeliveryCoordinator().deliver(text: result.text, to: target, allowClipboard: document.settings.usesClipboardForInsertion, recovery: recovery)
            #if DEBUG
            if previewMode, CommandLine.arguments.contains("--test-delivery") {
                let trace: [String: Any] = ["status": outcome.status.rawValue, "seconds": ProcessInfo.processInfo.systemUptime - measurementStart,
                    "targetCaptured": target != nil, "targetApp": target?.bundleID ?? "", "reason": outcome.reason]
                if let data = try? JSONSerialization.data(withJSONObject: trace, options: [.sortedKeys]) {
                    FileHandle.standardOutput.write(Data("DELIVERY_TEST ".utf8) + data + Data("\n".utf8))
                }
            }
            #endif
            guard sessionID == id, !Task.isCancelled else { return }
            sessionID = nil; operation = nil; hotkey.cancellationEnabled = false
            presentDelivery(outcome, result: result)
        }
    }
    /// Both normal dictation and explicit paste-last use the same feedback rule.
    func presentDelivery(_ outcome: DeliveryOutcome, result: DictationResult) {
        let feedbackID = UUID(); deliveryFeedbackID = feedbackID
        quietDeliveryFeedback = !outcome.shouldShowRecovery && outcome.status != .confirmed
        recoveryReasonMessage = .joined([L10n.message(outcome.reason)] + (result.usedFallback ? [.key("recovery.optimizationFallback", [])] : []), " ")
        recoveryFailureTitle = nil
        if outcome.shouldShowRecovery {
            state = .error; status = "Text verfügbar"; showRecovery(autoCopy: result.isComplete)
            return
        }
        // Never label an unverified submission as a confirmed insertion, retry
        // it, or replace the user's clipboard with an automatic recovery copy.
        closeRecovery()
        let finalState: PillState = outcome.status == .confirmed ? .success : .error
        state = finalState
        status = outcome.status == .confirmed ? (result.usedFallback ? "Original eingefügt" : "Eingefügt") : "Einfügen nicht bestätigt. Text über Letzte Ergebnisse verfügbar."
        let feedbackStatusID = statusRevision
        updateHotkey()
        Task {
            try? await Task.sleep(for: .seconds(1.5))
            guard self.sessionID == nil, self.state == finalState, self.statusRevision == feedbackStatusID,
                  self.deliveryFeedbackID == feedbackID, self.results.first?.id == result.id,
                  self.recoveryWindow?.isVisible != true else { return }
            self.state = .paused; self.updateHotkey()
        }
    }
    var recoveryResult: DictationResult? {
        guard recoveryFailureTitle == nil else { return nil }
        return results.first(where: { $0.id == recoverySelection }) ?? results.first
    }
    var recoveryTitle: String {
        if let title = recoveryFailureTitle { return title }
        if recoveryResult?.isComplete == false { return L10n.diagnostic("Unvollständiger Text") }
        switch recoveryClipboardState {
        case .copied: return L10n.diagnostic("Kopiert")
        case .restored: return L10n.diagnostic("Rückgängig")
        case .unavailable, .failed: return L10n.diagnostic("Nicht kopiert")
        case .changed, .preserved: return L10n.diagnostic("Zwischenablage geändert")
        case .restoreFailed: return L10n.diagnostic("Rückgängig nicht möglich")
        default: return L10n.diagnostic(results.isEmpty ? "Diktat nicht verfügbar" : "Erkannter Text")
        }
    }
    var recoveryDetails: String { [recoveryReason, recoveryFooter, L10n.text("recovery.resultsFooter")].filter { !$0.isEmpty }.joined(separator: "\n\n") }
    var recoveryHasCopy: Bool { recoveryCopiedID == recoveryResult?.id && recoveryCanUndo }
    var recoveryFooter: String {
        if recoveryFailureTitle != nil { return recoveryReason }
        if recoveryResult?.isComplete == false && recoveryHasCopy { return L10n.diagnostic("Unvollständiger Teiltext. Vor dem Einfügen prüfen.") }
        if recoveryHasCopy { return L10n.diagnostic("Mit ⌘V einfügen. Prüfe vorher das Zielfeld.") }
        switch recoveryClipboardState {
        case .unavailable: return L10n.diagnostic("Vorheriger Inhalt konnte nicht vollständig gesichert werden. Der Text bleibt im Menü Letzte Ergebnisse verfügbar.")
        case .failed: return L10n.diagnostic("Über das Zwischenablage-Symbol erneut versuchen. Der Text bleibt im Menü Letzte Ergebnisse verfügbar.")
        case .changed, .preserved: return L10n.diagnostic("Deine neue Kopieraktion bleibt erhalten.")
        case .restored: return L10n.diagnostic("Mit ⌘V fügst du wieder den vorherigen Inhalt ein.")
        case .restoreFailed: return L10n.diagnostic("Die vorherige Zwischenablage konnte nicht wiederhergestellt werden.")
        default: return recoveryReason
        }
    }
    func showRecovery(autoCopy: Bool = false, activate: Bool = false, resultID: UUID? = nil, transient: Bool = false, failureTitle: String? = nil) {
        recoveryFailureTitle = failureTitle
        recoverySelection = failureTitle == nil ? resultID ?? results.first?.id : nil
        if failureTitle != nil { recoveryClipboardState = .empty; recoveryCanUndo = false }
        // Failed insertion needs an explicit dismissal, even when we could
        // offer a compatible recovery copy. Copying is not insertion success.
        recoveryTransient = transient
        if autoCopy, document.settings.usesClipboardForInsertion, let result = recoveryResult, result.isComplete { copyRecoveryText(result) }
        else if recoveryCopiedID != recoveryResult?.id { recoveryClipboardState = .empty; recoveryCanUndo = false }
        if recoveryCanUndo && !recoveryClipboard.canUndo { recoveryCanUndo = false; recoveryClipboardState = .changed }
        if recoveryWindow == nil {
            let panel = RecoveryPanel(contentRect: NSRect(x: 0, y: 0, width: 420, height: 160), styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
            panel.title = L10n.text("window.result")
            if previewMode {
                if CommandLine.arguments.contains("--appearance=light") { panel.appearance = NSAppearance(named: .aqua) }
                if CommandLine.arguments.contains("--appearance=dark") { panel.appearance = NSAppearance(named: .darkAqua) }
            }
            panel.isOpaque = false; panel.backgroundColor = .clear; panel.hasShadow = true
            panel.hidesOnDeactivate = false; panel.becomesKeyOnlyIfNeeded = true
            panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
            panel.isMovableByWindowBackground = true
            panel.isReleasedWhenClosed = false; panel.level = .floating; panel.delegate = self; panel.contentView = NSHostingView(rootView: RecoveryView(model: self)); recoveryWindow = panel
        }
        sizeRecovery()
        if autoCopy || !activate { recoveryWindow?.orderFrontRegardless() }
        else { recoveryWindow?.makeKeyAndOrderFront(nil) }
        startRecoveryTimer()
        updatePillVisibility()
        updateHotkey()
    }
    func selectRecoveryResult() {
        recoveryTransient = false
        recoveryClipboardState = recoveryCopiedID == recoveryResult?.id && recoveryClipboard.canUndo ? .copied : .empty
        recoveryCanUndo = recoveryCopiedID == recoveryResult?.id && recoveryClipboard.canUndo
        sizeRecovery()
        startRecoveryTimer()
    }
    private func sizeRecovery() {
        guard let panel = recoveryWindow else { return }
        let screen = pill?.panel.screen ?? NSScreen.main
        let bounds = screen?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)
        var width = min(420, bounds.width - 24)
        #if DEBUG
        if previewMode, let value = CommandLine.arguments.first(where: { $0.hasPrefix("--recovery-width=") }).flatMap({ Double($0.dropFirst("--recovery-width=".count)) }) { width = min(width, max(320, value)) }
        #endif
        let text = recoveryResult?.text ?? ""
        let textRect = (text as NSString).boundingRect(with: NSSize(width: width - 40, height: 10000), options: [.usesLineFragmentOrigin, .usesFontLeading], attributes: [.font: NSFont.systemFont(ofSize: 13)])
        recoveryTextHeight = text.isEmpty ? 0 : min(144, max(22, ceil(textRect.height) + 8))
        let height: CGFloat
        if recoveryFailureTitle != nil {
            let description = (recoveryReason as NSString).boundingRect(with: NSSize(width: width - 36, height: 10000), options: [.usesLineFragmentOrigin, .usesFontLeading], attributes: [.font: NSFont.systemFont(ofSize: 12)])
            recoveryTextHeight = min(160, max(30, ceil(description.height) + 4))
            height = 64 + recoveryTextHeight
        } else {
            height = 64 + recoveryTextHeight + (!recoveryTransient && !recoveryFooter.isEmpty ? 42 : 0)
        }
        let anchor = pill?.panel.frame ?? NSRect(x: bounds.midX, y: bounds.minY, width: 0, height: 32)
        panel.setFrame(NSRect(x: min(max(bounds.minX + 12, anchor.midX - width / 2), bounds.maxX - width - 12),
            y: min(max(bounds.minY + 12, anchor.maxY + 8), bounds.maxY - height - 12), width: width, height: height), display: true)
    }
    private func startRecoveryTimer() {
        recoveryTimer?.invalidate()
        recoveryCountdown = FeedbackCountdown(now: ProcessInfo.processInfo.systemUptime)
        recoveryCountdown?.setPaused(recoveryCountdownShouldPause, at: ProcessInfo.processInfo.systemUptime)
        recoveryCountdownRemaining = 5; recoveryCountdownPaused = recoveryCountdownShouldPause
        recoveryTimer = Timer(timeInterval: 0.1, repeats: true) { [weak self] _ in
            Task { @MainActor in
                guard let self, self.recoveryWindow?.isVisible == true else { return }
                if self.recoveryCanUndo && !self.recoveryClipboard.canUndo {
                    self.recoveryCanUndo = false; self.recoveryClipboard.discardUndo()
                    self.recoveryClipboardState = .changed
                }
                #if DEBUG
                if self.previewMode && CommandLine.arguments.contains("--preview-pin") { return }
                #endif
                let now = ProcessInfo.processInfo.systemUptime
                self.recoveryCountdown?.setPaused(self.recoveryCountdownShouldPause, at: now)
                self.recoveryCountdownRemaining = self.recoveryCountdown?.remaining(at: now) ?? 0
                self.recoveryCountdownPaused = self.recoveryCountdown?.isPaused == true
                // Becoming key after a click must not pin feedback indefinitely.
                if self.recoveryCountdown?.expired(at: now) == true {
                    #if DEBUG
                    self.traceRecoveryPreview("expired")
                    #endif
                    self.closeRecovery()
                }
            }
        }
        if let recoveryTimer { RunLoop.main.add(recoveryTimer, forMode: .common) }
    }
    func hoverRecovery(_ hovered: Bool) {
        recoveryHovered = hovered
        let now = ProcessInfo.processInfo.systemUptime
        recoveryCountdown?.setPaused(recoveryCountdownShouldPause, at: now)
        recoveryCountdownRemaining = recoveryCountdown?.remaining(at: now) ?? 0
        recoveryCountdownPaused = recoveryCountdown?.isPaused == true
    }
    private var recoveryCountdownShouldPause: Bool {
        #if DEBUG
        if previewMode && CommandLine.arguments.contains("--preview-pin") { return true }
        #endif
        return recoveryHovered || !recoveryTransient
    }
    private func copyRecoveryText(_ result: DictationResult, explicit: Bool = false) {
        switch recoveryClipboard.copy(result.text, transient: !explicit) {
        case .copied: recoveryClipboardState = .copied; recoveryCopiedID = result.id; recoveryCanUndo = true
        case .unavailable: recoveryClipboardState = .unavailable; recoveryCanUndo = false; recoveryTransient = false
        case .failed: recoveryClipboardState = .failed; recoveryCanUndo = false; recoveryTransient = false
        }
    }
    func undoRecoveryCopy() {
        switch recoveryClipboard.undo() {
        case .restored: recoveryClipboardState = .restored
        case .changed: recoveryClipboardState = .preserved
        case .failed: recoveryClipboardState = .restoreFailed
        }
        recoveryCanUndo = false
        #if DEBUG
        traceRecoveryPreview("undo")
        #endif
    }
    #if DEBUG
    private func traceRecoveryPreview(_ event: String) {
        guard let board = recoveryPreviewBoard else { return }
        let value: [String: Any] = ["event": event, "seconds": ProcessInfo.processInfo.systemUptime - recoveryPreviewStarted,
            "windowVisible": recoveryWindow?.isVisible == true, "windowKey": recoveryWindow?.isKeyWindow == true,
            "width": recoveryWindow?.frame.width ?? 0, "height": recoveryWindow?.frame.height ?? 0,
            "appActive": NSApp.isActive, "copied": board.string(forType: .string) == recoveryResult?.text,
            "originalRestored": board.string(forType: .string) == "Vorheriger Testinhalt" && board.string(forType: .html) == "<b>Vorheriger Testinhalt</b>",
            "canUndo": recoveryCanUndo, "hasResult": recoveryResult != nil, "failure": recoveryFailureTitle != nil,
            "countdownRemaining": recoveryCountdownRemaining, "countdownPaused": recoveryCountdownPaused,
            "state": state.rawValue, "shortcutEnabled": hotkey.enabled, "pillVisible": pill?.panel.isVisible == true,
            "generalUnchanged": NSPasteboard.general.changeCount == recoveryPreviewGeneralCount]
        if let data = try? JSONSerialization.data(withJSONObject: value, options: [.sortedKeys]) {
            FileHandle.standardOutput.write(Data("RECOVERY_PREVIEW ".utf8) + data + Data("\n".utf8))
        }
    }
    #endif
    func windowWillClose(_ notification: Notification) {
        if let window = notification.object as? NSWindow, window === settingsWindow {
            meeting.stopCapture()
            settingsOpen = false; updatePillVisibility(); return
        }
        guard let window = notification.object as? NSWindow, window === recoveryWindow else { return }
        recoveryTimer?.invalidate(); recoveryTimer = nil; recoveryCountdown = nil; recoveryTransient = false
        recoveryHovered = false
        recoveryCountdownRemaining = 0; recoveryCountdownPaused = false
        guard sessionID == nil, state == .error else { return }
        state = .paused; errorMessage = nil; updateHotkey()
    }
    func closeRecovery() {
        recoveryWindow?.close()
        #if DEBUG
        traceRecoveryPreview("closed")
        #endif
    }
    func dismissError() {
        errorMessage = nil
        guard sessionID == nil, state == .error else { return }
        recoveryWindow?.close(); state = .paused; updateHotkey()
    }
    func copyResult(at index: Int) {
        guard results.indices.contains(index) else { return }
        recoverySelection = results[index].id; recoveryTransient = true
        copyRecoveryText(results[index], explicit: true)
        // Copy-last is an explicit action. It may copy a labelled partial result;
        // only complete new results enter the automatic-copy path above.
        showRecovery(activate: false, resultID: results[index].id, transient: recoveryCanUndo)
    }
    func saveKey(_ key: String) { do { try KeychainStorage().setKey(key) } catch { errorMessage = "API-Schlüssel konnte nicht im Schlüsselbund gespeichert werden." } }
    func setLogin(_ enabled: Bool) {
        do { if enabled { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() } } catch { errorMessage = "Autostart konnte nicht geändert werden: \(error.localizedDescription)" }
        loginEnabled = SMAppService.mainApp.status == .enabled
        if enabled && SMAppService.mainApp.status == .requiresApproval { errorMessage = "Der Autostart wartet auf deine Freigabe unter macOS → Anmeldeobjekte."; SMAppService.openSystemSettingsLoginItems() }
    }
    func exportSettings() {
        let panel = NSSavePanel(); panel.nameFieldStringValue = "AInauten-Voice-Einstellungen.json"
        if panel.runModal() == .OK, let url = panel.url { Task { do { try await store.export(to: url) } catch { errorMessage = error.localizedDescription } } }
    }
    func importDictionaryCSV() {
        let panel = NSOpenPanel(); panel.title = L10n.text("dialog.dictionaryCSV"); panel.allowsMultipleSelection = false
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            let handle = try FileHandle(forReadingFrom: url); defer { try? handle.close() }
            let data = try handle.read(upToCount: 10 * 1024 * 1024 + 1) ?? Data()
            let preview = try DictionaryCSV.preview(data: data)
            let merged = preview.merged(with: document.dictionary)
            let alert = NSAlert(); alert.messageText = L10n.text("dialog.csvReview")
            alert.informativeText = L10n.text("dialog.csvSummary", merged.added.formatted(), (preview.entries.count - merged.added).formatted(), preview.skipped.formatted())
            alert.addButton(withTitle: L10n.text("dialog.import")); alert.addButton(withTitle: L10n.text("common.cancel"))
            if alert.runModal() == .alertFirstButtonReturn { document.dictionary = merged.entries; importFailed = false; importReceipt = "\(merged.added) CSV-Einträge importiert, vorhandene Änderungen erhalten." }
        } catch { errorMessage = error.localizedDescription }
    }
    func importSettings() {
        guard !meeting.busy else { return }
        let panel = NSOpenPanel(); panel.allowsMultipleSelection = false; panel.allowedContentTypes = [.json]
        panel.title = L10n.text("dialog.settingsImport")
        guard panel.runModal() == .OK, let url = panel.url else { return }
        Task {
            do {
                let imported = try await store.importDocument(from: url)
                // A settings import replaces everything. Confirm with counts and keep the previous state.
                let alert = NSAlert(); alert.messageText = L10n.text("dialog.replaceSettings")
                alert.informativeText = L10n.text("dialog.settingsSummary", imported.dictionary.count.formatted(), document.dictionary.count.formatted())
                alert.addButton(withTitle: L10n.text("dialog.replace")); alert.addButton(withTitle: L10n.text("common.cancel"))
                guard alert.runModal() == .alertFirstButtonReturn else { return }
                let stamp = ISO8601DateFormatter().string(from: Date()).replacingOccurrences(of: ":", with: "-")
                let backup = ModelPaths.support.appendingPathComponent("settings-before-import-\(stamp).json")
                try await store.export(to: backup)
                document = imported; importFailed = false
                importReceipt = "Einstellungen importiert. Der vorherige Stand liegt als \(backup.lastPathComponent) im Datenordner. Cloud bleibt aus; aktiviere sie bei Bedarf unter Text & Stil."
            } catch { errorMessage = error.localizedDescription }
        }
    }
    private func scheduleSave() {
        guard !loading && !previewMode else { return }; saveTask?.cancel()
        saveTask = Task { try? await Task.sleep(for: .milliseconds(200)); guard !Task.isCancelled else { return }; do { try await store.save(document) } catch { errorMessage = "Einstellungen konnten nicht gespeichert werden: \(error.localizedDescription)" } }
    }
}


/// One capture owns its own asynchronous initialization and immutable settings.
/// Late worker callbacks must never use the currently recording job's state.
@MainActor private final class QueuedCaptureJob {
    let id = UUID()
    let settings: VoiceWisprCore.Settings
    let dictionary: [DictionaryEntry]
    let capturedAt = Date()
    var focus: FocusSnapshot?
    var history: HistoryCaptureContext?
    var pipeline: ProcessingPipeline?
    var initialization: Task<Void, Never>?
    var append: Task<Void, Never>?
    var accepted = 0
    var blocks: [Int: [Float]] = [:]
    var samples: [Float] = []
    var failure: Error?
    var stopped = false
    var followsConfirmedInsertion = false
    var style: TextStyle { settings.style(for: focus?.bundleID) }
    var languages: [String] { DictationProcessingRoute(settings: settings, style: style).languages }
    init(settings: VoiceWisprCore.Settings, dictionary: [DictionaryEntry]) { self.settings = settings; self.dictionary = dictionary }
}

extension AppModel {
    private func makeQueuedPipeline(for job: QueuedCaptureJob) throws -> ProcessingPipeline {
        let route = DictationProcessingRoute(settings: job.settings, style: job.style)
        let selectedFormatter = try route.selectFormatter(local: formatter) {
            guard let endpoint = URL(string: job.settings.cloudEndpoint) else { throw VoiceError.message("Ungültige Cloud-Adresse") }
            let key = try CloudRecipient.authorizedKey(for: endpoint)
            return CloudFormatter(endpoint: endpoint, model: job.settings.cloudModel, key: key)
        }
        let selectedSpeech: any SpeechTranscribing = job.settings.usesSwissGerman ? swissSpeech : speech
        return ProcessingPipeline(speech: selectedSpeech, formatter: selectedFormatter)
    }
    private func startQueuedCapture() {
        guard !audioFileBusy, !quitting, !loading, !preparing, modelsReady, (!swissEnabled || swissReady), microphoneGranted,
              accessibilityGranted, !conflict, !document.settings.paused, sessionID == nil else { return }
        guard queuedDrafts.count < 32 else {
            status = L10n.text("dictation.queue.collectFirst"); return
        }
        if !hasQueuedWork {
            // A completed failed series stays recoverable, but must not disable
            // automatic insertion for a new, independently captured target.
            dictationQueue.resetBatchIfIdle()
            queuedInsertionAnchor = nil
            if queuedDrafts.isEmpty { dictationQueueFailures = 0 }
        }
        let job = QueuedCaptureJob(settings: document.settings, dictionary: document.dictionary)
        guard dictationQueue.reserve(job.id) else {
            status = L10n.text("dictation.queue.full"); return
        }
        let stream = dictationQueue.entries.count == 1 && dictationQueueTask == nil
        dictationJobs[job.id] = job; queuedCapture = job; sessionID = job.id
        pendingDictationCount = dictationQueue.entries.count
        closeRecovery(); errorMessage = nil; captureReady = false
        quietDeliveryFeedback = false; sleepInterrupted = false; practiceSession = false; originalRequested = false
        recordingDelayed = false
        captureStartupMilliseconds = nil; elapsed = 0; level = 0
        spectrumMeter = AudioSpectrumMeter()
        spectrumLevels = [Float](repeating: 0, count: AudioSpectrumMeter.bandCount)
        state = .recording; status = L10n.text("dictation.queue.recording")
        hotkey.cancellationEnabled = true
        let requestedAt = ProcessInfo.processInfo.systemUptime
        let targetPID = NSWorkspace.shared.frontmostApplication?.processIdentifier
        job.initialization = Task { [weak self] in
            guard let self else { return }
            if let targetPID { job.focus = await FocusSnapshot.captureWithRetry(expectedPID: targetPID) }
            guard self.queuedCapture?.id == job.id, !job.stopped, !Task.isCancelled else { return }
            if let anchor = self.queuedInsertionAnchor, job.focus?.matches(anchor) == true { job.followsConfirmedInsertion = true }
            let style = job.settings.style(for: job.focus?.bundleID)
            job.history = HistoryCaptureContext(date: job.capturedAt, style: style,
                bundleID: job.focus?.bundleID,
                appName: job.focus.flatMap { NSRunningApplication(processIdentifier: $0.pid)?.localizedName },
                enabled: job.settings.historyEnabled ?? true)
            do {
                if stream { job.pipeline = try self.makeQueuedPipeline(for: job) }
                await self.mediaPlayback.pause(for: job.id)
                guard !Task.isCancelled else { return }
                if job.stopped {
                    if let pipeline = job.pipeline {
                        try await pipeline.start(sessionID: job.id, style: style, dictionary: job.dictionary, languages: job.languages)
                    }
                    return
                }
                guard self.queuedCapture?.id == job.id else { return }
                let offsets = CaptureSampleOffsets()
                try self.capture.start(onSamples: { [weak self] samples in
                    let rms = sqrt(samples.reduce(Float(0)) { $0 + $1 * $1 } / Float(max(1, samples.count)))
                    let level = min(1, rms * 8)
                    let receivedAt = ProcessInfo.processInfo.systemUptime
                    let offset = offsets.reserve(samples.count)
                    Task { @MainActor in
                        guard let self, self.queuedCapture?.id == job.id, !job.stopped else { return }
                        self.level = level
                        self.receivedCaptureAudio(session: job.id, offset: offset, count: samples.count,
                            receivedAt: receivedAt, requestedAt: requestedAt)
                        self.spectrumLevels = self.spectrumMeter.levels(for: samples)
                        guard let pipeline = job.pipeline else { return }
                        job.blocks[offset] = samples
                        while let contiguous = job.blocks.removeValue(forKey: job.accepted) {
                            job.accepted += contiguous.count
                            let prior = job.append, initialization = job.initialization
                            job.append = Task {
                                await prior?.value; await initialization?.value
                                guard !Task.isCancelled, job.failure == nil else { return }
                                do { try await pipeline.append(samples: contiguous) }
                                catch { job.failure = error }
                            }
                        }
                    }
                }, onLevel: { _ in }, onError: { [weak self] error in
                    Task { @MainActor in
                        guard let self, self.queuedCapture?.id == job.id else { return }
                        job.failure = error; self.stopQueuedCapture()
                    }
                }, onCompletion: { [weak self] in
                    Task { @MainActor in if self?.queuedCapture?.id == job.id { self?.stopQueuedCapture() } }
                })
                self.startedAt = ProcessInfo.processInfo.systemUptime
                self.clock = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in
                    Task { @MainActor in
                        guard let self, self.queuedCapture?.id == job.id else { return }
                        self.elapsed = ProcessInfo.processInfo.systemUptime - self.startedAt
                        if self.elapsed >= 1200 { self.stopQueuedCapture() }
                    }
                }
                if let pipeline = job.pipeline {
                    try await pipeline.start(sessionID: job.id, style: style, dictionary: job.dictionary, languages: job.languages)
                }
            } catch {
                job.failure = error
                if self.queuedCapture?.id == job.id { self.stopQueuedCapture() }
            }
        }
    }
    private func stopQueuedCapture() {
        guard let job = queuedCapture else { return }
        job.stopped = true; job.samples = capture.stop(); mediaPlayback.resume(for: job.id)
        captureReady = false; clock?.invalidate(); clock = nil; level = 0
        queuedCapture = nil; sessionID = nil; hotkey.reset()
        _ = dictationQueue.captured(job.id)
        state = .processing; status = dictationQueueStatus
        updateHotkey(); drainDictationQueue()
    }
    private func drainDictationQueue() {
        guard dictationQueueTask == nil else { return }
        let generation = dictationQueueGeneration
        dictationQueueTask = Task { [weak self] in
            guard let self else { return }
            while !Task.isCancelled, self.dictationQueueGeneration == generation,
                  let id = self.dictationQueue.beginNext(), let job = self.dictationJobs[id] {
                await job.initialization?.value; await job.append?.value
                guard !Task.isCancelled, self.dictationQueueGeneration == generation else { return }
                do {
                    if let failure = job.failure { throw failure }
                    guard !job.samples.isEmpty else { throw SpeechInputError.tooShort }
                    let pipeline: ProcessingPipeline
                    if let existing = job.pipeline { pipeline = existing }
                    else {
                        pipeline = try self.makeQueuedPipeline(for: job)
                        job.pipeline = pipeline
                        try await pipeline.start(sessionID: id, style: job.settings.style(for: job.focus?.bundleID),
                            dictionary: job.dictionary, languages: job.languages)
                    }
                    guard job.accepted <= job.samples.count else { throw SpeechDecoderError.invalidOutput }
                    if job.accepted < job.samples.count {
                        try await pipeline.append(samples: Array(job.samples.dropFirst(job.accepted)))
                    }
                    job.samples = []; job.blocks = [:]
                    let result = try await pipeline.finish()
                    guard !Task.isCancelled, self.dictationQueueGeneration == generation else { return }
                    if !result.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                        await self.completeQueuedJob(job, result: result, generation: generation)
                    }
                } catch let partial as PartialDictationError {
                    guard self.dictationQueueGeneration == generation else { return }
                    self.dictationQueue.suppressAutomaticDelivery()
                    self.queuedDrafts.append(partial.result)
                    self.results.insert(partial.result, at: 0); self.results = Array(self.results.prefix(5))
                    if let context = job.history { self.recordHistory(partial.result, context: context, delivery: .notAttempted) }
                } catch is SpeechInputError {
                    // A short tap or silence is not a missing text. Keep later
                    // recordings usable without opening a global error window.
                    if self.queuedCapture == nil { self.status = "Keine Sprache erkannt" }
                } catch is CancellationError {
                    if self.dictationQueueGeneration == generation { self.dictationQueue.suppressAutomaticDelivery() }
                }
                catch {
                    guard self.dictationQueueGeneration == generation else { return }
                    self.dictationQueue.suppressAutomaticDelivery()
                    self.dictationQueueFailures += 1
                    self.reports.record(component: .recognition, code: .processingFailed)
                    if self.queuedCapture == nil {
                        self.errorMessage = error.localizedDescription
                        self.status = L10n.text("dictation.queue.failed")
                    }
                }
                guard self.dictationQueueGeneration == generation else { return }
                if let pipeline = job.pipeline { await pipeline.cancel() }
                self.dictationJobs.removeValue(forKey: id); self.dictationQueue.finish(id)
                self.pendingDictationCount = self.dictationQueue.entries.count
            }
            guard self.dictationQueueGeneration == generation else { return }
            self.dictationQueueTask = nil
            if self.queuedCapture == nil, self.recoveryWindow?.isVisible != true { self.state = .paused; self.updateHotkey() }
        }
    }
    private func completeQueuedJob(_ job: QueuedCaptureJob, result: DictationResult, generation: UUID) async {
        var outcome = DeliveryOutcome(.notAttempted, reason: L10n.text("dictation.queue.saved"))
        let text: String
        if job.followsConfirmedInsertion, let target = job.focus {
            text = DeliveryVerification.queuedContinuationText(result.text, baseline: target.baseline, selection: target.selectedRange)
        } else { text = result.text }
        if result.isComplete && !conflict && !document.settings.paused && dictationQueue.mayAutomaticallyDeliver(job.id) {
            let delivery = Task { await DeliveryCoordinator().deliver(text: text, to: job.focus,
                allowClipboard: job.settings.usesClipboardForInsertion,
                recordingInProgress: { self.queuedCapture != nil },
                insertionAllowed: { self.dictationQueueGeneration == generation && !self.conflict
                    && !self.document.settings.paused && self.dictationQueue.mayAutomaticallyDeliver(job.id) }) }
            queuedDeliveryTask = delivery
            outcome = await delivery.value
            guard dictationQueueGeneration == generation, !Task.isCancelled else { return }
            queuedDeliveryTask = nil
        }
        guard dictationQueueGeneration == generation, !Task.isCancelled else { return }
        results.insert(result, at: 0); results = Array(results.prefix(5))
        // The write already happened. Retain its history even if cancellation
        // arrives while waiting for the editor's delayed caret readback.
        if let context = job.history { recordHistory(result, context: context, delivery: outcome.status) }
        if outcome.status == .confirmed, let previous = job.focus {
            let advanced = await previous.afterConfirmedInsertion(text)
            guard dictationQueueGeneration == generation, !Task.isCancelled else { return }
            if let advanced {
                queuedInsertionAnchor = advanced
                // A second microphone capture may have snapshotted the same
                // caret before this first insertion. Advance only exact matches,
                // using a fresh, verified observation of our own complete write.
                for next in dictationJobs.values where next.id != job.id {
                    if next.focus?.matches(previous) == true { next.focus = advanced; next.followsConfirmedInsertion = true }
                    else if next.focus?.matches(advanced) == true { next.followsConfirmedInsertion = true }
                }
            } else {
                dictationQueue.suppressAutomaticDelivery()
            }
        } else {
            // Never pass a missing/uncertain predecessor or retry an ambiguous
            // paste. Preserve this and all following results, even with history off.
            dictationQueue.suppressAutomaticDelivery()
            queuedDrafts.append(result)
            if !dictationQueue.overlaps && queuedCapture == nil { presentDelivery(outcome, result: result) }
        }
    }
    private func cancelQueuedWork() {
        guard hasQueuedWork else { return }
        dictationQueueGeneration = UUID(); queuedDeliveryTask?.cancel(); queuedDeliveryTask = nil
        queuedInsertionAnchor = nil
        dictationQueueTask?.cancel(); dictationQueueTask = nil
        for job in dictationJobs.values {
            job.initialization?.cancel(); job.append?.cancel()
            if let pipeline = job.pipeline { Task { await pipeline.cancel() } }
        }
        queuedCapture = nil; dictationJobs = [:]; dictationQueue.cancelAll(); pendingDictationCount = 0
    }
    var dictationQueueStatus: String {
        if queuedCapture != nil { return L10n.text("dictation.queue.recording") }
        return dictationQueue.canCapture ? L10n.text("dictation.queue.processing", String(pendingDictationCount)) : L10n.text("dictation.queue.full")
    }
    func copyQueuedDrafts() {
        guard !queuedDrafts.isEmpty else { return }
        let combined = DictationResult(id: UUID(), text: queuedCombinedText,
            original: queuedDrafts.map(\.original).joined(separator: "\n\n"),
            usedFallback: queuedDrafts.contains { $0.usedFallback },
            duration: queuedDrafts.reduce(0) { $0 + $1.duration }, isComplete: queuedDrafts.allSatisfy { $0.isComplete })
        guard recoveryClipboard.copy(combined.text, transient: false) == .copied else {
            status = L10n.text("dictation.queue.copyFailed"); return
        }
        results.insert(combined, at: 0); results = Array(results.prefix(5))
        queuedDrafts = []; if !hasQueuedWork { dictationQueue.resetBatchIfIdle() }
        status = L10n.text("dictation.queue.copied")
    }
}
