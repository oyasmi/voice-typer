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
TIMINGS = ("dispatch", "sel_ms", "sel_check_ms", "capture_start", "first_buffer", "hud_shown", "hud_ready",
           "first_preview", "release_to_finalize", "engine_wait", "final_wait", "final_queue",
           "asr_infer", "asr_ui", "asr", "as_mode_ms", "as_text_ms",
           "llm", "clip_backup", "backup_wait", "mod_wait", "insert", "release_to_done")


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


def summarize(lines: Iterable[str]) -> dict[str, Any]:
    """仅接收允许的枚举分组和数值字段，不回显日志正文。"""
    groups: dict[str, list[dict[str, str]]] = defaultdict(list)
    for line in lines:
        if "dictation session=" not in line:
            continue
        fields = dict(re.findall(r"(\w+)=([^\s]+)", line.split("dictation session=", 1)[1]))
        intent = fields.get("intent", "-")
        path = fields.get("mic_path", "-")
        if intent not in ("dictate", "selection", "generate") or path not in ("warm", "prepared", "open", "-"):
            continue
        if not fields.get("outcome"):
            continue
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
    if not groups:
        raise ValueError("未找到有效听写摘要")
    report = {}
    for key, records in groups.items():
        summary: dict[str, Any] = {"sessions": len(records)}
        for field in TIMINGS:
            values = sorted(int(r[field]) for r in records if re.fullmatch(r"[0-9]{1,9}", r.get(field, "")))
            n = len(values)
            if n:
                summary[field] = {"n": n, "total": len(records), "p50": values[(n - 1) // 2],
                                  "p95": values[math.ceil(n * 0.95) - 1], "max": values[-1]}
        summary["sel_unavailable"] = sum(r.get("sel_unavailable") == "1" for r in records)
        summary["sel_check"] = Counter(r["sel_check"] for r in records
                                       if r.get("sel_check") in ("match", "changed", "unknown"))
        report[key] = summary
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
