import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
CMD = [os.environ.get("DOTNET", "dotnet"),
       str(HERE / "bin/Release/net8.0/FramePacingGate.dll")]
HEADER = "scenario,phase,frame_ms\n"


def trace(values, scenario="S", phase="P"):
    return HEADER + "".join(f"{scenario},{phase},{n}\n" for n in values)


def run(a, b, *args):
    with tempfile.TemporaryDirectory() as directory:
        p, q = (Path(directory) / name for name in ("before.csv", "after.csv"))
        p.write_text(a, encoding="utf-8")
        q.write_text(b, encoding="utf-8")
        result = subprocess.run([*CMD, str(p), str(q), *args], capture_output=True,
                                text=True, encoding="utf-8", timeout=10)
    return result.returncode, json.loads(result.stdout) if result.stdout else None, result.stderr


class GateTests(unittest.TestCase):
    def test_exact_percentiles_even_count(self):
        data = trace(reversed(range(1, 101)))
        code, report, err = run(data, data)
        self.assertEqual((code, err), (0, ""))
        self.assertEqual([report["groups"][0]["baseline"][key] for key in ("p50Ms", "p95Ms", "p99Ms")],
                         [50, 95, 99])

    def test_hitch_threshold_and_streak_from_input_order(self):
        data = trace([30, 34, 2, 40, 9])
        code, report, _ = run(data, data, "--min-samples", "5", "--hitch-ms", "30")
        self.assertEqual(code, 0)
        metrics = report["groups"][0]["baseline"]
        self.assertEqual((metrics["hitches"], metrics["hitchesPer1000"], metrics["longestHitchStreak"]), (3, 600, 2))

    def test_interleaving_preserves_group_streak_and_sorted_output(self):
        data = HEADER + "Z,P,40\nA,R,20\nZ,P,41\nA,R,20\n"
        code, report, _ = run(data, data, "--min-samples", "2")
        groups = report["groups"]
        self.assertEqual(code, 0)
        self.assertEqual([g["scenario"] for g in groups], ["A", "Z"])
        self.assertEqual(groups[1]["candidate"]["longestHitchStreak"], 2)

    def test_default_minimum_and_missing_groups(self):
        a = trace([16] * 99, "S", "A") + "S,B,20\n"
        b = trace([16] * 99, "S", "A") + "S,C,20\n"
        code, report, _ = run(a, b)
        self.assertEqual(code, 2)
        self.assertEqual([g["reason"] for g in report["groups"]],
                         ["too_few_both", "missing_candidate", "missing_baseline"])

    def test_no_samples(self):
        code, report, _ = run(HEADER, HEADER)
        self.assertEqual((code, report["reason"]), (2, "no_samples"))

    def test_equal_budget_passes_just_above_fails(self):
        budget = ("--min-samples", "1", "--p50-max-increase-pct", "5")
        self.assertEqual(run(trace([20]), trace([21]), *budget)[0], 0)
        code, report, _ = run(trace([20]), trace(["21.000000001"]), *budget)
        self.assertEqual(code, 1)
        self.assertEqual([m["metric"] for m in report["groups"][0]["exceeded"]], ["p50Ms"])

    def test_rate_normalized_for_unequal_counts(self):
        code, report, _ = run(trace([40, 16, 16]), trace([40, 16, 16, 40, 16, 16]),
                              "--min-samples", "1", "--hitches-per-1000-max-increase", "0")
        self.assertEqual(code, 0)
        group = report["groups"][0]
        self.assertEqual(group["baseline"]["hitchesPer1000"], group["candidate"]["hitchesPer1000"])

    def test_hitch_rate_and_streak_have_independent_budget_checks(self):
        code, report, _ = run(trace([16, 16, 34, 16]), trace([16, 16, 34, 34]),
                              "--min-samples", "1", "--streak-max-increase", "0")
        self.assertEqual(code, 1)
        self.assertEqual([m["metric"] for m in report["groups"][0]["exceeded"]],
                         ["hitchesPer1000", "longestHitchStreak"])

    def test_invalid_csv_reports_line_and_options_fail(self):
        for row in ('S,P,0', 'S,P,"1.2"', 'S,P,NaN', 'S,P,1e2', 'S,P,16,0', 'S,P,1.1234567891'):
            with self.subTest(row=row):
                code, report, err = run(trace([16]), HEADER + row)
                self.assertEqual((code, report), (2, None))
                self.assertIn("after.csv:2", err)
        self.assertEqual(run(trace([16]), trace([16]), "--min-samples", "0")[0], 2)
        self.assertEqual(run(trace([16]), trace([16]), "--unknown", "1")[0], 2)

    def test_bom_decimal_and_repeatable_json(self):
        a = "\ufeff" + trace(["15.123456789"]) + "\n"
        b = trace([16])
        first = run(a, b, "--min-samples", "1")
        self.assertEqual(first, run(a, b, "--min-samples", "1"))
        self.assertEqual(first[1]["groups"][0]["baseline"]["p50Ms"], 15.123456789)


if __name__ == "__main__":
    unittest.main(verbosity=2)
