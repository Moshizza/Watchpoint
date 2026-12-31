#!/usr/bin/env python3
"""Test shards of the ci workflow (Architecture/README.md §10.1).

Every shard computes the same plan from the same inputs: the list of tests and the measured times. These come from the last full
run of main (the build job puts them into ci-output), else from tools/ci/test-timings.json. A test class or scenario file without a measured time gets a default time, so a new
one always lands in a shard. After the run, "verify" compares the reports of all jobs with the list of all tests.

  shards.py classes   --tests A.json [B.json] --shards 7 --shard 0 --out DIR
                                                                  one shard of these assemblies together: its xunit filter options,
                                                                  one file DIR/<assembly> for each assembly that has classes in it
  shards.py scenarios --list DIR --shards 3 --shard 0       scenario files of one E2E shard;
                                                                  fails for a scenario file that is in no project
  shards.py verify-dotnet --lists DIR --reports DIR               every .NET test ran exactly once
  shards.py verify-e2e --reports DIR                              every E2E scenario ran exactly once
  shards.py timings --reports DIR [--e2e DIR] [--write | --blend FILE --lists DIR [--red]]
                                                                  new times from the reports of a run; --blend: the average of FILE
                                                                  (when it exists) and this run, written to FILE; --red: of a run that
                                                                  failed, so what has no report keeps its time

Standard library only: it runs on the runner's Python.
"""

import argparse
import collections
import datetime
import json
import pathlib
import sys
import xml.etree.ElementTree as ElementTree

TIMINGS = pathlib.Path(__file__).with_name("test-timings.json")
ROOT = pathlib.Path(__file__).resolve().parents[2]
MEASURED = ROOT / "ci-output/test-timings.json"  # Of the last full run of main; only in CI.
SHARDED = {"Watchpoint.IntegrationTests": "integration", "Watchpoint.ContractTests": "contract"}  # Assembly → key in the timings.


# Classes that only prove something when they run at the same time: names with one of these prefixes stay in one shard.
TOGETHER = ("Watchpoint.IntegrationTests.Testing.ParallelIsolation",)  # TST-I-010


ASSEMBLY_START = 10.0  # Seconds to start one more test assembly on a runner, with its containers.


def plan(times, shards, assembly_of=lambda name: None):
    """Longest first, each to the shard that ends first with it: deterministic, within 4/3 of the best plan."""
    units = collections.defaultdict(list)
    for name in sorted(times):
        units[next((prefix for prefix in TOGETHER if name.startswith(prefix)), name)].append(name)
    seconds = {unit: sum(times[name] for name in names) for unit, names in units.items()}
    loads = [0.0] * shards
    assigned = [[] for _ in range(shards)]
    started = [set() for _ in range(shards)]
    for unit in sorted(units, key=lambda u: (-seconds[u], u)):
        assembly = assembly_of(units[unit][0])

        def load_with(i, assembly=assembly, unit=unit):
            return loads[i] + seconds[unit] + (ASSEMBLY_START if started[i] and assembly not in started[i] else 0.0)

        target = min(range(shards), key=lambda i: (load_with(i), i))
        loads[target] = load_with(target)
        started[target].add(assembly)
        assigned[target] += units[unit]
    return assigned, loads


def times_for(names, measured):
    """Measured seconds per name; the average for a name that was never measured."""
    default = sum(measured.values()) / len(measured) if measured else 1.0
    for name in sorted(set(names) - set(measured)):
        print(f"No measured time for {name}: planned with {default:.0f} s.", file=sys.stderr)
    for name in sorted(set(measured) - set(names)):
        print(f"{name} is in {TIMINGS.name} but does not exist any more.", file=sys.stderr)
    return {name: measured.get(name, default) for name in names}


def known_times():
    """The times to plan with: those of main, and the committed ones for a class that main has not measured yet.

    Any doubt about those of main: only the committed ones, which is only a less even plan."""
    committed = json.loads(TIMINGS.read_text(encoding="utf-8"))
    try:
        measured = json.loads(MEASURED.read_text(encoding="utf-8"))
        return {kind: times | {str(name): float(seconds) for name, seconds in measured[kind].items()} for kind, times in committed.items()}
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        print(f"Planned with {TIMINGS.name} of the repository ({error!r}).", file=sys.stderr)
        return committed


def select(names, args, kind_of):
    """The names of one shard. kind_of: name → key in the timings."""
    if not 0 <= args.shard < args.shards:
        raise SystemExit(f"Shard {args.shard} is not one of 0..{args.shards - 1}.")
    if not names:
        raise SystemExit("The list of tests is empty.")
    known = known_times()
    times = {}
    for kind in sorted({kind_of(name) for name in names}):
        times |= times_for({name for name in names if kind_of(name) == kind}, known.get(kind, {}))
    assigned, loads = plan(times, args.shards, kind_of)
    print("Planned seconds per shard: " + ", ".join(f"{load:.0f}" for load in loads), file=sys.stderr)
    if not assigned[args.shard]:
        raise SystemExit(f"Shard {args.shard} has nothing to run: use fewer shards.")
    return sorted(assigned[args.shard])


def read_test_list(path):
    """The JSON array written by `<test assembly> -list full/json` (some assemblies print log lines around it)."""
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        if line.startswith("["):
            return json.loads(line)
    raise SystemExit(f"{path} holds no list of tests.")


def classes(args):
    assembly = {t["Class"]: path.stem for path in map(pathlib.Path, args.tests) for t in read_test_list(path)}
    filters = collections.defaultdict(list)
    for name in select(set(assembly), args, lambda name: SHARDED[assembly[name]]):
        filters[assembly[name]] += ["--filter-class", name]
    folder = pathlib.Path(args.out)
    folder.mkdir(parents=True)
    for name, options in sorted(filters.items()):
        (folder / name).write_text("\n".join(options) + "\n", encoding="utf-8")
        print(f"{name}:", *options[1::2], sep="\n  ")


def scenario_files(listing):
    """Spec file → number of scenarios, from `playwright test --list --reporter=json`."""
    counts = collections.Counter()

    def walk(suite, file):
        file = suite.get("file") or file
        for spec in suite.get("specs", []):
            counts[file] += len(spec["tests"])
        for child in suite.get("suites", []):
            walk(child, file)

    for suite in listing["suites"]:
        walk(suite, None)
    return counts


CONTRACT = "ui-contract"  # The UI contract tests are one unit of the E2E plan.


def e2e_files(folder, kind):
    """Scenario or contract file → number of tests, over every scenarios-<kind>.json and contract-<kind>.json in a folder."""
    counts = collections.Counter()
    for prefix, name in (("", "scenarios"), (CONTRACT + "/", "contract")):
        for path in sorted(pathlib.Path(folder).rglob(f"{name}-{kind}.json")):
            for file, count in scenario_files(json.loads(path.read_text(encoding="utf-8"))).items():
                counts[prefix + file] += count
    return counts


def in_no_project(root, listed):
    """Scenario and contract files on disk that `playwright test --list` does not name: no job would ever run them.

    scenarios/ holds nothing but scenarios, so every .ts file there counts, whatever its name; the contract tests share
    their folder with helpers.
    """
    root = pathlib.Path(root)
    contract = root / "tests/ui/contract"
    files = {path.relative_to(root / "tests/e2e/scenarios").as_posix() for path in (root / "tests/e2e/scenarios").rglob("*.ts")}
    files |= {f"{CONTRACT}/{path.name}" for kind in ("contract", "spec", "test") for path in contract.glob(f"*.{kind}.ts")}
    return sorted(files - set(listed))


def scenarios(args):
    files = e2e_files(args.list, "list")
    problems = [f"::error::{file} is in no Playwright project (testMatch in playwright.config.ts) or holds no test: it would never run."
                for file in in_no_project(ROOT, files)]
    if problems:
        raise SystemExit("\n".join(problems))  # To stderr: stdout is the list of files.
    print("\n".join(select({CONTRACT if f.startswith(CONTRACT + "/") else f for f in files}, args, lambda _: "e2e")))


def executed_tests(reports):
    """(assembly, class, method) → {report file: number of test cases that ran or were skipped with a reason}."""
    ran = collections.defaultdict(collections.Counter)
    for path in sorted(pathlib.Path(reports).rglob("*.xml")):
        for assembly in ElementTree.parse(path).getroot().iter("assembly"):
            name = pathlib.PurePath(assembly.get("name").replace("\\", "/")).stem
            for test in assembly.iter("test"):
                if test.get("result") != "NotRun":
                    ran[name, test.get("type"), test.get("method")][str(path)] += 1
    return ran


def fail_with(problems, summary):
    for problem in problems:
        print(f"::error::{problem}")
    if problems:
        raise SystemExit(1)
    print(summary)


def expected_tests(lists):
    """(assembly, class, method) → number of test cases, from the lists that the build wrote."""
    expected = collections.Counter()
    for path in sorted(pathlib.Path(lists).glob("*.json")):
        for test in read_test_list(path):
            if not test["Explicit"]:
                expected[path.stem, test["Class"], test["Method"]] += 1
    return expected


def verify_dotnet(args):
    expected = expected_tests(args.lists)
    if not expected:
        raise SystemExit("The list of tests is empty.")
    ran = executed_tests(args.reports)
    problems = []
    for key in sorted(expected):
        name = f"{key[1]}.{key[2]}"
        if key not in ran:
            problems.append(f"{name} ran in no job.")
        elif len(ran[key]) > 1:
            problems.append(f"{name} ran in {len(ran[key])} jobs.")
        elif sum(ran[key].values()) < expected[key]:
            problems.append(f"{name}: {sum(ran[key].values())} of {expected[key]} test cases ran.")
    problems += [f"{key[1]}.{key[2]} ran but is not in the list of tests." for key in sorted(set(ran) - set(expected))]
    fail_with(problems, f"All {sum(expected.values())} test cases of {len({key[0] for key in expected})} test assemblies ran, each in one job.")


def expected_scenarios(reports):
    """Scenario or contract file → number of tests: every E2E shard uploads the same list of all of them."""
    shard_folders = sorted({path.parent for path in pathlib.Path(reports).rglob("scenarios-list.json")})
    return e2e_files(shard_folders[0], "list") if shard_folders else {}


def verify_e2e(args):
    expected = expected_scenarios(args.reports)
    if not expected:
        raise SystemExit("No E2E shard uploaded its list of scenarios.")
    ran = e2e_files(args.reports, "result")
    problems = [f"{file}: {ran[file]} of {expected[file]} scenarios ran." for file in sorted(set(expected) | set(ran))
                if ran[file] != expected[file]]
    fail_with(problems, f"All {sum(expected.values())} scenarios and UI contract tests ran, each in one job.")


def incomplete(lists, reports, e2e):
    """Classes and scenario files of which not every test ran. Without the list of tests nobody can tell: then it is every class."""
    expected, ran = expected_tests(lists), {key: sum(files.values()) for key, files in executed_tests(reports).items()}
    names = {key[1] for key in expected if ran.get(key, 0) < expected[key]} if expected else {key[1] for key in ran}
    done = e2e_files(e2e, "result")
    return names | {CONTRACT if file.startswith(CONTRACT + "/") else file for file, count in expected_scenarios(e2e).items() if done[file] < count}


def class_seconds(tests):
    """Shares the wall time of one report out to its classes, so that the classes of a shard add up to the shard.

    tests: (class, start, finish) in seconds from the start of the assembly. Classes that run at the same moment share it equally;
    a moment when no test runs (starting a fixture) counts for the class that starts next.
    """
    spans = {}
    for name, start, finish in tests:
        first, last = spans.get(name, (start, finish))
        spans[name] = (min(first, start), max(last, finish))
    seconds = collections.Counter({name: 0.0 for name in spans})
    moments = sorted({0.0, *(t for span in spans.values() for t in span)})
    for begin, end in zip(moments, moments[1:]):
        running = [n for n, (first, last) in spans.items() if first <= begin and last >= end]
        if not running:
            running = [min((first, n) for n, (first, _) in spans.items() if first >= end)[1]]
        for name in running:
            seconds[name] += (end - begin) / len(running)
    return seconds


def timings(args):
    """New contents of test-timings.json from the reports of a run; the slowest tests go to stderr.

    A class or a scenario file with a failed or missing test says nothing about its time (it may have waited for a limit): it is not blended in."""
    data = json.loads(TIMINGS.read_text(encoding="utf-8")) if TIMINGS.exists() else {}
    measured = collections.defaultdict(collections.Counter)
    slowest = []
    failed = set()
    for path in pathlib.Path(args.reports).rglob("*.xml"):
        for assembly in ElementTree.parse(path).getroot().iter("assembly"):
            tests = [t for t in assembly.iter("test") if t.get("result") != "NotRun"]
            slowest += [(float(t.get("time")), t.get("name")) for t in tests]
            failed |= {t.get("type") for t in tests if t.get("result") == "Fail"}
            kind = SHARDED.get(pathlib.PurePath(assembly.get("name").replace("\\", "/")).stem)
            if kind and tests:
                zero = datetime.datetime.fromisoformat(assembly.get("start-rtf"))

                def at(text, zero=zero):
                    return (datetime.datetime.fromisoformat(text) - zero).total_seconds()

                measured[kind].update(class_seconds([(t.get("type"), at(t.get("start-rtf")), at(t.get("finish-rtf"))) for t in tests]))
    for seconds, name in sorted(slowest, reverse=True)[:40]:
        print(f"{seconds:7.1f} s  {name}", file=sys.stderr)
    for kind, seconds in measured.items():
        data[kind] = {name: round(max(value, 0.1), 1) for name, value in sorted(seconds.items())}
    e2e = collections.Counter()

    def walk(suite, file):
        file = suite.get("file") or file
        for spec in suite.get("specs", []):
            results = [result for test in spec["tests"] for result in test["results"]]
            e2e[file] += sum(result["duration"] for result in results) / 1000
            if any(result["status"] not in ("passed", "skipped") for result in results):
                failed.add(file)
        for child in suite.get("suites", []):
            walk(child, file)

    for path in pathlib.Path(args.e2e or args.reports).rglob("scenarios-result.json"):
        for suite in json.loads(path.read_text(encoding="utf-8"))["suites"]:
            walk(suite, None)
    for path in pathlib.Path(args.e2e or args.reports).rglob("contract-result.json"):
        # The whole run: its files start their nodes in beforeAll, which no test duration includes.
        stats = json.loads(path.read_text(encoding="utf-8"))["stats"]
        e2e[CONTRACT] += stats["duration"] / 1000
        if stats["unexpected"]:
            failed.add(CONTRACT)
    if e2e:
        data["e2e"] = {name: round(seconds, 1) for name, seconds in sorted(e2e.items())}
    if args.blend:
        # One slow run must not turn the plan over; half of a change is in the next plan, three quarters in the one after. What did not run keeps its times.
        blended = pathlib.Path(args.blend)
        old = json.loads(blended.read_text(encoding="utf-8")) if blended.exists() else {}
        failed |= incomplete(args.lists, args.reports, args.e2e or args.reports)
        ran = {*measured, *(["e2e"] if e2e else [])}

        def blend(kind, times):
            before = old.get(kind, {})
            if kind not in ran:
                return before or times
            new = {name: round((seconds + before.get(name, seconds)) / 2, 1) for name, seconds in times.items() if name not in failed}
            # A green run ran everything, so a name that is not in it is gone.
            kept = before if args.red else {name: seconds for name, seconds in before.items() if name in failed}
            return dict(sorted((kept | new).items()))

        data = {kind: blend(kind, times) for kind, times in data.items()}
        blended.parent.mkdir(parents=True, exist_ok=True)
        blended.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    text = json.dumps(data, indent=2) + "\n"
    if args.write:
        TIMINGS.write_text(text, encoding="utf-8")
    else:
        print(text, end="")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(required=True)

    def command(name, action, *options):
        sub = commands.add_parser(name)
        for option in options:
            sub.add_argument(option, required=True, type=int if option.startswith("--shard") else str)
        sub.set_defaults(action=action)
        return sub

    command("classes", classes, "--shards", "--shard", "--out").add_argument("--tests", required=True, nargs="+")
    command("scenarios", scenarios, "--list", "--shards", "--shard")
    command("verify-dotnet", verify_dotnet, "--lists", "--reports")
    command("verify-e2e", verify_e2e, "--reports")
    update = command("timings", timings, "--reports")
    update.add_argument("--e2e")
    update.add_argument("--write", action="store_true")
    update.add_argument("--blend")
    update.add_argument("--lists")
    update.add_argument("--red", action="store_true")
    args = parser.parse_args()
    args.action(args)


if __name__ == "__main__":
    main()
