import SwiftUI
import UniformTypeIdentifiers

@main
struct KennDevApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) var delegate
    var body: some Scene {
        Window("KennDev Video Tools", id: "studio") {
            Studio().frame(minWidth: 910, minHeight: 640)
        }
        .defaultSize(width: 1100, height: 760)
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }
}

enum Tool: String, CaseIterable, Identifiable {
    case download = "Tải video", youtube = "YouTube", tiktok = "TikTok", bili = "Bilibili"
    case filmNotes = "Hiểu phim", cutter = "Cắt video", writer = "Viết lời kể", dubbing = "Lồng tiếng video"
    case editor = "Chỉnh sửa video", ai = "Công cụ AI"
    case hunt = "Săn video", trends = "Xu hướng"
    var id: Self { self }
    var symbol: String {
        switch self {
        case .download: "arrow.down.circle"
        case .youtube: "play.rectangle.fill"
        case .tiktok: "music.note"
        case .bili: "tv"
        case .filmNotes: "brain"
        case .cutter: "scissors"
        case .writer: "text.bubble"
        case .dubbing: "mic.fill"
        case .editor: "slider.horizontal.3"
        case .ai: "waveform"
        case .hunt: "magnifyingglass"
        case .trends: "chart.line.uptrend.xyaxis"
        }
    }
}

struct Studio: View {
    @State private var job = Job()
    @State private var selected: Tool? = .download
    @State private var opened: Set<Tool> = [.download]
    @State private var runningTool: Tool?
    private var active: Tool { selected ?? .download }

    var body: some View {
        NavigationSplitView {
            List(selection: $selected) {
                group("Tải xuống", [.download, .youtube, .tiktok, .bili])
                group("Dựng phim", [.filmNotes, .cutter, .writer, .dubbing, .editor, .ai])
                group("Khám phá", [.hunt, .trends])
            }
            .listStyle(.sidebar)
            .navigationSplitViewColumnWidth(min: 178, ideal: 206, max: 250)
            .safeAreaInset(edge: .bottom) {
                VStack(alignment: .leading, spacing: 7) {
                    Text("Nơi lưu").font(.caption).foregroundStyle(.secondary)
                    Button { revealFolder() } label: {
                        Label(URL(filePath: job.output).lastPathComponent, systemImage: "folder")
                            .lineLimit(1).frame(maxWidth: .infinity, alignment: .leading)
                    }
                    .buttonStyle(.plain).help(job.output)
                    Button("Đổi thư mục…") {
                        let panel = NSOpenPanel()
                        panel.canChooseDirectories = true
                        panel.canChooseFiles = false
                        panel.canCreateDirectories = true
                        if panel.runModal() == .OK, let url = panel.url { job.output = url.path }
                    }.disabled(job.running)
                }
                .padding()
            }
        } detail: {
            VStack(spacing: 0) {
                ZStack {
                    ForEach(Tool.allCases.filter { opened.contains($0) || $0 == active }) { tool in
                        page(tool)
                            .opacity(tool == active ? 1 : 0)
                            .disabled(tool != active || (tool != .cutter && job.running && tool == runningTool))
                            .allowsHitTesting(tool == active)
                            .accessibilityHidden(tool != active)
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                if active != .cutter || (job.running && runningTool != .cutter) {
                    Divider()
                    HStack(spacing: 12) {
                        if job.running { ProgressView().controlSize(.small) }
                        Text(job.paused ? "Đã tạm dừng" : job.status).lineLimit(2).textSelection(.enabled)
                        Spacer()
                        if job.running {
                            if job.canPause {
                                Button(job.paused ? "Tiếp tục" : "Tạm dừng") { job.togglePause() }
                            }
                            Button("Hủy", role: .destructive) { job.stop() }
                        } else if let url = job.lastFile {
                            Button("Mở") { openResult(url) }
                            Button("Hiện trong Finder") { NSWorkspace.shared.activateFileViewerSelecting([url]) }
                        }
                    }.padding(.horizontal, 20).frame(minHeight: 50)
                }
            }
            .navigationTitle(active.rawValue)
            .onChange(of: active) { _, value in opened.insert(value) }
            .onChange(of: job.running) { _, running in
                runningTool = running ? active : nil
            }
            .toolbar {
                Button { revealFolder() } label: { Label("Mở thư mục lưu", systemImage: "folder") }
            }
        }
        .environment(job)
        .alert("Không thể hoàn tất", isPresented: Binding(get: { job.error != nil }, set: { if !$0 { job.error = nil } })) {
            Button("Đóng") { job.error = nil }
        } message: { Text(job.error ?? "") }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in job.stop() }
    }

    private func group(_ name: String, _ tools: [Tool]) -> some View {
        Section(name) {
            ForEach(tools) { tool in
                Label(tool.rawValue, systemImage: tool.symbol).tag(tool).padding(.vertical, 3)
            }
        }
    }

    @ViewBuilder private func page(_ tool: Tool) -> some View {
        switch tool {
        case .bili, .download, .youtube, .tiktok: Downloads(tool: tool)
        case .filmNotes: FilmNotes()
        case .cutter: VideoCutter()
        case .writer: Writer()
        case .dubbing: Dubbing()
        case .editor: Editor(active: active == .editor)
        case .ai: AITools()
        case .hunt, .trends: Discovery(tool: tool)
        }
    }

    private func openResult(_ url: URL) {
        guard url.pathExtension.lowercased() == "mp4" else {
            if !NSWorkspace.shared.open(url) { job.error = "Không thể mở \(url.lastPathComponent)." }
            return
        }
        job.run("openMP4", ["source": url.path]) { event in
            if let path = event.path, !NSWorkspace.shared.open(URL(filePath: path)) {
                job.error = "Không thể mở tệp MP4. Kiểm tra tệp trong Finder."
            }
        }
    }

    private func revealFolder() {
        do {
            try FileManager.default.createDirectory(atPath: job.output, withIntermediateDirectories: true)
            NSWorkspace.shared.open(URL(filePath: job.output))
        } catch { job.error = error.localizedDescription }
    }
}

@MainActor
func selectFiles(_ types: [UTType], multiple: Bool = false) -> [String] {
    let panel = NSOpenPanel()
    panel.allowedContentTypes = types
    panel.allowsMultipleSelection = multiple
    return panel.runModal() == .OK ? panel.urls.map(\.path) : []
}

struct FileField: View {
    let label: String
    @Binding var path: String
    var types: [UTType] = [.movie, .video, .audiovisualContent]
    @Environment(Job.self) private var job
    @State private var choosingFile = false

    var body: some View {
        HStack {
            Text(path.isEmpty ? label : URL(filePath: path).lastPathComponent)
                .foregroundStyle(path.isEmpty ? .secondary : .primary)
                .lineLimit(1).truncationMode(.middle).help(path)
            Spacer()
            if !path.isEmpty {
                Button { path = "" } label: { Image(systemName: "xmark.circle.fill") }
                    .buttonStyle(.plain).accessibilityLabel("Bỏ chọn")
            }
            Button("Chọn tệp…") { choosingFile = true }
        }
        .fileImporter(isPresented: $choosingFile, allowedContentTypes: types) { result in
            switch result {
            case .success(let url): path = url.path
            case .failure(let error): job.error = error.localizedDescription
            }
        }
    }
}

struct MainButton: View {
    var title: String
    var symbol: String
    var action: () -> Void
    var body: some View {
        Button(action: action) { Label(title, systemImage: symbol) }
            .buttonStyle(.borderedProminent).controlSize(.large)
    }
}

struct Multiline: View {
    @Binding var value: String
    var hint: String
    var body: some View {
        ZStack(alignment: .topLeading) {
            TextEditor(text: $value).font(.body).scrollContentBackground(.hidden)
            if value.isEmpty {
                Text(hint).foregroundStyle(.tertiary).padding(.horizontal, 5).allowsHitTesting(false)
            }
        }
        .padding(9).frame(minHeight: 90)
        .background(.background, in: RoundedRectangle(cornerRadius: 8))
        .overlay(RoundedRectangle(cornerRadius: 8).stroke(.quaternary))
    }
}
