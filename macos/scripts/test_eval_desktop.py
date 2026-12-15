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


if __name__ == "__main__":
    unittest.main()
