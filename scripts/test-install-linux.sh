#!/usr/bin/env bash
set -euo pipefail

root="$(mktemp -d)"
export HOME="$root/home"
mkdir -p "$HOME" "$root/bundle"
cp "$(dirname "$0")/install-linux.sh" "$root/bundle/install.sh"
printf 'app-v1' > "$root/bundle/DiskPulse"
printf 'helper-v1' > "$root/bundle/DiskPulse.Helper"
bash "$root/bundle/install.sh"
installed="$HOME/.local/share/diskpulse"
[[ "$(cat "$installed/DiskPulse")" == app-v1 ]]
[[ "$(cat "$installed/DiskPulse.Helper")" == helper-v1 ]]

# An incomplete bundle must leave the installed pair untouched.
mv "$root/bundle/DiskPulse.Helper" "$root/helper.saved"
printf 'app-v2' > "$root/bundle/DiskPulse"
if bash "$root/bundle/install.sh"; then
  echo "Incomplete bundle was accepted" >&2
  exit 1
fi
[[ "$(cat "$installed/DiskPulse")" == app-v1 ]]
[[ "$(cat "$installed/DiskPulse.Helper")" == helper-v1 ]]

mv "$root/helper.saved" "$root/bundle/DiskPulse.Helper"
printf 'helper-v2' > "$root/bundle/DiskPulse.Helper"
bash "$root/bundle/install.sh"
[[ "$(cat "$installed/DiskPulse")" == app-v2 ]]
[[ "$(cat "$installed/DiskPulse.Helper")" == helper-v2 ]]
