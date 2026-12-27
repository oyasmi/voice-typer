#!/usr/bin/env ruby
# frozen_string_literal: true

require 'fileutils'
require 'pathname'
require 'xcodeproj'

ROOT = File.expand_path('..', __dir__)
PROJECT_PATH = File.join(ROOT, 'VoiceTyper.xcodeproj')
TARGET_NAME = 'VoiceTyper'
PRODUCT_BUNDLE_IDENTIFIER = 'com.voicetyper.app'
YAMS_REPOSITORY_URL = 'https://github.com/jpsim/Yams.git'
YAMS_MINIMUM_VERSION = '6.2.1'
# ONNX Runtime 原生动态库与 C 头文件由 scripts/fetch_onnxruntime.sh 从微软官方 NuGet
# 1.24.2 包提取到 Vendor/onnxruntime/（不入库，与 Windows 端同版本同源），不再依赖
# 上游 microsoft/onnxruntime-swift-package-manager。
ORT_VERSION = '1.24.2'
ORT_DYLIB_NAME = "libonnxruntime.#{ORT_VERSION}.dylib"
ORT_DYLIB_REL_PATH = "Vendor/onnxruntime/lib/#{ORT_DYLIB_NAME}"
PACKAGE_RESOLVED_REL = 'project.xcworkspace/xcshareddata/swiftpm/Package.resolved'
package_resolved_path = File.join(PROJECT_PATH, PACKAGE_RESOLVED_REL)
saved_package_resolved = File.exist?(package_resolved_path) ? File.binread(package_resolved_path) : nil

FileUtils.rm_rf(PROJECT_PATH)

project = Xcodeproj::Project.new(PROJECT_PATH)
project.root_object.attributes['LastSwiftUpdateCheck'] = '2600'
project.root_object.attributes['LastUpgradeCheck'] = '2600'
project.root_object.development_region = 'zh-Hans'
project.root_object.known_regions = %w[zh-Hans en Base]
project.build_configuration_list.set_setting('SWIFT_VERSION', '6.0')
project.build_configuration_list.set_setting('MACOSX_DEPLOYMENT_TARGET', '14.0')
project.build_configuration_list.set_setting('MARKETING_VERSION', '3.7.2')
project.build_configuration_list.set_setting('CURRENT_PROJECT_VERSION', '30702')

app_target = project.new_target(:application, TARGET_NAME, :osx, '14.0')
app_target.product_name = TARGET_NAME

yams_package = project.new(Xcodeproj::Project::Object::XCRemoteSwiftPackageReference)
yams_package.repositoryURL = YAMS_REPOSITORY_URL
yams_package.requirement = {
  'kind' => 'upToNextMajorVersion',
  'minimumVersion' => YAMS_MINIMUM_VERSION,
}
project.root_object.package_references << yams_package

yams_product = project.new(Xcodeproj::Project::Object::XCSwiftPackageProductDependency)
yams_product.package = yams_package
yams_product.product_name = 'Yams'
app_target.package_product_dependencies << yams_product

app_target.build_configurations.each do |config|
  settings = config.build_settings
  settings['PRODUCT_NAME'] = TARGET_NAME
  settings['PRODUCT_BUNDLE_IDENTIFIER'] = PRODUCT_BUNDLE_IDENTIFIER
  settings['INFOPLIST_FILE'] = 'Resources/Info.plist'
  settings['GENERATE_INFOPLIST_FILE'] = 'NO'
  settings['CODE_SIGN_STYLE'] = 'Automatic'
  settings['SWIFT_VERSION'] = '6.0'
  settings['MACOSX_DEPLOYMENT_TARGET'] = '14.0'
  settings['MARKETING_VERSION'] = '3.7.2'
  settings['CURRENT_PROJECT_VERSION'] = '30702'
  # 强化运行时是被 notarytool 公证接受的前提条件（见 macos/DEVELOPMENT.md「签名与公证」）。
  # 与是否使用 Developer ID 签名无关：即使沿用默认的 ad-hoc 本机签名，Xcode 也允许打开
  # 这个开关，只是 ad-hoc 产物本来就无法通过公证——打开它不影响本机开发/测试流程。
  settings['ENABLE_HARDENED_RUNTIME'] = 'YES'
  settings['CODE_SIGN_ENTITLEMENTS'] = 'Resources/VoiceTyper.entitlements'
  # 只出 arm64：见 macos/DESIGN.md 决策记录 D2。
  settings['ARCHS'] = 'arm64'
  settings['ONLY_ACTIVE_ARCH'] = 'NO'
  settings['LD_RUNPATH_SEARCH_PATHS'] = ['$(inherited)', '@executable_path/../Frameworks']
  settings['SWIFT_OBJC_BRIDGING_HEADER'] = 'Sources/VoiceTyper/VoiceTyper-Bridging-Header.h'
  settings['HEADER_SEARCH_PATHS'] = ['$(inherited)', '$(SRCROOT)/Vendor/onnxruntime/include']
  settings['LIBRARY_SEARCH_PATHS'] = ['$(inherited)', '$(SRCROOT)/Vendor/onnxruntime/lib']
  settings['OTHER_LDFLAGS'] = ['$(inherited)', "-lonnxruntime.#{ORT_VERSION}"]
  settings['SWIFT_EMIT_LOC_STRINGS'] = 'NO'
  settings['ASSETCATALOG_COMPILER_GENERATE_SWIFT_ASSET_SYMBOL_EXTENSIONS'] = 'NO'

  if config.name == 'Debug'
    settings['SWIFT_OPTIMIZATION_LEVEL'] = '-Onone'
  else
    settings['SWIFT_OPTIMIZATION_LEVEL'] = '-O'
  end
end

main_group = project.main_group
source_root_group = main_group.find_subpath('Sources', true)
source_app_group = source_root_group.find_subpath('VoiceTyper', true)
resources_group = main_group.find_subpath('Resources', true)

Dir.glob(File.join(ROOT, 'Sources/VoiceTyper/**/*.swift')).sort.each do |absolute_path|
  relative_path = Pathname.new(absolute_path).relative_path_from(Pathname.new(ROOT)).to_s
  subpath = relative_path.sub(%r{\ASources/VoiceTyper/?}, '')
  components = subpath.split('/')
  file_name = components.pop

  current_group = source_app_group
  components.each do |component|
    current_group = current_group.find_subpath(component, true)
  end

  file_ref = current_group.files.find { |ref| ref.path == file_name }
  file_ref ||= current_group.new_file(relative_path)
  app_target.add_file_references([file_ref], '-')
end

bridging_header_ref = source_app_group.new_file('Sources/VoiceTyper/VoiceTyper-Bridging-Header.h')
bridging_header_ref.last_known_file_type = 'sourcecode.c.h'

ort_dylib_ref = project.frameworks_group.new_file(ORT_DYLIB_REL_PATH, :project)
ort_dylib_ref.name = ORT_DYLIB_NAME
ort_dylib_ref.last_known_file_type = 'compiled.mach-o.dylib'

embed_frameworks_phase = app_target.new_copy_files_build_phase('Embed Frameworks')
embed_frameworks_phase.dst_subfolder_spec = '10'
embed_frameworks_phase.dst_path = ''
ort_embed_file = embed_frameworks_phase.add_file_reference(ort_dylib_ref)
ort_embed_file.settings = { 'ATTRIBUTES' => ['CodeSignOnCopy'] }

info_plist_ref = resources_group.new_file('Resources/Info.plist')
info_plist_ref.include_in_index = '0'

# 与 Info.plist 同理：entitlements 只通过 CODE_SIGN_ENTITLEMENTS 构建设置在签名期被
# codesign 读取，不应该被拷进 Contents/Resources 里。
entitlements_ref = resources_group.new_file('Resources/VoiceTyper.entitlements')
entitlements_ref.include_in_index = '0'

Dir.glob(File.join(ROOT, 'Resources/*')).sort.each do |absolute_path|
  next if File.directory?(absolute_path)

  relative_path = Pathname.new(absolute_path).relative_path_from(Pathname.new(ROOT)).to_s
  next if %w[Resources/Info.plist Resources/VoiceTyper.entitlements].include?(relative_path)

  file_name = File.basename(relative_path)
  file_ref = resources_group.files.find { |ref| ref.path == file_name }
  file_ref ||= resources_group.new_file(relative_path)
  app_target.resources_build_phase.add_file_reference(file_ref, true)
end

strings_by_name = Hash.new { |hash, key| hash[key] = [] }
Dir.glob(File.join(ROOT, 'Resources/*.lproj/*.strings')).sort.each do |absolute_path|
  lang = File.basename(File.dirname(absolute_path), '.lproj')
  file_name = File.basename(absolute_path)
  strings_by_name[file_name] << [lang, absolute_path]
end

strings_by_name.sort.each do |file_name, variants|
  variant_group = resources_group.new_variant_group(file_name)
  variants.each do |lang, absolute_path|
    relative_path = Pathname.new(absolute_path).relative_path_from(Pathname.new(ROOT)).to_s
    file_ref = variant_group.new_file(relative_path)
    file_ref.name = lang
  end
  app_target.resources_build_phase.add_file_reference(variant_group, true)
end

test_target = project.new_target(:unit_test_bundle, 'VoiceTyperTests', :osx, '14.0')
test_target.add_dependency(app_target)
# 不额外链接 onnxruntime：测试宿主是 VoiceTyper.app（BUNDLE_LOADER/TEST_HOST），
# 运行时直接复用宿主已加载的符号；重复链接会触发 "linked as a static library
# by both targets" 报错。

test_target.build_configurations.each do |config|
  settings = config.build_settings
  settings['PRODUCT_BUNDLE_IDENTIFIER'] = 'com.voicetyper.app.tests'
  settings['SWIFT_VERSION'] = '6.0'
  settings['MACOSX_DEPLOYMENT_TARGET'] = '14.0'
  settings['ARCHS'] = 'arm64'
  settings['ONLY_ACTIVE_ARCH'] = 'YES'
  settings['GENERATE_INFOPLIST_FILE'] = 'YES'
  settings['CODE_SIGN_STYLE'] = 'Automatic'
  settings['BUNDLE_LOADER'] = '$(TEST_HOST)'
  settings['TEST_HOST'] = "$(BUILT_PRODUCTS_DIR)/#{TARGET_NAME}.app/Contents/MacOS/#{TARGET_NAME}"
  settings['HEADER_SEARCH_PATHS'] = ['$(inherited)', '$(SRCROOT)/Vendor/onnxruntime/include']
end

tests_root_group = main_group.find_subpath('Tests', true)
tests_group = tests_root_group.find_subpath('VoiceTyperTests', true)
fixtures_group = tests_group.find_subpath('Fixtures', true)

Dir.glob(File.join(ROOT, 'Tests/VoiceTyperTests/*.swift')).sort.each do |absolute_path|
  relative_path = Pathname.new(absolute_path).relative_path_from(Pathname.new(ROOT)).to_s
  file_name = File.basename(relative_path)
  file_ref = tests_group.files.find { |ref| ref.path == file_name }
  file_ref ||= tests_group.new_file(relative_path)
  test_target.add_file_references([file_ref], '-')
end

FIXTURE_EXTENSIONS = %w[.f32 .json .txt .wav].freeze

Dir.glob(File.join(ROOT, 'Tests/VoiceTyperTests/Fixtures/*'))
   .select { |path| FIXTURE_EXTENSIONS.include?(File.extname(path)) }
   .sort.each do |absolute_path|
  relative_path = Pathname.new(absolute_path).relative_path_from(Pathname.new(ROOT)).to_s
  file_name = File.basename(relative_path)
  file_ref = fixtures_group.files.find { |ref| ref.path == file_name }
  file_ref ||= fixtures_group.new_file(relative_path)
  test_target.resources_build_phase.add_file_reference(file_ref, true)
end

project.save

# 显式保存共享 scheme，确保干净的 CI 环境（未打开过 Xcode GUI）也能通过
# `xcodebuild -scheme VoiceTyper test/build` 正确发现应用与测试 target。
scheme = Xcodeproj::XCScheme.new
scheme.add_build_target(app_target)
scheme.add_test_target(test_target)
scheme.set_launch_target(app_target)
scheme.save_as(PROJECT_PATH, TARGET_NAME, true)

if saved_package_resolved
  FileUtils.mkdir_p(File.dirname(package_resolved_path))
  File.binwrite(package_resolved_path, saved_package_resolved)
end

puts "Generated #{PROJECT_PATH}"
