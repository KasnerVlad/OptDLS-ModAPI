"""Сводка диагностических -verify145. Пример запуска в docs/1.4.5.x docs/Замеры.md."""
import argparse
import csv
from pathlib import Path
from statistics import median


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read(folder, case):
    with (folder / (case + "145.csv")).open(encoding="utf-8-sig", newline="") as stream:
        return list(csv.DictReader(stream))


def ordered(folder):
    rows = read(folder, "ordered-storage")
    require(all(r["local"] == str(int(r["mode"]) != 0) for r in rows), f"{folder}: wrong mode")
    index = {(int(r["size"]), int(r["mode"]), int(r["tick"])): r for r in rows}
    sizes = (1, 61, 62, 63, 64, 129, 513, 4097)
    require(len(rows) == len(index) == len(sizes) * 3 * 46, f"{folder}: incomplete ordered-storage")
    for n in sizes:
        for t in range(46):
            base = index[n, 0, t]
            for mode in (1, 2):
                row = index[n, mode, t]
                for field in ("ops", "hash", "metadata", "draws", "pcg"):
                    require(row[field] == base[field], f"{folder} {n}/{mode}/{t}: {field}")
    return index


def sections(folder):
    rows = read(folder, "sections-saved")
    data = {(r["model"], int(r["size"]), r["local"], int(r["tick"])): r for r in rows}
    require(len(rows) == len(data) == 264, f"{folder}: incomplete sections-saved")
    result = {}
    for model in ("SimpleDLS", "Snapshot"):
        for size in (1, 65, 513):
            for phase in (3, 13):
                a, b, stable, switched = [], [], [], []
                for tick in range(phase, 221, 20):
                    full = data[model, size, "False", tick]
                    local = data[model, size, "True", tick]
                    require(all(full[k] == local[k] for k in ("hash", "ops")), f"{folder}: {model}/{size}/{tick}")
                    if model == "Snapshot":
                        require(local["touched"] == "6", f"{folder}: snapshot section size")
                    a.append(float(local["apply_us"]))
                    b.append(float(local["edit_us"]))
                    # VerifySections145 sets the shared input to (tick / 3) & 1.
                    (stable if tick % 3 else switched).append(b[-1] - a[-1])
                result[model, size, phase] = median(a), median(b), median(stable), median(switched)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folders", nargs="+", type=Path)
    folders = parser.parse_args().folders
    require(len({f.resolve() for f in folders}) == len(folders), "duplicate run")
    for f in folders:
        require("SIM_TEST_OK" in (f / "player.log").read_text(encoding="utf-8-sig", errors="replace"), f)
        for name in ("inputs.sha256", "machine.txt"):
            require((f / name).read_bytes() == (folders[0] / name).read_bytes(), f"{f}: {name}")
    runs = [ordered(f) for f in folders]
    print(f"runs={len(runs)}, matched ordered rows={len(runs)*8*46*2}")
    print("size tick ordered[min,max] executed[min,max] apply_us total_us [min,max] full_us")
    for n in (129, 513, 4097):
        for t in range(39, 45):
            rows = [run[n, 2, t] for run in runs]
            def limits(field):
                values = [float(r[field]) for r in rows]
                return f"[{min(values):g},{max(values):g}]"
            print(n, t, limits("ordered"), limits("executed"),
                  median(float(r["apply_us"]) for r in rows),
                  median(float(r["total_us"]) for r in rows), limits("total_us"),
                  median(float(run[n, 0, t]["total_us"]) for run in runs))
    sec = [sections(f) for f in folders]
    print("saved sections, 3=add, 13=remove, median of process medians, us: apply total after_stable after_switched")
    for key in sec[0]:
        print(*key, *(round(median(col), 2) for col in zip(*(r[key] for r in sec))))
    for case in ("mixed-sections", "mixed-wire-updates", "bus", "feedback", "transfers", "layout"):
        reference = read(folders[0], case)
        require(reference and all(read(f, case) == reference for f in folders[1:]), f"check {case}")
        print(f"{case}: {len(reference)} rows per run")


if __name__ == "__main__":
    main()
