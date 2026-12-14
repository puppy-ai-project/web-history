"""Exercise the embedded macOS updater against disposable bundles and stub OS commands."""
import os
from pathlib import Path
import subprocess
import tempfile
import textwrap

source = (Path(__file__).resolve().parents[1] / "src/HistoryManager.App/Services/AppUpdateService.cs").read_text()
script = textwrap.dedent(source.split("private static void LaunchMacReplaceAndRelaunch", 1)[1].split('"""')[1])
for tool in ("open", "ditto", "codesign"):
    script = script.replace("/usr/bin/" + tool, "stub_" + tool)
subprocess.run(["/bin/sh", "-n", "-c", script], check=True)

for failure in ("none", "copy", "signature", "stop", "launch", "probe"):
    with tempfile.TemporaryDirectory(prefix="hm update ") as tmp:
        root = Path(tmp)
        def executable(path, body):
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("#!/bin/sh\n" + body + "\n")
            path.chmod(0o700)

        old = root / "HistoryManager.app"
        stage = root / "stage"
        new = stage / "HistoryManager.app"
        for bundle, version in ((old, "old"), (new, "new")):
            executable(bundle / "Contents/Helpers/HistoryManager.app/Contents/MacOS/HistoryManager.Agent",
                       'echo "$1" >> "$LOG"\ncase "$1" in\n--stop-agent) test "$FAIL" != stop;;\n--wait-for-agent) test "$FAIL" != probe;;\nesac')
            (bundle / "version").write_text(version)
        executable(root / "stub_ditto", 'test "$FAIL" != copy && cp -R "$1" "$2"')
        executable(root / "stub_codesign", 'test "$FAIL" != signature')
        executable(root / "xattr", "exit 0")
        executable(root / "stub_open", '''
if [ "$2" = -g ]; then
    version=$(cat "$TARGET/version")
    echo "start-$version" >> "$LOG"
    if [ "$version" = new ] && [ "$FAIL" = launch ]; then exit 1; fi
fi
exit 0''')
        log = root / "events"
        log.touch()
        env = dict(os.environ, PATH=tmp + ":/usr/bin:/bin", LOG=str(log), TARGET=str(old), FAIL=failure)
        result = subprocess.run(["/bin/sh", "-c", script, "test", "2147483647", new, old, stage], env=env, timeout=15)
        events = log.read_text().splitlines()
        assert (result.returncode == 0) == (failure == "none"), failure
        assert (old / "version").read_text() == ("new" if failure == "none" else "old"), failure
        if failure in ("copy", "signature"):
            assert not events, events
        elif failure == "none":
            assert events == ["--stop-agent", "start-new", "--wait-for-agent"], events
        else:
            assert events[-1] == "start-old", events
        print(failure, "OK")
