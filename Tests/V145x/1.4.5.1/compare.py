"""Compare seven alternating pairs of -portBench145 4097 runs."""
import argparse
import csv
import math
from pathlib import Path
from statistics import median


def read(path, build):
    if (path / "exit.txt").read_text() != "0" or "SIM_TEST_OK" not in (path / "player.log").read_text():
        raise ValueError(f"{path}: failed process")
    if (path / "player.sha256").read_bytes() != (build / "player.sha256").read_bytes():
        raise ValueError(f"{path}: unexpected Player")
    with (path / "ports145.csv").open(newline="") as stream:
        rows = list(csv.DictReader(stream))
    keys = [(str(i), action, "4097") for i in range(31) for action in actions]
    if [(r["run"], r["action"], r["size"]) for r in rows] != keys:
        raise ValueError(f"{path}: wrong scenario or truncated CSV")
    for r in rows:
        if not all(r.get(k) for k in ("hash", "metadata", "draws", "pcg")):
            raise ValueError(f"{path}: missing state at {r['run']}/{r['action']}")
        for k in timings:
            value = float(r[k])
            if not math.isfinite(value) or value < 0 or (k != "apply_us" and value == 0):
                raise ValueError(f"{path}: invalid {k} at {r['run']}/{r['action']}")
    return rows


actions = ("add", "remove", "repeat-add", "repeat-remove", "control")
timings = ("apply_us", "step_us", "total_us", "batch_us", "repeat_us", "end_us", "open_us")


def metrics(rows, action):
    samples = [row for row in rows if row["action"] == action]
    def values(field):
        return [float(r[field]) for r in samples]
    result = {k: median(values(k)) for k in timings}
    for key in ("total_us", "step_us"):
        result["p95_" + key] = sorted(values(key))[math.ceil(len(samples)*.95)-1]
    result["repeat_tps"] = 5e6*len(samples)/sum(values("repeat_us"))
    return result


def compare(base, prefix, builds, output=None):
    pairs = []
    for i in range(1, 8):
        a, b = [base / f"{prefix}-{i}-{side}" for side in "AB"]
        for name in ("inputs.sha256", "machine.txt"):
            if (a / name).read_bytes() != (b / name).read_bytes():
                raise ValueError(f"{i}: {name}")
        left, right = [read(path, base / build) for path, build in zip((a, b), builds)]
        for x, y in zip(left, right):
            for key in ("hash", "metadata", "draws", "pcg"):
                if x[key] != y[key]:
                    raise ValueError(f"{i}/{x['run']}/{x['action']}: {key}")
            if x["action"] != "control" and (x["ordered"] != "4097" or y["ordered"] != "0" or y["executed"] != "0"):
                raise ValueError(f"{i}: wrong path")
        pairs.append((left, right))
    if output:
        with output.open("x", newline="", encoding="utf8") as stream:
            writer = csv.writer(stream, delimiter="\t", lineterminator="\n")
            writer.writerow(["run", "action", *metrics(pairs[0][0], actions[0])])
            for i, pair in enumerate(pairs, 1):
                for side, rows in zip("AB", pair):
                    for action in actions:
                        writer.writerow([f"{prefix}-{i}-{side}", action,
                                         *(round(x, 3) for x in metrics(rows, action).values())])
    for action in actions:
        data = [(metrics(x, action), metrics(y, action)) for x, y in pairs]
        print(action, "A B B/A A-B min max wins odd even")
        for k in data[0][0]:
            vals = [(x[k], y[k]) for x, y in data]
            ratios = [y/x for x, y in vals]
            print(k, *(round(x, 5) for x in (
                median(x for x, _ in vals), median(y for _, y in vals), median(ratios),
                median(x-y for x, y in vals), min(ratios), max(ratios),
                sum((r > 1 if k.endswith("tps") else r < 1) for r in ratios),
                median(ratios[::2]), median(ratios[1::2]))))
            if k == "total_us":
                print("pairs", *[f"{x:g}/{y:g}" for x, y in vals])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix")
    parser.add_argument("builds", nargs=2)
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    compare(Path(__file__).resolve().parent / "scratch", args.prefix, args.builds, args.output)
