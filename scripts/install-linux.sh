#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
INSTALL_DIR="${HOME}/.local/share/diskpulse"
BIN_DIR="${HOME}/.local/bin"
APPS_DIR="${HOME}/.local/share/applications"

mkdir -p "$INSTALL_DIR" "$BIN_DIR" "$APPS_DIR"
if [[ "$(realpath -e "$INSTALL_DIR")" != "$INSTALL_DIR" ]]; then
  echo "Каталог установки содержит символическую ссылку." >&2
  exit 1
fi

transaction="$(mktemp -d "$INSTALL_DIR/.update.XXXXXXXX")"
names=(DiskPulse DiskPulse.Helper)
prepared=false
committed=false
restore_files() {
  local status=$?
  if [[ "$committed" != true && "$prepared" == true ]]; then
    for name in "${names[@]}"; do
      if [[ -f "$transaction/$name.previous" ]]; then
        mv -fT -- "$transaction/$name.previous" "$INSTALL_DIR/$name" || {
          echo "Не удалось восстановить $name. Копии сохранены в $transaction" >&2
          return 1
        }
      elif [[ -f "$transaction/$name.absent" ]]; then
        rm -f -- "$INSTALL_DIR/$name"
      fi
    done
  fi
  for name in "${names[@]}"; do
    rm -f -- "$transaction/$name" "$transaction/$name.previous" "$transaction/$name.absent"
  done
  rmdir -- "$transaction"
  return "$status"
}
trap restore_files EXIT
for name in "${names[@]}"; do
  [[ -f "$SCRIPT_DIR/$name" && ! -L "$SCRIPT_DIR/$name" && ! -L "$INSTALL_DIR/$name" ]] || {
    echo "Недопустимый файл $name" >&2
    exit 1
  }
  cp -- "$SCRIPT_DIR/$name" "$transaction/$name"
  chmod +x "$transaction/$name"
  if [[ -e "$INSTALL_DIR/$name" ]]; then
    [[ -f "$INSTALL_DIR/$name" ]] || exit 1
    cp -p -- "$INSTALL_DIR/$name" "$transaction/$name.previous"
  else
    touch "$transaction/$name.absent"
  fi
done
prepared=true
for name in "${names[@]}"; do
  mv -fT -- "$transaction/$name" "$INSTALL_DIR/$name"
done
committed=true
if [[ -f "$SCRIPT_DIR/cleaner-icon.png" ]]; then
  cp -f "$SCRIPT_DIR/cleaner-icon.png" "$INSTALL_DIR/cleaner-icon.png"
fi

ln -sf "$INSTALL_DIR/DiskPulse" "$BIN_DIR/diskpulse"

cat > "$APPS_DIR/diskpulse.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=DiskPulse
Comment=Анализ дисков, безопасная очистка временных файлов и управление программами
Exec=$INSTALL_DIR/DiskPulse
Icon=$INSTALL_DIR/cleaner-icon.png
Terminal=false
Categories=System;Utility;
EOF

echo "DiskPulse установлен в $INSTALL_DIR"
echo "Запуск из терминала: $BIN_DIR/diskpulse"
