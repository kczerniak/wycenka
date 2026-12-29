#!/usr/bin/env bash
# Buduje program na Linuksa x64 i pakuje go do dist/Wycenka-linux-x64.tar.gz.
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet publish src/Wycenka.App -c Release -r linux-x64 -o artifacts/linux-x64

rm -rf artifacts/paczka && mkdir -p artifacts/paczka/wycenka dist
cp artifacts/linux-x64/Wycenka linux/wycenka.desktop linux/wycenka-mime.xml \
   src/Wycenka.App/Assets/wycenka.png artifacts/paczka/wycenka/
chmod 755 artifacts/paczka/wycenka/Wycenka
COPYFILE_DISABLE=1 tar --no-xattrs -C artifacts/paczka -czf dist/Wycenka-linux-x64.tar.gz wycenka
ls -l dist/Wycenka-linux-x64.tar.gz
