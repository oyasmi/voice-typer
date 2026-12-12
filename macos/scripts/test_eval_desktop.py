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
        prefix = "private dictation session=abcd intent=dictate mic_path=warm audio=2.5s "
        records = [prefix + f"outcome=inserted first_preview={n}" for n in range(1, 21)]
        records += [prefix + "outcome=cancelled first_preview=500",
                    prefix + "outcome=inserted first_preview=-",
                    prefix + "outcome=inserted audio=7.0s first_preview=70",
                    "dictation session=ffff outcome=inserted intent=selection sel_check=unknown sel_check_ms=43"]
        report = summarize(records)
        group = report["dictate/warm/inserted/le5s"]
        self.assertEqual(group["sessions"], 21)
        self.assertEqual(group["first_preview"], {"n": 20, "p50": 10, "p95": 19, "max": 20})
        self.assertEqual(report["selection/-/inserted/-"]["sel_check"]["unknown"], 1)
        self.assertEqual(report["selection/-/inserted/-"]["sel_check_ms"]["p95"], 43)
        self.assertNotIn("private", str(report))


if __name__ == "__main__":
    unittest.main()
