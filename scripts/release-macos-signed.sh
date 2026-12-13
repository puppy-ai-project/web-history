#!/usr/bin/env bash
set -euo pipefail

: "${MACOS_CERTIFICATE:?MACOS_CERTIFICATE is required}"
: "${MACOS_CERTIFICATE_PASSWORD:?MACOS_CERTIFICATE_PASSWORD is required}"
VERSION="${1:?Version is required}"
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
WORK_DIR="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/hm-signing.XXXXXX")"
KEYCHAIN="${WORK_DIR}/release.keychain-db"
CERTIFICATE="${WORK_DIR}/certificate.p12"
KEYCHAIN_PASSWORD="$(openssl rand -hex 24)"
ORIGINAL_KEYCHAINS="${WORK_DIR}/original-keychains.txt"
security list-keychains -d user | sed -E 's/^[[:space:]]*"(.*)"$/\1/' > "${ORIGINAL_KEYCHAINS}"
ORIGINAL_KEYCHAIN_ARR=()
while IFS= read -r item; do
  [[ -z "${item}" ]] || ORIGINAL_KEYCHAIN_ARR+=("${item}")
done < "${ORIGINAL_KEYCHAINS}"

cleanup() {
  local status=$?
  trap - EXIT INT TERM
  unset MACOS_CERTIFICATE MACOS_CERTIFICATE_PASSWORD KEYCHAIN_PASSWORD
  if [[ ${#ORIGINAL_KEYCHAIN_ARR[@]} -gt 0 ]]; then
    security list-keychains -d user -s "${ORIGINAL_KEYCHAIN_ARR[@]}" >/dev/null 2>&1 || true
  fi
  security delete-keychain "${KEYCHAIN}" >/dev/null 2>&1 || true
  rm -rf "${WORK_DIR}"
  exit "${status}"
}
trap cleanup EXIT INT TERM

echo "==> Decoding signing certificate"
printf '%s' "${MACOS_CERTIFICATE}" | tr -d '[:space:]' | base64 -D > "${CERTIFICATE}"

echo "==> Importing certificate into ephemeral keychain"
security create-keychain -p "${KEYCHAIN_PASSWORD}" "${KEYCHAIN}"
security set-keychain-settings -lut 21600 "${KEYCHAIN}"
security unlock-keychain -p "${KEYCHAIN_PASSWORD}" "${KEYCHAIN}"
security import "${CERTIFICATE}" -k "${KEYCHAIN}" -P "${MACOS_CERTIFICATE_PASSWORD}" -T /usr/bin/codesign >/dev/null
unset MACOS_CERTIFICATE MACOS_CERTIFICATE_PASSWORD
rm -f "${CERTIFICATE}"
security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "${KEYCHAIN_PASSWORD}" "${KEYCHAIN}" >/dev/null
security list-keychains -d user -s "${KEYCHAIN}" "${ORIGINAL_KEYCHAIN_ARR[@]}"

IDENTITIES="$(security find-identity -v -p codesigning "${KEYCHAIN}")"
IDENTITY="$(printf '%s\n' "${IDENTITIES}" | awk '/"ipuppy Code Signing"/ && !/CSSMERR/ {print $2}')"
if [[ ! "${IDENTITY}" =~ ^[A-Fa-f0-9]{40}$ ]]; then
  # Self-signed release certificates are not pre-trusted on clean hosted runners;
  # resolve the SHA-1 identity directly without invoking interactive add-trusted-cert.
  ALL_IDENTITIES="$(security find-identity -p codesigning "${KEYCHAIN}")"
  IDENTITY="$(printf '%s\n' "${ALL_IDENTITIES}" | awk '/"ipuppy Code Signing"/ {print $2}')"
fi
if [[ ! "${IDENTITY}" =~ ^[A-Fa-f0-9]{40}$ ]]; then
  echo 'Expected exactly one ipuppy Code Signing identity in the imported certificate.' >&2
  exit 1
fi
echo "==> Resolved ipuppy Code Signing identity"

export HISTORY_MANAGER_KEYCHAIN="${KEYCHAIN}"
export HISTORY_MANAGER_SIGNING_IDENTITY="${IDENTITY}"
export HISTORY_MANAGER_REQUIRE_SIGNING=1

for arch in arm64 x64; do
  "${SCRIPT_DIR}/package-macos.sh" "${arch}" "${VERSION}"
done
