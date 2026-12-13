"""Verify the periodic SimpleDLS probe against an instrumented v1.1 run."""
import csv
import sys
from pathlib import Path
from statistics import median

base = Path(__file__).resolve().parent
folders = [Path(p) for p in sys.argv[1:]] or [base / ("V12-" + s) for s in ("Before", "Static", "After")]
keys = [(case, t) for case in ("idle", "drive") for t in range(1, 1003)]
reference = {}
summary = []
for folder in folders:
    if (folder / "inputs.sha256").read_bytes() != (folders[0] / "inputs.sha256").read_bytes():
        raise ValueError(f"{folder.name} changed chip files")
    with (folder / "order.csv").open(newline="") as src:
        rows = list(csv.DictReader(src))
    if [(r["scenario"], int(r["tick"])) for r in rows] != keys:
        raise ValueError(f"{folder.name} missing, repeated or unordered samples")
    data = dict(zip(keys, rows))
    if not reference:
        reference = data
    checked = 0
    for k, row in data.items():
        for field in ("hash", "pcg", "draws", "ranks"):
            if row[field] != reference[k][field]:
                raise ValueError(f"{folder.name} {k} {field} mismatch")
        sampled = k[1] <= 3 or k[1] % 100 in (99, 0, 1, 2)
        if bool(int(row["hash"], 16)) != sampled:
            raise ValueError(f"{folder.name} {k} invalid hash coverage")
        checked += sampled
        if folder != folders[0] and k[1] > 1 and int(row["ordered_children"]):
            raise ValueError(f"{folder.name} unexpected full traversal at {k}")
    print(folder.name, len(data), "PCG/RNG checks,", checked, "state checks")
    for case in ("idle", "drive"):
        for tick in (99, 100, 101, 102):
            samples = [data[case, tick + 100 * i] for i in range(10)]
            if folder != folders[0] and tick == 102 and any(r["event_ops"] == r["ranks"] for r in samples):
                raise ValueError(f"{folder.name} unnecessary full activation")
            summary.append([folder.name, case, tick, samples[0]["us"]] +
                           [round(median(float(r[f]) for r in samples), 3)
                            for f in ("us", "ordered_children", "event_ops", "links")])
with (folders[-1] / "order-summary.csv").open("w", newline="") as dst:
    out = csv.writer(dst)
    out.writerow(["stage", "scenario", "first_tick", "first_us", "median_us",
                  "median_ordered_children", "median_event_ops", "median_links"])
    out.writerows(summary)
