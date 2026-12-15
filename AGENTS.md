# Repository instructions

- Use the repository's configured .NET 11 SDK and preserve existing user changes.
- CI and pull requests must not access release signing credentials. Only the macOS release job may consume `MACOS_CERTIFICATE` and `MACOS_CERTIFICATE_PASSWORD`.
- Official macOS release packages must use the `ipuppy Code Signing` identity, verify the outer and helper signatures, and fail on missing, invalid, or ad-hoc signing. Never print or commit secrets. Import signing credentials into an ephemeral keychain and clean it on all exits.
- Releases currently build only macOS arm64 and x64 ZIPs and SHA256SUMS.txt. Do not build or publish Windows packages until the user enables them after Windows validation; retain the Windows packaging scripts.
- Do not push, create remote tags, trigger Actions, or publish a release without explicit user authorization. Never claim an unrun workflow has passed.
- Follow `.agents/skills/release-package/SKILL.md` when actually packaging or releasing; local package requests do not authorize remote release.

## Native full screen for all main windows

- Keep custom chrome and a single set of traffic lights. Use per-window Avalonia WindowState.FullScreen on macOS for green and Control+Command+F. Reserve zoom for Option-click. Preserve Windows maximize/restore.
- Check CanResize, CanMaximize when available, decorations, extended client area and Topmost against the installed backend. Use only public AppKit APIs on the UI thread through the window's NSWindow handle. Preserve Avalonia's delegate, lifecycle and rendering. Scope observers and transition locks to each window and release on close.
- Synchronize controls with native enter/exit, guard repeated input, respect safe areas, hide resize grips and borders in full screen, and restore geometry, zoom and custom chrome on exit.
- Let macOS manage Spaces, gestures, animations, displays, Dock and menu bar. Never simulate full screen via maximize, display bounds, overlays, Topmost, gesture interception or WebView.
- Verify a distinct Full Screen Space on real macOS. Follow the native window checks in .agents/skills/release-package/SKILL.md and report untested scenarios.
