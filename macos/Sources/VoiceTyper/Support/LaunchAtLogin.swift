import Foundation
import ServiceManagement

/// 开机自启的读写封装（菜单栏与设置页共用），基于 SMAppService.mainApp。
enum LaunchAtLogin {
    enum Status: Equatable {
        case enabled
        case requiresApproval
        case disabled
    }

    enum RegistrationError: LocalizedError {
        case translocatedOrDiskImage

        var errorDescription: String? {
            L("请先将 VoiceTyper 拖入「应用程序」文件夹后重新打开，再开启开机自启。")
        }
    }

    static var status: Status {
        switch SMAppService.mainApp.status {
        case .enabled: return .enabled
        case .requiresApproval: return .requiresApproval
        default: return .disabled
        }
    }

    static var isEnabled: Bool {
        status == .enabled
    }

    /// 是否正在从 DMG 挂载卷或 Gatekeeper App Translocation 临时路径运行。
    static var isRunningFromTranslocatedOrVolume: Bool {
        let path = Bundle.main.bundlePath
        return path.contains("/AppTranslocation/") || path.hasPrefix("/Volumes/")
    }

    static func setEnabled(_ enabled: Bool) throws {
        if enabled {
            if isRunningFromTranslocatedOrVolume {
                throw RegistrationError.translocatedOrDiskImage
            }
            try SMAppService.mainApp.register()
        } else {
            try SMAppService.mainApp.unregister()
        }
    }

    static func openSystemSettingsLoginItems() {
        SMAppService.openSystemSettingsLoginItems()
    }
}
