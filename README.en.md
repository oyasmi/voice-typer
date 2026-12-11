<div align="center">

<img src="design/icon-candidates/candidate-02-speech-drop.png" width="128" height="128" alt="VoiceTyper App Icon" />

# VoiceTyper

**Hold a hotkey, speak, release — text lands right at your cursor.**

Local, offline desktop voice assistant for macOS & Windows · Audio never leaves your device · One hotkey, three ways: Dictate · Rewrite · Reply

[![Release](https://img.shields.io/github/v/release/oyasmi/voice-typer)](https://github.com/oyasmi/voice-typer/releases)
[![License](https://img.shields.io/github/license/oyasmi/voice-typer)](LICENSE)
![Platform](https://img.shields.io/badge/platform-macOS%20%7C%20Windows-blue)
![ASR](https://img.shields.io/badge/ASR-100%25%20Local%20Offline-success)

[简体中文](README.md) · **English**

[Download](#download) · [Features](#features) · [Quick Start](#quick-start) · [Privacy](#privacy) · [FAQ](#faq) · [Contributing](#contributing)

</div>

---

VoiceTyper lives quietly in your macOS menu bar or Windows system tray, built around one simple idea: **spoken words turn straight into clean, punctuated text**. With nothing selected, hold the hotkey and speak to dictate right at your cursor; turn on optional **Rewrite & Reply** and the **same hotkey** handles any text you highlight across any app — ask for a new version to **Rewrite** (translate, polish, change tone, continue, or just say the new content), or ask a question or state how to respond to **Reply** (answers your question, or replies for you). No web page to open, no audio to upload, and no replacing your system input method; **anywhere you can type or highlight text, you can speak**.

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
- **Optional AI proofreading and Rewrite & Reply**: Both off by default. Connect any OpenAI-compatible endpoint (built-in presets for OpenAI, DeepSeek, Qwen/DashScope, SiliconFlow, and local Ollama — point at a local model to stay 100% offline):
  - **Daily AI proofreading**: Cleans up homophones, stutters, and punctuation using your custom vocabulary and low-confidence acoustic alternatives without altering your meaning, with optional streaming progress preview.
  - **Rewrite & Reply** (works even when daily proofreading is off; shares your primary hotkey by default, or uses a dedicated hotkey; streaming preview is on by default):
    - **Rewrite**: Select text and say what you want to produce a new version — translate, polish, change tone, continue, reformat, edit code, or just say the new content — while preserving original indentation and line breaks.
    - **Reply**: Select text and ask or say how to respond — answers your question (explain code, spot issues, summarize) or replies for you (draft emails, chats, and comments, matching the sender's language by default); original text stays untouched even inside editable documents.
    - **Result delivery & safety**: Editable text being rewritten is replaced in place (with single-step <kbd>⌘</kbd><kbd>Z</kbd> / <kbd>Ctrl</kbd>+<kbd>Z</kbd> undo); read-only or unconfirmed text, and all replies, appear in a **result card** and are staged on your clipboard (auto-restoring your previous clipboard 30s after the card closes; pressing <kbd>⌘</kbd><kbd>V</kbd> / <kbd>Ctrl</kbd>+<kbd>V</kbd> pastes and dismisses the card automatically). If output is truncated for length, your original text is never overwritten — the generated text is preserved in a result card and staged on your clipboard; errors leave original text unchanged.

### One Hotkey, Three Ways: Dictate · Rewrite · Reply

| Mode | How to use | Result & delivery |
| --- | --- | --- |
| **Dictate** (offline by default) | With nothing selected, hold the hotkey and speak | Streams live preview with self-correction, auto punctuation & CJK–English spacing; text goes to the cursor |
| **Rewrite** (optional AI) | Select text and say what you want: translate, polish, change tone, continue, or just say the new content | Editable text is replaced in place (`⌘Z` / `Ctrl+Z` one-step undo); read-only or unconfirmed text appears in a result card and is copied |
| **Reply** (optional AI) | Select text and ask or say how to respond: answers your question, or replies for you | Original text stays unchanged; result appears in a result card and is copied (clipboard auto-restores 30s after close; `⌘V` / `Ctrl+V` pastes & closes card) |

## Quick Start

1. **One-time setup**: Launch VoiceTyper and follow the four-step setup guide — grant permissions (Microphone, Input Monitoring, and Accessibility on macOS; Microphone check on Windows), let the ~240 MB speech model download automatically in the background, and run a live test dictation right inside the guide.
2. **Hold and speak**: Click where you want text to appear, **hold your hotkey, and speak** while watching live feedback in the overlay.
3. **Release to insert**: Let go of the hotkey and punctuated text is typed at your cursor (taps shorter than 0.3s are ignored as accidental presses).
4. **Go further · Rewrite & Reply (optional)**: Configure a model and enable **Rewrite & Reply** in Settings, then select text anywhere and press the same hotkey — what you say decides between Rewrite and Reply; editable text is replaced in place when rewriting, while read-only or unconfirmed text and all replies appear in a result card staged to your clipboard (see [macOS Rewrite & Reply](macos/README.en.md#rewrite--reply-optional-off-by-default) and [Windows Rewrite & Reply](windows/README.en.md#rewrite--reply-optional-off-by-default)).

> For platform-specific hotkey presets, recent transcription history, and menu bar / tray shortcuts, check the [macOS User Guide](macos/README.en.md#everyday-use) and [Windows User Guide](windows/README.en.md#everyday-use).

## Privacy

Spoken audio carries far more personal context than final written text. **On-device recognition is VoiceTyper's foundational constraint, not an optional mode:**

- **Audio never leaves your computer**: Recordings are processed strictly in memory — never written to disk and never uploaded anywhere.
- **Works completely offline**: Once the speech model is downloaded on first launch, no internet connection is needed. Update checks happen only when you click them manually.
- **Zero transcript logging by default**: Standard diagnostic logs never contain recognized text or custom vocabulary entries; optional proofreading trace logs (off by default, for local quality evaluation) are saved only locally and never uploaded. Recent history lives in RAM only and vanishes when you quit.
- **Clear boundaries for AI proofreading & Rewrite & Reply**: Both features are off by default, and **audio is never transmitted**.
  - When daily proofreading is enabled, only the recognized text (along with your custom vocabulary and candidate alternatives for low-confidence segments) is sent to your configured endpoint.
  - When Rewrite & Reply is enabled, VoiceTyper reads the active selection **strictly on hotkey press** (never polling or reading the screen in the background), sends only the selected text and your spoken instruction (personal custom vocabulary is not forwarded), blocks macOS password fields, protected clipboards, and Windows terminals, and never writes selected text or Rewrite & Reply outputs into diagnostic or trace logs.
  - API keys (including an optional separate key slot for Rewrite & Reply) are stored encrypted in the macOS Keychain or Windows DPAPI. Point at a local LLM (Ollama / LM Studio) to keep the entire pipeline 100% offline.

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

### With Rewrite & Reply enabled, how does VoiceTyper decide between Dictate, Rewrite, and Reply?

In the default **Share primary hotkey** mode, you only need one hotkey — the decision follows three layers:

1. **Selection decides Dictate vs. selection task**: With nothing selected, pressing the hotkey dictates normally; when text is selected, VoiceTyper handles your selection.
2. **What you say decides Rewrite vs. Reply**: Asking for a new version of the selected text (translate, polish, change tone, continue, or just say the new content) triggers **Rewrite**; asking a question or stating how to respond (explain, summarize, or draft a reply) triggers **Reply**, leaving the original text untouched.
3. **Editability acts as a hard ceiling for result delivery**: Only confirmed **editable** text being **rewritten** is replaced in place (with one-step undo). **Read-only** or **unconfirmed** text — and **all replies** — always appear in a result card and are staged on your clipboard, never risking an unwanted overwrite.

If you prefer keeping dictation separate, switch to a **dedicated hotkey** in Settings (with an optional advanced toggle to **Generate** content when nothing is selected).

### How mature is the Windows version?

**The Windows version is ready for everyday dictation and Rewrite & Reply.** Built with a native system tray and a Win11 Fluent 2 Settings UI (automatically following Windows light/dark mode), it stays in feature parity with macOS across core capabilities (local offline recognition, live preview with self-correction, custom vocabulary, AI proofreading, Rewrite & Reply with result cards, tray quick toggles, and recent history recovery), and is distributed as both an installer and a portable ZIP.

Inference currently runs on CPU only, and a few system behaviors differ slightly from macOS (for example, Windows does not automatically skip password fields; see [Known Limitations](windows/README.en.md#known-limitations)). Feedback on arm64 devices and multi-monitor high-DPI scaling is always welcome — please [open an issue](https://github.com/oyasmi/voice-typer/issues) if anything behaves unexpectedly.

## Contributing

```text
voice-typer/
├── macos/           # Standalone macOS app: Swift + AppKit/SwiftUI + ONNX Runtime (with macos/docs/ user guides)
├── windows/         # Standalone Windows app: .NET 10 + WinForms + ONNX Runtime (with windows/docs/ user guides)
├── dev-docs/        # Cross-platform developer docs: chronological specs/, reviews/, verification/ & research/
└── client-server/   # Legacy client–server edition for Linux, Intel Macs & shared servers
```

Both desktop platforms share the same state-machine design and ASR pipeline, verified for numerical parity against shared golden fixtures. Use the root `Makefile` for common tasks:

```bash
make          # Build for the current host OS (macOS or Windows)
make test     # Run automated tests for the current platform
make help     # List all build, test, and clean targets
```

Developer & architecture docs (primarily in Chinese):

- **Developer Hub**: [dev-docs Overview](dev-docs/README.md) · [Specs](dev-docs/specs/README.md) · [Reviews](dev-docs/reviews/README.md) · [Verification](dev-docs/verification/README.md) · [Research](dev-docs/research/README.md)
- **macOS**: [User Docs (zh-CN)](macos/docs/README.md) · [Development](macos/DEVELOPMENT.md) · [Architecture & Design](macos/DESIGN.md) · [Changelog](macos/CHANGELOG.md)
- **Windows**: [User Docs (zh-CN)](windows/docs/README.md) · [Development](windows/DEVELOPMENT.md) · [Architecture & Design](windows/DESIGN.md) · [Changelog](windows/CHANGELOG.md)
- **Client–server**: [Overview](client-server/README.md) · [Protocol](client-server/PROTOCOL.md)
- **Model evaluation**: [Fun-ASR-Nano Evaluation & Deferral Notes](dev-docs/research/fun-asr-nano-evaluation.md)

Bug reports and feature ideas are welcome in [GitHub Issues](https://github.com/oyasmi/voice-typer/issues).

## Acknowledgements

On-device speech recognition is built on [SenseVoice](https://github.com/FunAudioLLM/SenseVoice) and [ONNX Runtime](https://github.com/microsoft/onnxruntime). Thank you to their authors and maintainers for making fast, accurate offline speech recognition practical on everyday computers.

## License

Licensed under the [Apache License 2.0](LICENSE). Third-party components (including the SenseVoice model and ONNX Runtime) remain subject to their respective licenses.
