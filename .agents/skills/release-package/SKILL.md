---
name: release-package
description: Build and release HistoryManager packages locally or through GitHub Actions.
---

# HistoryManager packaging and release

- Respect the user's requested scope. A local package request does not authorize a push, tag, workflow dispatch, or GitHub Release. Only perform those actions when explicitly requested.
- Review the working tree and preserve user changes. Do not commit, amend, or stage unrelated changes without authorization; do not include credentials, settings, build output or local data in commits.
- Use .NET 11 and run appropriate tests. Releases currently include `HistoryManager-VERSION-mac-arm64.pkg`, `HistoryManager-VERSION-mac-x64.pkg`, and `SHA256SUMS.txt`. Do not build or publish Windows packages until the user enables them after Windows validation.
- `scripts/package-macos.sh` builds macOS arm64/x64. `scripts/package-windows.ps1` builds Windows x64. Plain local development builds via `scripts/package-macos.sh` use ad-hoc signing (`-`), and must be labeled as such.
- **Local signed macOS production builds**: Use `scripts/package-macos-local-signed.sh [arm64|x64] [version]` (defaults to host arch and `<Version>` from `Directory.Build.props`).
  - Signing credentials live in `https://github.com/withqq-com/mac-code-sign.git`. If `<repo-root>/mac-code-sign` does not exist, the script automatically clones it into the repository root (`mac-code-sign/` is gitignored and must NEVER be committed).
  - It reads `mac-code-sign/证书.p12` (certificate) and `mac-code-sign/pwd` (password), imports them into an ephemeral keychain, selects `ipuppy Code Signing`, runs `scripts/package-macos.sh` with `HISTORY_MANAGER_KEYCHAIN` (`codesign --keychain`, without modifying the user's keychain search list) and `HISTORY_MANAGER_REQUIRE_SIGNING=1` (verifying outer `HistoryManager.app` and helper `Contents/Helpers/HistoryManager.app` signatures and failing on missing, invalid, or ad-hoc signing), and deletes the ephemeral keychain on all exits. Never print secrets.
- The GitHub Release workflow alone accesses `MACOS_CERTIFICATE` and `MACOS_CERTIFICATE_PASSWORD`. `scripts/release-macos-signed.sh` imports the P12 into a temporary keychain, selects `ipuppy Code Signing`, requires non-ad-hoc signing and checks outer/helper signatures; failure must stop publication. Its trap deletes credentials and restores keychain search settings. Never log secrets.
- CI and pull requests must not access signing secrets. Release jobs must complete for both macOS targets before publishing artifacts. Tag pushes and explicitly authorized manual dispatch can create a formal GitHub Release; never push, tag or dispatch without explicit permission.
- Report actual checks and platform limits. Do not claim a workflow, signed release, cross-platform execution, or upgrade permission preservation was validated unless it actually ran. Certificate signing alone does not imply Apple notarization or Developer ID trust.

## PKG updates

- Keep macOS releases PKG-only. Preserve the 重启安装 button and verify SHA256SUMS.txt before opening Installer. Run python3 tests/mac_update_smoke.py to check the postinstall logic.
- The embedded app and helper signatures do not sign the installer itself. Report PKG signing and notarization separately. Older ZIP clients need a manual first PKG install.

## Native window acceptance

Apply AGENTS.md to every full-screen capable main window. Preserve custom chrome, use WindowState.FullScreen on macOS, isolate public AppKit interop per NSWindow on the UI thread, and retain Avalonia's delegate. Never substitute maximize or simulated screen coverage.

- On physical Apple Silicon and Intel Macs, use green and Control+Command+F. Verify a separate Space in Mission Control, configured trackpad switching, native animations, menu bar and Dock behavior. Screen coverage alone is insufficient.
- Check independent simultaneous full-screen windows, different monitors, notch safe areas, one set of controls, settings and dialogs, repeated rapid toggles, and exact frame and zoom restoration after Option-click zoom. Check for black borders, flashes and stale controls.
- Check Windows maximize/restore separately without invoking AppKit. Record the actual platforms and outstanding checks. These checks do not authorize packaging or publishing.
