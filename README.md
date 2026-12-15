# BaseFoundation

A Kerbal Space Program 1.12 mod for building planetary surface bases.

## Planned Features
- **In-flight construction menu** — place, rotate, and assemble base structures directly in the Flight scene on a planet's surface, without returning to the VAB/SPH.
- **Specialized large-scale base pieces** — habitats, workshops, storage, foundations, and connectors sized far beyond stock parts, designed for permanent ground installations.

## Status
Early development.
- **Buildings:** habitat, greenhouse, workshop, silo, refinery, drill rig, power station, research lab, comms tower,
  assembly building and corridors that snap onto the 20 m cells of the foundation decks. They work in a stock game;
  Kerbalism and B9PartSwitch add life support and tank switching when installed.
- **Anchoring (internal):** `BaseFoundation.Anchoring.Anchor` pins a vessel's root part to a lat/lon/altitude
  and orientation on a body. All parts become kinematic (no gravity, forces, joint flex, or impact damage) but keep
  their colliders, so normal craft can drive on/collide with them. State persists in the save. Not player-facing.

## Building
`dotnet build src/BaseFoundation -c Release` (expects the KSP managed DLLs at `../KSPLauncher/graphical-launcher-test-v2/data/base`; override with `-p:KSPDIR=...`). Output is copied to `GameData/BaseFoundation/Plugins/`.

## License
[The Unlicense](LICENSE) (public domain).

## Layout
- `src/BaseFoundation/` — C# plugin source (`net472`)
- `GameData/BaseFoundation/` — distributable mod folder (`Plugins/`, `Parts/`)
- `tools/` — build/deploy/test scripts
- `docs/` — design notes
