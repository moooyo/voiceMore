import AppKit
import SwiftUI
import UniformTypeIdentifiers

private enum DictionarySourceFilter: String, CaseIterable, Identifiable {
    case all
    case manual
    case autoLearned

    var id: String { rawValue }

    var title: String {
        switch self {
        case .all: String(localized: "All")
        case .manual: String(localized: "Manual")
        case .autoLearned: String(localized: "dictionary.source.learned", defaultValue: "Learned")
        }
    }
}

private struct DictionaryEditDraft: Identifiable {
    let id = UUID()
    let existingEntry: DictionaryEntry?
}

struct DictionaryView: View {
    let appState: AppState

    @State private var sourceFilter: DictionarySourceFilter = .all
    @State private var searchText = ""
    @State private var selectedEntryID: DictionaryEntry.ID?
    @State private var editDraft: DictionaryEditDraft?

    private var filteredEntries: [DictionaryEntry] {
        let q = searchText.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return appState.visibleDictionaryEntries.filter { entry in
            switch sourceFilter {
            case .all: break
            case .manual: if entry.source != .manual { return false }
            case .autoLearned: if entry.source != .autoLearned { return false }
            }
            guard !q.isEmpty else { return true }
            return entry.writtenForm.lowercased().contains(q)
                || entry.spokenForm.lowercased().contains(q)
                || entry.notes.lowercased().contains(q)
                || entry.category.lowercased().contains(q)
        }
    }

    private var selectedEntry: DictionaryEntry? {
        guard let selectedEntryID else { return nil }
        return filteredEntries.first(where: { $0.id == selectedEntryID })
    }

    var body: some View {
        Group {
            if filteredEntries.isEmpty {
                VStack {
                    Text(
                        appState.visibleDictionaryEntries.isEmpty
                            ? String(localized: "No entries yet. Click + to add one")
                            : String(localized: "No matches")
                    )
                    .font(.body)
                    .foregroundStyle(.secondary)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                Table(filteredEntries, selection: $selectedEntryID) {
                    TableColumn(String(localized: "Heard")) { entry in
                        Text(entry.spokenForm.isEmpty ? "—" : entry.spokenForm)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                            .frame(minHeight: 26, alignment: .leading)
                    }
                    .width(min: 110, ideal: 170)

                    TableColumn(String(localized: "Written")) { entry in
                        Text(entry.writtenForm)
                            .fontWeight(.semibold)
                            .foregroundStyle(.primary)
                            .lineLimit(1)
                    }
                    .width(min: 120, ideal: 170)

                    TableColumn(String(localized: "Category")) { entry in
                        Text(entry.category)
                            .foregroundStyle(.primary)
                            .lineLimit(1)
                    }
                    .width(min: 70, ideal: 100)

                    TableColumn(String(localized: "Source")) { entry in
                        if entry.source == .autoLearned {
                            Text(String(localized: "dictionary.source.learned", defaultValue: "Learned"))
                                .font(.callout)
                                .foregroundStyle(Color("DiffAddedText"))
                                .padding(.horizontal, 8)
                                .padding(.vertical, 2)
                                .background(Color("DiffAddedFill"), in: Capsule())
                        } else {
                            Text("Manual")
                                .foregroundStyle(.secondary)
                        }
                    }
                    .width(min: 80, ideal: 108)

                    TableColumn(String(localized: "Notes")) { entry in
                        Text(entry.notes)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                    }
                    .width(min: 100, ideal: 170)
                }
                .alternatingRowBackgrounds(.enabled)
                .contextMenu(forSelectionType: DictionaryEntry.ID.self) { ids in
                    if let id = ids.first, let entry = filteredEntries.first(where: { $0.id == id }) {
                        Button("Edit…") {
                            editDraft = DictionaryEditDraft(existingEntry: entry)
                        }
                        Button("Delete", role: .destructive) {
                            deleteEntry(entry)
                        }
                    }
                } primaryAction: { ids in
                    if let id = ids.first, let entry = filteredEntries.first(where: { $0.id == id }) {
                        editDraft = DictionaryEditDraft(existingEntry: entry)
                    }
                }
            }
        }
        .navigationTitle(DashboardTab.dictionary.title)
        .searchable(text: $searchText, placement: .toolbar, prompt: Text("Search"))
        .toolbar {
            ToolbarItem(id: "dictionary.source", placement: .principal) {
                Picker("Source", selection: $sourceFilter) {
                    ForEach(DictionarySourceFilter.allCases) { f in
                        Text(f.title).tag(f)
                    }
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .fixedSize()
            }

            ToolbarItemGroup(placement: .primaryAction) {
                Button {
                    editDraft = DictionaryEditDraft(existingEntry: nil)
                } label: {
                    Image(systemName: "plus")
                }
                .help(String(localized: "Add Entry"))
                .accessibilityLabel(String(localized: "Add Entry"))

                Menu {
                    Button("Edit…") {
                        if let entry = selectedEntry {
                            editDraft = DictionaryEditDraft(existingEntry: entry)
                        }
                    }
                    .disabled(selectedEntry == nil)

                    Button("Delete", role: .destructive) {
                        if let entry = selectedEntry {
                            deleteEntry(entry)
                        }
                    }
                    .disabled(selectedEntry == nil)

                    Divider()

                    Button("Import CSV…") {
                        importCSV()
                    }

                    Button("Export CSV…") {
                        exportCSV()
                    }
                    .disabled(appState.visibleDictionaryEntries.isEmpty)
                } label: {
                    Image(systemName: "ellipsis")
                }
                .menuIndicator(.hidden)
                .help(String(localized: "More"))
                .accessibilityLabel(String(localized: "More"))
            }
        }
        .sheet(item: $editDraft) { draft in
            DictionaryEditSheet(
                existing: draft.existingEntry,
                onSave: { spoken, written, category, notes in
                    if var existing = draft.existingEntry {
                        existing.spokenForm = spoken
                        existing.writtenForm = written
                        existing.category = category
                        existing.notes = notes
                        appState.updateDictionaryEntry(existing)
                    } else {
                        appState.addDictionaryEntry(
                            spokenForm: spoken,
                            writtenForm: written,
                            notes: notes,
                            source: .manual,
                            category: category
                        )
                    }
                },
                onDelete: draft.existingEntry.map { entry in
                    { deleteEntry(entry) }
                }
            )
        }
        .onDeleteCommand {
            if let entry = selectedEntry {
                deleteEntry(entry)
            }
        }
        .onKeyPress(.return) {
            if let entry = selectedEntry {
                editDraft = DictionaryEditDraft(existingEntry: entry)
                return .handled
            }
            return .ignored
        }
    }

    private func deleteEntry(_ entry: DictionaryEntry) {
        selectedEntryID = nil
        appState.softDeleteDictionaryEntry(id: entry.id)
    }

    private func importCSV() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.commaSeparatedText, .plainText]
        panel.allowsMultipleSelection = false
        guard panel.runModal() == .OK, let url = panel.url else { return }

        Task {
            do {
                let text = try await Task.detached(priority: .userInitiated) {
                    if let utf8 = try? String(contentsOf: url, encoding: .utf8) {
                        return utf8
                    }
                    var encoding = String.Encoding.utf8
                    return try String(contentsOf: url, usedEncoding: &encoding)
                }.value

                let imported = await appState.importDictionaryCSVAsync(text)
                if imported > 0 {
                    appState.showToast(String(localized: "Imported \(imported) entries"))
                } else {
                    appState.showToast(String(localized: "Nothing new to import"))
                }
            } catch {
                appState.showToast(error.localizedDescription)
            }
        }
    }

    private func exportCSV() {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "voicemore-dictionary.csv"
        panel.allowedContentTypes = [.commaSeparatedText]
        guard panel.runModal() == .OK, let url = panel.url else { return }

        appState.commitPendingDeletion()
        let count = appState.visibleDictionaryEntries.count
        let csv = appState.exportDictionaryCSV()
        do {
            try csv.write(to: url, atomically: true, encoding: .utf8)
            appState.showToast(String(localized: "Exported \(count) entries"))
        } catch {
            appState.showToast(error.localizedDescription)
        }
    }
}

private struct DictionaryEditSheet: View {
    @Environment(\.dismiss) private var dismiss

    @State private var spokenForm: String
    @State private var writtenForm: String
    @State private var category: String
    @State private var notes: String

    private let isEditing: Bool
    private let onSave: (String, String, String, String) -> Void
    private let onDelete: (() -> Void)?

    init(
        existing: DictionaryEntry?,
        onSave: @escaping (String, String, String, String) -> Void,
        onDelete: (() -> Void)?
    ) {
        self.isEditing = existing != nil
        self.onSave = onSave
        self.onDelete = onDelete
        _spokenForm = State(initialValue: existing?.spokenForm ?? "")
        _writtenForm = State(initialValue: existing?.writtenForm ?? "")
        _category = State(initialValue: existing?.category ?? "")
        _notes = State(initialValue: existing?.notes ?? "")
    }

    private var canSave: Bool {
        !writtenForm.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text(isEditing ? String(localized: "Edit Entry") : String(localized: "Add Entry"))
                .font(.system(size: 15, weight: .semibold))

            Grid(alignment: .leadingFirstTextBaseline, horizontalSpacing: 12, verticalSpacing: 10) {
                GridRow {
                    Text("Heard")
                        .foregroundStyle(.secondary)
                        .gridColumnAlignment(.trailing)
                    TextField("", text: $spokenForm, prompt: Text("Optional, e.g. voice more"))
                        .textFieldStyle(.roundedBorder)
                }
                GridRow {
                    Text("Written")
                        .foregroundStyle(.secondary)
                    TextField("", text: $writtenForm, prompt: Text("e.g. VoiceMore"))
                        .textFieldStyle(.roundedBorder)
                }
                GridRow {
                    Text("Category")
                        .foregroundStyle(.secondary)
                    TextField("", text: $category, prompt: Text("Optional"))
                        .textFieldStyle(.roundedBorder)
                }
                GridRow {
                    Text("Notes")
                        .foregroundStyle(.secondary)
                    TextField("", text: $notes, prompt: Text("Optional"))
                        .textFieldStyle(.roundedBorder)
                }
            }
            .onSubmit {
                if canSave { commitSave() }
            }

            HStack(spacing: 8) {
                if let onDelete {
                    Button("Delete", role: .destructive) {
                        dismiss()
                        onDelete()
                    }
                }
                Spacer()
                Button("Cancel") {
                    dismiss()
                }
                .keyboardShortcut(.cancelAction)

                Button("Save") {
                    commitSave()
                }
                .buttonStyle(.borderedProminent)
                .keyboardShortcut(.defaultAction)
                .disabled(!canSave)
            }
            .padding(.top, 4)
        }
        .padding(20)
        .frame(width: 380)
    }

    private func commitSave() {
        onSave(
            spokenForm.trimmingCharacters(in: .whitespacesAndNewlines),
            writtenForm.trimmingCharacters(in: .whitespacesAndNewlines),
            category.trimmingCharacters(in: .whitespacesAndNewlines),
            notes.trimmingCharacters(in: .whitespacesAndNewlines)
        )
        dismiss()
    }
}
