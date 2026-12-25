import SwiftUI
import UniformTypeIdentifiers

private struct CutVideo: Identifiable {
    let path: String
    let duration: Double?
    let hasAudio: Bool
    var status: String
    var id: String { path }
    var name: String { URL(filePath: path).lastPathComponent }
}

struct VideoCutter: View {
    private enum Activity { case reading, cutting, summarizing }

    @Environment(Job.self) private var job
    @State private var summaryMode = false
    @State private var source: CutVideo?
    @State private var minutes = "15"
    @State private var summaryMute = true
    @State private var summaryFile: URL?
    @State private var videos: [CutVideo] = []
    @State private var keep = 2.0
    @State private var skip = 10.0
    @State private var targetMinutes = 5.0
    @State private var speed = 1.0
    @State private var mute = true
    @State private var autoOpen = true
    @State private var customDestination = false
    @State private var destination = ""
    @State private var resultFolder: URL?
    @State private var activity: Activity?
    @State private var progress = 0.0
    @State private var status = "Sẵn sàng. Hãy chọn video để bắt đầu."

    private let presets: [(String, Double, Double)] = [
        ("2 / 10 · Chuẩn", 2, 10), ("2 / 15 · Ngắn", 2, 15), ("2 / 20 · Gọn", 2, 20),
        ("1,5 / 15", 1.5, 15), ("1 / 15 · Shorts", 1, 15), ("1 / 20 · Siêu ngắn", 1, 20)
    ]
    private let numberFormat = FloatingPointFormatStyle<Double>.number.precision(.fractionLength(0 ... 3))
    private var available: [CutVideo] { videos.filter { $0.duration != nil } }
    private var totalDuration: Double { available.reduce(0) { $0 + ($1.duration ?? 0) } }
    private var estimatedDuration: Double { estimate(skip: skip) }
    private var validTiming: Bool { (0.1 ... 3600).contains(keep) && (0 ... 86400).contains(skip) }
    private var validDestination: Bool { !customDestination || destination.hasPrefix("/") }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                Picker("Chế độ", selection: $summaryMode) {
                    Text("Cắt video theo nhịp").tag(false)
                    Text("Tóm tắt theo phút").tag(true)
                }
                .pickerStyle(.segmented)
                .disabled(job.running)
                .onChange(of: summaryMode) { _, _ in
                    progress = 0
                    status = "Sẵn sàng."
                }
                if summaryMode {
                    summarySettings.disabled(job.running)
                } else {
                    VStack(alignment: .leading, spacing: 12) {
                        Text("Giữ và bỏ luân phiên, rồi ghép các đoạn theo thứ tự gốc thành một MP4 cho mỗi video nguồn.")
                            .foregroundStyle(.secondary)
                        settings
                        selection
                    }
                    .disabled(job.running)
                    queue
                }
                output
                footer
            }
            .padding(20)
        }
        .onChange(of: job.running) { _, running in
            if !running { finish() }
        }
    }

    private var targetSeconds: Double? {
        let input = minutes.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: ",", with: ".")
        guard let value = Double(input), value.isFinite, value > 0 else { return nil }
        let seconds = value * 60
        return seconds.isFinite && seconds >= 1.0 / 30 ? seconds : nil
    }

    private var canStart: Bool {
        if !summaryMode { return !available.isEmpty && validTiming }
        guard let seconds = targetSeconds, let duration = source?.duration else { return false }
        return seconds <= duration
    }

    private var summarySettings: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Tự chọn cảnh theo trình tự phim và ghép thành một MP4 ở tốc độ gốc.")
                .foregroundStyle(.secondary)
            HStack {
                videoPicker
                if let source {
                    Text(source.name).lineLimit(1).truncationMode(.middle).help(source.path)
                    if let duration = source.duration {
                        Text(clock(duration)).monospacedDigit()
                    } else {
                        Text(source.status).foregroundStyle(.orange)
                    }
                }
            }
            HStack {
                Text("Thời lượng")
                TextField("Số phút", text: $minutes).frame(width: 65)
                Text("phút")
                Spacer()
                Picker("Âm thanh", selection: $summaryMute) {
                    Text("Tắt tiếng").tag(true)
                    Text("Giữ tiếng gốc").tag(false)
                }
                .fixedSize()
                .disabled(source?.hasAudio != true)
            }
            if targetSeconds == nil {
                Text("Nhập số phút dương, tối thiểu một khung hình ở 30 fps.").foregroundStyle(.orange)
            } else if let duration = source?.duration, let seconds = targetSeconds, seconds > duration {
                Text("Thời lượng tối đa của phim là \(clock(duration.rounded(.down))).").foregroundStyle(.orange)
            }
            if let source, source.duration != nil, !source.hasAudio {
                Text("Phim không có âm thanh nên bản tóm tắt chỉ có hình.").foregroundStyle(.secondary)
            }
        }
    }

    private var settings: some View {
        HStack(alignment: .top, spacing: 12) {
            GroupBox {
                VStack(alignment: .leading, spacing: 10) {
                    HStack(spacing: 16) {
                        timingField("Giữ", value: $keep, range: 0.1 ... 3600)
                        timingField("Bỏ", value: $skip, range: 0 ... 86400)
                    }
                    LazyVGrid(columns: [GridItem(.adaptive(minimum: 100), spacing: 5)], spacing: 5) {
                        ForEach(presets, id: \.0) { preset in
                            Button(preset.0) {
                                keep = preset.1
                                skip = preset.2
                            }
                            .tint(keep == preset.1 && skip == preset.2 ? Color.accentColor : nil)
                            .controlSize(.small)
                        }
                    }
                    HStack(spacing: 6) {
                        Text("Mục tiêu")
                        TextField("Số phút mục tiêu", value: $targetMinutes, format: numberFormat)
                            .labelsHidden().frame(width: 54)
                        Text("phút").foregroundStyle(.secondary)
                        Spacer(minLength: 0)
                        Button("Tính số giây bỏ", systemImage: "bolt") { calculateSkip() }
                            .disabled(available.isEmpty || !validTiming || !(targetMinutes > 0 && targetMinutes.isFinite))
                    }
                }
                .padding(5)
            } label: {
                Label("Nhịp cắt và thời lượng", systemImage: "timer")
            }
            GroupBox {
                VStack(alignment: .leading, spacing: 10) {
                    Picker("Âm thanh", selection: $mute) {
                        Text("Tắt tiếng").tag(true)
                        Text("Giữ tiếng gốc").tag(false)
                    }
                    Picker("Tốc độ", selection: $speed) {
                        ForEach([0.5, 0.75, 1.0, 1.25, 1.5, 2.0], id: \.self) { rate in
                            Text("\(rate.formatted(numberFormat))×").tag(rate)
                        }
                    }
                    Toggle("Tự mở thư mục kết quả", isOn: $autoOpen)
                }
                .padding(5)
            } label: {
                Label("Tùy chọn xuất", systemImage: "slider.horizontal.3")
            }
            .frame(width: 210)
        }
    }

    private func timingField(_ label: String, value: Binding<Double>, range: ClosedRange<Double>) -> some View {
        HStack(spacing: 5) {
            Text(label)
            TextField(label, value: value, format: numberFormat)
                .labelsHidden().multilineTextAlignment(.trailing).frame(minWidth: 48)
            Stepper(label, value: value, in: range, step: 0.5).labelsHidden()
            Text("giây").foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity)
    }

    private var selection: some View {
        ViewThatFits(in: .horizontal) {
            HStack { selectionButtons; Spacer(minLength: 12); selectionSummary }
            VStack(alignment: .leading, spacing: 7) { selectionButtons; selectionSummary }
        }
    }

    private var videoPicker: some View {
        Button("Chọn tệp video", systemImage: "plus") {
            let types = [UTType.movie, .video] + ["mkv", "webm", "flv", "wmv", "vob", "m2ts", "mts", "ts"]
                .compactMap { UTType(filenameExtension: $0) }
            let paths = selectFiles(types, multiple: !summaryMode)
            if !paths.isEmpty { inspect(paths: paths) }
        }
    }

    private var selectionButtons: some View {
        HStack(spacing: 7) {
            videoPicker
            Button("Chọn thư mục", systemImage: "folder") {
                if let path = chooseFolder() { inspect(directory: path) }
            }
            Button("Xóa danh sách", systemImage: "xmark") {
                videos.removeAll()
                progress = 0
                status = "Sẵn sàng. Hãy chọn video để bắt đầu."
            }.disabled(videos.isEmpty)
        }
    }

    private var selectionSummary: some View {
        Text("\(videos.count) video  ·  Gốc \(clock(totalDuration))  ·  Dự kiến \(clock(estimatedDuration))")
            .font(.caption.monospacedDigit()).foregroundStyle(.secondary).fixedSize()
    }

    private var queue: some View {
        Table(videos) {
            TableColumn("Tên video") { item in
                Text(item.name).lineLimit(1).truncationMode(.middle).help(item.path)
            }.width(min: 100, ideal: 210)
            TableColumn("Thời lượng gốc") { item in
                Text(item.duration.map { clock($0) } ?? "—").monospacedDigit()
            }.width(min: 83, ideal: 98)
            TableColumn("Số đoạn") { item in
                Text(item.duration.map { "\(timing($0, skip: skip).count)" } ?? "—").monospacedDigit()
            }.width(min: 54, ideal: 60)
            TableColumn("Sau khi cắt") { item in
                Text(item.duration.map { clock(timing($0, skip: skip).seconds) } ?? "—").monospacedDigit()
            }.width(min: 73, ideal: 82)
            TableColumn("Rút gọn") { item in
                Text(item.duration.map {
                    (1 - timing($0, skip: skip).seconds / $0)
                        .formatted(.percent.precision(.fractionLength(0 ... 1)))
                } ?? "—").monospacedDigit()
            }.width(min: 55, ideal: 64)
            TableColumn("Âm thanh") { item in
                Text(item.duration == nil ? "—" : mute || !item.hasAudio ? "Tắt tiếng" : "Tiếng gốc")
            }.width(min: 68, ideal: 75)
            TableColumn("Trạng thái") { item in
                Text(item.status).lineLimit(1).help(item.status)
            }.width(min: 83, ideal: 125)
        }
        .frame(minHeight: 170, idealHeight: 250)
        .overlay {
            if videos.isEmpty {
                Text(activity == .reading ? "Đang đọc video…" : "Chưa có video trong danh sách")
                    .font(.callout).foregroundStyle(.secondary).allowsHitTesting(false)
            }
        }
        .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(.quaternary).allowsHitTesting(false))
    }

    private var output: some View {
        HStack {
            Toggle("Lưu vào thư mục riêng", isOn: $customDestination)
            TextField("Thư mục lưu", text: customDestination ? $destination : .constant(""),
                      prompt: Text(URL(filePath: job.output).appending(path: "Cut film").path))
                .labelsHidden().disabled(!customDestination)
            Button("Chọn…") {
                if let path = chooseFolder(canCreate: true) { destination = path }
            }.disabled(!customDestination)
        }
        .disabled(job.running)
    }

    private var footer: some View {
        VStack(alignment: .leading, spacing: 8) {
            if activity == .reading { ProgressView().progressViewStyle(.linear) }
            else { ProgressView(value: progress) }
            Text(activity == nil ? status : job.status)
                .font(.caption).foregroundStyle(.secondary).lineLimit(2)
            HStack(spacing: 8) {
                MainButton(title: summaryMode ? "Tạo bản tóm tắt" : "Cắt và xuất video",
                           symbol: summaryMode ? "film" : "scissors") {
                    if summaryMode { summarize() } else { start() }
                }
                    .disabled(job.running || !canStart || !validDestination)
                Button("Dừng / Hủy", systemImage: "stop.circle") { job.stop() }
                    .tint(.red).disabled(activity == nil)
                Spacer()
                if summaryMode {
                    Button("Mở video", systemImage: "play.circle") {
                        if let summaryFile { NSWorkspace.shared.open(summaryFile) }
                    }.disabled(summaryFile == nil)
                } else {
                    Button("Mở thư mục kết quả", systemImage: "folder") {
                        if let resultFolder { NSWorkspace.shared.open(resultFolder) }
                    }.disabled(resultFolder == nil)
                }
            }
        }
    }

    private func chooseFolder(canCreate: Bool = false) -> String? {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = canCreate
        return panel.runModal() == .OK ? panel.url?.path : nil
    }

    private func timing(_ duration: Double, skip: Double) -> (count: Int64, seconds: Double) {
        guard validTiming else { return (0, 0) }
        let length = max(1, Int64((duration * 1000).rounded()))
        let kept = Int64((keep * 1000).rounded(.toNearestOrEven))
        let period = kept + Int64((skip * 1000).rounded(.toNearestOrEven))
        let (whole, tail) = length.quotientAndRemainder(dividingBy: period)
        return (whole + (tail > 0 ? 1 : 0), Double(whole * kept + min(kept, tail)) / 1000 / speed)
    }

    private func estimate(skip: Double) -> Double {
        available.reduce(0) { $0 + timing($1.duration ?? 0, skip: skip).seconds }
    }

    private func calculateSkip() {
        let target = targetMinutes * 60
        guard target < estimate(skip: 0) else { skip = 0; return }
        let maxSkip = Int(min(864_000, ceil((available.compactMap(\.duration).max() ?? 0) * 10)))
        guard target >= estimate(skip: Double(maxSkip) / 10) else {
            skip = Double(maxSkip) / 10
            status = "Mục tiêu thấp hơn tổng thời lượng của một đoạn giữ lại trên mỗi video."
            return
        }
        var low = 0
        var high = maxSkip
        while low < high {
            let middle = (low + high) / 2
            if estimate(skip: Double(middle) / 10) > target { low = middle + 1 }
            else { high = middle }
        }
        skip = Double(low) / 10
        status = "Đã tính số giây bỏ theo tổng thời lượng mục tiêu."
    }

    private func clock(_ duration: Double) -> String {
        let seconds = Int(duration.rounded())
        return String(format: "%02d:%02d:%02d", seconds / 3600, seconds / 60 % 60, seconds % 60)
    }

    private func inspect(paths: [String] = [], directory: String? = nil) {
        var options: [String: Any] = ["cutPaths": paths]
        if let directory { options["cutDirectory"] = directory }
        if summaryMode {
            source = nil
            summaryFile = nil
            progress = 0
        }
        activity = .reading
        job.run("inspectCuts", options, receive: receive)
        if !job.running { activity = nil }
    }

    private func summarize() {
        guard canStart, let source, let targetSeconds else { return }
        activity = .summarizing
        progress = 0
        summaryFile = nil
        var options: [String: Any] = [
            "source": source.path, "targetSeconds": targetSeconds, "mute": summaryMute || !source.hasAudio
        ]
        if customDestination { options["cutDestination"] = destination }
        job.run("minuteSummary", options, receive: receive)
        if !job.running { activity = nil }
    }

    private func start() {
        activity = .cutting
        progress = 0
        resultFolder = nil
        for index in videos.indices where videos[index].duration != nil {
            videos[index].status = "Chờ xử lý"
        }
        var options: [String: Any] = [
            "cutPaths": available.map(\.path), "keep": keep, "skip": skip,
            "speed": speed, "mute": mute, "cutJoin": true
        ]
        if customDestination { options["cutDestination"] = destination }
        job.run("exportCuts", options, receive: receive)
        if !job.running { activity = nil }
    }

    private func receive(_ event: JobEvent) {
        if let path = event.cutSource {
            if activity == .reading {
                let item = CutVideo(path: path, duration: event.cutDuration, hasAudio: event.cutHasAudio ?? false,
                                    status: event.cutStatus ?? "Chờ xử lý")
                if summaryMode {
                    source = item
                    if !item.hasAudio { summaryMute = true }
                } else if let index = videos.firstIndex(where: { $0.path == path }) { videos[index] = item }
                else { videos.append(item) }
            } else if let index = videos.firstIndex(where: { $0.path == path }), let message = event.cutStatus {
                videos[index].status = message
            }
        }
        if let value = event.cutProgress { progress = value }
        if let folder = event.cutFolder { resultFolder = URL(filePath: folder) }
    }

    private func finish() {
        guard let activity else { return }
        self.activity = nil
        status = job.status
        if activity == .summarizing, job.error == nil, status != "Đã hủy" {
            summaryFile = job.lastFile
            progress = 1
        }
        if activity == .cutting {
            for index in videos.indices where videos[index].status.hasPrefix("Đang cắt") {
                videos[index].status = status
            }
            if autoOpen, job.error == nil, status != "Đã hủy", let resultFolder {
                NSWorkspace.shared.open(resultFolder)
            }
        }
    }
}
