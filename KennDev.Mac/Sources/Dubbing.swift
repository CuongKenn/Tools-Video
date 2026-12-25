import SwiftUI
import UniformTypeIdentifiers

struct Dubbing: View {
    private enum SyncMode: String {
        case smart, video, voice

        var detail: String {
            switch self {
            case .smart:
                "Tận dụng khoảng nghỉ. Giọng tối đa 1,10×, hình chuyển động từ 0,95×. Chỉ gửi câu quá dài qua mạng cho Codex. Nếu vẫn thiếu thời gian, giữ hình cuối cảnh đến hết câu."
            case .video:
                "Giữ nguyên thời lượng video. Giọng sẽ đọc nhanh hơn nếu câu vượt mốc."
            case .voice:
                "Giữ tốc độ đọc tự nhiên. Cảnh có lời dài sẽ chạy chậm hơn."
            }
        }
    }

    struct Preset: Decodable {
        let name: String
        let detail: String
    }

    static let presets: [Preset] = {
        guard let url = Bundle.main.url(forResource: "vieneu-voices", withExtension: "json"),
              let data = try? Data(contentsOf: url),
              let voices = try? JSONDecoder().decode([Preset].self, from: data) else { return [] }
        return voices.sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }()

    @Environment(Job.self) private var job
    @State private var source = ""
    @State private var voice = "mac:Linh"
    @State private var volume = 0.0
    @State private var voiceVolume = 1.0
    @State private var syncMode = SyncMode.smart
    @State private var script = ""
    @State private var interval = 3
    @State private var progress = 0.0
    @State private var result: URL?
    @State private var report = ""
    @AppStorage("dubSmooth") private var smooth = false
    @AppStorage("dubDensity") private var density = false

    private var empty: Bool { script.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Label("Lồng tiếng video", systemImage: "mic.fill").font(.title2.bold())
            Text("Tạo lời thuyết minh theo từng mốc thời gian trong kịch bản.")
                .foregroundStyle(.secondary)
            Divider()
            HStack(alignment: .top, spacing: 16) {
                ScrollView {
                    settings.frame(maxWidth: .infinity)
                }.frame(minWidth: 240, idealWidth: 290, maxWidth: 330)
                editor.frame(minWidth: 330, maxWidth: .infinity, maxHeight: .infinity)
            }
            ProgressView(value: progress)
            HStack {
                Button("Bắt đầu lồng tiếng", systemImage: "mic.fill") {
                    progress = 0
                    result = nil
                    report = ""
                    job.run("dubVideo", ["source": source, "text": script, "voice": voice, "rate": 0,
                                         "smooth": smooth, "density": density,
                                         "volume": volume, "voiceVolume": voiceVolume,
                                         "syncMode": syncMode.rawValue, "interval": interval]) { event in
                        if let value = event.cutProgress { progress = value }
                        if let message = event.review { report = message }
                        if let path = event.path { result = URL(filePath: path) }
                    }
                }
                .buttonStyle(.borderedProminent).tint(.green).controlSize(.large)
                .disabled(source.isEmpty || empty || job.running)
                Button("Mở thư mục", systemImage: "folder") {
                    if let result { NSWorkspace.shared.activateFileViewerSelecting([result]) }
                }.disabled(result == nil)
                Button("Phát video", systemImage: "play.fill") {
                    if let result { NSWorkspace.shared.open(result) }
                }.disabled(result == nil)
            }
        }
        .padding(20)
        .onChange(of: script) { report = "" }
        .onChange(of: smooth) { report = "" }
        .onChange(of: density) { report = "" }
    }

    private var settings: some View {
        VStack(alignment: .leading, spacing: 16) {
            GroupBox("Video cần lồng tiếng") {
                FileField(label: "Chưa chọn video", path: $source,
                          types: [.movie, .video] + ["mkv", "webm"].compactMap { UTType(filenameExtension: $0) })
                    .padding(6)
            }
            GroupBox("Giọng đọc") {
                VStack(alignment: .leading, spacing: 10) {
                    Picker("Giọng đọc", selection: $voice) {
                        Section("VieNeu · Ngoại tuyến") {
                            ForEach(Self.presets, id: \.name) { preset in
                                Text(preset.name).tag("vieneu:" + preset.name)
                            }
                        }
                        Divider()
                        VietnameseVoices(gemini: false)
                    }.labelsHidden()
                    Button("Nghe thử", systemImage: "speaker.wave.2") {
                        job.run("previewVoice", ["voice": voice, "rate": 0, "voiceVolume": voiceVolume])
                    }.disabled(job.running)
                    Group {
                        if let preset = Self.presets.first(where: { voice == "vieneu:" + $0.name }) {
                            Text("VieNeu v3 Turbo · Ngoại tuyến\n\(preset.detail)")
                        } else {
                            Text(voice.hasPrefix("mac:") ? "Giọng Linh chạy trực tiếp trên Mac." :
                                 "Edge TTS nhận văn bản qua Internet.")
                        }
                    }.font(.caption).foregroundStyle(.secondary)
                }.frame(maxWidth: .infinity, alignment: .leading).padding(6)
            }
            GroupBox("Âm lượng và đồng bộ") {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Âm lượng giọng đọc · \(voiceVolume.formatted(.percent))")
                    Slider(value: $voiceVolume, in: 0...2, step: 0.05)
                        .accessibilityLabel("Âm lượng giọng đọc")
                        .accessibilityValue(voiceVolume.formatted(.percent))
                    Text("Âm thanh gốc · \(volume.formatted(.percent))")
                    Slider(value: $volume, in: 0...1, step: 0.05).accessibilityLabel("Âm lượng gốc")
                    Picker("Chế độ đồng bộ", selection: $syncMode) {
                        Text("Đồng bộ thông minh").tag(SyncMode.smart)
                        Text("Giữ tốc độ video").tag(SyncMode.video)
                        Text("Giữ tốc độ giọng").tag(SyncMode.voice)
                    }.labelsHidden().disabled(job.running)
                    Text(syncMode.detail)
                        .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }.padding(6)
            }
        }
    }

    private var editor: some View {
        VStack(alignment: .leading, spacing: 9) {
            Text("Kịch bản và mốc thời gian").font(.headline)
            HStack {
                Button("Tải SRT / TXT", systemImage: "folder", action: loadScript)
                    .buttonStyle(.borderedProminent)
                Toggle("Mượt hóa câu chữ", isOn: $smooth)
                    .toggleStyle(.checkbox).disabled(job.running)
                    .help("Chỉnh dấu câu và khoảng trắng. Khi đồng bộ thông minh, đọc liền các vế cùng câu. Codex có thể nhận cả câu nếu quá dài.")
            }
            HStack {
                Menu("Ép timeline · \(interval)s") {
                    ForEach([2, 3, 5], id: \.self) { value in
                        Button("\(value) giây mỗi câu") {
                            interval = value
                            if !empty { edit("retime") }
                        }
                    }
                }.fixedSize().disabled(job.running)
                Toggle("Soát mật độ", isOn: $density)
                    .toggleStyle(.checkbox).disabled(job.running)
                    .help("Liệt kê câu vượt 3 từ mỗi giây khi bắt đầu lồng tiếng.")
            }
            if !report.isEmpty {
                ScrollView {
                    Text(report).font(.caption).textSelection(.enabled)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }.frame(maxHeight: 60)
            }
            Multiline(value: $script, hint: "Dán SRT hoặc mỗi câu một dòng.\n\n[00:00 - 00:05] Câu thuyết minh đầu tiên.")
        }
    }

    private func edit(_ operation: String) {
        job.run("editDubScript", ["operation": operation, "text": script, "interval": interval]) { event in
            if let text = event.text { script = text }
        }
    }

    private func loadScript() {
        let types = ["srt", "txt"].compactMap { UTType(filenameExtension: $0) }
        guard let path = selectFiles(types).first else { return }
        do {
            script = try String(contentsOf: URL(filePath: path), encoding: .utf8)
        } catch { job.error = "Không đọc được kịch bản. Hãy lưu tệp dưới dạng UTF-8." }
    }
}
