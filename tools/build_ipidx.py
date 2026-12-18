#!/usr/bin/env python3
r"""构建原生文件索引内核 ipidx.dll，并把本机源码绝对路径压回相对路径。

用法:
    python tools/build_ipidx.py            # cargo build --release
    python tools/build_ipidx.py --test     # 构建后追加 cargo test
    python tools/build_ipidx.py --offline  # 透传 --offline（无网时用）

为什么不用直接 `cargo build --release`:
    `src/ipidx` 的 vendored 依赖 `third_party/tantivy` 位于包目录之外，rustc 会把
    依赖源码的**绝对路径**写进 panic location 元数据；单文件发行物里因此带出本机
    源码根目录（如 `D:\Local AI\...`），命中 `tools/check_symbols.py` 的隐私规则。
    这里用 `CARGO_ENCODED_RUSTFLAGS=--remap-path-prefix=<仓库根>=.`（用 \x1f 分隔，
    路径含空格也不会被拆开）把它压回仓库相对路径 `.\third_party\...`。
"""
from __future__ import annotations

import argparse
import os
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CRATE = os.path.join(ROOT, "src", "ipidx")


def main() -> int:
    ap = argparse.ArgumentParser(description="构建 ipidx.dll（路径重映射）")
    ap.add_argument("--test", action="store_true", help="构建后追加 cargo test")
    ap.add_argument("--offline", action="store_true", help="透传 --offline 给 cargo")
    args = ap.parse_args()

    env = dict(os.environ)
    env.pop("RUSTFLAGS", None)
    env["CARGO_ENCODED_RUSTFLAGS"] = "--remap-path-prefix=" + ROOT + "=."
    extra = ["--offline"] if args.offline else []

    subprocess.run(["cargo", "build", "--release", *extra], cwd=CRATE, env=env, check=True)
    dll = os.path.join(CRATE, "target", "release", "ipidx.dll")
    print("ipidx.dll: {} bytes ({})".format(os.path.getsize(dll), dll))
    if args.test:
        subprocess.run(["cargo", "test", *extra], cwd=CRATE, env=env, check=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
