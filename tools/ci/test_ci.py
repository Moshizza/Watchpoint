#!/usr/bin/env python3
"""Tests of the CI helpers: python3 tools/ci/test_ci.py (run by the job "changes")."""

import argparse
import contextlib
import datetime
import importlib
import io
import json
import pathlib
import re
import sys
import tempfile
import unittest

sys.path[:0] = [str(pathlib.Path(__file__).parent), str(pathlib.Path(__file__).parents[1])]
import audit  # noqa: E402
import changes  # noqa: E402
import ci_ok  # noqa: E402
import links  # noqa: E402
import proof  # noqa: E402
import shards  # noqa: E402
import spec_tests  # noqa: E402
import tasks  # noqa: E402

next_task = importlib.import_module("next-task")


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

    def test_a_second_assembly_costs_its_start(self):
        times = {"A1": 10.0, "B1": 10.0, "B2": 2.0, "A2": 1.0}
        assigned, loads = shards.plan(times, 2, lambda name: name[0])
        self.assertEqual([["A1", "A2"], ["B1", "B2"]], assigned)
        self.assertEqual([11.0, 12.0], loads)
        assigned, loads = shards.plan({"A1": 30.0, "A2": 1.0, "B1": 9.0}, 2, lambda name: name[0])
        self.assertEqual([["A1"], ["B1", "A2"]], assigned)
        self.assertEqual([30.0, 10.0 + shards.ASSEMBLY_START], loads)

    def test_every_class_of_both_assemblies_is_in_one_filter_file(self):
        lists = {"Watchpoint.IntegrationTests": [f"I{i}" for i in range(20)], "Watchpoint.ContractTests": [f"C{i}" for i in range(6)]}
        with tempfile.TemporaryDirectory() as folder, contextlib.redirect_stderr(io.StringIO()), contextlib.redirect_stdout(io.StringIO()):
            root = pathlib.Path(folder)
            for name, names in lists.items():
                (root / f"{name}.json").write_text(json.dumps([case(n) for n in names]), encoding="utf-8")
            found = {name: [] for name in lists}
            for shard in range(4):
                shards.classes(argparse.Namespace(tests=[root / f"{name}.json" for name in lists], shards=4, shard=shard, out=root / str(shard)))
                for path in (root / str(shard)).iterdir():
                    lines = path.read_text(encoding="utf-8").splitlines()
                    self.assertEqual({"--filter-class"}, set(lines[::2]))
                    found[path.name] += lines[1::2]
        self.assertEqual({name: sorted(names) for name, names in lists.items()}, {name: sorted(names) for name, names in found.items()})

    def test_times_of_main_win_and_a_bad_file_is_ignored(self):
        committed = json.loads(shards.TIMINGS.read_text(encoding="utf-8"))
        before = shards.MEASURED
        with tempfile.TemporaryDirectory() as folder, contextlib.redirect_stderr(io.StringIO()):
            shards.MEASURED = pathlib.Path(folder) / "t.json"
            try:
                self.assertEqual(committed, shards.known_times(), "no file")
                good = {kind: {"A": 2.0} for kind in committed}
                shards.MEASURED.write_text(json.dumps(good), encoding="utf-8")
                self.assertEqual({kind: times | {"A": 2.0} for kind, times in committed.items()}, shards.known_times(), "committed only for what main did not measure")
                name, seconds = next(iter(committed["contract"].items()))
                shards.MEASURED.write_text(json.dumps(good | {"contract": {name: seconds + 1}}), encoding="utf-8")
                self.assertEqual(seconds + 1, shards.known_times()["contract"][name], "those of main win")
                for bad in ("", "[]", "{}", json.dumps(good | {"e2e": {"A": "x"}}), json.dumps(good | {"e2e": 3})):
                    shards.MEASURED.write_text(bad, encoding="utf-8")
                    self.assertEqual(committed, shards.known_times(), bad)
            finally:
                shards.MEASURED = before

    def test_blend_is_the_average_and_forgets_classes_that_are_gone(self):
        report = """<assemblies><assembly name="/x/Watchpoint.ContractTests.dll" start-rtf="2026-12-24T10:00:00+00:00"><collection>
            <test type="A" method="M" name="A.M" result="Pass" time="8" start-rtf="2026-12-24T10:00:00+00:00" finish-rtf="2026-12-24T10:00:08+00:00"/>
            <test type="N" method="M" name="N.M" result="Pass" time="2" start-rtf="2026-12-24T10:00:08+00:00" finish-rtf="2026-12-24T10:00:10+00:00"/>
            </collection></assembly></assemblies>"""
        with tempfile.TemporaryDirectory() as folder, contextlib.redirect_stderr(io.StringIO()), contextlib.redirect_stdout(io.StringIO()):
            root = pathlib.Path(folder)
            (root / "r.xml").write_text(report, encoding="utf-8")
            (root / "lists").mkdir()
            (root / "lists" / "Watchpoint.ContractTests.json").write_text(json.dumps([{"Class": c, "Method": "M", "Explicit": False} for c in "AN"]), encoding="utf-8")
            times = root / "out" / "t.json"
            for expected in ({"A": 8.0, "N": 2.0}, {"A": 6.0, "N": 2.0}):
                shards.timings(argparse.Namespace(reports=root, e2e=root, lists=root / "lists", write=False, blend=times, red=False))
                self.assertEqual(expected, json.loads(times.read_text(encoding="utf-8"))["contract"])
                times.write_text(json.dumps({"contract": {"A": 4.0, "Gone": 9.0}, "e2e": {"not run": 5.0}}), encoding="utf-8")
            self.assertEqual({"not run": 5.0}, json.loads(times.read_text(encoding="utf-8"))["e2e"])

    def test_a_red_run_renews_all_but_what_failed_or_is_missing(self):
        report = """<assemblies><assembly name="/x/Watchpoint.ContractTests.dll" start-rtf="2026-12-24T10:00:00+00:00"><collection>
            <test type="A" method="M" name="A.M" result="Pass" time="8" start-rtf="2026-12-24T10:00:00+00:00" finish-rtf="2026-12-24T10:00:08+00:00"/>
            <test type="F" method="M" name="F.M" result="Fail" time="60" start-rtf="2026-12-24T10:00:08+00:00" finish-rtf="2026-12-24T10:01:08+00:00"/>
            <test type="Half" method="M" name="Half.M" result="Pass" time="2" start-rtf="2026-12-24T10:01:08+00:00" finish-rtf="2026-12-24T10:01:10+00:00"/>
            </collection></assembly></assemblies>"""
        tests = [{"Class": name, "Method": method, "Explicit": False} for name, method in (("A", "M"), ("F", "M"), ("Half", "M"), ("Half", "N"))]

        def scenario(file, status, seconds):
            return {"file": file, "specs": [{"tests": [{"results": [{"duration": seconds * 1000, "status": status}]}]}]}

        with tempfile.TemporaryDirectory() as folder, contextlib.redirect_stderr(io.StringIO()), contextlib.redirect_stdout(io.StringIO()):
            root = pathlib.Path(folder)
            (root / "r.xml").write_text(report, encoding="utf-8")
            (root / "lists").mkdir()
            (root / "lists" / "Watchpoint.ContractTests.json").write_text(json.dumps(tests), encoding="utf-8")
            half = scenario("half", "passed", 1)
            (root / "scenarios-result.json").write_text(json.dumps({"suites": [scenario("a", "passed", 8), scenario("f", "timedOut", 300), half]}), encoding="utf-8")
            (root / "scenarios-list.json").write_text(json.dumps({"suites": [scenario("a", "", 0), scenario("f", "", 0), half, half]}), encoding="utf-8")
            (root / "contract-result.json").write_text(json.dumps({"stats": {"duration": 9000, "unexpected": 1}, "suites": []}), encoding="utf-8")
            times = root / "t.json"
            times.write_text(json.dumps({"contract": {"A": 4.0, "F": 5.0, "Half": 6.0, "Lost": 9.0}, "e2e": {"a": 4.0, "f": 6.0, "half": 5.0, "lost": 7.0, "ui-contract": 3.0}}), encoding="utf-8")
            shards.timings(argparse.Namespace(reports=root, e2e=root, lists=root / "lists", write=False, blend=times, red=True))
            new = json.loads(times.read_text(encoding="utf-8"))
        self.assertEqual({"A": 6.0, "F": 5.0, "Half": 6.0, "Lost": 9.0}, new["contract"])
        self.assertEqual({"a": 6.0, "f": 6.0, "half": 5.0, "lost": 7.0, "ui-contract": 3.0}, new["e2e"])

    def test_unmeasured_name_gets_the_average(self):
        with contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(shards.times_for({"new", "a"}, {"a": 4.0, "gone": 8.0}), {"a": 4.0, "new": 6.0})


    def test_kind_without_measured_times_is_planned(self):
        names = {"A", "B", "C"}
        with contextlib.redirect_stderr(io.StringIO()):
            parts = [shards.select(names, argparse.Namespace(shards=2, shard=i), lambda _: "never-measured") for i in range(2)]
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
        return tuple(decided[name] for name in ("code", "specs", "e2e"))

    def test_decisions(self):
        self.assertEqual(self.decide("README.md", "docs/a.png", "Architecture/tasks/T1.07.md"), (False, False, False))
        self.assertEqual(self.decide("Architecture/specs/TST-test-infrastructure.md"), (False, True, False))
        self.assertEqual(self.decide("README.md", "src/a.cs"), (True, False, True))
        self.assertEqual(self.decide("src/integrations/X/docs/setup.md"), (True, False, True))
        self.assertEqual(self.decide("tests/service/a.cs"), (True, False, False))
        self.assertEqual(self.decide("README.md", event="push"), (True, False, True))
        self.assertEqual(self.decide(), (True, False, True))

    def test_portal_and_product_need_only_their_own_jobs(self):
        def decide(*files):
            decided = changes.decide("pull_request", list(files))
            return decided["code"], decided["e2e"], decided["portal"]

        self.assertEqual(decide("src/portal/Watchpoint.Portal/Program.cs", "tests/portal/a.cs", "Architecture/specs/LPT-licensing-portal.md"), (False, False, True))
        self.assertEqual(decide("src/portal/README.md"), (False, False, True))
        self.assertEqual(decide("src/service/Watchpoint.Registry/a.cs"), (True, True, False))
        self.assertEqual(decide("src/ui/packages/configuration/src/a.tsx"), (True, True, False))
        for shared in ("src/service/Watchpoint.Licensing.Format/a.cs", "Directory.Packages.props", ".github/workflows/ci.yml",
                       "src/ui/packages/ui/src/a.tsx", "src/ui/packages/i18n/locales/en/common.json", "src/ui/tailwind/preset.ts",
                       "src/ui/eslint.config.ts", "pnpm-lock.yaml"):
            self.assertEqual(decide(shared), (True, True, True), shared)
        self.assertEqual(decide("README.md"), (False, False, False))
        self.assertTrue(changes.decide("push", [])["portal"])

    def test_the_push_relay_needs_only_its_own_job(self):
        def decide(*files):
            decided = changes.decide("pull_request", list(files))
            return decided["code"], decided["e2e"], decided["portal"], decided["pushrelay"]

        self.assertEqual(decide("src/pushrelay/Watchpoint.PushRelay/Program.cs", "tests/pushrelay/a.cs", "Architecture/specs/PSH-push-relay.md"), (False, False, False, True))
        self.assertEqual(decide("src/portal/Watchpoint.Portal/Program.cs"), (False, False, True, False))
        self.assertEqual(decide("src/service/Watchpoint.Registry/a.cs"), (True, True, False, False))
        self.assertEqual(decide("src/service/Watchpoint.Licensing.Format/a.cs"), (True, True, True, True))
        self.assertTrue(changes.decide("push", [])["pushrelay"])

    def test_draft_is_quick_and_still_says_what_it_needs(self):
        self.assertEqual({"code": True, "specs": False, "e2e": True, "portal": False, "pushrelay": False, "quick": True}, changes.decide("pull_request", ["src/a.cs"], draft=True))
        for event in ("push", "workflow_dispatch"):
            self.assertFalse(changes.decide(event, [], draft=True)["quick"], event)

    def test_a_run_started_as_draft_is_a_full_one_when_the_pull_request_is_ready_meanwhile(self):
        # A push and "ready for review" in the same second: the later run cancels the earlier one, whichever it is. So the one that is left must be full.
        asked = []

        def answer(path):
            asked.append(path)
            return {"draft": False}

        self.assertFalse(changes.still_draft(True, "970", answer))
        self.assertEqual(["pulls/970"], asked)
        self.assertTrue(changes.still_draft(True, "970", lambda path: {"draft": True}))

        # Not a draft when it started: nobody is asked.
        self.assertFalse(changes.still_draft(False, "970", lambda path: self.fail("asked")))

    def test_without_an_answer_a_draft_stays_quick_and_ci_ok_red(self):
        def broken(path):
            raise OSError("no network")

        for number, get in (("970", broken), ("970", lambda path: {}), ("970", lambda path: None), ("970", lambda path: {"draft": None}), ("", broken)):
            with contextlib.redirect_stderr(io.StringIO()):
                draft = changes.still_draft(True, number, get)
            self.assertIs(draft, True)
            outputs = {name: str(value).lower() for name, value in changes.decide("pull_request", ["src/a.cs"], draft).items()}
            needs = {"changes": {"result": "success", "outputs": outputs}, "unit": {"result": "success"}, **{job: {"result": "skipped"} for job in ci_ok.FULL_ONLY}}
            self.assertEqual(1, len(ci_ok.problems(needs)))

    def test_the_workflow_hands_over_the_pull_request(self):
        workflow = (pathlib.Path(__file__).resolve().parents[2] / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        job = workflow.split("\n  changes:\n")[1].split("\n  build:\n")[0]
        for part in ("pull-requests: read", "NUMBER: ${{ github.event.pull_request.number }}", '"$DRAFT" "$NUMBER"'):
            self.assertIn(part, job)
        self.assertEqual(1, workflow.count("pull_request.draft"), "the draft of the event is old by the time a job runs")
        self.assertEqual(1, len(re.findall(r"^concurrency:", workflow, re.MULTILINE)))
        self.assertNotIn("draft", workflow.split("\nconcurrency:\n")[1].split("\npermissions:\n")[0], "one group: a second run beside it would be a second ci-ok of the same commit")


class Proof(unittest.TestCase):
    TREE = "a" * 40

    def find(self, get=None, name=None, fork=False, **run):
        run = {"status": "completed", "conclusion": "success", "path": ".github/workflows/ci.yml", "html_url": "https://run/7"} | run
        artifact = {"name": name or f"tested-{self.TREE}", "workflow_run": {"id": 7, "repository_id": 1, "head_repository_id": 2 if fork else 1}}

        def answer(path):
            return run if path == "actions/runs/7" else {"artifacts": [artifact]}

        with contextlib.redirect_stderr(io.StringIO()):
            return proof.find(self.TREE, get or answer)

    def test_green_full_run_of_the_same_content(self):
        self.assertEqual("https://run/7", self.find())
        self.assertEqual({"code": False, "specs": False, "e2e": False, "portal": False, "pushrelay": False, "quick": False}, changes.decide("push", [], tested="https://run/7"))

    def test_anything_else_is_no_proof(self):
        for conclusion in ("failure", "cancelled", "timed_out", "skipped", "neutral", "action_required", None):
            self.assertIsNone(self.find(conclusion=conclusion), conclusion)
        self.assertIsNone(self.find(status="in_progress", conclusion=None))
        self.assertIsNone(self.find(path=".github/workflows/other.yml"))
        self.assertIsNone(self.find(name="tested-" + "b" * 40))
        self.assertIsNone(self.find(fork=True))
        self.assertIsNone(self.find(get=lambda path: {"artifacts": []}))
        self.assertIsNone(self.find(get=lambda path: {}))

        def broken(path):
            raise OSError("no network")

        self.assertIsNone(self.find(get=broken))

    def test_only_a_push_is_ever_skipped(self):
        self.assertEqual((True, True), tuple(changes.decide("push", [], tested=None)[k] for k in ("code", "e2e")))
        for event in ("schedule", "workflow_dispatch"):
            self.assertTrue(changes.decide(event, [], tested="https://run/7")["code"], event)
        self.assertTrue(changes.decide("pull_request", ["src/a.cs"], tested="https://run/7")["code"])

    def test_proof_comes_last_and_only_from_a_full_run(self):
        workflow = (pathlib.Path(__file__).resolve().parents[2] / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        ci_ok_job = workflow.split("\n  ci-ok:\n")[1]
        steps = re.split(r"^      - ", ci_ok_job, flags=re.MULTILINE)
        self.assertEqual(1, workflow.count("name: tested-"))
        self.assertIn("name: tested-", steps[-1])
        for part in ("success()", "outputs.code == 'true'", "outputs.e2e == 'true'", "outputs.quick != 'true'"):
            self.assertIn(part, steps[-2])


class CiOk(unittest.TestCase):
    def problems(self, changes_result="success", code="true", quick="false", **results):
        needs = {"changes": {"result": changes_result, "outputs": {"code": code, "e2e": code, "specs": "false", "quick": quick}}}
        needs.update({job: {"result": result, "outputs": {}} for job, result in results.items()})
        return ci_ok.problems(needs)

    def test_results(self):
        self.assertEqual(self.problems(service="success", specs="skipped"), [])
        self.assertEqual(self.problems(code="false", service="skipped", e2e="skipped"), [])
        self.assertEqual(self.problems(service="skipped"), ["service: skipped"])
        self.assertEqual(self.problems(service="cancelled"), ["service: cancelled"])
        self.assertEqual(self.problems(code="false", service="failure"), ["service: failure"])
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


class TaskFiles(unittest.TestCase):
    """tools/tasks.py and tools/next-task.py."""

    @staticmethod
    def files(*rows, agents=("claude-atlas",)):
        """rows: (id, deps, owner, status)"""
        files = {f"{tasks.AGENTS}/{name}.md": f"# {name}\n\n- Responsible: Somebody\n- Added: 2026-12-24\n" for name in agents}
        for tid, deps, owner, status in rows:
            files[f"{tasks.TASKS}/{tid}.md"] = (f"# {tid}\n\nSome work\n\n- Spec: REG §4\n- Deps: {deps}\n- Tests: —\n- Issue: #1, #2\n"
                                                f"- Owner: {owner}\n- Status: {status}\n")
        return files

    def problems(self, *rows, **changed):
        return [p.split(": ", 1)[1] for p in tasks.check(self.files(*rows, **changed))]

    def test_good_files_have_no_problem(self):
        self.assertEqual([], self.problems(
            ("T1.07", "—", "claude-atlas/T1.07-registry", "done"), ("T1.07b", "T1.07", "claude-atlas/T1.07b-more", "in progress"),
            ("T1.07b2", "T1.07…T1.07b", "—", "todo"), ("T12.01", "T1.07, T1.07b2", "—", "blocked (vendor docs)")))

    def test_every_mistake_is_named(self):
        done = ("T1.07", "—", "claude-atlas/T1.07-registry", "done")
        for row, text in (
                (("T1.08", "T1.09", "—", "todo"), "dependency T1.09 does not exist"),
                (("T1.08", "T1.07…T1.09", "—", "todo"), "dependency T1.09 does not exist"),
                (("T1.08", "T1.07 and more", "—", "todo"), "Deps must be"),
                (("T1.08", "", "—", "todo"), "deps is empty"),
                (("T1.08", "—", "—", "finished"), "is not a status"),
                (("T1.08", "—", "—", "done"), "has an owner"),
                (("T1.08", "—", "claude-atlas/T1.08-x", "todo"), "is not todo"),
                (("T1.09", "—", "claude-nobody/T1.09-x", "done"), "is not a branch of anybody")):
            self.assertTrue(any(text in p for p in self.problems(done, row)), (row, self.problems(done, row)))
        cycle, = self.problems(done, ("T1.08", "T1.09", "—", "todo"), ("T1.09", "T1.08", "—", "todo"))
        self.assertEqual("T1.08, T1.09.", cycle)

    def test_file_that_is_not_in_the_format(self):
        path = f"{tasks.TASKS}/T1.07.md"
        good = self.files(("T1.07", "—", "—", "todo"))[path]
        for name, text in ((path, good.replace("# T1.07", "# T1.08")), (path, good.replace("- Spec: REG §4\n", "")), (path, good + "- Status: done\n"),
                           (path, good.replace("Some work", "Some work\nand more")), (path, ""), (f"{tasks.TASKS}/notes.md", good), (path + ".orig", good)):
            self.assertEqual(1, len(tasks.check({name: text})), (name, text))

    def test_next_task(self):
        rows = [("T0.16a", "—", "claude-atlas/x", "done"), ("T1.07", "—", "claude-atlas/x", "done"), ("T1.07c", "T1.07", "—", "todo"),
                ("T1.10", "T1.07", "claude-atlas/x", "done"), ("T1.09", "T1.10, T1.07c", "—", "todo"), ("T1.11", "T1.07…T1.10", "—", "todo"),
                ("T10.01", "T0.16a", "—", "todo"), ("T2.01", "—", "—", "blocked")]
        sheet, _, problems = tasks.read(self.files(*rows))
        self.assertEqual([], problems)
        ordered = tasks.in_order(sheet)
        self.assertEqual(["T0.16a", "T1.07", "T1.07c", "T1.10", "T1.09", "T1.11", "T2.01", "T10.01"], [t["id"] for t in ordered])
        self.assertEqual(["T1.07", "T1.07c", "T1.09", "T1.10"], ordered[5]["dep_ids"])
        self.assertEqual(["T1.07c", "T10.01"], [t["id"] for t in next_task.available(ordered, set())])
        started = next_task.started_in("refs/heads/x/T1.07c-y\nrefs/heads/T0.16a-z\nrefs/heads/jules-1/T3.02b2-q")
        self.assertEqual({"T1.07c", "T0.16a", "T3.02b2"}, started)
        self.assertEqual(["T10.01"], [t["id"] for t in next_task.available(ordered, started)])


class E2ePorts(unittest.TestCase):
    """The fixed ports of the E2E stack (tests/e2e/compose/e2e.yml)."""

    ROOT = pathlib.Path(__file__).resolve().parents[2]

    def ports(self, path):
        return {int(port) for port in re.findall(r"127\.0\.0\.1:(\d+):\d+", (self.ROOT / path).read_text(encoding="utf-8"))}

    def test_ports_are_free_on_a_runner(self):
        ports = self.ports("tests/e2e/compose/e2e.yml")
        self.assertEqual(6, len(ports))
        self.assertLess(max(ports), 32768, "Linux takes the ports of outgoing connections from 32768 up")
        self.assertFalse(ports & self.ports("deploy/dev/compose.yml"), "both stacks can run side by side")

    def test_harness_uses_the_ports_of_the_stack(self):
        harness = "".join((self.ROOT / "tests/e2e/harness" / name).read_text(encoding="utf-8") for name in ("infra.ts", "ldap.ts"))
        used = {int(port) for port in re.findall(r"(?:[pP]ort: |127\.0\.0\.1:)(\d+)", harness)}
        self.assertEqual(5, len(used))
        self.assertLessEqual(used, self.ports("tests/e2e/compose/e2e.yml"))


class Audit(unittest.TestCase):
    TODAY = datetime.date(2026, 1, 10)

    def advisory(self, key, severity="high", module="lib", path="src__ui__packages__ui>lib"):
        return {"github_advisory_id": key, "severity": severity, "module_name": module, "vulnerable_versions": "<2",
                "patched_versions": ">=2", "findings": [{"paths": [path]}]}

    def judge(self, everything, runtime=(), exceptions=(), tools_fail=False):
        report = lambda advisories: {"advisories": {str(i): a for i, a in enumerate(advisories)}}
        lines, failed = audit.judge(report(everything), report(runtime), list(exceptions), self.TODAY, tools_fail)
        return "\n".join(lines), failed

    def test_high_fails_in_what_ships_only(self):
        a = self.advisory("A")
        self.assertTrue(self.judge([a], [a])[1])
        self.assertFalse(self.judge([a])[1], "a tool warns")
        self.assertIn("::warning::high lib", self.judge([a])[0])
        low = self.advisory("B", "moderate")
        self.assertFalse(self.judge([low], [low])[1])

    def test_the_nightly_run_fails_for_a_tool_too(self):
        a = self.advisory("A")
        lines, failed = self.judge([a], tools_fail=True)
        self.assertTrue(failed)
        self.assertIn("::error::high lib", lines)
        self.assertFalse(self.judge([self.advisory("B", "moderate")], tools_fail=True)[1])
        entry = {"id": "A", "reason": "not reachable", "until": "2026-01-10"}
        self.assertFalse(self.judge([a], exceptions=[entry], tools_fail=True)[1])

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


class SpecRows(unittest.TestCase):
    TEXT = "## 12. Tests\n\n| Id | Test |\n|---|---|\n| A-U-001…003 | x |\n\n## 13. Tasks\n\n| Task | Sections | Tests |\n|---|---|---|\n| T1.01 | §1 | A-U-001 |\n"

    def test_rows_of_both_tables_and_the_ids_of_a_range(self):
        found = list(spec_tests.rows(self.TEXT))
        self.assertEqual([("Tests", "A-U-001…003"), ("Tasks", "T1.01")], [(r[0], r[3]) for r in found])
        self.assertEqual(["A-U-001", "A-U-002", "A-U-003"], spec_tests.ids(found[0][3]))

    def test_a_moved_row_joins_the_table_of_its_columns(self):
        header = ("| Id | Test |", "|---|---|")
        once = spec_tests.insert("# A · T1.01\n", "Tests", header, "| A-U-004 | y |")
        twice = spec_tests.insert(once, "Tests", header, "| A-U-005 | z |")
        self.assertEqual(["A-U-004", "A-U-005"], [r[3] for r in spec_tests.rows(twice)])
        self.assertEqual(1, twice.count("## Tests"))

    def test_the_specs_have_no_id_defined_twice(self):
        self.assertEqual([], spec_tests.problems(None)[1])

    def untested(self, row, *named, other="done", tasks=None):
        text = self.TEXT.replace("| A-U-001…003 | x |", row)
        tasks = tasks or {"T1.01": ("done", ["A-U-001", "A-U-002", "A-U-003"]), "T1.02": (other, [])}
        return [m.split()[0] for m in spec_tests.untested([("a.md", text)], tasks, set(named))]

    def test_an_id_of_a_finished_task_needs_a_test(self):
        row = "| A-U-001…003 | x |"
        self.assertEqual(["A-U-003"], self.untested(row, "A-U-001", "A-U-002"))
        self.assertEqual([], self.untested(row, "A-U-001", "A-U-002", "A-U-003"))
        # Not of a task that goes on, also where another one is finished; the file of a task counts before the table of the spec.
        both = {"T1.01": ("done", ["A-U-001", "A-U-002"]), "T1.02": ("todo", ["A-U-002", "A-U-003"])}
        self.assertEqual(["A-U-001"], self.untested(row, tasks=both))
        self.assertEqual(["A-U-001"], self.untested(row, tasks={"T1.01": ("done", [])}))
        # A task without a file is an issue.
        self.assertEqual(["A-U-001"], self.untested(row, tasks={"T1.03": ("done", [])}))

    def test_a_row_says_why_an_id_has_no_test(self):
        for text in ("x: tested as B-U-007", "Withdrawn", "Not built: §9", "[machines](../tests/real-machines.md)", "x: with T1.02",
                     "The id is free", "A free number"):
            self.assertEqual([], self.untested(f"| A-U-001 | {text} |", "B-U-007", other="todo"), text)
        # Another id without a test, a task that is finished, and its own id are no reason.
        for text in ("x: tested as B-U-008", "x: with T1.02", "x (A-U-001)", "freely chosen", "x: free text", "free places"):
            self.assertEqual(["A-U-001"], self.untested(f"| A-U-001 | {text} |", "B-U-007"), text)

    def test_a_row_of_several_ids_names_the_one_it_means(self):
        for text, left in (("x (B-U-007)", ["A-U-001", "A-U-002", "A-U-003"]), ("002: B-U-007", ["A-U-001", "A-U-003"]),
                           ("001…002 are free", ["A-U-003"]), ("x → from 002: B-U-007", ["A-U-001"])):
            self.assertEqual(left, self.untested(f"| A-U-001…003 | {text} |", "B-U-007"), text)


class Links(unittest.TestCase):
    def dead(self, text, **others):
        """The dead links of docs/a.md, as (line, target)."""
        files = {"docs/a.md": text, "docs/b.md": "# One\n\n## Two words\n", "src/x.cs": "", **others}
        return [re.match(r"::error file=docs/a.md,line=(\d+)::(.*?): ", m).groups() for m in links.dead(set(files), files.get)]

    def test_files_and_folders_from_the_place_of_the_document_or_the_root(self):
        self.assertEqual([], self.dead("[b](b.md) [c](../src/x.cs#L3) [d](../src/) [e](/docs/b.md) ![f](<b.md> \"title\") [top](..)"))
        self.assertEqual([("1", "c.md"), ("3", "../../b.md"), ("3", "../src/X.cs")], sorted(self.dead("[c](c.md)\n\n[x](../src/X.cs) [y](../../b.md)")))

    def test_anchors_here_and_in_another_document(self):
        self.assertEqual([], self.dead("# Here\n[a](#here) [b](b.md#two-words)"))
        self.assertEqual([("2", "#Here"), ("2", "b.md#two")], self.dead("# Here\n[a](#Here) [b](b.md#two)"))

    def test_every_way_to_write_a_link(self):
        text = "[a][r]\n\n[r]: gone1.md\n<a href=\"gone2.md\">x</a> <img alt='' src='gone3.png'>\n[![p](gone4.png)](gone5.md) [q](gone6(1).md)"
        self.assertEqual([f"gone{n}" for n in range(1, 7)], sorted(target[:5] for _, target in self.dead(text)))

    def test_code_comments_and_other_sites_are_not_links(self):
        text = "```\n[a](gone.md)\n```\n`[a](gone.md)` <!-- [a](gone.md) -->\n[w](https://example.com/gone.md) [m](mailto:a) [h](//example.com)"
        self.assertEqual([], self.dead(text))

    def test_a_lone_backtick_hides_no_link_of_the_next_paragraph(self):
        self.assertEqual([("3", "gone.md")], self.dead("one ` here\n\n[a](gone.md) and ` there"))

    def test_the_anchors_are_those_of_github(self):
        text = ("# 4.1 `Foo.Bar` & *more* — über_all\n## Same\n## Same\n### [Linked](x.md) ##\n<a id=\"own\"></a>\n"
                "```\n# code\n```\n## `a_b` _c_\n")
        self.assertEqual({"41-foobar--more--über_all", "same", "same-1", "linked", "own", "a_b-c"}, links.anchors(text))


if __name__ == "__main__":
    unittest.main()
