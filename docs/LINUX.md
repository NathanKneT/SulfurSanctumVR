# Linux / Proton

I can't test this one myself, these steps come from a player.

1. Copy everything from the zip into your SULFUR folder (the .bat installer doesn't run under Proton).
2. Add a `winhttp` DLL override with protontricks or winetricks, as in [BepInEx's Proton guide](https://docs.bepinex.dev/articles/advanced/proton_wine.html).
3. Start SteamVR with your headset connected, then the game. If it still starts flat, set `StartInVR = Always` in `BepInEx/config/NathanKneT.SulfurVR.cfg`, or add `--vr` to the game's Steam launch options.
4. On Steam Frame you may get an extra `wine-preloader` window: open the SteamVR overlay and click "Return to dashboard" on it.
