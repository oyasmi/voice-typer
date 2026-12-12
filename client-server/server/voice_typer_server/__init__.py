"""
VoiceTyper 服务端包
"""

__version__ = "1.5.1"

#: 产出最终文本的离线模型默认值。SenseVoice-Small 自带标点与 ITN，
#: 无需外挂 ct-punc，详见 recognizer.SenseVoiceRecognizer。
DEFAULT_OFFLINE_MODEL = "sensevoice-small"

#: 双模型流式模式（--offline-model paraformer-zh）下用于 partial 预览的默认流式模型。
#: 默认的 SenseVoice 单模型流式模式不加载此模型，直接复用 SenseVoice 做 15s 滑窗预览。
DEFAULT_STREAMING_MODEL = "paraformer-zh-streaming"
