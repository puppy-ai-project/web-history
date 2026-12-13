#!/usr/bin/env bash
set -euo pipefail

: "${MACOS_CERTIFICATE:?MACOS_CERTIFICATE is required}"
: "${MACOS_CERTIFICATE_PASSWORD:?MACOS_CERTIFICATE_PASSWORD is required}"
VERSION="${1:?Version is required}"
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
WORK_DIR="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/hm-signing.XXXXXX")"
KEYCHAIN="${WORK_DIR}/release.keychain-db"
CERTIFICATE="${WORK_DIR}/certificate.p12"
LEAF_CERT="${WORK_DIR}/leaf.pem"
ADDED_TRUST=0
KEYCHAIN_PASSWORD="$(openssl rand -hex 24)"
ORIGINAL_KEYCHAINS="${WORK_DIR}/original-keychains.txt"
security list-keychains -d user | sed -E 's/^[[:space:]]*"(.*)"$/\1/' > "${ORIGINAL_KEYCHAINS}"
cleanup() {
  local status=$?
  trap - EXIT
  if [[ "${ADDED_TRUST}" == 1 ]]; then
    sudo -n security remove-trusted-cert -d "${LEAF_CERT}" >/dev/null 2>&1 || true
  fi
  if [[ -f "${ORIGINAL_KEYCHAINS}" ]]; then
    local keychains=()
    while IFS= read -r item; do [[ -z "${item}" ]] || keychains+=("${item}"); done < "${ORIGINAL_KEYCHAINS}"
    security list-keychains -d user -s "${keychains[@]}" || true
  fi
  security delete-keychain "${KEYCHAIN}" >/dev/null 2>&1 || true
  rm -rf "${WORK_DIR}"
  exit "${status}"
}
trap cleanup EXIT
printf '%s' "${MACOS_CERTIFICATE}" | tr -d '[:space:]' | base64 -D > "${CERTIFICATE}"
if ! openssl pkcs12 -in "${CERTIFICATE}" -clcerts -nokeys -passin env:MACOS_CERTIFICATE_PASSWORD -out "${LEAF_CERT}" 2>/dev/null; then
  openssl pkcs12 -legacy -in "${CERTIFICATE}" -clcerts -nokeys -passin env:MACOS_CERTIFICATE_PASSWORD -out "${LEAF_CERT}"
fi
security create-keychain -p "${KEYCHAIN_PASSWORD}" "${KEYCHAIN}"
security set-keychain-settings -lut 21600 "${KEYCHAIN}"
security unlock-keychain -p "${KEYCHAIN_PASSWORD}" "${KEYCHAIN}"
security import "${CERTIFICATE}" -k "${KEYCHAIN}" -P "${MACOS_CERTIFICATE_PASSWORD}" -T /usr/bin/codesign
# A self-signed certificate is not trusted on a clean hosted runner. Trust only
# this certificate for code signing, and remove that temporary trust on exit.
if openssl verify -check_ss_sig -CAfile "${LEAF_CERT}" "${LEAF_CERT}" >/dev/null 2>&1; then
  if [[ "${GITHUB_ACTIONS:-}" != true || "${RUNNER_ENVIRONMENT:-}" != github-hosted ]]; then
    echo 'Self-signed release certificates require an isolated GitHub-hosted runner.' >&2
    exit 1
  fi
  sudo -n security add-trusted-cert -d -r trustRoot -p codeSign -k "${KEYCHAIN}" "${LEAF_CERT}"
  ADDED_TRUST=1
fi
unset MACOS_CERTIFICATE MACOS_CERTIFICATE_PASSWORD
rm -f "${CERTIFICATE}"
security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "${KEYCHAIN_PASSWORD}" "${KEYCHAIN}" >/dev/null
security list-keychains -d user -s "${KEYCHAIN}"
IDENTITIES="$(security find-identity -v -p codesigning "${KEYCHAIN}")"
IDENTITY="$(printf '%s\n' "${IDENTITIES}" | awk '/"ipuppy Code Signing"/ && !/CSSMERR/ {print $2}')"
if [[ ! "${IDENTITY}" =~ ^[A-Fa-f0-9]{40}$ ]]; then
  echo 'Expected exactly one valid ipuppy Code Signing identity in the imported certificate.' >&2
  exit 1
fi
export HISTORY_MANAGER_SIGNING_IDENTITY="${IDENTITY}" HISTORY_MANAGER_REQUIRE_SIGNING=1
for arch in arm64 x64; do
  "${SCRIPT_DIR}/package-macos.sh" "${arch}" "${VERSION}"
done
