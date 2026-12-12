#!/usr/bin/env bash
set -euo pipefail

VERSION="${1:-1.0.0}"
SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "$SCRIPT_DIR/.." && pwd)"
PACKAGES_DIR="$REPO_ROOT/.packages/contracts"
mkdir -p "$PACKAGES_DIR"

PACKAGE_FILE="PCPulse.Contracts.$VERSION.nupkg"
DESTINATION="$PACKAGES_DIR/$PACKAGE_FILE"
EXPECTED="340e85e56fd8090155646d4ab5567278d0d62947697d97ce992e578d8c9abb2d"
TAG="v0.1.2"
if [[ "$VERSION" != "1.0.0" ]]; then
  TAG="contracts-v$VERSION"
  EXPECTED="$(curl -fsSL "https://github.com/rkfsociety/PCPulse/releases/download/$TAG/$PACKAGE_FILE.sha256" | awk '{print tolower($1)}')"
  [[ "$EXPECTED" =~ ^[0-9a-f]{64}$ ]] || { echo "Invalid SHA-256 for $PACKAGE_FILE" >&2; exit 1; }
fi
if [[ -s "$DESTINATION" ]] && [[ "$(sha256sum "$DESTINATION" | cut -d ' ' -f1)" == "$EXPECTED" ]]; then
  echo "PCPulse.Contracts $VERSION already present at $DESTINATION"
  exit 0
fi

URL="https://github.com/rkfsociety/PCPulse/releases/download/$TAG/$PACKAGE_FILE"
echo "Downloading $URL ..."
TEMP="$(mktemp "$DESTINATION.XXXXXX")"
trap 'rm -f "$TEMP"' EXIT
curl -fsSL "$URL" -o "$TEMP"
echo "$EXPECTED  $TEMP" | sha256sum -c -
mv -f "$TEMP" "$DESTINATION"

echo "Saved: $DESTINATION"
