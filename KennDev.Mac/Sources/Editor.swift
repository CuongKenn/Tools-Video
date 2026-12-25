import SwiftUI
import AVKit
import UniformTypeIdentifiers

struct MacVideoPreview: NSViewRepresentable {
    let player: AVPlayer

    func makeNSView(context: Context) -> AVPlayerView {
        let view = AVPlayerView()
        view.controlsStyle = .inline
        view.player = player
        return view
    }

    func updateNSView(_ view: AVPlayerView, context: Context) {
        if view.player !== player { view.player = player }
    }
}

struct ExportPicker: View {
    @Binding var preset: String
    var body: some View {
        Picker("Định dạng", selection: $preset) {
            Text("YouTube · 1080p").tag("1080p")
            Text("YouTube · 4K").tag("4K")
            Text("TikTok · 9:16").tag("TikTok")
            Text("Instagram · 1:1").tag("Instagram")
            Text("Facebook · 720p").tag("Facebook")
            Text("Xem nhanh · 480p").tag("Preview")
        }
    }
}

private enum Edit: String, CaseIterable {
    case trim = "Cắt video", merge = "Ghép video", speed = "Đổi tốc độ", resize = "Đổi kích thước"
    case filter = "Bộ lọc màu", text = "Chèn chữ", logo = "Chèn logo", captions = "Chèn phụ đề"
    case mix = "Nhạc nền", duck = "Tự giảm nhạc khi có lời", replace = "Thay âm thanh"
    case extractAudio = "Trích xuất MP3", silence = "Cắt khoảng im lặng"
    case autoCaptions = "Phụ đề tự động", export = "Xuất video"

    var action: String { String(describing: self) }
}

struct Editor: View {
    let active: Bool
    @Environment(Job.self) private var job
    @State private var source = ""
    @State private var lastEdit = ""
    @State private var player = AVPlayer()
    @State private var operation: Edit = .trim
    @State private var parts: [String] = []
    @State private var start = "0"
    @State private var end = ""
    @State private var speed = 1.5
    @State private var width = "1280"
    @State private var height = "720"
    @State private var effect = "B/W"
    @State private var text = ""
    @State private var extra = ""
    @State private var volume = 0.2
    @State private var preset = "1080p"
    @State private var model = "base"

    var body: some View {
        Form {
            Section {
                FileField(label: "Video gốc", path: $source)
                if !source.isEmpty {
                    MacVideoPreview(player: player).frame(minHeight: 220, idealHeight: 275)
                        .clipShape(RoundedRectangle(cornerRadius: 10))
                }
                if !lastEdit.isEmpty {
                    Button("Dùng bản vừa xuất để chỉnh tiếp") { source = lastEdit }
                }
            }
            Section("Chỉnh sửa") {
                Picker("Thao tác", selection: $operation) {
                    ForEach(Edit.allCases, id: \.self) { item in Text(item.rawValue).tag(item) }
                }
                .onChange(of: operation) { _, _ in extra = "" }
                controls
            }
            MainButton(title: operation.rawValue, symbol: "square.and.arrow.down") {
                player.pause()
                let options: [String: Any] = [
                    "source": source, "extra": extra, "text": text, "parts": parts,
                    "start": seconds(start), "end": seconds(end), "speed": speed,
                    "width": width, "height": height, "filter": effect, "volume": volume,
                    "preset": preset, "model": model, "fromEditor": true
                ]
                job.run(operation.action, options) { event in
                    if let path = event.path, operation != .extractAudio { lastEdit = path }
                }
            }.disabled(source.isEmpty || missingInput)
        }
        .formStyle(.grouped)
        .onChange(of: source) { _, path in
            player.pause()
            player.replaceCurrentItem(with: path.isEmpty ? nil : AVPlayerItem(url: URL(filePath: path)))
            start = "0"
            end = ""
            lastEdit = ""
        }
        .onChange(of: active) { _, visible in if !visible { player.pause() } }
    }

    private var missingInput: Bool {
        switch operation {
        case .merge: parts.isEmpty
        case .text: text.isEmpty
        case .captions, .logo, .mix, .duck, .replace: extra.isEmpty
        default: false
        }
    }

    private func seconds(_ value: String) -> String { value.replacingOccurrences(of: ",", with: ".") }

    @ViewBuilder private var controls: some View {
        switch operation {
        case .trim:
            HStack {
                TextField("Từ giây", text: $start)
                Button("Lấy mốc đầu") { start = String(player.currentTime().seconds) }
            }
            HStack {
                TextField("Đến giây", text: $end, prompt: Text("Hết video"))
                Button("Lấy mốc cuối") { end = String(player.currentTime().seconds) }
            }
        case .merge:
            Button("Thêm video vào cuối…") { parts += selectFiles([.movie, .video], multiple: true) }
            ForEach(Array(parts.enumerated()), id: \.offset) { index, path in
                HStack {
                    Text("\(index + 2). \(URL(filePath: path).lastPathComponent)")
                    Spacer()
                    Button("Bỏ") { parts.remove(at: index) }
                }
            }
        case .speed:
            Slider(value: $speed, in: 0.5...4, step: 0.25) { Text("Tốc độ \(speed, specifier: "%.2f")×") }
        case .resize:
            TextField("Chiều rộng (px)", text: $width)
            TextField("Chiều cao (px)", text: $height)
        case .filter:
            Picker("Bộ lọc", selection: $effect) {
                ForEach(["B/W", "Sepia", "Vintage", "Dramatic", "Warm", "Cool"], id: \.self) { Text($0) }
            }.pickerStyle(.segmented)
        case .text: TextField("Nội dung", text: $text)
        case .logo: FileField(label: "Ảnh logo", path: $extra, types: [.image])
        case .captions: FileField(label: "Phụ đề SRT, ASS, SSA hoặc VTT", path: $extra, types: [.data])
        case .mix, .duck, .replace:
            FileField(label: "Tệp âm thanh", path: $extra, types: [.audio, .movie])
            if operation != .replace {
                Slider(value: $volume, in: 0...1) { Text("Âm lượng nhạc \(Int(volume * 100))%") }
            }
        case .autoCaptions: ModelPicker(model: $model)
        case .export: ExportPicker(preset: $preset)
        case .silence, .extractAudio: EmptyView()
        }
    }
}
