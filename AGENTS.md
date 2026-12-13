# Repository instructions

- Use the repository's configured .NET 11 SDK and preserve existing user changes.
- CI and pull requests must not access release signing credentials. Only the macOS release job may consume `MACOS_CERTIFICATE` and `MACOS_CERTIFICATE_PASSWORD`.
- Official macOS release packages must use the `ipuppy Code Signing` identity, verify the outer and helper signatures, and fail on missing, invalid, or ad-hoc signing. Never print or commit secrets. Import signing credentials into an ephemeral keychain and clean it on all exits.
- Release artifacts must support Windows x64, macOS arm64 and macOS x64, including the ZIP names expected by the updater and SHA256SUMS.txt.
- Do not push, create remote tags, trigger Actions, or publish a release without explicit user authorization. Never claim an unrun workflow has passed.
- Follow `.agents/skills/release-package/SKILL.md` when actually packaging or releasing; local package requests do not authorize remote release.
