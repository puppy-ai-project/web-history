#!/usr/bin/env bash
set -euo pipefail

# Build & sign a local macOS production package using the self-managed signing repo.
# Usage:
#   ./scripts/package-macos-local-signed.sh [arm64|x64] [version]
# Example:
#   ./scripts/package-macos-local-signed.sh arm64 0.2.4

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"

DEFAULT_ARCH="$(uname -m)"
if [[ "${DEFAULT_ARCH}" == "x86_64" ]]; then
  DEFAULT_ARCH="x64"
fi
ARCH="${1:-${DEFAULT_ARCH}}"

if [[ -n "${2:-}" ]]; then
  VERSION="${2#v}"
else
  VERSION="$(sed -nE 's|.*<Version[^>]*>([0-9]+\.[0-9]+\.[0-9]+)</Version>.*|\1|p' "${ROOT_DIR}/Directory.Build.props" | head -n 1)"
  VERSION="${VERSION:-0.1.0}"
fi

SIGN_REPO_URL="https://github.com/withqq-com/mac-code-sign.git"
SIGN_DIR="${ROOT_DIR}/mac-code-sign"
CERT_FILE="${SIGN_DIR}/证书.p12"
PWD_FILE="${SIGN_DIR}/pwd"

if [[ ! -d "${SIGN_DIR}" ]]; then
  echo "==> Cloning signing repository into ${SIGN_DIR}"
  git clone "${SIGN_REPO_URL}" "${SIGN_DIR}"
fi

if [[ ! -f "${CERT_FILE}" ]]; then
  echo "Certificate file not found: ${CERT_FILE}" >&2
  exit 1
fi
if [[ ! -f "${PWD_FILE}" ]]; then
  echo "Certificate password file not found: ${PWD_FILE}" >&2
  exit 1
fi

CERT_PASSWORD="$(tr -d '\r\n' < "${PWD_FILE}")"
if [[ -z "${CERT_PASSWORD}" ]]; then
  echo "Certificate password file is empty: ${PWD_FILE}" >&2
  exit 1
fi

WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/hm-local-signing.XXXXXX")"
KEYCHAIN="${WORK_DIR}/local-release.keychain-db"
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
  unset CERT_PASSWORD KEYCHAIN_PASSWORD
  if [[ ${#ORIGINAL_KEYCHAIN_ARR[@]} -gt 0 ]]; then
    security list-keychains -d user -s "${ORIGINAL_KEYCHAIN_ARR[@]}" >/dev/null 2>&1 || true
  fi
  security delete-keychain "${KEYCHAIN}" >/dev/null 2>&1 || true
  rm -rf "${WORK_DIR}"
  exit "${status}"
}
trap cleanup EXIT INT TERM

security create-keychain -p "${KEYCHAIN_PASSWORD}" "${KEYCHAIN}"
security set-keychain-settings -lut 21600 "${KEYCHAIN}"
security unlock-keychain -p "${KEYCHAIN_PASSWORD}" "${KEYCHAIN}"
security import "${CERT_FILE}" -k "${KEYCHAIN}" -P "${CERT_PASSWORD}" -T /usr/bin/codesign >/dev/null
unset CERT_PASSWORD
security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "${KEYCHAIN_PASSWORD}" "${KEYCHAIN}" >/dev/null
security list-keychains -d user -s "${KEYCHAIN}" "${ORIGINAL_KEYCHAIN_ARR[@]}"

IDENTITIES="$(security find-identity -v -p codesigning "${KEYCHAIN}")"
IDENTITY="$(printf '%s\n' "${IDENTITIES}" | awk '/"ipuppy Code Signing"/ && !/CSSMERR/ {print $2}')"
if [[ ! "${IDENTITY}" =~ ^[A-Fa-f0-9]{40}$ ]]; then
  # Self-signed local certificate may not be marked trusted in the user's trust settings yet.
  ALL_IDENTITIES="$(security find-identity -p codesigning "${KEYCHAIN}")"
  IDENTITY="$(printf '%s\n' "${ALL_IDENTITIES}" | awk '/"ipuppy Code Signing"/ {print $2}')"
fi
if [[ ! "${IDENTITY}" =~ ^[A-Fa-f0-9]{40}$ ]]; then
  echo "Expected exactly one ipuppy Code Signing identity in ${CERT_FILE}." >&2
  exit 1
fi

export HISTORY_MANAGER_KEYCHAIN="${KEYCHAIN}"
export HISTORY_MANAGER_SIGNING_IDENTITY="${IDENTITY}"
export HISTORY_MANAGER_REQUIRE_SIGNING=1

"${SCRIPT_DIR}/package-macos.sh" "${ARCH}" "${VERSION}"
