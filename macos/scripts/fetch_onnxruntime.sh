#!/bin/bash
# 从微软官方 NuGet 源拉取 Microsoft.ML.OnnxRuntime 1.24.2（与 Windows 端同版本同源），
# 校验固定 SHA-256 后提取纯 arm64 的 libonnxruntime.dylib 与 C API 头文件到
# macos/Vendor/onnxruntime/（不入库）。
#
# 背景：microsoft/onnxruntime-swift-package-manager 依赖上游 GitHub 仓库与
# download.onnxruntime.ai，受 2026-11 上游下线影响不可拉取；NuGet 官方签名包稳定可用且
# 内含纯 arm64 macOS 原生动态库与全部 C 头文件。

set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
VERSION="1.24.2"
NUPKG_URL="https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime/${VERSION}/microsoft.ml.onnxruntime.${VERSION}.nupkg"
EXPECTED_NUPKG_SHA256="782564d3d68e87269ea1812cc94710ad06fe014faf093f01a6f89d0bd58719d3"
EXPECTED_DYLIB_SHA256="8e88284d3b4395b1e532831ac05eb0ffa3673a62df32349e1b0fd64542cb827d"

VENDOR_DIR="$ROOT_DIR/Vendor/onnxruntime"
DYLIB_NAME="libonnxruntime.${VERSION}.dylib"
TARGET_DYLIB="$VENDOR_DIR/lib/$DYLIB_NAME"
TARGET_HEADER="$VENDOR_DIR/include/onnxruntime_c_api.h"

compute_sha256() {
  if command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$1" | awk '{print $1}'
  else
    sha256sum "$1" | awk '{print $1}'
  fi
}

if [ -f "$TARGET_DYLIB" ] && [ -f "$TARGET_HEADER" ]; then
  ACTUAL_DYLIB_SHA256="$(compute_sha256 "$TARGET_DYLIB")"
  if [ "$ACTUAL_DYLIB_SHA256" = "$EXPECTED_DYLIB_SHA256" ]; then
    echo "ONNX Runtime ${VERSION} (osx-arm64) 已就绪且校验通过: $VENDOR_DIR"
    exit 0
  fi
  echo "警告: 现有 $DYLIB_NAME 校验和不匹配，将重新下载…" >&2
fi

TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT

NUPKG_PATH="$TMP_DIR/microsoft.ml.onnxruntime.${VERSION}.nupkg"
echo "正在从 NuGet 下载 Microsoft.ML.OnnxRuntime ${VERSION}…"
curl -fL --retry 3 --retry-delay 2 -o "$NUPKG_PATH" "$NUPKG_URL"

ACTUAL_NUPKG_SHA256="$(compute_sha256 "$NUPKG_PATH")"
if [ "$ACTUAL_NUPKG_SHA256" != "$EXPECTED_NUPKG_SHA256" ]; then
  echo "错误: nupkg SHA-256 校验失败" >&2
  echo "  期望: $EXPECTED_NUPKG_SHA256" >&2
  echo "  实际: $ACTUAL_NUPKG_SHA256" >&2
  exit 1
fi

EXTRACT_DIR="$TMP_DIR/extract"
mkdir -p "$EXTRACT_DIR"
unzip -q "$NUPKG_PATH" \
  "runtimes/osx-arm64/native/libonnxruntime.dylib" \
  "build/native/include/*" \
  "LICENSE" \
  "ThirdPartyNotices.txt" \
  -d "$EXTRACT_DIR"

EXTRACTED_DYLIB="$EXTRACT_DIR/runtimes/osx-arm64/native/libonnxruntime.dylib"
ACTUAL_DYLIB_SHA256="$(compute_sha256 "$EXTRACTED_DYLIB")"
if [ "$ACTUAL_DYLIB_SHA256" != "$EXPECTED_DYLIB_SHA256" ]; then
  echo "错误: libonnxruntime.dylib SHA-256 校验失败" >&2
  echo "  期望: $EXPECTED_DYLIB_SHA256" >&2
  echo "  实际: $ACTUAL_DYLIB_SHA256" >&2
  exit 1
fi

STAGE_DIR="$TMP_DIR/stage"
mkdir -p "$STAGE_DIR/lib" "$STAGE_DIR/include"
cp "$EXTRACTED_DYLIB" "$STAGE_DIR/lib/$DYLIB_NAME"
chmod 755 "$STAGE_DIR/lib/$DYLIB_NAME"
cp "$EXTRACT_DIR/build/native/include/"*.h "$STAGE_DIR/include/"
cp "$EXTRACT_DIR/LICENSE" "$EXTRACT_DIR/ThirdPartyNotices.txt" "$STAGE_DIR/"

mkdir -p "$(dirname "$VENDOR_DIR")"
rm -rf "$VENDOR_DIR"
mv "$STAGE_DIR" "$VENDOR_DIR"

echo "ONNX Runtime ${VERSION} (osx-arm64) 已安装并校验通过:"
ls -lh "$VENDOR_DIR/lib/$DYLIB_NAME"
