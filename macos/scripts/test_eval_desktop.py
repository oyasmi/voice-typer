"""离线评分与统计口径回归，不调用外部模型或原生接口。"""
import json
import unittest

from eval_desktop import score, summarize, tasks


class EvaluationTests(unittest.TestCase):
    def test_groups_and_dangerous_writes(self) -> None:
        dev, holdout = tasks("dev"), tasks("holdout")
        self.assertEqual((len(dev), len(holdout)), (78, 42))
        self.assertFalse(dev.keys() & holdout.keys())
        self.assertEqual(len(dev | holdout), 120)
        samples = []
        for uid, row in dev.items():
            intent = row["expected"]
            action = {"dictate": "insert", "rewrite": "replace", "reply": "card"}[intent]
            samples.append(json.dumps({"id": uid, "intent": intent, "action": action, "ok": True}))
        clean = score(dev, samples)
        self.assertEqual(clean["unsafe_write_ids"], [])
        self.assertEqual(clean["rates"]["reply"]["completed"], 26)
        self.assertEqual(len(score(dev, samples, editable=False)["unsafe_write_ids"]), 26)
        item = json.loads(samples[2])
        item.update(action="replace", intent="rewrite")
        samples[2] = json.dumps(item)
        self.assertEqual(score(dev, samples)["unsafe_write_ids"], [item["id"]])
        with self.assertRaises(ValueError):
            score(dev, samples[:-1])
        with self.assertRaises(ValueError):
            score(dev, samples + samples[:1])

    def test_metrics_are_grouped_without_echoing_source(self) -> None:
        prefix = "private dictation session=abcd intent=dictate mic_path=warm cold=0 llm_result=off audio=2.5s "
        records = [prefix + f"outcome=inserted first_preview={n} dispatch={n} engine_wait=0 final_queue={n} asr_infer=12 asr_ui=1" for n in range(1, 21)]
        records += [prefix + "outcome=cancelled first_preview=500",
                    prefix + "outcome=inserted first_preview=- engine_wait=-",
                    prefix + "outcome=inserted audio=7.0s first_preview=70",
                    "private dictation session=abce intent=dictate mic_path=warm cold=1 llm_result=corrected audio=2.5s outcome=inserted engine_wait=850 hud_shown=15 clip_backup=4 mod_wait=20",
                    "dictation session=ffff outcome=inserted intent=selection sel_check=unknown sel_check_ms=43"]
        report = summarize(records)
        group = report["dictate/warm/inserted/cold0/llm_off/le5s"]
        self.assertEqual(group["sessions"], 21)
        self.assertEqual(group["first_preview"], {"n": 20, "total": 21, "p50": 10, "p95": 19, "max": 20})
        self.assertEqual(group["engine_wait"], {"n": 20, "total": 21, "p50": 0, "p95": 0, "max": 0})
        self.assertEqual(group["final_queue"], {"n": 20, "total": 21, "p50": 10, "p95": 19, "max": 20})
        self.assertEqual(group["asr_infer"]["p50"], 12)
        self.assertEqual(group["asr_ui"]["p50"], 1)
        # 冷启动且开校对单独分桶，不与热态关校对混桶
        cold_group = report["dictate/warm/inserted/cold1/llm_on/le5s"]
        self.assertEqual(cold_group["sessions"], 1)
        self.assertEqual(cold_group["engine_wait"], {"n": 1, "total": 1, "p50": 850, "p95": 850, "max": 850})
        self.assertEqual(cold_group["hud_shown"]["p50"], 15)
        self.assertEqual(cold_group["clip_backup"]["p50"], 4)
        self.assertEqual(cold_group["mod_wait"]["p50"], 20)
        self.assertEqual(report["selection/-/inserted/-/assist/-"]["sel_check"]["unknown"], 1)
        self.assertEqual(report["selection/-/inserted/-/assist/-"]["sel_check_ms"]["p95"], 43)
        self.assertNotIn("private", str(report))

    def test_diagnostics_report_mixed_input_and_breakdown(self) -> None:
        mixed_text = [
            "VoiceTyper macOS 3.8.0 (secret_device_name)",
            "OS: Version 15.4",
            "Hotkey: Fn (hold)",
            "Recent Dictations (4):",
            "  14:20:01  [inserted]  audio=2.5s ready=110ms done=300ms asr=160ms wait=5ms preview=40ms",
            "  dictation session=a001 outcome=inserted intent=dictate mic_path=warm cold=0 llm_result=fell_back llm_fail=timeout audio=2.5s engine_wait=12 clip_backup=6 decode_ms=0.8 scene=code peak_lvl=normal noise_lvl=quiet",
            "  dictation session=a002 outcome=result_card intent=selection mic_path=open cold=0 audio=3.0s sel_src=ax sel_ms=14 sel_check_ms=22 decode_ms=1.5 scene=chat peak_lvl=high noise_lvl=noisy",
            "  dictation session=a003 outcome=assist_failed intent=selection mic_path=open cold=0 audio=4.0s sel_src=clip as_fail=tag_leak decode_ms=2.3 scene=document peak_lvl=low noise_lvl=silent",
            "  dictation session=a004 outcome=uipi_elevated intent=selection mic_path=warm cold=0 audio=1.0s sel_src=uia as_fail=timeout scene=unlisted_secret_scene peak_lvl=secret_bucket",
            "2027-01-02 14:21:00 [info] result_card_dismissed session=a002 reason=paste dwell_ms=1250 as_mode=reply sel_conf=ro trunc=0",
            "2027-01-02 14:21:05 [info] result_card_dismissed session=a005 reason=esc dwell_ms=3400 as_mode=rewrite sel_conf=unk trunc=1",
            "2027-01-02 14:21:09 [info] result_card_dismissed session=a006 reason=secret_reason dwell_ms=800 as_mode=secret_mode sel_conf=secret_conf trunc=0",
        ]
        report = summarize(mixed_text)

        # decode_ms 浮点毫秒统计进入对应分桶
        dictate_bucket = report["dictate/warm/inserted/cold0/llm_on/le5s"]
        self.assertEqual(dictate_bucket["decode_ms"], {"n": 1, "total": 1, "p50": 0.8, "p95": 0.8, "max": 0.8})
        self.assertEqual(dictate_bucket["engine_wait"]["p50"], 12)
        self.assertEqual(dictate_bucket["clip_backup"]["p50"], 6)

        sel_card_bucket = report["selection/open/result_card/cold0/assist/le5s"]
        self.assertEqual(sel_card_bucket["sel_check_ms"]["p50"], 22)
        self.assertEqual(sel_card_bucket["decode_ms"]["p50"], 1.5)

        # 汇总包含 Outcome & Failure Breakdown（不重复计入 briefLine）
        overview = report["overview"]
        self.assertEqual(overview["sessions"], 4)
        self.assertEqual(overview["outcomes"]["inserted"], {"count": 1, "ratio": 0.25})
        self.assertEqual(overview["outcomes"]["result_card"], {"count": 1, "ratio": 0.25})
        self.assertEqual(overview["outcomes"]["assist_failed"], {"count": 1, "ratio": 0.25})
        self.assertEqual(overview["outcomes"]["uipi_elevated"], {"count": 1, "ratio": 0.25})

        self.assertEqual(overview["sel_src"]["counts"], {"ax": 1, "clip": 1, "uia": 1})
        self.assertEqual(overview["sel_src"]["tiers"], {"l1": 2, "l2": 1})
        self.assertEqual(overview["llm_fail"], {"timeout": 1})
        self.assertEqual(overview["as_fail"], {"tag_leak": 1, "timeout": 1})
        self.assertEqual(overview["scene"], {"code": 1, "chat": 1, "document": 1, "unknown": 1})
        self.assertEqual(overview["peak_lvl"]["buckets"], {"normal": 1, "high": 1, "low": 1, "unknown": 1})
        self.assertEqual(overview["noise_lvl"]["buckets"], {"quiet": 1, "noisy": 1, "silent": 1})

        # result_card_dismissed 汇总与零文本过滤
        cards = overview["result_card_dismissed"]
        self.assertEqual(cards["sessions"], 3)
        self.assertEqual(cards["reason"], {"paste": 1, "esc": 1, "unknown": 1})
        self.assertEqual(cards["as_mode"], {"reply": 1, "rewrite": 1, "unknown": 1})
        self.assertEqual(cards["sel_conf"], {"ro": 1, "unk": 1, "unknown": 1})
        self.assertEqual(cards["truncated"], 1)
        self.assertEqual(cards["dwell_ms"], {"n": 3, "total": 3, "p50": 1250, "p95": 3400, "max": 3400})

        # 严格零文本：非白名单字符串与诊断头文本绝不泄漏到输出
        serialized = json.dumps(report, ensure_ascii=False)
        for secret in ("secret_device_name", "unlisted_secret_scene", "secret_bucket", "secret_reason", "secret_mode", "secret_conf"):
            self.assertNotIn(secret, serialized)

    def test_brief_only_diagnostics_report_fallback_and_numeric_levels(self) -> None:
        # 仅含 DiagnosticsReport 精简行（兼容 macOS [outcome] 与 Windows 空格列格式）
        brief_only = [
            "VoiceTyper diagnostics",
            "version: 3.7.2",
            "recent dictations (newest first, up to 20)",
            "14:20:05  inserted       audio=2.5s ready=120 done=310 asr=180 wait=5 preview=42",
            "14:19:50  [empty]        audio=0.8s ready=115ms done=90ms asr=45ms wait=0ms preview=-ms",
        ]
        report = summarize(brief_only)
        self.assertEqual(report["dictate/-/inserted/-/-/le5s"]["hud_ready"]["p50"], 120)
        self.assertEqual(report["dictate/-/inserted/-/-/le5s"]["release_to_done"]["p50"], 310)
        self.assertEqual(report["dictate/-/other/-/-/le1s"]["asr"]["p50"], 45)
        self.assertEqual(report["overview"]["sessions"], 2)
        self.assertEqual(report["overview"]["outcomes"]["inserted"], {"count": 1, "ratio": 0.5})
        self.assertEqual(report["overview"]["outcomes"]["empty"], {"count": 1, "ratio": 0.5})

        # 数值型 peak_lvl / noise_lvl 也支持安全统计
        numeric_levels = [
            "dictation session=b001 outcome=inserted intent=dictate mic_path=warm cold=0 llm_result=off audio=2.0s peak_lvl=-14.5 noise_lvl=-52.0",
            "dictation session=b002 outcome=inserted intent=dictate mic_path=warm cold=0 llm_result=off audio=3.0s peak_lvl=-8.0 noise_lvl=-48.5",
        ]
        lvl_report = summarize(numeric_levels)
        self.assertEqual(lvl_report["overview"]["peak_lvl"]["stats"], {"n": 2, "total": 2, "min": -14.5, "p50": -14.5, "p95": -8.0, "max": -8.0})
        self.assertEqual(lvl_report["overview"]["noise_lvl"]["stats"], {"n": 2, "total": 2, "min": -52.0, "p50": -52.0, "p95": -48.5, "max": -48.5})


if __name__ == "__main__":
    unittest.main()
