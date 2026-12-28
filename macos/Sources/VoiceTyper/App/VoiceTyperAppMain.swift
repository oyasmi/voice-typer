import AppKit

@main
enum VoiceTyperAppMain {
    @MainActor
    static func main() {
        // 测试宿主隔离：hosted unit test 会在英文 CI 或英文配置本机启动此宿主，
        // 若执行 bootstrap 会按系统首选语言或镜像切到英文，影响断言中文默认文案的单测。
        let env = ProcessInfo.processInfo.environment
        let isRunningTests = NSClassFromString("XCTestCase") != nil
            || env["XCTestConfigurationFilePath"] != nil
            || env["XCTestSessionIdentifier"] != nil
        if !isRunningTests {
            // 菜单栏与主菜单在 AppDelegate 构造时就已经带着文案生成，语言必须在这之前定下来。
            L10n.bootstrap()
        }
        let app = NSApplication.shared
        let delegate = AppDelegate()
        app.delegate = delegate
        app.setActivationPolicy(.accessory)
        // 没有主菜单时，设置窗口里的文本字段无法响应 Cmd+V/C/X/A（见 MainMenuBuilder 注释）。
        app.mainMenu = MainMenuBuilder.build()
        withExtendedLifetime(delegate) {
            app.run()
        }
    }
}
