import SwiftUI
import WebKit

struct Discovery: View {
    let tool: Tool
    @Environment(Job.self) private var job
    @State private var query = ""
    @State private var platforms: Set<String> = ["YouTube", "Bilibili"]
    @State private var minViews = 0
    @State private var count = 20
    @State private var keywords: [String] = []
    @State private var platform = "YouTube"
    @State private var country = "VN"
    @State private var channel = ""
    @State private var items: [VideoResult] = []
    @State private var selected: Set<String> = []
    @State private var preview: VideoResult?
    @State private var report = ""
    @State private var manualSearch: [String: URL] = [:]
    private let quick = ["Bếp": "厨房神器", "Công nghệ": "数码好物", "Dọn nhà": "清洁神器", "Thời trang": "穿搭分享",
                         "Làm đẹp": "美妆好物", "Game": "游戏精彩", "Thú cưng": "萌宠日常", "Ẩm thực": "美食探店"]
    private let countries = ["VN", "US", "JP", "KR", "TW", "TH", "ID", "PH", "MY", "SG", "IN", "GB",
                             "DE", "FR", "BR", "MX", "RU", "CN"]

    var body: some View {
        Form {
            if tool == .hunt { hunter } else { trends }
            if !report.isEmpty {
                if tool == .trends {
                    DisclosureGroup("Phân tích và đề xuất") { Text(report).textSelection(.enabled) }
                } else {
                    Text(report)
                }
            }
            if !items.isEmpty { results }
            if !manualSearch.isEmpty {
                Section("Tìm trực tiếp trên trang") {
                    ForEach(manualSearch.keys.sorted(), id: \.self) { name in
                        if let url = manualSearch[name] {
                            Link("Mở kết quả \(name)", destination: url)
                        }
                    }
                    Text("Sao chép liên kết video vào mục Tải video để tải về.")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
        }
        .formStyle(.grouped)
        .sheet(item: $preview) { video in
            VStack(alignment: .leading) {
                HStack {
                    Text(video.title).font(.headline).lineLimit(2)
                    Spacer()
                    Button("Đóng") { preview = nil }.keyboardShortcut(.cancelAction)
                }
                if let url = video.webURL {
                    SitePlayer(url: url)
                    Text(video.detail).foregroundStyle(.secondary)
                    if let description = video.description { Text(description).lineLimit(2) }
                    HStack {
                        Button("Mở trong trình duyệt") { NSWorkspace.shared.open(url) }
                        Spacer()
                        Button("Tải video") {
                            preview = nil
                            job.run("download", ["urls": video.url])
                        }.buttonStyle(.borderedProminent)
                    }
                }
            }.padding().frame(width: 810, height: 580)
        }
    }

    private var hunter: some View {
        Section {
            TextField("Từ khóa", text: $query)
            HStack {
                Menu("Chọn nhanh") {
                    ForEach(quick.keys.sorted(), id: \.self) { key in
                        Button(key) { query = quick[key] ?? "" }
                    }
                }.fixedSize()
                Button("Cập nhật từ khóa Bilibili") {
                    job.run("keywords", [:]) { event in
                        if let words = event.keywords { keywords = words }
                    }
                }
                if !keywords.isEmpty {
                    Menu("Phổ biến") {
                        ForEach(keywords, id: \.self) { word in Button(word) { query = word } }
                    }.fixedSize()
                }
            }
            HStack(spacing: 20) {
                ForEach(["Bilibili", "Douyin", "TikTok", "YouTube"], id: \.self) { name in
                    Toggle(name, isOn: Binding(get: { platforms.contains(name) }, set: { value in
                        if value { platforms.insert(name) } else { platforms.remove(name) }
                    }))
                }
            }.toggleStyle(.checkbox)
            Picker("Lượt xem tối thiểu", selection: $minViews) {
                Text("Tất cả").tag(0)
                ForEach([1000, 10000, 100000, 1000000], id: \.self) { Text($0.formatted()) }
            }
            Picker("Số kết quả tối đa", selection: $count) {
                ForEach([10, 20, 50], id: \.self) { Text("\($0)") }
            }
            MainButton(title: "Tìm video", symbol: "magnifyingglass") {
                let hunt: [String: Any] = ["minViews": minViews, "maxResults": count, "platforms": Array(platforms)]
                search("hunt", ["keyword": query, "hunt": hunt])
            }.disabled(query.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || platforms.isEmpty)
        }
    }

    @ViewBuilder private var trends: some View {
        Section {
            Picker("Nền tảng", selection: $platform) {
                Text("YouTube").tag("YouTube")
                Text("TikTok").tag("TikTok")
            }.pickerStyle(.segmented)
            Picker("Khu vực", selection: $country) {
                ForEach(countries, id: \.self) { code in
                    Text(Locale(identifier: "vi").localizedString(forRegionCode: code) ?? code).tag(code)
                }
            }
            TextField("Chủ đề gợi ý", text: $query, prompt: Text("Tùy chọn"))
            MainButton(title: "Tìm và phân tích xu hướng", symbol: "chart.line.uptrend.xyaxis") {
                search("trends", ["platform": platform, "country": country, "keyword": query])
            }
            Text("Kết quả dựa trên từ khóa và hashtag của khu vực.").font(.caption).foregroundStyle(.secondary)
        }
        Section("Phân tích kênh") {
            TextField("Liên kết kênh", text: $channel)
            Button("Phân tích kênh") {
                search("channel", ["platform": platform, "urls": channel])
            }.disabled(channel.isEmpty)
        }
    }

    private var results: some View {
        Section("Video · \(items.count)") {
            HStack {
                Button(selected.count == items.count ? "Bỏ chọn tất cả" : "Chọn tất cả") {
                    selected = selected.count == items.count ? [] : Set(items.map(\.url))
                }
                Spacer()
                Button("Tải \(selected.count) video") {
                    job.run("download", ["urls": items.filter { selected.contains($0.url) }.map(\.url).joined(separator: "\n")])
                }.disabled(selected.isEmpty)
            }
            ForEach(items) { item in
                HStack {
                    Toggle("Chọn", isOn: Binding(get: { selected.contains(item.url) }, set: { value in
                        if value { selected.insert(item.url) } else { selected.remove(item.url) }
                    })).labelsHidden().toggleStyle(.checkbox)
                    VStack(alignment: .leading, spacing: 4) {
                        Text(item.title).lineLimit(2)
                        Text(item.detail).font(.caption).foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("Xem") { preview = item }
                }
            }
        }
    }

    private func search(_ action: String, _ fields: [String: Any]) {
        report = ""
        manualSearch = [:]
        selected = []
        items = []
        job.run(action, fields) { event in
            if let rows = event.items {
                var seen: Set<String> = []
                items = rows.filter { $0.webURL != nil && seen.insert($0.url).inserted }
                if tool == .hunt {
                    for platform in platforms where !items.contains(where: { $0.platform == platform }) {
                        manualSearch[platform] = searchURL(platform)
                    }
                }
            }
            if let text = event.text { report = text }
        }
    }

    private func searchURL(_ platform: String) -> URL? {
        switch platform {
        case "TikTok":
            return URL(string: "https://www.tiktok.com/search/video")?.appending(queryItems: [.init(name: "q", value: query)])
        case "Douyin":
            return URL(string: "https://www.douyin.com/search")?.appending(component: query)
        case "Bilibili":
            return URL(string: "https://search.bilibili.com/all")?.appending(queryItems: [.init(name: "keyword", value: query)])
        default:
            return URL(string: "https://www.youtube.com/results")?.appending(queryItems: [.init(name: "search_query", value: query)])
        }
    }
}

private struct SitePlayer: NSViewRepresentable {
    let url: URL

    func makeNSView(context: Context) -> WKWebView {
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        let browser = WKWebView(frame: .zero, configuration: config)
        browser.load(URLRequest(url: url))
        return browser
    }

    func updateNSView(_ nsView: WKWebView, context: Context) {}
}
