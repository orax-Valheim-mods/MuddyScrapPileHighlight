# Project knowledge

## Pickaxe target prediction

- `PickaxeTargets` copies `Attack.DoMeleeAttack` and `Attack.GetMeleeAttackDir`, using the weapon's shared `Attack` data.
- `WatchWhereYouStab` patches `DoMeleeAttack` at runtime: it raises `m_maxYAngle` to its `Max Attack Angle`, forces `m_attackHeight` to `1` when `Fixed Attack Height` is on, and applies `Angle Correction` to the camera aim before clamping the blow pitch.
- Without mirroring those settings, the tint can show a piece the real blow cannot reach, especially when looking up or down. `PickaxeTargets.ResolveWatchWhereYouStab` reads the plugin's live config through reflection and falls back to vanilla behavior when the plugin is absent. If the plugin is loaded but its fields cannot be read, the mod logs one warning.
- The 40 degree tint cap was a workaround for that mismatch and was removed once the aim patch was modelled.

## Build and live testing

- Build with `dotnet build MuddyScrapPileHighlight.sln -c Debug`.
- The active game profile (`Default`) loads this mod through BepInEx Script Engine from `BepInEx/scripts/MuddyScrapPileHighlight/`. Copy the built DLL there; the file watcher reloads all scripts after about 3 seconds.
- The build's post-build step deploys to the `dev` profile, so the `Default` copy is manual.
- Game logs: `Player.log` (with timestamps and `hit mine rock N` lines) is at `C:\Users\a\AppData\LocalLow\IronGate\Valheim\Player.log`.
