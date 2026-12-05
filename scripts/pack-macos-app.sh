#!/usr/bin/env bash
set -euo pipefail

# Packages CrossSVN.app on macOS (Apple Silicon osx-arm64 or Intel osx-x64).
# Embeds main Avalonia GUI (`CrossSVN`), background `xsvn-daemon`, `xsubwcrev`,
# `uninstall-crosssvn`, and native FinderSync extension (`CrossSvnFinderSync.appex`).
# Note: Legacy `NSServices` entries are intentionally omitted so Finder's right-click
# menu uses only the state-aware native `CrossSvnFinderSync.appex` extension (Channel B).

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$REPO_ROOT"

RID="${1:-osx-arm64}"
INSTALL_LOCAL="${2:-}"
OUT_APP="dist/CrossSVN.app"

APP_VERSION="0.1.0"
if [ -f "Directory.Build.props" ]; then
    PARSED_VER="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1 | tr -d '[:space:]')"
    if [ -n "$PARSED_VER" ]; then
        APP_VERSION="$PARSED_VER"
    fi
fi

# Locate dotnet CLI (prefer Homebrew dotnet@8 on macOS since project targets net8.0)
DOTNET_BIN=""
for candidate in \
    "/opt/homebrew/opt/dotnet@8/bin/dotnet" \
    "/usr/local/opt/dotnet@8/bin/dotnet" \
    "$(command -v dotnet 2>/dev/null || true)" \
    "/usr/local/share/dotnet/dotnet"; do
    if [ -n "$candidate" ] && [ -x "$candidate" ]; then
        DOTNET_BIN="$candidate"
        CANDIDATE_LIBEXEC="$(cd "$(dirname "$candidate")/.." && pwd)/libexec"
        if [ -d "$CANDIDATE_LIBEXEC" ]; then
            export DOTNET_ROOT="$CANDIDATE_LIBEXEC"
        fi
        break
    fi
done

if [ -z "$DOTNET_BIN" ]; then
    echo "错误: 未找到 dotnet SDK，请先安装 .NET 8 SDK（例如: brew install dotnet@8）。" >&2
    exit 1
fi

rm -rf "$OUT_APP"

echo "[0/4] Using dotnet: $("$DOTNET_BIN" --version) ($DOTNET_BIN)"
echo "[1/4] Publishing CrossSvn.Gui, CrossSvn.Daemon, and CrossSvn.SubWcRev ($RID, v$APP_VERSION)..."
"$DOTNET_BIN" publish src/CrossSvn.Gui/CrossSvn.Gui.csproj -c Release -r "$RID" --self-contained true -p:Version="$APP_VERSION" -p:DebugType=None -p:DebugSymbols=false -o "$OUT_APP/Contents/MacOS"
"$DOTNET_BIN" publish src/CrossSvn.Daemon/CrossSvn.Daemon.csproj -c Release -r "$RID" --self-contained true -p:Version="$APP_VERSION" -p:DebugType=None -p:DebugSymbols=false -o "$OUT_APP/Contents/MacOS"
"$DOTNET_BIN" publish src/CrossSvn.SubWcRev/CrossSvn.SubWcRev.csproj -c Release -r "$RID" --self-contained true -p:Version="$APP_VERSION" -p:DebugType=None -p:DebugSymbols=false -o "$OUT_APP/Contents/MacOS"

cat > "$OUT_APP/Contents/MacOS/uninstall-crosssvn" <<'UNINS_EOF'
#!/usr/bin/env bash
set -e
APP_BUNDLE="$(cd "$(dirname "$0")/../.." && pwd)"
BIN_DIR="$APP_BUNDLE/Contents/MacOS"

if [ "${1:-}" != "--silent" ] && [ "${1:-}" != "-q" ] && [ -x "$BIN_DIR/CrossSVN" ]; then
    exec "$BIN_DIR/CrossSVN" --command uninstall-wizard --path "$APP_BUNDLE"
fi

echo "==> 正在卸载 CrossSVN ($APP_BUNDLE)..."
[ -x "$BIN_DIR/xsvn-daemon" ] && "$BIN_DIR/xsvn-daemon" --uninstall-menu >/dev/null 2>&1 || true
[ -x "$BIN_DIR/xsvn-daemon" ] && "$BIN_DIR/xsvn-daemon" --uninstall-overlays "$BIN_DIR" >/dev/null 2>&1 || true
pkill -f "$BIN_DIR/xsvn-daemon" >/dev/null 2>&1 || true
pkgutil --forget io.crosssvn.desktop >/dev/null 2>&1 || true
rm -rf "$HOME/Library/Services/CrossSVN - "*.workflow >/dev/null 2>&1 || true
rm -f /usr/local/bin/CrossSVN /usr/local/bin/crosssvn /usr/local/bin/xsvn-gui /usr/local/bin/xsvn-daemon /usr/local/bin/xsubwcrev /usr/local/bin/crosssvn-uninstall 2>/dev/null || true
rm -f "$HOME/.local/bin/CrossSVN" "$HOME/.local/bin/crosssvn" "$HOME/.local/bin/xsvn-gui" "$HOME/.local/bin/xsvn-daemon" "$HOME/.local/bin/xsubwcrev" "$HOME/.local/bin/crosssvn-uninstall" 2>/dev/null || true
rm -f "$HOME/.crosssvn/ipc.sock" "$HOME/.crosssvn/ipc.port" 2>/dev/null || true
if [ "${1:-}" = "--purge" ] || [ "${2:-}" = "--purge" ]; then
    rm -rf "$HOME/.crosssvn" 2>/dev/null || true
fi
rm -rf "$HOME/Desktop/CrossSVN.app" 2>/dev/null || true
( sleep 1; rm -rf "$APP_BUNDLE" ) >/dev/null 2>&1 &
echo "✓ CrossSVN 卸载完成！"
UNINS_EOF

mkdir -p "$OUT_APP/Contents/Resources"
cp -f "src/CrossSvn.Gui/Assets/Icons/app.png" "$OUT_APP/Contents/Resources/app.png"
if [ -f "src/CrossSvn.Gui/Assets/Icons/AppIcon.icns" ]; then
    cp -f "src/CrossSvn.Gui/Assets/Icons/AppIcon.icns" "$OUT_APP/Contents/Resources/AppIcon.icns"
fi

if [ -f "native/macos/CrossSvnFinderSync/FinderSync.swift" ] && command -v xcrun >/dev/null 2>&1; then
    echo "[2/4] Compiling native macOS FinderSync extension (CrossSvnFinderSync.appex)..."
    SWIFT_TARGET="arm64-apple-macos12.0"
    if [ "$RID" = "osx-x64" ]; then SWIFT_TARGET="x86_64-apple-macos12.0"; fi
    APPEX_DIR="$OUT_APP/Contents/PlugIns/CrossSvnFinderSync.appex"
    mkdir -p "$APPEX_DIR/Contents/MacOS"
    sed "s/0\.1\.0/$APP_VERSION/g" "native/macos/CrossSvnFinderSync/Info.plist" > "$APPEX_DIR/Contents/Info.plist"
    xcrun swiftc -O -parse-as-library -target "$SWIFT_TARGET" -Xlinker -e -Xlinker _NSExtensionMain \
        -framework Foundation -framework Cocoa -framework FinderSync \
        native/macos/CrossSvnFinderSync/FinderSync.swift \
        -o "$APPEX_DIR/Contents/MacOS/CrossSvnFinderSync"
    chmod +x "$APPEX_DIR/Contents/MacOS/CrossSvnFinderSync"
fi

echo "[3/4] Generating Info.plist (FinderSync Channel B only, no NSServices clutter)..."
cat > "$OUT_APP/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>
    <string>CrossSVN</string>
    <key>CFBundleDisplayName</key>
    <string>CrossSVN</string>
    <key>CFBundleIdentifier</key>
    <string>io.crosssvn.desktop</string>
    <key>CFBundleVersion</key>
    <string>${APP_VERSION}</string>
    <key>CFBundleShortVersionString</key>
    <string>${APP_VERSION}</string>
    <key>CFBundleExecutable</key>
    <string>CrossSVN</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>CFBundleURLTypes</key>
    <array>
        <dict>
            <key>CFBundleURLName</key>
            <string>CrossSVN Command URI</string>
            <key>CFBundleURLSchemes</key>
            <array>
                <string>tsvncmd</string>
                <string>xsvncmd</string>
            </array>
        </dict>
    </array>
</dict>
</plist>
EOF

chmod +x "$OUT_APP/Contents/MacOS/CrossSVN" \
         "$OUT_APP/Contents/MacOS/xsvn-daemon" \
         "$OUT_APP/Contents/MacOS/xsubwcrev" \
         "$OUT_APP/Contents/MacOS/uninstall-crosssvn"

xattr -cr "$OUT_APP" >/dev/null 2>&1 || true
codesign --force --deep --sign - "$OUT_APP"
if [ -d "$OUT_APP/Contents/PlugIns/CrossSvnFinderSync.appex" ]; then
    if [ -f "native/macos/CrossSvnFinderSync/CrossSvnFinderSync.entitlements" ]; then
        codesign --force --sign - --entitlements "native/macos/CrossSvnFinderSync/CrossSvnFinderSync.entitlements" "$OUT_APP/Contents/PlugIns/CrossSvnFinderSync.appex"
    else
        codesign --force --sign - "$OUT_APP/Contents/PlugIns/CrossSvnFinderSync.appex"
    fi
    # Re-seal outer bundle WITHOUT --deep so FinderSync App Sandbox entitlements stay intact
    codesign --force --sign - "$OUT_APP"
fi

if [ "$INSTALL_LOCAL" = "--install" ]; then
    echo "==> Deploying to /Applications/CrossSVN.app and cleaning legacy Services..."
    pkill -f "/Applications/CrossSVN.app/Contents/MacOS/xsvn-daemon" >/dev/null 2>&1 || true
    rm -rf "/Applications/CrossSVN.app"
    cp -R "$OUT_APP" "/Applications/CrossSVN.app"
    rm -rf "$HOME/Library/Services/CrossSVN - "*.workflow >/dev/null 2>&1 || true
    /System/Library/CoreServices/pbs -flush >/dev/null 2>&1 || true
    "/Applications/CrossSVN.app/Contents/MacOS/xsvn-daemon" --install-menu "/Applications/CrossSVN.app/Contents/MacOS/CrossSVN" || true
    "/Applications/CrossSVN.app/Contents/MacOS/xsvn-daemon" --install-overlays "/Applications/CrossSVN.app/Contents/MacOS" || true
fi

echo "[4/4] Done! Bundle created and signed at $OUT_APP"
