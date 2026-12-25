import SwiftUI
import UniformTypeIdentifiers

struct ShortVideo: View {
    @Binding var folder: String
    @Environment(Job.self) private var job
    @State private var choosingFolder = false
    @State private var seconds = 60
    @State private var brief = ""
    @State private var keepAudio = true

    var body: some View {
        Form {
            Section("Thư mục clip") {
                LabeledContent("Video đầu vào") {
                    HStack {
                        Text(folder.isEmpty ? "Chưa chọn thư mục" : folder)
                            .lineLimit(1)
                            .truncationMode(.middle)
                            .foregroundStyle(.secondary)
                            .help(folder)
                        Button("Chọn thư mục…", systemImage: "folder") { choosingFolder = true }
                    }
                }
                Text("Chọn thư mục kết quả từ Cắt video hoặc thư mục con của một video.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Section("Thiết lập dựng") {
                LabeledContent("Thời lượng mục tiêu") {
                    TextField("Số giây", value: $seconds, format: .number)
                        .labelsHidden()
                        .multilineTextAlignment(.trailing)
                        .frame(width: 60)
                    Stepper("Thời lượng", value: $seconds, in: 5...720, step: 5)
                        .labelsHidden()
                    Text("giây (5–720)")
                        .foregroundStyle(.secondary)
                }
                Toggle("Giữ tiếng từ clip", isOn: $keepAudio)
                LabeledContent("Yêu cầu dựng (tùy chọn)") {
                    Multiline(value: $brief, hint: "Ví dụ: ưu tiên cảnh hành động và giữ mạch diễn biến.")
                        .frame(maxWidth: 420)
                }
            }
            Section("Codex · ChatGPT") {
                Text("Codex nhận khung hình mẫu để chọn và sắp xếp clip. FFmpeg ghép hình và tiếng ngay trên máy.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
                MainButton(title: "Dựng và xuất MP4", symbol: "film") {
                    job.run("assembleShort", [
                        "shortFolder": folder, "shortSeconds": seconds,
                        "shortBrief": brief, "shortKeepAudio": keepAudio
                    ])
                }
                .disabled(job.running || folder.isEmpty || !(5...720).contains(seconds))
            }
        }
        .formStyle(.grouped)
        .disabled(job.running)
        .fileImporter(isPresented: $choosingFolder, allowedContentTypes: [.folder]) { result in
            switch result {
            case .success(let url): folder = url.path
            case .failure(let error): job.error = error.localizedDescription
            }
        }
    }
}
