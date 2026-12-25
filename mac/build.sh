#!/bin/bash
# Builds PowerMeter.app for Apple silicon and Intel. Needs the Xcode command line tools.
set -euo pipefail
cd "$(dirname "$0")"
VERSION="${VERSION:-1.0.0}"
OUT=build; APP="$OUT/PowerMeter.app"
rm -rf "$OUT"; mkdir -p "$APP/Contents/MacOS"
for arch in arm64 x86_64; do
  clang -O2 -arch $arch -mmacosx-version-min=13.0 -c smc.c -o "$OUT/smc-$arch.o"
  swiftc -O -swift-version 5 -parse-as-library -target $arch-apple-macos13.0 -import-objc-header smc.h \
    PowerMeter.swift "$OUT/smc-$arch.o" -framework IOKit -o "$OUT/PowerMeter-$arch"
done
lipo -create "$OUT/PowerMeter-arm64" "$OUT/PowerMeter-x86_64" -output "$APP/Contents/MacOS/PowerMeter"
cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleIdentifier</key><string>io.github.mohammedhasna2015.powermeter</string>
  <key>CFBundleName</key><string>Power Meter</string>
  <key>CFBundleExecutable</key><string>PowerMeter</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>LSUIElement</key><true/>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST
codesign --force --sign - "$APP"
ditto -c -k --keepParent "$APP" "$OUT/PowerMeter-mac.zip"
