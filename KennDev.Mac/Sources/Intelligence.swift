import SwiftUI
import UniformTypeIdentifiers

struct ModelPicker: View {
    @Binding var model: String
    var body: some View {
        Picker("Mô hình Whisper", selection: $model) {
            ForEach(["turbo", "tiny", "base", "small", "medium", "large"], id: \.self) { Text($0 == "turbo" ? "turbo · chính xác nhất, nhanh" : $0).tag($0) }
        }
    }
}

struct VietnameseVoices: View {
    var gemini: Bool
    var openAI = false

    var body: some View {
        Text("Linh · Trên Mac").tag("mac:Linh")
        Text("Linh · Trầm").tag("mac:Linh/deep")
        Text("Linh · Sáng").tag("mac:Linh/bright")
        Text("Hoài My · Edge").tag("vi-VN-HoaiMyNeural")
        Text("Nam Minh · Edge").tag("vi-VN-NamMinhNeural")
        if openAI {
            ForEach(["marin", "cedar", "coral", "ash"], id: \.self) { name in
                Text("\(name) · OpenAI").tag("openai:" + name)
            }
        }
        if gemini {
            ForEach(["Kore", "Puck", "Charon", "Aoede", "Zephyr", "Leda"], id: \.self) { name in
                Text("\(name) · Gemini").tag("gemini:" + name)
            }
        }
    }
}

struct VoiceOptions: View {
    @Binding var voice: String
    @Binding var rate: Double
    var gemini = false
    var openAI = false
    var body: some View {
        Picker("Giọng đọc", selection: $voice) {
            VietnameseVoices(gemini: gemini, openAI: openAI)
            Text("Jenny · Mỹ").tag("en-US-JennyNeural")
            Text("Guy · Mỹ").tag("en-US-GuyNeural")
            Text("Xiaoxiao · Trung Quốc").tag("zh-CN-XiaoxiaoNeural")
            Text("Nanami · Nhật Bản").tag("ja-JP-NanamiNeural")
        }
        Slider(value: $rate, in: -50...50, step: 5) { Text("Tốc độ \(Int(rate) + 100)%") }
        if !voice.hasPrefix("mac:") && !voice.hasPrefix("gemini:") && !voice.hasPrefix("openai:") {
            Text("Edge TTS nhận văn bản qua Internet để tạo giọng đọc.").foregroundStyle(.secondary)
        }
    }
}

struct HighlightOptions: View {
    @Binding var count: Int
    @Binding var length: Int
    var body: some View {
        Picker("Số đoạn tối đa", selection: $count) {
            ForEach([5, 10, 15, 20], id: \.self) { Text("\($0)") }
        }
        Picker("Độ dài mỗi đoạn", selection: $length) {
            Text("3 – 15 giây").tag(0)
            Text("5 – 30 giây").tag(1)
            Text("10 – 60 giây").tag(2)
        }
    }

    static let lengths = [[3, 15], [5, 30], [10, 60]]
}

struct Review: View {
    @State private var classic = false

    var body: some View {
        VStack(spacing: 0) {
            Picker("Chế độ", selection: $classic) {
                Text("Review theo thời lượng").tag(false)
                Text("Cắt highlight nhanh").tag(true)
            }
            .pickerStyle(.segmented).labelsHidden().frame(maxWidth: 440).padding(.top)
            if classic { QuickReview() } else { MovieReview() }
        }
    }
}

private struct QuickReview: View {
    @Environment(Job.self) private var job
    @State private var source = ""
    @State private var count = 10
    @State private var length = 0
    @State private var voiceover = false
    @State private var duck = true
    @State private var voice = "mac:Linh"
    @State private var rate = 0.0
    @State private var subtitles = true
    @State private var logo = ""
    @State private var preset = "1080p"
    @State private var hardware = true
    @State private var model = "base"

    var body: some View {
        Form {
            Section("Chọn cảnh nổi bật") {
                FileField(label: "Phim gốc", path: $source)
                HighlightOptions(count: $count, length: $length)
            }
            Section("Lời thoại và phụ đề") {
                Toggle("Đọc lại lời thoại bằng giọng mới", isOn: $voiceover)
                if voiceover {
                    VoiceOptions(voice: $voice, rate: $rate)
                    Toggle("Giữ tiếng phim và giảm âm lượng khi có lời đọc", isOn: $duck)
                }
                Toggle("Chèn phụ đề tự động", isOn: $subtitles)
                if subtitles || voiceover { ModelPicker(model: $model) }
            }
            Section("Xuất video") {
                FileField(label: "Logo tùy chọn", path: $logo, types: [.image])
                ExportPicker(preset: $preset)
                Toggle("Tăng tốc xuất bằng VideoToolbox", isOn: $hardware)
            }
            MainButton(title: "Tạo video review", symbol: "film.stack") {
                job.run("review", [
                    "source": source, "count": count, "length": HighlightOptions.lengths[length],
                    "voiceover": voiceover, "voice": voice, "rate": rate, "model": model,
                    "subtitles": subtitles, "logo": logo, "preset": preset, "hardware": hardware,
                    "duck": duck
                ])
            }.disabled(source.isEmpty)
        }.formStyle(.grouped)
    }
}

struct AITools: View {
    @Environment(Job.self) private var job
    @State private var tab = 0
    @State private var text = ""
    @State private var voice = "mac:Linh"
    @State private var rate = 0.0
    @State private var source = ""
    @State private var model = "base"
    @State private var subtitles = true
    @State private var transcript = ""
    @State private var video = ""
    @State private var count = 10
    @State private var length = 0
    @State private var ranges: [[Double]] = []

    var body: some View {
        Form {
            Picker("Công cụ", selection: $tab) {
                Text("Tạo giọng đọc").tag(0)
                Text("Nhận dạng lời thoại").tag(1)
                Text("Cảnh và highlight").tag(2)
            }.pickerStyle(.segmented).labelsHidden()
            switch tab {
            case 0:
                Section("Văn bản") {
                    Multiline(value: $text, hint: "Nhập lời đọc…").frame(height: 145)
                    VoiceOptions(voice: $voice, rate: $rate)
                }
                MainButton(title: "Tạo MP3", symbol: "waveform") {
                    job.run("speak", ["text": text, "voice": voice, "rate": rate])
                }.disabled(text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            case 1:
                Section {
                    FileField(label: "Video hoặc âm thanh", path: $source, types: [.movie, .audio, .audiovisualContent])
                        .onChange(of: source) { _, _ in transcript = "" }
                    ModelPicker(model: $model)
                    Toggle("Lưu phụ đề SRT", isOn: $subtitles)
                }
                MainButton(title: "Nhận dạng", symbol: "captions.bubble") {
                    job.run("transcribe", ["source": source, "model": model, "subtitles": subtitles]) { event in
                        if let result = event.text { transcript = result }
                    }
                }.disabled(source.isEmpty)
                if !transcript.isEmpty {
                    Section("Lời thoại") { Text(transcript).textSelection(.enabled) }
                }
            default:
                sceneControls
            }
        }.formStyle(.grouped)
    }

    @ViewBuilder private var sceneControls: some View {
        Section {
            FileField(label: "Video nguồn", path: $video).onChange(of: video) { _, _ in ranges = [] }
            HighlightOptions(count: $count, length: $length)
            HStack {
                Button("Phát hiện cảnh") { detect("scenes") }
                Button("Tìm highlight") { detect("highlights") }
            }.disabled(video.isEmpty)
        }
        if !ranges.isEmpty {
            Section("\(ranges.count) đoạn") {
                MainButton(title: "Trích xuất từng đoạn", symbol: "scissors") {
                    job.run("extract", ["source": video, "ranges": ranges])
                }
                ForEach(ranges.indices, id: \.self) { index in
                    let range = ranges[index]
                    Text("Đoạn \(index + 1) · \(range[0], specifier: "%.2f") – \(range[1], specifier: "%.2f") giây")
                        .monospacedDigit()
                }
            }
        }
    }

    private func detect(_ action: String) {
        ranges = []
        job.run(action, ["source": video, "count": count, "length": HighlightOptions.lengths[length]]) { event in
            if let result = event.ranges { ranges = result }
        }
    }
}
