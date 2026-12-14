#!/usr/bin/env python3
"""Materialise the pinned LayerPair input trees and their expected-change plan.

Usage:
    python3 -B benchmarks/LayerPair/fixtures.py <suite-root> <fixtures-dir> <exchange-dir>

`<suite-root>` is the read-only upstream `layerfs-benchmark` checkout; this
script only *imports* it (`shared.src.generators` plus the six `cases.py`
modules) and never writes into it.  `<fixtures-dir>` and `<exchange-dir>` are
created fresh (absent or empty).

Outputs:
    <fixtures-dir>/<tree>/...   one real input per reusable upstream tree
    <exchange-dir>/plan.json    one row per selected case: upstream command,
                                budgets and the before/after tree digests
    <exchange-dir>/fixtures.tar uncompressed tar of every input tree, ready to
                                be unpacked on the Windows side

Everything is a pure function of the upstream suite: no host paths, clocks or
timings leak into `plan.json`, so it can be rebuilt deterministically.

Tree digest contract (`tree_digest`):

    For every entry, in ASCII lexicographic order of its relative path
    (relative paths use `/`, no leading `./`, no trailing slash):
        directory -> UTF-8 b"D " + rel + b"\\n"
        file      -> UTF-8 b"F " + rel + b"\\n", then the raw 32 SHA-256 bytes
    All of it is fed incrementally into one SHA-256, returned as lowercase hex.
    Symlinks are neither followed nor hashed.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import sys
import tarfile
from types import ModuleType
from typing import Any

_CHUNK = 1024 * 1024

# Reusable input trees (names mirror the upstream input-cache layout).
_TINY_TREE = "tiny-tree-{count}"
_DIR_OPS_TREE = "dir-ops-tree-10k"
_LARGE_TREE = "large-file-{size}"
_PSEUDO_TREE = "pseudo-tree-10k"
_PSEUDO_TREE_BIG = "fr-tree-10000-big"
_EMPTY_TREE = "empty-dir"

_TINY_COUNTS = (1_000, 10_000)
_LARGE_SIZES = (1_048_576, 104_857_600)
_LEAF_BYTES = 4096

# Leaf suite name -> upstream `cases.py` module, in plan order.
_CASE_MODULES: tuple[tuple[str, str], ...] = (
    ("tiny-files-read", "fs-workspace-one-shot/tiny-files-read/src/cases.py"),
    ("tiny-files-write", "fs-workspace-one-shot/tiny-files-write/src/cases.py"),
    ("directory-ops", "fs-workspace-one-shot/directory-ops/src/cases.py"),
    ("large-file-edit", "fs-workspace-one-shot/large-file-edit/src/cases.py"),
    ("repeat-cycles", "fs-workspace-lifecycle/repeat-cycles/src/cases.py"),
    ("file-reads", "fs-store-calls/file-reads/src/cases.py"),
)

_TINY_SIZES = ("1k", "10k")

# Commands whose effect the plan encodes; pinned so upstream drift fails loudly.
_COMMAND_T4 = "for i in 0 1 2 3 4 5 6 7 8 9; do echo x >> d0/f$i; done"
_COMMAND_T6 = "find . -type f -delete"
_COMMAND_N1 = "mv tree tree2"
_COMMAND_N2 = "rm -rf tree"
_COMMAND_W2 = "echo 'cycle {i}' >> d000/f001.py"


@dataclass
class TreeState:
    """Virtual tree: directory names plus the raw SHA-256 digest of each file."""

    dirs: set[str]
    files: dict[str, bytes]

    @classmethod
    def scan(cls, root: Path) -> "TreeState":
        state = cls(dirs=set(), files={})
        pending: list[tuple[str, Path]] = [("", Path(root))]
        while pending:
            prefix, directory = pending.pop()
            with os.scandir(directory) as entries:
                for entry in entries:
                    if entry.is_symlink():
                        continue  # never follow or hash links
                    rel = prefix + entry.name
                    if entry.is_dir(follow_symlinks=False):
                        state.dirs.add(rel)
                        pending.append((rel + "/", Path(entry.path)))
                    elif entry.is_file(follow_symlinks=False):
                        state.files[rel] = _file_digest(Path(entry.path))
        return state

    def clone(self) -> "TreeState":
        return TreeState(dirs=set(self.dirs), files=dict(self.files))

    def digest(self) -> str:
        digest = hashlib.sha256()
        for rel in sorted(set(self.dirs) | set(self.files), key=lambda name: name.encode("utf-8")):
            if rel in self.files:
                digest.update(b"F " + rel.encode("utf-8") + b"\n")
                digest.update(self.files[rel])
            else:
                digest.update(b"D " + rel.encode("utf-8") + b"\n")
        return digest.hexdigest()


def tree_digest(root: Path) -> str:
    """Return the lowercase hex tree digest of `root` (see the module docstring)."""
    return TreeState.scan(Path(root)).digest()


def _file_digest(path: Path) -> bytes:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while True:
            chunk = handle.read(_CHUNK)
            if not chunk:
                break
            digest.update(chunk)
    return digest.digest()


def _file_sha256(path: Path) -> str:
    return _file_digest(path).hex()


def _fresh_dir(path: Path) -> Path:
    if path.exists():
        if not path.is_dir():
            raise SystemExit(f"not a directory: {path}")
        if any(path.iterdir()):
            raise SystemExit(f"must be an empty or absent directory: {path}")
    else:
        path.mkdir(parents=True)
    return path


def _expect(actual: Any, expected: Any, label: str) -> None:
    if actual != expected:
        raise SystemExit(f"upstream {label} changed: {actual!r} != {expected!r}")


def _load_module(path: Path, name: str) -> ModuleType:
    module_name = f"_layer_pair_{name.replace('-', '_')}"
    spec = importlib.util.spec_from_file_location(module_name, path)
    if spec is None or spec.loader is None:
        raise SystemExit(f"cannot load upstream cases module: {path}")
    module = importlib.util.module_from_spec(spec)
    # `from __future__ import annotations` + @dataclass needs the module registered.
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


def _select_cases(suite_root: Path) -> dict[str, list[Any]]:
    """Filter the pinned upstream `build_cases()` rows down to the LayerPair batch."""
    selected: dict[str, list[Any]] = {}
    for suite, relative in _CASE_MODULES:
        module = _load_module(suite_root / relative, suite)
        rows: list[Any] = []
        for case in module.build_cases():
            if suite == "tiny-files-read":
                if case.case in ("T1", "T2", "T3") and case.size_label in _TINY_SIZES:
                    rows.append(case)
            elif suite == "tiny-files-write":
                if case.case in ("T4", "T5", "T6") and case.size_label in _TINY_SIZES:
                    rows.append(case)
            elif suite == "directory-ops":
                rows.append(case)
            elif suite == "large-file-edit":
                rows.append(case)
            elif suite == "repeat-cycles":
                if case.case == "W2":
                    rows.append(case)
            elif suite == "file-reads":
                if case.case == "FR1":
                    rows.append(case)
            else:  # pragma: no cover - table above is exhaustive
                raise SystemExit(f"unhandled suite {suite}")
        selected[suite] = rows
    return selected


def _build_fixtures(fixtures: Path, generators: ModuleType) -> None:
    """Generate exactly one real input per reusable tree, using only upstream generators."""
    for count in _TINY_COUNTS:
        generators.generate_tiny_files_tree(fixtures / _TINY_TREE.format(count=count), count)
    # N1/N2 operate on a `tree/` subdirectory of the mounted root.
    generators.generate_tiny_files_tree(fixtures / _DIR_OPS_TREE, 10_000, subdir="tree")
    for size in _LARGE_SIZES:
        target = fixtures / _LARGE_TREE.format(size=size)
        target.mkdir(parents=True, exist_ok=True)
        generators.generate_openssl_random_file(
            target / "big", size, key_hex=generators.BIG_KEY_HEX, iv_hex=generators.BIG_IV_HEX
        )
        generators.generate_openssl_random_file(
            target / "patch", _LEAF_BYTES, key_hex=generators.PATCH_KEY_HEX, iv_hex=generators.PATCH_IV_HEX
        )
    generators.generate_pseudo_code_tree(fixtures / _PSEUDO_TREE, 10_000, seed=1)
    generators.generate_pseudo_code_tree(fixtures / _PSEUDO_TREE_BIG, 10_000, seed=1, include_big_txt=True)
    (fixtures / _EMPTY_TREE).mkdir()


def _check_fixtures(fixtures: Path, states: dict[str, TreeState]) -> None:
    expected = {
        _TINY_TREE.format(count=1_000): 1_000,
        _TINY_TREE.format(count=10_000): 10_000,
        _DIR_OPS_TREE: 10_000,
        _PSEUDO_TREE: 10_000,
        _PSEUDO_TREE_BIG: 10_001,
        _LARGE_TREE.format(size=1_048_576): 2,
        _LARGE_TREE.format(size=104_857_600): 2,
        _EMPTY_TREE: 0,
    }
    if sorted(states) != sorted(expected):
        raise SystemExit(f"unexpected fixture trees: {sorted(states)}")
    for name, count in expected.items():
        if len(states[name].files) != count:
            raise SystemExit(f"{name}: expected {count} files, found {len(states[name].files)}")
    if "tree" not in states[_DIR_OPS_TREE].dirs:
        raise SystemExit(f"{_DIR_OPS_TREE}: missing `tree/` directory")
    if states[_EMPTY_TREE].dirs or states[_EMPTY_TREE].files:
        raise SystemExit(f"{_EMPTY_TREE}: must start empty")
    for size in _LARGE_SIZES:
        name = _LARGE_TREE.format(size=size)
        if sorted(states[name].files) != ["big", "patch"]:
            raise SystemExit(f"{name}: expected `big` + `patch` only")
        if (fixtures / name / "big").stat().st_size != size:
            raise SystemExit(f"{name}/big: unexpected size")
        if (fixtures / name / "patch").stat().st_size != _LEAF_BYTES:
            raise SystemExit(f"{name}/patch: unexpected size")


def _append(state: TreeState, root: Path, rel: str, extra: bytes) -> None:
    """Record one append to a small file (pristine bytes are read from `root`)."""
    state.files[rel] = hashlib.sha256((root / rel).read_bytes() + extra).digest()


def _hash_segments(root: Path, parts: list[tuple[Any, ...]]) -> bytes:
    """SHA-256 of a virtual byte stream built from file slices and literals."""
    digest = hashlib.sha256()
    for part in parts:
        if part[0] == "bytes":
            digest.update(part[1])
            continue
        _, name, offset, length = part
        remaining = length
        with (root / name).open("rb") as handle:
            handle.seek(offset)
            while remaining:
                chunk = handle.read(min(_CHUNK, remaining))
                if not chunk:
                    raise SystemExit(f"unexpected end of {name} at offset {offset + length - remaining}")
                digest.update(chunk)
                remaining -= len(chunk)
    return digest.digest()


def _edit_big(state: TreeState, root: Path, case: str, size: int) -> None:
    """Apply one E-case's byte edit to `big` without copying the file."""
    patch = (root / "patch").read_bytes()
    if len(patch) != _LEAF_BYTES:
        raise SystemExit("patch must be 4096 bytes")
    half = size // 2
    tail = size - half - _LEAF_BYTES
    if case == "E1":  # dd if=patch of=big bs=4096 seek=$((SIZE/8192)) count=1 conv=notrunc
        parts = [("file", "big", 0, half), ("bytes", patch), ("file", "big", half + _LEAF_BYTES, tail)]
    elif case == "E2":  # cat patch >> big
        parts = [("file", "big", 0, size), ("bytes", patch)]
    elif case == "E3":  # head -c SIZE/2; cat patch; tail -c +$((SIZE/2+1))
        parts = [("file", "big", 0, half), ("bytes", patch), ("file", "big", half, size - half)]
    elif case == "E4":  # head -c SIZE/2; tail -c +$((SIZE/2+4097))
        parts = [("file", "big", 0, half), ("file", "big", half + _LEAF_BYTES, tail)]
    elif case == "E5":  # truncate -s $((SIZE-4096)) big
        parts = [("file", "big", 0, size - _LEAF_BYTES)]
    else:  # pragma: no cover - callers pass E1..E5
        raise SystemExit(f"unexpected large-file-edit case {case}")
    state.files["big"] = _hash_segments(root, parts)


def _rename_prefix(state: TreeState, old: str, new: str) -> None:
    def move(name: str) -> str:
        if name == old or name.startswith(old + "/"):
            return new + name[len(old):]
        return name

    state.dirs = {move(name) for name in state.dirs}
    state.files = {move(name): digest for name, digest in state.files.items()}


def _remove_prefix(state: TreeState, prefix: str) -> None:
    def keep(name: str) -> bool:
        return name != prefix and not name.startswith(prefix + "/")

    state.dirs = {name for name in state.dirs if keep(name)}
    state.files = {name: digest for name, digest in state.files.items() if keep(name)}


def _deep_state(command: str) -> TreeState:
    """Expected tree of N3: the 50 nested directories plus one 4 KiB zero leaf."""
    marker = "mkdir -p "
    if marker not in command:
        raise SystemExit(f"unexpected N3 command: {command!r}")
    deep = command.split(marker, 1)[1].split(" ", 1)[0]
    state = TreeState(dirs=set(), files={})
    rel = ""
    for part in deep.split("/"):
        rel = f"{rel}/{part}" if rel else part
        state.dirs.add(rel)
    if "leaf.bin" not in command or "bs=4096 count=1" not in command:
        raise SystemExit(f"unexpected N3 command: {command!r}")
    state.files[f"{rel}/leaf.bin"] = hashlib.sha256(b"\x00" * _LEAF_BYTES).digest()
    return state


def _row(
    suite: str,
    case: Any,
    size: str,
    tree: str,
    command: str,
    before: str,
    after: str,
) -> dict[str, Any]:
    return {
        "suite": suite,
        "case": case.case,
        "size": size,
        "input": tree,
        "command": command,
        "budget": case.budget_s,
        "prepBudget": case.prep_budget_s,
        "before": before,
        "after": after,
    }


def _plan(cases: dict[str, list[Any]], fixtures: Path, states: dict[str, TreeState]) -> list[dict[str, Any]]:
    digests = {name: state.digest() for name, state in states.items()}
    rows: list[dict[str, Any]] = []

    for case in cases["tiny-files-read"]:  # T1/T2/T3 only read
        name = _TINY_TREE.format(count=case.file_count)
        rows.append(_row("tiny-files-read", case, case.size_label, name, case.command, digests[name], digests[name]))

    for case in cases["tiny-files-write"]:
        if case.case == "T4":
            _expect(case.command, _COMMAND_T4, "T4 command")
            name = _TINY_TREE.format(count=case.file_count)
            after = states[name].clone()
            for index in range(10):
                _append(after, fixtures / name, f"d0/f{index}", b"x\n")
            rows.append(_row("tiny-files-write", case, case.size_label, name, case.command, digests[name], after.digest()))
        elif case.case == "T5":
            # The command recreates exactly the generated tiny tree from an empty start.
            name = _TINY_TREE.format(count=case.file_count)
            rows.append(
                _row("tiny-files-write", case, case.size_label, _EMPTY_TREE, case.command, digests[_EMPTY_TREE], digests[name])
            )
        elif case.case == "T6":
            _expect(case.command, _COMMAND_T6, "T6 command")
            name = _TINY_TREE.format(count=case.file_count)
            after = states[name].clone()
            after.files.clear()  # `find . -type f -delete` keeps every directory
            rows.append(_row("tiny-files-write", case, case.size_label, name, case.command, digests[name], after.digest()))
        else:  # pragma: no cover - selection is pinned
            raise SystemExit(f"unexpected tiny-files-write case {case.case}")

    for case in cases["directory-ops"]:
        if case.case == "N1":
            _expect(case.command, _COMMAND_N1, "N1 command")
            after = states[_DIR_OPS_TREE].clone()
            _rename_prefix(after, "tree", "tree2")
            rows.append(
                _row(
                    "directory-ops",
                    case,
                    case.size_label,
                    _DIR_OPS_TREE,
                    case.command,
                    digests[_DIR_OPS_TREE],
                    after.digest(),
                )
            )
        elif case.case == "N2":
            _expect(case.command, _COMMAND_N2, "N2 command")
            after = states[_DIR_OPS_TREE].clone()
            _remove_prefix(after, "tree")
            rows.append(
                _row(
                    "directory-ops",
                    case,
                    case.size_label,
                    _DIR_OPS_TREE,
                    case.command,
                    digests[_DIR_OPS_TREE],
                    after.digest(),
                )
            )
        elif case.case == "N3":
            rows.append(
                _row(
                    "directory-ops",
                    case,
                    case.size_label,
                    _EMPTY_TREE,
                    case.command,
                    digests[_EMPTY_TREE],
                    _deep_state(case.command).digest(),
                )
            )
        else:  # pragma: no cover - selection is pinned
            raise SystemExit(f"unexpected directory-ops case {case.case}")

    for case in cases["large-file-edit"]:
        name = _LARGE_TREE.format(size=case.size_bytes)
        after = states[name].clone()
        _edit_big(after, fixtures / name, case.case, case.size_bytes)
        rows.append(_row("large-file-edit", case, case.size_label, name, case.command, digests[name], after.digest()))

    for case in cases["repeat-cycles"]:
        _expect(case.case, "W2", "repeat-cycles case")
        _expect(case.keep_open, True, "W2 keep_open")
        _expect(f"{case.cycles} cycles", "20 cycles", "W2 size label")
        appended = "".join(f"cycle {index}\n" for index in range(1, case.cycles + 1)).encode("utf-8")
        after = states[_PSEUDO_TREE].clone()
        _append(after, fixtures / _PSEUDO_TREE, "d000/f001.py", appended)
        rows.append(
            _row(
                "repeat-cycles",
                case,
                f"{case.cycles} cycles",
                _PSEUDO_TREE,
                _COMMAND_W2,
                digests[_PSEUDO_TREE],
                after.digest(),
            )
        )

    for case in cases["file-reads"]:
        _expect(case.case, "FR1", "file-reads case")
        # A Store read never mutates the tree; the harness compares the bytes instead.
        rows.append(
            _row("file-reads", case, case.size_label, _PSEUDO_TREE_BIG, "", digests[_PSEUDO_TREE_BIG], digests[_PSEUDO_TREE_BIG])
        )

    return rows


def _validate_plan(rows: list[dict[str, Any]], fixtures: Path) -> None:
    if len(rows) != 27:
        raise SystemExit(f"expected 27 plan rows, found {len(rows)}")
    seen: set[tuple[str, str, str]] = set()
    for row in rows:
        key = (row["suite"], row["case"], row["size"])
        if key in seen:
            raise SystemExit(f"duplicate plan row {key}")
        seen.add(key)
        tree = fixtures / row["input"]
        if tree.parent != fixtures or not tree.is_dir():
            raise SystemExit(f"missing fixture tree for {key}: {row['input']}")
        if not isinstance(row["budget"], float) or not isinstance(row["prepBudget"], float):
            raise SystemExit(f"budgets must be JSON floats for {key}")
        for field in ("before", "after"):
            value = row[field]
            if len(value) != 64 or any(char not in "0123456789abcdef" for char in value):
                raise SystemExit(f"bad {field} digest for {key}: {value!r}")


def _write_plan(path: Path, rows: list[dict[str, Any]]) -> str:
    body = ",\n".join("  " + json.dumps(row, ensure_ascii=False) for row in rows)
    text = "[\n" + body + "\n]\n"
    path.write_text(text, encoding="utf-8", newline="\n")
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def _tar_add(tar: tarfile.TarFile, path: Path, arcname: str) -> int:
    info = tar.gettarinfo(str(path), arcname)
    info.uid = 0
    info.gid = 0
    info.uname = ""
    info.gname = ""
    info.mtime = 0
    if info.isdir():
        info.mode = 0o755
        tar.addfile(info)
        return 1 + sum(
            _tar_add(tar, child, f"{arcname}/{child.name}")
            for child in sorted(path.iterdir(), key=lambda item: item.name.encode("utf-8"))
        )
    info.mode = 0o644
    with path.open("rb") as handle:
        tar.addfile(info, handle)
    return 1


def _write_tar(path: Path, fixtures: Path, names: list[str]) -> int:
    members = 0
    with tarfile.open(path, "w", format=tarfile.GNU_FORMAT) as tar:
        for name in names:
            members += _tar_add(tar, fixtures / name, name)
    return members


def _tree_bytes(root: Path) -> tuple[int, int]:
    files = 0
    total = 0
    for dirpath, _, filenames in os.walk(root):
        for name in filenames:
            files += 1
            total += os.stat(os.path.join(dirpath, name)).st_size
    return files, total


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Build the LayerPair fixtures, plan.json and fixtures.tar")
    parser.add_argument("suite", type=Path, help="read-only upstream layerfs-benchmark suite root")
    parser.add_argument("fixtures", type=Path, help="new empty directory for the input trees")
    parser.add_argument("exchange", type=Path, help="new empty directory for plan.json and fixtures.tar")
    args = parser.parse_args(argv)

    suite_root = args.suite.resolve()
    if not (suite_root / "shared/src/generators.py").is_file():
        raise SystemExit(f"not a layerfs-benchmark suite root: {suite_root}")
    fixtures = _fresh_dir(args.fixtures.resolve())
    exchange = _fresh_dir(args.exchange.resolve())

    sys.path.insert(0, str(suite_root))
    from shared.src import generators  # the pinned upstream generators

    _build_fixtures(fixtures, generators)
    trees = sorted(entry.name for entry in fixtures.iterdir() if entry.is_dir())
    states = {name: TreeState.scan(fixtures / name) for name in trees}
    _check_fixtures(fixtures, states)

    rows = _plan(_select_cases(suite_root), fixtures, states)
    _validate_plan(rows, fixtures)

    plan_path = exchange / "plan.json"
    plan_sha = _write_plan(plan_path, rows)
    tar_path = exchange / "fixtures.tar"
    members = _write_tar(tar_path, fixtures, trees)

    print(f"fixtures: {fixtures}")
    for name in trees:
        files, total = _tree_bytes(fixtures / name)
        print(f"  {name:<22} {files:>6} files {total:>12} B  {states[name].digest()}")
    print(f"plan: {plan_path} sha256={plan_sha} rows={len(rows)} lines={len(rows) + 2}")
    print(f"tar: {tar_path} bytes={tar_path.stat().st_size} members={members} sha256={_file_sha256(tar_path)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
