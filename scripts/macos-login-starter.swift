import Darwin
import Foundation

// launchd can pass a bundle-relative argv[0], so resolve the running executable
// through the kernel instead of interpreting argv[0] relative to the cwd.
var executablePath = [CChar](repeating: 0, count: Int(MAXPATHLEN) * 4)
guard proc_pidpath(getpid(), &executablePath, UInt32(executablePath.count)) > 0 else {
    NSLog("Unable to resolve HistoryManager login starter executable path")
    exit(1)
}
let executable = URL(fileURLWithPath: String(cString: executablePath)).resolvingSymlinksInPath()
let app = executable.deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
let helper = app.appendingPathComponent("Contents/Helpers/HistoryManager.app", isDirectory: true)
if CommandLine.arguments.contains("--print-helper-path") {
    print(helper.path)
    exit(0)
}
guard FileManager.default.fileExists(atPath: helper.path) else {
    NSLog("Unable to locate HistoryManager background collector")
    exit(1)
}
let launcher = Process()
launcher.executableURL = URL(fileURLWithPath: "/usr/bin/open")
launcher.arguments = ["-g", "-j", helper.path, "--args", "--sync-agent"]
do {
    try launcher.run()
    launcher.waitUntilExit()
    exit(launcher.terminationStatus)
} catch {
    NSLog("Unable to start HistoryManager background collector: %@", error.localizedDescription)
    exit(1)
}
