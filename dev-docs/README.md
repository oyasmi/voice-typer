# VoiceTyper 项目开发文档

这里汇集维护 VoiceTyper（macOS + Windows 双端一体化桌面应用）源码、跨平台规格、代码评审、真机验证与技术调研所需的全部开发者资料。面向终端用户的安装与使用说明，请查阅 [macOS 用户文档](../macos/docs/README.md) 与 [Windows 用户文档](../windows/docs/README.md)。

## 工程规范与平台开发入口

| 文档 | 内容 |
| --- | --- |
| [工程规范与开发约定](../AGENTS.md) | 架构红线、跨平台同步契约、Spec 生命周期、常用命令与测试/交付口径 |
| [macOS 开发说明](../macos/DEVELOPMENT.md) | Xcode 工程生成、ORT 拉取、签名与公证、单元测试、配置字段与日志 |
| [macOS 架构总账](../macos/DESIGN.md) | macOS 模块与并发模型、识别契约、已知不修限制（§3）、决策记录（§4）与演进状态 |
| [Windows 开发说明](../windows/DEVELOPMENT.md) | .NET 10 构建、签名、交叉编译、非 Windows 测试变通法、配置与日志 |
| [Windows 架构总账](../windows/DESIGN.md) | Windows 模块与线程模型（§1）、红线不变量与回滚结论（§3）、决策记录（§4）与演进状态 |
| [意图与响应复测](./specs/007-intent-and-responsiveness/acceptance.md) | 120 条合成任务、离线评分、Windows 与 macOS 日志耗时分桶和实验边界 |
| [跨平台共享测试夹具](../macos/Tests/VoiceTyperTests/Fixtures/README.md) | 双端数值金标准与共享规则用例说明（Windows 通过 `Link` 同读） |

## 设计规格、评审与调研

| 分区 | 内容 |
| --- | --- |
| [功能设计规格（Specs）](./specs/README.md) | 按时间顺序编号（`001` 起）的跨平台权威设计规格 |
| [代码评审与复盘（Reviews）](./reviews/README.md) | [常驻稳定性与响应性能审查](./reviews/desktop-stability-performance.md)、[桌面体验审查与迭代路线图](./reviews/desktop-experience-roadmap.md)，以及 Windows 历轮评审遗留项、已否决方案与验证口径（修改 Windows 代码前必读） |
| [真机验证与测量（Verification）](./verification/README.md) | 双端手工验收清单（Windows 整体验收、「改写与回复」12 项流 + 15 类应用矩阵）、性能测量方法与证据口径 |
| [技术调研（Research）](./research/README.md) | 语音模型选型决策备忘、Windows 分发体积与 ReadyToRun 记录 |

## 如何判断当前行为（文档优先级）

遇到描述冲突时，按以下顺序裁决：

1. **当前源码与自动化测试**（含 `Fixtures/` 金标准与共享规则用例）
2. **现行权威 Spec（`dev-docs/specs/`）与用户文档（`README.md`、`macos/docs/`、`windows/docs/`）**
3. **平台架构总账（`macos/DESIGN.md`、`windows/DESIGN.md`）**
4. **评审记录（`dev-docs/reviews/`）与历史 git 提交**

> 跨平台规则与夹具变更必须**规格先行**：先更新对应 `dev-docs/specs/NNN-slug/design.md`，再同步修改双端实现与共享夹具。
