# BaseFoundation

A Kerbal Space Program 1.12 mod for building planetary surface bases.

## Features
- **In-flight base construction:** deploy the Mobile Construction Rig (BF-CR) on the surface and use
  "Design new base here" to lay out a base in an SPH-style editor right where you are; a Construction Office (BF-CO)
  on a finished base offers "Edit this base" to add, move or remove buildings later. Bases are spawned anchored in place.
- **Large base pieces:** foundation decks, platforms, ramps, triangles and landing pads (20-80 m), plus buildings that
  snap onto the 20 m deck cells: habitat, greenhouse, workshop, silo, refinery, drill rig, power station, research lab,
  comms tower, command center, assembly building and pressurised corridors. They work in a stock game; Kerbalism and
  B9PartSwitch add life support and tank switching when installed.
- **Anchoring (internal):** `BaseFoundation.Anchoring.Anchor` pins a vessel's root part to a lat/lon/altitude
  and orientation on a body. All parts become kinematic (no gravity, forces, joint flex, or impact damage) but keep
  their colliders, so normal craft can drive on/collide with them. State persists in the save. Not player-facing.

## Planned
- Construction costs for building and editing bases.

## Status
Early development.

## Building
`dotnet build src/BaseFoundation -c Release` (expects the KSP managed DLLs at `../KSPLauncher/graphical-launcher-test-v2/data/base`; override with `-p:KSPDIR=...`). Output is copied to `GameData/BaseFoundation/Plugins/`.

## License
[The Unlicense](LICENSE) (public domain).

## Layout
- `src/BaseFoundation/` — C# plugin source (`net472`)
- `GameData/BaseFoundation/` — distributable mod folder (`Plugins/`, `Parts/`)
- `tools/` — build/deploy/test scripts
- `docs/` — design notes
