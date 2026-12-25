import SwiftUI
import UniformTypeIdentifiers

struct Downloads: View {
    let tool: Tool
    @Environment(Job.self) private var job
    @State private var urls = ""
    @State private var queue: [String] = []
    @State private var quality = "best"
    @State private var parallel = 2
    @State private var limit = 0
    @State private var subtitles = false
    @State private var cover = false
    @State private var metadata = false
    @State private var info = ""
    @State private var episodePage = ""
    @State private var biliQuality = 0
    @State private var mode = "Tất cả"
    @State private var pages = ""
    @State private var customName = ""
    @State private var skipSubtitle = false
    @State private var international = false
    @State private var cookie = ""

    private var lines: [String] {
        urls.split(whereSeparator: \.isNewline)
            .map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
    }

    var body: some View {
        Form {
            Section(tool == .bili ? "Liên kết hoặc mã BV, AV, EP" : "Liên kết video, danh sách phát hoặc kênh") {
                Multiline(value: $urls, hint: "Mỗi đường dẫn một dòng").frame(height: 105)
                    .onChange(of: urls) { _, _ in info = ""; episodePage = "" }
                HStack {
                    Button("Dán từ bộ nhớ tạm") {
                        if let text = NSPasteboard.general.string(forType: .string) {
                            urls += (urls.isEmpty ? "" : "\n") + text
                        }
                    }
                    Button("Xem thông tin") { submit(infoOnly: true) }.disabled(lines.isEmpty)
                    Spacer()
                    if !lines.isEmpty { Text("\(lines.count) mục").foregroundStyle(.secondary) }
                }
                if tool == .download, lines.count == 1,
                   let host = URL(string: lines[0])?.host()?.lowercased(),
                   ["phimmoiz.cfd", "www.phimmoiz.cfd"].contains(host) {
                    FileField(label: "Trang HTML đã lưu (tùy chọn khi gặp 403)", path: $episodePage, types: [.html])
                        .onChange(of: episodePage) { _, _ in info = "" }
                }
                if !info.isEmpty { Text(info).textSelection(.enabled) }
            }

            if tool == .bili { bilibili } else { downloadOptions }

            HStack {
                MainButton(title: "Tải ngay", symbol: "arrow.down.to.line") { submit() }.disabled(lines.isEmpty)
                if tool == .download {
                    Button("Thêm vào hàng đợi") {
                        for url in lines where !queue.contains(url) { queue.append(url) }
                        urls = ""
                    }.disabled(lines.isEmpty || !episodePage.isEmpty)
                }
            }
            if !queue.isEmpty {
                Section("Hàng đợi · \(queue.count)") {
                    HStack {
                        Button("Tải tất cả") { submit(queued: true) }
                        Button("Xóa hàng đợi", role: .destructive) { queue.removeAll() }
                    }
                    ForEach(queue, id: \.self) { url in
                        HStack {
                            Text(url).lineLimit(1).truncationMode(.middle)
                            Spacer()
                            Button { queue.removeAll { $0 == url } } label: {
                                Image(systemName: "minus.circle")
                            }.buttonStyle(.plain).accessibilityLabel("Xóa khỏi hàng đợi")
                        }
                    }
                }
            }
        }.formStyle(.grouped)
    }

    private var downloadOptions: some View {
        Section("Tùy chọn tải") {
            Picker("Chất lượng", selection: $quality) {
                Text("Tốt nhất").tag("best")
                ForEach(["2160", "1440", "1080", "720", "480", "360"], id: \.self) { value in
                    Text("\(value)p").tag(value)
                }
                Text("Chỉ âm thanh · MP3").tag("audio")
            }
            Stepper("Tải đồng thời \(parallel) liên kết", value: $parallel, in: 1...8)
            HStack {
                Text("Số video tối đa mỗi danh sách")
                Spacer()
                Text("0 để tải tất cả").foregroundStyle(.secondary)
                TextField("Số video", value: $limit, format: .number).labelsHidden()
                    .multilineTextAlignment(.trailing).frame(width: 70)
            }
            HStack(spacing: 24) {
                Toggle("Phụ đề", isOn: $subtitles)
                Toggle("Ảnh bìa", isOn: $cover)
                Toggle("Dữ liệu video", isOn: $metadata)
            }.toggleStyle(.checkbox)
        }
    }

    private var bilibili: some View {
        Section("Tùy chọn Bilibili") {
            TextField("Tên tệp", text: $customName, prompt: Text("Dùng tiêu đề gốc"))
            Picker("Chất lượng", selection: $biliQuality) {
                Text("Tốt nhất").tag(0)
                Text("4K").tag(120)
                Text("1080p 60 fps").tag(116)
                Text("1080p").tag(80)
                Text("720p 60 fps").tag(74)
                Text("720p").tag(64)
                Text("480p").tag(32)
                Text("360p").tag(16)
            }
            Picker("Nội dung", selection: $mode) {
                ForEach(["Tất cả", "Video", "Âm thanh", "Phụ đề"], id: \.self) { Text($0) }
            }.pickerStyle(.segmented)
            TextField("Chọn tập", text: $pages, prompt: Text("Tất cả · 1,3-5 hoặc LAST"))
            if mode == "Tất cả" { Toggle("Bỏ qua phụ đề", isOn: $skipSubtitle) }
            Toggle("Dùng API quốc tế", isOn: $international)
            SecureField("Cookie Bilibili", text: $cookie, prompt: Text("Tùy chọn, chỉ dùng trong phiên này"))
        }
    }

    private func submit(infoOnly: Bool = false, queued: Bool = false) {
        var fields: [String: Any] = [
            "urls": queued ? queue.joined(separator: "\n") : urls, "platform": tool.rawValue
        ]
        if !queued && !episodePage.isEmpty { fields["episodePage"] = episodePage }
        if tool == .bili {
            fields["options"] = [
                "cookie": cookie, "quality": biliQuality, "customFileName": customName, "selectPage": pages,
                "useIntlApi": international, "skipSubtitle": mode == "Tất cả" ? skipSubtitle : mode != "Phụ đề",
                "videoOnly": mode == "Video", "audioOnly": mode == "Âm thanh", "subtitleOnly": mode == "Phụ đề"
            ] as [String: Any]
            job.run(infoOnly ? "biliInfo" : "biliDownload", fields) { event in
                if let text = event.text { info = text }
            }
        } else {
            guard limit >= 0 else { job.error = "Số video phải từ 0 trở lên."; return }
            fields["quality"] = quality
            fields["parallel"] = parallel
            fields["limit"] = limit
            fields["subtitles"] = subtitles
            fields["thumbnail"] = cover
            fields["metadata"] = metadata
            job.run(infoOnly ? "inspect" : "download", fields) { event in
                if let text = event.text { info = text }
                if queued, let url = event.completed { queue.removeAll { $0 == url } }
            }
        }
    }
}
