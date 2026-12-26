import Foundation

struct CachedModelInfo: Identifiable, Hashable, Sendable {
    let id: String
    let sizeBytes: Int64
    let modifiedAt: Date
    let paths: [URL]
    let isVoiceMoreManaged: Bool

    var formattedSize: String {
        ByteCountFormatter.string(fromByteCount: sizeBytes, countStyle: .file)
    }
}

enum ModelCacheManager {
    static func cacheRoots(
        environment: [String: String] = ProcessInfo.processInfo.environment,
        homeDirectory: URL = FileManager.default.homeDirectoryForCurrentUser
    ) -> [URL] {
        var candidates: [URL] = []

        if let hubCache = environment["HF_HUB_CACHE"], !hubCache.isEmpty {
            candidates.append(URL(fileURLWithPath: hubCache, isDirectory: true))
        }
        if let hfHome = environment["HF_HOME"], !hfHome.isEmpty {
            candidates.append(
                URL(fileURLWithPath: hfHome, isDirectory: true)
                    .appendingPathComponent("hub", isDirectory: true)
            )
        }
        candidates.append(
            homeDirectory
                .appendingPathComponent(".cache", isDirectory: true)
                .appendingPathComponent("huggingface", isDirectory: true)
                .appendingPathComponent("hub", isDirectory: true)
        )
        candidates.append(
            homeDirectory
                .appendingPathComponent("Library", isDirectory: true)
                .appendingPathComponent("Caches", isDirectory: true)
                .appendingPathComponent("huggingface", isDirectory: true)
                .appendingPathComponent("hub", isDirectory: true)
        )

        var seen: Set<String> = []
        var unique: [URL] = []
        for url in candidates {
            let resolved = url.standardizedFileURL.resolvingSymlinksInPath().path
            if seen.insert(resolved).inserted {
                unique.append(url)
            }
        }
        return unique
    }

    static func normalizedRepoID(fromHubFolderName name: String) -> String? {
        guard name.hasPrefix("models--") else { return nil }
        let remainder = String(name.dropFirst("models--".count))
        guard let sep = remainder.range(of: "--") else { return nil }
        let org = String(remainder[..<sep.lowerBound])
        let repo = String(remainder[sep.upperBound...])
        guard !org.isEmpty, !repo.isEmpty else { return nil }
        return "\(org)/\(repo)"
    }

    static var catalogModelIDs: Set<String> {
        var ids = Set(ModelCatalog.asrPresets.map(\.id))
        ids.formUnion(ModelCatalog.llmPresets.map(\.id))
        ids.insert(ModelCatalog.defaultDraftLLMID)
        ids.insert(ModelCatalog.defaultVADID)
        return ids
    }

    static func normalizedRepoID(fromMLXAudioFolderName name: String, knownRepoIDs: Set<String>) -> String? {
        guard !name.isEmpty, !name.hasPrefix(".") else { return nil }
        if let exact = knownRepoIDs.first(where: { $0.replacingOccurrences(of: "/", with: "_") == name }) {
            return exact
        }
        guard let underscore = name.firstIndex(of: "_") else { return nil }
        let org = String(name[..<underscore])
        let repo = String(name[name.index(after: underscore)...])
        guard !org.isEmpty, !repo.isEmpty else { return nil }
        return "\(org)/\(repo)"
    }

    static func scanCachedModels(
        roots: [URL]? = nil,
        configuredIDs: Set<String> = []
    ) -> [CachedModelInfo] {
        let fm = FileManager.default
        let scanRoots = roots ?? cacheRoots()
        let managedIDs = catalogModelIDs.union(configuredIDs)

        var groupedPaths: [String: [URL]] = [:]
        var groupedSizes: [String: Int64] = [:]
        var groupedDates: [String: Date] = [:]
        var managedRepoIDs: Set<String> = []

        // First pass: standard Hugging Face `models--<org>--<repo>` directories.
        for root in scanRoots where fm.fileExists(atPath: root.path) {
            guard let items = try? fm.contentsOfDirectory(
                at: root,
                includingPropertiesForKeys: [.isDirectoryKey, .contentModificationDateKey],
                options: [.skipsHiddenFiles]
            ) else {
                continue
            }

            for item in items {
                guard let repoID = normalizedRepoID(fromHubFolderName: item.lastPathComponent) else {
                    continue
                }
                let size = directoryDiskUsage(at: item)
                let modified = modificationDate(of: item)
                groupedPaths[repoID, default: []].append(item)
                groupedSizes[repoID, default: 0] += size
                groupedDates[repoID] = max(groupedDates[repoID] ?? .distantPast, modified)
                if managedIDs.contains(repoID) {
                    managedRepoIDs.insert(repoID)
                }

                // Include companion `.metadata` and `.locks` directories for clean deletion.
                let metaDir = root.appendingPathComponent(".metadata", isDirectory: true)
                    .appendingPathComponent(item.lastPathComponent, isDirectory: true)
                if fm.fileExists(atPath: metaDir.path) {
                    groupedPaths[repoID, default: []].append(metaDir)
                }
                let lockDir = root.appendingPathComponent(".locks", isDirectory: true)
                    .appendingPathComponent(item.lastPathComponent, isDirectory: true)
                if fm.fileExists(atPath: lockDir.path) {
                    groupedPaths[repoID, default: []].append(lockDir)
                }
            }
        }

        // Second pass: `mlx-audio/<org>_<repo>` mirror snapshots downloaded by mlx-audio-swift.
        let knownIDs = Set(groupedPaths.keys).union(managedIDs)

        for root in scanRoots {
            let mlxAudioDir = root.appendingPathComponent("mlx-audio", isDirectory: true)
            guard fm.fileExists(atPath: mlxAudioDir.path),
                  let items = try? fm.contentsOfDirectory(
                    at: mlxAudioDir,
                    includingPropertiesForKeys: [.isDirectoryKey, .contentModificationDateKey],
                    options: [.skipsHiddenFiles]
                  ) else {
                continue
            }

            for item in items {
                guard let repoID = normalizedRepoID(
                    fromMLXAudioFolderName: item.lastPathComponent,
                    knownRepoIDs: knownIDs
                ) else {
                    continue
                }
                let size = directoryDiskUsage(at: item)
                let modified = modificationDate(of: item)
                groupedPaths[repoID, default: []].append(item)
                groupedSizes[repoID, default: 0] += size
                groupedDates[repoID] = max(groupedDates[repoID] ?? .distantPast, modified)
                managedRepoIDs.insert(repoID)
            }
        }

        return groupedPaths.keys.map { repoID in
            CachedModelInfo(
                id: repoID,
                sizeBytes: groupedSizes[repoID] ?? 0,
                modifiedAt: groupedDates[repoID] ?? .distantPast,
                paths: groupedPaths[repoID] ?? [],
                isVoiceMoreManaged: managedRepoIDs.contains(repoID)
            )
        }
        .sorted { lhs, rhs in
            if lhs.isVoiceMoreManaged != rhs.isVoiceMoreManaged {
                return lhs.isVoiceMoreManaged && !rhs.isVoiceMoreManaged
            }
            if lhs.sizeBytes != rhs.sizeBytes {
                return lhs.sizeBytes > rhs.sizeBytes
            }
            return lhs.id < rhs.id
        }
    }

    static func deleteCachedModel(_ model: CachedModelInfo) throws {
        let fm = FileManager.default
        for url in model.paths {
            if fm.fileExists(atPath: url.path) {
                try fm.removeItem(at: url)
            }
        }
    }

    /// Deletes cached models not in `activeIDs`. By default (`onlyVoiceMoreManaged: true`),
    /// only removes models belonging to Voice More presets / `mlx-audio` so unrelated user
    /// Hugging Face caches (e.g. Python transformers/vLLM/Diffusers) are never deleted.
    @discardableResult
    static func deleteUnusedModels(
        from models: [CachedModelInfo],
        keeping activeIDs: Set<String>,
        onlyVoiceMoreManaged: Bool = true
    ) throws -> Int64 {
        var freed: Int64 = 0
        for model in models where !activeIDs.contains(model.id) {
            if onlyVoiceMoreManaged && !model.isVoiceMoreManaged {
                continue
            }
            try deleteCachedModel(model)
            freed += model.sizeBytes
        }
        return freed
    }

    /// Computes non-symlink file size recursively so Hugging Face `snapshots/` symlinks
    /// are never double-counted against `blobs/`.
    static func directoryDiskUsage(at directory: URL) -> Int64 {
        let fm = FileManager.default
        let keys: [URLResourceKey] = [.isRegularFileKey, .isSymbolicLinkKey, .totalFileAllocatedSizeKey, .fileSizeKey]
        guard let enumerator = fm.enumerator(
            at: directory,
            includingPropertiesForKeys: keys,
            options: [],
            errorHandler: nil
        ) else {
            return 0
        }

        var total: Int64 = 0
        for case let fileURL as URL in enumerator {
            guard let values = try? fileURL.resourceValues(forKeys: Set(keys)),
                  values.isSymbolicLink != true,
                  values.isRegularFile == true else {
                continue
            }
            if let allocated = values.totalFileAllocatedSize {
                total += Int64(allocated)
            } else if let size = values.fileSize {
                total += Int64(size)
            }
        }
        return total
    }

    private static func modificationDate(of url: URL) -> Date {
        (try? url.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
    }
}
