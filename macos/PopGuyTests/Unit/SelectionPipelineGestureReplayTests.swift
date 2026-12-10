// SelectionPipelineGestureReplayTests.swift
// PopGuyTests
//
// A selection signal that arrives while a gesture capture is in flight waits
// for that capture instead of cancelling it (see `gestureCaptureGeneration`
// in SelectionPipeline). The in-flight capture is simulated by setting the
// generation directly: no AX app is involved. The replay itself (when the
// capture ends) needs a finished capture, which reads a live app over AX, so
// it is not covered here.

import Testing
import CoreGraphics
@testable import PopGuy

@Suite("SelectionPipeline gesture capture replay")
@MainActor
struct SelectionPipelineGestureReplayTests {

    @Test("a signal during a gesture capture is stashed (latest pid, select-all kept); a new mouse-up drops it")
    func signalDuringGestureCaptureIsStashed() {
        let pipeline = SelectionPipeline()
        defer { pipeline.stop() }

        // A gesture capture is past its debounce and awaiting the AX worker.
        pipeline.gestureCaptureGeneration = 1

        // The app's trailing notifications arrive meanwhile. NSEvent's
        // pressedMouseButtons is 0 in the test host, so without the in-flight
        // capture each would schedule a new capture.
        pipeline.handleSignal(SelectionChangedSignal(pid: 7), isKeyboardSelectAll: true)
        pipeline.handleSignal(SelectionChangedSignal(pid: 8))

        // Stashed, not scheduled: the in-flight capture is kept, the latest pid
        // wins and the select-all flag is OR'd across the stashed signals.
        #expect(pipeline.gestureCaptureGeneration == 1)
        #expect(pipeline.pendingSignalAfterCapture?.pid == 8)
        #expect(pipeline.pendingSignalAfterCapture?.isKeyboardSelectAll == true)
        // A scheduled select-all capture would have set this carry-forward flag.
        #expect(pipeline.pendingIsKeyboardSelectAll == false)

        // A new mouse-up is a new gesture: it replaces the in-flight capture and
        // covers the stashed signal. Its debounce task is cancelled by stop().
        pipeline.handleMouseUp(clickCount: 1, location: CGPoint(x: 10, y: 10))
        #expect(pipeline.gestureCaptureGeneration == nil)
        #expect(pipeline.pendingSignalAfterCapture == nil)
    }
}
