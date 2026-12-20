import AppKit
import AVFoundation
import CoreAudio

/// A HAL process is narrower than a bundle identifier. Two browser audio
/// helpers can have the same bundle ID. Never switch to a replacement helper.
public struct MeetingAudioSource: Identifiable, Hashable, Sendable {
    public let id: String
    public let name: String
    public let pid: pid_t
    let objectID: AudioObjectID

    init?(objectID: AudioObjectID, pid: pid_t, bundleID: String, displayName: String?,
          launched: Date?, outputActive: Bool) {
        guard objectID != kAudioObjectUnknown, pid > 0, pid != getpid(), outputActive,
              !bundleID.isEmpty, bundleID != "com.mediapublishing.VoiceWispr",
              bundleID != Bundle.main.bundleIdentifier else { return nil }
        self.objectID = objectID
        self.pid = pid
        let label = displayName?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        name = label.isEmpty ? bundleID : label
        id = "\(objectID):\(pid):\(bundleID):\(launched?.timeIntervalSince1970 ?? 0)"
    }

    @available(macOS 14.2, *)
    func tapDescription() -> CATapDescription {
        let description = CATapDescription(monoMixdownOfProcesses: [objectID])
        description.name = "AInauten Voice"
        description.isPrivate = true
        description.muteBehavior = .unmuted
        if #available(macOS 26.0, *) { description.isProcessRestoreEnabled = false }
        return description
    }

    static func available() -> [Self] {
        guard #available(macOS 14.2, *) else { return [] }
        let system = AudioObjectID(kAudioObjectSystemObject)
        var address = address(kAudioHardwarePropertyProcessObjectList)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size) == noErr,
              size > 0, size < 1_048_576 else { return [] }
        let stride = MemoryLayout<AudioObjectID>.stride
        guard Int(size) % stride == 0 else { return [] }
        var ids = [AudioObjectID](repeating: 0, count: Int(size) / stride)
        let read = ids.withUnsafeMutableBytes { bytes in
            guard let base = bytes.baseAddress else { return false }
            return AudioObjectGetPropertyData(system, &address, 0, nil, &size, base) == noErr &&
                   size <= bytes.count && Int(size) % stride == 0
        }
        guard read else { return [] }
        return ids.prefix(Int(size) / stride).compactMap { lookup($0, requireOutput: true) }
            .sorted {
                let order = $0.name.localizedStandardCompare($1.name)
                return order == .orderedSame ? $0.pid < $1.pid : order == .orderedAscending
            }
    }

    static func lookup(_ objectID: AudioObjectID, requireOutput: Bool) -> Self? {
        guard let pid = property(objectID, kAudioProcessPropertyPID, pid_t(0)), pid > 0,
              !requireOutput || property(objectID, kAudioProcessPropertyIsRunningOutput, UInt32(0)) == 1 else { return nil }
        let app = NSRunningApplication(processIdentifier: pid)
        let identifier = property(objectID, kAudioProcessPropertyBundleID, Optional<Unmanaged<CFString>>.none)
        let halID = (identifier.flatMap { $0 }?.takeRetainedValue() as String?) ?? ""
        let bundleID = halID.isEmpty ? (app?.bundleIdentifier ?? "") : halID
        return Self(objectID: objectID, pid: pid, bundleID: bundleID, displayName: app?.localizedName,
                    launched: app?.launchDate, outputActive: true)
    }

    private static func address(_ selector: AudioObjectPropertySelector) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: kAudioObjectPropertyScopeGlobal,
                                   mElement: kAudioObjectPropertyElementMain)
    }

    static func property<T>(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector, _ initial: T) -> T? {
        var address = address(selector), value = initial
        var size = UInt32(MemoryLayout<T>.size)
        let status = withUnsafeMutablePointer(to: &value) {
            AudioObjectGetPropertyData(object, &address, 0, nil, &size, $0)
        }
        return status == noErr && size == MemoryLayout<T>.size ? value : nil
    }
}

/// Only the serial capture queue mutates this track. Preserve leading silence
/// and holes in the device timeline instead of shifting later words forward.
struct MeetingAudioTrack {
    private(set) var samples: [Float] = []
    private(set) var hasSignal = false
    let limit: Int

    init(limit: Int = MeetingTranscription.maximumDuration * 16_000) {
        self.limit = min(max(0, limit), MeetingTranscription.maximumDuration * 16_000)
    }

    mutating func append(_ pcm: [Float], at offset: Int?) {
        guard !pcm.isEmpty, samples.count < limit else { return }
        // Avoid repeatedly copying long recordings and blocking the capture queue.
        if samples.isEmpty { samples.reserveCapacity(limit) }
        let position = min(limit, max(0, offset ?? samples.count))
        // Tolerate resampler priming and up to 10 ms of timestamp jitter.
        if position > samples.count && (samples.isEmpty || position - samples.count > 160) {
            samples.append(contentsOf: repeatElement(0, count: position - samples.count))
        }
        let overlap = samples.count - position
        let skip = overlap > 160 ? min(overlap, pcm.count) : 0
        for sample in pcm.dropFirst(skip).prefix(limit - samples.count) {
            let normalized = sample.isFinite ? max(-1, min(1, sample)) : 0
            if abs(normalized) >= 0.0001 { hasSignal = true }
            samples.append(normalized)
        }
    }
}

/// Supply bounded mono blocks to AVAudioConverter. Large hardware buffers
/// can otherwise leave hundreds of frames pending at stop and look like gaps.
final class MeetingAudioConverter {
    private let converter = AudioCaptureConverter()

    func samples(_ data: Data, format: AVAudioFormat) throws -> [Float] {
        let stride = MemoryLayout<Float>.stride
        let frames = data.count / stride
        let capacity = min(512, frames)
        guard capacity > 0, data.count % stride == 0, format.channelCount == 1,
              format.commonFormat == .pcmFormatFloat32,
              let pcm = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(capacity)),
              let channel = pcm.floatChannelData?[0] else { throw MeetingTapError.unavailable }
        var converted: [Float] = []
        var cursor = data.startIndex
        while cursor < data.endIndex {
            let count = min(capacity * stride, data.endIndex - cursor)
            pcm.frameLength = AVAudioFrameCount(count / stride)
            data.copyBytes(to: UnsafeMutableRawBufferPointer(start: channel, count: count),
                           from: cursor..<(cursor + count))
            converted.append(contentsOf: try converter.samples(from: pcm))
            cursor += count
        }
        return converted
    }
}

public final class MeetingAppAudio: @unchecked Sendable {
    public init() {}
    public static func sources() -> [MeetingAudioSource] { MeetingAudioSource.available() }
    private let lock = NSLock()
    private var current: MeetingTapSession?
    private let queue = DispatchQueue(label: "com.mediapublishing.voice.meeting.app-audio", qos: .userInitiated)

    public var hasSignal: Bool { lock.withLock { current?.hasSignal ?? false } }

    public func start(source: MeetingAudioSource, onError: @escaping @Sendable () -> Void) async throws {
        let session = MeetingTapSession(queue: queue, source: source, onError: onError)
        try lock.withLock {
            guard current == nil else { throw MeetingTapError.unavailable }
            current = session
        }
        do {
            try await withTaskCancellationHandler {
                try await session.start()
                try Task.checkCancellation()
            } onCancel: { session.cancel() }
        } catch {
            session.cancel()
            lock.withLock { if current === session { current = nil } }
            throw error
        }
    }

    public func stop() async -> [Float] {
        guard let session = lock.withLock({ current }) else { return [] }
        let samples = await session.stop()
        lock.withLock { if current === session { current = nil } }
        return samples
    }

    deinit { current?.cancel() }
}

private enum MeetingTapError: Error { case unavailable }

/// Native resources and conversion are confined to queue. Cancellation can
/// independently dismiss a pending start while macOS is showing its prompt.
final class MeetingTapSession: @unchecked Sendable {
    private let queue: DispatchQueue
    private let source: MeetingAudioSource
    private let onError: @Sendable () -> Void
    private let lock = NSLock()
    private var cancelled = false
    private var pending: CheckedContinuation<Void, Error>?
    private var started = false
    private var signal = false
    var hasSignal: Bool { lock.withLock { signal } }

    private var tap: AudioObjectID = 0
    private var aggregate: AudioObjectID = 0
    private var io: AudioDeviceIOProcID?
    private var timer: DispatchSourceTimer?
    private var anchor: UInt64 = 0
    private var latest = DispatchTime.now()
    private let converter = MeetingAudioConverter()
    private var track = MeetingAudioTrack()
    private let slots = DispatchSemaphore(value: 16)
    private let failureSlot = DispatchSemaphore(value: 1)
    private var lastActive = DispatchTime.now()

    init(queue: DispatchQueue, source: MeetingAudioSource, onError: @escaping @Sendable () -> Void) {
        self.queue = queue
        self.source = source
        self.onError = onError
    }

    func start() async throws {
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            guard lock.withLock({ if cancelled { return false }; pending = continuation; return true }) else {
                continuation.resume(throwing: CancellationError())
                return
            }
            queue.async { [self] in
                do {
                    guard #available(macOS 14.2, *) else { throw MeetingTapError.unavailable }
                    try open()
                    let completion = lock.withLock {
                        defer { pending = nil }
                        started = !cancelled
                        return pending
                    }
                    guard let completion else { close(); return }
                    completion.resume()
                } catch {
                    close()
                    let completion = lock.withLock { defer { pending = nil }; return pending }
                    completion?.resume(throwing: error)
                }
            }
        }
    }

    @discardableResult
    func cancel() -> Bool {
        let (completion, wasRunning) = lock.withLock {
            cancelled = true
            defer { pending = nil }
            return (pending, started)
        }
        completion?.resume(throwing: CancellationError())
        queue.async { self.close() }
        return wasRunning
    }

    func stop() async -> [Float] {
        guard cancel() else { return [] }
        return await withCheckedContinuation { continuation in
            queue.async { continuation.resume(returning: self.track.samples) }
        }
    }

    private func checkSource() throws {
        guard !lock.withLock({ cancelled }), MeetingAudioSource.lookup(source.objectID, requireOutput: true)?.id == source.id
        else { throw MeetingTapError.unavailable }
    }

    @available(macOS 14.2, *)
    private func open() throws {
        try checkSource()
        let description = source.tapDescription()
        guard !description.isExclusive, description.processes == [source.objectID],
              AudioHardwareCreateProcessTap(description, &tap) == noErr, tap != 0 else { throw MeetingTapError.unavailable }
        try checkSource()
        guard let uid = MeetingAudioSource.property(tap, kAudioTapPropertyUID, Optional<Unmanaged<CFString>>.none) ?? nil
        else { throw MeetingTapError.unavailable }
        let device: [String: Any] = [
            kAudioAggregateDeviceNameKey: "AInauten Voice",
            kAudioAggregateDeviceUIDKey: UUID().uuidString,
            kAudioAggregateDeviceIsPrivateKey: true,
            kAudioAggregateDeviceTapAutoStartKey: false,
            kAudioAggregateDeviceTapListKey: [[kAudioSubTapUIDKey: uid.takeRetainedValue() as String,
                                               kAudioSubTapDriftCompensationKey: true]]
        ]
        guard AudioHardwareCreateAggregateDevice(device as CFDictionary, &aggregate) == noErr, aggregate != 0,
              var stream = MeetingAudioSource.property(tap, kAudioTapPropertyFormat, AudioStreamBasicDescription()),
              stream.mFormatID == kAudioFormatLinearPCM, stream.mChannelsPerFrame == 1,
              stream.mBytesPerFrame == 4, (8_000...192_000).contains(stream.mSampleRate),
              let format = AVAudioFormat(streamDescription: &stream), format.commonFormat == .pcmFormatFloat32
        else { throw MeetingTapError.unavailable }
        try checkSource()
        let status = AudioDeviceCreateIOProcIDWithBlock(&io, aggregate, nil) { [weak self] _, audio, time, _, _ in
            guard let self else { return }
            guard audio.pointee.mNumberBuffers == 1 else { self.scheduleFailure(); return }
            let buffer = audio.pointee.mBuffers
            let length = Int(buffer.mDataByteSize)
            guard length > 0 else { return }
            guard buffer.mNumberChannels == 1, length % 4 == 0,
                  length <= 262_144, let bytes = buffer.mData, self.slots.wait(timeout: .now()) == .success else {
                self.scheduleFailure()
                return
            }
            // HAL owns the buffer until this callback returns. Never block its
            // thread on conversion, an unbounded queue or a device teardown.
            let copy = Data(bytes: bytes, count: length)
            let host = time.pointee.mFlags.contains(.hostTimeValid) ? time.pointee.mHostTime : nil
            self.queue.async {
                defer { self.slots.signal() }
                self.consume(copy, format: format, host: host)
            }
        }
        guard status == noErr, let io, AudioDeviceStart(aggregate, io) == noErr else { throw MeetingTapError.unavailable }
        try checkSource()
        anchor = mach_absolute_time()
        latest = .now()
        lastActive = latest
        let monitor = DispatchSource.makeTimerSource(queue: queue)
        monitor.schedule(deadline: .now() + 1, repeating: 1)
        monitor.setEventHandler { [weak self] in
            guard let self else { return }
            // An aggregate can keep feeding zeroes after its source stops.
            // Allow short route interruptions but never retarget the tap.
            let now = DispatchTime.now()
            let id = self.source.objectID
            if MeetingAudioSource.property(id, kAudioProcessPropertyIsRunningOutput, UInt32(0)) == 1 {
                self.lastActive = now
            }
            if now > self.latest + 5 || now > self.lastActive + 5 ||
                MeetingAudioSource.lookup(id, requireOutput: false)?.id != self.source.id ||
                MeetingAudioSource.property(self.tap, kAudioTapPropertyFormat, AudioStreamBasicDescription())?.mSampleRate != format.sampleRate {
                self.fail()
            }
        }
        timer = monitor
        monitor.resume()
    }

    private func consume(_ data: Data, format: AVAudioFormat, host: UInt64?) {
        guard io != nil else { return }
        if let host, host < anchor { return }
        do {
            let converted = try converter.samples(data, format: format)
            let offset = host.map { Int((AVAudioTime.seconds(forHostTime: max($0, anchor) - anchor) * 16_000).rounded()) }
            track.append(converted, at: offset)
            latest = .now()
            if track.hasSignal && !hasSignal { lock.withLock { signal = true } }
            if track.samples.count == track.limit { close() }
        } catch { fail() }
    }

    private func scheduleFailure() {
        if failureSlot.wait(timeout: .now()) == .success {
            queue.async { self.fail() }
        }
    }

    private func fail() {
        guard io != nil else { return }
        close()
        if !lock.withLock({ cancelled }) { onError() }
    }

    private func close() {
        timer?.cancel()
        timer = nil
        if let io {
            AudioDeviceStop(aggregate, io)
            AudioDeviceDestroyIOProcID(aggregate, io)
            self.io = nil
        }
        if aggregate != 0 {
            AudioHardwareDestroyAggregateDevice(aggregate)
            aggregate = 0
        }
        if #available(macOS 14.2, *), tap != 0 {
            AudioHardwareDestroyProcessTap(tap)
            tap = 0
        }
    }
}
