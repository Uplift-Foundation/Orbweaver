#!/usr/bin/env python3
"""CB-438: tests for tools/check-xunit-report.ps1 and tools/save-test-attempt.ps1.

stdlib unittest, runs on both CI legs. Each case writes a real xUnit-v3-shaped
report and runs the scripts under `pwsh -NoProfile -File`, the way ci.yml does,
so the exit code and the printed annotation lines are what is asserted.
"""
import os
import subprocess
import tempfile
import unittest
from xml.sax.saxutils import quoteattr

HERE = os.path.dirname(os.path.abspath(__file__))
GUARD = os.path.join(HERE, "check-xunit-report.ps1")
SAVE = os.path.join(HERE, "save-test-attempt.ps1")

REPORT = """<?xml version="1.0" encoding="utf-8"?>
<assemblies><assembly name="t.dll" total="{total}" passed="{passed}" failed="{failed}" skipped="0" errors="{errors}">
<collection total="{total}">
{tests}
</collection>
{error_block}
</assembly></assemblies>"""


def failing(name, message):
    return (f'<test name={quoteattr(name)} result="Fail"><failure>'
            f'<message>{message}</message></failure></test>')


def passing(name):
    return f'<test name={quoteattr(name)} result="Pass" />'


class GuardTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)

    def report(self, tests, total=None, errors=0, error_block=""):
        total = len(tests) if total is None else total
        failed = sum(1 for t in tests if 'result="Fail"' in t)
        path = os.path.join(self.tmp.name, "r.xunit.xml")
        with open(path, "w", encoding="utf-8") as f:
            f.write(REPORT.format(total=total, passed=total - failed, failed=failed,
                                  errors=errors, tests="\n".join(tests), error_block=error_block))
        return path

    def guard(self, path, floor=2, attempt=1, max_attempts=3):
        p = subprocess.run(["pwsh", "-NoProfile", "-File", GUARD, "-ReportPath", path,
                            "-SuiteName", "UiTests", "-MinimumExpectedTests", str(floor),
                            "-Attempt", str(attempt), "-MaxAttempts", str(max_attempts)],
                           capture_output=True, text=True)
        return p.returncode, p.stdout + p.stderr

    def test_healthy_report_prints_no_failure_lines(self):
        code, out = self.guard(self.report([passing("A.One"), passing("A.Two")]))
        self.assertEqual(code, 0, out)
        self.assertIn("report healthy", out)
        self.assertNotIn("failed test", out)

    def test_failed_test_is_named_with_first_message_line_and_exit_stays_zero(self):
        t = [passing("A.One"), failing("A.Broken", "Expected 1\nbut was 2")]
        code, out = self.guard(self.report(t))
        self.assertEqual(code, 0, out)
        self.assertIn("::warning::UiTests failed test: A.Broken -- Expected 1 (attempt 1 of 3)", out)
        self.assertNotIn("but was 2", out)

    def test_final_attempt_uses_error_level(self):
        t = [passing("A.One"), failing("A.Broken", "boom")]
        code, out = self.guard(self.report(t), attempt=3)
        self.assertEqual(code, 0, out)
        self.assertIn("::error::UiTests failed test: A.Broken -- boom", out)

    def test_failure_without_a_message_element_is_still_named(self):
        t = [passing("A.One"), '<test name="A.NoMsg" result="Fail" />']
        code, out = self.guard(self.report(t))
        self.assertEqual(code, 0, out)
        self.assertIn("failed test: A.NoMsg -- ", out)

    def test_newline_percent_and_colons_in_a_name_stay_on_one_annotation_line(self):
        t = [passing("A.One"), failing("A.Evil\n::error::injected%", "m")]
        code, out = self.guard(self.report(t))
        self.assertEqual(code, 0, out)
        self.assertIn("A.Evil%0A::error::injected%25 -- m", out)
        self.assertEqual([l for l in out.splitlines() if l.startswith("::error::")], [])

    def test_skipped_tests_are_not_annotated(self):
        t = [passing("A.One"), '<test name="A.Skip" result="Skip" />']
        code, out = self.guard(self.report(t))
        self.assertEqual(code, 0, out)
        self.assertNotIn("failed test", out)

    def test_failures_from_every_assembly_are_listed(self):
        path = os.path.join(self.tmp.name, "multi.xml")
        one = REPORT.format(total=1, passed=0, failed=1, errors=0, tests=failing("A.First", "m"), error_block="")
        two = REPORT.format(total=1, passed=0, failed=1, errors=0, tests=failing("B.Second", "m"), error_block="")
        body = one.split("?>", 1)[1].replace("</assemblies>", "") + two.split("?>", 1)[1].replace("<assemblies>", "")
        with open(path, "w") as f:
            f.write('<?xml version="1.0"?>' + body)
        code, out = self.guard(path, floor=1)
        self.assertEqual(code, 0, out)
        self.assertIn("A.First", out)
        self.assertIn("B.Second", out)

    def test_assembly_error_still_flagged_and_exits_one(self):
        block = '<errors><error type="test-case-cleanup" name="A.Victim"/></errors>'
        code, out = self.guard(self.report([passing("A.One"), passing("A.Two")], errors=1, error_block=block))
        self.assertEqual(code, 1, out)
        self.assertIn("test-case-cleanup: A.Victim", out)

    def test_short_count_exits_one(self):
        code, out = self.guard(self.report([passing("A.One")]), floor=5)
        self.assertEqual(code, 1, out)
        self.assertIn("below the expected floor of 5", out)

    def test_missing_report_exits_one(self):
        code, out = self.guard(os.path.join(self.tmp.name, "nope.xml"))
        self.assertEqual(code, 1, out)
        self.assertIn("produced no xUnit report", out)

    def test_twenty_five_failures_are_capped_at_twenty_plus_a_count(self):
        t = [failing(f"A.Broken{i:02d}", "x") for i in range(25)]
        code, out = self.guard(self.report(t), floor=1)
        self.assertEqual(code, 0, out)
        self.assertEqual(out.count("failed test:"), 20)
        self.assertIn("A.Broken19", out)
        self.assertNotIn("A.Broken20", out)
        self.assertIn("+5 more failed test(s) in", out)


class SaveAttemptTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.results = os.path.join(self.tmp.name, "TestResults")
        self.dest = os.path.join(self.tmp.name, "TestAttempts")
        os.makedirs(self.results)

    def save(self, attempt):
        p = subprocess.run(["pwsh", "-NoProfile", "-File", SAVE, "-ResultsDir", self.results,
                            "-XunitName", "s.xunit.xml", "-TrxName", "s.trx", "-Suite", "UiTests",
                            "-Attempt", str(attempt), "-Destination", self.dest],
                           capture_output=True, text=True)
        return p.returncode, p.stdout + p.stderr

    def test_both_files_are_kept_under_attempt_numbered_names(self):
        for name, body in (("s.xunit.xml", "one"), ("s.trx", "trx-one")):
            with open(os.path.join(self.results, name), "w") as f:
                f.write(body)
        self.assertEqual(self.save(1)[0], 0)
        with open(os.path.join(self.results, "s.xunit.xml"), "w") as f:
            f.write("two")
        self.assertEqual(self.save(2)[0], 0)
        self.assertEqual(sorted(os.listdir(self.dest)), [
            "UiTests-attempt1.trx", "UiTests-attempt1.xunit.xml",
            "UiTests-attempt2.trx", "UiTests-attempt2.xunit.xml"])
        with open(os.path.join(self.dest, "UiTests-attempt1.xunit.xml")) as f:
            self.assertEqual(f.read(), "one")
        with open(os.path.join(self.dest, "UiTests-attempt2.xunit.xml")) as f:
            self.assertEqual(f.read(), "two")

    def test_missing_source_prints_a_note_and_does_not_fail(self):
        code, out = self.save(1)
        self.assertEqual(code, 0, out)
        self.assertIn("nothing to keep", out)
        self.assertEqual(os.listdir(self.dest), [])


if __name__ == "__main__":
    unittest.main()
