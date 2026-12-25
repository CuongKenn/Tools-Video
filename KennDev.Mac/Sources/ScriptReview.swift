import SwiftUI
import AVFoundation

// lines.json is written by the worker when a project stops before rendering.
private struct ReviewLine: Codable, Identifiable {
    let index: Int
    let start: Double
    let end: Double
    let srtStart: Double
    let srtEnd: Double
    var role: String
    let speaker: String?
    let emotion: String?
    var text: String
    let audio: String?
    let seconds: Double?
    let speed: Double?
    var id: Int { index }
}

private struct ReviewFile: Codable {
    let key: String
    var lines: [ReviewLine]
    let warnings: [String]
    let quotes: [String]?
}

struct ScriptReview: View {
    let folder: URL
    let busy: Bool
    let rerun: () -> Void
    @Environment(\.dismiss) private var dismiss
    @State private var file: ReviewFile?
    @State private var original: [ReviewLine] = []
    @State private var player = AVQueuePlayer()
    @State private var playing: Int?
    @State private var message = ""

    private var edited: Bool {
        guard let file else { return false }
        return zip(file.lines, original).contains { $0.text != $1.text || $0.role != $1.role }
    }
    private var invalid: Bool {
        file?.lines.contains { $0.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty } ?? true
    }
    private var fast: Int { file?.lines.filter { ($0.speed ?? 1) > 1.15 }.count ?? 0 }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Duyệt lời thoại").font(.title2.bold())
                Spacer()
                if file?.lines.contains(where: { $0.audio != nil }) == true {
                    Button(playing == nil ? "Nghe tất cả" : "Dừng") { playing == nil ? play(from: 0) : stop() }
                }
                Button("Đóng") { stop(); dismiss() }.keyboardShortcut(.cancelAction)
            }
            if let file {
                Text(summary(file)).foregroundStyle(.secondary)
                if !file.warnings.isEmpty {
                    DisclosureGroup("Cần xem lại · \(file.warnings.count)") {
                        ScrollView {
                            VStack(alignment: .leading, spacing: 4) {
                                ForEach(file.warnings, id: \.self) { Text("• " + $0).textSelection(.enabled) }
                            }.frame(maxWidth: .infinity, alignment: .leading)
                        }.frame(maxHeight: 110)
                    }
                }
                List {
                    ForEach(Binding(get: { self.file?.lines ?? [] }, set: { self.file?.lines = $0 })) { $line in
                        row($line)
                    }
                }
                .listStyle(.inset)
                HStack {
                    Text(message.isEmpty ? footer : message).foregroundStyle(.secondary).lineLimit(2)
                    Spacer()
                    Button("Hoàn tác") { self.file?.lines = original }.disabled(!edited)
                    Button("Lưu và tạo lại giọng") { save() }
                        .disabled(!edited || invalid || busy)
                    Button("Duyệt và dựng video") { approve() }
                        .buttonStyle(.borderedProminent)
                        .disabled(edited || busy)
                        .keyboardShortcut(.defaultAction)
                }
            } else {
                Spacer()
                Text(message.isEmpty ? "Chưa có lời thoại chờ duyệt. Bật Dừng để duyệt lời thoại rồi chạy dự án." : message)
                    .foregroundStyle(.secondary)
                Spacer()
            }
        }
        .padding(20).frame(width: 860, height: 640)
        .onAppear { load() }
        .onDisappear { stop() }
        .onReceive(NotificationCenter.default.publisher(for: AVPlayerItem.didPlayToEndTimeNotification)) { note in
            guard let item = note.object as? AVPlayerItem, item === player.items().last else {
                if let next = playing { playing = next + 1 }
                return
            }
            playing = nil
        }
    }

    private var footer: String {
        if busy { return "Đợi tác vụ hiện tại xong rồi duyệt." }
        if edited { return "Đã sửa. Lưu để tạo lại giọng và nghe lại trước khi duyệt." }
        return "Nghe từng câu. Sửa chữ hoặc vai nếu cần. Duyệt khi đã đúng."
    }

    private func summary(_ file: ReviewFile) -> String {
        let total = file.lines.last?.end ?? 0
        var parts = ["\(file.lines.count) câu", String(format: "%d:%02d", Int(total) / 60, Int(total) % 60)]
        if let quotes = file.quotes, !quotes.isEmpty { parts.append("\(quotes.count) câu thoại gốc chèn giữa") }
        if fast > 0 { parts.append("\(fast) câu phải đọc nhanh, nên rút gọn") }
        return parts.joined(separator: " · ")
    }

    @ViewBuilder private func row(_ line: Binding<ReviewLine>) -> some View {
        let value = line.wrappedValue
        HStack(alignment: .top, spacing: 10) {
            VStack(alignment: .leading, spacing: 4) {
                Text(clock(value.start)).monospacedDigit().font(.callout.bold())
                if let seconds = value.seconds {
                    Text(String(format: "%.1f giây", seconds)).font(.caption).foregroundStyle(.secondary)
                }
                if let speed = value.speed, speed > 1.15 {
                    Text(String(format: "nhanh %.2fx", speed)).font(.caption.bold()).foregroundStyle(.orange)
                }
            }.frame(width: 78, alignment: .leading)
            VStack(alignment: .leading, spacing: 4) {
                TextField("Lời đọc", text: line.text, axis: .vertical)
                    .textFieldStyle(.roundedBorder).lineLimit(1...4)
                HStack(spacing: 8) {
                    Picker("Vai", selection: line.role) {
                        Text("Dẫn").tag("dẫn"); Text("Nam").tag("nam"); Text("Nữ").tag("nữ")
                    }.pickerStyle(.segmented).frame(width: 170).labelsHidden()
                    if let speaker = value.speaker, !speaker.isEmpty {
                        Text(speaker).font(.caption).foregroundStyle(.secondary)
                    }
                    if let emotion = value.emotion, !emotion.isEmpty {
                        Text(emotion).font(.caption).foregroundStyle(.secondary)
                    }
                }
            }
            Button {
                playing == value.index ? stop() : play(from: value.index, only: true)
            } label: {
                Image(systemName: playing == value.index ? "stop.fill" : "play.fill")
            }
            .disabled(value.audio == nil || value.text != original[value.index].text || value.role != original[value.index].role)
            .help("Nghe câu này. Sau khi sửa, lưu để tạo lại giọng.")
        }
        .padding(.vertical, 4)
        .background(playing == value.index ? Color.accentColor.opacity(0.12) : Color.clear)
    }

    private func clock(_ seconds: Double) -> String {
        String(format: "%02d:%02d", Int(seconds) / 60, Int(seconds) % 60)
    }

    private func play(from index: Int, only: Bool = false) {
        guard let lines = file?.lines else { return }
        stop()
        let chosen = only ? [lines[index]] : Array(lines[index...])
        for line in chosen {
            if let path = line.audio, FileManager.default.fileExists(atPath: path) {
                player.insert(AVPlayerItem(url: URL(filePath: path)), after: nil)
            }
        }
        guard !player.items().isEmpty else { message = "Chưa có tệp giọng. Chạy lại dự án."; return }
        playing = index
        player.play()
    }

    private func stop() {
        player.pause()
        player.removeAllItems()
        playing = nil
    }

    private func load() {
        do {
            let data = try Data(contentsOf: folder.appending(path: "lines.json"))
            let decoded = try JSONDecoder().decode(ReviewFile.self, from: data)
            file = decoded
            original = decoded.lines
        } catch {
            message = "Chưa có lời thoại chờ duyệt. Bật Dừng để duyệt lời thoại rồi chạy dự án."
        }
    }

    private func srtTime(_ seconds: Double) -> String {
        let millis = Int((seconds * 1000).rounded())
        return String(format: "%02d:%02d:%02d,%03d", millis / 3_600_000, millis / 60_000 % 60, millis / 1000 % 60, millis % 1000)
    }

    private func save() {
        guard let lines = file?.lines else { return }
        // The worker reads [vai] tags and keeps the planned clock of script.srt.
        let srt = lines.enumerated().map { offset, line in
            let text = line.text.split(whereSeparator: \.isNewline).joined(separator: " ")
                .trimmingCharacters(in: .whitespaces)
            return "\(offset + 1)\n\(srtTime(line.srtStart)) --> \(srtTime(line.srtEnd))\n[\(line.role)] \(text)\n"
        }.joined(separator: "\n")
        do {
            stop()
            try srt.write(to: folder.appending(path: "script.srt"), atomically: true, encoding: .utf8)
            try? FileManager.default.removeItem(at: folder.appending(path: "approved.json"))
            dismiss()
            rerun()
        } catch { message = error.localizedDescription }
    }

    private func approve() {
        guard let file else { return }
        do {
            stop()
            let data = try JSONSerialization.data(withJSONObject: ["key": file.key])
            try data.write(to: folder.appending(path: "approved.json"), options: .atomic)
            dismiss()
            rerun()
        } catch { message = error.localizedDescription }
    }
}
