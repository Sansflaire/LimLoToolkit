using System;
using System.Linq;

using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;

using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Component.GUI;

using CsGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace LimLoToolkit.Tools;

/// <summary>
/// Auto-requeue for Keybound Brawler: in Keybound Square, interact with the Keybound Registrar
/// and press its register button; when the queue pops, press Commence; when the match ends,
/// close the results. Never moves the player — the Registrar must already be in reach.
///
/// <para>Every value here was recorded from Sansflaire doing it by hand (2026-10-29 03:37–03:46,
/// with a temporary FireCallback + addon-lifecycle recorder, since removed). Verified
/// end-to-end 03:49–03:58: register → Commence → match → results closed → registered again.</para>
/// <list type="bullet">
/// <item>Registrar: EventNpc base ID <b>1058751</b>. Interacting opens <c>KTGEnterDialogue</c>
/// directly (no Talk). Its button fires callback <c>[Int 0]</c>, close; then InDutyQueue sets.</item>
/// <item>Queue pop: <c>ContentsFinderConfirm</c>; Commence fires <c>[Int 8]</c>, close.</item>
/// <item>Results: <c>KTGResult</c>; its close button fires <c>[Int -1]</c>, close, and leaves the
/// duty at once (BoundByDuty clears the same frame). The game writes every player's score as
/// this window opens (saved 03:46:51.5, window 03:46:51.2), so it is closed only once the match
/// has been saved, or after <see cref="ResultsFallbackMs"/> if it never is.</item>
/// </list>
///
/// <para>Each step waits <see cref="ActDelayMs"/> after its window appears, like a person
/// reading it, and an interaction that opens nothing is retried at most
/// <see cref="MaxInteractTries"/> times before auto-requeue stands down.</para>
/// </summary>
internal sealed unsafe class KeyboundRequeue
{
    private const ushort LobbyTerritory = 1360;
    private const uint RegistrarBaseId = 1058751;
    /// <summary>Interact range. The Registrar answered from 2.8 yalms; the game allows a little more.</summary>
    private const float ReachYalms = 5f;
    private const string EnterDialogue = "KTGEnterDialogue";
    private const string QueuePop = "ContentsFinderConfirm";
    private const string Results = "KTGResult";
    private const int RegisterButton = 0;
    private const int CommenceButton = 8;
    private const int CloseButton = -1;
    private const int ResultsFallbackMs = 15000;

    private const int ActDelayMs = 700;
    private const int InteractRetryMs = 3000;
    private const int MaxInteractTries = 3;

    private readonly Configuration _config;

    private long _seenAt = -1;
    private string? _seenAddon;
    private long _nextInteractAt;
    private int _interactTries;
    /// <summary>Matches saved when the results window appeared; -1 while it isn't up.</summary>
    private int _savedAtResults = -1;

    /// <summary>What auto-requeue is doing or waiting for, for the panel.</summary>
    public string Status { get; private set; } = "Off";
    public string? LastError { get; private set; }

    public KeyboundRequeue(Configuration config) => _config = config;

    public void Reset()
    {
        _seenAt = -1;
        _seenAddon = null;
        _interactTries = 0;
        LastError = null;
    }

    /// <param name="matchesSaved">How many matches the scoreboard has saved this session.</param>
    public void Tick(int matchesSaved)
    {
        if (!_config.KeyboundAutoRequeue) { Status = "Off"; return; }
        long now = Environment.TickCount64;

        // The queue pop can come anywhere, so it is checked first.
        if (Press(QueuePop, CommenceButton, now)) { Status = "Accepted the queue"; return; }
        if (Visible(QueuePop)) { Status = "Queue popped — accepting"; return; }

        if (Visible(Results))
        {
            if (_savedAtResults < 0) _savedAtResults = matchesSaved;
            bool saved = matchesSaved > _savedAtResults;
            bool waited = _seenAddon == Results && _seenAt >= 0 && now - _seenAt >= ResultsFallbackMs;
            if ((saved || waited) && Press(Results, CloseButton, now))
            {
                if (!saved) Plugin.Log.Warning("[Keybound] requeue: results closed before the match was saved");
                Status = "Closed the results";
                return;
            }
            if (!saved && !waited) Press(Results, CloseButton, now, armOnly: true);
            Status = saved ? "Closing the results" : "Saving the results";
            return;
        }
        _savedAtResults = -1;

        if (Plugin.ClientState.TerritoryType != LobbyTerritory) { Status = "Waiting for the match to end"; return; }
        if (Plugin.Condition[ConditionFlag.InDutyQueue] || Plugin.Condition[ConditionFlag.WaitingForDuty]
            || Plugin.Condition[ConditionFlag.WaitingForDutyFinder] || Plugin.Condition[ConditionFlag.BoundByDuty])
        {
            _interactTries = 0;
            Status = "In the queue";
            return;
        }

        if (Press(EnterDialogue, RegisterButton, now)) { Status = "Registered — joining the queue"; return; }
        if (Visible(EnterDialogue)) { Status = "Registering"; return; }

        if (LastError != null) { Status = "Stopped"; return; }
        if (Plugin.Condition[ConditionFlag.OccupiedInQuestEvent] || Plugin.Condition[ConditionFlag.InCombat]
            || Plugin.Condition[ConditionFlag.BetweenAreas]) { Status = "Waiting"; return; }
        if (now < _nextInteractAt) return;

        var npc = Plugin.ObjectTable.FirstOrDefault(o => o.ObjectKind == ObjectKind.EventNpc && o.BaseId == RegistrarBaseId);
        var me = Plugin.ObjectTable.LocalPlayer;
        if (npc == null || me == null) { Status = "Keybound Registrar not in sight"; return; }
        float dist = System.Numerics.Vector3.Distance(npc.Position, me.Position);
        if (dist > ReachYalms) { Status = $"Walk to the Keybound Registrar ({dist:0.0} yalms away)"; return; }

        if (_interactTries >= MaxInteractTries)
        {
            LastError = $"talking to the Registrar opened nothing {MaxInteractTries} times in a row";
            Plugin.ChatGui.PrintError($"[LimLo] Keybound auto-requeue stopped — {LastError}. Switch it off and on to retry.");
            return;
        }

        _interactTries++;
        _nextInteractAt = now + InteractRetryMs;
        Plugin.TargetManager.Target = npc;
        var ts = TargetSystem.Instance();
        if (ts != null) ts->InteractWithObject((CsGameObject*)npc.Address, true);
        Plugin.Log.Information($"[Keybound] requeue: talking to the Registrar (try {_interactTries})");
        Status = "Talking to the Keybound Registrar";
    }

    private static bool Visible(string name)
    {
        var unit = (AtkUnitBase*)(nint)Plugin.GameGui.GetAddonByName(name, 1);
        return unit != null && unit->IsVisible;
    }

    /// <summary>
    /// Presses <paramref name="button"/> on <paramref name="addon"/> once it has been on screen
    /// for <see cref="ActDelayMs"/>. Returns true on the tick it pressed. With
    /// <paramref name="armOnly"/> it only starts the on-screen clock and never presses.
    /// </summary>
    private bool Press(string addon, int button, long now, bool armOnly = false)
    {
        var unit = (AtkUnitBase*)(nint)Plugin.GameGui.GetAddonByName(addon, 1);
        if (unit == null || !unit->IsVisible || !unit->IsReady)
        {
            if (_seenAddon == addon) { _seenAddon = null; _seenAt = -1; }
            return false;
        }
        if (_seenAddon != addon) { _seenAddon = addon; _seenAt = now; return false; }
        if (armOnly || _seenAt < 0 || now - _seenAt < ActDelayMs) return false;

        var value = new AtkValue { Type = AtkValueType.Int, Int = button };
        unit->FireCallback(1, &value, true);
        Plugin.Log.Information($"[Keybound] requeue: {addon} → [{button}]");
        _seenAt = -1;   // one press per appearance
        _interactTries = 0;
        return true;
    }
}
