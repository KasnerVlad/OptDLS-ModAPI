"""Validate release v1.2 against previous stored traces and show timing deltas."""
import csv
from pathlib import Path
from statistics import median
import sys


def rows(path):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        return list(csv.DictReader(stream))


def check(condition, message):
    if not condition:
        raise ValueError(message)


root = Path(__file__).resolve().parent
target = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else root / "V12-Verified"
checks = (target / "opening-checks.txt").read_text()
for label in ("Shared slots", "full circuit batches", "Unknown extension", "Lazy LUT",
              "Binary image", "Rewire while loading"):
    check(label in checks, f"missing {label}")
check("Live=0 Trees=0 Calendars=0" in (target / "burst.txt").read_text(), "live kernel resources")
for directory in sys.argv[2:]:
    extra = Path(directory)
    check("Reused a compiled graph" in (extra / "opening-checks.txt").read_text(), "missing reopen test")
    check("Live=0 Trees=0 Calendars=0" in (extra / "burst.txt").read_text(), "live resources after reopen")
    tails = rows(extra / "tails.csv")
    widths = (1, 2, 31, 63, 64, 65, 127, 128, 129)
    cases = {(r["burst"], int(r["width"])): r for r in tails}
    check(len(tails) == len(cases) == 2 * len(widths), "missing or duplicate tail test")
    for w in widths:
        scalar, burst = (cases[b, w] for b in ("False", "True"))
        check(int(scalar["checks"]) == 70 * w and
              all(scalar[k] == burst[k] for k in ("groups", "changes", "checks")), f"tail mismatch {w}")
    conflicts = rows(extra / "conflicts.csv")
    drivers={6:(2,3,64),10:(2,3,15,64,65),12:(1,2,3,15,64,65)}.get(len(conflicts))
    check(drivers is not None,"unexpected driver coverage")
    check(len(conflicts) == 2*len(drivers) and {(r["model"], int(r["drivers"])) for r in conflicts} ==
          {(m, d) for m in ("SimpleDLS", "Snapshot") for d in drivers}, "missing conflict tests")
    for r in conflicts:
        check(int(r["ticks"]) == 205 and (r["model"] != "Snapshot" or int(r["reused"]) > 0),
              "conflict test incomplete")
    print(extra.name, "reopen, Pack64 tail and conflict checks passed")
kernel = rows(target / "kernel.csv")
check({(r["burst"], int(r["width"])) for r in kernel} ==
      {(b, w) for b in ("False", "True") for w in (2, 31, 63, 64)}, "incomplete pack cases")
for row in kernel:
    check([int(row[k]) for k in ("first_ranks", "idle_ranks", "one_ranks", "active_lanes")] ==
          [2, 0, 2, 2], "packed frontier")
order = rows(target / "local-order.csv")
check(sum(int(r["ticks"]) for r in order) == 3609 and
      all(int(r["swaps_detected_by_tick"]) and not int(r["periodic_ordered_children"]) for r in order),
      "local order coverage")
results = []
for stage, ref in (("07", "Baseline/01.trace"), ("07-snapshot", "Compiler/01-snapshot.trace")):
    actual = (target / (stage + ".trace")).read_text().splitlines()
    check(actual == (root / ref).read_text().splitlines(), stage + " trace mismatch")
    print(stage, len(actual), "trace rows matched")
    base = rows(root / "V12-Regression" / (stage + ".csv"))
    updated = rows(target / (stage + ".csv"))
    for chip in dict.fromkeys(r["chip"] for r in base):
        a, b = ([r for r in samples if r["chip"] == chip] for samples in (base, updated))
        check(len(a) == len(b) == 7, chip + " incomplete")
        result = [stage, chip]
        for field in ("tps", "p95_us"):
            x, y = (median(float(r[field]) for r in samples) for samples in (a, b))
            result += [x, y, round(100 * (y / x - 1), 2) if x else ""]
        results.append(result)
with (target / "vs-pretests.csv").open("w", newline="") as stream:
    out = csv.writer(stream)
    out.writerow(["stage", "chip", "pretests_tps", "tps", "tps_change_percent",
                  "pretests_p95_us", "p95_us", "p95_change_percent"])
    out.writerows(results)
print("Kernel, edits, binary cache, extensions, feedback and stage 07 checks passed")
