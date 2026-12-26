#!/usr/bin/env bash
set -euo pipefail

VERSION="${1:-1.0.0}"
# Оригинальные пакеты и независимые контрольные суммы из точного Git-коммита.
case "$VERSION" in
  1.0.0) EXPECTED="340e85e56fd8090155646d4ab5567278d0d62947697d97ce992e578d8c9abb2d"; SIZE=11878 ;;
  1.0.1) EXPECTED="92bacd699844a86055be9d1526f2fb16673d72deec209fe3454b61643943981d"; SIZE=11879 ;;
  *) echo "Unsupported PCPulse.Contracts version: $VERSION" >&2; exit 1 ;;
esac

ROOT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
PACKAGES_DIR="$ROOT_DIR/.packages/contracts"
mkdir -p "$PACKAGES_DIR"
PACKAGE_FILE="PCPulse.Contracts.$VERSION.nupkg"
DESTINATION="$PACKAGES_DIR/$PACKAGE_FILE"
URL="https://raw.githubusercontent.com/rkfsociety/PCPulse/40b4655fdd4b3d38ce4d9733db23c65eaf7c46a4/contracts/packages/$PACKAGE_FILE"

verify_package() {
  [[ -f "$1" ]] && [[ "$(wc -c < "$1")" -eq "$SIZE" ]] &&
    [[ "$(sha256sum "$1" | cut -d ' ' -f1)" == "$EXPECTED" ]]
}

if [[ -L "$DESTINATION" ]] || { [[ -e "$DESTINATION" ]] && [[ ! -f "$DESTINATION" ]]; }; then
  echo "Invalid local PCPulse.Contracts package path" >&2; exit 1
fi
if verify_package "$DESTINATION"; then
  echo "PCPulse.Contracts $VERSION already present and verified."
  exit 0
fi

# Временный файл создаётся в том же каталоге для атомарного переименования.
TEMP="$(mktemp "$DESTINATION.XXXXXX")"
trap 'rm -f -- "$TEMP"' EXIT
curl --proto '=https' --max-time 60 --max-filesize "$SIZE" -fsS "$URL" -o "$TEMP"
if ! verify_package "$TEMP"; then
  echo "SHA-256 or size verification failed for $PACKAGE_FILE" >&2; exit 1
fi
mv -f -- "$TEMP" "$DESTINATION"
verify_package "$DESTINATION" || { echo "Local package failed verification" >&2; exit 1; }
echo "Verified $PACKAGE_FILE in $PACKAGES_DIR."
