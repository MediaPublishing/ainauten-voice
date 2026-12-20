import AVFoundation
import CoreAudio
import XCTest
@testable import VoiceWisprCore

final class MeetingAppAudioTests: XCTestCase {
    private func source(object: AudioObjectID = 12, pid: pid_t = 999_999,
                        bundle: String = "org.example.Browser.helper", name: String? = " Browser Helper ",
                        launch: TimeInterval = 1, active: Bool = true) -> MeetingAudioSource? {
        MeetingAudioSource(objectID: object, pid: pid, bundleID: bundle, displayName: name,
                           launched: Date(timeIntervalSince1970: launch), outputActive: active)
    }

    func testOnlyIdentifiableExternalOutputSourcesAreEligible() throws {
        XCTAssertNil(source(object: kAudioObjectUnknown))
        XCTAssertNil(source(pid: 0))
        XCTAssertNil(source(pid: getpid()))
        XCTAssertNil(source(bundle: "com.mediapublishing.VoiceWispr"))
        XCTAssertNil(source(bundle: ""))
        XCTAssertNil(source(active: false))
        let helper = try XCTUnwrap(source())
        XCTAssertEqual(helper.name, "Browser Helper")
        XCTAssertEqual(source(name: nil)?.name, "org.example.Browser.helper")
        XCTAssertEqual(source(name: "Browser")?.id, helper.id)
        XCTAssertFalse(source(launch: 2)?.id == helper.id)
        XCTAssertFalse(source(pid: 999_998)?.id == helper.id)
        XCTAssertFalse(source(object: 13)?.id == helper.id)
        XCTAssertFalse(source(bundle: "org.example.Other")?.id == helper.id)
    }

    func testTapDescriptionOnlyIncludesChosenProcessAndLeavesPlaybackEnabled() throws {
        guard #available(macOS 14.2, *) else { return }
        // Construct a description only. Do not create a tap or touch the audio device.
        let tap = try XCTUnwrap(source()).tapDescription()
        XCTAssertEqual(tap.processes, [12])
        XCTAssertFalse(tap.isExclusive)
        XCTAssertTrue(tap.isPrivate)
        XCTAssertTrue(tap.isMono)
        XCTAssertEqual(tap.muteBehavior, .unmuted)
        if #available(macOS 26.0, *) { XCTAssertFalse(tap.isProcessRestoreEnabled) }
    }

    func testTrackKeepsInitialSilenceAndGapsWithoutRepeatingOldBuffers() {
        var track = MeetingAudioTrack(limit: 1_000)
        track.append([0, 0.00001], at: 200)
        XCTAssertEqual(track.samples.count, 202)
        XCTAssertEqual(track.samples.first, 0)
        XCTAssertFalse(track.hasSignal)
        track.append([0.5], at: 600)
        XCTAssertEqual(track.samples.count, 601)
        XCTAssertEqual(track.samples[599], 0)
        XCTAssertEqual(track.samples[600], 0.5)
        XCTAssertTrue(track.hasSignal)
        track.append([0.9], at: 200)
        XCTAssertEqual(track.samples.count, 601)
    }

    func testSamplesAreFiniteClippedAndBounded() {
        var track = MeetingAudioTrack(limit: 6)
        track.append([.nan, .infinity, -.infinity], at: nil)
        XCTAssertFalse(track.hasSignal)
        track.append([2, -2, 0.25, 0.8], at: nil)
        track.append([1], at: Int.max)
        XCTAssertEqual(track.samples, [0, 0, 0, 1, -1, 0.25])
        XCTAssertEqual(MeetingAudioTrack(limit: Int.max).limit, 90 * 60 * 16_000)
        var late = MeetingAudioTrack(limit: 2)
        late.append([1], at: Int.max)
        XCTAssertEqual(late.samples, [0, 0])
        XCTAssertFalse(late.hasSignal)
    }

    func testSyntheticMonoAudioIsResampledToSixteenKilohertz() throws {
        let format = try XCTUnwrap(AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 48_000,
                                                channels: 1, interleaved: false))
        let source = (0..<4800).map { 0.25 * sin(Float($0) * .pi / 24) }
        let pcm = source.withUnsafeBytes { Data($0) }
        var track = MeetingAudioTrack(limit: 20_000)
        let converter = MeetingAudioConverter()
        for index in 0..<10 {
            track.append(try converter.samples(pcm, format: format), at: index * 1600)
            XCTAssertLessThan(abs(track.samples.count - (index + 1) * 1600), 100)
        }
        XCTAssertTrue(track.hasSignal)
        XCTAssertLessThan(abs(track.samples.count - 16_000), 100)
        XCTAssertTrue(track.samples.allSatisfy { $0.isFinite && abs($0) <= 1 })
    }

    func testUnexpectedChannelLayoutAndPartialFloatsFailClosed() throws {
        let stereo = try XCTUnwrap(AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 44_100,
                                                channels: 2, interleaved: true))
        let mono = try XCTUnwrap(AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 44_100,
                                              channels: 1, interleaved: true))
        let converter = MeetingAudioConverter()
        XCTAssertThrowsError(try converter.samples(Data(count: 8), format: stereo))
        XCTAssertThrowsError(try converter.samples(Data(count: 3), format: mono))
    }

    func testStopDoesNotWaitForPendingDeviceStart() async throws {
        // Keep all HAL work suspended until the cancellation has completed.
        let queue = DispatchQueue(label: "test.meeting.pending")
        queue.suspend()
        defer { queue.resume() }
        let session = MeetingTapSession(queue: queue, source: try XCTUnwrap(source()), onError: {})
        let start = Task { try await session.start() }
        await Task.yield()
        let captured = await session.stop()
        XCTAssertTrue(captured.isEmpty)
        XCTAssertFalse(session.hasSignal)
        do {
            try await start.value
            XCTFail("A cancelled session cannot become active")
        } catch is CancellationError {}
    }
}
