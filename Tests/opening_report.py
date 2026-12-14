"""Summarise separate cold launches, warm launches and in-process reopens."""
import csv
from pathlib import Path
from statistics import median
import sys

root = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).parent / "V12-Openings"
with (root / "runs.csv").open(encoding="utf-8-sig", newline="") as stream:
    records = list(csv.DictReader(stream))
columns = ("load_project_ms", "first_update_ms", "ready_ms", "frames_while_loading", "compile_ms", "bind_ms", "plan_ms")
maxima = ("ready_ms", "first_update_ms")
interaction = ("accepted_ms", "echo_ms", "step_published_ms")
with_inputs = bool(records and "accepted_ms" in records[0])
if with_inputs:
    for record in records:
        record["first_tick_ms"] = round(float(record["ready_ms"]) + float(record["step_published_ms"]), 3)
    columns += interaction + ("first_tick_ms",)
    maxima += interaction + ("first_tick_ms",)
rows = []
for phase in ("cold", "warm"):
    for kind in ("opening", "reopen"):
        data = [r for r in records if r["phase"] == phase and r["kind"] == kind]
        if not data or sorted(int(r["trial"]) for r in data) != list(range(1, len(data) + 1)):
            raise ValueError(f"Missing trial in {phase} {kind}")
        for r in data:
            if "reused_graphs" in r and int(r["reused_graphs"]) != int(kind == "reopen"):
                raise ValueError(f"Unexpected in-memory reuse in {r}")
            if (int(r["binary_hits"]) > 0) != (phase == "warm" or kind == "reopen" and "reused_graphs" not in r):
                raise ValueError(f"Unexpected image reuse in {r}")
            if int(r["discarded"]) or not int(r["frames_while_loading"]):
                raise ValueError(f"Unexpected build or blocked editor in {r}")
            if with_inputs:
                accepted, echo, step = (float(r[k]) for k in interaction)
                if not (float(r["first_update_ms"]) <= accepted < float(r["ready_ms"])
                        and 0 < echo <= float(r["ready_ms"]) - accepted + .002 and step > 0
                        and int(r["step_tick"]) == (1 if kind == "opening" else 2)):
                    raise ValueError(f"Opening command missing or out of order in {r}")
        result = [phase, kind, len(data)] + [round(median(float(r[k]) for r in data), 3) for k in columns]
        result += [max(float(r[k]) for r in data) for k in maxima]
        print(*result)
        rows.append(result)
if len(set(r[2] for r in rows)) != 1:
    raise ValueError("Incomplete trial group")
with (root / "summary.csv").open("w", newline="") as stream:
    out = csv.writer(stream)
    out.writerow(["phase", "kind", "n"] + ["median_" + k for k in columns] +
                 ["max_" + k for k in maxima])
    out.writerows(rows)
with (root / "intervals.csv").open("w", newline="") as stream:
    out = csv.writer(stream)
    out.writerow(["phase", "trial", "n", "max_ms", "max_wait_ms", "frames_over_100ms"])
    for phase in ("cold", "warm"):
        for trial in range(1, len(data) + 1):
            with (root / f"Trial{trial}" / f"{phase}-frames.csv").open(newline="") as src:
                frames = list(csv.DictReader(src))
            values = [float(r["interval_ms"]) for r in frames]
            if with_inputs:
                if not frames or int(frames[-1]["tick"]) != 2 or int(frames[-1]["published"]) != 2:
                    raise ValueError(f"Missing final publication in {phase} trial {trial}")
                if any(int(r["published"]) > int(r["tick"]) for r in frames):
                    raise ValueError(f"Inconsistent frame in {phase} trial {trial}")
            out.writerow([phase, trial, len(frames), max(values),
                          max(float(r["lock_wait_ms"]) for r in frames), sum(x > 100 for x in values)])
