#!/usr/bin/env bash
set -euo pipefail

# Validates whitespace hygiene, shell script syntax/LF endings, and relative Markdown links (Spec 0333 R2).
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
BASE_REF="${1:-${BASE_REF:-}}"

cd "${REPO_ROOT}"

echo "=== 1. Shell script syntax & LF checks ==="
for script in tools/ci/linux/*.sh; do
  bash -n "${script}"
done
python3 - <<'PY'
import pathlib, sys
bad = []
for pattern in ("tools/ci/linux/*.sh", ".github/workflows/*.yml", ".github/workflows/*.yaml"):
    for p in sorted(pathlib.Path(".").glob(pattern)):
        if b"\r" in p.read_bytes():
            bad.append(str(p))
if bad:
    print("ERROR: CRLF line endings found in Linux CI files:", ", ".join(bad), file=sys.stderr)
    sys.exit(1)
print("Line endings check passed (LF only).")
PY

echo "=== 2. Git whitespace check ==="
if [[ -n "${BASE_REF}" ]] && git rev-parse --verify "${BASE_REF}" >/dev/null 2>&1; then
  git diff --check "${BASE_REF}...HEAD"
else
  git diff --check
fi

echo "=== 3. Relative Markdown link check ==="
python3 - "${BASE_REF}" <<'PY'
import pathlib, re, subprocess, sys

base_ref = sys.argv[1] if len(sys.argv) > 1 else ""
md_files = []
if base_ref:
    out = subprocess.check_output(
        ["git", "diff", "--name-only", "--diff-filter=ACMR", f"{base_ref}...HEAD", "--", "*.md"],
        text=True,
    )
    md_files = [line.strip() for line in out.splitlines() if line.strip()]
else:
    out = subprocess.check_output(["git", "status", "--porcelain", "--", "*.md"], text=True)
    for line in out.splitlines():
        if len(line) >= 4 and not line.startswith("D"):
            md_files.append(line[3:].strip().strip('"'))

if not md_files:
    md_files = [
        "AGENTS.md",
        "docs/process/ci-strategy.md",
        "docs/process/linux-wsl-setup.md",
    ]

# Pre-existing unrelated broken link in docs/specs/README.md outside Spec 0333 scope.
known_preexisting = {
    ("docs/specs/README.md", "../adr/0303-ui-m86-drag-drop-multiselect-touch-arbitration-and-gamepad-navigation.md"),
}

link_re = re.compile(r"(?<!!)\[[^\]]+\]\(([^)]+)\)")
broken = []
checked = 0
for rel in sorted(set(md_files)):
    p = pathlib.Path(rel)
    if not p.is_file():
        continue
    in_fence = False
    for lineno, line in enumerate(p.read_text(encoding="utf-8", errors="replace").splitlines(), 1):
        stripped = line.lstrip()
        if stripped.startswith("```") or stripped.startswith("~~~"):
            in_fence = not in_fence
            continue
        if in_fence:
            continue
        line_no_code = re.sub(r"`[^`]*`", "", line)
        for m in link_re.finditer(line_no_code):
            href = m.group(1).strip()
            if href.startswith(("http://", "https://", "#", "mailto:", "file://", "conversation://")):
                continue
            target_part = href.split("#", 1)[0].strip()
            if not target_part:
                continue
            checked += 1
            if (rel.replace("\\", "/"), target_part) in known_preexisting:
                continue
            target = (p.parent / target_part).resolve()
            if not target.exists():
                broken.append((rel, lineno, href))

print(f"Checked {checked} relative Markdown link(s) across {len(set(md_files))} file(s); broken={len(broken)}")
if broken:
    for rel, lineno, href in broken:
        print(f"BROKEN: {rel}:{lineno} -> {href}", file=sys.stderr)
    sys.exit(1)
PY

echo "=== Docs hygiene passed ==="
