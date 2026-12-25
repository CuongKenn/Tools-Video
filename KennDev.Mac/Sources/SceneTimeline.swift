import SwiftUI
import AVKit

private struct ShotSlot: Decodable {
    struct Candidate: Decodable {
        let source: Double
        let text: String
    }
    let start: Double
    let end: Double
    let choices: [Candidate]
}

private struct ShotThumbnail: View {
    let url: URL
    let instant: Double
    @State private var image: NSImage?

    var body: some View {
        ZStack {
            Color.black
            if let image {
                Image(nsImage: image).resizable().scaledToFit()
            } else {
                Image(systemName: "film").foregroundStyle(.white)
            }
        }
        .frame(width: 150, height: 84).clipShape(RoundedRectangle(cornerRadius: 6))
        .task(id: instant) {
            image = nil
            let generator = AVAssetImageGenerator(asset: AVURLAsset(url: url))
            generator.appliesPreferredTrackTransform = true
            generator.maximumSize = CGSize(width: 300, height: 168)
            if let result = try? await generator.image(at: CMTime(seconds: instant, preferredTimescale: 600)),
               !Task.isCancelled {
                image = NSImage(cgImage: result.image, size: .zero)
            }
        }
    }
}

struct SceneTimeline: View {
    let folder: URL
    @Environment(\.dismiss) private var dismiss
    @State private var source: URL?
    @State private var slots: [ShotSlot] = []
    @State private var chosen: [String: Int] = [:]
    @State private var initial: [Int] = []
    @State private var selected = 0
    @State private var player = AVPlayer()
    @State private var message = ""
    @State private var targeted = false

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Text("Thay cảnh").font(.title2.bold())
                Spacer()
                Button("Đóng") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Lưu lựa chọn") { save() }.buttonStyle(.borderedProminent).disabled(slots.isEmpty)
            }
            if let source, slots.indices.contains(selected) {
                HStack(spacing: 18) {
                    MacVideoPreview(player: player).frame(width: 460, height: 260)
                    VStack(alignment: .leading) {
                        Text("Cảnh \(selected + 1) / \(slots.count)").font(.headline)
                        Text("Kéo ảnh bên dưới vào ô này hoặc bấm Chọn. Mốc phụ đề và lời đọc giữ nguyên.")
                            .foregroundStyle(.secondary)
                        let choice = current(selected)
                        ShotThumbnail(url: source, instant: midpoint(selected, choice))
                            .overlay(RoundedRectangle(cornerRadius: 6).stroke(targeted ? Color.accentColor : Color.secondary, lineWidth: 2))
                            .dropDestination(for: String.self) { items, _ in
                                guard let token = items.first else { return false }
                                let pairs = token.components(separatedBy: "/")
                                guard pairs.count == 2, pairs[0] == String(selected), let i = Int(pairs[1]),
                                      slots[selected].choices.indices.contains(i) else { return false }
                                select(i)
                                return true
                            } isTargeted: { targeted = $0 }
                        Button("Khôi phục cảnh tự chọn ban đầu") {
                            chosen.removeValue(forKey: String(selected))
                            preview(initial[selected])
                        }
                    }
                }
                Text("Các phương án từ phim gốc").font(.headline)
                HStack(alignment: .top, spacing: 16) {
                    ForEach(slots[selected].choices.indices, id: \.self) { index in
                        VStack(alignment: .leading) {
                            ShotThumbnail(url: source, instant: midpoint(selected, index))
                                .draggable("\(selected)/\(index)")
                                .onTapGesture { preview(index) }
                            Text(slots[selected].choices[index].text).lineLimit(2).frame(width: 176, height: 36, alignment: .topLeading)
                            HStack {
                                Button("Xem") { preview(index) }
                                Button(index == current(selected) ? "Đã chọn" : "Chọn") { select(index) }
                                    .disabled(index == current(selected))
                            }
                        }
                    }
                }
                ScrollView(.horizontal) {
                    LazyHStack {
                        ForEach(slots.indices, id: \.self) { i in
                            Button {
                                selected = i
                                preview(current(i))
                            } label: {
                                let seconds = Int(slots[i].start)
                                Text(String(format: "%02d:%02d", seconds / 60, seconds % 60))
                                    .monospacedDigit().padding(7)
                                    .background(i == selected ? Color.accentColor.opacity(0.25) : Color.secondary.opacity(0.12),
                                                in: RoundedRectangle(cornerRadius: 6))
                            }.buttonStyle(.plain)
                        }
                    }
                }.frame(height: 50)
            }
            Text(message.isEmpty ? "Sau khi lưu, chạy lại cùng thiết lập để xuất bản dựng mới." : message)
                .foregroundStyle(.secondary)
        }
        .padding(20).frame(width: 800, height: 670)
        .onAppear { load() }
        .onDisappear { player.pause(); player.replaceCurrentItem(with: nil) }
    }

    private func current(_ i: Int) -> Int { chosen[String(i)] ?? initial[i] }

    private func midpoint(_ i: Int, _ choice: Int) -> Double {
        let slot = slots[i]
        return slot.choices[choice].source + (slot.end - slot.start) / 2
    }

    private func select(_ choice: Int) {
        chosen[String(selected)] = choice
        preview(choice)
    }

    private func preview(_ index: Int) {
        guard let source else { return }
        let slot = slots[selected]
        let position = slot.choices[index].source
        let item = AVPlayerItem(url: source)
        item.forwardPlaybackEndTime = CMTime(seconds: position + slot.end - slot.start, preferredTimescale: 600)
        player.replaceCurrentItem(with: item)
        player.seek(to: CMTime(seconds: position, preferredTimescale: 600), toleranceBefore: .zero, toleranceAfter: .zero)
        player.play()
    }

    private func load() {
        struct Progress: Decodable { let source: String }
        struct Row: Decodable { let choice: Int }
        do {
            let decoder = JSONDecoder()
            let file = try decoder.decode(Progress.self, from: Data(contentsOf: folder.appending(path: "progress.json")))
            let movie = URL(filePath: file.source)
            // Voice-paced projects store their real scene lengths separately. Choices keep the same order.
            let paced = folder.appending(path: "paced.json")
            let layout = FileManager.default.fileExists(atPath: paced.path) ? paced : folder.appending(path: "scenes.json")
            let data = try decoder.decode([ShotSlot].self, from: Data(contentsOf: layout))
            let defaults = try decoder.decode([Row].self, from: Data(contentsOf: folder.appending(path: "initial.json")))
            let saved = folder.appending(path: "choices.json")
            if FileManager.default.fileExists(atPath: saved.path) {
                chosen = try decoder.decode([String: Int].self, from: Data(contentsOf: saved))
            }
            guard FileManager.default.fileExists(atPath: movie.path), !data.isEmpty, defaults.count == data.count,
                  data.indices.allSatisfy({ i in
                      data[i].choices.indices.contains(defaults[i].choice) &&
                      data[i].choices.indices.contains(chosen[String(i)] ?? defaults[i].choice)
                  }) else { throw CocoaError(.fileReadCorruptFile) }
            initial = defaults.map(\.choice)
            source = movie
            slots = data
            preview(current(0))
        } catch { message = "Chưa thể xem cảnh. Kiểm tra phim gốc rồi chạy lại dự án với bản ứng dụng mới." }
    }

    private func save() {
        do {
            try JSONEncoder().encode(chosen).write(to: folder.appending(path: "choices.json"), options: .atomic)
            dismiss()
        } catch { message = error.localizedDescription }
    }
}
