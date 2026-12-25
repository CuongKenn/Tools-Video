import Foundation
import Observation

struct VideoResult: Decodable, Identifiable {
    let title: String
    let url: String
    let detail: String
    let description: String?
    let platform: String?
    var id: String { url }

    var webURL: URL? {
        guard let value = URL(string: url), let scheme = value.scheme?.lowercased(),
              ["http", "https"].contains(scheme), value.host != nil else { return nil }
        return value
    }
}

struct JobEvent: Decodable {
    var status: String?
    var error: String?
    var done: Bool?
    var path: String?
    var text: String?
    var completed: String?
    var items: [VideoResult]?
    var keywords: [String]?
    var ranges: [[Double]]?
    var project: String?
    var sources: [String]?
    var summary: String?
    var review: String?
    var cutSource: String?
    var cutDuration: Double?
    var cutHasAudio: Bool?
    var cutStatus: String?
    var cutProgress: Double?
    var cutFolder: String?
}

@MainActor @Observable
final class Job {
    var status = "Sẵn sàng"
    var error: String?
    var lastFile: URL?
    var paused = false
    var canPause = false
    var output = UserDefaults.standard.string(forKey: "outputFolder")
        ?? FileManager.default.homeDirectoryForCurrentUser.appending(path: "Movies/KennDev").path {
        didSet { UserDefaults.standard.set(output, forKey: "outputFolder") }
    }
    private var process: Process?
    private var cancelling = false
    var running: Bool { process != nil }

    func run(_ action: String, _ options: [String: Any], receive: @escaping (JobEvent) -> Void = { _ in }) {
        guard !running else {
            error = "KennDev đang xử lý tác vụ trước. Đợi tác vụ hoàn tất hoặc bấm Hủy trước khi chạy tác vụ khác."
            return
        }
        do {
            guard let resources = Bundle.main.resourceURL else { throw CocoaError(.fileNoSuchFile) }
            let runtime = try String(contentsOf: resources.appending(path: "runtime-path"), encoding: .utf8)
            let child = Process()
            let input = Pipe()
            let stream = Pipe()
            let usesVieNeu = (options["voice"] as? String)?.hasPrefix("vieneu:") == true
            let interpreter = usesVieNeu ? "vieneu/bin/python" : "python/bin/python"
            child.executableURL = URL(filePath: runtime).appending(path: interpreter)
            if usesVieNeu {
                var environment = ProcessInfo.processInfo.environment
                environment["HF_HUB_OFFLINE"] = "1"
                child.environment = environment
            }
            child.arguments = ["-B", "-u", resources.appending(path: "Worker/worker.py").path]
            child.currentDirectoryURL = URL(filePath: runtime, directoryHint: .isDirectory)
            child.standardInput = input
            child.standardOutput = stream
            child.standardError = stream
            var fields = options
            fields["action"] = action
            fields["output"] = output
            let data = try JSONSerialization.data(withJSONObject: fields)
            try child.run()
            process = child
            error = nil
            lastFile = nil
            cancelling = false
            paused = false
            canPause = action == "download"
            status = "Đang xử lý…"
            Task.detached {
                let handle = input.fileHandleForWriting
                defer { try? handle.close() }
                try? handle.write(contentsOf: data)
            }
            Task {
                var finished = false
                var summary: String?
                var failure: String?
                var diagnostic = ""
                let decoder = JSONDecoder()
                do {
                    for try await line in stream.fileHandleForReading.bytes.lines {
                        guard let event = try? decoder.decode(JobEvent.self, from: Data(line.utf8)) else {
                            diagnostic = String(line.suffix(500))
                            continue
                        }
                        if let message = event.status { status = message }
                        if let message = event.summary { summary = message }
                        if let path = event.path { lastFile = URL(filePath: path) }
                        if let message = event.error { failure = message }
                        if event.done == true { finished = true }
                        receive(event)
                    }
                } catch {
                    failure = error.localizedDescription
                    stop()
                }
                await Task.detached { child.waitUntilExit() }.value
                if cancelling {
                    status = "Đã hủy"
                } else if !finished || child.terminationStatus != 0 {
                    status = "Tác vụ gặp lỗi"
                    error = failure ?? (diagnostic.isEmpty ? "Không thể hoàn tất. Chạy lại build-mac.command." : diagnostic)
                } else {
                    status = summary ?? lastFile.map { "Đã lưu \($0.lastPathComponent)" } ?? "Hoàn tất"
                }
                paused = false
                process = nil
            }
        } catch {
            self.error = "\(error.localizedDescription)\nHãy chạy build-mac.command trong thư mục Tools-Video."
        }
    }

    func togglePause() {
        guard let child = process, child.isRunning, canPause, !cancelling else { return }
        let pid = child.processIdentifier
        if getpgid(pid) == pid, killpg(pid, paused ? SIGCONT : SIGSTOP) == 0 {
            paused.toggle()
        }
    }

    func stop() {
        guard let child = process, child.isRunning else { return }
        cancelling = true
        let pid = child.processIdentifier
        if getpgid(pid) == pid {
            if paused { killpg(pid, SIGCONT) }
            killpg(pid, SIGTERM)
        } else {
            child.terminate()
        }
    }
}
