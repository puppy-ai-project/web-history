import AppKit
import ServiceManagement

let arguments = CommandLine.arguments
let oldAgentName = "com.withqq.web-history.agent.plist"

if let action = arguments.dropFirst().first, action.hasPrefix("--login-item-") {
    let service = SMAppService.mainApp
    do {
        switch action {
        case "--login-item-status": exit(service.status == .enabled ? 0 : 1)
        case "--login-item-enable":
            if service.status == .requiresApproval {
                throw NSError(domain: "HistoryManager", code: 1, userInfo: [NSLocalizedDescriptionKey: "请在系统设置中允许登录启动。"])
            }
            if service.status != .enabled { try service.register() }
            guard service.status == .enabled else { exit(1) }
            let old = SMAppService.agent(plistName: oldAgentName)
            if old.status != .notRegistered { try? old.unregister() }
        case "--login-item-disable":
            if service.status != .notRegistered { try service.unregister() }
            let old = SMAppService.agent(plistName: oldAgentName)
            if old.status != .notRegistered { try? old.unregister() }
        default: exit(2)
        }
        exit(0)
    } catch {
        FileHandle.standardError.write(Data(error.localizedDescription.utf8))
        exit(1)
    }
}

@MainActor
final class EntryDelegate: NSObject, NSApplicationDelegate {
    func applicationDidFinishLaunching(_ notification: Notification) {
        let login = NSAppleEventManager.shared().currentAppleEvent?
            .paramDescriptor(forKeyword: keyAEPropData)?.enumCodeValue == keyAELaunchedAsLogInItem
        let background = login || CommandLine.arguments.contains("--background")
        launch(background: background, attempt: 0)
    }

    private var currentAttempt = 0

    private func finishAttempt(_ attempt: Int, background: Bool, succeeded: Bool) {
        guard currentAttempt == attempt else { return }
        currentAttempt += 1
        guard background, !succeeded, attempt < 3 else {
            NSApp.terminate(nil)
            return
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + Double(1 << attempt)) {
            self.launch(background: true, attempt: attempt + 1)
        }
    }

    private func launch(background: Bool, attempt: Int) {
        let name = background ? "HistoryManager.app" : "UI/HistoryManager.app"
        let target = Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/\(name)")
        guard FileManager.default.fileExists(atPath: target.path) else {
            NSLog("HistoryManager component is missing: %@", name)
            finishAttempt(attempt, background: background, succeeded: false)
            return
        }
        let config = NSWorkspace.OpenConfiguration()
        config.activates = !background
        config.createsNewApplicationInstance = false
        config.arguments = background ? ["--sync-agent", "--wait-for-owner"] : []
        DispatchQueue.main.asyncAfter(deadline: .now() + 8) {
            self.finishAttempt(attempt, background: background, succeeded: false)
        }
        NSWorkspace.shared.openApplication(at: target, configuration: config) { app, error in
            if let error { NSLog("Unable to launch HistoryManager component: %@", error.localizedDescription) }
            DispatchQueue.main.asyncAfter(deadline: .now() + (background ? 2 : 0)) {
                self.finishAttempt(attempt, background: background, succeeded: app?.isTerminated == false)
            }
        }
    }
}

MainActor.assumeIsolated {
    let delegate = EntryDelegate()
    let app = NSApplication.shared
    app.delegate = delegate
    app.run()
}
