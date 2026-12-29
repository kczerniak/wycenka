#!/usr/bin/env bash
# Buduje paczkę pacmana z dist/Wycenka-linux-x64.tar.gz (najpierw: linux/spakuj.sh).
# Uruchamiać na Archu jako zwykły użytkownik; makepkg nie działa jako root.
set -euo pipefail
repo="$(cd "$(dirname "$0")/../.." && pwd)"
wersja="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$repo/src/Wycenka.App/Wycenka.App.csproj")"
pkgver="${wersja//-/_}"   # myślnik jest w pkgver niedozwolony (wersje testowe)

robocze="$(mktemp -d)"
trap 'rm -rf "$robocze"' EXIT
sed "s/^pkgver=.*/pkgver=$pkgver/" "$repo/linux/arch/PKGBUILD" > "$robocze/PKGBUILD"
cp "$repo/dist/Wycenka-linux-x64.tar.gz" "$robocze/wycenka-$pkgver-linux-x64.tar.gz"

cd "$robocze"
PKGDEST="${1:-$repo/dist}" makepkg --nodeps --noconfirm
