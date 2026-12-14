"""Finder-style replacement of a disposable macOS fixture. No installed app or history access."""
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
import tempfile
import time
import uuid

source = Path(__file__).resolve().parents[1] / "scripts/macos-collector-supervisor.swift"

def wait_for(predicate, seconds=15):
    until = time.monotonic() + seconds
    while time.monotonic() < until:
        if predicate():
            return
        time.sleep(.1)
    raise AssertionError("Timed out waiting for handoff")

with tempfile.TemporaryDirectory(prefix="hm-handoff-") as tmp:
    root = Path(tmp)
    outer = root / "Fixture.app"
    helper = outer / "Contents/Helpers/FixtureWorker.app"
    folder = helper / "Contents/MacOS"
    supervisor = folder / "HistoryManager.Supervisor"
    events = root / "started"
    done = root / "done"
    identifier = "local.hmtest.x" + uuid.uuid4().hex
    for app, name, suffix in [(outer, "Fixture", ""), (helper, supervisor.name, ".worker")]:
        (app / "Contents/MacOS").mkdir(parents=True)
        (app / "Contents/Info.plist").write_bytes(plistlib.dumps(dict(
            CFBundleExecutable=name, CFBundleIdentifier=identifier + suffix,
            CFBundleVersion="1", CFBundlePackageType="APPL", LSUIElement=True)))
    stub = root / "stub.c"
    stub.write_text(f'''
#include <stdio.h>
#include <unistd.h>
#include <string.h>
int main(int argc, char **argv) {{
    FILE *log = fopen("{events}", "a");
    fprintf(log, "%d %d %s\\n", getppid(), getpid(), argc > 1 ? argv[1] : "UI");
    fclose(log);
    for(int i=1; i+1<argc; ++i) if (!strcmp(argv[i], "--handoff-ready")) {{
        FILE *f = fopen(argv[i+1], "w"); if (!f) return 1;
        fputs("ready", f); fclose(f);
    }}
    while (access("{done}", F_OK)) usleep(100000);
    return 0;
}}
''')
    subprocess.run(["clang", stub, "-o", folder / "HistoryManager.Agent"], check=True)
    shutil.copy2(folder / "HistoryManager.Agent", outer / "Contents/MacOS/Fixture")
    subprocess.run(["swiftc", "-O", source, "-o", supervisor], check=True)
    for dll in ("HistoryManager.AgentHost.dll", "HistoryManager.Agent.dll"):
        (folder / dll).write_text("fixture")
    # Only the synthetic fixture uses a local test signature. No release assets.
    subprocess.run(["codesign", "--force", "--deep", "-s", "-", outer], check=True)
    subprocess.run(["codesign", "--verify", "--deep", "--strict", outer], check=True)
    replacement = root / "Next.app"
    subprocess.run(["ditto", outer, replacement], check=True)
    info = replacement / "Contents/Info.plist"
    metadata = plistlib.loads(info.read_bytes())
    metadata["CFBundleVersion"] = "2"
    info.write_bytes(plistlib.dumps(metadata))
    # Keep the helper byte-identical: the previous managed DLL watcher missed this case.
    subprocess.run(["codesign", "--force", "-s", "-", replacement], check=True)
    old = subprocess.Popen([supervisor, "--sync-agent"])
    try:
        wait_for(lambda: events.exists() and events.stat().st_size)
        backup = root / "retired"
        outer.rename(backup)
        folder.mkdir(parents=True)
        time.sleep(7)
        assert old.poll() is None and len(events.read_text().splitlines()) == 1
        print("Incomplete replacement kept original worker running")
        shutil.rmtree(outer)
        subprocess.run(["ditto", replacement, outer], check=True)
        assert plistlib.loads((outer / "Contents/Info.plist").read_bytes())["CFBundleVersion"] == "2"
        wait_for(lambda: old.poll() is not None and len(events.read_text().splitlines()) >= 2, 25)
        first, second = [line.split() for line in events.read_text().splitlines()]
        assert first[0] != second[0] and first[1] != second[1]
        assert first[2] == second[2] == "--sync-agent"
        assert old.returncode == 0
        try:
            os.kill(int(first[1]), 0)
        except ProcessLookupError:
            pass
        else:
            raise AssertionError("old worker did not exit")
        os.kill(int(second[0]), 0)
        os.kill(int(second[1]), 0)
        print("New supervisor and worker started without UI")
    finally:
        done.touch()
        try:
            old.wait(timeout=5)
        except subprocess.TimeoutExpired:
            old.kill()
            old.wait()
        time.sleep(1)
