#!/usr/bin/env python3
"""
生成 Sparxie 多源自动更新静态清单（v1/stable.json, v1/preview.json, v1/changelogs.json, v1/mirrors.json）
以及针对旧版本的 HDiffPatch 目录级差分包（*.hdiff）。
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import shutil
import subprocess
import tempfile
import zipfile
from datetime import datetime, timezone
from pathlib import Path

REPO_SLUG = "sparxie-dev/Sparxie"
RELEASE_BASE = f"https://github.com/{REPO_SLUG}/releases"

DEFAULT_MIRRORS = {
    "schema_version": 1,
    "mirrors": [
        {"id": "gh-proxy", "name": "加速镜像 1", "prefix": "https://gh-proxy.com/", "priority": 1},
        {"id": "ghfast", "name": "加速镜像 2", "prefix": "https://ghfast.top/", "priority": 2},
        {"id": "github", "name": "GitHub", "prefix": "", "priority": 100},
    ],
}


SEMVER_RE = re.compile(
    r"^[vV]?(?P<major>0|[1-9]\d*)\.(?P<minor>0|[1-9]\d*)\.(?P<patch>0|[1-9]\d*)"
    r"(?:-(?P<prerelease>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?"
    r"(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$"
)


def parse_semver(version: str) -> tuple[int, int, int, tuple[str, ...]] | None:
    match = SEMVER_RE.match(version.strip())
    if not match:
        return None
    prerelease_str = match.group("prerelease")
    prerelease = tuple(prerelease_str.split(".")) if prerelease_str else ()
    return (
        int(match.group("major")),
        int(match.group("minor")),
        int(match.group("patch")),
        prerelease,
    )


def compare_semver(left: str, right: str) -> int | None:
    a = parse_semver(left)
    b = parse_semver(right)
    if a is None or b is None:
        return None

    if a[:3] != b[:3]:
        return -1 if a[:3] < b[:3] else 1

    a_pre, b_pre = a[3], b[3]
    if not a_pre and not b_pre:
        return 0
    if not a_pre:
        return 1
    if not b_pre:
        return -1

    for id_a, id_b in zip(a_pre, b_pre):
        if id_a == id_b:
            continue
        a_num, b_num = id_a.isdigit(), id_b.isdigit()
        if a_num and b_num:
            return -1 if int(id_a) < int(id_b) else 1
        if a_num != b_num:
            return -1 if a_num else 1
        return -1 if id_a < id_b else 1

    if len(a_pre) != len(b_pre):
        return -1 if len(a_pre) < len(b_pre) else 1
    return 0


def should_update_preview(preview_file: Path, new_stable_version: str) -> bool:
    if not preview_file.exists():
        return True
    try:
        existing = json.loads(preview_file.read_text(encoding="utf-8"))
        existing_version = existing.get("version")
    except Exception:
        return True
    if not isinstance(existing_version, str) or not existing_version.strip():
        return True
    cmp = compare_semver(new_stable_version, existing_version)
    if cmp is None:
        return True
    return cmp > 0


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def find_app_dir(root: Path) -> Path:
    for candidate in root.rglob("Sparxie.Desktop.exe"):
        return candidate.parent
    raise FileNotFoundError(f"未在 {root} 中找到 Sparxie.Desktop.exe")


def build_diffs(
    new_app_dir: Path,
    new_version: str,
    tag_name: str,
    prev_zips: list[tuple[str, Path]],
    hdiffz: Path | None,
    diffs_output_dir: Path,
) -> dict[str, dict]:
    diffs: dict[str, dict] = {}
    if not prev_zips or hdiffz is None or not hdiffz.exists():
        return diffs

    diffs_output_dir.mkdir(parents=True, exist_ok=True)
    for old_version, old_zip in prev_zips:
        if old_version == new_version or not old_zip.exists():
            continue
        with tempfile.TemporaryDirectory(prefix="sparxie-diff-") as tmp:
            tmp_path = Path(tmp)
            with zipfile.ZipFile(old_zip, "r") as zf:
                zf.extractall(tmp_path)
            old_app_dir = find_app_dir(tmp_path)
            diff_name = f"Sparxie-diff-{old_version}-to-{new_version}-win-x64.hdiff"
            diff_file = diffs_output_dir / diff_name
            cmd = [str(hdiffz), "-f", "-m-6", str(old_app_dir), str(new_app_dir), str(diff_file)]
            subprocess.run(cmd, check=True)
            diffs[old_version] = {
                "file_name": diff_name,
                "url": f"{RELEASE_BASE}/download/{tag_name}/{diff_name}",
                "size": diff_file.stat().st_size,
                "sha256": sha256_file(diff_file),
            }
            print(f"[diff] {old_version} -> {new_version}: {diff_file.stat().st_size / (1024 * 1024):.2f} MB")
    return diffs


def update_changelogs(
    changelogs_path: Path,
    version: str,
    published_at: str,
    is_prerelease: bool,
    changelog_body: str,
) -> None:
    entries: list[dict] = []
    if changelogs_path.exists():
        try:
            existing = json.loads(changelogs_path.read_text(encoding="utf-8"))
            entries = existing.get("entries", [])
        except Exception:
            entries = []

    entries = [e for e in entries if e.get("version") != version]
    entries.insert(
        0,
        {
            "version": version,
            "title": f"v{version}",
            "published_at": published_at,
            "prerelease": is_prerelease,
            "body": changelog_body,
        },
    )
    entries = entries[:10]
    changelogs_path.write_text(
        json.dumps({"schema_version": 1, "entries": entries}, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--version", required=True, help="SemVer 版本号（不含 v 前缀），例如 0.2.2")
    parser.add_argument("--tag", required=True, help="Git Tag，例如 v0.2.2")
    parser.add_argument("--channel", choices=["stable", "preview"], required=True)
    parser.add_argument("--package-zip", type=Path, required=True)
    parser.add_argument("--package-root", type=Path, required=True, help="package_desktop.ps1 产出的 Sparxie 目录")
    parser.add_argument("--metadata-dir", type=Path, required=True, help="输出 v1/*.json 的目录")
    parser.add_argument("--diffs-dir", type=Path, required=True, help="输出 *.hdiff 的目录")
    parser.add_argument("--changelog-file", type=Path, default=None)
    parser.add_argument("--min-auto-update-version", default="0.2.0")
    parser.add_argument("--hdiffz", type=Path, default=None)
    parser.add_argument(
        "--prev-release",
        action="append",
        default=[],
        help="格式为 <old_version>=<zip_path>，可重复传入多个旧版用于生成差分包",
    )
    args = parser.parse_args()

    published_at = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    changelog_body = (
        args.changelog_file.read_text(encoding="utf-8").strip()
        if args.changelog_file and args.changelog_file.exists()
        else f"## v{args.version}\n\n常规更新与问题修复。"
    )

    prev_zips: list[tuple[str, Path]] = []
    for item in args.prev_release:
        if "=" in item:
            ver, path_str = item.split("=", 1)
            prev_zips.append((ver.lstrip("vV"), Path(path_str)))

    new_app_dir = args.package_root / f"app-{args.version}"
    shell_exe = args.package_root / "Sparxie.exe"
    diffs = build_diffs(
        new_app_dir=new_app_dir,
        new_version=args.version,
        tag_name=args.tag,
        prev_zips=prev_zips,
        hdiffz=args.hdiffz,
        diffs_output_dir=args.diffs_dir,
    )

    manifest = {
        "schema_version": 1,
        "channel": args.channel,
        "version": args.version,
        "published_at": published_at,
        "min_auto_update_version": args.min_auto_update_version,
        "disable_auto_update": False,
        "release_page": f"{RELEASE_BASE}/tag/{args.tag}",
        "full_package": {
            "file_name": args.package_zip.name,
            "url": f"{RELEASE_BASE}/download/{args.tag}/{args.package_zip.name}",
            "size": args.package_zip.stat().st_size,
            "sha256": sha256_file(args.package_zip),
            "shell_sha256": sha256_file(shell_exe) if shell_exe.exists() else None,
        },
        "diffs": diffs,
        "changelog": changelog_body,
    }

    args.metadata_dir.mkdir(parents=True, exist_ok=True)
    target_file = args.metadata_dir / ("preview.json" if args.channel == "preview" else "stable.json")
    target_file.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    # 正式版发布时仅在 preview.json 不存在、解析失败或新正式版更高时推进 preview.json，避免旧版热修倒退预览通道。
    if args.channel == "stable":
        preview_file = args.metadata_dir / "preview.json"
        if should_update_preview(preview_file, args.version):
            shutil.copyfile(target_file, preview_file)

    update_changelogs(
        changelogs_path=args.metadata_dir / "changelogs.json",
        version=args.version,
        published_at=published_at,
        is_prerelease=(args.channel == "preview"),
        changelog_body=changelog_body,
    )

    mirrors_file = args.metadata_dir / "mirrors.json"
    if not mirrors_file.exists():
        mirrors_file.write_text(json.dumps(DEFAULT_MIRRORS, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    print(f"[metadata] generated {target_file}")


if __name__ == "__main__":
    main()
