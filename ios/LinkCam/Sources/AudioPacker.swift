import Foundation
import AVFoundation

/// Converts microphone sample buffers (whatever the hardware gives) to 48 kHz mono signed 16-bit PCM.
/// Used only from the audio capture queue.
final class AudioPacker {
    static let sampleRate: Double = 48_000
    let outputFormat = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: AudioPacker.sampleRate,
                                     channels: 1, interleaved: true)!

    private var converter: AVAudioConverter?
    private var inputFormat: AVAudioFormat?

    func convert(_ sampleBuffer: CMSampleBuffer) -> Data? {
        guard let desc = CMSampleBufferGetFormatDescription(sampleBuffer),
              let asbdPtr = CMAudioFormatDescriptionGetStreamBasicDescription(desc) else { return nil }
        var asbd = asbdPtr.pointee

        if inputFormat == nil || !Self.same(inputFormat!.streamDescription.pointee, asbd) {
            guard let fmt = AVAudioFormat(streamDescription: &asbd),
                  let conv = AVAudioConverter(from: fmt, to: outputFormat) else { return nil }
            inputFormat = fmt
            converter = conv
        }
        guard let inFmt = inputFormat, let converter else { return nil }

        let frames = AVAudioFrameCount(CMSampleBufferGetNumSamples(sampleBuffer))
        guard frames > 0, let inBuf = AVAudioPCMBuffer(pcmFormat: inFmt, frameCapacity: frames) else { return nil }
        inBuf.frameLength = frames
        let copy = CMSampleBufferCopyPCMDataIntoAudioBufferList(sampleBuffer, at: 0, frameCount: Int32(frames),
                                                                into: inBuf.mutableAudioBufferList)
        guard copy == noErr else { return nil }

        let ratio = outputFormat.sampleRate / inFmt.sampleRate
        let capacity = AVAudioFrameCount(Double(frames) * ratio) + 64
        guard let outBuf = AVAudioPCMBuffer(pcmFormat: outputFormat, frameCapacity: capacity) else { return nil }

        var fed = false
        var error: NSError?
        converter.convert(to: outBuf, error: &error) { _, status in
            if fed {
                status.pointee = .noDataNow
                return nil
            }
            fed = true
            status.pointee = .haveData
            return inBuf
        }
        guard error == nil, outBuf.frameLength > 0, let ch = outBuf.int16ChannelData else { return nil }
        return Data(bytes: ch[0], count: Int(outBuf.frameLength) * MemoryLayout<Int16>.size)
    }

    private static func same(_ a: AudioStreamBasicDescription, _ b: AudioStreamBasicDescription) -> Bool {
        a.mSampleRate == b.mSampleRate && a.mFormatID == b.mFormatID && a.mFormatFlags == b.mFormatFlags &&
            a.mChannelsPerFrame == b.mChannelsPerFrame && a.mBitsPerChannel == b.mBitsPerChannel &&
            a.mBytesPerFrame == b.mBytesPerFrame
    }
}
