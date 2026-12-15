#!/usr/bin/env bash
# Run from the checked-out project root. Retain the pinned upstream installer,
# including its exact-version cache and runtime dependency handling.
set -euo pipefail
source dependencies.sh
[[ "$BYOND_MAJOR" =~ ^[0-9]+$ && "$BYOND_MINOR" =~ ^[0-9]+$ ]]
expected="$BYOND_MAJOR.$BYOND_MINOR"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
# Patch only a temporary copy. Fail on upstream installer layout changes.
python3 - tools/ci/install_byond.sh "$stage/install.sh" <<'PY'
import pathlib, sys
source = pathlib.Path(sys.argv[1]).read_text()
anchor = '    "https://www.byond.com/download/build/${BYOND_MAJOR}/${BYOND_VERSION}_byond.zip"'
if source.count(anchor) != 1:
    raise SystemExit("Pinned BYOND installer URL list changed; review mirror adapter")
mirror = '    "https://byond-builds.dm-lang.org/${BYOND_MAJOR}/${BYOND_VERSION}_byond_linux.zip"'
source = source.replace(anchor, anchor + "\n" + mirror)
pathlib.Path(sys.argv[2]).write_text(source)
PY
BYOND_ALLOW_STALE_CACHE=0 BYOND_CURL_RETRIES=1 bash "$stage/install.sh"
# Smoke compile validates the binary and actual SDK version, not just version.txt.
# Do not cache an unusable or mismatched compiler.
set +u
source "$HOME/BYOND/byond/bin/byondsetup"
set -u
mkdir -p "$stage/probe"
printf '/world\n    name = "DM-MCP compiler probe"\n' > "$stage/probe/probe.dm"
printf '#include "probe.dm"\n' > "$stage/probe/probe.dme"
(
    cd "$stage/probe"
    "$HOME/BYOND/byond/bin/DreamMaker" probe.dme
) 2>&1 | tee "$stage/compiler.log"
grep -Eq "DM compiler version $BYOND_MAJOR\\.$BYOND_MINOR([[:space:]]|$)" "$stage/compiler.log"
test -f "$stage/probe/probe.dmb"
echo "Verified native DreamMaker $expected"
