#!/usr/bin/env python3
"""生成 macos/Tests/VoiceTyperTests/Fixtures 下的金标准测试数据。

用独立的 Python + funasr-onnx 识别链路（WavFrontend + OrtInferSession）在同一份
输入音频上跑出参考结果，macOS / Windows 两侧测试据此比对：
- FbankParityTests: fbank / LFR+CMVN 特征逐帧比对（阈值 1e-3）
- EndToEndRecognitionTests: 完整识别文本编辑距离比对

依赖 Python 环境安装 funasr-onnx / onnxruntime / numpy / soundfile，且本机已下载
iic/SenseVoiceSmall-onnx 模型到 ModelScope 缓存目录。用法：

    python3 macos/scripts/dump_reference_fixtures.py
"""
import importlib
import importlib.machinery
import json
import re
import sys
import types
from pathlib import Path
from typing import List

import numpy as np
import soundfile as sf

FIXTURES_DIR = Path(__file__).resolve().parent.parent / "Tests" / "VoiceTyperTests" / "Fixtures"
MODEL_DIR = Path.home() / ".cache/modelscope/hub/models/iic/SenseVoiceSmall-onnx"

_RICH_TAG_RE = re.compile(r"<\|[^|]*\|>")
_CJK = r"　-〿㐀-䶿一-鿿＀-￯"
_SPACE_AFTER_CJK_RE = re.compile(rf"(?<=[{_CJK}])\s+(?=[0-9A-Za-z])")
_SPACE_BEFORE_CJK_RE = re.compile(rf"(?<=[0-9A-Za-z])\s+(?=[{_CJK}])")
_SUBSTANTIVE_RE = re.compile(r"[0-9A-Za-z一-鿿぀-ヿ가-힯]")

_LID_AUTO = 0
_TEXTNORM_WITH_ITN = 14


def _bypass_load(submodule: str) -> object:
    """绕过 funasr_onnx 包级 import 里的 torch 依赖，直接加载指定子模块。"""
    pkg = "funasr_onnx"
    if pkg not in sys.modules:
        spec = importlib.machinery.PathFinder.find_spec(pkg, sys.path)
        if spec is None or spec.submodule_search_locations is None:
            raise ImportError("未找到 funasr_onnx 包，请先 pip install funasr-onnx")
        package = types.ModuleType(pkg)
        package.__path__ = list(spec.submodule_search_locations)
        package.__spec__ = spec
        sys.modules[pkg] = package
    return importlib.import_module(submodule)


def _load_tokens(model_dir: Path) -> List[str]:
    json_path = model_dir / "tokens.json"
    if json_path.exists():
        return json.loads(json_path.read_text(encoding="utf-8"))
    txt_path = model_dir / "tokens.txt"
    if txt_path.exists():
        return [
            line.rsplit("\t", 1)[0]
            for line in txt_path.read_text(encoding="utf-8").splitlines()
            if line
        ]
    raise FileNotFoundError(f"未找到 SenseVoice 词表(tokens.json/tokens.txt): {model_dir}")


def _postprocess(raw: str) -> str:
    text = raw.replace("▁", " ")
    text = _RICH_TAG_RE.sub("", text)
    text = re.sub(r"\s+", " ", text).strip()
    text = _SPACE_AFTER_CJK_RE.sub("", text)
    text = _SPACE_BEFORE_CJK_RE.sub("", text)
    return text if _SUBSTANTIVE_RE.search(text) else ""


def _build_frontend(model_dir: Path):
    utils_mod = _bypass_load("funasr_onnx.utils.utils")
    frontend_mod = _bypass_load("funasr_onnx.utils.frontend")
    config = utils_mod.read_yaml(str(model_dir / "config.yaml"))
    frontend_conf = dict(config["frontend_conf"])
    frontend_conf["cmvn_file"] = str(model_dir / "am.mvn")
    frontend_conf["dither"] = 0.0
    return utils_mod, frontend_mod.WavFrontend(**frontend_conf)


def dump_fbank_parity() -> None:
    rng = np.random.default_rng(42)
    # 0.63s（61 fbank 帧）使 framesLFR=ceil(61/6)=11，最后一帧走 applyLFR 尾帧补齐分支。
    t = np.arange(int(0.63 * 16000)) / 16000
    sig = (
        0.3 * np.sin(2 * np.pi * 220 * t)
        + 0.15 * np.sin(2 * np.pi * 880 * t)
        + 0.02 * rng.standard_normal(len(t))
    ).astype(np.float32)
    sig.tofile(FIXTURES_DIR / "fbank_input.f32")

    _, frontend = _build_frontend(MODEL_DIR)

    feat, _ = frontend.fbank(sig)
    feat.astype(np.float32).tofile(FIXTURES_DIR / "fbank_reference.f32")

    feat2, _ = frontend.lfr_cmvn(feat)
    feat2.astype(np.float32).tofile(FIXTURES_DIR / "lfrcmvn_reference.f32")

    shapes = {
        "n_samples": len(sig),
        "fbank_frames": int(feat.shape[0]),
        "fbank_dim": int(feat.shape[1]),
        "lfr_frames": int(feat2.shape[0]),
        "lfr_dim": int(feat2.shape[1]),
    }
    (FIXTURES_DIR / "fbank_parity_shapes.json").write_text(json.dumps(shapes, indent=2))
    print("fbank parity fixtures:", shapes)


def dump_end_to_end_reference() -> None:
    wav_path = FIXTURES_DIR / "speech_zh_en_mixed.wav"
    sig, samplerate = sf.read(str(wav_path), dtype="float32")
    assert samplerate == 16000, f"期望 16kHz，实际 {samplerate}"

    utils_mod, frontend = _build_frontend(MODEL_DIR)
    onnx_file = MODEL_DIR / ("model_quant.onnx" if (MODEL_DIR / "model_quant.onnx").exists() else "model.onnx")
    tokens = _load_tokens(MODEL_DIR)
    session = utils_mod.OrtInferSession(str(onnx_file), "-1", intra_op_num_threads=4)

    feat, _ = frontend.fbank(sig.astype(np.float32))
    feat, feat_len = frontend.lfr_cmvn(feat)
    ctc_logits, encoder_out_lens = session([
        feat[None, :, :].astype(np.float32),
        np.array([int(feat_len)], dtype=np.int32),
        np.array([_LID_AUTO], dtype=np.int32),
        np.array([_TEXTNORM_WITH_ITN], dtype=np.int32),
    ])

    valid = int(encoder_out_lens[0])
    ids = ctc_logits[0, :valid, :].argmax(axis=-1)
    if len(ids) == 0:
        text = ""
    else:
        ids = ids[np.concatenate(([True], ids[1:] != ids[:-1]))]
        ids = ids[ids != 0]
        text = _postprocess("".join(tokens[i] for i in ids))

    (FIXTURES_DIR / "speech_zh_en_mixed.reference.txt").write_text(text, encoding="utf-8")
    print("end-to-end reference text:", repr(text))


if __name__ == "__main__":
    FIXTURES_DIR.mkdir(parents=True, exist_ok=True)
    dump_fbank_parity()
    dump_end_to_end_reference()
