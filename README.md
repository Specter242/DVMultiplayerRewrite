# Multiplayer Rewrite for Derail Valley

Work a freight job together, switch a yard from both ends, or take turns driving the same locomotive. The host runs the railroad and saves the shared career.

**Public beta 0.2.2.** Start with a copy of your career and play with people you trust. Joining transfers a copy of the world to the guest. Keep a backup of the entire session before hosting.

## Install

1. Everyone needs the same game build and the same Multiplayer Rewrite version. Update the host and all guests together. Get the [Multiplayer Rewrite ZIP](https://github.com/Specter242/DVMultiplayerRewrite/releases/download/v0.2.2/DvMp-0.2.2.zip) and matching gameplay mods. Install Unity Mod Manager for Derail Valley.
2. Close the game. Move the original Multiplayer mod and its add-ons out of the Mods folder. Back up any earlier DvMp folders before replacing them.
3. Extract the ZIP into **Derail Valley/Mods**. Check that **0DvMpPreload** and **DvMp** each sit directly inside Mods and are enabled in Unity Mod Manager.

## Start a session

- **Host** — Pick a session in the launcher, choose **Host**, then choose **Steam** or **Direct**.
- **Guest** — Open **Multiplayer** on the main menu. Select the Steam host or choose **Join by address** for a Direct game. The default Direct port is UDP 7777.
- **Crew** — Open **Session** in the pause menu to see the crew and request a driving handover. Have the host save before everyone leaves.

Direct connections have no Steam identity check. Keep them on a trusted private network. For a Steam guest list, create `Mods/DvMp/host-policy.ini` and put `SteamGuests=` followed by the allowed guests' comma-separated SteamID64 numbers on one line. Restart hosting after changes. Hiding Steam presence alone does not restrict access.

## Murphy Branch

For a shared Murphy career, install [Murphy Branch](https://www.nexusmods.com/derailvalley/mods/1947) Sylva 6.3 or later on every machine. Use the Mapify version bundled with the map. The host selects the Murphy career and guests join from the main menu. Multiplayer Rewrite also works on the base map.

## Zeibach's Couplers

The original mod expects the host to handle every coupling. For shared sessions, install [Zeibach's Couplers 2.4.2](https://www.nexusmods.com/derailvalley/mods/368) and extract the [compatibility patch](https://github.com/Specter242/DVMultiplayerRewrite/releases/download/v0.2.2/ZCouplers-2.4.2-dvmp.2.zip) over it on every machine. The patch is unofficial. Its source is in the [dv-zcouplers fork](https://github.com/Specter242/dv-zcouplers/tree/release/dvmp-public).

## Beta limits

Two-account Steam relay and four-player sessions still need live testing. Cab window damage may look different to other players. If a connection fails, compare both players' mod versions and check Unity Mod Manager for loading errors. Include the game build, map, mod versions and steps to reproduce in reports. Remove personal information from logs before sharing.

## Build from source

Install the .NET 10 SDK, Python 3 and Unity Mod Manager in a local copy of Derail Valley. Set `DvInstallDir` to the game directory. Run `python3 scripts/package_public.py`. The ZIP and its SHA-256 checksum appear in `dist`.

Original Multiplayer Rewrite code is available under the [MIT License](LICENSE). The [NOTICE](NOTICE) identifies the Multiplayer API code and LiteNetLib included here. Thanks to Insprill, Macka, Morm, the Multiplayer contributors and Ruslan Pyrch.
