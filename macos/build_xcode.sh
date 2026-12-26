#!/bin/bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")" && pwd)"
PROJECT_PATH="$ROOT_DIR/VoiceTyper.xcodeproj"
BUILD_DIR="$ROOT_DIR/build/xcode"
DIST_DIR="$ROOT_DIR/dist"
APP_NAME="VoiceTyper"
INSTALL_GUIDE_PATH="$ROOT_DIR/packaging/INSTALL.txt"
ENTITLEMENTS_PATH="$ROOT_DIR/Resources/VoiceTyper.entitlements"
ORT_DYLIB_REL="Contents/Frameworks/libonnxruntime.1.24.2.dylib"

# 签名与公证（可选，见 macos/DEVELOPMENT.md「签名与公证」一节）：
#
# - 默认（不设置任何下列变量）：完全保持此前行为——ad-hoc 本机签名，不做公证。
#   这也是绝大多数贡献者（没有付费 Apple Developer 账号）应该使用的路径。
# - 若设置 VOICETYPER_SIGN_IDENTITY 为一个真实的 "Developer ID Application: ..." 身份
#   （`security find-identity -v -p codesigning` 可查看本机可用身份），构建会：
#   1. 用该身份 + 强化运行时（--options runtime）分别签名每个内嵌 framework/dylib，
#      再签名主 App——而不是用 `--deep`（Apple 官方公证指南明确不推荐 `--deep`：
#      它会用相同的笼统参数签名所有内嵌代码，容易掩盖某个内嵌项本该有的独立签名要求）。
#   2. 若同时设置 VOICETYPER_NOTARY_PROFILE（一个已用
#      `xcrun notarytool store-credentials <profile> --apple-id ... --team-id ... --password ...`
#      存过的 Keychain profile 名），会把签名后的 App 提交公证、等待结果，
#      成功后用 `xcrun stapler staple` 把凭据订到 .app 上，再打包 zip/dmg
#      （必须在装订之后打包，否则发出去的产物不含公证凭据、离线时 Gatekeeper 仍会拦截）。
# - 三者都要求本机已安装 Xcode 命令行工具，且 VOICETYPER_SIGN_IDENTITY 对应的证书
#   已在本机 Keychain 中；这些前提本仓库无法在 CI/沙盒环境中验证，需要在真机走通一次
#   完整流程后再据此更新 macos/DEVELOPMENT.md「签名与公证」的验证状态。
SIGN_IDENTITY="${VOICETYPER_SIGN_IDENTITY:--}"
NOTARY_PROFILE="${VOICETYPER_NOTARY_PROFILE:-}"

rm -rf "$BUILD_DIR" "$DIST_DIR"
mkdir -p "$BUILD_DIR" "$DIST_DIR"

# 确保 ONNX Runtime 1.24.2 (osx-arm64) 动态库与 C 头文件就绪（幂等、带固定 SHA-256 校验）
"$ROOT_DIR/scripts/fetch_onnxruntime.sh"

# 解析 SwiftPM 依赖（Yams）
xcodebuild \
  -resolvePackageDependencies \
  -project "$PROJECT_PATH" \
  -scheme "$APP_NAME"

# 只出 arm64（见 macos/DESIGN.md 决策记录 D2）：Intel Mac 上 int8 推理体验未验证，
# 不做承诺；也省去纯 x86_64 / universal 变体的打包与签名步骤。
# 构建期不签名（CODE_SIGNING_ALLOWED=NO）：签名统一放在下面手动完成，
# 自底向上逐个内嵌项单独签名 + 强化运行时，避免 Xcode 构建期重复签名。
xcodebuild \
  -project "$PROJECT_PATH" \
  -scheme "$APP_NAME" \
  -configuration Release \
  -derivedDataPath "$BUILD_DIR" \
  ARCHS="arm64" \
  ONLY_ACTIVE_ARCH=NO \
  CODE_SIGNING_ALLOWED=NO \
  CODE_SIGNING_REQUIRED=NO \
  build

APP_PATH="$BUILD_DIR/Build/Products/Release/$APP_NAME.app"

if [ ! -d "$APP_PATH" ]; then
  echo "未找到构建产物: $APP_PATH" >&2
  exit 1
fi

VERSION=$(/usr/libexec/PlistBuddy -c "Print :CFBundleShortVersionString" "$APP_PATH/Contents/Info.plist")
echo "检测到版本号: $VERSION"

# 确认内嵌的 libonnxruntime.1.24.2.dylib 存在且仅含 arm64 切片（来自微软官方 NuGet
# osx-arm64 包，原生即单 arm64；若未来换用通用包则在此自动瘦身，且务必在签名之前完成）。
ORT_BINARY="$APP_PATH/$ORT_DYLIB_REL"
if [ ! -f "$ORT_BINARY" ]; then
  echo "错误: 未找到内嵌的 ONNX Runtime 动态库: $ORT_BINARY" >&2
  exit 1
fi
ARCHS_IN_BINARY=$(lipo -archs "$ORT_BINARY")
if [ "$ARCHS_IN_BINARY" != "arm64" ]; then
  echo "瘦身 $(basename "$ORT_BINARY"): $ARCHS_IN_BINARY -> arm64"
  lipo "$ORT_BINARY" -thin arm64 -output "$ORT_BINARY.thin"
  mv "$ORT_BINARY.thin" "$ORT_BINARY"
fi

sign_app_bundle() {
  if [ "$SIGN_IDENTITY" = "-" ]; then
    # ad-hoc：保持此前行为，`--deep` 在这里没有 Developer ID 场景那些顾虑
    # （反正没有强化运行时、也不会被公证），沿用最简单的写法。
    codesign --force --deep -s - "$APP_PATH"
    return
  fi

  echo "使用 Developer ID 身份签名: $SIGN_IDENTITY"
  # 逐个内嵌 framework/dylib 单独签名 + 强化运行时，而不是 `--deep`：
  # Apple 官方公证指南明确建议自底向上逐个签名，`--deep` 用同一套参数覆盖全部
  # 内嵌代码，容易掩盖某个内嵌项本该有的独立签名要求，也是公证时最常见的失败原因之一。
  find "$APP_PATH/Contents/Frameworks" -mindepth 1 -maxdepth 1 \
    \( -name "*.framework" -o -name "*.dylib" \) 2>/dev/null | while read -r item; do
    echo "  签名内嵌项: $(basename "$item")"
    codesign --force --options runtime --timestamp --sign "$SIGN_IDENTITY" "$item"
  done

  codesign --force --options runtime --timestamp \
    --entitlements "$ENTITLEMENTS_PATH" \
    --sign "$SIGN_IDENTITY" "$APP_PATH"

  echo "校验签名…"
  codesign --verify --deep --strict --verbose=2 "$APP_PATH"
}

sign_app_bundle

# 把 .app 打成 zip（等价于 `--keepParent`：包内顶层就是 VoiceTyper.app），必须保留 framework
# bundle 里的符号链接（Versions/Current、顶层 Headers/Resources/二进制 等）。
#
# 首选 `ditto -c -k --keepParent`，这是 Apple 公证文档推荐的打包方式。部分机器上的终端安全软件
# 会直接 SIGKILL ditto（表现为 "Killed: 9"），此时退回 Info-ZIP `zip -ry`：`-y` 把符号链接按
# 链接本身存储而不是展开成普通文件，解压后的 bundle 结构与 ditto 产物一致。ditto 额外保留的只是
# 扩展属性，而 codesign 本就要求 bundle 不含扩展属性才能签名，签名与装订凭据都以普通文件形式存放
# 在 bundle 内，所以这条退路不影响签名/公证有效性。
# 参数必须是绝对路径（函数内部会 cd 到 .app 所在目录）。
create_app_zip() {
  local out_zip="$1"
  local app_parent status=0
  app_parent="$(dirname "$APP_PATH")"
  rm -f "$out_zip"
  (cd "$app_parent" && /usr/bin/ditto -c -k --keepParent "$APP_NAME.app" "$out_zip") || status=$?
  [ "$status" -eq 0 ] && return 0

  echo "警告: ditto 打包失败（退出码 ${status}，137 即被 SIGKILL，常见于安全软件拦截），改用 zip -ry 重试" >&2
  rm -f "$out_zip"
  (cd "$app_parent" && /usr/bin/zip -qry "$out_zip" "$APP_NAME.app")
}

notarize_and_staple() {
  [ -n "$NOTARY_PROFILE" ] || return 0
  [ "$SIGN_IDENTITY" != "-" ] || {
    echo "警告: 设置了 VOICETYPER_NOTARY_PROFILE 但未设置 VOICETYPER_SIGN_IDENTITY，跳过公证" >&2
    return 0
  }

  echo "提交公证（keychain profile: ${NOTARY_PROFILE}）…"
  local submission_zip="$BUILD_DIR/notarize-submission.zip"
  create_app_zip "$submission_zip"

  if ! xcrun notarytool submit "$submission_zip" --keychain-profile "$NOTARY_PROFILE" --wait; then
    echo "公证失败，尝试获取详细日志…" >&2
    local submission_id
    submission_id=$(xcrun notarytool history --keychain-profile "$NOTARY_PROFILE" | awk '/id:/{print $2; exit}')
    [ -n "$submission_id" ] && xcrun notarytool log "$submission_id" --keychain-profile "$NOTARY_PROFILE" || true
    exit 1
  fi

  echo "公证通过，装订凭据到 .app…"
  xcrun stapler staple "$APP_PATH"
  rm -f "$submission_zip"
}

notarize_and_staple

ZIP_NAME="$APP_NAME-$VERSION-macOS-arm64.zip"
DMG_NAME="$APP_NAME-$VERSION-macOS-arm64.dmg"

# 必须在装订（若有）完成之后才打最终包，否则发出去的 zip/dmg 里的 .app 不含公证凭据，
# 用户离线时 Gatekeeper 仍会拦截。
#
# DMG 是面向用户的正式分发物（README 的安装说明只用 DMG），先生成；ZIP 是附带产物，
# 放在后面且失败不阻断构建，避免 ZIP 这一步出问题时连 DMG 都拿不到。
DMG_STAGE="$BUILD_DIR/dmg-root"
mkdir -p "$DMG_STAGE"
# 使用 ditto --noextattr 替代 cp -R，避免把扩展属性（如 com.apple.provenance / FinderInfo）带入镜像。
/usr/bin/ditto --noextattr "$APP_PATH" "$DMG_STAGE/$APP_NAME.app"
ln -s /Applications "$DMG_STAGE/Applications"
cp "$INSTALL_GUIDE_PATH" "$DMG_STAGE/INSTALL.txt"
# GitHub Actions 等虚拟化 macOS 环境中 Spotlight 偶发占用临时镜像导致 hdiutil 报 Resource busy，
# 短间隔重试可稳定避开瞬态争抢。
DMG_CREATED=0
for attempt in 1 2 3 4 5; do
  rm -f "$DIST_DIR/$DMG_NAME"
  if /usr/bin/hdiutil create \
    -volname "$APP_NAME" \
    -srcfolder "$DMG_STAGE" \
    -ov \
    -format UDZO \
    "$DIST_DIR/$DMG_NAME" >/dev/null; then
    DMG_CREATED=1
    break
  fi
  echo "警告: hdiutil create 第 ${attempt} 次失败，3 秒后重试…" >&2
  sleep 3
done
rm -rf "$DMG_STAGE"
if [ "$DMG_CREATED" -ne 1 ]; then
  echo "错误: hdiutil create 连续重试失败，无法生成 DMG" >&2
  exit 1
fi

if [ -n "$NOTARY_PROFILE" ] && [ "$SIGN_IDENTITY" != "-" ]; then
  # DMG 作为独立分发载体，必须先对其签名并提交公证，成功后才能装订凭据（仅公证内部 .app
  # 时 Apple 服务器上不存在该 DMG 的 ticket，直接对 DMG 执行 stapler 必然失败）。
  echo "签名并公证 DMG: $DMG_NAME…"
  codesign --force --timestamp --sign "$SIGN_IDENTITY" "$DIST_DIR/$DMG_NAME"
  if ! xcrun notarytool submit "$DIST_DIR/$DMG_NAME" --keychain-profile "$NOTARY_PROFILE" --wait; then
    echo "DMG 公证失败，尝试获取详细日志…" >&2
    DMG_SUBMISSION_ID=$(xcrun notarytool history --keychain-profile "$NOTARY_PROFILE" | awk '/id:/{print $2; exit}')
    [ -n "$DMG_SUBMISSION_ID" ] && xcrun notarytool log "$DMG_SUBMISSION_ID" --keychain-profile "$NOTARY_PROFILE" || true
    exit 1
  fi
  xcrun stapler staple "$DIST_DIR/$DMG_NAME"
fi

# 结构自检（不依赖签名/公证环境）：把刚打好的 ZIP 解开，确认主程序与内嵌动态库完整、
# 且若包内存在符号链接则无悬空链接。用 Info-ZIP `unzip` 而不是 `ditto -x` 解包，
# 让打包与校验走两套独立实现。
verify_zip_bundle() {
  local zip_path="$1"
  local check_dir
  check_dir=$(mktemp -d)
  /usr/bin/unzip -q "$zip_path" -d "$check_dir"
  if [ ! -x "$check_dir/$APP_NAME.app/Contents/MacOS/$APP_NAME" ]; then
    echo "错误: 最终 ZIP 中缺少可执行主程序: $APP_NAME.app/Contents/MacOS/$APP_NAME" >&2
    rm -rf "$check_dir"
    return 1
  fi
  if [ ! -s "$check_dir/$APP_NAME.app/$ORT_DYLIB_REL" ]; then
    echo "错误: 最终 ZIP 中缺少内嵌 ONNX Runtime 动态库: $APP_NAME.app/$ORT_DYLIB_REL" >&2
    rm -rf "$check_dir"
    return 1
  fi
  for rel in \
    "Contents/Info.plist" \
    "Contents/Resources/correction.md" \
    "Contents/Resources/assist.md" \
    "Contents/Resources/generate.md"; do
    if [ ! -s "$check_dir/$APP_NAME.app/$rel" ]; then
      echo "错误: 最终 ZIP 中缺少或为空的关键资源: $APP_NAME.app/$rel" >&2
      rm -rf "$check_dir"
      return 1
    fi
  done
  local link_count broken=0
  link_count=$(find "$check_dir" -type l | wc -l | tr -d ' ')
  while IFS= read -r link; do
    [ -e "$link" ] || { echo "  悬空符号链接: ${link#"$check_dir"/}" >&2; broken=1; }
  done < <(find "$check_dir" -type l)
  rm -rf "$check_dir"
  if [ "$broken" -ne 0 ]; then
    echo "错误: 最终 ZIP 中存在悬空符号链接" >&2
    return 1
  fi
  echo "ZIP 结构自检通过（主程序与 $(basename "$ORT_DYLIB_REL") 完整，$link_count 个符号链接无悬空）"
}

# VOICETYPER_SKIP_ZIP=1 可完全跳过 ZIP。打包失败只告警（DMG 已产出）；但打出来的 ZIP
# 结构自检不通过仍视为构建失败——那是会发出去的坏包。
if [ "${VOICETYPER_SKIP_ZIP:-0}" = "1" ]; then
  echo "已设置 VOICETYPER_SKIP_ZIP=1，跳过 ZIP 打包"
elif create_app_zip "$DIST_DIR/$ZIP_NAME"; then
  verify_zip_bundle "$DIST_DIR/$ZIP_NAME"
else
  rm -f "$DIST_DIR/$ZIP_NAME"
  echo "警告: ZIP 打包失败，本次只产出 DMG；可设置 VOICETYPER_SKIP_ZIP=1 跳过这一步" >&2
fi

echo ""
echo "构建完成:"
ls -lh "$DIST_DIR"
echo ""
echo "注意: 本次构建不包含语音模型（约 230MB），首次启动时应用会引导下载。"
echo "如需离线预置模型用于测试，参见 scripts/fetch_model.sh。"
if [ "$SIGN_IDENTITY" = "-" ]; then
  echo ""
  echo "当前为 ad-hoc 签名（默认）：每次更新都可能导致用户需要重新授权系统权限，"
  echo "且无法通过公证分发给其他用户直接双击打开。如需正式分发，参见 macos/DEVELOPMENT.md「签名与公证」。"
fi
