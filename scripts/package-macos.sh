#!/usr/bin/env bash
set -euo pipefail

# Build & package HistoryManager for macOS (.app bundle + .pkg installer)
# Usage:
#   ./scripts/package-macos.sh [arm64|x64] [version]
# Example:
#   ./scripts/package-macos.sh arm64 0.1.0

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"

ARCH="${1:-arm64}"
VERSION="${2:-0.1.0}"
VERSION="${VERSION#v}"
case "${ARCH}" in arm64|x64) ;; *) echo "Unsupported macOS architecture: ${ARCH}" >&2; exit 2;; esac
if [[ ! "${VERSION}" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then echo "Invalid version" >&2; exit 2; fi
RID="osx-${ARCH}"

APP_NAME="HistoryManager"
BUNDLE_ID="${HISTORY_MANAGER_BUNDLE_ID:-com.withqq.web-history}"
SIGNING_IDENTITY="${HISTORY_MANAGER_SIGNING_IDENTITY:--}"
if [[ "${HISTORY_MANAGER_REQUIRE_SIGNING:-0}" == 1 && ( -z "${SIGNING_IDENTITY}" || "${SIGNING_IDENTITY}" == "-" ) ]]; then
  echo "Release signing identity is required; ad-hoc signing is forbidden." >&2
  exit 1
fi
OUTPUT_DIR="${HISTORY_MANAGER_OUTPUT_DIR:-${ROOT_DIR}/dist}"
PUBLISH_DIR="${OUTPUT_DIR}/publish-${RID}"
AGENT_PUBLISH_DIR="${OUTPUT_DIR}/publish-agent-${RID}"
APP_BUNDLE="${OUTPUT_DIR}/${APP_NAME}.app"
PKG_OUT="${OUTPUT_DIR}/${APP_NAME}-${VERSION}-mac-${ARCH}.pkg"
ICON_SRC="${ROOT_DIR}/src/HistoryManager.App/Assets/app-icon.png"

echo "==> Packaging ${APP_NAME} v${VERSION} (${RID})"

rm -rf "${PUBLISH_DIR}" "${AGENT_PUBLISH_DIR}" "${APP_BUNDLE}" "${PKG_OUT}"
mkdir -p "${OUTPUT_DIR}"

echo "==> Running dotnet publish (${RID}, self-contained)"
dotnet publish "${ROOT_DIR}/src/HistoryManager.App/HistoryManager.App.csproj" \
  -c Release \
  -r "${RID}" \
  --self-contained true \
  -p:Version="${VERSION}" \
  -p:InformationalVersion="${VERSION}" \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:DebugType=None \
  -p:DebugSymbols=false \
  -o "${PUBLISH_DIR}" \
  --disable-build-servers

dotnet publish "${ROOT_DIR}/src/HistoryManager.Agent/HistoryManager.Agent.csproj" \
  -c Release -r "${RID}" --self-contained true \
  -p:Version="${VERSION}" -p:InformationalVersion="${VERSION}" \
  -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false \
  -o "${AGENT_PUBLISH_DIR}" --disable-build-servers

echo "==> Assembling ${APP_BUNDLE}"
mkdir -p "${APP_BUNDLE}/Contents/MacOS"
mkdir -p "${APP_BUNDLE}/Contents/Resources"
mkdir -p "${APP_BUNDLE}/Contents/Library/LaunchAgents"

UI_BUNDLE="${APP_BUNDLE}/Contents/Helpers/UI/${APP_NAME}.app"
mkdir -p "${UI_BUNDLE}/Contents/MacOS" "${UI_BUNDLE}/Contents/Resources"
cp -R "${PUBLISH_DIR}/"* "${UI_BUNDLE}/Contents/MacOS/"
chmod +x "${UI_BUNDLE}/Contents/MacOS/HistoryManager.App"
cat > "${UI_BUNDLE}/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleIdentifier</key><string>${BUNDLE_ID}.ui</string>
  <key>CFBundleName</key><string>${APP_NAME}</string>
  <key>CFBundleDisplayName</key><string>${APP_NAME}</string>
  <key>CFBundleExecutable</key><string>HistoryManager.App</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>${VERSION}</string>
  <key>CFBundleShortVersionString</key><string>${VERSION}</string>
</dict></plist>
EOF

# The login service is a short-lived launcher. The collector itself is started
# through Launch Services and is not owned by the login registration.
SWIFT_ARCH="${ARCH}"
if [ "${SWIFT_ARCH}" = "x64" ]; then SWIFT_ARCH="x86_64"; fi
swiftc -O -target "${SWIFT_ARCH}-apple-macosx13.0" "${SCRIPT_DIR}/macos-login-starter.swift" -o "${APP_BUNDLE}/Contents/MacOS/HistoryManager.LoginStarter"
swiftc -O -target "${SWIFT_ARCH}-apple-macosx13.0" "${SCRIPT_DIR}/macos-entry.swift" -o "${APP_BUNDLE}/Contents/MacOS/HistoryManager.Entry"

AGENT_BUNDLE="${APP_BUNDLE}/Contents/Helpers/${APP_NAME}.app"
mkdir -p "${AGENT_BUNDLE}/Contents/MacOS" "${AGENT_BUNDLE}/Contents/Resources"
cp -R "${AGENT_PUBLISH_DIR}/"* "${AGENT_BUNDLE}/Contents/MacOS/"
chmod +x "${AGENT_BUNDLE}/Contents/MacOS/HistoryManager.Agent"
swiftc -O -target "${SWIFT_ARCH}-apple-macosx13.0" "${SCRIPT_DIR}/macos-collector-supervisor.swift" -o "${AGENT_BUNDLE}/Contents/MacOS/HistoryManager.Supervisor"
cat > "${AGENT_BUNDLE}/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleIdentifier</key><string>${BUNDLE_ID}.collector</string>
  <key>CFBundleName</key><string>${APP_NAME}</string>
  <key>CFBundleDisplayName</key><string>${APP_NAME}</string>
  <key>CFBundleExecutable</key><string>HistoryManager.Supervisor</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>${VERSION}</string>
  <key>CFBundleShortVersionString</key><string>${VERSION}</string>
  <key>LSUIElement</key><true/>
</dict></plist>
EOF

# Embedded LaunchAgent plist for macOS SMAppService.agentServiceWithPlistName:
cat > "${APP_BUNDLE}/Contents/Library/LaunchAgents/${BUNDLE_ID}.agent.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>${BUNDLE_ID}.agent</string>
  <key>BundleProgram</key>
  <string>Contents/MacOS/HistoryManager.LoginStarter</string>
  <key>ProgramArguments</key>
  <array>
    <string>Contents/MacOS/HistoryManager.LoginStarter</string>
  </array>
  <key>RunAtLoad</key>
  <true/>
  <key>KeepAlive</key>
  <false/>
  <key>ProcessType</key>
  <string>Background</string>
</dict>
</plist>
EOF

# Generate AppIcon.icns from Assets/app-icon.png
if [ -f "${ICON_SRC}" ]; then
  echo "==> Generating AppIcon.icns"
  ICONSET_DIR="${OUTPUT_DIR}/AppIcon.iconset"
  rm -rf "${ICONSET_DIR}"
  mkdir -p "${ICONSET_DIR}"

  sips -z 16 16     "${ICON_SRC}" --out "${ICONSET_DIR}/icon_16x16.png" >/dev/null
  sips -z 32 32     "${ICON_SRC}" --out "${ICONSET_DIR}/icon_16x16@2x.png" >/dev/null
  sips -z 32 32     "${ICON_SRC}" --out "${ICONSET_DIR}/icon_32x32.png" >/dev/null
  sips -z 64 64     "${ICON_SRC}" --out "${ICONSET_DIR}/icon_32x32@2x.png" >/dev/null
  sips -z 128 128   "${ICON_SRC}" --out "${ICONSET_DIR}/icon_128x128.png" >/dev/null
  sips -z 256 256   "${ICON_SRC}" --out "${ICONSET_DIR}/icon_128x128@2x.png" >/dev/null
  sips -z 256 256   "${ICON_SRC}" --out "${ICONSET_DIR}/icon_256x256.png" >/dev/null
  sips -z 512 512   "${ICON_SRC}" --out "${ICONSET_DIR}/icon_256x256@2x.png" >/dev/null
  sips -z 512 512   "${ICON_SRC}" --out "${ICONSET_DIR}/icon_512x512.png" >/dev/null
  cp "${ICON_SRC}"  "${ICONSET_DIR}/icon_512x512@2x.png"

  iconutil -c icns "${ICONSET_DIR}" -o "${APP_BUNDLE}/Contents/Resources/AppIcon.icns"
  cp "${APP_BUNDLE}/Contents/Resources/AppIcon.icns" "${AGENT_BUNDLE}/Contents/Resources/AppIcon.icns"
  cp "${APP_BUNDLE}/Contents/Resources/AppIcon.icns" "${UI_BUNDLE}/Contents/Resources/AppIcon.icns"
  rm -rf "${ICONSET_DIR}"
fi

cat > "${APP_BUNDLE}/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key>
  <string>${APP_NAME}</string>
  <key>CFBundleDisplayName</key>
  <string>${APP_NAME}</string>
  <key>CFBundleIdentifier</key>
  <string>${BUNDLE_ID}</string>
  <key>CFBundleVersion</key>
  <string>${VERSION}</string>
  <key>CFBundleShortVersionString</key>
  <string>${VERSION}</string>
  <key>CFBundleExecutable</key>
  <string>HistoryManager.Entry</string>
  <key>LSUIElement</key>
  <true/>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleIconFile</key>
  <string>AppIcon</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>NSSupportsAutomaticGraphicsSwitching</key>
  <true/>
</dict>
</plist>
EOF

echo "==> Code signing ${APP_BUNDLE}"
CODESIGN_ARGS=(--force --deep --sign "${SIGNING_IDENTITY}")
if [[ -n "${HISTORY_MANAGER_KEYCHAIN:-}" ]]; then
  CODESIGN_ARGS+=(--keychain "${HISTORY_MANAGER_KEYCHAIN}")
fi
# The UI is one directory below Helpers. Sign it explicitly before sealing the outer bundle.
codesign "${CODESIGN_ARGS[@]}" "${UI_BUNDLE}"
codesign "${CODESIGN_ARGS[@]}" "${APP_BUNDLE}"
codesign --verify --deep --strict "${UI_BUNDLE}"
codesign --verify --deep --strict --verbose=2 "${APP_BUNDLE}"
if [[ "${HISTORY_MANAGER_REQUIRE_SIGNING:-0}" == 1 ]]; then
  for signed_app in "${APP_BUNDLE}" "${AGENT_BUNDLE}" "${UI_BUNDLE}" "${AGENT_BUNDLE}/Contents/MacOS/HistoryManager.Agent"; do
    signing_details="$(codesign -dv --verbose=4 "${signed_app}" 2>&1)"
    if ! grep -Fq "Authority=ipuppy Code Signing" <<< "${signing_details}" || grep -Fq 'Signature=adhoc' <<< "${signing_details}"; then
      echo "Signing identity verification failed for ${signed_app}" >&2
      exit 1
    fi
  done
fi

echo "==> Creating macOS installer ${PKG_OUT}"
STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT
mkdir -p "$STAGE/root"
ditto "$APP_BUNDLE" "$STAGE/root/$APP_NAME.app"
# Never relocate to another copy in Downloads, or merge obsolete nested helpers.
cat > "$STAGE/components.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><array><dict>
  <key>RootRelativeBundlePath</key><string>${APP_NAME}.app</string>
  <key>BundleIsRelocatable</key><false/>
  <key>BundleIsVersionChecked</key><true/>
  <key>BundleHasStrictIdentifier</key><true/>
  <key>BundleOverwriteAction</key><string>upgrade</string>
</dict></array></plist>
EOF
pkgbuild --root "$STAGE/root" --install-location /Applications \
  --identifier "$BUNDLE_ID.pkg" --version "$VERSION" \
  --component-plist "$STAGE/components.plist" --scripts "$SCRIPT_DIR/macos-pkg" \
  "$PKG_OUT"

rm -rf "${PUBLISH_DIR}" "${AGENT_PUBLISH_DIR}"

echo "==> Done!"
echo "    App Bundle: ${APP_BUNDLE}"
echo "    Pkg Output: ${PKG_OUT}"
ls -lh "${PKG_OUT}"
