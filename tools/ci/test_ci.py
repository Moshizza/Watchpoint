#!/usr/bin/env python3
"""Tests of the CI helpers: python3 tools/ci/test_ci.py (run by the job "changes")."""

import argparse
import contextlib
import datetime
import io
import json
import pathlib
import re
import sys
import tempfile
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).parent))
import audit  # noqa: E402
import changes  # noqa: E402
import ci_ok  # noqa: E402
import shards  # noqa: E402


def case(name, method="M", explicit=False):
    return {"Class": name, "Method": method, "Explicit": explicit}


class Plan(unittest.TestCase):
    def test_every_name_is_in_exactly_one_shard(self):
        times = {f"C{i}": float(i % 7 + 1) for i in range(50)}
        assigned, loads = shards.plan(times, 4)
        self.assertEqual(sorted(n for shard in assigned for n in shard), sorted(times))
        self.assertLess(max(loads) - min(loads), 7.1)

    def test_classes_that_test_running_in_parallel_stay_together(self):
        prefix = shards.TOGETHER[0]
        times = {f"{prefix}{i}": 5.0 for i in range(1, 9)} | {f"Other{i}": 7.0 for i in range(20)}
        assigned, loads = shards.plan(times, 5)
        self.assertEqual([8], [n for n in (sum(name.startswith(prefix) for name in shard) for shard in assigned) if n])
        self.assertEqual(sorted(times), sorted(name for shard in assigned for name in shard))
        self.assertEqual(sum(times.values()), sum(loads))

    def test_unmeasured_name_gets_the_average(self):
        with contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(shards.times_for({"new", "a"}, {"a": 4.0, "gone": 8.0}), {"a": 4.0, "new": 6.0})


    def test_kind_without_measured_times_is_planned(self):
        names = {"A", "B", "C"}
        with contextlib.redirect_stderr(io.StringIO()):
            parts = [shards.select(names, "never-measured", argparse.Namespace(shards=2, shard=i)) for i in range(2)]
        self.assertEqual(sorted(parts[0] + parts[1]), sorted(names))


class ClassSeconds(unittest.TestCase):
    def test_classes_add_up_to_the_wall_time(self):
        # A and B overlap from 2 to 4; C needs a fixture from 5 to 8.
        seconds = shards.class_seconds([("A", 1, 4), ("B", 2, 5), ("C", 8, 9), ("C", 9, 10)])
        self.assertEqual(dict(seconds), {"A": 3.0, "B": 2.0, "C": 5.0})


class VerifyDotnet(unittest.TestCase):
    def verify(self, expected, *reports):
        with tempfile.TemporaryDirectory() as folder:
            root = pathlib.Path(folder)
            (root / "lists").mkdir()
            (root / "lists" / "A.Tests.json").write_text("log line\n" + json.dumps(expected) + "\n", encoding="utf-8")
            for index, tests in enumerate(reports):
                (root / f"job{index}").mkdir()
                rows = "".join(f'<test type="{c}" method="{m}" result="{r}" time="1"/>' for c, m, r in tests)
                (root / f"job{index}" / "r.xml").write_text(
                    f'<assemblies><assembly name="/x/A.Tests.dll"><collection>{rows}</collection></assembly></assemblies>', encoding="utf-8")
            out = io.StringIO()
            with contextlib.redirect_stdout(out):
                try:
                    shards.verify_dotnet(argparse.Namespace(lists=root / "lists", reports=root))
                except SystemExit:
                    return out.getvalue()
            return None

    def test_complete_run_passes(self):
        self.assertIsNone(self.verify([case("A"), case("B"), case("E", explicit=True)], [("A", "M", "Pass")], [("B", "M", "Skip")]))

    def test_missing_test_fails(self):
        self.assertIn("B.M ran in no job", self.verify([case("A"), case("B")], [("A", "M", "Pass")]))

    def test_not_run_counts_as_missing(self):
        self.assertIn("A.M ran in no job", self.verify([case("A")], [("A", "M", "NotRun")]))

    def test_test_run_twice_fails(self):
        self.assertIn("A.M ran in 2 jobs", self.verify([case("A")], [("A", "M", "Pass")], [("A", "M", "Pass")]))

    def test_missing_theory_row_fails(self):
        self.assertIn("1 of 2 test cases", self.verify([case("A"), case("A")], [("A", "M", "Pass")]))


class ScenarioFiles(unittest.TestCase):
    def check(self, *listed, files=("M1/E-001-desktop.spec.ts", "M2/E-015-api.spec.ts")):
        with tempfile.TemporaryDirectory() as folder:
            root = pathlib.Path(folder)
            for file in [*(f"e2e/scenarios/{f}" for f in files), "ui/contract/live.contract.ts", "ui/contract/support.ts"]:
                path = root / "tests" / file
                path.parent.mkdir(parents=True, exist_ok=True)
                path.touch()
            return shards.in_no_project(root, [*listed])

    def test_every_file_in_a_project_passes(self):
        self.assertEqual([], self.check("M1/E-001-desktop.spec.ts", "M2/E-015-api.spec.ts", "ui-contract/live.contract.ts"))

    def test_file_that_no_project_matches_is_named(self):
        files = ("M1/E-001-desktop.spec.ts", "M2/DSK-U-029-undock.spec.ts", "M2/E-020-desktop.ts")
        self.assertEqual(["M2/DSK-U-029-undock.spec.ts", "M2/E-020-desktop.ts"],
                         self.check("M1/E-001-desktop.spec.ts", "ui-contract/live.contract.ts", files=files))

    def test_contract_file_is_checked_and_its_helpers_are_not(self):
        self.assertEqual(["ui-contract/live.contract.ts"], self.check("M1/E-001-desktop.spec.ts", "M2/E-015-api.spec.ts"))


class Changes(unittest.TestCase):
    def decide(self, *files, event="pull_request"):
        decided = changes.decide(event, list(files))
        self.assertFalse(decided.pop("quick"))
        return tuple(decided.values())

    def test_decisions(self):
        self.assertEqual(self.decide("README.md", "docs/a.png", "Architecture/tasks.md"), (False, False, False))
        self.assertEqual(self.decide("Architecture/specs/TST-test-infrastructure.md"), (False, True, False))
        self.assertEqual(self.decide("README.md", "src/a.cs"), (True, False, True))
        self.assertEqual(self.decide("src/integrations/X/docs/setup.md"), (True, False, True))
        self.assertEqual(self.decide("tests/service/a.cs"), (True, False, False))
        self.assertEqual(self.decide("README.md", event="push"), (True, False, True))
        self.assertEqual(self.decide(), (True, False, True))

    def test_draft_is_quick_and_still_says_what_it_needs(self):
        self.assertEqual({"code": True, "specs": False, "e2e": True, "quick": True}, changes.decide("pull_request", ["src/a.cs"], draft=True))
        for event in ("push", "workflow_dispatch"):
            self.assertFalse(changes.decide(event, [], draft=True)["quick"], event)


class CiOk(unittest.TestCase):
    def problems(self, changes_result="success", code="true", quick="false", **results):
        needs = {"changes": {"result": changes_result, "outputs": {"code": code, "e2e": code, "specs": "false", "quick": quick}}}
        needs.update({job: {"result": result, "outputs": {}} for job, result in results.items()})
        return ci_ok.problems(needs)

    def test_results(self):
        self.assertEqual(self.problems(integration="success", specs="skipped"), [])
        self.assertEqual(self.problems(code="false", integration="skipped", e2e="skipped"), [])
        self.assertEqual(self.problems(integration="skipped"), ["integration: skipped"])
        self.assertEqual(self.problems(integration="cancelled"), ["integration: cancelled"])
        self.assertEqual(self.problems(code="false", integration="failure"), ["integration: failure"])
        self.assertEqual(self.problems(code="false", semgrep="skipped"), ["semgrep: skipped"])
        self.assertEqual(self.problems(changes_result="failure", code="", unit="skipped"), ["changes: failure", "unit: skipped"])

    def test_draft_is_never_green_without_the_full_run(self):
        waiting = dict.fromkeys(ci_ok.FULL_ONLY, "skipped")
        text, = self.problems(quick="true", unit="success", **waiting)
        self.assertIn("Mark the pull request ready for review", text)
        for job in ci_ok.FULL_ONLY:
            self.assertIn(job, text)
            self.assertEqual(1, len(self.problems(quick="true", **{job: "skipped"})), job)
        self.assertEqual(["unit: failure"], self.problems(quick="true", unit="failure", **waiting)[:1])
        self.assertEqual(["unit: skipped"], self.problems(quick="true", unit="skipped"), "a quick job is never left out")
        self.assertEqual([], self.problems(quick="true", code="false", **waiting), "documentation needs none of them")

    def test_workflow_skips_exactly_these_jobs(self):
        workflow = (pathlib.Path(__file__).resolve().parents[2] / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        jobs = dict(re.findall(r"^  ([a-z0-9-]+):\n((?:(?:    .*)?\n)+)", workflow.split("\njobs:\n")[1], re.MULTILINE))
        conditions = {job: "".join(re.findall(r"^    if: (.*)$", body, re.MULTILINE)) for job, body in jobs.items()}
        self.assertLessEqual({*ci_ok.CONDITIONS, "changes", "ci-ok"}, set(jobs))
        self.assertEqual(set(ci_ok.FULL_ONLY), {job for job, condition in conditions.items() if "outputs.quick != 'true'" in condition})
        for job, output in ci_ok.CONDITIONS.items():
            self.assertIn(f"needs.changes.outputs.{output} == 'true'", conditions[job], job)


class E2ePorts(unittest.TestCase):
    """The fixed ports of the E2E stack (tests/e2e/compose/e2e.yml)."""

    ROOT = pathlib.Path(__file__).resolve().parents[2]

    def ports(self, path):
        return {int(port) for port in re.findall(r"127\.0\.0\.1:(\d+):\d+", (self.ROOT / path).read_text(encoding="utf-8"))}

    def test_ports_are_free_on_a_runner(self):
        ports = self.ports("tests/e2e/compose/e2e.yml")
        self.assertEqual(3, len(ports))
        self.assertLess(max(ports), 32768, "Linux takes the ports of outgoing connections from 32768 up")
        self.assertFalse(ports & self.ports("deploy/dev/compose.yml"), "both stacks can run side by side")

    def test_harness_uses_the_ports_of_the_stack(self):
        harness = (self.ROOT / "tests/e2e/harness/infra.ts").read_text(encoding="utf-8")
        used = {int(port) for port in re.findall(r"(?:port: |127\.0\.0\.1:)(\d+)", harness)}
        self.assertEqual(2, len(used))
        self.assertLessEqual(used, self.ports("tests/e2e/compose/e2e.yml"))


class Audit(unittest.TestCase):
    TODAY = datetime.date(2026, 1, 10)

    def advisory(self, key, severity="high", module="lib", path="src__ui__packages__ui>lib"):
        return {"github_advisory_id": key, "severity": severity, "module_name": module, "vulnerable_versions": "<2",
                "patched_versions": ">=2", "findings": [{"paths": [path]}]}

    def judge(self, everything, runtime=(), exceptions=()):
        report = lambda advisories: {"advisories": {str(i): a for i, a in enumerate(advisories)}}
        lines, failed = audit.judge(report(everything), report(runtime), list(exceptions), self.TODAY)
        return "\n".join(lines), failed

    def test_high_fails_in_what_ships_only(self):
        a = self.advisory("A")
        self.assertTrue(self.judge([a], [a])[1])
        self.assertFalse(self.judge([a])[1], "a tool warns")
        self.assertIn("::warning::high lib", self.judge([a])[0])
        low = self.advisory("B", "moderate")
        self.assertFalse(self.judge([low], [low])[1])

    def test_electron_ships_and_tool_workspaces_do_not(self):
        self.assertTrue(self.judge([self.advisory("A", module="electron")])[1])
        for path in ("src__ui__packages__testing>happy-dom>ws", "src__ui__packages__eslint-plugin-watchpoint>eslint>cross-spawn"):
            helper = self.advisory("B", path=path)
            self.assertFalse(self.judge([helper], [helper])[1], path)

    def test_an_exception_holds_until_its_date(self):
        a = self.advisory("A")
        entry = {"id": "A", "reason": "not reachable", "until": "2026-01-10"}
        self.assertFalse(self.judge([a], [a], [entry])[1])
        for wrong in ({"until": "2026-01-09"}, {"until": "2026-05-01"}, {"reason": " "}):
            self.assertTrue(self.judge([a], [a], [entry | wrong])[1], wrong)

    def test_the_file_of_exceptions_is_valid(self):
        for entry in json.loads(audit.EXCEPTIONS.read_text(encoding="utf-8")):
            self.assertEqual({"id", "reason", "until"}, set(entry))
            datetime.date.fromisoformat(entry["until"])


if __name__ == "__main__":
    unittest.main()
