import AppKit
import SwiftUI

// MARK: - Liquid Glass Helpers (macOS 26+)

extension View {
    func floatingGlass(cornerRadius: CGFloat) -> some View {
        let shape = RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
        return glassEffect(.regular.interactive(), in: shape)
    }

    func floatingCapsuleGlass() -> some View {
        glassEffect(.regular.interactive(), in: Capsule())
    }
}

// MARK: - Grouped Content Card

struct GroupedCard<Content: View>: View {
    @Environment(\.colorScheme) private var colorScheme
    let cornerRadius: CGFloat
    @ViewBuilder let content: () -> Content

    init(cornerRadius: CGFloat = 12, @ViewBuilder content: @escaping () -> Content) {
        self.cornerRadius = cornerRadius
        self.content = content
    }

    var body: some View {
        content()
            .background(
                RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                    .fill(colorScheme == .dark ? Color.white.opacity(0.055) : Color.black.opacity(0.038))
            )
            .clipShape(RoundedRectangle(cornerRadius: cornerRadius, style: .continuous))
    }
}

// MARK: - App Icons

struct AppGlyphIcon: View {
    let size: CGFloat

    var body: some View {
        Image(nsImage: NSApp.applicationIconImage)
            .resizable()
            .interpolation(.high)
            .scaledToFit()
            .frame(width: size, height: size)
    }
}

@MainActor
enum AppIconResolver {
    private enum IconCacheEntry {
        case image(NSImage)
        case missing
    }

    private static var cache: [String: IconCacheEntry] = [:]
    private static var displayNameCache: [String: String?] = [:]

    static func icon(bundleID: String, appName: String) -> NSImage? {
        guard !bundleID.isEmpty || !appName.isEmpty else { return nil }
        let key = "\(bundleID)\u{0}\(appName)"
        if let cached = cache[key] {
            switch cached {
            case .image(let img): return img
            case .missing: return nil
            }
        }
        if !bundleID.isEmpty && !bundleID.hasSuffix("*") {
            if let running = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID).first,
               let img = running.icon {
                cache[key] = .image(img)
                return img
            }
            if let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleID) {
                let img = NSWorkspace.shared.icon(forFile: url.path)
                cache[key] = .image(img)
                return img
            }
        }
        if !appName.isEmpty {
            if let running = NSWorkspace.shared.runningApplications.first(where: {
                $0.localizedName?.localizedCaseInsensitiveCompare(appName) == .orderedSame
            }), let img = running.icon {
                cache[key] = .image(img)
                return img
            }
            let appPaths = [
                "/Applications/\(appName).app",
                "/System/Applications/\(appName).app",
                "/System/Applications/Utilities/\(appName).app"
            ]
            for path in appPaths where FileManager.default.fileExists(atPath: path) {
                let img = NSWorkspace.shared.icon(forFile: path)
                cache[key] = .image(img)
                return img
            }
        }
        cache[key] = .missing
        return nil
    }

    static func displayName(forBundleID bundleID: String) -> String? {
        guard !bundleID.isEmpty, !bundleID.hasSuffix("*") else { return nil }
        if let entry = displayNameCache[bundleID] {
            return entry
        }
        if let running = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID).first,
           let name = running.localizedName, !name.isEmpty {
            displayNameCache.updateValue(name, forKey: bundleID)
            return name
        }
        if let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleID) {
            let name = FileManager.default.displayName(atPath: url.path)
                .replacingOccurrences(of: ".app", with: "")
            displayNameCache.updateValue(name, forKey: bundleID)
            return name
        }
        displayNameCache.updateValue(nil, forKey: bundleID)
        return nil
    }
}

struct AppIconBadge: View {
    let bundleID: String
    let appName: String
    var size: CGFloat = 28

    var body: some View {
        if bundleID.hasSuffix("*") {
            ZStack {
                RoundedRectangle(cornerRadius: size * 0.28, style: .continuous)
                    .fill(Color.secondary.opacity(0.28))
                Image(systemName: "asterisk")
                    .font(.system(size: size * 0.44, weight: .semibold))
                    .foregroundStyle(.primary)
            }
            .frame(width: size, height: size)
        } else if let nsImage = AppIconResolver.icon(bundleID: bundleID, appName: appName) {
            Image(nsImage: nsImage)
                .resizable()
                .interpolation(.high)
                .scaledToFit()
                .frame(width: size, height: size)
        } else {
            ZStack {
                RoundedRectangle(cornerRadius: size * 0.28, style: .continuous)
                    .fill(Color.secondary.opacity(0.18))
                Image(systemName: "app.dashed")
                    .font(.system(size: size * 0.5, weight: .medium))
                    .foregroundStyle(.secondary)
            }
            .frame(width: size, height: size)
        }
    }
}

// MARK: - Keycaps

struct KeycapView: View {
    enum Size {
        case compact
        case regular
        case large
    }

    @Environment(\.colorScheme) private var colorScheme
    let label: String
    var size: Size = .compact
    var onRemove: (() -> Void)? = nil

    private var height: CGFloat {
        switch size {
        case .compact: 22
        case .regular: 26
        case .large: 40
        }
    }

    private var minWidth: CGFloat {
        switch size {
        case .compact: 24
        case .regular: 28
        case .large: 44
        }
    }

    private var cornerRadius: CGFloat {
        switch size {
        case .compact: 6
        case .regular: 7
        case .large: 10
        }
    }

    private var fontSize: CGFloat {
        switch size {
        case .compact: 12
        case .regular: 12.5
        case .large: 15
        }
    }

    var body: some View {
        HStack(spacing: 4) {
            Text(label)
                .font(.system(size: fontSize, weight: .medium))
                .foregroundStyle(.primary)
                .lineLimit(1)

            if let onRemove {
                Button(action: onRemove) {
                    Image(systemName: "xmark")
                        .font(.system(size: 9.5, weight: .bold))
                        .foregroundStyle(.secondary)
                        .frame(width: 16, height: 16)
                }
                .buttonStyle(.plain)
                .accessibilityLabel(String(localized: "Remove"))
            }
        }
        .padding(.leading, size == .large ? 10 : 7)
        .padding(.trailing, onRemove != nil ? 4 : (size == .large ? 10 : 7))
        .frame(minWidth: minWidth, minHeight: height, maxHeight: height)
        .background(
            RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                .fill(colorScheme == .dark ? Color.black.opacity(0.32) : Color(nsColor: .controlBackgroundColor))
                .shadow(color: .black.opacity(colorScheme == .dark ? 0.40 : 0.12), radius: 0.5, y: 1)
        )
        .overlay(
            RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                .strokeBorder(colorScheme == .dark ? Color.white.opacity(0.18) : Color.black.opacity(0.15), lineWidth: 0.6)
        )
    }
}

struct ShortcutKeycapsView: View {
    let binding: ShortcutBinding
    var size: KeycapView.Size = .compact

    var body: some View {
        HStack(spacing: 4) {
            ForEach(Array(binding.keycapParts.enumerated()), id: \.offset) { _, part in
                KeycapView(label: part, size: size)
            }
        }
    }
}

// MARK: - Brand Waveform Bars

struct LiveWaveformBarsView: View {
    let levels: [Float]
    var barWidth: CGFloat = 3.5
    var gap: CGFloat = 3
    var minHeight: CGFloat = 5
    var maxHeight: CGFloat = 28
    var scaleFactor: CGFloat = 1.0
    var tint: Color = .primary

    var body: some View {
        HStack(spacing: gap) {
            ForEach(Array(levels.enumerated()), id: \.offset) { _, level in
                let clamped = CGFloat(min(max(level, 0), 1))
                let targetHeight = max(minHeight, clamped * maxHeight * scaleFactor)
                Capsule()
                    .fill(tint)
                    .frame(width: barWidth, height: targetHeight)
                    .animation(.easeOut(duration: 0.08), value: level)
            }
        }
        .frame(height: maxHeight)
        .accessibilityHidden(true)
    }
}

struct ThinkingWaveBarsView: View {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    var barWidth: CGFloat = 3.5
    var gap: CGFloat = 3
    var tint: Color = .accentColor

    var body: some View {
        if reduceMotion {
            HStack(spacing: gap) {
                ForEach([7.0, 11.0, 14.0, 11.0, 7.0], id: \.self) { h in
                    Capsule()
                        .fill(tint.opacity(0.85))
                        .frame(width: barWidth, height: h)
                }
            }
            .frame(height: 16)
            .accessibilityHidden(true)
        } else {
            TimelineView(.animation(minimumInterval: 1.0 / 30.0)) { context in
                let t = context.date.timeIntervalSinceReferenceDate
                HStack(spacing: gap) {
                    ForEach(0..<5, id: \.self) { idx in
                        let phase = (t * 2 * .pi) - Double(idx) * 0.75
                        let wave = (sin(phase) + 1.0) * 0.5
                        let height = 5.0 + wave * 9.0
                        let opacity = 0.45 + wave * 0.55
                        Capsule()
                            .fill(tint.opacity(opacity))
                            .frame(width: barWidth, height: height)
                    }
                }
                .frame(height: 16)
            }
            .accessibilityHidden(true)
        }
    }
}

// MARK: - Shared Status Indicator

struct StatusRowView: View {
    let status: AppSystemStatus
    var dotSize: CGFloat = 7.5

    private var dotColor: Color {
        switch status.tone {
        case .ready: .green
        case .warning: .orange
        case .neutral: .secondary
        }
    }

    var body: some View {
        HStack(spacing: 7) {
            Circle()
                .fill(dotColor)
                .frame(width: dotSize, height: dotSize)
            Text(status.text)
                .font(.callout)
                .foregroundStyle(.secondary)
                .lineLimit(1)
                .monospacedDigit()
        }
    }
}

// MARK: - Floating Glass Toast

struct FloatingToastOverlay: View {
    let toast: AppToast?
    var bottomPadding: CGFloat = 20
    var leadingOffset: CGFloat = 0

    var body: some View {
        if let toast {
            HStack(spacing: 8) {
                Image(systemName: "checkmark")
                    .font(.system(size: 12, weight: .bold))
                    .foregroundStyle(Color("StatusGreenText"))

                Text(toast.text)
                    .font(.body)
                    .foregroundStyle(.primary)
                    .fixedSize(horizontal: true, vertical: false)

                if let undo = toast.undo {
                    Button {
                        undo()
                    } label: {
                        Text("Undo")
                            .font(.body.weight(.semibold))
                            .foregroundStyle(.primary)
                            .fixedSize(horizontal: true, vertical: false)
                            .padding(.horizontal, 12)
                            .frame(height: 28)
                            .background(Color.primary.opacity(0.08), in: Capsule())
                    }
                    .buttonStyle(.plain)
                    .fixedSize(horizontal: true, vertical: false)
                    .padding(.leading, 4)
                }
            }
            .padding(.leading, 16)
            .padding(.trailing, toast.undo == nil ? 16 : 4)
            .frame(height: 36)
            .fixedSize(horizontal: true, vertical: false)
            .floatingCapsuleGlass()
            .padding(.leading, leadingOffset)
            .padding(.bottom, bottomPadding)
            .transition(.move(edge: .bottom).combined(with: .opacity))
            .accessibilityAddTraits(.isStaticText)
        }
    }
}
