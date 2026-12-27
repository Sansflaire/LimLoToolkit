using System;
using System.Collections.Generic;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Config;

using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Group;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Component.GUI;

using BattleNpcSubKind = Dalamud.Game.ClientState.Objects.Enums.BattleNpcSubKind;
using ObjectKind       = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace LimLoToolkit.Tools;

/// <summary>
/// "Not being social right now": while the tool is switched on, other players, their pets,
/// chocobos, minions and mounts stop being drawn, and the game's own effect and sound options for
/// other players are turned down. Everything is put back when the tool is switched off, on unload,
/// and — for the game options — at the next load if the game crashed first.
///
/// **Characters.** Same mechanism as the Visibility plugin (SheepGoMeh/VisibilityPlugin,
/// <c>ObjectVisibilityManager</c>): OR <c>Model | Nameplate</c> into <c>GameObject.RenderFlags</c>
/// and clear exactly those bits again to show. Re-asserted every frame for anything that lost
/// them. Only objects this tool hid are ever un-hidden, and only after confirming the slot still
/// holds the same object, so the game's own hiding and Penumbra's redraw bit are never stomped.
/// Mounts are their own object in the slot after the rider (Penumbra <c>RedrawService</c> hides
/// them separately for the same reason), so they are handled as their own category.
///
/// **Effects and sounds.** Plain game settings through <see cref="Dalamud.Plugin.Services.IGameConfig"/>
/// — the same write the Character Configuration / System Configuration menus make:
/// <c>UiConfigOption.BattleEffectOther/Party</c> (0 Show All, 1 Show Limited, 2 Show None) and
/// <c>SystemConfigOption.SoundOther/Party</c> (volume 0–100). The player's own values are saved to
/// <see cref="Configuration.SoloSavedGameOptions"/> before the first write.
///
/// See docs/solo-mode.md.
/// </summary>
public sealed unsafe class SoloModeTool : ITool
{
    public const string ToolId = "solo-mode";

    public string Id          => ToolId;
    public string Name        => "Solo Mode";
    public string Description => "Hide other players, their pets, minions and mounts, and turn off their effects and sounds, to speed the game up.";
    public string Category    => "Toolkit";

    /// <summary>The bits the Visibility plugin sets. Model stops the draw; Nameplate drops the name.</summary>
    private const VisibilityFlags Invisible = VisibilityFlags.Model | VisibilityFlags.Nameplate;

    /// <summary>The local-player sentinel for "no entity" — the object is not a networked one.</summary>
    private const uint InvalidEntityId = 0xE0000000;

    /// <summary>Earthly Star (AST) is a Pet-subkind object; Visibility never hides it as a pet.</summary>
    private const uint EarthlyStarNameId = 6565;

    /// <summary>Character slots in the object table; same range the Visibility plugin walks.</summary>
    private const int CharacterSlots = 200;

    private enum Kind { Player, Pet, Minion, Mount }

    /// <summary>What we hid in a slot, so it is only ever shown again if it is still the same object.</summary>
    private readonly record struct Hidden(nint Address, uint OwnerEntityId, Kind Kind);

    private readonly Configuration _config;
    private readonly Dictionary<int, Hidden> _hidden = new();
    private readonly int[] _hiddenCounts = new int[4];
    private readonly GameOption[] _options;

    private uint   _lastTerritory;
    private int    _optionTick;
    private string _status = "Waiting for the first tick.";

    public SoloModeTool(Configuration config)
    {
        _config = config;

        _options =
        [
            GameOption.Ui(UiConfigOption.BattleEffectOther, wanted: 2, isEffect: true,  isParty: false, "Battle effects — others"),
            GameOption.Ui(UiConfigOption.BattleEffectParty, wanted: 2, isEffect: true,  isParty: true,  "Battle effects — party"),
            GameOption.Sys(SystemConfigOption.SoundOther,   wanted: 0, isEffect: false, isParty: false, "Sound effects — other PCs"),
            GameOption.Sys(SystemConfigOption.SoundParty,   wanted: 0, isEffect: false, isParty: true,  "Sound effects — party"),
        ];

        // Crash recovery: a previous session forced the options and never put them back. If the
        // tool is on, the tick keeps them forced and the saved originals stay where they are.
        if (_config.SoloSavedGameOptions.Count > 0 && !_config.IsToolEnabled(Id))
        {
            Plugin.Framework.RunOnFrameworkThread(() =>
            {
                try { RestoreAllOptions("startup, tool off"); }
                catch (Exception ex) { Plugin.Log.Error(ex, "Solo Mode: startup restore failed."); }
            });
        }
    }

    // ------------------------------------------------------------------ tick

    public void OnFrameworkUpdate()
    {
        // Game options: about once a second is plenty, and it keeps a menu change from being
        // fought every single frame.
        if (++_optionTick >= 60)
        {
            _optionTick = 0;
            SyncOptions(active: true);
        }

        UpdateCharacters();
    }

    public void OnDisabled()
    {
        ShowAll("tool switched off");
        RestoreAllOptions("tool switched off");
        _status = "Off.";
    }

    private void UpdateCharacters()
    {
        var manager = GameObjectManager.Instance();
        if (manager == null)
            return;

        var local = (GameObject*)manager->Objects.IndexSorted[0];
        if (local == null || local->EntityId == InvalidEntityId)
        {
            _status = "Not logged in.";
            return;
        }

        // A zone change replaces every object; the slots we remember mean nothing any more and
        // must not be written through.
        var territory = Plugin.ClientState.TerritoryType;
        if (territory != _lastTerritory)
        {
            _lastTerritory = territory;
            _hidden.Clear();
        }

        // Visibility's own pause: while the nameplate layer is hidden (loading, some menus) the
        // object table is in flux, so neither hide nor show.
        var namePlate = (AtkUnitBase*)(nint)Plugin.GameGui.GetAddonByName("NamePlate");
        if (namePlate == null || (!namePlate->IsVisible && !Plugin.Condition[ConditionFlag.Performing]))
        {
            _status = "Paused (nameplates hidden — loading or a menu).";
            return;
        }

        var bound = (Plugin.Condition[ConditionFlag.BoundByDuty]
                     && local->EventId.ContentId != EventHandlerContent.TreasureHuntDirector)
                    || Plugin.Condition[ConditionFlag.BetweenAreas]
                    || Plugin.Condition[ConditionFlag.WatchingCutscene]
                    || Plugin.Condition[ConditionFlag.DutyRecorderPlayback];

        var hideHere = !bound || _config.SoloInDuties;
        _status = hideHere ? "Active." : "Inside a duty or cutscene — characters shown (see 'Also inside duties').";

        Array.Clear(_hiddenCounts);

        var slots = Math.Min(CharacterSlots, manager->Objects.IndexSorted.Length);
        for (var i = 1; i < slots; i++)
        {
            var go = (GameObject*)manager->Objects.IndexSorted[i];
            if (go == null)
            {
                _hidden.Remove(i);
                continue;
            }

            if (!Classify(manager, i, go, out var kind, out var owner))
            {
                // Not one of ours any more: whatever we hid here has gone. Never write to it.
                _hidden.Remove(i);
                continue;
            }

            var want = hideHere && owner != local->EntityId && WantsHidden(kind) && !KeptForParty(owner);

            if (want)
            {
                if ((go->RenderFlags & Invisible) != Invisible)
                    go->RenderFlags |= Invisible;

                _hidden[i] = new Hidden((nint)go, owner, kind);
                _hiddenCounts[(int)kind]++;
            }
            else if (_hidden.TryGetValue(i, out var h))
            {
                if (h.Address == (nint)go && h.OwnerEntityId == owner && h.Kind == kind)
                    go->RenderFlags &= ~Invisible;

                _hidden.Remove(i);
            }
        }
    }

    /// <summary>
    /// Which of our categories an object falls in, and the entity id of the player it belongs to.
    /// False for everything else (NPCs, enemies, retainers, objects) — those are never touched.
    /// </summary>
    private static bool Classify(GameObjectManager* manager, int slot, GameObject* go, out Kind kind, out uint owner)
    {
        kind  = Kind.Player;
        owner = InvalidEntityId;

        switch (go->ObjectKind)
        {
            case ObjectKind.Pc:
                kind  = Kind.Player;
                owner = go->EntityId;
                return owner != InvalidEntityId;

            case ObjectKind.BattleNpc when go->SubKind == (byte)BattleNpcSubKind.Pet
                                           && ((Character*)go)->NameId != EarthlyStarNameId:
            case ObjectKind.BattleNpc when go->SubKind == (byte)BattleNpcSubKind.Buddy:
                kind  = Kind.Pet;
                owner = go->OwnerId;
                return owner != InvalidEntityId && owner != 0;

            case ObjectKind.Companion:
                kind  = Kind.Minion;
                owner = ((Character*)go)->CompanionOwnerId;
                return owner != InvalidEntityId && owner != 0;

            case ObjectKind.Mount:
            case ObjectKind.Ornament:
            {
                // A mount (or fashion accessory) sits in the slot right after its rider.
                var rider = slot > 0 ? (GameObject*)manager->Objects.IndexSorted[slot - 1] : null;
                if (rider == null || rider->ObjectKind != ObjectKind.Pc)
                    return false;

                kind  = go->ObjectKind == ObjectKind.Mount ? Kind.Mount : Kind.Player;
                owner = rider->EntityId;
                return owner != InvalidEntityId;
            }

            default:
                return false;
        }
    }

    private bool WantsHidden(Kind kind) => kind switch
    {
        Kind.Player => _config.SoloHidePlayers,
        Kind.Pet    => _config.SoloHidePets,
        Kind.Minion => _config.SoloHideMinions,
        Kind.Mount  => _config.SoloHideMounts,
        _           => false,
    };

    private bool KeptForParty(uint ownerEntityId)
    {
        if (!_config.SoloKeepPartyVisible)
            return false;

        var group = GroupManager.Instance();
        if (group != null && group->MainGroup.MemberCount > 0 && group->MainGroup.IsEntityIdInParty(ownerEntityId))
            return true;

        // Cross-world parties are not in MainGroup; the character's own party bit covers them.
        var chara = (Character*)CharacterManager.Instance()->LookupBattleCharaByEntityId(ownerEntityId);
        return chara != null && chara->IsPartyMember;
    }

    /// <summary>Un-hides everything this tool hid that is still the same object in the same slot.</summary>
    private void ShowAll(string why)
    {
        if (_hidden.Count == 0)
            return;

        var shown   = 0;
        var manager = GameObjectManager.Instance();
        if (manager != null)
        {
            foreach (var (slot, h) in _hidden)
            {
                var go = (GameObject*)manager->Objects.IndexSorted[slot];
                if (go == null || (nint)go != h.Address)
                    continue;

                if (!Classify(manager, slot, go, out var kind, out var owner) || kind != h.Kind || owner != h.OwnerEntityId)
                    continue;

                go->RenderFlags &= ~Invisible;
                shown++;
            }
        }

        _hidden.Clear();
        Array.Clear(_hiddenCounts);
        Plugin.Log.Information($"Solo Mode: showed {shown} hidden object(s) ({why}).");
    }

    // ------------------------------------------------------------------ game options

    private bool WantsOption(GameOption o)
        => (o.IsEffect ? _config.SoloHideEffects : _config.SoloMuteSounds)
           && (!o.IsParty || !_config.SoloKeepPartyVisible);

    private void SyncOptions(bool active)
    {
        var changed = false;

        foreach (var o in _options)
        {
            try
            {
                if (active && WantsOption(o))
                {
                    if (!o.TryRead(out var now))
                    {
                        o.LastNote = "unreadable";
                        continue;
                    }

                    if (now == o.Wanted)
                        continue;

                    // Only the FIRST value seen is the player's own; anything later is ours.
                    if (_config.SoloSavedGameOptions.TryAdd(o.Key, now))
                        changed = true;

                    o.Write(o.Wanted);
                    o.LastNote = $"set {o.Wanted} (was {now})";
                    Plugin.Log.Information($"Solo Mode: {o.Key} {now} -> {o.Wanted}");
                }
                else if (_config.SoloSavedGameOptions.TryGetValue(o.Key, out var saved))
                {
                    o.Write(saved);
                    _config.SoloSavedGameOptions.Remove(o.Key);
                    changed = true;
                    o.LastNote = $"restored {saved}";
                    Plugin.Log.Information($"Solo Mode: {o.Key} restored to {saved}");
                }
            }
            catch (Exception ex)
            {
                o.LastNote = $"{ex.GetType().Name}: {ex.Message}";
                Plugin.Log.Error(ex, $"Solo Mode: could not sync {o.Key}.");
            }
        }

        if (changed)
            Plugin.SaveConfiguration();
    }

    private void RestoreAllOptions(string why)
    {
        if (_config.SoloSavedGameOptions.Count == 0)
            return;

        Plugin.Log.Information($"Solo Mode: restoring game options ({why}).");
        SyncOptions(active: false);
    }

    // ------------------------------------------------------------------ panel

    public void Draw()
    {
        UiHelpers.SectionHeader("Solo Mode");
        UiHelpers.Muted(
            "For when you are not being social. While this tool is switched on, other players and " +
            "everything that belongs to them stop being drawn, and their spell effects and sounds " +
            "are turned off. Switch the tool off in Settings (or type /limlo solo) and everything " +
            "comes back.");

        ImGui.Spacing();
        UiHelpers.SectionHeader("Hide");

        Toggle("Other players", _config.SoloHidePlayers, v => _config.SoloHidePlayers = v,
            "Character models and nameplates. Hidden players cannot be clicked; the party list still works.");
        Toggle("Pets and chocobos", _config.SoloHidePets, v => _config.SoloHidePets = v,
            "Battle pets and chocobo companions belonging to other players. Your own are never hidden.");
        Toggle("Minions", _config.SoloHideMinions, v => _config.SoloHideMinions = v,
            "Other players' minions. Yours stays.");
        Toggle("Mounts", _config.SoloHideMounts, v => _config.SoloHideMounts = v,
            "Other players' mounts. A mount is its own object, so with players shown but mounts hidden, riders float.");
        Toggle("Spell and battle effects (VFX)", _config.SoloHideEffects, v => _config.SoloHideEffects = v,
            "Sets the game's own Battle Effects options for Others (and Party) to Show None. Your own effects and enemy telegraphs are not affected.");
        Toggle("Their sound effects (SFX)", _config.SoloMuteSounds, v => _config.SoloMuteSounds = v,
            "Sets the game's own sound-effect volume for Other PCs (and Party) to 0. Your own sounds are not affected.");

        ImGui.Spacing();
        UiHelpers.SectionHeader("Exceptions");

        Toggle("Keep party members visible", _config.SoloKeepPartyVisible, v => _config.SoloKeepPartyVisible = v,
            "Party members, their pets, minions and mounts stay drawn, and the Party effect and sound options are left alone.");
        Toggle("Also inside duties", _config.SoloInDuties, v => _config.SoloInDuties = v,
            "Off: characters reappear inside duties and cutscenes, like the Visibility plugin. The effect and sound settings apply everywhere either way.");

        ImGui.Spacing();
        UiHelpers.SectionHeader("Status");
        UiHelpers.Colored(_status.StartsWith("Active", StringComparison.Ordinal) ? UiHelpers.Good : UiHelpers.Warn, _status);

        if (ImGui.BeginTable("##limlo-solo-status", 2, ImGuiTableFlags.SizingFixedFit))
        {
            UiHelpers.Row("Players hidden", _hiddenCounts[(int)Kind.Player].ToString());
            UiHelpers.Row("Pets hidden",    _hiddenCounts[(int)Kind.Pet].ToString());
            UiHelpers.Row("Minions hidden", _hiddenCounts[(int)Kind.Minion].ToString());
            UiHelpers.Row("Mounts hidden",  _hiddenCounts[(int)Kind.Mount].ToString());
            ImGui.EndTable();
        }

        ImGui.Spacing();
        UiHelpers.SectionHeader("Game settings");
        UiHelpers.Muted(
            "These are the game's own options. Your values are saved before the first change and put " +
            "back when the tool is switched off — even after a crash, at the next load. While the tool " +
            "is on, changing them in the game menu is undone within a second.");

        if (ImGui.BeginTable("##limlo-solo-options", 4, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn("Option");
            ImGui.TableSetupColumn("Now");
            ImGui.TableSetupColumn("Yours (saved)");
            ImGui.TableSetupColumn("Last action");
            ImGui.TableHeadersRow();

            foreach (var o in _options)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(o.Label);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(o.TryRead(out var now) ? o.Describe(now) : "?");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(_config.SoloSavedGameOptions.TryGetValue(o.Key, out var saved) ? o.Describe(saved) : "—");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(o.LastNote);
            }

            ImGui.EndTable();
        }
    }

    private static void Toggle(string label, bool value, Action<bool> set, string help)
    {
        if (ImGui.Checkbox($"{label}###limlo-solo-{label}", ref value))
        {
            set(value);
            Plugin.SaveConfiguration();
        }

        UiHelpers.HelpMarker(help);
    }

    public void Dispose()
    {
        try
        {
            if (!Plugin.Framework.IsInFrameworkUpdateThread)
                Plugin.Log.Warning("Solo Mode: disposing off the framework thread; restoring anyway.");

            ShowAll("plugin unloading");
            RestoreAllOptions("plugin unloading");
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Solo Mode: restore on unload failed.");
        }
    }

    // ------------------------------------------------------------------ option plumbing

    private sealed class GameOption
    {
        public required string Key      { get; init; }
        public required string Label    { get; init; }
        public required uint   Wanted   { get; init; }
        public required bool   IsEffect { get; init; }
        public required bool   IsParty  { get; init; }
        public string          LastNote { get; set; } = "—";

        private UiConfigOption?     _ui;
        private SystemConfigOption? _sys;

        public static GameOption Ui(UiConfigOption o, uint wanted, bool isEffect, bool isParty, string label)
            => new() { Key = $"Ui.{o}", Label = label, Wanted = wanted, IsEffect = isEffect, IsParty = isParty, _ui = o };

        public static GameOption Sys(SystemConfigOption o, uint wanted, bool isEffect, bool isParty, string label)
            => new() { Key = $"System.{o}", Label = label, Wanted = wanted, IsEffect = isEffect, IsParty = isParty, _sys = o };

        public bool TryRead(out uint value)
        {
            value = 0;
            try
            {
                if (_ui is { } u)  return Plugin.GameConfig.TryGet(u, out value);
                if (_sys is { } s) return Plugin.GameConfig.TryGet(s, out value);
            }
            catch
            {
                // Unreadable is reported as such by the caller.
            }

            return false;
        }

        public void Write(uint value)
        {
            if (_ui is { } u)       Plugin.GameConfig.Set(u, value);
            else if (_sys is { } s) Plugin.GameConfig.Set(s, value);
        }

        public string Describe(uint value) => IsEffect
            ? value switch { 0 => "Show All", 1 => "Show Limited", 2 => "Show None", _ => value.ToString() }
            : $"{value}%";
    }
}
