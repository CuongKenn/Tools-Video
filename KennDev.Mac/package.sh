#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
runtime="$PWD/.runtime"
staging="$(mktemp -d "$runtime/package.XXXXXX")"
trap 'rm -rf "$staging"' EXIT
app="KennDev Video Tools.app"
contents="$staging/$app/Contents"
iconset="$staging/KennDev.iconset"
mkdir -p "$contents/MacOS" "$contents/Resources" "$iconset"
cp Info.plist "$contents/"
mkdir -p "$contents/Resources/Worker"
cp Worker/*.py "$contents/Resources/Worker/"
HF_HUB_OFFLINE=1 "$runtime/vieneu/bin/python" -B - <<'PY' > "$contents/Resources/vieneu-voices.json"
import json
from vieneu import Vieneu

voices = Vieneu(backend="onnx").list_preset_voices()
print(json.dumps([{"name": name, "detail": label.partition(" — ")[2]} for label, name in voices]))
PY
cp -R Worker/gems "$contents/Resources/Worker/"
printf '%s' "$runtime" > "$contents/Resources/runtime-path"
for size in 16 32 128 256 512; do
    sips -s format png -z "$size" "$size" ../KennDev.GUI/logo.jpg --out "$iconset/icon_${size}x${size}.png" >/dev/null
    sips -s format png -z "$((size*2))" "$((size*2))" ../KennDev.GUI/logo.jpg --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$contents/Resources/KennDev.icns"
swiftc -target "$(uname -m)-apple-macosx14.0" -module-cache-path "$runtime/swift-cache" \
    -parse-as-library -O Sources/*.swift -o "$contents/MacOS/KennDev"
codesign --force --sign - "$staging/$app"
codesign --verify --strict "$staging/$app"
if [[ -e "../$app" ]]; then
    mv "../$app" "$staging/previous.app"
fi
if ! mv "$staging/$app" "../$app"; then
    if [[ -d "$staging/previous.app" ]]; then
        mv "$staging/previous.app" "../$app"
    fi
    exit 1
fi
echo "Đã tạo $app"
