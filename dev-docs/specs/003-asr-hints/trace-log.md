# VoiceTyper · 校对效果诊断记录规格（`003-asr-hints` 附加规格）

[← `<asr_hints>` 主规格](design.md) · [Spec 索引](../README.md) · [macOS 架构总账](../../../macos/DESIGN.md) · [Windows 架构总账](../../../windows/DESIGN.md)

| 项 | 内容 |
| --- | --- |
| 隶属 | [003-asr-hints/design.md](design.md) 附加规格（Addendum） |
| 状态 | **3.6.3 已双端实施**（默认关闭，支持真实听写采集与 `eval_asr_hints.py` 离线统计/重放） |
| 适用平台 | macOS（Swift 6）与 Windows（.NET 10）双端同步 |
| 编号 | `TRACE-1`–`TRACE-6`，已定决策 `TRACE-D1`–`TRACE-D8` |

> 本规格涉及显式 opt-in 的本机文本落盘，所有隐私隔离、白名单与容错条款均为强制红线。

---

## 1. 目标与核心红线

主日志（OSLog / `app.log`）与 `DictationMetrics` 严守零文本红线。为支持真实场景下评估 `<asr_hints>` 收益、校准阈值 $\tau$ 与离线重放 Prompt，提供默认关闭的独立本机 JSONL 诊断记录器：

1. **严格默认关闭（Opt-in）**：`llm.trace_log` 默认 `false`；未勾选绝不建文件、不落盘文本。
2. **与主日志物理隔离**：仅写入独立 JSONL 文件，绝不写入 OSLog、`app.log` 或 `DictationMetrics`。
3. **严格白名单 + 不记录改写与回复**：绝不写入 API Key、`base_url`、词汇表原文、音频、`ctc_logits`、剪贴板或窗口标题；**改写与回复及生成任务绝不写入本日志**（`AS-D14`）。
4. **有界存储与一键清空**：单文件 5 MB × 最多 2 备份（总硬顶 15 MB），设置页提供目录直达与二次确认清空。
5. **零主流程阻塞**：后台异步/隔离写入；任何 I/O 失败仅向主日志记脱敏错误类型并冷却 60s，绝不影响上屏。

---

## 2. 已定决策（`TRACE-D1`–`TRACE-D8`）

| # | 决策 | 结论 |
| --- | --- | --- |
| TRACE-D1 | 日志载体 | 独立本机 JSONL 文件（`correction_trace.jsonl`），不混入主日志。 |
| TRACE-D2 | 配置字段 | `llm.trace_log: false` 与非必填 `llm.trace_log_path: ""`（缺省回落默认路径，无需迁移）。 |
| TRACE-D3 | 存储路径与安全 | macOS 默认 `/tmp/voice_typer/correction_trace.jsonl`（目录 `0700`、文件 `0600`，`lstat` / `O_NOFOLLOW` 校验非符号链接且属主 `getuid()`）；Windows 默认 `%TEMP%\VoiceTyper\correction_trace.jsonl`（非漫游私有临时目录）。 |
| TRACE-D4 | 滚动硬顶 | 单文件 **5 MB**，最多保留 `.1`/`.2` 两个备份，总上限 **15 MB**。 |
| TRACE-D5 | 覆盖范围 | 仅记录进入日常 LLM 校对的真实听写（`corrected` / `fell_back` / `skipped`）；**不记录**预览、空识别、<300ms 丢弃、Esc 取消、未开校对、测试校对及改写与回复。 |
| TRACE-D6 | 四段文本链 | 同条记录保留 `asr.raw_text`、`asr.replaced_text`、`llm.output_text`、`llm.final_text`。 |
| TRACE-D7 | Token 用量 | 容错解析 `usage.prompt_tokens`、`completion_tokens` 与 `prompt_tokens_details.cached_tokens`。 |
| TRACE-D8 | 入口与防遗忘 | 设置页「智能校对」内提供开关、路径输入、隐私提示与打开/清空按钮；生效期间菜单栏/托盘显示「智能校对（记录中）」。 |

---

## 3. 配置与设置页交互（`TRACE-1`）

```yaml
llm:
  enabled: false
  base_url: ""
  model: "gpt-4o-mini"
  temperature: 0.0
  max_tokens: 800
  timeout: 5.0
  trace_log: false
  trace_log_path: ""   # 留空用系统临时目录默认路径
```

- **路径规整**：去首尾空白，含 NUL/换行等控制符回落 `""` 并记 warning（不打印原串）；运行期展开 `~`（macOS）或环境变量（Windows），要求绝对路径（相对路径回落默认），若指向目录或以路径分隔符结尾则自动拼接 `correction_trace.jsonl`。
- **界面约束**：未勾选时仅占一行；勾选后展开路径、隐私说明与「在访达中显示 / 打开日志目录」「清空日志（二次确认）」；两字段随智能校对统一保存。macOS `SetupWindowController.contentHeight` 为 **`580pt`**（窗口支持缩放 `720×520`–`960×960`）；Windows 随 Fluent 2 设置页动态布局并适配高 DPI。

---

## 4. 存储、滚动与 Schema v1（`TRACE-2` / `TRACE-3`）

UTF-8 无 BOM 单行紧凑 JSON，末尾 `\n`；达 5 MB 滚动 `.2 ← .1 ← 主文件`（新建主文件重设 `0600`）；`clear()` 在同串行队列/锁内关闭句柄后删除主文件及 `.1`/`.2`。

```json
{
  "schema_version": 1,
  "ts": "2026-12-12T08:15:32.418+08:00",
  "session_id": "a3f1",
  "app_version": "3.6.9",
  "platform": "macos",
  "audio_sec": 6.4,
  "asr": {
    "language_setting": "auto",
    "decode_mode": "beam",
    "vocab_hits": 1,
    "asr_ms": 112,
    "decode_ms": 0.9,
    "raw_text": "这个接口需要保证密等性，用克劳德来检查一下",
    "replaced_text": "这个接口需要保证密等性，用Claude来检查一下"
  },
  "hints": {
    "margin_threshold": 1.15,
    "raw_count": 2,
    "active_count": 1,
    "dropped_by_vocab": 1,
    "items": [
      {
        "surface": "密等",
        "alternatives": ["幂等", "密度"],
        "best_margin": 0.62
      }
    ]
  },
  "llm": {
    "model": "gpt-4o-mini",
    "temperature": 0.0,
    "glossary_count": 12,
    "hints_sent": true,
    "result": "corrected",
    "fallback_reason": null,
    "thinking_param": "sent",
    "llm_ms": 640,
    "prompt_tokens": 512,
    "completion_tokens": 24,
    "cached_tokens": 448,
    "output_text": "这个接口需要保证幂等性，用 Claude 来检查一下。",
    "final_text": "这个接口需要保证幂等性，用 Claude 来检查一下。"
  }
}
```

- **白名单关键字段**：`schema_version`（`1`）、`session_id`（与 `DictationMetrics` 4 位 hex 一致）、`asr.*`（模式/命中/耗时/原始与替换后文本）、`hints.*`（`margin_threshold`、计数、发给 LLM 的 `items`）、`llm.*`（模型/温度/词表条数/`hints_sent`/结果与回落原因/`thinking_param`/耗时/Token 用量/`output_text`/`final_text`）。
- **严禁写入**：`api_key`、`Authorization`、`base_url`、词表原文、音频、`ctc_logits`、前台应用/窗口标题、剪贴板原文，以及任何改写与回复文本。

---

## 5. 调用链路、离线分析与验证（`TRACE-4`–`TRACE-6`）

- **调用链路**：仅当 `traceEnabled == true` 时，`LocalASRSession` 在日常校对路径构造轻量 `CorrectionTraceDraft`；校对收尾并完成 `OutputFormatter` 后，由 `VoiceTyperController` 组装 `CorrectionTraceRecord` 异步投递给 `CorrectionTraceLogger.append`。
- **配套离线分析（`macos/scripts/eval_asr_hints.py`）**：
  - `--from-trace <path> --mode trace-summary`：按 `best_margin` 分桶统计采纳率、Token 增量、前缀缓存命中率并导出 `replaced_text != output_text` 人工标注列表；
  - `--from-trace <path> --mode replay`：用新版 `correction.md` / 模型重放历史样本并输出逐条 diff。
- **测试与验证**：双端已落 `CorrectionTraceLoggerTests`、`AppConfigTests`/`ConfigParityTests`、`LLMCorrectorTests`（`TokenUsage`）、控制器采集隔离单测与 `DictationMetricsTests` 反射零 `String` 校验；真机重点核验默认不建文件、macOS `0700`/`0600` 权限、自定义路径切换、一键清空与主日志零文本隔离。
