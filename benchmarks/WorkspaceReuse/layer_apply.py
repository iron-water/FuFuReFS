#!/usr/bin/env python3
"""Run the optional in-process LayerFS comparison on a local Linux filesystem."""
import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
import select
import shutil
import subprocess
import sys
import tempfile
import time


def payload(i, label):
    return f"{i:08X}{label:08X}".encode("ascii") + b"x" * 1008


def check_export(folder, files, dirty, cycles):
    expected_dirs = {f"d{i}" for i in range((files + 99) // 100)}
    entries = list(folder.rglob("*"))
    if any(p.is_symlink() for p in entries) or len(entries) != files + len(expected_dirs):
        raise ValueError("Unexpected export entries")
    if {p.relative_to(folder).as_posix() for p in entries if p.is_dir()} != expected_dirs:
        raise ValueError("Unexpected export directories")
    digest = hashlib.sha256()
    for i in range(files):
        path = folder / f"d{i // 100}/f{i}"
        if not path.is_file() or (data := path.read_bytes()) != payload(i, cycles if i < dirty else 0):
            raise ValueError(f"Unexpected bytes at {path}")
        digest.update(hashlib.sha256(data).hexdigest().upper().encode("ascii"))
    return digest.hexdigest().upper()


def compile_driver(release, work):
    deps = release / "deps"
    driver = work / "layer-apply"
    command = ["rustc", "--edition=2021", "-O", str(Path(__file__).with_suffix(".rs").resolve()),
               "-L", f"dependency={deps}", "-o", str(driver)]
    for name in ("layerfs_api", "layerfs_protocol"):
        paths = list(deps.glob(f"lib{name}-*.rlib"))
        if len(paths) != 1:
            raise ValueError(f"Expected one {name} build in {deps}. Use a clean Cargo target directory.")
        command.extend(["--extern", f"{name}={paths[0]}"])
    subprocess.run(command, cwd=work, check=True)
    return driver


def run(args, work, output):
    release = args.release.resolve()
    driver = compile_driver(release, work)
    root = work / "private"
    env = {k: v for k, v in os.environ.items() if not k.startswith("LAYERFS_")}
    env.update(LAYERFS_ROOT=str(root), LAYERFS_CALLER="bench", PATH=str(release) + os.pathsep + env["PATH"])

    def cli(*argv):
        data = subprocess.check_output([str(release / "layerfs"), *argv, "--json"],
                                       cwd=work, env=env, stdin=subprocess.DEVNULL, timeout=300)
        return json.loads(data)

    seed = work / "seed"
    for i in range(args.files):
        path = seed / f"d{i // 100}/f{i}"
        if i % 100 == 0:
            path.parent.mkdir(parents=True)
        path.write_bytes(payload(i, 0))
    begin = time.perf_counter()
    home = cli("home", "init")
    if not Path(home["home"]).resolve().is_relative_to(root) or cli("store", "list")["items"]:
        raise RuntimeError("A fresh private LayerFS home is required")
    cli("store", "create", "apply")
    initial = cli("project", "init", "apply/tree", str(seed))["commit"]
    print(f"Shared seed: {(time.perf_counter() - begin) * 1000:.3f} ms", file=sys.stderr)
    writer = csv.writer(output)
    writer.writerow(["round", "dirty", "files", "cycles", "branch_ms", "first_edit_publish_ms",
                     "next_edit_publish_ms", "total_ms", "verify_ms", "content_sha256", "head"])
    with subprocess.Popen([str(driver)], text=True, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          cwd=work, env=env) as sdk:
        try:
            for r in range(1, args.rounds + 1):
                for d in args.dirty:
                    branch = f"r{r}-d{d}"
                    print(branch, d, args.cycles, initial, file=sdk.stdin, flush=True)
                    if not select.select([sdk.stdout], [], [], 300)[0]:
                        raise TimeoutError(f"No SDK response for {branch}")
                    reply = sdk.stdout.readline().split()
                    if len(reply) != 5:
                        raise RuntimeError(f"Invalid SDK response for {branch}: {reply!r}")
                    head, fork, first, later, total = reply
                    begin = time.perf_counter()
                    export = work / "export"
                    cli("project", "export", "apply/tree", str(export), "--branch", branch)
                    if cli("branch", "get", "apply/tree", branch)["commit"] != head or \
                       cli("branch", "get", "apply/tree", "main")["commit"] != initial:
                        raise ValueError("Unexpected branch head")
                    digest = check_export(export, args.files, d, args.cycles)
                    shutil.rmtree(export)
                    verify = (time.perf_counter() - begin) * 1000
                    writer.writerow([r, d, args.files, args.cycles, fork, first, later, total, f"{verify:.3f}", digest, head])
                    output.flush()
            sdk.stdin.close()
            if sdk.wait(timeout=60) != 0:
                raise RuntimeError("SDK process failed")
        finally:
            if sdk.poll() is None:
                sdk.kill()
    cli("store", "remove", "apply")
    if cli("store", "list")["items"]:
        raise RuntimeError("Private store was not removed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("release", type=Path, help="dedicated Cargo target's release directory")
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--parent", type=Path, default=Path.home())
    parser.add_argument("--rounds", default=4, type=int)
    parser.add_argument("--cycles", default=3, type=int)
    parser.add_argument("--files", default=10000, type=int)
    parser.add_argument("--dirty", default="1,10,100", type=lambda s: [int(d) for d in s.split(",")])
    options = parser.parse_args()
    if min(options.files, options.cycles, options.rounds, *options.dirty) < 1 or max(options.dirty) > options.files \
            or len(set(options.dirty)) != len(options.dirty):
        parser.error("Expected positive counts and distinct dirty counts no greater than files")
    with tempfile.TemporaryDirectory(dir=options.parent.resolve(), prefix="ff-sdk-") as temp:
        with options.out.open("x", newline="", encoding="utf-8") as file:
            run(options, Path(temp), file)
