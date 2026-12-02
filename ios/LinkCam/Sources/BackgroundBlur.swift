import Foundation
import Vision
import CoreImage
import CoreImage.CIFilterBuiltins
import CoreVideo

/// App-side background blur using Vision person segmentation. Works on any iPhone with iOS 17,
/// independent of the system "Portrait" video effect (which the user toggles in Control Center).
/// Used only from the video capture queue.
final class BackgroundBlur {
    private let context = CIContext(options: [.cacheIntermediates: false])
    private let request: VNGeneratePersonSegmentationRequest = {
        let r = VNGeneratePersonSegmentationRequest()
        r.qualityLevel = .balanced
        r.outputPixelFormat = kCVPixelFormatType_OneComponent8
        return r
    }()
    private var pool: CVPixelBufferPool?
    private var poolWidth = 0
    private var poolHeight = 0
    private var lastMask: CIImage?
    private var frameIndex = 0

    func process(_ input: CVPixelBuffer) -> CVPixelBuffer? {
        let width = CVPixelBufferGetWidth(input)
        let height = CVPixelBufferGetHeight(input)

        // Segmentation every other frame is plenty for a soft mask and halves the cost.
        frameIndex += 1
        if lastMask == nil || frameIndex % 2 == 0 {
            let handler = VNImageRequestHandler(cvPixelBuffer: input, options: [:])
            if (try? handler.perform([request])) != nil, let mask = request.results?.first?.pixelBuffer {
                lastMask = CIImage(cvPixelBuffer: mask)
            }
        }
        guard let maskSmall = lastMask else { return nil }

        let image = CIImage(cvPixelBuffer: input)
        let sx = image.extent.width / maskSmall.extent.width
        let sy = image.extent.height / maskSmall.extent.height
        let mask = maskSmall.transformed(by: CGAffineTransform(scaleX: sx, y: sy))
            .applyingGaussianBlur(sigma: 2).cropped(to: image.extent)
        let blurred = image.clampedToExtent().applyingGaussianBlur(sigma: 20).cropped(to: image.extent)

        let blend = CIFilter.blendWithMask()
        blend.inputImage = image
        blend.backgroundImage = blurred
        blend.maskImage = mask
        guard let output = blend.outputImage, let dst = makeBuffer(width: width, height: height) else { return nil }
        context.render(output, to: dst)
        return dst
    }

    func reset() {
        lastMask = nil
    }

    private func makeBuffer(width: Int, height: Int) -> CVPixelBuffer? {
        if pool == nil || width != poolWidth || height != poolHeight {
            let attrs: [String: Any] = [
                kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA,
                kCVPixelBufferWidthKey as String: width,
                kCVPixelBufferHeightKey as String: height,
                kCVPixelBufferIOSurfacePropertiesKey as String: [String: Any](),
            ]
            var newPool: CVPixelBufferPool?
            CVPixelBufferPoolCreate(nil, nil, attrs as CFDictionary, &newPool)
            pool = newPool
            poolWidth = width
            poolHeight = height
        }
        guard let pool else { return nil }
        var buffer: CVPixelBuffer?
        CVPixelBufferPoolCreatePixelBuffer(nil, pool, &buffer)
        return buffer
    }
}
