#!/usr/bin/env bash
# launch-test.sh [test words]: run the basefoundation-dev instance under KSPShipyard's watchdog (7000 MB GPU limit,
# never raise it), wait for the dev driver's RESULT line, then close only that KSP. Never launches anything else.
# The test words tell the dev driver what to run (default "anchor"; see devdriver/DevTest.cs).
# LIMIT = time limit in seconds. Output goes to runs/<time>/ (gitignored). Run tools/deploy.sh first.
set -u
LIMIT="${LIMIT:-600}"
NAME=basefoundation-dev
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
I="$REPO/instances/$NAME"
PROJECTS="$(dirname "$REPO")"
KSPVFS="$PROJECTS/KSPLauncher/graphical-launcher-test-v2/kspvfs/target/debug/kspvfs"
WATCHDOG="$PROJECTS/KSPShipyard/tools/watchdog.sh"
MATCH="$I/"
RUN="$REPO/runs/$(date +%Y%m%d-%H%M%S)"
U="$I/state/root-upper"; L="$U/KSP.log"; T="$U/basefoundation-trace.txt"
host() { if command -v flatpak-spawn >/dev/null 2>&1; then flatpak-spawn --host --directory=/ "$@"; else "$@"; fi; }
ours() { host sh -c 'for p in $(pgrep -f "[K]SP_x64.exe"); do tr "\0" "\n" </proc/$p/environ 2>/dev/null | grep -qF "$1" && echo $p; done' _ "$MATCH"; }
[ -z "$(ours)" ] || { echo "$NAME already running" >&2; exit 1; }
mkdir -p "$RUN" "$U" "$I/prefix"
cp "$REPO/tools/instances/$NAME.toml" "$I/instance.toml"
# kspvfs leaves a 0-byte mount point for single-file mappings; a stale one makes KSP's plugin loading fail.
find "$I/state/GameData" -maxdepth 1 -name '*.dll' -size 0 -print -delete 2>/dev/null
rm -f "$I/mods.lock.json"
if [ -n "${FULLMODS:-}" ]; then
  python3 - "$PROJECTS/KSPLauncher/graphical-launcher-test-v2/data/instances/with-mod/mods.lock.json" "$I/instance.toml" "$I/mods.lock.json" <<'EOF'
import json, os, re, sys
lock = json.load(open(sys.argv[1]))
have = set(re.findall(r'target = "([^"]+)"', open(sys.argv[2]).read()))
only = set(os.environ.get("MODLIST", "").split())
lock["mods"] = [m for m in lock["mods"] if m.get("enabled") and not any(x["target"] in have for x in m["mappings"]) and (not only or m["identifier"] in only)]
json.dump(lock, open(sys.argv[3], "w"), indent=1)
print("full mod set:", len(lock["mods"]), "mods")
EOF
  printf '\n[[mappings]]\nsource = "%s"\ntarget = "GameData/OnDemandPartTextures"\nreadonly = true\n' "$PROJECTS/KSPOnDemandTextures/deploy/GameData/OnDemandPartTextures" >>"$I/instance.toml"
fi
if [ -n "${FAR:-}" ]; then
  printf '\n[[mappings]]\nsource = "${MOD}/TweakScaleRescaled-Redist/3.3.2.1/content/GameData/999_Scale_Redist.dll"\ntarget = "GameData/999_Scale_Redist.dll"\nreadonly = true\n' >>"$I/instance.toml"
  printf '\n[[mappings]]\nsource = "${MOD}/KSPCommunityFixes/1_1.41.1/content/GameData/KSPCommunityFixes"\ntarget = "GameData/KSPCommunityFixes"\nreadonly = true\n' >>"$I/instance.toml"
  printf '\n[[mappings]]\nsource = "${MOD}/ModularFlightIntegrator/1.2.10.0/content/ModularFlightIntegrator"\ntarget = "GameData/ModularFlightIntegrator"\nreadonly = true\n' >>"$I/instance.toml"
  printf '\n[[mappings]]\nsource = "${MOD}/FerramAerospaceResearchContinued/3_0.17.0.0/content/.staged/0-0/FerramAerospaceResearch"\ntarget = "GameData/FerramAerospaceResearch"\nreadonly = true\n' >>"$I/instance.toml"
fi
[ -f "$U/settings.cfg" ] || cp "$REPO/tools/instances/settings.cfg" "$U/"
rm -f "$L" "$T" "$U"/basefoundation-*.png
echo "${*:1}" | sed 's/^$/anchor/' >"$U/basefoundation-test.txt"
# Always closes the game, whatever ends this script.
close() { local p; for p in $(ours); do host kill "$p"; done; sleep 5; for p in $(ours); do host kill -9 "$p"; done; }
trap close EXIT; trap 'exit 130' INT TERM HUP
host env KSP_INSTANCE_MATCH="$MATCH" setsid "$WATCHDOG" "$RUN/watchdog.log" 7000 2500 $((LIMIT + 360)) >/dev/null 2>&1 &
host setsid "$KSPVFS" "$I/instance.toml" >"$RUN/launch.out" 2>&1 &
start=$(date +%s); last=-1; grow=$start; why=""
while :; do
  now=$(date +%s)
  grep -q "^RESULT" "$T" 2>/dev/null && break # KSP buffers KSP.log, the driver's trace file isn't
  grep -aq "Assembly 'BaseFoundation.*missing" "$L" 2>/dev/null && { why="PLUGIN DID NOT LOAD"; break; }
  size=$(cat "$L" "$T" 2>/dev/null | wc -c)
  [ "$size" = "$last" ] || { last=$size; grow=$now; }
  [ $((now - grow)) -ge "${QUIET:-120}" ] && { why="STALLED: log quiet for ${QUIET:-120} s"; break; } # Proton's first start is quiet for long
  [ $((now - start)) -ge "$LIMIT" ] && { why="TIME LIMIT $LIMIT s"; break; }
  [ $((now - start)) -ge 90 ] && [ -z "$(ours)" ] && { why="KSP died"; break; }
  sleep 3
done
# The driver quits KSP after its result, which flushes KSP.log.
[ -n "$why" ] || for _ in $(seq 10); do [ -z "$(ours)" ] && break; sleep 3; done
close
cp "$L" "$T" "$RUN/" 2>/dev/null
mv "$U"/basefoundation-*.png "$RUN/" 2>/dev/null
echo "run folder runs/$(basename "$RUN")"
tail -1 "$RUN/watchdog.log"; tail -3 "$RUN/launch.out"
[ -z "$why" ] || { echo "$why"; exit 1; }
bad=0
grep -aE "\[BaseFoundation\] loaded" "$RUN/KSP.log" || { echo "FAIL no version line"; bad=1; }
grep -aE "Assembly 'BaseFoundation[^']*'.*(missing|failed)|(Load|MissingMethod|MissingField)Exception|ReflectionTypeLoad" "$RUN/KSP.log" && { echo "FAIL load error"; bad=1; }
echo "--- exceptions with BaseFoundation in the stack"
awk '/^\[EXC/{if(b~/BaseFoundation/)print b; b=$0; next} /^\[/{if(b~/BaseFoundation/)print b; b=""; next} {if(b!="")b=b"\n"$0} END{if(b~/BaseFoundation/)print b}' "$RUN/KSP.log" | head -40
grep -E "^(ok|FAIL|NOTE|RESULT)" "$T"
grep -q "^RESULT PASS" "$T" || bad=1
exit $bad
