#!/bin/zsh
# Swift helpers for the macOS keypad plugins. Tests use offline fixtures.
set -euo pipefail
cd "${0:A:h}"
mkdir -p build/{helpers,tests,cache,tmp}
export TMPDIR="$PWD/build/tmp"
opts=(-sdk "$(xcrun --sdk macosx --show-sdk-path)" -target "$(uname -m)-apple-macosx14.0" -module-cache-path "$PWD/build/cache")

for name in KeyAction TerminalFocus ClaudeArchive Editable Focus TerminalWindow SpotifyControl BudsyControl; do
    if [[ "$name" == BudsyControl ]]; then
        sources=(-parse-as-library mac/Client.swift mac/Transport.swift)
    else
        sources=("mac/$name.swift")
        xcrun swiftc "${opts[@]}" -D TEST "${sources[@]}" -o "build/tests/$name"
        "build/tests/$name"
    fi
    if [[ -f "mac/$name.plist" ]]; then
        sources+=(-Xlinker -sectcreate -Xlinker __TEXT -Xlinker __info_plist -Xlinker "mac/$name.plist")
    fi
    xcrun swiftc "${opts[@]}" -O "${sources[@]}" -o "build/helpers/$name"
    codesign --force --sign - --identifier "local.mxkeypad.$name" "build/helpers/$name"
    codesign --verify --strict "build/helpers/$name"
done
