import AppKit
import Security

// This is the existing LSUIElement helper's entry point. Only the .NET worker
// owns the collection mutex, browser connections and control pipe.
@MainActor
final class CollectorSupervisor: NSObject, NSApplicationDelegate {
    // Capture paths once. Finder can rename the running bundle before placing
    // the replacement at the original location. Do not follow it into Trash.
    private let helper = URL(fileURLWithPath: Bundle.main.bundlePath)
    private var executable: URL { helper.appendingPathComponent("Contents/MacOS/HistoryManager.Agent") }
    private var outer: URL { helper.deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent() }
    private var initial: [FileStamp]?
    private var candidate: [FileStamp]?
    private var retiring = false
    private var switching = false
    private var waitingForFiles = false

    private struct FileStamp: Equatable {
        let inode: UInt64
        let modified: Date
        let size: UInt64

        init?(_ url: URL) {
            guard let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
                  let id = attrs[.systemFileNumber] as? NSNumber,
                  let date = attrs[.modificationDate] as? Date,
                  let bytes = attrs[.size] as? NSNumber else { return nil }
            inode = id.uint64Value
            modified = date
            size = bytes.uint64Value
        }
    }

    private func installedFiles() -> [FileStamp]? {
        var files = [helper, helper.appendingPathComponent("Contents/Info.plist"),
                     executable.deletingLastPathComponent().appendingPathComponent("HistoryManager.Supervisor"),
                     executable]
        if outer.pathExtension == "app" {
            files += [outer.appendingPathComponent("Contents/Info.plist"),
                      executable.deletingLastPathComponent().appendingPathComponent("HistoryManager.AgentHost.dll"),
                      executable.deletingLastPathComponent().appendingPathComponent("HistoryManager.Agent.dll")]
        }
        let stamps = files.compactMap(FileStamp.init)
        return stamps.count == files.count ? stamps : nil
    }

    // Validate the complete replacement and require the running helper's signing
    // identity. Never launch a partial copy or an unrelated same-named app.
    private static func signingRequirement() -> SecRequirement? {
        var live: SecStaticCode?
        var requirement: SecRequirement?
        guard SecStaticCodeCreateWithPath(Bundle.main.bundleURL as CFURL, [], &live) == errSecSuccess, let live,
              SecCodeCopyDesignatedRequirement(live, [], &requirement) == errSecSuccess else { return nil }
        return requirement
    }
    private let requirement = CollectorSupervisor.signingRequirement()

    private nonisolated static func validReplacement(_ outer: URL, _ helper: URL, _ requirement: SecRequirement) -> Bool {
        var next: SecStaticCode?
        guard SecStaticCodeCreateWithPath(helper as CFURL, [], &next) == errSecSuccess, let next,
              SecStaticCodeCheckValidity(next, [], requirement) == errSecSuccess else { return false }
        let check = Process()
        check.executableURL = URL(fileURLWithPath: "/usr/bin/codesign")
        check.arguments = ["--verify", "--strict", "--deep", outer.path]
        do { try check.run(); check.waitUntilExit(); return check.terminationStatus == 0 }
        catch { return false }
    }

    private func poll() async {
        guard !stopping, !retiring, !switching else { return }
        guard let current = installedFiles() else { candidate = nil; return }
        guard current != initial else {
            candidate = nil
            if waitingForFiles { start() }
            return
        }
        // Require two consecutive matching observations before a handoff.
        guard candidate == current else { candidate = current; return }
        switching = true
        defer { switching = false }
        guard let requirement else { return }
        let root = outer, target = helper
        let valid = await Task.detached(priority: .utility) {
            Self.validReplacement(root, target, requirement)
        }.value
        guard valid, !stopping, installedFiles() == current else {
            candidate = nil
            return
        }
        let marker = FileManager.default.temporaryDirectory.appendingPathComponent("historymanager-handoff-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: marker) }
        let config = NSWorkspace.OpenConfiguration()
        config.activates = false
        config.createsNewApplicationInstance = true
        config.arguments = ["--sync-agent", "--handoff-ready", marker.path]
        do {
            let next = try await NSWorkspace.shared.openApplication(at: target, configuration: config)
            for _ in 0..<100 {
                guard !stopping, !next.isTerminated, installedFiles() == current else { return }
                if (try? String(contentsOf: marker, encoding: .utf8)) == "ready" {
                    // The new worker has loaded and is waiting for our mutex.
                    // Terminate only our own worker; never send STOP to the shared pipe.
                    retiring = true
                    try? FileManager.default.removeItem(at: marker)
                    if let worker, worker.isRunning { worker.terminate() }
                    else { NSApp.terminate(nil) }
                    return
                }
                try await Task.sleep(nanoseconds: 100_000_000)
            }
            NSLog("HistoryManager replacement did not acknowledge handoff")
        } catch {
            NSLog("HistoryManager background handoff failed: %@", error.localizedDescription)
        }
    }

    private var worker: Process?
    private var stopping = false
    private var delay = 1
    private var arguments = Array(CommandLine.arguments.dropFirst())

    func applicationDidFinishLaunching(_ notification: Notification) {
        guard arguments.contains("--sync-agent") else { NSApp.terminate(nil); return }
        initial = installedFiles()
        guard initial != nil else { NSApp.terminate(nil); return }
        if outer.pathExtension == "app" {
            Task {
                while !stopping {
                    try? await Task.sleep(nanoseconds: 3_000_000_000)
                    await poll()
                }
            }
        }
        start()
    }

    private func start() {
        guard !stopping, !retiring, worker == nil else { return }
        guard installedFiles() == initial else {
            if outer.pathExtension != "app" { NSApp.terminate(nil); return }
            waitingForFiles = true
            return
        }
        waitingForFiles = false
        let process = Process()
        process.executableURL = executable
        process.arguments = arguments
        var environment = ProcessInfo.processInfo.environment
        environment["HM_SUPERVISED"] = "1"
        process.environment = environment
        let started = ProcessInfo.processInfo.systemUptime
        process.terminationHandler = { finished in
            DispatchQueue.main.async {
                self.finished(finished, started: started)
            }
        }
        do {
            try process.run()
            worker = process
        } catch {
            NSLog("HistoryManager collector launch failed: %@", error.localizedDescription)
            retry()
        }
    }

    private func finished(_ process: Process, started: TimeInterval) {
        guard worker === process else { return }
        worker = nil
        if stopping {
            NSApp.reply(toApplicationShouldTerminate: true)
            return
        }
        if retiring { NSApp.terminate(nil); return }
        let status = process.terminationStatus
        let clean = process.terminationReason == .exit ? status == 0 : [SIGTERM, SIGINT, SIGHUP].contains(status)
        // STOP, normal upgrade handoff, logout and a duplicate owner are intentional.
        if clean { NSApp.terminate(nil); return }
        if ProcessInfo.processInfo.systemUptime - started >= 60 { delay = 1 }
        NSLog("HistoryManager collector exited unexpectedly (%d)", status)
        retry()
    }

    private func retry() {
        // Never replay one-shot handoff markers or leave a second waiter queued.
        arguments = ["--sync-agent"]
        let wait = delay
        delay = min(delay * 2, 60)
        DispatchQueue.main.asyncAfter(deadline: .now() + .seconds(wait)) { self.start() }
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        stopping = true
        guard let process = worker, process.isRunning else { return .terminateNow }
        process.terminate()
        return .terminateLater
    }
}

MainActor.assumeIsolated {
    let delegate = CollectorSupervisor()
    let app = NSApplication.shared
    app.setActivationPolicy(.prohibited)
    app.delegate = delegate
    app.run()
}
