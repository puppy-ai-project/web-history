"""Exercise PKG postinstall without modifying applications or launching real processes."""
from pathlib import Path
import subprocess
import tempfile

script = (Path(__file__).resolve().parents[1] / "scripts/macos-pkg/postinstall").read_text()
subprocess.run(["/bin/bash", "-n"], input=script, text=True, check=True)
with tempfile.TemporaryDirectory() as tmp:
    stub = Path(tmp) / "launchctl"
    stub.write_text('#!/bin/bash\necho "$@"\n')
    stub.chmod(0o700)
    script = script.replace("/bin/launchctl", str(stub))
    for uid, volume, update in [(501, "/", True), (501, "/", False), (0, "/", False), (501, "/Volumes/test", True)]:
        folder = "Library/Caches/HistoryManager/Updates" if update else "Downloads"
        pkg = f"/Users/test/{folder}/HistoryManager-1.0.0-mac-arm64.pkg"
        result = subprocess.run(["/bin/bash", "-c", script.replace("/usr/bin/stat -f %u /dev/console", f"echo {uid}"),
                                 "postinstall", pkg, "/Applications", volume], capture_output=True, text=True, check=True)
        lines = result.stdout.splitlines()
        if uid == 0 or volume != "/":
            assert not lines
            continue
        assert all(line.startswith("asuser 501 /usr/bin/sudo -H -u #501 -- ") for line in lines)
        assert lines[0].endswith(" --stop-agent")
        assert lines[1].endswith(" --args --sync-agent --wait-for-owner")
        assert lines[2].endswith(" --wait-for-agent")
        assert len(lines) == (4 if update else 3)
        if update:
            assert lines[3].endswith("open /Applications/HistoryManager.app")
