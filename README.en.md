<div align="center">

<img src="design/icon-candidates/candidate-02-speech-drop.png" width="128" height="128" alt="VoiceTyper App Icon" />

# VoiceTyper

**Hold a hotkey, speak, release — text lands right at your cursor.**

Local, offline voice typing & selection assistant for macOS & Windows · Audio never leaves your device · Dictate, rewrite, or interpret with one hotkey

[![Release](https://img.shields.io/github/v/release/oyasmi/voice-typer)](https://github.com/oyasmi/voice-typer/releases)
[![License](https://img.shields.io/github/license/oyasmi/voice-typer)](LICENSE)
![Platform](https://img.shields.io/badge/platform-macOS%20%7C%20Windows-blue)
![ASR](https://img.shields.io/badge/ASR-100%25%20Local%20Offline-success)

[简体中文](README.md) · **English**

[Download](#download) · [Features](#features) · [Quick Start](#quick-start) · [Privacy](#privacy) · [FAQ](#faq) · [Contributing](#contributing)

</div>

---

VoiceTyper lives quietly in your macOS menu bar or Windows system tray, built around one simple idea: **spoken words turn straight into clean, punctuated text**. Speak anywhere to dictate directly at your cursor; turn on optional **Selection Rewrite & Interpretation** and the **same hotkey** works on whatever text you highlight across any app — rewriting or replacing in place inside editable fields, or opening a clean reading card to explain, summarize, or draft replies for read-only text on web pages, PDFs, chats, and emails. No web page to open, no audio to upload, and no replacing your system input method; **anywhere you can type or highlight text, you can speak**.

## Download

| Platform | System Requirements | Default Hotkey | Downloads & Guides |
| --- | --- | --- | --- |
| **macOS** | Apple Silicon (M-series), macOS 14+ | <kbd>Fn</kbd> | [Download DMG](https://github.com/oyasmi/voice-typer/releases) · [macOS User Guide](macos/README.en.md) |
| **Windows** | Windows 10 (1809+) / 11, x64 or arm64<br>Requires [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) | Right <kbd>Ctrl</kbd> | [Installer / Portable](https://github.com/oyasmi/voice-typer/releases) · [Windows User Guide](windows/README.en.md) |
| **Linux / Intel Mac** | No standalone local app yet | — | Use the [client–server edition](client-server/README.md) |

> [!TIP]
> Builds are not yet Apple-notarized or Windows code-signed. On first launch, if the OS blocks the app: on macOS open **System Settings → Privacy & Security** and click **Open Anyway**; on Windows click **More info → Run anyway** (one-time only).

## Features

- **Type anywhere without switching IMEs**: Chat apps, browsers, docs, terminals, IDEs — text goes straight to your active cursor while your regular keyboard layout and input method stay untouched.
- **Live preview with self-correction**: A lightweight overlay streams your words as you speak and revises earlier homophones automatically as more context arrives.
- **Polished output out of the box**: Adds punctuation automatically, formats spoken numbers as digits, and inserts clean spacing between Chinese and English words (`我用 Python 写代码`).
- **100% local, offline, and free**: Powered on-device by SenseVoice. No account, no subscriptions, no usage caps, and works without internet access.
- **Multilingual & code-switching friendly**: Supports Chinese, English, Cantonese, Japanese, and Korean with automatic language detection — mix Chinese and English naturally without flipping switches.
- **Custom vocabulary (hotwords)**: Add names, product brands, and domain jargon (with optional phonetic hints) so on-device recognition favors your exact spellings.
- **Thoughtful everyday ergonomics**:
  - Never steals window focus; press <kbd>Esc</kbd> anytime to discard;
  - Uses your built-in microphone automatically when Bluetooth headphones are connected so music won't pause or drop into low-bitrate call audio;
  - Automatically skips password fields on macOS. Transcripts from cancelled or unsuccessful dictation can be recovered from recent history.
  - Supports both **hold-to-talk** and **press-to-toggle** for longer passages.
- **Optional AI proofreading, selection rewrite & read-only interpretation**: Both off by default. Connect any OpenAI-compatible endpoint (built-in presets for OpenAI, DeepSeek, Qwen/DashScope, SiliconFlow, and local Ollama — point at a local model to stay 100% offline):
  - **Daily AI proofreading**: Cleans up homophones, stutters, and punctuation using your custom vocabulary and low-confidence acoustic alternatives without altering your meaning, with optional streaming progress preview.
  - **Selection rewrite & read-only interpretation** (works even when daily proofreading is off; shares your primary hotkey by default, or uses a dedicated hotkey):
    - **Editable selection → Rewrite in place / direct spoken replacement**: Highlight text in a document, input box, or IDE and speak an instruction (translate, polish, summarize, adjust tone, refactor code) — or simply speak the replacement text directly. Replaces atomically while preserving original indentation and line breaks, supports single-step undo (<kbd>⌘</kbd><kbd>Z</kbd> / <kbd>Ctrl</kbd>+<kbd>Z</kbd>), and never touches your selection on failure.
    - **Read-only selection → Result card & reply drafting**: Highlight text on a webpage, PDF, incoming chat message, email, or terminal error and press the same hotkey to ask questions, summarize, or draft a reply (replies automatically match the sender's language). Never overwrites the page; displays the result in a comfortable dark reading card and stages it on your clipboard (auto-restoring your previous clipboard 30s after the card closes). Pressing <kbd>⌘</kbd><kbd>V</kbd> / <kbd>Ctrl</kbd>+<kbd>V</kbd> pastes and dismisses the card automatically. Controls whose editability cannot be verified also safely use the result card instead of risking a failed overwrite.

### One Hotkey, Three Workflows

| Mode | How to trigger | Outcome & safety |
| --- | --- | --- |
| **Voice Dictation** (ready out of the box, 100% local) | No text selected; hold hotkey and speak | Streams live preview with self-correction, auto punctuation & CJK–English spacing, typed at your cursor |
| **Selection Rewrite** (optional, requires LLM) | Highlight **editable** text; press the same hotkey and speak an instruction or replacement | Atomic in-place replacement preserving indentation/newlines, single-step `⌘Z` / `Ctrl+Z` undo; errors never alter your text |
| **Read-Only Interpretation & Reply** (optional, requires LLM) | Highlight **read-only** text (web / PDF / chat / email / error log); press the same hotkey to ask or dictate a reply intent | Opens a scrollable, selectable result card + stages on clipboard (auto-restores 30s after dismiss); `⌘V` / `Ctrl+V` pastes & closes card |

## Quick Start

1. **One-time setup**: Launch VoiceTyper and follow the four-step setup guide — grant permissions (Microphone, Input Monitoring, and Accessibility on macOS; Microphone check on Windows), let the ~240 MB speech model download automatically in the background, and run a live test dictation right inside the guide.
2. **Hold and speak**: Click where you want text to appear, **hold your hotkey, and speak** while watching live feedback in the overlay.
3. **Release to insert**: Let go of the hotkey and punctuated text is typed at your cursor (taps shorter than 0.3s are ignored as accidental presses).
4. **Go further · Rewrite or interpret selections (optional)**: Configure a model and enable **Voice Rewrite** in Settings, then highlight text anywhere and press the same hotkey — editable text is rewritten in place, while read-only text opens a reading card staged to your clipboard (see [macOS Rewrite & Interpretation](macos/README.en.md#voice-rewrite--interpretation-optional-off-by-default) and [Windows Rewrite & Interpretation](windows/README.en.md#voice-rewrite--interpretation-optional-off-by-default)).

> For platform-specific hotkey presets, recent transcription history, and menu bar / tray shortcuts, check the [macOS User Guide](macos/README.en.md#everyday-use) and [Windows User Guide](windows/README.en.md#everyday-use).

## Privacy

Spoken audio carries far more personal context than final written text. **On-device recognition is VoiceTyper's foundational constraint, not an optional mode:**

- **Audio never leaves your computer**: Recordings are processed strictly in memory — never written to disk and never uploaded anywhere.
- **Works completely offline**: Once the speech model is downloaded on first launch, no internet connection is needed. Update checks happen only when you click them manually.
- **Zero transcript logging by default**: Standard diagnostic logs never contain recognized text or custom vocabulary entries; optional proofreading trace logs (off by default, for local quality evaluation) are saved only locally and never uploaded. Recent history lives in RAM only and vanishes when you quit.
- **Clear boundaries for AI proofreading & rewrite**: Both features are off by default, and **audio is never transmitted**.
  - When daily proofreading is enabled, only the recognized text (along with your custom vocabulary and candidate alternatives for low-confidence segments) is sent to your configured endpoint.
  - When selection rewrite & interpretation is enabled, VoiceTyper reads the active selection **strictly on hotkey press** (never polling or reading the screen in the background), sends only the selected text and your spoken instruction (personal custom vocabulary is not forwarded), blocks macOS password fields, protected clipboards, and Windows terminals, and never writes selected text or rewrite results into diagnostic or trace logs.
  - API keys (including an optional separate rewrite key slot) are stored encrypted in the macOS Keychain or Windows DPAPI. Point at a local LLM (Ollama / LM Studio) to keep the entire pipeline 100% offline.

## FAQ

### Is VoiceTyper an input method (IME)?

No. VoiceTyper does not register as a system IME or alter how you type on your keyboard — it simply inserts the finished transcript at your active cursor when you finish speaking.

### Why does it use a few hundred MB of RAM, and can I reduce it?

By default, VoiceTyper keeps the speech model loaded in memory (~500 MB measured on macOS) so pressing the hotkey starts recording with zero delay. If you dictate only occasionally, disable preloading at launch or enable **unload after inactivity** in Settings — the model will load on demand while you speak.

### Where might automatic text insertion not work?

Almost anywhere you can paste works seamlessly. Password fields, certain fullscreen games, remote desktop clients, and elevated (Run as Administrator) windows on Windows may block simulated input; in those cases, your transcript stays on the clipboard and in recent history so you can paste manually.

### Can I add hotwords or swap out the speech model?

**Hotwords — yes**: Add frequently misrecognized names and terms in **Settings → Vocabulary**, processed entirely on-device (see the [macOS guide](macos/README.en.md#custom-vocabulary) and [Windows guide](windows/README.en.md#custom-vocabulary)).  
**Model switching — no**: The standalone desktop apps focus on making SenseVoice-Small fast and dependable out of the box rather than exposing uncalibrated model choices. If you need alternative models or remote GPU inference, use the [client–server edition](client-server/README.md).

### With Voice Rewrite enabled, how does VoiceTyper choose between dictating, rewriting, and interpreting?

In the default **Share primary hotkey** mode, you only need one hotkey: the moment you press it, VoiceTyper inspects the active selection. With **no selection**, it dictates normally. With an **editable selection** (documents, text inputs, code editors), it rewrites or replaces your selection in place. With a **read-only selection** (web articles, PDFs, incoming chat messages/emails, terminal output) or a control whose editability cannot be verified, it opens a reading card and stages the result on your clipboard without touching the original content. You can also switch to a **dedicated rewrite hotkey** in Settings (with an optional toggle to generate content from scratch when nothing is selected).

### How mature is the Windows version?

**The Windows version is ready for everyday dictation, selection rewrite, and read-only interpretation.** Built with a native system tray and a Win11 Fluent 2 Settings UI (automatically following Windows light/dark mode), it stays in feature parity with macOS across core capabilities (local offline recognition, live preview with self-correction, custom vocabulary, AI proofreading, selection rewrite & read-only result card, tray quick toggles, and recent history recovery), and is distributed as both an installer and a portable ZIP.

Inference currently runs on CPU only, and a few system behaviors differ slightly from macOS (for example, Windows does not automatically skip password fields; see [Known Limitations](windows/README.en.md#known-limitations)). Feedback on arm64 devices and multi-monitor high-DPI scaling is always welcome — please [open an issue](https://github.com/oyasmi/voice-typer/issues) if anything behaves unexpectedly.

## Contributing

```text
voice-typer/
├── macos/           # Standalone macOS app: Swift + AppKit/SwiftUI + ONNX Runtime
├── windows/         # Standalone Windows app: .NET 10 + WinForms + ONNX Runtime
└── client-server/   # Legacy client–server edition for Linux, Intel Macs & shared servers
```

Both desktop platforms share the same state-machine design and ASR pipeline, verified for numerical parity against shared golden fixtures. Use the root `Makefile` for common tasks:

```bash
make          # Build for the current host OS (macOS or Windows)
make test     # Run automated tests for the current platform
make help     # List all build, test, and clean targets
```

Developer & architecture docs (primarily in Chinese):

- **macOS**: [Development](macos/DEVELOPMENT.md) · [Architecture & Design](macos/DESIGN.md) · [Changelog](macos/CHANGELOG.md)
- **Windows**: [Development](windows/DEVELOPMENT.md) · [Architecture & Design](windows/DESIGN.md) · [Changelog](windows/CHANGELOG.md)
- **Client–server**: [Overview](client-server/README.md) · [Protocol](client-server/PROTOCOL.md)
- **Model evaluation**: [Fun-ASR-Nano Evaluation & Deferral Notes](FUN_ASR_NANO_EVALUATION.md)

Bug reports and feature ideas are welcome in [GitHub Issues](https://github.com/oyasmi/voice-typer/issues).

## Acknowledgements

On-device speech recognition is built on [SenseVoice](https://github.com/FunAudioLLM/SenseVoice) and [ONNX Runtime](https://github.com/microsoft/onnxruntime). Thank you to their authors and maintainers for making fast, accurate offline speech recognition practical on everyday computers.

## License

Licensed under the [Apache License 2.0](LICENSE). Third-party components (including the SenseVoice model and ONNX Runtime) remain subject to their respective licenses.
