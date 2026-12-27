import AppKit
import CoreGraphics

/// Renders pixel-crisp 18x18 pt macOS monochrome template menu bar icons that mirror
/// Voice More's studio-microphone-and-document app icon across all pipeline states.
enum MenuBarIcon {
    enum State: Hashable, CaseIterable, Sendable {
        case idle
        case recording
        case processing
        case error

        static func from(phase: PipelinePhase) -> State {
            switch phase {
            case .recording:
                return .recording
            case .transcribing, .rewriting, .loadingModels:
                return .processing
            case .error:
                return .error
            case .idle, .selectionPreview, .completed, .copied, .keptRaw:
                return .idle
            }
        }
    }

    static let pointSize: CGFloat = 18

    @MainActor
    private static var cache: [State: NSImage] = [:]

    @MainActor
    static func image(for phase: PipelinePhase) -> NSImage {
        image(for: State.from(phase: phase))
    }

    @MainActor
    static func image(for state: State) -> NSImage {
        if let cached = cache[state] {
            return cached
        }
        let img = makeTemplateImage(state: state)
        cache[state] = img
        return img
    }

    static func makeTemplateImage(state: State) -> NSImage {
        let img = NSImage(size: NSSize(width: pointSize, height: pointSize))
        for scale in [1, 2] {
            let px = Int(pointSize) * scale
            if let rep = renderBitmapRep(pixels: px, state: state) {
                img.addRepresentation(rep)
            }
        }
        img.isTemplate = true
        return img
    }

    private static func renderBitmapRep(pixels: Int, state: State) -> NSBitmapImageRep? {
        guard let cs = CGColorSpace(name: CGColorSpace.sRGB),
              let ctx = CGContext(
                  data: nil,
                  width: pixels,
                  height: pixels,
                  bitsPerComponent: 8,
                  bytesPerRow: 0,
                  space: cs,
                  bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
              ) else {
            return nil
        }

        drawGlyph(in: ctx, size: CGFloat(pixels), state: state)
        guard let cgImage = ctx.makeImage() else { return nil }
        let rep = NSBitmapImageRep(cgImage: cgImage)
        rep.size = NSSize(width: pointSize, height: pointSize)
        return rep
    }

    static func drawGlyph(in ctx: CGContext, size: CGFloat, state: State) {
        let scale = size / 18.0
        ctx.saveGState()
        ctx.scaleBy(x: scale, y: scale)
        ctx.setAllowsAntialiasing(true)
        ctx.setShouldAntialias(true)
        ctx.setLineCap(.round)
        ctx.setLineJoin(.round)

        let black = CGColor(gray: 0, alpha: 1)
        ctx.setFillColor(black)
        ctx.setStrokeColor(black)

        let micCenterX: CGFloat = 4.95
        let cardRect = CGRect(x: 7.2, y: 4.8, width: 9.7, height: 11.4)
        let cardPath = CGPath(roundedRect: cardRect, cornerWidth: 2.0, cornerHeight: 2.0, transform: nil)

        // Back-right rounded document card with a clean knockout halo behind the foreground mic.
        ctx.beginTransparencyLayer(auxiliaryInfo: nil)

        ctx.saveGState()
        ctx.setLineWidth(1.32)
        ctx.addPath(cardPath)
        ctx.strokePath()

        switch state {
        case .idle:
            ctx.setLineWidth(1.22)
            ctx.move(to: CGPoint(x: 9.6, y: 13.2))
            ctx.addLine(to: CGPoint(x: 14.6, y: 13.2))
            ctx.move(to: CGPoint(x: 9.8, y: 10.5))
            ctx.addLine(to: CGPoint(x: 14.4, y: 10.5))
            ctx.move(to: CGPoint(x: 9.9, y: 7.8))
            ctx.addLine(to: CGPoint(x: 12.6, y: 7.8))
            ctx.strokePath()

            ctx.setLineWidth(1.32)
            ctx.move(to: CGPoint(x: 14.5, y: 6.8))
            ctx.addLine(to: CGPoint(x: 14.5, y: 8.8))
            ctx.strokePath()

        case .recording:
            ctx.addPath(cardPath)
            ctx.fillPath()
            ctx.setBlendMode(.clear)
            ctx.setLineWidth(1.30)
            ctx.move(to: CGPoint(x: 9.6, y: 13.2))
            ctx.addLine(to: CGPoint(x: 14.6, y: 13.2))
            ctx.move(to: CGPoint(x: 9.8, y: 10.5))
            ctx.addLine(to: CGPoint(x: 14.4, y: 10.5))
            ctx.move(to: CGPoint(x: 9.9, y: 7.8))
            ctx.addLine(to: CGPoint(x: 12.6, y: 7.8))
            ctx.strokePath()

            ctx.setLineWidth(1.42)
            ctx.move(to: CGPoint(x: 14.5, y: 6.7))
            ctx.addLine(to: CGPoint(x: 14.5, y: 8.9))
            ctx.strokePath()

        case .processing:
            for cx in [10.4, 12.5, 14.6] as [CGFloat] {
                ctx.fillEllipse(in: CGRect(x: cx - 0.78, y: 10.5 - 0.78, width: 1.56, height: 1.56))
            }

        case .error:
            let ex: CGFloat = 12.5
            ctx.setLineWidth(1.45)
            ctx.move(to: CGPoint(x: ex, y: 13.5))
            ctx.addLine(to: CGPoint(x: ex, y: 10.0))
            ctx.strokePath()
            ctx.fillEllipse(in: CGRect(x: ex - 0.82, y: 7.4 - 0.82, width: 1.64, height: 1.64))
        }
        ctx.restoreGState()

        // Crisp knockout gap separating the overlapping mic from the document card.
        ctx.saveGState()
        ctx.setBlendMode(.clear)
        let capHalo = CGPath(
            roundedRect: CGRect(x: micCenterX - 3.35, y: 5.3, width: 6.7, height: 9.8),
            cornerWidth: 3.35,
            cornerHeight: 3.35,
            transform: nil
        )
        ctx.addPath(capHalo)
        ctx.fillPath()
        ctx.setLineWidth(3.3)
        ctx.addArc(center: CGPoint(x: micCenterX, y: 8.45), radius: 3.6, startAngle: .pi, endAngle: 0, clockwise: false)
        ctx.strokePath()
        ctx.restoreGState()

        ctx.endTransparencyLayer()

        // Foreground studio condenser microphone.
        let capRect = CGRect(x: micCenterX - 2.25, y: 6.4, width: 4.5, height: 7.6)
        ctx.addPath(CGPath(roundedRect: capRect, cornerWidth: 2.25, cornerHeight: 2.25, transform: nil))
        ctx.fillPath()

        ctx.setLineWidth(1.32)
        ctx.addArc(center: CGPoint(x: micCenterX, y: 8.45), radius: 3.55, startAngle: .pi, endAngle: 0, clockwise: false)
        ctx.strokePath()

        ctx.move(to: CGPoint(x: micCenterX, y: 4.9))
        ctx.addLine(to: CGPoint(x: micCenterX, y: 2.3))
        ctx.move(to: CGPoint(x: micCenterX - 1.9, y: 2.3))
        ctx.addLine(to: CGPoint(x: micCenterX + 1.9, y: 2.3))
        ctx.strokePath()

        ctx.restoreGState()
    }
}
