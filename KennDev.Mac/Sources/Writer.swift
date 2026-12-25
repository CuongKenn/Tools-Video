import SwiftUI
import UniformTypeIdentifiers

struct FilmNotes: View {
    @Environment(Job.self) private var job
    @State private var source = ""
    @State private var hint = ""
    @State private var limit = 0
    @State private var progress = 0.0

    var body: some View {
        ScrollView { content }
    }

    private var content: some View {
        VStack(alignment: .leading, spacing: 14) {
            Label("Hiểu phim", systemImage: "brain").font(.title2.bold())
            Text("Chạy một lần cho mỗi phim. Codex đọc lời thoại và khung hình rồi ghi lại diễn biến. Khung hình và lời thoại được gửi qua mạng cho Codex.")
                .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            Divider()
            GroupBox("Phim gốc (đặt tệp .srt cùng tên bên cạnh nếu có)") {
                FileField(label: "Chưa chọn phim", path: $source,
                          types: [.movie, .video] + ["mkv", "webm"].compactMap { UTType(filenameExtension: $0) })
                    .padding(6)
            }
            Text("Tên phim, nhân vật (không bắt buộc)").font(.headline)
            Multiline(value: $hint, hint: "Ví dụ: Gió Nổi. Jiro là kỹ sư máy bay, Nahoko là vợ Jiro.")
                .frame(height: 130)
            Stepper(limit == 0 ? "Phạm vi: cả phim" : "Chỉ \(limit) phút đầu của phim",
                    value: $limit, in: 0...300, step: 10)
            ProgressView(value: progress)
            MainButton(title: "Bắt đầu đọc phim", symbol: "brain") {
                progress = 0
                job.run("filmNotes", ["source": source, "hint": hint, "limitMinutes": limit]) { event in
                    if let value = event.cutProgress { progress = value }
                }
            }.disabled(source.isEmpty || job.running)
        }.frame(maxWidth: .infinity, alignment: .leading).padding(20)
    }
}

struct Writer: View {
    @Environment(Job.self) private var job
    @State private var source = ""
    @State private var notes = ""
    @State private var voice = "vieneu:Ngọc Huyền"
    @State private var keep = 2.0
    @State private var skip = 10.0
    @State private var limit = 0
    @State private var progress = 0.0

    var body: some View {
        ScrollView { content }
    }

    private var content: some View {
        VStack(alignment: .leading, spacing: 14) {
            Label("Viết lời kể", systemImage: "text.bubble").font(.title2.bold())
            Text("Viết lời cho video đã cắt, dựa trên ghi chú phim và đo theo giọng đã chọn. Khung hình được gửi qua mạng cho Codex.")
                .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            Divider()
            GroupBox("Video đã cắt") {
                FileField(label: "Chưa chọn video", path: $source).padding(6)
            }
            GroupBox("Ghi chú phim · notes.json trong thư mục Hiểu phim") {
                FileField(label: "Chưa chọn notes.json", path: $notes, types: [.json]).padding(6)
            }
            Picker("Giọng đọc", selection: $voice) {
                Section("VieNeu · Ngoại tuyến") {
                    ForEach(Dubbing.presets, id: \.name) { preset in
                        Text(preset.name).tag("vieneu:" + preset.name)
                    }
                }
                Divider()
                VietnameseVoices(gemini: false)
            }.frame(maxWidth: 360)
            GroupBox("Cách đã cắt (chỉ dùng khi video không có tệp .cutmap.json bên cạnh)") {
                HStack {
                    Text("Giữ")
                    TextField("Giữ", value: $keep, format: .number).frame(width: 60)
                    Text("giây, bỏ")
                    TextField("Bỏ", value: $skip, format: .number).frame(width: 60)
                    Text("giây")
                    Spacer()
                }.padding(6)
            }
            Stepper(limit == 0 ? "Phạm vi: cả video" : "Chỉ \(limit) phút đầu của video",
                    value: $limit, in: 0...120)
            ProgressView(value: progress)
            MainButton(title: "Viết lời", symbol: "text.bubble") {
                progress = 0
                job.run("writeNarration", ["source": source, "notes": notes, "voice": voice, "rate": 0,
                                           "keep": keep, "skip": skip, "limitMinutes": limit]) { event in
                    if let value = event.cutProgress { progress = value }
                }
            }.disabled(source.isEmpty || notes.isEmpty || job.running)
        }.frame(maxWidth: .infinity, alignment: .leading).padding(20)
    }
}
