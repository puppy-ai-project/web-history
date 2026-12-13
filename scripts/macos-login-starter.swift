import AppKit
import Foundation

let executable = URL(fileURLWithPath: CommandLine.arguments[0]).standardizedFileURL
let app = executable.deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
let helper = app.appendingPathComponent("Contents/Helpers/HistoryManager.app", isDirectory: true)
let configuration = NSWorkspace.OpenConfiguration()
configuration.activates = false
configuration.arguments = ["--sync-agent"]
var finished = false
var failed = false
NSWorkspace.shared.openApplication(at: helper, configuration: configuration) { _, error in
    if let error {
        NSLog("Unable to start HistoryManager background collector: %@", error.localizedDescription)
        failed = true
    }
    finished = true
}
let deadline = Date().addingTimeInterval(10)
while !finished && Date() < deadline {
    RunLoop.current.run(until: Date().addingTimeInterval(0.1))
}
exit(finished && !failed ? 0 : 1)
