# SULFUR: Sanctum VR

A VR mod for [SULFUR](https://store.steampowered.com/app/2124120/SULFUR/) on SteamVR. Motion controls, real hands, and the whole game playable in the headset.

<p align="center">
  <img src="docs/media/dual-pistols.gif" width="49%" alt="Dual pistols" />
  <img src="docs/media/katana-barrel.gif" width="49%" alt="Katana through a barrel" />
</p>
<p align="center">
  <img src="docs/media/rosary.gif" width="49%" alt="Rosary weapon wheel" />
  <img src="docs/media/molotov.gif" width="49%" alt="Throwing a molotov" />
</p>

> **0.6.1, early version.** Works with SULFUR 1.1.2. It's playable from start to end, but expect bugs and visual glitches here and there. Tested on PS VR2, and by players on Quest 3 and Steam Frame. If something breaks, open an [issue](https://github.com/NathanKneT/SulfurSanctumVR/issues) with your headset and what happened.

## What you get

- Guns in your hands: dual pistols, two-handed grip on long guns, recoil in the hand (no camera shake)
- Swing blades, throw grenades, knives and bottles by hand, push stuff around
- Scopes with a real zoomed view, holo and red dot sights with their reticle
- Rip-start the Ripox Mowlock by its cord, rev it, spin its cylinder with your other hand
- A rosary on your wrist to switch weapons
- The amulet on a chain on your other hand, health and coins on a bracer
- Inventory with a laser pointer, or by hand if you turn it on (`InventoryHandGrab` in the config file)
- Cutscenes on a curved screen, comfort presets, left-handed mode
- VR Options and a Controls page in the pause menu
- Spectator camera for recording (`F8`, clean frame with `F2`)

## Install

1. Download `SulfurVR-v0.6.1.zip` from [Releases](https://github.com/NathanKneT/SulfurSanctumVR/releases/latest) and extract it anywhere.
2. Run `INSTALL.bat`. It finds SULFUR in your Steam libraries and installs BepInEx 5 and the mod.
3. Start SteamVR, then SULFUR.

If SteamVR isn't running, the game starts flat as usual. `UNINSTALL.bat` removes everything, your saves are never touched.

No installer wanted? Copy everything from the zip into your SULFUR folder (Steam > SULFUR > Manage > Browse local files).

If you have fun with it, a star helps other people find it. My other VR mods are on [my GitHub profile](https://github.com/NathanKneT).

## Controls in short

- Hold the turn stick up to open the rosary, move your hand to a slot and let go. Flick it down to swap back to your previous weapon.
- Dual wield: equip a paired gun like Star & Witness, one trigger per hand.
- Everything else is on Pause > VR Options > Controls, and every button can be remapped in SteamVR's binding editor.

## Headsets

| Headset | Status |
|---|---|
| PS VR2 (PC adapter) | Tested |
| Quest 3 (Virtual Desktop) | Works, tested by players |
| Quest 2 / 3S, Rift | Bindings included, untested |
| Valve Index | Bindings included, untested |
| Pico 4 | Bindings included, untested |
| Steam Frame (streamed from a PC) | Playable with issues, reported by a player |
| Steam Frame (standalone) | Not playable yet |

**Testers wanted:** Quest 2 / 3S, Rift, Index, Pico 4 and Steam Frame. If you play on one of them, open an issue with the "Headset report" template and tell me how it goes.

The Controls page opens on your first VR launch, and stays in Pause > VR Options > Controls.

## Linux / Proton

I can't test this one myself, these steps come from a player.

1. Copy everything from the zip into your SULFUR folder (the .bat installer doesn't run under Proton).
2. Add a `winhttp` DLL override with protontricks or winetricks, as in [BepInEx's Proton guide](https://docs.bepinex.dev/articles/advanced/proton_wine.html).
3. Start SteamVR with your headset connected, then the game. If it still starts flat, set `StartInVR = Always` in `BepInEx/config/NathanKneT.SulfurVR.cfg`, or add `--vr` to the game's Steam launch options.
4. On Steam Frame you may get an extra `wine-preloader` window: open the SteamVR overlay and click "Return to dashboard" on it.

## Known issues

- Free swings only work with the wakizashi for now. For the katana and other blades, set Melee to "Game animations" in VR Options > Weapons.
- Parts of a gun can disappear during some reload animations.
- No on-screen display for status effects (fire, poison...) yet.

## Building

.NET SDK and a SULFUR install with BepInEx 5. `dotnet build SulfurVR.sln -c Release` (`-p:SulfurDir="<game folder>"` if it's not in the default Steam path).

## Credits

- [SULFUR](https://store.steampowered.com/app/2124120/SULFUR/) by Perfect Random. All the game's art, sound and code are theirs; the mod ships none of it.
- [BepInEx](https://github.com/BepInEx/BepInEx) and HarmonyX for loading and patching the game.
- Valve's [OpenVR](https://github.com/ValveSoftware/openvr) and [OpenVR XR plugin](https://github.com/ValveSoftware/unity-xr-plugin) for SteamVR.
- Licenses of everything bundled in the zip: [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt).

## License

MIT. Fan-made, not affiliated with Perfect Random. You need your own copy of SULFUR.
