"""Exercise the production Swift supervisor with a disposable worker, no user data."""
import os
from pathlib import Path
import plistlib
import subprocess
import tempfile
import time

source = Path(__file__).resolve().parents[1] / "scripts/macos-collector-supervisor.swift"
with tempfile.TemporaryDirectory(prefix="hm supervisor ") as tmp:
    contents = Path(tmp) / "Test.app/Contents"
    binary = contents / "MacOS/HistoryManager.Supervisor"
    worker = binary.with_name("HistoryManager.Agent")
    events = Path(tmp) / "starts"
    binary.parent.mkdir(parents=True)
    (contents / "Info.plist").write_bytes(plistlib.dumps(dict(
        CFBundleExecutable=binary.name, CFBundleIdentifier="local.historymanager.supervisor.test",
        CFBundlePackageType="APPL", LSUIElement=True)))
    subprocess.run(["swiftc", "-O", source, "-o", binary], check=True)
    worker.write_text("""#!/bin/sh
echo "$*" >> "$EVENTS"
case "$(wc -l < "$EVENTS" | tr -d ' ')" in
  1) kill -KILL $$ ;;
  2) exit 1 ;;
  3) exit 0 ;;
esac
""")
    worker.chmod(0o700)
    args = [binary, "--sync-agent", "--handoff-ready", "test-only"]
    env = dict(os.environ, EVENTS=str(events))
    start = time.monotonic()
    subprocess.run(args, env=env, check=True, timeout=15)
    assert time.monotonic() - start >= 2.7
    assert events.read_text().splitlines() == ["--sync-agent --handoff-ready test-only", "--sync-agent", "--sync-agent"]
    print("Crash recovery, retry delay and clean stop OK")
    for action in ("exit 0", "kill -TERM $$"):
        events.unlink()
        worker.write_text('#!/bin/sh\necho start >> "$EVENTS"\n' + action + '\n')
        subprocess.run(args, env=env, check=True, timeout=5)
        assert events.read_text() == "start\n"
    print("No restart on intentional exits OK")
    events.unlink()
    worker.write_text('#!/bin/sh\necho start >> "$EVENTS"\nexit 1\n')
    with subprocess.Popen(args, env=env) as supervisor:
        try:
            for _ in range(100):
                if events.exists():
                    break
                time.sleep(0.05)
            assert events.exists()
            old = binary.with_suffix(".old")
            binary.rename(old)
            binary.write_bytes(old.read_bytes())
            binary.chmod(0o700)
            assert supervisor.wait(timeout=5) == 0
            assert events.read_text() == "start\n"
        finally:
            if supervisor.poll() is None:
                supervisor.kill()
    print("Retired supervisor does not restart after replacement OK")
