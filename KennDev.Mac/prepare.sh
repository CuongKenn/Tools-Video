#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
runtime="$PWD/.runtime"
export PATH="$HOME/.local/bin:/opt/homebrew/bin:/usr/local/bin:$PATH"
for tool in swiftc uv ffprobe protoc; do
    if ! command -v "$tool" >/dev/null; then
        echo "Thiếu $tool. Xem hướng dẫn macOS trong README.md." >&2
        exit 1
    fi
done

mkdir -p "$runtime/bin"
if [[ ! -x "$runtime/dotnet/dotnet" ]]; then
    curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$runtime/dotnet-install.sh"
    bash "$runtime/dotnet-install.sh" --channel 10.0 --install-dir "$runtime/dotnet" --no-path
fi
if [[ ! -x "$runtime/python/bin/python" ]]; then
    uv venv --python 3.11 "$runtime/python"
fi
uv pip install --python "$runtime/python/bin/python" -r requirements.txt
if [[ ! -x "$runtime/vieneu/bin/python" ]]; then
    uv venv --python 3.12 "$runtime/vieneu"
fi
uv pip install --python "$runtime/vieneu/bin/python" 'vieneu==3.9.1'
echo "Chuẩn bị giọng Ngọc Huyền · VieNeu v3 Turbo"
HF_HUB_DISABLE_XET=1 "$runtime/vieneu/bin/python" -B -c 'from vieneu import Vieneu; Vieneu(backend="onnx").get_preset_voice("Ngọc Huyền")'
ffmpeg="$("$runtime/python/bin/python" -c 'import imageio_ffmpeg; print(imageio_ffmpeg.get_ffmpeg_exe())')"
ln -sfn "$ffmpeg" "$runtime/bin/ffmpeg"
ln -sfn "$(command -v ffprobe)" "$runtime/bin/ffprobe"
if command -v node >/dev/null; then
    ln -sfn "$(command -v node)" "$runtime/bin/node"
fi
filters="$("$ffmpeg" -hide_banner -filters)"
for filter in drawtext subtitles; do
    if ! grep -q " $filter " <<< "$filters"; then
        echo "FFmpeg thiếu bộ lọc $filter." >&2
        exit 1
    fi
done
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
export DOTNET_CLI_HOME="$runtime" NUGET_PACKAGES="$runtime/packages"
export PROTOBUF_PROTOC="$(command -v protoc)"
case "$(uname -m)" in
    arm64) target=osx-arm64 ;;
    x86_64) target=osx-x64 ;;
    *) exit 1 ;;
esac
"$runtime/dotnet/dotnet" publish ../KennDev.CLI -c Release -r "$target" --self-contained true \
    -p:PublishAot=false --disable-build-servers -o "$runtime/cli"
"$runtime/dotnet/dotnet" publish Services -c Release --no-self-contained --disable-build-servers -o "$runtime/services"
"$runtime/cli/KennDev.CLI" --help >/dev/null
