"""Check the traces of a seven-pair -batchBench145 series, then print paired statistics."""
import argparse
import csv
import math
from pathlib import Path
from statistics import median

BASE = Path(__file__).resolve().parent / "scratch"
TIMES = ("open_us", "apply_us", "step_us", "first_us", "total_us", "steady_us", "return_us", "p95_us")
SCENARIOS = [("Snapshot", "4096"), ("SimpleDLS", "65")]


def read(path, player, side, rebind=False):
    if (path / "exit.txt").read_text() != "0" or "SIM_TEST_OK" not in (path / "player.log").read_text():
        raise ValueError(f"{path}: incomplete")
    if (path / "player.sha256").read_bytes() != (player / "player.sha256").read_bytes():
        raise ValueError(f"{path}: wrong build")
    with (path / "batch145.csv").open(newline="") as stream:
        rows = list(csv.DictReader(stream))
    expected = [(m, n, str(i), action) for m, n in SCENARIOS for i in range(9)
                for action in ("control", "wire")]
    if [(r["model"], r["size"], r["run"], r["action"]) for r in rows] != expected:
        raise ValueError(f"{path}: missing or out of order")
    states, data = [], {}
    for r in rows:
        label = (r["model"], r["action"])
        lost = side == "A" and label == ("Snapshot", "wire")
        binds = int(rebind and side == "B" and label == ("Snapshot", "wire"))
        pending = "unbound" if lost else "pending" if binds else "bound"
        if (r["prepared"] != "bound" or r["plan_kept"] != "True" or r["ticks"] != "1024"
                or int(r["revision"]) != int(r["action"] == "wire") or int(r["initial_calls"]) < 1
                or not 0 < int(r["first_done"]) <= 256 or int(r["requests"]) < 4
                or int(r["binds"]) != binds or int(r["attempts"]) != binds
                or r["mixed_kept"] != str(not lost and not binds)
                or r["applied"] != pending or r["stepped"] != pending
                or int(r["first_binds"]) != binds or r["apply_binds"] != "0" or r["step_binds"] != "0"
                or r["first"] != ("unbound" if lost else "bound")
                or r["burst"] != str(not lost) or (int(r["calls"]) > 0) == lost):
            raise ValueError(f"{path}: unexpected execution {r}")
        state = tuple(r[k] for k in ("hash", "pcg", "draws"))
        if not all(state) or (label == ("Snapshot", "wire") and states[-1] != state):
            raise ValueError(f"{path}: control mismatch {r}")
        states.append(state)
        values = {k: float(r[k]) for k in TIMES}
        # Applying an empty queue can take less than a single timer tick.
        if any(not math.isfinite(x) or x < 0 or (x == 0 and k != "apply_us")
               for k, x in values.items()):
            raise ValueError(f"{path}: invalid timing {r}")
        data.setdefault(label, []).append(values)
    result = {}
    for key, samples in data.items():
        result[key] = {k: median(x[k] for x in samples) for k in TIMES}
        result[key]["p95_total_us"] = max(x["total_us"] for x in samples)
        result[key]["steady_tps"] = 1024e6 / result[key]["steady_us"]
    return states, result


def compare(prefix, a, b, output=None, rebind=False):
    results = {}
    for i in range(1, 8):
        states = None
        for side, build in (("A", a), ("B", b)):
            folder = BASE / f"{prefix}-{i}-{side}"
            for name in ("machine.txt", "inputs.sha256"):
                if (folder / name).read_bytes() != (BASE / f"{prefix}-1-A" / name).read_bytes():
                    raise ValueError(f"{folder}: {name}")
            trace, data = read(folder, BASE / build, side, rebind)
            if states is not None and states != trace:
                raise ValueError(f"pair {i}: state mismatch")
            states = trace
            for key, metrics in data.items():
                results.setdefault(key, []).append(metrics)
    if output:
        with output.open("x", newline="", encoding="utf8") as stream:
            writer = csv.writer(stream, delimiter="\t", lineterminator="\n")
            writer.writerow(["model", "action", "run", *next(iter(results.values()))[0]])
            for key, runs in results.items():
                for i, metrics in enumerate(runs):
                    writer.writerow([*key, f"{prefix}-{i//2+1}-{'AB'[i%2]}", *(round(x, 3) for x in metrics.values())])
    for key, runs in results.items():
        print(*key, "A B ratio A-B min max wins odd even")
        for field in runs[0]:
            left = [r[field] for r in runs[::2]]
            right = [r[field] for r in runs[1::2]]
            ratios = [y/x for x, y in zip(left, right)]
            print(field, *(round(x, 5) for x in (
                median(left), median(right), median(ratios), median(x-y for x,y in zip(left,right)),
                min(ratios), max(ratios), sum(x>1 if field.endswith("tps") else x<1 for x in ratios),
                median(ratios[::2]), median(ratios[1::2]))))
        if key[1] == "wire":
            controls = results[key[0], "control"]
            print("recovered/control TPS", median(c["steady_us"]/r["steady_us"]
                  for c,r in zip(controls[1::2],runs[1::2])))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix")
    parser.add_argument("a")
    parser.add_argument("b")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--rebind", action="store_true", help="expect the initial one-rebind prototype")
    compare(**vars(parser.parse_args()))
