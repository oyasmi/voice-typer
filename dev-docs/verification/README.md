# 真机验证与性能测量

交付结论必须严格区分**静态代码审查、交叉编译、自动化测试、CI 与真机实测**（`AGENTS.md` 硬性要求）。本目录集中维护需要真实硬件、权限、麦克风、剪贴板、热键与多 DPI 环境才能完成的验证清单。

## 验证清单索引

| 文档 / 清单 | 平台 | 内容摘要 |
| --- | --- | --- |
| [Windows 真机验证清单与性能测量方法](./windows.md) | Windows（x64 / arm64） | 完整功能与权限验收、24h/72h 常驻稳定性、多 DPI、安装器矩阵与性能测量阈值 |
| [HUD 视觉与动效双端手工核验](../specs/004-hud-redesign/design.md#4-双端验证清单) | macOS + Windows | 紧凑胶囊三态形变、9 柱滚动声波、双背景材质对比、Win11 双圆角策略、无障碍减动画与高对比度 |
| [改写与回复双端真机验收清单](../specs/archive/005-assist-mode/modes-spec-3.6.8.md#122-手工验证真机双端) | macOS + Windows | 12 项核心流验收：原地替换 + 一步撤销、可编辑提问出卡片、只读翻译不拦回车、30 秒剪贴板恢复与粘贴自动关窗、配置/密钥向前迁移 |
| [改写与回复 15 类应用跨生态真机矩阵](../specs/archive/005-assist-mode/plan-phase1-3.md#phase-4双端真机验收矩阵与-prompt-实测调优人工验收阶段) | macOS + Windows | 覆盖原生编辑器、浏览器、Electron、VS Code、终端、PDF、微信/钉钉、密码管理器等 15 类应用的 L1/L2 探测与安全边界验证 |
| [自定义词汇离线参数校准](../../macos/DEVELOPMENT.md#热词离线评估调参用默认跳过) | macOS + Windows | 使用 `HotwordEvaluationTests` 对真实口述录音校准四档识别偏向参数 |

> 后续新增双端功能时，涉及硬件/系统交互的手工验证步骤可直接写在对应 `dev-docs/specs/NNN-slug/acceptance.md` 并在此登记。
