<div align="center">

<img src="design/icon-candidates/candidate-02-speech-drop.png" width="116" height="116" alt="VoiceTyper App Icon" />

# VoiceTyper

### One Hotkey, Three Ways: Dictate · Rewrite · Reply

**Local, offline desktop voice assistant for macOS & Windows** — audio never leaves your device, your input method stays untouched, and anywhere you can type or highlight text, you can speak.

[![Release](https://img.shields.io/github/v/release/oyasmi/voice-typer?style=flat-square)](https://github.com/oyasmi/voice-typer/releases)
[![License](https://img.shields.io/github/license/oyasmi/voice-typer?style=flat-square)](LICENSE)
![Platform](https://img.shields.io/badge/platform-macOS%20%7C%20Windows-blue?style=flat-square)
![ASR](https://img.shields.io/badge/ASR-100%25%20Local%20Offline-success?style=flat-square)

[简体中文](README.md) · **English**

[One Hotkey, Three Ways](#one-hotkey-three-ways) · [Highlights](#highlights) · [Download](#download) · [Privacy](#privacy) · [FAQ](#faq) · [Contributing](#contributing)

</div>

---

## One Hotkey, Three Ways

VoiceTyper lives quietly in your macOS menu bar or Windows system tray. **Remember just one hotkey** (<kbd>Fn</kbd> on macOS · Right <kbd>Ctrl</kbd> on Windows) — whether text is selected and what you say automatically pick the right mode:

| 🎙️ Dictate `Offline by default` | ✨ Rewrite `Optional AI` | 💬 Reply `Optional AI` |
| :---: | :---: | :---: |
| **Hold to speak, release to type** | **Select text, say the edit, release to rewrite** | **Select text, ask or respond, release for a reply** |
| With nothing selected, text lands right at your cursor.<br>Live preview with self-correction, auto punctuation & CJK–English spacing. | Translate, polish, change tone, continue, edit code, or speak new content.<br>**Replaces in place when editable** with single-step undo. | Answers your questions or replies for you (explain code, summarize, draft emails & chats).<br>**Original stays untouched** in a **result card** staged to your clipboard. |

> [!NOTE]
> **Everyday examples — just press and talk:**
> - **Instant dictation**: Click any chat, doc, or terminal, hold the hotkey, and speak → punctuated, cleanly spaced text drops right at your cursor.
> - **In-place edits**: Highlight a paragraph and say *"Translate to natural English"* or *"Make this more concise"* → replaced in place; press <kbd>⌘</kbd><kbd>Z</kbd> / <kbd>Ctrl</kbd>+<kbd>Z</kbd> for one-step undo.
> - **Ask on the spot**: Highlight code or an article and say *"What does this function do?"* or *"Summarize in 3 bullets"* → original text stays untouched; answer appears in a result card.
> - **Draft replies fast**: Highlight an email or message and say *"Politely decline and suggest Tuesday"* → matches the sender's language; press <kbd>⌘</kbd><kbd>V</kbd> / <kbd>Ctrl</kbd>+<kbd>V</kbd> to paste and auto-dismiss the card.

---

## Highlights

- **🔒 100% local, offline, and free**  
  Runs SenseVoice right on your machine. No account, no subscriptions, no usage caps, and works without internet access.
- **⌨️ Type anywhere without switching IMEs**  
  Never registers as a system input method — works seamlessly across chat apps, browsers, docs, IDEs, and terminals without disrupting your keyboard layout.
- **✍️ Live preview, polished output**  
  Streams real-time text in a lightweight overlay and fixes earlier homophones as context arrives; handles punctuation, spoken numbers, CJK–English spacing, and mixed Chinese, English, Cantonese, Japanese, and Korean.
- **📖 Custom vocabulary (on-device hotwords)**  
  Add names, brands, and technical jargon (with optional phonetic hints) in **Settings → Vocabulary** so local recognition favors your exact spellings.
- **🎧 Built for real desktop workflows**  
  Never steals focus; press <kbd>Esc</kbd> anytime to discard; avoids degrading Bluetooth headphone audio by using your built-in mic; supports **hold-to-talk** and **press-to-toggle**; keeps the last 20 transcripts in a dedicated history window.
- **🧠 Ready-to-use AI with strict safety ceilings**  
  **Rewrite & Reply** is enabled by default (with one-step AI provider setup right inside onboarding, plus optional **AI proofreading**) and works with any OpenAI-compatible endpoint (presets for OpenAI, DeepSeek, Qwen/DashScope, SiliconFlow, and keyless local Ollama). Without an AI model configured, offline dictation works with zero overhead while protecting active selections from accidental overwrites. Read-only, unconfirmed, or truncated outputs open in a result card (with one-click copy) and stage to your clipboard (auto-restoring your previous clipboard 30s after close).

---

## Download

| Platform | System Requirements | Default Hotkey | Downloads & Guides |
| --- | --- | --- | --- |
| **macOS** | Apple Silicon (M-series), macOS 14+ | <kbd>Fn</kbd> | [**Download DMG**](https://github.com/oyasmi/voice-typer/releases) · [macOS Guide](macos/README.en.md) · [Docs (zh-CN)](macos/docs/README.md) |
| **Windows** | Windows 10 (1809+) / 11, x64 or arm64<br>Requires [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) | Right <kbd>Ctrl</kbd> | [**Installer / Portable**](https://github.com/oyasmi/voice-typer/releases) · [Windows Guide](windows/README.en.md) · [Docs (zh-CN)](windows/docs/README.md) |

> [!TIP]
> **First-launch OS prompt (one-time only)**: Builds are not yet Apple-notarized or Windows code-signed. On macOS, open **System Settings → Privacy & Security** and click **Open Anyway**; on Windows, click **More info → Run anyway**.

### Quick Start

1. **Guided one-time setup**: Launch VoiceTyper and follow the five-step guide — grant permissions (Microphone, Input Monitoring, Accessibility on macOS; Microphone check on Windows), let the ~240 MB model download in the background while optionally connecting an AI provider (or skip to stay offline-only), and run a live test dictation inside the guide.
2. **Hold, speak, release**: Place your cursor anywhere, hold the hotkey, speak once the overlay appears, and release to insert (taps under 0.3s are ignored).
3. **Highlight to Rewrite or Reply**: Once an AI model is configured, highlight any text and press the same hotkey to rewrite in place or get a reply card (see [macOS Guide](macos/README.en.md) / [Windows Guide](windows/README.en.md)).

---

## Privacy

Spoken audio carries far more personal context than written text. **Local, on-device recognition is a foundational guarantee, not an afterthought:**

| Mode | Audio handling | What leaves your device | Local & security safeguards |
| --- | --- | --- | --- |
| **Dictate (default)** | Processed strictly in RAM — never saved or uploaded | **Nothing** (fully offline once the model is ready) | Zero transcript logging; recent history lives in RAM only; macOS skips password fields automatically |
| **AI proofreading (optional)** | Same — **audio is never sent** | Only recognized text, custom vocabulary & low-confidence hints | API keys encrypted in macOS Keychain / Windows DPAPI; point at local Ollama to stay 100% offline |
| **Rewrite & Reply (on by default once model configured)** | Same — **audio is never sent** | Only active selection & spoken instruction (no personal vocabulary) | Reads selection only on hotkey press (never polls in background); blocks password fields, protected clipboards & terminals; never logged |

> Update checks run only when you trigger them manually; optional local proofreading trace logs are off by default and never uploaded.

---

## FAQ

<details>
<summary><strong>Is VoiceTyper an input method (IME)? Will it affect normal typing?</strong></summary>

No. VoiceTyper never registers as a system IME or alters your keyboard layout — it simply inserts the finished text at your active cursor when you finish speaking.

</details>

<details>
<summary><strong>With Rewrite & Reply enabled, how does it decide between Dictate, Rewrite, and Reply?</strong></summary>

In the default **Share primary hotkey** mode, one hotkey handles all three through three layers:

1. **Selection decides Dictate vs. selection task**: Nothing selected → normal dictation; text selected → selection handling.
2. **What you say decides Rewrite vs. Reply**: Asking for a new version of the selected text (translate, polish, change tone, continue, or just say new content) → **Rewrite**; asking a question or drafting a response → **Reply**, keeping the original untouched.
3. **Editability is a hard ceiling for delivery**: Only confirmed **editable** text being **rewritten** is replaced in place (one-step undo). **Read-only** or **unconfirmed** text — and **all replies** — always appear in a result card and stage to the clipboard, never risking an unwanted overwrite.

Prefer separate hotkeys? Switch to a **dedicated hotkey** in Settings (with an optional advanced toggle to **Generate** content when nothing is selected).

</details>

<details>
<summary><strong>Why does it use a few hundred MB of RAM, and can I reduce it?</strong></summary>

By default, VoiceTyper preloads the speech model in memory (~500 MB measured on macOS) so recording starts with zero delay. If you dictate occasionally, disable launch preloading or enable **unload after inactivity** in Settings — the model will load on demand while you speak.

</details>

<details>
<summary><strong>Where might automatic text insertion not work?</strong></summary>

Almost anywhere you can paste works seamlessly. Password fields, some fullscreen games, remote desktop clients, and elevated (Run as Administrator) windows on Windows may block simulated input; in those cases, your transcript remains on the clipboard and in the recent history window.

</details>

<details>
<summary><strong>Can I add hotwords or swap out the speech model?</strong></summary>

- **Hotwords — yes**: Add names and terms in **Settings → Vocabulary**, processed entirely on-device (see [macOS Vocabulary](macos/README.en.md#custom-vocabulary) / [Windows Vocabulary](windows/README.en.md#custom-vocabulary)).
- **Model switching — no**: VoiceTyper focuses on making SenseVoice-Small fast, reliable, and well-calibrated rather than exposing uncalibrated model choices.

</details>

<details>
<summary><strong>How mature is the Windows version?</strong></summary>

**Ready for everyday dictation and Rewrite & Reply.** Built with a native system tray and Win11 Fluent 2 UI (auto-following light, dark, and high-contrast themes), it maintains feature parity with macOS and ships as both an installer and a portable ZIP.

Inference currently runs on CPU only, and a few platform behaviors differ from macOS (for example, Windows does not automatically skip password fields; see [Known Limitations](windows/README.en.md#known-limitations)). Feedback on arm64 devices and multi-monitor high-DPI scaling is welcome via [Issues](https://github.com/oyasmi/voice-typer/issues).

</details>

---

## Contributing

```text
voice-typer/
├── macos/           # macOS app: Swift 6 + AppKit/SwiftUI + ONNX Runtime (with macos/docs/ user guides)
├── windows/         # Windows app: .NET 10 + WinForms + ONNX Runtime (with windows/docs/ user guides)
└── dev-docs/        # Cross-platform developer docs: specs/, reviews/, verification/ & research/
```

Both platforms share the same state machine and ASR pipeline, verified for numerical parity against shared golden fixtures. Use the root `Makefile` for common tasks:

```bash
make          # Build for the current host OS (macOS or Windows)
make test     # Run automated tests for the current platform
make help     # List all build, test, and clean targets
```

- **User Guides**: [macOS Guide](macos/README.en.md) · [Windows Guide](windows/README.en.md) · [macOS Docs (zh-CN)](macos/docs/README.md) · [Windows Docs (zh-CN)](windows/docs/README.md)
- **Developer & Architecture Docs** *(primarily in Chinese)*: [dev-docs Hub](dev-docs/README.md) · [Specs](dev-docs/specs/README.md) · [macOS Dev](macos/DEVELOPMENT.md) ([DESIGN](macos/DESIGN.md) / [CHANGELOG](macos/CHANGELOG.md)) · [Windows Dev](windows/DEVELOPMENT.md) ([DESIGN](windows/DESIGN.md) / [CHANGELOG](windows/CHANGELOG.md))
- **Evaluations & Research**: [Shared hotkey intent & latency evaluation](dev-docs/specs/007-intent-and-responsiveness/acceptance.md) · [Fun-ASR-Nano evaluation & deferral](dev-docs/research/fun-asr-nano-evaluation.md)

Bug reports and feature ideas are welcome in [GitHub Issues](https://github.com/oyasmi/voice-typer/issues).

## Acknowledgements & License

- On-device speech recognition is built on [SenseVoice](https://github.com/FunAudioLLM/SenseVoice) and [ONNX Runtime](https://github.com/microsoft/onnxruntime).
- Licensed under the [Apache License 2.0](LICENSE). Third-party components remain subject to their respective licenses.
