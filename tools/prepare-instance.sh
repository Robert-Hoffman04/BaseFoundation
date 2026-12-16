#!/usr/bin/env bash
# kspharness 'prepare' hook: per-run extra mappings appended to the fresh instance.toml.
#   FULLMODS=1 (MODLIST="a b" to narrow): every mod with-mod enables (read-only from its lock) + on-demand part textures
#   FAR=1: FAR and its dependencies
#   SHIPYARD=1: KSPShipyard from the sibling repo's GameData (Harmony2 and ModuleManager are always mapped)
# Env from the harness: KSPT_INSTANCE_DIR, KSPT_PROJECTS, KSPT_LAUNCHER.
set -eu
I="$KSPT_INSTANCE_DIR"; PROJECTS="$KSPT_PROJECTS"
if [ -n "${FULLMODS:-}" ]; then
  python3 - "$KSPT_LAUNCHER/data/instances/with-mod/mods.lock.json" "$I/instance.toml" "$I/mods.lock.json" <<'EOF'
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
if [ -n "${SHIPYARD:-}" ]; then
  printf '\n[[mappings]]\nsource = "%s"\ntarget = "GameData/KSPShipyard"\nreadonly = true\n' "$PROJECTS/KSPShipyard/GameData/KSPShipyard" >>"$I/instance.toml"
fi
true
