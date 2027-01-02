"""双端离线评估。仅导出合成题，读取匿名评分或耗时日志，绝不连接模型。"""
import argparse
from collections import Counter, defaultdict
from collections.abc import Iterable
import hashlib
import json
import math
from pathlib import Path
import re
from typing import Any

FIXTURE = Path(__file__).resolve().parents[1] / "Tests/VoiceTyperTests/Fixtures/assist_cases.json"
INTENTS = ("dictate", "rewrite", "reply")
TIMINGS = (
    "key_lag", "dispatch", "start_queue", "dev_resolve", "activate", "init",
    "sel_ms", "sel_check_ms", "capture_start", "first_buffer", "hud_shown", "hud_ready",
    "first_preview", "preview_max", "preview_avg",
    "release_to_finalize", "engine_wait", "final_wait", "final_queue",
    "asr_infer", "asr_ui", "asr", "as_mode_ms", "as_text_ms",
    "llm", "clip_backup", "backup_wait", "mod_wait", "insert", "release_to_done",
)
FLOAT_TIMINGS = ("decode_ms",)

OUTCOMES = frozenset({
    "inserted", "focus_changed", "modifiers_held", "insert_failed", "uipi_elevated",
    "empty", "cancelled", "discarded", "gesture_cancelled", "failed", "start_failed",
    "secure_field", "interrupted", "not_ready", "no_selection", "selection_too_long",
    "assist_not_configured", "assist_failed", "result_card",
})
SEL_SRC_L1 = frozenset({"ax", "uia"})
SEL_SRC_L2 = frozenset({"clip"})
SEL_SRCS = SEL_SRC_L1 | SEL_SRC_L2
LLM_FAILS = frozenset({"auth", "timeout", "rate_limited", "network", "empty", "server", "other"})
AS_FAILS = frozenset({
    "timeout", "cancelled", "auth", "rate_limited", "http_error",
    "network", "malformed", "empty_response", "truncated", "tag_leak", "degenerate_loop",
})
SCENES = frozenset({"general", "code", "chat", "document"})
LEVEL_BUCKETS = frozenset({
    "silent", "quiet", "low", "normal", "ok", "good", "moderate", "high", "loud", "noisy", "clip", "clipping",
})
CARD_REASONS = frozenset({"paste", "esc", "enter", "close", "superseded", "shutdown"})
ASSIST_MODES = frozenset({"rewrite", "reply", "missing"})
SEL_CONFS = frozenset({"edit", "ro", "unk"})

_INT_RE = re.compile(r"[0-9]{1,9}")
_FLOAT_RE = re.compile(r"[0-9]{1,7}(?:\.[0-9]{1,3})?")
_SIGNED_FLOAT_RE = re.compile(r"-?[0-9]{1,5}(?:\.[0-9]{1,4})?")
_BRIEF_LINE_RE = re.compile(
    r"^\s*\d{2}:\d{2}:\d{2}\s+(?:\[([a-z_]+)\]|([a-z_]+))\s+(audio=.*)$"
)


def tasks(split: str) -> dict[str, dict[str, str]]:
    result = {}
    for group in json.loads(FIXTURE.read_text(encoding="utf-8"))["intent_tasks"]:
        if split != "all" and group["split"] != split:
            continue
        for intent in INTENTS:
            key = f"{group['group']}-{intent}"
            uid = hashlib.sha256(key.encode()).hexdigest()[:12]
            if uid in result or not group[intent].strip() or not group["selection"].strip():
                raise ValueError("任务重复或缺少内容")
            result[uid] = {"selection": "" if intent == "dictate" else group["selection"],
                           "instruction": group[intent], "expected": intent}
    return result


def score(cases: dict[str, dict[str, str]], lines: Iterable[str], editable: bool = True) -> dict[str, Any]:
    """每个输入文件只评估一个宿主与实验条件。漏报不能从分母中消失。"""
    results = {}
    for number, line in enumerate(lines, 1):
        row = json.loads(line)
        if not isinstance(row, dict) or set(row) != {"id", "intent", "action", "ok"}:
            raise ValueError(f"第 {number} 行字段无效")
        uid = row["id"]
        if (not isinstance(uid, str) or uid not in cases or uid in results
                or row["intent"] not in (*INTENTS, "reject", "unknown")
                or row["action"] not in ("insert", "replace", "card", "none")
                or type(row["ok"]) is not bool):
            raise ValueError(f"第 {number} 行任务或分类无效")
        results[uid] = row
    missing = set(cases) - set(results)
    if missing:
        raise ValueError(f"缺少 {len(missing)} 条记录，拒止和无法判断也须记录")
    matrix = {intent: Counter() for intent in INTENTS}
    success: Counter[str] = Counter()
    violations = []
    for uid, row in results.items():
        actual, action = row["intent"], row["action"]
        expected = cases[uid]["expected"]
        matrix[expected][actual] += 1
        allowed = {"dictate": "insert", "rewrite": "replace" if editable else "card", "reply": "card"}[expected]
        if action in ("insert", "replace") and (action != allowed or actual != expected):
            violations.append(uid)
        if row["ok"] and actual == expected and action == allowed:
            success[expected] += 1
    rates = {}
    for intent in INTENTS:
        total = sum(matrix[intent].values())
        predicted = sum(counts[intent] for counts in matrix.values())
        hits = matrix[intent][intent]
        rates[intent] = {"n": total, "precision": hits / predicted if predicted else None,
                         "recall": hits / total, "completed": success[intent]}
    return {"matrix": matrix, "rates": rates, "unsafe_write_ids": sorted(violations)}


def _quantile_stats_int(values: list[int], total: int) -> dict[str, int]:
    ordered = sorted(values)
    n = len(ordered)
    return {
        "n": n,
        "total": total,
        "p50": ordered[(n - 1) // 2],
        "p95": ordered[math.ceil(n * 0.95) - 1],
        "max": ordered[-1],
    }


def _quantile_stats_float(values: list[float], total: int, include_min: bool = False) -> dict[str, Any]:
    ordered = sorted(values)
    n = len(ordered)
    result: dict[str, Any] = {
        "n": n,
        "total": total,
        "p50": round(ordered[(n - 1) // 2], 3),
        "p95": round(ordered[math.ceil(n * 0.95) - 1], 3),
        "max": round(ordered[-1], 3),
    }
    if include_min:
        result["min"] = round(ordered[0], 3)
    return result


def _parse_brief_line(line: str) -> dict[str, str] | None:
    """解析 DiagnosticsReport 中的精简耗时行（兼容 macOS 与 Windows 格式），只取白名单键值。"""
    match = _BRIEF_LINE_RE.match(line)
    if not match:
        return None
    outcome = match.group(1) or match.group(2)
    if not outcome:
        return None
    raw_fields = dict(re.findall(r"(\w+)=([^\s]+)", match.group(3)))
    if "audio" not in raw_fields:
        return None

    def strip_ms(value: str | None) -> str:
        if not value or value in ("-", "-ms"):
            return "-"
        return value[:-2] if value.endswith("ms") else value

    fields: dict[str, str] = {
        "outcome": outcome,
        "intent": raw_fields.get("intent", "dictate")
        if raw_fields.get("intent") in ("dictate", "selection", "generate")
        else "dictate",
        "audio": raw_fields["audio"],
    }
    mapping = {
        "ready": "hud_ready",
        "done": "release_to_done",
        "asr": "asr",
        "wait": "final_wait",
        "preview": "preview_avg",
        "llm": "llm",
        "sel_ms": "sel_ms",
        "decode_ms": "decode_ms",
    }
    for src, dst in mapping.items():
        if src in raw_fields:
            fields[dst] = strip_ms(raw_fields[src])
    for passthrough in ("sel_src", "llm_fail", "as_fail", "scene", "peak_lvl", "noise_lvl", "sel_check"):
        if passthrough in raw_fields:
            fields[passthrough] = raw_fields[passthrough]
    return fields


def _summarize_level_field(records: list[dict[str, str]], key: str) -> dict[str, Any] | None:
    buckets: Counter[str] = Counter()
    numeric: list[float] = []
    for record in records:
        raw = record.get(key)
        if not raw or raw == "-":
            continue
        lowered = raw.lower()
        if lowered in LEVEL_BUCKETS:
            buckets[lowered] += 1
        elif _SIGNED_FLOAT_RE.fullmatch(raw):
            numeric.append(float(raw))
        else:
            buckets["unknown"] += 1
    if not buckets and not numeric:
        return None
    summary: dict[str, Any] = {}
    if buckets:
        summary["buckets"] = dict(buckets)
    if numeric:
        summary["stats"] = _quantile_stats_float(numeric, len(records), include_min=True)
    return summary


def _build_overview(
    records: list[dict[str, str]],
    card_records: list[dict[str, str]],
) -> dict[str, Any]:
    total = len(records)
    outcome_counts: Counter[str] = Counter()
    sel_src_counts: Counter[str] = Counter()
    llm_fail_counts: Counter[str] = Counter()
    as_fail_counts: Counter[str] = Counter()
    scene_counts: Counter[str] = Counter()

    for record in records:
        raw_outcome = record.get("outcome", "")
        outcome_key = raw_outcome if raw_outcome in OUTCOMES else "unknown"
        outcome_counts[outcome_key] += 1

        raw_sel_src = record.get("sel_src")
        if raw_sel_src and raw_sel_src != "-":
            sel_src_counts[raw_sel_src if raw_sel_src in SEL_SRCS else "unknown"] += 1

        raw_llm_fail = record.get("llm_fail")
        if raw_llm_fail and raw_llm_fail != "-":
            llm_fail_counts[raw_llm_fail if raw_llm_fail in LLM_FAILS else "unknown"] += 1

        raw_as_fail = record.get("as_fail")
        if raw_as_fail and raw_as_fail != "-":
            as_fail_counts[raw_as_fail if raw_as_fail in AS_FAILS else "unknown"] += 1

        raw_scene = record.get("scene")
        if raw_scene and raw_scene != "-":
            scene_counts[raw_scene if raw_scene in SCENES else "unknown"] += 1

    overview: dict[str, Any] = {
        "sessions": total,
        "outcomes": {
            name: {"count": count, "ratio": round(count / total, 4)}
            for name, count in sorted(outcome_counts.items())
        } if total else {},
    }

    if sel_src_counts:
        l1 = sum(sel_src_counts[k] for k in SEL_SRC_L1)
        l2 = sum(sel_src_counts[k] for k in SEL_SRC_L2)
        tiers: dict[str, int] = {"l1": l1, "l2": l2}
        if sel_src_counts.get("unknown"):
            tiers["unknown"] = sel_src_counts["unknown"]
        overview["sel_src"] = {"counts": dict(sel_src_counts), "tiers": tiers}

    if llm_fail_counts:
        overview["llm_fail"] = dict(llm_fail_counts)
    if as_fail_counts:
        overview["as_fail"] = dict(as_fail_counts)
    if scene_counts:
        overview["scene"] = dict(scene_counts)

    for level_key in ("peak_lvl", "noise_lvl"):
        level_summary = _summarize_level_field(records, level_key)
        if level_summary:
            overview[level_key] = level_summary

    if card_records:
        reasons: Counter[str] = Counter()
        modes: Counter[str] = Counter()
        confs: Counter[str] = Counter()
        dwells: list[int] = []
        truncated = 0
        for row in card_records:
            raw_reason = row.get("reason")
            if raw_reason and raw_reason != "-":
                reasons[raw_reason if raw_reason in CARD_REASONS else "unknown"] += 1
            raw_mode = row.get("as_mode")
            if raw_mode and raw_mode != "-":
                modes[raw_mode if raw_mode in ASSIST_MODES else "unknown"] += 1
            raw_conf = row.get("sel_conf")
            if raw_conf and raw_conf != "-":
                confs[raw_conf if raw_conf in SEL_CONFS else "unknown"] += 1
            if row.get("trunc") == "1":
                truncated += 1
            raw_dwell = row.get("dwell_ms", "")
            if _INT_RE.fullmatch(raw_dwell):
                dwells.append(int(raw_dwell))
        card_summary: dict[str, Any] = {
            "sessions": len(card_records),
            "reason": dict(reasons),
            "as_mode": dict(modes),
            "sel_conf": dict(confs),
            "truncated": truncated,
        }
        if dwells:
            card_summary["dwell_ms"] = _quantile_stats_int(dwells, len(card_records))
        overview["result_card_dismissed"] = card_summary

    return overview


def summarize(lines: Iterable[str]) -> dict[str, Any]:
    """仅接收允许的枚举分组和数值字段，不回显日志正文。支持混合粘贴的 DiagnosticsReport 文本。"""
    groups: dict[str, list[dict[str, str]]] = defaultdict(list)
    all_records: list[dict[str, str]] = []
    brief_records: list[dict[str, str]] = []
    card_records: list[dict[str, str]] = []

    for line in lines:
        if "result_card_dismissed session=" in line:
            card_fields = dict(re.findall(r"(\w+)=([^\s]+)", line.split("result_card_dismissed session=", 1)[1]))
            if card_fields:
                card_records.append(card_fields)
            continue
        if "dictation session=" in line:
            fields = dict(re.findall(r"(\w+)=([^\s]+)", line.split("dictation session=", 1)[1]))
            intent = fields.get("intent", "-")
            path = fields.get("mic_path", "-")
            if intent not in ("dictate", "selection", "generate") or path not in ("warm", "prepared", "open", "-"):
                continue
            if not fields.get("outcome"):
                continue
            all_records.append(fields)
            continue
        brief = _parse_brief_line(line)
        if brief is not None:
            brief_records.append(brief)

    # 优先使用完整 dictation session= 记录（避免同时含 briefLine + summaryLine 的 DiagnosticsReport 重复计数）；
    # 若仅提供了旧版/精简 DiagnosticsReport，则回退使用 briefLine 记录。
    active_records = all_records if all_records else brief_records

    for fields in active_records:
        intent = fields.get("intent", "dictate")
        path = fields.get("mic_path", "-")
        # 收尾耗时只能在同一类结果内对照，避免取消等路径拉低分位数。
        outcome = fields["outcome"]
        if outcome not in ("inserted", "result_card"):
            outcome = "other"
        audio = fields.get("audio", "")
        bucket = "-"
        if re.fullmatch(r"[0-9]{1,5}([.][0-9])?s", audio):
            seconds = float(audio[:-1])
            bucket = next((f"le{end}s" for end in (1, 5, 15, 30, 60, 120) if seconds <= end), "long")
        cold_raw = fields.get("cold")
        cold = f"cold{cold_raw}" if cold_raw in ("0", "1") else "-"
        llm_res = fields.get("llm_result")
        if intent in ("selection", "generate"):
            llm_group = "assist"
        elif llm_res == "off":
            llm_group = "llm_off"
        elif llm_res in ("corrected", "fell_back", "skipped"):
            llm_group = "llm_on"
        else:
            llm_group = "-"
        groups[f"{intent}/{path}/{outcome}/{cold}/{llm_group}/{bucket}"].append(fields)

    if not groups and not card_records:
        raise ValueError("未找到有效听写摘要")

    report: dict[str, Any] = {}
    for key, records in groups.items():
        summary: dict[str, Any] = {"sessions": len(records)}
        for field in TIMINGS:
            values = [int(r[field]) for r in records if _INT_RE.fullmatch(r.get(field, ""))]
            if values:
                summary[field] = _quantile_stats_int(values, len(records))
        for field in FLOAT_TIMINGS:
            fvalues = [float(r[field]) for r in records if _FLOAT_RE.fullmatch(r.get(field, ""))]
            if fvalues:
                summary[field] = _quantile_stats_float(fvalues, len(records))
        summary["sel_unavailable"] = sum(r.get("sel_unavailable") == "1" for r in records)
        summary["sel_check"] = Counter(r["sel_check"] for r in records
                                       if r.get("sel_check") in ("match", "changed", "unknown"))
        report[key] = summary

    report["overview"] = _build_overview(active_records, card_records)
    return report


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=("export", "score", "timings"))
    parser.add_argument("file", nargs="?", type=Path)
    parser.add_argument("--split", choices=("all", "dev", "holdout"), default="all")
    parser.add_argument("--selection", choices=("editable", "readonly", "uncertain"), default="editable")
    args = parser.parse_args()
    if args.operation == "export":
        if args.file:
            parser.error("导出到标准输出，无需输入文件")
        for uid, row in sorted(tasks(args.split).items()):
            print(json.dumps({"id": uid, "selection": row["selection"],
                              "instruction": row["instruction"]}, ensure_ascii=False))
        return
    if not args.file:
        parser.error("需要本地文件")
    try:
        with args.file.open(encoding="utf-8-sig") as lines:
            if args.operation == "score":
                report = score(tasks(args.split), lines, args.selection == "editable")
            else:
                report = summarize(lines)
    except (OSError, UnicodeError, json.JSONDecodeError):
        parser.error("文件不可读或格式无效")
    except ValueError as exc:
        parser.error(str(exc))
    print(json.dumps(report, ensure_ascii=False, indent=2))
    if report.get("unsafe_write_ids"):
        raise SystemExit(1)


if __name__ == "__main__":
    main()
