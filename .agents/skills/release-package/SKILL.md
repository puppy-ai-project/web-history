---
name: release-package
description: Release and packaging workflow for HistoryManager (puppy-ai-project/web-history). Use whenever the user asks to package, release, tag, or publish a new macOS build.
---

# HistoryManager Release & Packaging Skill

Follow this exact procedure whenever packaging or releasing a new version of **HistoryManager**.

## Fixed Metadata
- **Repository**: `https://github.com/puppy-ai-project/web-history.git` (`puppy-ai-project/web-history`)
- **macOS Bundle ID**: `com.withqq.web-history`
- **Packaging Script**: `scripts/package-macos.sh`
- **CI Release Workflow**: `.github/workflows/release.yml` (builds macOS `arm64` + `x64` `.zip` + `SHA256SUMS.txt` and publishes GitHub Release automatically)

## Required Steps

### 1. Commit All Local Changes First (Mandatory Pre-flight)
Before creating any tag, triggering GitHub Actions, or running local packaging:
1. Run `git status` and inspect all modified/untracked files.
2. Verify no sensitive files (tokens, `settings.json`, `dist/`, `Library/`, `.DS_Store`) are staged.
3. Run `dotnet test HistoryManager.sln` to confirm all tests pass.
4. Stage and commit **all** pending workspace changes with a clear commit message (`git add -A && git commit -m "..."`).
5. Confirm `git status` reports a clean working tree.

### 2. Verify Version & Bundle ID
1. Confirm `BUNDLE_ID="com.withqq.web-history"` in `scripts/package-macos.sh`.
2. Confirm `AppUpdateService.DefaultRepositorySlug == "puppy-ai-project/web-history"` in `src/HistoryManager.App/Services/AppUpdateService.cs`.
3. Choose the next semantic version tag `vX.Y.Z` (e.g., `v0.2.2`) and update `<Version>` in `Directory.Build.props` (and `DefaultCurrentVersion` in `AppUpdateService.cs`) to `X.Y.Z` before committing.

### 3. Push & Trigger GitHub Actions Auto-Release
```bash
git push origin HEAD
git tag vX.Y.Z
git push origin vX.Y.Z
```
GitHub Actions (`.github/workflows/release.yml`) will automatically:
1. Restore and run `dotnet test HistoryManager.sln -c Release` on `macos-15`.
2. Package self-contained `HistoryManager-X.Y.Z-mac-arm64.zip` and `HistoryManager-X.Y.Z-mac-x64.zip` with `AppIcon.icns`, `Info.plist` (`com.withqq.web-history`), and ad-hoc code signing.
3. Generate `SHA256SUMS.txt` and publish the formal GitHub Release (`draft: false`).

### 4. Optional Local Dry-Run Verification
Only when local testing of the `.app` bundle is needed:
```bash
./scripts/package-macos.sh arm64 X.Y.Z
```
Artifacts are written to `dist/` (git-ignored).
