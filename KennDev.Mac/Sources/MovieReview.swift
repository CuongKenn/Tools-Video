import SwiftUI
import UniformTypeIdentifiers

// Only these fields are persisted. API keys and URLs stay in memory.
private struct ReviewOptions: Codable {
    var sources: [String] = []
    var originalSrt = ""
    var minutes = 18
    var model = "turbo"
    var cloud = false
    var writer: String?
    var storyMode: Bool?
    var crossEdit: Bool?
    var fallback: Bool?
    var expressive: Bool?
    var voiceFirst: Bool?
    var fitLines: Bool?
    var stopForReview: Bool?
    var originalQuotes: Bool?
    var aiCheck: Bool?
    var openaiModel: String?
    var claudeModel: String?
    var codexCLIModel: String?
    var claudeCLIModel: String?
    var selected: String { writer ?? (cloud ? "gemini" : "local") }
    var style = "Kể chuyện"
    var channel = ""
    var characterNames: String?
    var sendFrames = false
    var generateImages = false
    var waitCloud = true
    var revision = 1
    var geminiModel = "gemini-3.8-flash"
    var imageModel = "gemini-3.1-flash-image"
    var voiceover = false
    var voice = "mac:Linh"
    var rate = 0.0
    var useCast = false
    var actor = "mac:Linh/deep"
    var actress = "mac:Linh/bright"
    var duck = true
    var subtitles = true
    var preset = "1080p"
    var videoToolbox: Bool?
    var logo = ""

    var writerModel: String {
        get {
            switch selected {
            case "codex": codexCLIModel ?? ""
            case "claude": claudeCLIModel ?? ""
            case "openai": openaiModel ?? "gpt-6-luna"
            case "anthropic": claudeModel ?? "claude-sonnet-5-6"
            case "gemini": geminiModel
            default: ""
            }
        }
        set {
            switch selected {
            case "codex": codexCLIModel = newValue
            case "claude": claudeCLIModel = newValue
            case "openai": openaiModel = newValue
            case "anthropic": claudeModel = newValue
            case "gemini": geminiModel = newValue
            default: break
            }
        }
    }
}

struct MovieReview: View {
    @Environment(Job.self) private var job
    @AppStorage("movieReviewOptions") private var saved = Data()
    @State private var projects: [String] = UserDefaults.standard.stringArray(forKey: "movieReviewProjects") ?? []
    @State private var options = ReviewOptions(writer: "codex", storyMode: true, expressive: true, rate: 10)
    @State private var urls = ""
    @State private var secret = ""
    @State private var openaiKey = ""
    @State private var anthropicKey = ""
    @State private var editingModelID = false
    private var provider: String { options.selected }
    private var isCLI: Bool { ["codex", "claude"].contains(provider) }
    private var usesOpenAI: Bool {
        let voices = options.useCast ? [options.voice, options.actor, options.actress] : [options.voice]
        return provider == "openai" || (provider != "local" && provider != "gemini" &&
            (options.generateImages || (options.voiceover && voices.contains { $0.hasPrefix("openai:") })))
    }
    private var sourceBlocker: String? {
        if options.sources.isEmpty && links.isEmpty {
            return "Chưa có phim nguồn. Chọn tệp phim trên Mac hoặc dán liên kết video."
        }
        for (index, link) in links.enumerated() {
            let url = URLComponents(string: link)
            guard let scheme = url?.scheme?.lowercased(), ["http", "https"].contains(scheme),
                  let host = url?.host, !host.isEmpty,
                  !link.contains(where: { $0.isWhitespace || $0 == "\"" || $0 == "\\" }) else {
                return "Liên kết thứ \(index + 1) chưa hợp lệ. Dán một URL http hoặc https trên mỗi dòng."
            }
        }
        return nil
    }
    private var startBlocker: String? {
        if let sourceBlocker { return sourceBlocker }
        func blank(_ key: String) -> Bool { key.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
        if usesOpenAI && blank(openaiKey) {
            return provider == "openai" ? "Nhập khóa OpenAI API để dùng OpenAI Batch."
                : "Nhập khóa OpenAI API hoặc tắt tạo ảnh OpenAI và chọn giọng Linh nếu đang dùng giọng OpenAI."
        }
        if provider == "gemini" && blank(secret) { return "Nhập khóa Gemini API." }
        if provider == "anthropic" && blank(anthropicKey) { return "Nhập khóa Anthropic API." }
        if provider != "local" && !isCLI && blank(options.writerModel) { return "Nhập ID mô hình viết." }
        return nil
    }
    @State private var timelineFolder: URL?
    @State private var reviewFolder: URL?
    @State private var awaitingReview: [URL] = []
    @State private var editFile: URL?
    @State private var script = ""
    @State private var copied = ""

    private var links: [String] {
        urls.split(whereSeparator: \.isNewline).map { String($0).trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
    }

    var body: some View {
        Form {
            if !projects.isEmpty { recent }
            sources
            Section("Thiết lập kịch bản") {
                Picker("Nhà cung cấp AI", selection: Binding(get: { provider }, set: { changeProvider($0) })) {
                    Text("Codex · ChatGPT").tag("codex")
                    Text("Claude Code").tag("claude")
                    Text("OpenAI API · Batch").tag("openai")
                    Text("Claude API · Batch").tag("anthropic")
                    Text("Trên Mac · Giữ lời thoại gốc").tag("local")
                    Text("Gemini Batch · Tương thích dự án cũ").tag("gemini")
                }
                if provider != "local" { writerModelPicker }
                HStack {
                    Stepper("Thời lượng đích · \(options.minutes) phút", value: $options.minutes, in: 1...60)
                    ForEach([5, 10, 15, 20, 30], id: \.self) { value in
                        Button("\(value)") { options.minutes = value }
                            .buttonStyle(.bordered)
                            .tint(value == options.minutes ? Color.accentColor : Color.secondary)
                    }
                }
                if options.originalSrt.isEmpty && (provider != "local" || options.subtitles || options.voiceover) {
                    ModelPicker(model: $options.model)
                }
                if provider == "local" {
                    Text("Chọn cảnh theo chuyển động và lời thoại. Phim ngắn hơn thời lượng đích sẽ giữ nguyên độ dài.")
                        .foregroundStyle(.secondary)
                }
            }
            if provider != "local" { writerSettings }
            if isCLI {
                Section("Biên tập nội dung") {
                    Toggle("Theo dõi cốt truyện, nhân vật và tạo mở đầu 5–10 giây",
                           isOn: Binding(get: { options.storyMode == true }, set: { options.storyMode = $0 }))
                    if options.storyMode == true {
                        let other = provider == "claude" ? "Codex" : "Claude Code"
                        Toggle("Để \(other) kiểm tra và biên tập bản nháp",
                               isOn: Binding(get: { options.crossEdit == true }, set: { options.crossEdit = $0 }))
                        Toggle("Đổi sang \(other) khi hết hạn mức",
                               isOn: Binding(get: { options.fallback == true }, set: { options.fallback = $0 }))
                        Toggle("AI rà soát kịch bản cuối và cảnh trước khi xuất",
                               isOn: Binding(get: { options.aiCheck == true }, set: { options.aiCheck = $0 }))
                        Text("Rà soát gửi thêm phụ đề đã chỉnh sửa và thông tin cảnh cho AI biên tập hoặc AI viết. Xem báo cáo bằng nút Kiểm tra.").foregroundStyle(.secondary)
                        Text("Khi dùng cả hai dịch vụ, lời thoại và dữ liệu kênh được gửi cho cả hai. Bản nháp được lưu trước bước biên tập. Nếu hết hạn mức biên tập và cho phép chuyển, ứng dụng dùng bản của AI còn lại.")
                            .foregroundStyle(.secondary)
                    }
                }
            }
            voices
            Section("Xuất video") {
                FileField(label: "Logo tùy chọn", path: $options.logo, types: [.image])
                ExportPicker(preset: $options.preset)
                Toggle("Tăng tốc xuất bằng VideoToolbox",
                       isOn: Binding(get: { options.videoToolbox != false }, set: { options.videoToolbox = $0 }))
                Toggle("Dừng để nghe và duyệt lời thoại trước khi dựng video",
                       isOn: Binding(get: { options.stopForReview != false }, set: { options.stopForReview = $0 }))
                Text("Nơi lưu → Projects. Chạy lại cùng thiết lập để tiếp tục. Bản xuất mới thay final.mp4 của dự án.")
                    .foregroundStyle(.secondary)
                MainButton(title: "Tạo Review tự động / Tiếp tục", symbol: "film.stack", action: start)
                    .disabled(startBlocker != nil || job.running)
                if let startBlocker {
                    Text(startBlocker).foregroundStyle(.secondary)
                }
            }
            Section("Trợ lý Gemini") {
                HStack {
                    ForEach(["thumbnail", "seo"], id: \.self) { name in
                        Button(copied == name ? "Đã sao chép" : "Sao chép \(name == "seo" ? "SEO" : "Thumbnail")") {
                            copyPrompt(name)
                        }
                    }
                    Link("Mở Kỹ năng Gemini", destination: URL(string: "https://gemini.google.com/customize/skills")!)
                }
                Text("Để cài trên tài khoản khác, mở Kỹ năng, chọn Tạo thủ công rồi dán nội dung vào Chỉ dẫn.")
                    .foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .onChange(of: projects) { _, paths in
            UserDefaults.standard.set(paths, forKey: "movieReviewProjects")
        }
        .onAppear {
            if let restored = try? JSONDecoder().decode(ReviewOptions.self, from: saved) { options = restored }
        }
        .sheet(isPresented: Binding(get: { reviewFolder != nil }, set: { if !$0 { reviewFolder = nil } })) {
            if let reviewFolder { ScriptReview(folder: reviewFolder, busy: job.running, rerun: start) }
        }
        .onChange(of: job.running) { _, running in
            // Open the first project waiting for approval once the batch has stopped.
            if !running, reviewFolder == nil, let first = awaitingReview.first {
                awaitingReview.removeAll()
                reviewFolder = first
            }
        }
        .sheet(isPresented: Binding(get: { timelineFolder != nil }, set: { if !$0 { timelineFolder = nil } })) {
            if let timelineFolder { SceneTimeline(folder: timelineFolder) }
        }
        .sheet(isPresented: Binding(get: { editFile != nil }, set: { if !$0 { editFile = nil } })) {
            VStack(alignment: .leading, spacing: 12) {
                Text("Chỉnh lời đọc").font(.title2.bold())
                Text("Giữ mốc thời gian tăng dần. Thêm [nam], [nữ] hoặc [dẫn] trước lời đọc để chỉ định vai. Sau khi lưu, chạy lại cùng thiết lập để cập nhật video.")
                TextEditor(text: $script).font(.system(.body, design: .monospaced))
                HStack {
                    Spacer()
                    Button("Hủy") { editFile = nil }.keyboardShortcut(.cancelAction)
                    Button("Lưu SRT") {
                        guard let url = editFile else { return }
                        do {
                            try script.write(to: url, atomically: true, encoding: .utf8)
                            editFile = nil
                        } catch { job.error = error.localizedDescription }
                    }.disabled(script.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                        .keyboardShortcut(.defaultAction)
                }
            }.padding(20).frame(width: 640, height: 500)
        }
    }

    @ViewBuilder private var recent: some View {
        Section("Dự án của lần chạy gần nhất") {
            ForEach(projects, id: \.self) { path in
                let folder = URL(filePath: path)
                HStack {
                    Text(folder.lastPathComponent).lineLimit(1).truncationMode(.middle)
                    Spacer()
                    Button("Duyệt lời thoại") { reviewFolder = folder }
                    Button("Thay cảnh") { timelineFolder = folder }
                    Button("Kiểm tra") {
                        let report = folder.appending(path: "quality.txt")
                        if !FileManager.default.fileExists(atPath: report.path) || !NSWorkspace.shared.open(report) {
                            job.error = "Chưa có báo cáo. Hãy hoàn tất bản dựng trước."
                        }
                    }
                    Button("Sửa SRT") {
                        let url = folder.appending(path: "script.srt")
                        do {
                            script = try String(contentsOf: url, encoding: .utf8)
                            editFile = url
                        } catch { job.error = "Chưa có kịch bản. Hãy kiểm tra tiến trình hoặc phụ đề gốc." }
                    }
                    Button("Mở thư mục") { NSWorkspace.shared.open(folder) }
                }
            }
        }
    }

    private var sources: some View {
        Section("Phim nguồn") {
            if let sourceBlocker {
                Label(sourceBlocker, systemImage: "info.circle")
                    .foregroundStyle(.secondary)
            } else {
                let count = options.sources.count + links.count
                Label("Đã thêm \(count) nguồn phim", systemImage: "checkmark.circle")
                    .foregroundStyle(.secondary)
            }
            HStack {
                Button("Chọn một hoặc nhiều phim…") {
                    for path in selectFiles([.movie, .video], multiple: true) where !options.sources.contains(path) {
                        options.sources.append(path)
                    }
                }
                Spacer()
                if !options.sources.isEmpty {
                    Button("Bỏ chọn tất cả") { options.sources.removeAll() }
                }
            }
            ForEach(options.sources, id: \.self) { path in
                HStack {
                    Text(URL(filePath: path).lastPathComponent).lineLimit(1).help(path)
                    Spacer()
                    Button { options.sources.removeAll { $0 == path } } label: {
                        Image(systemName: "xmark.circle.fill")
                    }.buttonStyle(.plain).accessibilityLabel("Bỏ phim")
                }
            }
            DisclosureGroup("Thêm phim từ đường dẫn") {
                Multiline(value: $urls, hint: "Mỗi dòng một URL video. Ứng dụng tải phim về Mac trước khi dựng.")
            }
            if options.sources.count + links.count <= 1 {
                FileField(label: "SRT gốc tùy chọn · bỏ qua Whisper", path: $options.originalSrt,
                          types: [UTType(filenameExtension: "srt") ?? .plainText])
                if options.originalSrt.isEmpty {
                    Text("Có thể để trống SRT. Khi cần lời thoại, ứng dụng sẽ dùng Whisper để nhận dạng tiếng trong phim.")
                        .foregroundStyle(.secondary)
                }
            }
        }
    }

    private var writerSettings: some View {
        Section("Kịch bản và SEO") {
            if isCLI {
                Text("Dùng tài khoản CLI đã đăng nhập. Lời thoại, mốc cảnh và thông tin kênh được gửi đến dịch vụ đã chọn. Giữ Mac hoạt động khi viết kịch bản.")
                    .foregroundStyle(.secondary)
            } else {
                if provider == "gemini" {
                    SecureField("Khóa Gemini API", text: $secret)
                    if options.generateImages { TextField("Mô hình ảnh", text: $options.imageModel) }
                } else if provider == "anthropic" {
                    SecureField("Khóa Anthropic API", text: $anthropicKey)
                }
                Toggle("Gửi thêm ảnh mẫu để phân tích phim", isOn: $options.sendFrames)
                Toggle("Chờ dịch vụ và tự dựng khi có kết quả", isOn: $options.waitCloud)
                Text("Batch gửi lời thoại, mốc cảnh và thông tin kênh lên Cloud. Chỉ tắt Mac sau khi dịch vụ nhận tất cả phim. Mở lại, nhập khóa và tiếp tục để dựng. Hủy trên Mac không hủy Batch. API có thể tính phí.")
                    .foregroundStyle(.secondary)
            }
            if usesOpenAI {
                SecureField("Khóa OpenAI API · chỉ dùng trong phiên này", text: $openaiKey)
                Text("OpenAI API tính phí riêng. Tạo ảnh gửi ba khung hình, giọng OpenAI gửi từng câu.")
                    .foregroundStyle(.secondary)
            }
            Picker("Phong cách", selection: $options.style) {
                ForEach(["Kể chuyện", "Hài hước", "Kịch tính", "Kinh dị"], id: \.self) { Text($0) }
            }
            TextField("Khán giả, múi giờ và giờ xem của kênh (tùy chọn)", text: $options.channel)
            Text("Tên nhân vật và vai (tùy chọn)")
            Multiline(value: Binding(
                get: { options.characterNames ?? "" },
                set: { options.characterNames = $0 }
            ), hint: "Ví dụ: Nhi Ga Khiung = Lee Ga-gyeong").frame(height: 90)
            Text("Mỗi dòng nhập một cặp tên nghe sai = tên đúng. Ghi vai nhân vật ở dòng riêng để AI có thêm ngữ cảnh.")
                .foregroundStyle(.secondary)
            Toggle(provider == "gemini" ? "Tạo ba ảnh bằng Gemini Image" : "Tạo ba ảnh bằng OpenAI Image",
                   isOn: $options.generateImages)
            Stepper("Phiên bản kịch bản \(options.revision)", value: $options.revision, in: 1...999)
            Text("Tăng phiên bản để gửi yêu cầu mới. Mỗi nhà cung cấp có dự án riêng.").foregroundStyle(.secondary)
        }
    }

    private var writerModels: [(name: String, id: String)] {
        switch provider {
        case "claude", "anthropic":
            [("Claude Opus 5.6", "claude-opus-5-6"), ("Claude Sonnet 5.6", "claude-sonnet-5-6"),
             ("Claude Opus 5.5", "claude-opus-5-5")]
        case "codex", "openai":
            [("GPT-6.3 Astra", "gpt-6.3-astra"), ("GPT-6.2 Sol", "gpt-6.2-sol"),
             ("GPT-6 Luna", "gpt-6-luna")]
        case "gemini":
            [("Gemini 3.8 Flash", "gemini-3.8-flash"), ("Gemini 4 Hydrogen", "gemini-4-hydrogen")]
        default: []
        }
    }

    @ViewBuilder
    private var writerModelPicker: some View {
        let models = writerModels
        let custom = !isCLI && (editingModelID || !models.contains { $0.id == options.writerModel })
        Picker("Mô hình viết", selection: Binding(
            get: { custom ? nil : Optional(options.writerModel) },
            set: { model in
                editingModelID = model == nil
                if let model { options.writerModel = model }
            }
        )) {
            if isCLI { Text("Mặc định của CLI").tag(Optional("")) }
            ForEach(models, id: \.id) { model in
                Text(model.name).tag(Optional(model.id))
            }
            if !isCLI { Text("Nhập ID mô hình").tag(nil as String?) }
        }
        if custom { TextField("ID mô hình", text: $options.writerModel) }
    }

    private var voices: some View {
        Section("Phụ đề và lồng tiếng") {
            Toggle("Chèn phụ đề vào video", isOn: $options.subtitles)
            Toggle("Tạo lời đọc theo từng câu", isOn: $options.voiceover)
            if options.voiceover {
                if isCLI && options.storyMode == true {
                    Toggle("Điều chỉnh nhịp đọc theo cảm xúc từng câu",
                           isOn: Binding(get: { options.expressive == true }, set: { options.expressive = $0 }))
                }
                if provider != "local" {
                    Toggle("Nhịp kiểu recap · đọc trước rồi cắt hình, mỗi shot 2–4 giây",
                           isOn: Binding(get: { options.voiceFirst != false }, set: { options.voiceFirst = $0 }))
                    if options.voiceFirst != false {
                        if isCLI {
                            Toggle("AI viết lại câu quá ngắn hoặc quá dài cho vừa cảnh",
                                   isOn: Binding(get: { options.fitLines != false }, set: { options.fitLines = $0 }))
                        }
                        Text("Độ dài từng cảnh theo lời đọc thật, không còn khoảng lặng. Nếu vẫn thiếu thời lượng, ứng dụng chèn câu thoại gốc của phim khi bật giữ tiếng phim. Câu đã sửa tay trong SRT được giữ nguyên.")
                            .foregroundStyle(.secondary)
                    }
                }
                VoiceOptions(voice: $options.voice, rate: $options.rate, gemini: provider == "gemini", openAI: provider != "local" && provider != "gemini")
                HStack {
                    Text("Nhịp giọng đọc")
                    Spacer()
                    Button("100%") { options.rate = 0 }
                    Button("110%") { options.rate = 10 }
                    Button("120%") { options.rate = 20 }
                }
                if provider == "gemini" {
                    Text("Giọng Gemini gửi từng câu đến Gemini TTS và có thể tính phí theo câu.")
                        .foregroundStyle(.secondary)
                }
                Toggle("Giọng riêng cho vai nam và nữ", isOn: $options.useCast)
                if options.useCast {
                    actorPicker("Vai nam", $options.actor)
                    actorPicker("Vai nữ", $options.actress)
                    Text("AI phân vai theo nội dung. Có thể gán vai trong SRT. Các giọng Edge cần mạng và gửi lời đọc đến dịch vụ trực tuyến.")
                        .foregroundStyle(.secondary)
                }
                Toggle("Giữ tiếng phim và tự giảm âm lượng khi có lời đọc", isOn: $options.duck)
                if options.duck {
                    Toggle("Chèn thoại nhân vật để lấp thời lượng thiếu (giọng kể sẽ dừng lúc đó)",
                           isOn: Binding(get: { options.originalQuotes == true }, set: { options.originalQuotes = $0 }))
                }
            }
        }
    }

    private func actorPicker(_ name: String, _ value: Binding<String>) -> some View {
        Picker(name, selection: value) {
            VietnameseVoices(gemini: provider == "gemini", openAI: provider != "local" && provider != "gemini")
        }
    }

    private func changeProvider(_ next: String) {
        guard next != provider else { return }
        editingModelID = false
        options.writer = next
        options.sendFrames = false
        options.generateImages = false
        func resetVoice(_ voice: String, _ fallback: String) -> String {
            voice.hasPrefix("gemini:") || voice.hasPrefix("openai:") ? fallback : voice
        }
        options.voice = resetVoice(options.voice, "mac:Linh")
        options.actor = resetVoice(options.actor, "mac:Linh/deep")
        options.actress = resetVoice(options.actress, "mac:Linh/bright")
    }

    private func start() {
        do {
            var submitted = options
            submitted.cloud = provider != "local"
            submitted.writer = provider
            if !isCLI || submitted.storyMode != true {
                submitted.storyMode = false
                submitted.crossEdit = false
                submitted.fallback = false
                submitted.expressive = false
                submitted.aiCheck = false
            }
            if isCLI { submitted.sendFrames = false }
            if submitted.sources.count + links.count > 1 { submitted.originalSrt = "" }
            let data = try JSONEncoder().encode(submitted)
            guard var request = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
            if !links.isEmpty { request["urls"] = links.joined(separator: "\n") }
            request["provider"] = provider
            let writerModel = submitted.writerModel.trimmingCharacters(in: .whitespacesAndNewlines)
            if !writerModel.isEmpty { request["writerModel"] = writerModel }
            request["voiceFirst"] = submitted.voiceFirst != false && submitted.voiceover && provider != "local"
            request["fitLines"] = submitted.fitLines != false && isCLI
            request["stopForReview"] = submitted.stopForReview != false
            request["hardware"] = submitted.videoToolbox != false
            request["originalQuotes"] = submitted.originalQuotes == true && submitted.duck
            if usesOpenAI { request["openaiKey"] = openaiKey.trimmingCharacters(in: .whitespacesAndNewlines) }
            switch provider {
            case "gemini":
                request["apiKey"] = secret.trimmingCharacters(in: .whitespacesAndNewlines)
                request["geminiModel"] = writerModel
            case "openai":
                request["apiKey"] = request["openaiKey"]
            case "anthropic":
                request["apiKey"] = anthropicKey.trimmingCharacters(in: .whitespacesAndNewlines)
            default: break
            }
            if submitted.useCast { request["cast"] = ["nam": submitted.actor, "nữ": submitted.actress] }
            saved = data
            projects = []
            awaitingReview = []
            job.run("movieReview", request) { event in
                if let paths = event.sources {
                    options.sources = paths
                    options.originalSrt = submitted.originalSrt
                    urls = ""
                    saved = (try? JSONEncoder().encode(options)) ?? data
                }
                if let path = event.project, !projects.contains(path) { projects.append(path) }
                if let path = event.review { awaitingReview.append(URL(filePath: path)) }
            }
        } catch { job.error = error.localizedDescription }
    }

    private func copyPrompt(_ name: String) {
        do {
            guard let folder = Bundle.main.resourceURL else { throw CocoaError(.fileNoSuchFile) }
            let prompt = try String(contentsOf: folder.appending(path: "Worker/gems/\(name).txt"), encoding: .utf8)
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(prompt, forType: .string)
            copied = name
        } catch { job.error = error.localizedDescription }
    }
}
