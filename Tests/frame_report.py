"""Summarize rendered frame intervals and accumulated UI lock acquisition times."""
import csv
import math
import sys
from pathlib import Path

phases = ("Paused", "RealTime1000", "RealTime20000", "Unlimited")


def percentile(values, fraction):
    return sorted(values)[math.ceil(fraction * len(values)) - 1]


def summarize(folder):
    with (folder / "frames.csv").open(newline="") as stream:
        frames = list(csv.DictReader(stream))
    rows = []
    for phase in phases:
        records = [r for r in frames if r["phase"] == phase]
        if not records:
            raise ValueError(f"Missing phase {phase}")
        elapsed = float(records[-1]["elapsed_s"])
        if elapsed < (4 if phase == "Paused" else 10):
            raise ValueError(f"Incomplete phase {phase}")
        if phase == "Paused":
            start_tick = start_render = 0
        else:
            start_tick = int(previous["tick"])
            start_render = int(previous["rendered"])
        previous = records[-1]
        intervals = [float(r["interval_ms"]) for r in records]
        waits = [float(r["lock_wait_ms"]) for r in records]
        rendered = int(previous["rendered"]) - start_render
        if rendered != len(records):
            raise ValueError(f"{phase} rendered {rendered} out of {len(records)} frames")
        changes = []
        if "published" in previous:
            tick_updates = pin_changes = 0
            for i, record in enumerate(records):
                if int(record["published"]) > int(record["tick"]):
                    raise ValueError("Partial result shown")
                if i == 0:
                    continue
                step = int(record["published"]) - int(records[i-1]["published"])
                if step < 0:
                    raise ValueError("Displayed tick went backwards")
                tick_updates += step > 0
                pin_changes += record["first_pin"] != records[i-1]["first_pin"]
            config = folder / "stimulus.txt"
            idle = config.exists() and "inputHz=0" in config.read_text().splitlines()
            if phase != "Paused" and (not tick_updates or (not idle and not pin_changes)):
                raise ValueError(f"{phase} unresponsive input or publication")
            changes = [tick_updates, pin_changes]
        rows.append([phase, len(records), rendered, elapsed,
                     len(records) / elapsed, (int(previous["tick"]) - start_tick) / elapsed,
                     *[percentile(x, q) for x in (intervals, waits) for q in (.5, .95, .99, 1)],
                     sum(waits) / (10 * elapsed), sum(x > 100 for x in intervals), *changes])
    with (folder / "frame_summary.csv").open("w", newline="") as dest:
        writer = csv.writer(dest)
        writer.writerow(["phase","frames","rendered_delta","seconds","fps","tps",
                         "p50_ms","p95_ms","p99_ms","max_ms","lock_p50_ms","lock_p95_ms",
                         "lock_p99_ms","lock_max_ms","lock_percent","over_100ms"] +
                        (["published_changes","pin_changes"] if "published" in previous else []))
        for row in rows:
            writer.writerow([round(v, 4) if isinstance(v, float) else v for v in row])
            print(f"{folder.name} {row[0]} {row[4]:.2f} FPS {row[5]:.1f} TPS "
                  f"frame p95 {row[7]:.2f} ms, wait p95 {row[11]:.2f} ms, waiting {row[14]:.1f}%")


for name in sys.argv[1:]:
    summarize(Path(name))
