#!/usr/bin/env python3
"""Check both SDK runs against the specified workload before summarizing. Only Python stdlib required."""
import argparse
import csv
import hashlib
import math
from pathlib import Path
from statistics import median


def expected_sha(files, dirty, cycles):
    result = hashlib.sha256()
    for i in range(files):
        label = cycles if i < dirty else 0
        data = (b"%08X%08X" % (i, label)).ljust(1024, b"x")
        result.update(hashlib.sha256(data).hexdigest().upper().encode("ascii"))
    return result.hexdigest().upper()


def load(path, arms, args, expected, *, windows):
    samples = {(arm, d): {} for arm in arms for d in args.dirty}
    with path.open(encoding="utf-8-sig", newline="") as f:
        for number, row in enumerate(csv.DictReader(f), 2):
            label = f"{path}:{number}"
            r, d = int(row["round"]), int(row["dirty"])
            arm = row["arm"] if windows else "layer"
            slot = samples.get((arm, d))
            if slot is None or int(row["files"]) != args.files or int(row["cycles"]) != args.cycles:
                raise ValueError(f"{label} unexpected workload")
            if row["content_sha256"] != expected[d]:
                raise ValueError(f"{label} digest {row['content_sha256']} differs from expected {expected[d]}")
            if windows:
                if (row["verified"] != "True" or int(row["verify_files"]) != args.files or int(row["bytes"]) != 1024
                        or int(row["publishes"]) != args.cycles or int(row["mods"]) != d * args.cycles):
                    raise ValueError(f"{label} incomplete work or verification")
                if r <= 0 and row["warmup"] == "True":
                    continue
                if row["warmup"] != "False":
                    raise ValueError(f"{label} invalid warmup flag")
            elif not row["head"]:
                raise ValueError(f"{label} missing commit")
            if r < 1 or r > args.rounds or r in slot:
                raise ValueError(f"{label} unexpected or duplicate round {r}")
            times = [float(row[key + "_ms"]) for key in ("branch", "first_edit_publish", "next_edit_publish", "total", "verify")]
            if any(not math.isfinite(t) or t < 0 for t in times) or times[3] <= 0:
                raise ValueError(f"{label} invalid timing")
            branch, first, later, total, verify = times
            slot[r] = (branch, first, later, first + later, total, verify)
    for key, rows in samples.items():
        if len(rows) != args.rounds:
            raise ValueError(f"{path} missing rounds for {key}")
    return samples


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("windows", type=Path)
    parser.add_argument("layer", type=Path)
    parser.add_argument("--files", type=int, default=10000)
    parser.add_argument("--cycles", type=int, default=3)
    parser.add_argument("--rounds", type=int, default=4)
    parser.add_argument("--dirty", type=lambda s: [int(d) for d in s.split(",")], default="1,10,100")
    parser.add_argument("--arms", type=lambda s: s.split(","), default="cold,fixed,live,logical")
    args = parser.parse_args()
    if (min(args.files, args.cycles, args.rounds, *args.dirty) < 1 or max(args.dirty) > args.files
            or len(set(args.dirty)) != len(args.dirty) or len(set(args.arms)) != len(args.arms)
            or "logical" not in args.arms or not set(args.arms) <= {"cold", "fixed", "live", "logical", "shared"}):
        parser.error("Expected a positive workload with distinct dirty counts and arms including logical")
    expected = {d: expected_sha(args.files, d, args.cycles) for d in args.dirty}
    data = load(args.windows, args.arms, args, expected, windows=True)
    data.update(load(args.layer, ["layer"], args, expected, windows=False))
    print("dirty,arm,branch_ms,first_ms,later_ms,publish_ms,total_ms,verify_ms,min_total_ms,max_total_ms,content_sha256")
    for d in args.dirty:
        for arm in [*args.arms, "layer"]:
            rows = list(data[arm, d].values())
            totals = [row[4] for row in rows]
            metrics = [*map(median, zip(*rows)), min(totals), max(totals)]
            print(d, arm, *(f"{v:.3f}" for v in metrics), expected[d], sep=",")


if __name__ == "__main__":
    main()
