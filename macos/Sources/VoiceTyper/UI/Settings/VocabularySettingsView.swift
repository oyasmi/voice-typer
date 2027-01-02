import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// 「词汇」页：自定义词汇表、识别偏向强度、替换试一试、从最近结果添加。
/// 编辑后即时生效：回车、离开输入框、增删行、改强度时落盘（`SettingsViewModel.commitVocabulary`）。
struct VocabularySettingsView: View {
    @Bindable var vm: SettingsViewModel
    @State private var selection = Set<VocabularyRow.ID>()
    @State private var showingHistorySheet = false
    @State private var historySheetInitialID: DictationHistory.Entry.ID?
    @FocusState private var focusedField: Field?

    private enum Field: Hashable {
        case term(VocabularyRow.ID)
        case aliases(VocabularyRow.ID)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(L("列出容易认错的人名、产品名和术语，识别时会优先往这些写法靠。全部在本机完成。"))
                .font(.callout)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            HStack(spacing: 8) {
                Text(L("识别偏向"))
                Picker("", selection: Binding(
                    get: { vm.vocabularyBias },
                    set: { vm.vocabularyBias = $0; vm.commitVocabulary() }
                )) {
                    ForEach(VocabularyBias.allCases, id: \.self) { bias in
                        Text(bias.displayName).tag(bias)
                    }
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .frame(width: 268)
                Image(systemName: "info.circle")
                    .foregroundStyle(.secondary)
                    .help(Self.biasHelp)
                    .accessibilityLabel(L("识别偏向说明"))
                Spacer()
                if !vm.vocabularyRows.isEmpty || !vm.vocabularySearchQuery.isEmpty {
                    TextField(L("搜索词汇…"), text: $vm.vocabularySearchQuery)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 170)
                        .accessibilityLabel(L("搜索词汇"))
                }
            }

            if vm.vocabularyRows.isEmpty {
                emptyStateView
            } else {
                table
            }

            HStack(spacing: 6) {
                Button {
                    vm.vocabularySearchQuery = ""
                    if let id = vm.addVocabularyRow() {
                        selection = [id]
                        focusedField = .term(id)
                    }
                } label: {
                    Image(systemName: "plus")
                }
                .disabled(!vm.canAddVocabularyRow)
                .help(L("添加词汇"))
                .accessibilityLabel(L("添加词汇"))
                Button {
                    vm.removeVocabularyRows(selection)
                    selection.removeAll()
                } label: {
                    Image(systemName: "minus")
                }
                .disabled(selection.isEmpty)
                .help(L("删除选中的词汇"))
                .accessibilityLabel(L("删除选中的词汇"))
                Text(LF("%d / %d 条", vm.vocabularyRows.count, VocabularyConfig.maxEntries))
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Spacer()
                Button(L("导入…")) { presentImportPanel() }
                Button(L("导出…")) { presentExportPanel() }
                    .disabled(vm.vocabularyRows.isEmpty)
                Button(L("从最近结果添加…")) {
                    historySheetInitialID = nil
                    showingHistorySheet = true
                }
            }

            trialBox

            if !vm.vocabularyMessage.isEmpty {
                Text(vm.vocabularyMessage)
                    .font(.callout)
                    .foregroundStyle(vm.vocabularyMessageKind.color)
            }
            if vm.isDictating {
                Text(L("正在听写，结束后可以继续编辑词汇。"))
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }
        }
        .padding(.vertical, 16)
        .disabled(vm.isDictating)
        .onChange(of: focusedField) { previous, _ in
            // 离开一行的输入框即提交，不必每敲一个字就重建一次控制器。
            if previous != nil { vm.commitVocabulary() }
        }
        // 输入框还有焦点时切走分页或关窗，focusedField 不一定变化：在这里补一次提交，免得刚敲的字丢失。
        .onDisappear { vm.commitVocabulary() }
        .onAppear { consumePendingHistoryEntry() }
        .onChange(of: vm.pendingHistoryEntryIDForVocabulary) { _, _ in
            consumePendingHistoryEntry()
        }
        .sheet(isPresented: $showingHistorySheet) {
            VocabularyFromHistorySheet(
                entries: vm.recentResults(),
                initialSelectedID: historySheetInitialID,
                onAdd: { term, heard in
                    vm.addVocabularyFromHistory(term: term, heard: heard)
                    showingHistorySheet = false
                },
                onCancel: { showingHistorySheet = false }
            )
        }
    }

    private func consumePendingHistoryEntry() {
        guard let targetID = vm.pendingHistoryEntryIDForVocabulary else { return }
        vm.pendingHistoryEntryIDForVocabulary = nil
        historySheetInitialID = targetID
        showingHistorySheet = true
    }

    private static var biasHelp: String {
        L("越强越容易认出表里的词，也越可能把读音相近的普通词认成它。发音明显不同的词不会被改。觉得被误改时调低一档。")
    }

    private var emptyStateView: some View {
        VStack(spacing: 10) {
            Image(systemName: "character.book.closed")
                .font(.system(size: 28))
                .foregroundStyle(.secondary)
                .accessibilityHidden(true)
            Text(L("还没有自定义词汇"))
                .font(.headline)
            Text(L("添加常用人名、项目名或专业术语，可同时提高识别准确度并自动替换错字。"))
                .font(.caption)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
                .frame(maxWidth: 360)
            Button(L("添加第一条词汇")) {
                if let id = vm.addVocabularyRow() {
                    selection = [id]
                    focusedField = .term(id)
                }
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.small)
        }
        .frame(maxWidth: .infinity, minHeight: 200)
        .background(Color.secondary.opacity(0.06), in: RoundedRectangle(cornerRadius: 8))
    }

    private var table: some View {
        Table(vm.filteredVocabularyRows, selection: $selection) {
            TableColumn(L("写法")) { row in
                TextField("", text: binding(row.id, \.term), prompt: Text(L("正确写法")))
                    .accessibilityLabel(L("正确写法"))
                    .focused($focusedField, equals: .term(row.id))
                    .onSubmit { vm.commitVocabulary() }
            }
            .width(min: 140, ideal: 180)
            TableColumn(L("听起来像（可选，逗号分隔）")) { row in
                TextField("", text: binding(row.id, \.aliasesText), prompt: Text(L("例如：克劳德")))
                    .accessibilityLabel(L("听起来像"))
                    .focused($focusedField, equals: .aliases(row.id))
                    .onSubmit { vm.commitVocabulary() }
            }
            TableColumn(L("状态")) { row in
                statusView(vm.status(for: row))
            }
            .width(64)
        }
        .frame(minHeight: 200)
        .onDeleteCommand {
            guard !selection.isEmpty, focusedField == nil else { return }
            vm.removeVocabularyRows(selection)
            selection.removeAll()
        }
    }

    private func presentImportPanel() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.plainText, .commaSeparatedText]
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        panel.prompt = L("导入")
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            let content = try String(contentsOf: url, encoding: .utf8)
            vm.importVocabulary(fromText: content)
        } catch {
            vm.vocabularyMessage = LF("导入失败：%@", error.localizedDescription)
            vm.vocabularyMessageKind = .error
        }
    }

    private func presentExportPanel() {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.plainText]
        panel.nameFieldStringValue = "voicetyper_vocabulary.txt"
        panel.prompt = L("导出")
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            try vm.exportVocabularyText().write(to: url, atomically: true, encoding: .utf8)
            vm.vocabularyMessage = L("词汇表已导出。")
            vm.vocabularyMessageKind = .success
        } catch {
            vm.vocabularyMessage = LF("导出失败：%@", error.localizedDescription)
            vm.vocabularyMessageKind = .error
        }
    }

    /// 按行 id 取字段的绑定；行被删掉后的迟到写入直接忽略。
    private func binding(_ id: VocabularyRow.ID, _ keyPath: WritableKeyPath<VocabularyRow, String>) -> Binding<String> {
        Binding(
            get: { vm.vocabularyRows.first(where: { $0.id == id })?[keyPath: keyPath] ?? "" },
            set: { newValue in
                guard let index = vm.vocabularyRows.firstIndex(where: { $0.id == id }) else { return }
                vm.vocabularyRows[index][keyPath: keyPath] = newValue
            }
        )
    }

    @ViewBuilder
    private func statusView(_ status: VocabularyRowStatus) -> some View {
        switch status {
        case .active:
            Image(systemName: "checkmark.circle.fill")
                .foregroundStyle(.green)
                .help(L("已生效"))
                .accessibilityLabel(L("已生效"))
        case .warning(let reason):
            Image(systemName: "exclamationmark.triangle.fill")
                .foregroundStyle(.orange)
                .help(reason)
                .accessibilityLabel(reason)
        case .unknown(let reason):
            Text("—")
                .foregroundStyle(.secondary)
                .help(reason)
                .accessibilityLabel(reason.isEmpty ? L("未检查") : reason)
        }
    }

    private var trialBox: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(L("试一试替换"))
                TextField("", text: $vm.vocabularyTrialInput, prompt: Text(L("输入一句识别结果，例如：用克劳德写一个voice typer的插件")))
                    .textFieldStyle(.roundedBorder)
                    .accessibilityLabel(L("试一试替换输入"))
            }
            if !vm.vocabularyTrialInput.isEmpty {
                Text("→ " + vm.vocabularyTrialOutput)
                    .font(.callout)
                    .textSelection(.enabled)
            }
            Text(L("这里只演示替换；识别偏向的效果请直接听写体验。"))
                .font(.caption)
                .foregroundStyle(.secondary)
        }
    }
}

/// 「从最近结果添加」：选一条最近结果，可选划选被认错的片段，填入正确写法即可添加。
private struct VocabularyFromHistorySheet: View {
    let entries: [DictationHistory.Entry]
    let initialSelectedID: DictationHistory.Entry.ID?
    let onAdd: (_ term: String, _ heard: String) -> Void
    let onCancel: () -> Void

    @State private var selectedID: DictationHistory.Entry.ID?
    @State private var heard = ""
    @State private var term = ""
    /// 用户是否已经手动编辑过「正确写法」，避免再次微调选区时冲掉手动输入的内容。
    @State private var hasUserEditedTerm = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(L("从最近结果添加词汇"))
                .font(.headline)
            if entries.isEmpty {
                Text(L("还没有最近结果。听写一次后再来；最近结果只保存在内存里，退出应用即清空。"))
                    .foregroundStyle(.secondary)
                    .frame(maxWidth: .infinity, minHeight: 120, alignment: .center)
            } else {
                List(entries, selection: $selectedID) { entry in
                    Text(DictationHistory.menuTitle(for: entry))
                        .lineLimit(1)
                        .tag(entry.id)
                }
                .frame(height: 140)

                if let entry = entries.first(where: { $0.id == selectedID }) {
                    Text(L("可选：在下面的文字里选中被认错的部分（留空也可直接填写正确写法）："))
                        .font(.callout)
                    SelectableTextView(text: entry.text, selection: $heard)
                        .frame(height: 72)
                        .overlay(RoundedRectangle(cornerRadius: 4).stroke(Color.secondary.opacity(0.3)))
                }

                Grid(alignment: .leading, horizontalSpacing: 8, verticalSpacing: 6) {
                    GridRow {
                        Text(L("听起来像"))
                        Text(heard.isEmpty ? L("（可选，在上面选中错词片段）") : heard)
                            .foregroundStyle(heard.isEmpty ? .secondary : .primary)
                    }
                    GridRow {
                        Text(L("正确写法"))
                        TextField("", text: Binding(
                            get: { term },
                            set: { newValue in
                                term = newValue
                                hasUserEditedTerm = !newValue.isEmpty
                            }
                        ))
                        .textFieldStyle(.roundedBorder)
                        .accessibilityLabel(L("正确写法"))
                    }
                }
            }

            HStack {
                Spacer()
                Button(L("取消"), action: onCancel)
                    .keyboardShortcut(.cancelAction)
                Button(L("添加")) { onAdd(term, heard) }
                    .keyboardShortcut(.defaultAction)
                    .disabled(term.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
        .padding(20)
        .frame(width: 480)
        .onAppear {
            if let initialSelectedID, entries.contains(where: { $0.id == initialSelectedID }) {
                selectedID = initialSelectedID
            } else if selectedID == nil {
                selectedID = entries.first?.id
            }
        }
        .onChange(of: selectedID) { _, _ in
            heard = ""
            term = ""
            hasUserEditedTerm = false
        }
        .onChange(of: heard) { _, newValue in
            // 仅在用户尚未手动改写 `term` 时预填选中的片段，避免微调选区冲掉用户编辑。
            if !newValue.isEmpty, !hasUserEditedTerm {
                term = newValue
            }
        }
    }
}

/// 只读、可选中的文本视图，把当前选中的子串回写给 `selection`。
/// SwiftUI 的 `Text.textSelection` 在 macOS 14 上拿不到选区，所以包一层 NSTextView。
private struct SelectableTextView: NSViewRepresentable {
    let text: String
    @Binding var selection: String

    func makeCoordinator() -> Coordinator { Coordinator(selection: $selection) }

    func makeNSView(context: Context) -> NSScrollView {
        let scrollView = NSTextView.scrollableTextView()
        guard let textView = scrollView.documentView as? NSTextView else { return scrollView }
        textView.isEditable = false
        textView.isSelectable = true
        textView.isRichText = false
        textView.font = NSFont.systemFont(ofSize: NSFont.systemFontSize)
        textView.textContainerInset = NSSize(width: 4, height: 4)
        textView.delegate = context.coordinator
        textView.string = text
        return scrollView
    }

    func updateNSView(_ scrollView: NSScrollView, context: Context) {
        context.coordinator.selection = $selection
        guard let textView = scrollView.documentView as? NSTextView, textView.string != text else { return }
        context.coordinator.isProgrammaticUpdate = true
        defer { context.coordinator.isProgrammaticUpdate = false }
        textView.string = text
        textView.setSelectedRange(NSRange(location: 0, length: 0))
    }

    @MainActor
    final class Coordinator: NSObject, NSTextViewDelegate {
        var selection: Binding<String>
        var isProgrammaticUpdate = false

        init(selection: Binding<String>) {
            self.selection = selection
        }

        func textViewDidChangeSelection(_ notification: Notification) {
            guard !isProgrammaticUpdate, let textView = notification.object as? NSTextView else { return }
            let range = textView.selectedRange()
            let selected = (textView.string as NSString).substring(with: range)
            selection.wrappedValue = selected.trimmingCharacters(in: .whitespacesAndNewlines)
        }
    }
}
