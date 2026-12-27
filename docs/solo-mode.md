# Solo Mode

Added 2026-12-27 at Sansflaire's request: "hide all players, pets (beastmaster pets + minion),
mounts and VFX and SFX — a way to speed up my game while I'm not trying to be social."

Code: `src/Tools/SoloModeTool.cs`. Settings: the `Solo*` properties in `src/Configuration.cs`.

## How characters are hidden

The same mechanism as the Visibility plugin (SheepGoMeh/VisibilityPlugin, read from source on
2026-12-27: `Utils/ObjectVisibilityManager.cs`, `Utils/FrameworkHandler.cs`,
`Utils/EntityHandlers/*.cs`):

- Hide: `GameObject.RenderFlags |= VisibilityFlags.Model | VisibilityFlags.Nameplate`
  (`Model = 1<<1`, `Nameplate = 1<<11`, `RenderFlags` at `+0x118`, FFXIVClientStructs
  `GameObject.cs`). Penumbra names bit `0x2` `DrawState.Invisibility`; its redraw sets it and
  clears it a frame later, which is how a redraw works.
- Show: clear exactly those bits.
- Walk object-table slots 1–199 (`GameObjectManager.Objects.IndexSorted`), every frame.
- Skip everything while the `NamePlate` addon is hidden (loading, some menus), unless
  Performing — Visibility's own pause.
- "Bound" = `BoundByDuty` (except treasure-map dungeons: `EventId.ContentId ==
  TreasureHuntDirector`), `BetweenAreas`, `WatchingCutscene`, `DutyRecorderPlayback`. Visibility
  does not hide players in a bound area unless the territory is whitelisted, and never hides pets
  there. Solo Mode shows its characters again while bound unless **Also inside duties** is on.

What Solo Mode adds:

| Category | Objects | Owner used for "is it mine / my party's" |
|----------|---------|-------------------------------------------|
| Players | `ObjectKind.Pc`; also `Ornament` (fashion accessory) | its own `EntityId`; ornament = the Pc in the slot before |
| Pets | `BattleNpc` with SubKind `Pet` (not Earthly Star, NameId 6565, which Visibility also excludes) or `Buddy` (chocobo) | `GameObject.OwnerId` |
| Minions | `ObjectKind.Companion` | `Character.CompanionOwnerId` (Visibility keys minions by this too) |
| Mounts | `ObjectKind.Mount` | the Pc in the slot before |

The mount being in the rider's slot + 1 is from Penumbra's `RedrawService.WriteInvisible`, which
hides `tableIndex + 1` separately when it is a Mount or Ornament — i.e. hiding the rider does not
hide the mount.

**Only what Solo Mode hid is ever shown again.** Each hidden slot remembers its object address,
owner entity id and category; a slot is only un-hidden if all three still match. A slot whose
object changed is forgotten without writing to it, and a zone change forgets everything.

Party exception: `GroupManager.MainGroup.IsEntityIdInParty(owner)`, or the owner's
`Character.IsPartyMember` status bit (covers cross-world parties, which are not in `MainGroup`).

## Game options for effects and sounds

Changed through Dalamud `IGameConfig`, the same write the game's own menus make:

| Option | Section | Forced to | Meaning |
|--------|---------|-----------|---------|
| `BattleEffectOther` | `UiConfigOption` | 2 | Character Configuration → Battle Effects → Others: Show None |
| `BattleEffectParty` | `UiConfigOption` | 2 | … Party: Show None (skipped when Keep party visible) |
| `SoundOther` | `SystemConfigOption` | 0 | System Configuration → Sound → Other PCs volume |
| `SoundParty` | `SystemConfigOption` | 0 | … Party Members volume (skipped when Keep party visible) |

All four are `UInt` per Dalamud's own docs (`Dalamud.xml`). `SoundOther`, `SoundParty` exist in
`FFXIV.cfg` (read on 2026-12-27: both 100). **The 0/1/2 = All/Limited/None mapping for the battle
effect options is not yet verified against the live game** — it is the order of the radio buttons
in the menu. The panel shows the live value and its name, so the first time the tool runs the
mapping can be checked against the game menu. Record the result here.

Save/restore: before the first write to an option, the player's value goes into
`Configuration.SoloSavedGameOptions` (keyed `Ui.<name>` / `System.<name>`) and is saved to disk.
It is written back and removed when the tool is switched off (`ITool.OnDisabled`, added for this
tool — the host stops ticking a disabled tool, so it needs a hook to clean up), when its checkbox
is cleared, on plugin unload, and at the next load if the tool is off and values are still saved
(a crash). While the tool is on, the options are re-checked about once a second and re-forced if
the player changed them in the menu; the saved original is never overwritten by a later value.

## Not covered

- Your own pet, minion, mount and effects are never touched.
- Enemy telegraphs are enemy VFX, not affected by the Battle Effects options.
- GPose actors (slots 201+) are outside the walked range.
