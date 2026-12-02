import Foundation
import VideoToolbox
import CoreMedia

/// Hardware H.264 encoder (VideoToolbox) producing Annex-B access units.
/// Must be used from a single serial queue (the camera's video queue).
final class H264Encoder {
    /// (annexB, isKeyframe, timestampMicros)
    var onEncoded: ((Data, Bool, UInt64) -> Void)?
    /// Called when the stream dimensions change (new session).
    var onFormatChange: ((Int, Int, Int) -> Void)?

    private var session: VTCompressionSession?
    private var width: Int32 = 0
    private var height: Int32 = 0
    private var bitrate = 3_000_000
    private var fps = 30
    private var forceKeyframe = true
    private var lastKeyframePTS = CMTime.invalid
    /// Keyframe at least this often, so a lost/dropped frame never freezes the picture for long.
    private let keyframeInterval = 2.0
    private let startCode: [UInt8] = [0, 0, 0, 1]

    deinit { invalidate() }

    func setBitrate(_ bps: Int) {
        bitrate = bps
        if let session {
            VTSessionSetProperty(session, key: kVTCompressionPropertyKey_AverageBitRate,
                                 value: NSNumber(value: bps))
        }
    }

    func setFrameRate(_ newFps: Int) {
        fps = newFps
        if let session {
            VTSessionSetProperty(session, key: kVTCompressionPropertyKey_ExpectedFrameRate,
                                 value: NSNumber(value: newFps))
        }
    }

    func requestKeyframe() { forceKeyframe = true }

    func invalidate() {
        if let session {
            VTCompressionSessionCompleteFrames(session, untilPresentationTimeStamp: .invalid)
            VTCompressionSessionInvalidate(session)
        }
        session = nil
        width = 0
        height = 0
        lastKeyframePTS = .invalid
    }

    func encode(_ pixelBuffer: CVPixelBuffer, pts: CMTime) {
        let w = Int32(CVPixelBufferGetWidth(pixelBuffer))
        let h = Int32(CVPixelBufferGetHeight(pixelBuffer))
        if session == nil || w != width || h != height {
            invalidate()
            guard createSession(width: w, height: h) else { return }
            forceKeyframe = true
            onFormatChange?(Int(w), Int(h), fps)
        }
        guard let session else { return }

        // Low-latency mode doesn't always honour MaxKeyFrameInterval, so enforce it ourselves.
        if !lastKeyframePTS.isValid || (pts - lastKeyframePTS).seconds >= keyframeInterval {
            forceKeyframe = true
        }
        var props: CFDictionary?
        if forceKeyframe {
            forceKeyframe = false
            lastKeyframePTS = pts
            props = [kVTEncodeFrameOptionKey_ForceKeyFrame as String: true] as CFDictionary
        }
        let status = VTCompressionSessionEncodeFrame(session, imageBuffer: pixelBuffer, presentationTimeStamp: pts,
                                                     duration: .invalid, frameProperties: props,
                                                     infoFlagsOut: nil) { [weak self] status, _, sampleBuffer in
            guard status == noErr, let sampleBuffer, let self else { return }
            self.handleEncoded(sampleBuffer)
        }
        if status != noErr {
            // Session may be broken (e.g. after an interruption); rebuild on next frame.
            invalidate()
        }
    }

    private func createSession(width w: Int32, height h: Int32) -> Bool {
        var newSession: VTCompressionSession?
        let lowLatency = [kVTVideoEncoderSpecification_EnableLowLatencyRateControl as String: true] as CFDictionary
        var status = VTCompressionSessionCreate(allocator: nil, width: w, height: h,
                                                codecType: kCMVideoCodecType_H264,
                                                encoderSpecification: lowLatency,
                                                imageBufferAttributes: nil, compressedDataAllocator: nil,
                                                outputCallback: nil, refcon: nil,
                                                compressionSessionOut: &newSession)
        if status != noErr {
            status = VTCompressionSessionCreate(allocator: nil, width: w, height: h,
                                                codecType: kCMVideoCodecType_H264,
                                                encoderSpecification: nil,
                                                imageBufferAttributes: nil, compressedDataAllocator: nil,
                                                outputCallback: nil, refcon: nil,
                                                compressionSessionOut: &newSession)
        }
        guard status == noErr, let s = newSession else { return false }

        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_RealTime, value: kCFBooleanTrue)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ProfileLevel, value: kVTProfileLevel_H264_High_AutoLevel)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_AllowFrameReordering, value: kCFBooleanFalse)
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxKeyFrameInterval, value: NSNumber(value: fps * 2))
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration, value: NSNumber(value: 2))
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_ExpectedFrameRate, value: NSNumber(value: fps))
        VTSessionSetProperty(s, key: kVTCompressionPropertyKey_AverageBitRate, value: NSNumber(value: bitrate))
        VTCompressionSessionPrepareToEncodeFrames(s)

        session = s
        width = w
        height = h
        return true
    }

    private func handleEncoded(_ sampleBuffer: CMSampleBuffer) {
        guard let dataBuffer = CMSampleBufferGetDataBuffer(sampleBuffer) else { return }

        var isKeyframe = true
        if let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false) as? [[String: Any]],
           let first = attachments.first,
           let notSync = first[kCMSampleAttachmentKey_NotSync as String] as? Bool {
            isKeyframe = !notSync
        }

        var out = Data()
        if isKeyframe, let format = CMSampleBufferGetFormatDescription(sampleBuffer) {
            // Prepend SPS/PPS so the decoder can (re)start from any keyframe.
            var count = 0
            CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: 0,
                                                               parameterSetPointerOut: nil, parameterSetSizeOut: nil,
                                                               parameterSetCountOut: &count, nalUnitHeaderLengthOut: nil)
            for i in 0..<count {
                var ptr: UnsafePointer<UInt8>?
                var size = 0
                if CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: i,
                                                                      parameterSetPointerOut: &ptr, parameterSetSizeOut: &size,
                                                                      parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil) == noErr,
                   let ptr {
                    out.append(contentsOf: startCode)
                    out.append(ptr, count: size)
                }
            }
        }

        // AVCC (4-byte length prefixes) -> Annex-B (start codes)
        let total = CMBlockBufferGetDataLength(dataBuffer)
        guard total > 0 else { return }
        var avcc = Data(count: total)
        let copyStatus = avcc.withUnsafeMutableBytes { buf -> OSStatus in
            CMBlockBufferCopyDataBytes(dataBuffer, atOffset: 0, dataLength: total, destination: buf.baseAddress!)
        }
        guard copyStatus == noErr else { return }
        var offset = 0
        while offset + 4 <= total {
            guard let nalLen32 = avcc.readBE(UInt32.self, at: offset) else { break }
            let nalLen = Int(nalLen32)
            offset += 4
            guard nalLen > 0, offset + nalLen <= total else { break }
            out.append(contentsOf: startCode)
            out.append(avcc[offset..<(offset + nalLen)])
            offset += nalLen
        }

        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        let micros = pts.isValid ? UInt64(max(0, pts.seconds * 1_000_000)) : 0
        onEncoded?(out, isKeyframe, micros)
    }
}
