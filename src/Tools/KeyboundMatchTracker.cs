using System;
using System.Collections.Generic;
using System.Linq;

namespace LimLoToolkit.Tools;

/// <summary>
/// Per-match statistics for the history file: how fast the typer went, in which targeting mode
/// and at which settings, what got in its way, and how the score built up over time. Started on
/// entering the match instance, handed to the scoreboard when that match's results appear.
///
/// <para><b>Stuns</b> are read from KTGInput: "Inputs disabled!" closes the bar (AtkValues[2] =
/// false) and counts AtkValues[4] down from <b>7</b>. The pre-round countdown runs 6, 4, 2, 0, so
/// a 7 only appears for a stun. Verified against the 2026-10-28 08:09:24 recording (KBA
/// captures/match-20261028-080659.jsonl): 7 → 1 a second apart, then "Inputs re-enabled!".</para>
///
/// <para><b>Stages</b> are split on the minigame UI being hidden for <see cref="StageGapMs"/>: it
/// disappears for 10–20 s between stages, and a stun leaves it on screen.</para>
/// </summary>
internal sealed class KeyboundMatchTracker
{
    private const int SampleMs = 5000;
    private const int StageGapMs = 5000;
    private const int StunCountdown = 7;

    private sealed class Stage
    {
        public int StartSec;
        public long PlayMs;
        public int Words;
        public int Score = -1;
    }

    private readonly record struct Counters(
        int Words, int Chars, int Backspaces, int Misses, int GazeHolds,
        int LastCallSubmits, int WallSwitches, int TargetsLost, int CharsLost)
    {
        public static Counters Of(KeyboundTyper t) => new(
            t.WordsSubmitted, t.CharsSent, t.BackspacesSent, t.EchoFailures, t.GazeHolds,
            t.LastCallSubmits, t.WallSwitches, t.TargetsLost, t.CharsLost);
    }

    private readonly record struct Settings(int KeyDelayMs, int JitterMs, int ReactionMs, bool VerifyKeys)
    {
        public static Settings Of(Configuration c) => new(c.KeyboundCharDelayMs, c.KeyboundJitterMs, c.KeyboundReactionMs, c.KeyboundVerifyKeys);
    }

    public bool Active { get; private set; }

    private bool _joinedLate;
    private DateTime _startedAt;
    private long _startTick, _lastTick, _lastUiAt;
    private long _playMs, _armedMs, _stunMs;
    private readonly long[] _modeMs = new long[2];
    private readonly int[] _modeWords = new int[2];
    private int _stuns;
    private bool _stunned;
    private int _hpMin, _hpLast, _hpMax, _score;
    private long _nextSampleAt;
    private readonly List<int[]> _timeline = new();
    private readonly List<Stage> _stages = new();
    private Counters _base;
    private int _lastWords;
    private Settings? _settingsStart;
    private Settings _settingsEnd;
    /// <summary>The sliders as of the last tick, typing or not — saved when the typer never typed.</summary>
    private Settings _settingsNow;
    private bool _settingsChanged;

    private int _mgcAtStart = -1;

    /// <param name="mgc">MGC held as the match starts, or -1 if unknown.</param>
    public void Begin(KeyboundTyper typer, bool joinedLate, int mgc)
    {
        _mgcAtStart = mgc;
        long now = Environment.TickCount64;
        Active = true;
        _joinedLate = joinedLate;
        _startedAt = DateTime.Now;
        _startTick = _lastTick = _lastUiAt = now;
        _playMs = _armedMs = _stunMs = 0;
        Array.Clear(_modeMs);
        Array.Clear(_modeWords);
        _stuns = 0;
        _stunned = false;
        _hpMin = int.MaxValue; _hpLast = -1; _hpMax = -1; _score = -1;
        _nextSampleAt = 0;
        _timeline.Clear();
        _stages.Clear();
        _base = Counters.Of(typer);
        _lastWords = typer.WordsSubmitted;
        _settingsStart = null;
        _settingsChanged = false;
    }

    public void Tick(KeyboundTyper typer, Configuration config)
    {
        if (!Active) return;
        _settingsNow = Settings.Of(config);
        long now = Environment.TickCount64;
        long dt = Math.Clamp(now - _lastTick, 0, 1000);
        _lastTick = now;

        var s = typer.Last;
        bool ui = s.WordsVisible || s.InputVisible;
        int mode = Math.Clamp((int)config.KeyboundTargeting, 0, 1);

        if (ui)
        {
            if (_stages.Count == 0 || now - _lastUiAt > StageGapMs)
                _stages.Add(new Stage { StartSec = Sec(now) });
            _lastUiAt = now;
        }
        var stage = _stages.Count > 0 ? _stages[^1] : null;

        if (s.InPlay)
        {
            _playMs += dt;
            if (stage != null) stage.PlayMs += dt;
            if (typer.Armed)
            {
                _armedMs += dt;
                _modeMs[mode] += dt;
                var set = Settings.Of(config);
                if (_settingsStart is null) _settingsStart = set;
                else if (set != _settingsEnd) _settingsChanged = true;
                _settingsEnd = set;
            }
        }

        int words = typer.WordsSubmitted;
        if (words > _lastWords)
        {
            int d = words - _lastWords;
            _modeWords[mode] += d;
            if (stage != null) stage.Words += d;
        }
        _lastWords = words;

        // A stun closes the bar and counts down from 7 (see class remarks).
        if (!_stunned && s.InputVisible && !s.InputArmed && s.Countdown == StunCountdown)
        {
            _stunned = true;
            _stuns++;
        }
        if (_stunned && (s.InputArmed || !s.InputVisible)) _stunned = false;
        if (_stunned) _stunMs += dt;

        if (s.PartyHpMax > 0)
        {
            _hpMax = s.PartyHpMax;
            _hpLast = s.PartyHp;
            _hpMin = Math.Min(_hpMin, s.PartyHp);
        }
        if (s.MyScore >= 0)
        {
            _score = s.MyScore;
            if (stage != null) stage.Score = s.MyScore;
        }

        if (ui && now >= _nextSampleAt)
        {
            _nextSampleAt = now + SampleMs;
            _timeline.Add(new[] { Sec(now), Math.Max(0, _score), words - _base.Words });
        }
    }

    private int Sec(long tick) => (int)((tick - _startTick) / 1000);

    /// <summary>
    /// The finished match's statistics, and the end of tracking it. Null when nothing was tracked.
    /// <paramref name="typer"/> supplies the session counters the match's share is taken from.
    /// </summary>
    /// <param name="mgc">MGC held now, as the match is saved, or -1 if unknown.</param>
    public object? TakeResult(KeyboundTyper typer, int mgc)
    {
        if (!Active) return null;
        Active = false;

        var now = Counters.Of(typer);
        long armed = Math.Max(1, _armedMs);
        string mode = _armedMs == 0 ? "off"
                    : _modeMs[0] >= armed * 0.9 ? "Safety"
                    : _modeMs[1] >= armed * 0.9 ? "Boss"
                    : "mixed";
        object? Set(Settings? x) => x is { } v ? new { keyDelayMs = v.KeyDelayMs, jitterMs = v.JitterMs, reactionMs = v.ReactionMs, verifyKeys = v.VerifyKeys } : null;

        return new
        {
            v = 2,
            startedAt = _startedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            joinedLate = _joinedLate,
            uiSec = Sec(_lastUiAt),
            playSec = Math.Round(_playMs / 1000.0, 1),
            armedSec = Math.Round(_armedMs / 1000.0, 1),
            mode,
            modeSec = new { safety = Math.Round(_modeMs[0] / 1000.0, 1), boss = Math.Round(_modeMs[1] / 1000.0, 1) },
            modeWords = new { safety = _modeWords[0], boss = _modeWords[1] },
            // Key delay, jitter and reaction, always saved: as typed with, or as set when it never typed.
            settingsAtStart = Set(_settingsStart ?? _settingsNow),
            settingsAtEnd = Set(_settingsStart is null ? _settingsNow : _settingsEnd),
            settingsChanged = _settingsChanged,
            words = now.Words - _base.Words,
            chars = now.Chars - _base.Chars,
            backspaces = now.Backspaces - _base.Backspaces,
            misses = now.Misses - _base.Misses,
            gazeHolds = now.GazeHolds - _base.GazeHolds,
            lastCallSubmits = now.LastCallSubmits - _base.LastCallSubmits,
            wallSwitches = now.WallSwitches - _base.WallSwitches,
            targetsLost = now.TargetsLost - _base.TargetsLost,
            charsLost = now.CharsLost - _base.CharsLost,
            stuns = _stuns,
            stunSec = Math.Round(_stunMs / 1000.0, 1),
            hudScore = _score,
            // MGC on the way in and as results are saved. Whether the reward has landed by the
            // save is not yet known, so the per-match gain is the next match's start minus this one's.
            mgcAtStart = _mgcAtStart,
            mgcAtSave = mgc,
            partyHpMin = _hpMin == int.MaxValue ? -1 : _hpMin,
            partyHpEnd = _hpLast,
            partyHpMax = _hpMax,
            stages = _stages.Select(st => new { startSec = st.StartSec, playSec = Math.Round(st.PlayMs / 1000.0, 1), words = st.Words, score = st.Score }),
            timeline = _timeline.ToList(),
        };
    }
}
