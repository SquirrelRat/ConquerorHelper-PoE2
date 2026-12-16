using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ExileCore2;
using RectangleF = ExileCore2.Shared.RectangleF;

// ConquerorHelper — fresh planner/placement helper for the Conquerors army system.
// Architecture: GameReader (verified game reads) -> pure TroopModel/CombatModel/Solver
// (offline-testable, no game types) -> DrawUi (animated badges/breakdown/preview).
// The solver tracks the best board for every objective in one pass, so picking an
// objective per battle is instant. See README.md for the model notes.

namespace ConquerorHelper;

public partial class ConquerorHelper : BaseSettingsPlugin<ConquerorHelperSettings>
{
    private GameReader _reader = null!;
    private DrawUi _ui = null!;
    private readonly HashSet<string> _logged = new();

    private BattleInfo? _battle;
    private IReadOnlyDictionary<string, PlanCandidate>? _plans;
    private string? _plansKey;
    private string? _planObjective;
    private long _solvedAtTick;
    private string? _battleKey;
    private Task<IReadOnlyDictionary<string, PlanCandidate>>? _solving;
    private string? _solvingKey;
    private CancellationTokenSource? _cancelSolving;
    private string? _solveFaultKey;
    private long _solveFaultTick;
    private string? _chooseFaultKey;
    private long _chooseFaultTick;
    private string? _armyLayoutSig;
    private long _solvingStartedTick;
    private long _choosingStartedTick;
    private int[]? _lastSlots;

    // The army and stock the current plans were solved for. A plan is only drawn while the live
    // army still matches these, so a roster change cannot paint badges onto the wrong squads
    // during the window where the previous plan is kept on screen.
    private SquadState[]? _solveArmy;
    private SquadState[]? _solveStock;
    private SquadState[]? _plansArmy;
    private SquadState[]? _plansStock;

    // One flaky read must not wipe the plans and restart a multi-second solve: the last good
    // battle is held for a moment and only cleared when the read stays gone.
    private long _battleLostAt;

    private PreplanInfo? _preplan;
    private SquadState[]? _chosen;
    private string? _chosenKey;
    private int[]? _chosenSlots;
    private SquadState[]? _prevChosen;
    private int[]? _prevChosenSlots;
    private HashSet<int> _changedSlots = new();
    private long _changedAtTick;
    private string? _preplanKey;
    private Task<SquadState[]>? _choosing;
    private string? _choosingKey;
    private CancellationTokenSource? _cancelChoosing;

    private bool _auditPending;
    private bool _auditStarted;
    private Dictionary<int, int> _auditBefore = new();
    private float _auditPredictedLost;
    private float _auditPredictedDealt;
    private string _auditKey = "";
    private long _battleNullSince;

    private (int TroopKey, int Count)? _heldCache;
    private long _heldNextTick;

    // After a click that ends a carry (placed, returned, dismissed) the game's floating troop
    // frame can linger; ReadHeld() would resurrect the carry pill from it. Trust our own click
    // state for a moment, then keep ignoring a frame that still reports the squad we put down.
    private long _heldSuppressUntil;
    private (int TroopKey, int Count)? _heldIgnored;
    // Battle-power loss tracker. Phase: 0 none, 1 placing (baseline follows placements),
    // 2 fighting (baseline frozen at the start click), 3 finished (bar hidden, summary stays).
    private int _bpPhase;
    private int _bpBasePlayer;
    private int _bpBaseEnemy;
    private int _bpCurPlayer;
    private int _bpCurEnemy;
    private int _bpCandPlayer;
    private int _bpCandEnemy;
    private bool _bpHasCandidate;
    private bool _bpHasLive;
    private bool _bpBaselineKnown;
    private long _bpNextTick;
    private RectangleF _bpRect;
    private bool _bpRectKnown;

    private int _dragSlot = -1;
    // What was picked up, captured at click time. The dense index can re-resolve to a different
    // squad if the army reflows before the squad is put down.
    private int _dragKey = -1;
    private int _dragCount;
    private int _carryKey = -1;
    private int _carryCount;
    private bool _mouseWasDown;

    // Althea run tracker: baseline snapshot of her slot counts, diffed against later
    // readings to report troops lost since baseline (no published loss formula exists -
    // this learns rates from the player's own expeditions). Persisted to
    // ConfigDirectory/althea_baseline.json; all file IO runs on workers.
    private Dictionary<int, int> _altheaBaseline = new();
    private DateTime _altheaBaselineAt = DateTime.MinValue;
    private volatile bool _altheaLoaded;
    private long _altheaNextCheckAt;
    private Task _altheaWriteChain = Task.CompletedTask;

    private string AltheaBaselinePath =>
        System.IO.Path.Combine(ConfigDirectory, "althea_baseline.json");

    public override bool Initialise()
    {
        _reader = new GameReader(GameController, Fail);
        _ui = new DrawUi(GameController, _reader);
        _altheaLoaded = false;
        _ = Task.Run(LoadAltheaBaseline);
        return true;
    }

    private void ResetTransient()
    {
        if (_solving != null)
        {
            _cancelSolving?.Cancel();
            _solving = null;
            _solvingKey = null;
        }

        _cancelSolving?.Dispose();
        _cancelSolving = null;
        CancelChoosing();
        _battle = null;
        _plans = null;
        _plansKey = null;
        _planObjective = null;
        _battleKey = null;
        _solveFaultKey = null;
        _preplan = null;
        _chosen = null;
        _chosenKey = null;
        _chosenSlots = null;
        _preplanKey = null;
        _chooseFaultKey = null;
        _prevChosen = null;
        _prevChosenSlots = null;
        _lastSlots = null;
        _changedSlots.Clear();
        _changedAtTick = 0;
        _altheaNextCheckAt = 0;
        _armyLayoutSig = null;
        _heldCache = null;
        _heldNextTick = 0;
        _heldSuppressUntil = 0;
        _heldIgnored = null;
        _dragSlot = -1;
        _dragKey = -1;
        _dragCount = 0;
        _carryKey = -1;
        _carryCount = 0;
        _battleLostAt = 0;
        _bpPhase = 0;
        _bpBasePlayer = _bpBaseEnemy = _bpCurPlayer = _bpCurEnemy = _bpCandPlayer = _bpCandEnemy = 0;
        _bpHasCandidate = false;
        _bpHasLive = false;
        _bpBaselineKnown = false;
        _bpNextTick = 0;
        _bpRect = default;
        _bpRectKnown = false;
        _solveArmy = null;
        _solveStock = null;
        _plansArmy = null;
        _plansStock = null;
        _mouseWasDown = false;
        _auditPending = false;
        _auditStarted = false;
        _auditBefore.Clear();
        _battleNullSince = 0;
        _reader?.ResetAtlasCache();
        if (_ui != null)
            _ui.ClearChips();
    }

    public override void AreaChange(AreaInstance area)
    {
        _logged.Clear();
        ResetTransient();
    }

    private bool Fail(string message)
    {
        if (_logged.Add(message))
            LogError($"{Name}: {message}", 10);
        return false;
    }

    public override void Tick()
    {
        try
        {
            if (!GameController.InGame)
            {
                ResetTransient();
                return;
            }

            UpdateBattle();
            UpdateBattlePower();
            UpdateDragAndHeld();
            UpdatePreplan();
            TickAltheaTracker();
            UpdateAudit();
        }
        catch (Exception e)
        {
            _battle = null;
            _preplan = null;
            Fail($"{e.GetType().Name}: {e.Message}");
        }
    }

    private void LoadAltheaBaseline()
    {
        try
        {
            var path = AltheaBaselinePath;
            if (System.IO.File.Exists(path))
            {
                var text = System.IO.File.ReadAllText(path);
                var atIdx = text.IndexOf("\"at\":\"", StringComparison.Ordinal);
                var countsIdx = text.IndexOf("\"counts\":{", StringComparison.Ordinal);
                if (atIdx >= 0 && countsIdx > atIdx)
                {
                    var atStart = atIdx + 6;
                    var atEnd = text.IndexOf('"', atStart);
                    var atText = text[atStart..atEnd];
                    var counts = new Dictionary<int, int>();
                    var body = text[(countsIdx + 10)..];
                    var close = body.IndexOf('}');
                    if (close > 0)
                        body = body[..close];
                    foreach (var part in body.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var kv = part.Split(':');
                        if (kv.Length == 2
                            && int.TryParse(kv[0].Trim('"', ' '), out var key)
                            && int.TryParse(kv[1].Trim(), out var val))
                            counts[key] = val;
                    }

                    if (counts.Count > 0 && DateTime.TryParse(atText, out var at))
                    {
                        _altheaBaseline = counts;
                        _altheaBaselineAt = at;
                    }
                }
            }
        }
        catch
        {
            // Corrupt/missing baseline: the next tracker check recaptures one.
        }

        _altheaLoaded = true;
    }

    private void CaptureAltheaBaseline(Dictionary<int, int> current)
    {
        _altheaBaseline = new Dictionary<int, int>(current);
        _altheaBaselineAt = DateTime.Now;
        var sb = new System.Text.StringBuilder();
        sb.Append("{\"at\":\"").Append(_altheaBaselineAt.ToString("yyyy-MM-ddTHH:mm:ss")).Append("\",\"counts\":{");
        var first = true;
        foreach (var kv in _altheaBaseline)
        {
            if (!first)
                sb.Append(',');
            first = false;
            sb.Append('"').Append(kv.Key).Append("\":").Append(kv.Value);
        }

        sb.Append("}}");
        var json = sb.ToString();
        var path = AltheaBaselinePath;
        var dir = ConfigDirectory;
        // Serialised through a task chain: rapid recaptures can never land out of order.
        _altheaWriteChain = _altheaWriteChain.ContinueWith(_ =>
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(path, json);
            }
            catch
            {
                // Persistence is best-effort; the in-memory baseline still tracks this session.
            }
        });
    }

    private void TickAltheaTracker()
    {
        if (!_altheaLoaded || !_reader.ArmyWindowVisible)
            return;
        var now = Environment.TickCount64;
        if (now < _altheaNextCheckAt)
            return;
        _altheaNextCheckAt = now + 500;
        var slots = _reader.ReadAltheaSlots();
        if (slots.Length == 0)
            return;
        var current = new Dictionary<int, int>();
        var totalNow = 0;
        foreach (var slot in slots)
            if (slot.Troop is { } troop)
            {
                current[troop.Key] = current.GetValueOrDefault(troop.Key) + slot.Count;
                totalNow += slot.Count;
            }

        if (totalNow == 0)
        {
            _ui.AltheaLossText = null;
            return;
        }

        var baselineTotal = 0;
        foreach (var kv in _altheaBaseline)
            baselineTotal += kv.Value;
        // First sight, or troops topped up beyond the baseline: take a fresh baseline.
        if (_altheaBaseline.Count == 0 || totalNow > baselineTotal)
        {
            CaptureAltheaBaseline(current);
            _ui.AltheaLossText = null;
            return;
        }

        var lost = 0;
        foreach (var kv in _altheaBaseline)
            lost += Math.Max(0, kv.Value - current.GetValueOrDefault(kv.Key));
        _ui.AltheaLossText = lost > 0 ? $"-{lost} since {_altheaBaselineAt:HH:mm}" : null;
    }

    // Tracks the game's battle-power bar. While placing, the baseline follows the placed squads'
    // power; it freezes when the start button goes away (fight on). When the bar panel hides at
    // battle end, the phase flips to finished and the summary stays up until the next placement
    // or an area change. Exact per-troop losses are not readable mid-fight (the roster lists are
    // stale snapshots in-area); power lost is the live indicator.
    private void UpdateBattlePower()
    {
        // Finished summaries clear as soon as the battle object goes, checked every tick (one
        // property read); the element reads themselves throttle to 10 Hz outside the fight.
        if (_bpPhase == 3 && !_reader.BattleObjectPresent)
        {
            _bpPhase = 0;
            _bpHasCandidate = false;
            _bpHasLive = false;
            _bpBaselineKnown = false;
            return;
        }

        var now = Environment.TickCount64;
        if (_bpPhase != 2 && now < _bpNextTick)
            return;
        _bpNextTick = now + 100;

        var bp = _reader.ReadBattlePower();
        var valid = bp?.Valid ?? false;
        var visible = bp?.Visible ?? false;
        var player = bp?.Player ?? 0;
        var enemy = bp?.Enemy ?? 0;
        var rect = bp?.Rect ?? default;

        if (_reader.BattleStartVisible)
        {
            if (_bpPhase != 1)
            {
                // New battle: nothing from the previous one may leak into its baseline.
                _bpHasCandidate = false;
                _bpHasLive = false;
                _bpBaselineKnown = false;
            }

            _bpPhase = 1;
            if (valid && (player > 0 || enemy > 0))
            {
                _bpCandPlayer = player;
                _bpCandEnemy = enemy;
                _bpHasCandidate = true;
            }
        }
        else if (_bpPhase == 1)
        {
            if (visible)
            {
                // The bar appearing while the start button is gone is the fight beginning:
                // freeze the placement candidate as the baseline, provenance known.
                _bpBasePlayer = _bpHasCandidate ? _bpCandPlayer : player;
                _bpBaseEnemy = _bpHasCandidate ? _bpCandEnemy : enemy;
                _bpCurPlayer = _bpBasePlayer;
                _bpCurEnemy = _bpBaseEnemy;
                _bpBaselineKnown = _bpHasCandidate;
                _bpPhase = 2;
            }
            else if (!_reader.BattleObjectPresent)
            {
                // Backed out of placement and the battle is gone: reset, no phantom summary.
                _bpPhase = 0;
                _bpHasCandidate = false;
                _bpHasLive = false;
                _bpBaselineKnown = false;
                return;
            }
            // Otherwise the window was closed mid-placement: stay in phase 1, candidate kept.
        }
        else if (_bpPhase == 0)
        {
            if (!visible)
                return;
            // Plugin enabled/reloaded mid-fight: baseline is the current strength, provenance
            // unknown — the overlay stays suppressed for this fight rather than misreport.
            _bpBasePlayer = player;
            _bpBaseEnemy = enemy;
            _bpCurPlayer = player;
            _bpCurEnemy = enemy;
            _bpBaselineKnown = false;
            _bpPhase = 2;
        }

        if (_bpPhase == 2)
        {
            if (valid)
            {
                _bpCurPlayer = player;
                _bpCurEnemy = enemy;
                _bpHasLive = true;
            }

            if (!visible && _bpHasLive)
                _bpPhase = 3;
        }
        else if (_bpPhase == 3 && valid)
        {
            // The element keeps its final numbers after hiding; refresh so a settle tick wins.
            _bpCurPlayer = player;
            _bpCurEnemy = enemy;
        }

        if (visible && rect.Width > 0 && rect.Height > 0)
        {
            _bpRect = rect;
            _bpRectKnown = true;
        }
    }

    private string ActiveObjective()
    {
        var fromSettings = Settings.Objective.Value;
        // Old strategy names from saved settings map onto the new roster.
        return fromSettings switch
        {
            "Steady" => Solver.Steady,
            "Safeguard" => Solver.Safeguard,
            "Overwhelm" => Solver.Overwhelm,
            "Blitz" => Solver.Blitz,
            "Bodyguard" => Solver.Bodyguard,
            "Least losses" => Solver.Safeguard,
            "Fewest losses" => Solver.Safeguard,
            "Surest win" => Solver.Overwhelm,
            _ when Solver.Objectives.Contains(fromSettings) => fromSettings,
            _ => Solver.Steady,
        };
    }

    // Click-to-carry state. The game attaches the squad to the cursor on click (no hold-drag):
    // a click on a panel portrait picks it up, the next click anywhere places it. Falls back to
    // the held-element scan. The scan walks all UI children, so it runs at 10 Hz in Tick.
    private void UpdateDragAndHeld()
    {
        // Carry state must not outlive its view: closing the army or battle window drops the squad
        // in game, and our own latch would otherwise keep asserting a pill nothing is holding.
        if (!_reader.ArmyWindowVisible && !_reader.BattleWindowVisible)
        {
            _dragSlot = -1;
            _dragKey = -1;
            _dragCount = 0;
            _carryKey = -1;
            _carryCount = 0;
            _heldCache = null;
        }

        var down = _reader.LeftMouseDown;
        var clicked = down && !_mouseWasDown;
        _mouseWasDown = down;
        if (_reader.EscapeDown || _reader.RightMouseDown)
        {
            if (_carryKey >= 0)
                _heldIgnored = (_carryKey, _carryCount);
            else if (_dragKey >= 0)
                _heldIgnored = (_dragKey, _dragCount);
            if (_dragSlot >= 0 || _carryKey >= 0)
                _heldSuppressUntil = Environment.TickCount64 + 900;
            _dragSlot = -1;
            _dragKey = -1;
            _dragCount = 0;
            _carryKey = -1;
            _carryCount = 0;
            _heldCache = null;
        }

        if (clicked)
        {
            var click = _reader.MousePosition;
            var chipHit = false;
            // Modal split dialog check at CLICK time (visibility-based, like the draw path):
            // ReadSplit() also returns null while the window is visible but unresolved, which
            // let dialog clicks leak into pickup logic. While a dialog is open, chips are
            // inert too (their rects may be stale from before it opened).
            var splitOpenNow = _reader.ReadSplitRect() != null || _reader.CurrencySplitRect() != null;
            // Filter chip first: cycling the troop filter must not touch carry state. Gated on
            // the army window actually being up, so a stale rect can never eat a battle click.
            // (Header dropdowns were tried and removed: their menus dropped over the army
            // slots, where hovering raises the game tooltip and suppression hid the menu
            // before it could be clicked. Always-visible header chips cannot hit that.)
            // Althea strength text toggles her loadout advisor ON/OFF.
            if (!splitOpenNow && _reader.ArmyWindowVisible && _ui.LastAltheaChip is { } altheaRect
                && click.X >= altheaRect.Left && click.X <= altheaRect.Right && click.Y >= altheaRect.Top && click.Y <= altheaRect.Bottom)
            {
                _ui.ToggleAltheaAdvisor();
                chipHit = true;
            }

            if (!chipHit && !splitOpenNow && _reader.ArmyWindowVisible && _ui.LastFilterChip is { } filterRect
                && click.X >= filterRect.Left && click.X <= filterRect.Right && click.Y >= filterRect.Top && click.Y <= filterRect.Bottom)
            {
                _ui.CycleTroopFilter();
                chipHit = true;
            }

            foreach (var (chipName, chipRect) in !splitOpenNow && (_battle != null || _reader.ArmyWindowVisible) ? _ui.LastChips : [])
            {
                if (chipHit)
                    break;
                if (click.X >= chipRect.Left && click.X <= chipRect.Right && click.Y >= chipRect.Top && click.Y <= chipRect.Bottom)
                {
                    Settings.Objective.Value = chipName;
                    chipHit = true;
                    // The game still receives this click; resync carry state to it.
                    if (_dragSlot >= 0 || _carryKey >= 0)
                    {
                        _heldSuppressUntil = Environment.TickCount64 + 900;
                        // Same lingering-frame guard as every other carry-ending click.
                        _heldIgnored = _carryKey >= 0 ? (_carryKey, _carryCount) : _dragKey >= 0 ? (_dragKey, _dragCount) : null;
                        _heldCache = null;
                    }

                    _dragSlot = -1;
                    _dragKey = -1;
                    _dragCount = 0;
                    _carryKey = -1;
                    _carryCount = 0;
                    break;
                }
            }

            if (!chipHit)
            {
                if (_battle != null)
                {
                    // Clicking the carried squad's own portrait again returns it (toggle off).
                    var wasSlot = _dragSlot;
                    if (wasSlot >= 0 || _carryKey >= 0)
                    {
                        _heldSuppressUntil = Environment.TickCount64 + 900;
                        if (wasSlot >= 0 && wasSlot < _battle.Management.Army.Length)
                        {
                            var ended = _battle.Management.Army[wasSlot];
                            _heldIgnored = (ended.Troop.Key, ended.Count);
                        }
                        else if (_carryKey >= 0)
                        {
                            _heldIgnored = (_carryKey, _carryCount);
                        }

                        _heldCache = null;
                    }

                    _dragSlot = -1;
                    _dragKey = -1;
                    _dragCount = 0;
                    _carryKey = -1;
                    if (_reader.ReadBattlePanelRects() is { } rects)
                        for (var i = 0; i < rects.Length; i++)
                        {
                            var r = rects[i];
                            if (click.X >= r.Left && click.X <= r.Right && click.Y >= r.Top && click.Y <= r.Bottom)
                            {
                                // Panel rects are slot-indexed; map slot -> dense army index, and
                                // capture what was picked up so a reflow cannot relabel it.
                                var dense = Array.FindIndex(_battle.Management.Army, a => a.Slot == i);
                                _dragSlot = dense < 0 || dense == wasSlot ? -1 : dense;
                                if (_dragSlot >= 0)
                                {
                                    var picked = _battle.Management.Army[_dragSlot];
                                    _dragKey = picked.Troop.Key;
                                    _dragCount = picked.Count;
                                }

                                break;
                            }
                        }
                }
                else if (_preplan != null)
                {
                    var reservesNow = _reader.ReadReservePortraits();
                    // Modal split dialog open: clicks belong to it, not to carry pickup.
                    if (!splitOpenNow)
                    {
                        var wasKey = _carryKey;
                        var wasCount = _carryCount;
                        if (wasKey >= 0)
                        {
                            // Placed, returned or dismissed: stop trusting the game's lingering
                            // floating frame so the carry pill and its arrow go away at once.
                            _heldSuppressUntil = Environment.TickCount64 + 900;
                            _heldIgnored = (wasKey, wasCount);
                            _heldCache = null;
                        }

                        _carryKey = -1;
                        _carryCount = 0;
                        var slots = _reader.ReadArmySlotRects();
                        var hitSlot = -1;
                        if (slots != null)
                            for (var i = 0; i < slots.Length; i++)
                            {
                                var r = slots[i];
                                if (click.X >= r.Left && click.X <= r.Right && click.Y >= r.Top && click.Y <= r.Bottom)
                                {
                                    hitSlot = i;
                                    break;
                                }
                            }

                        if (hitSlot >= 0)
                        {
                            // Clicking an army slot while carrying completes the placement/swap in
                            // game: clear the carry. Only pick up the slot's occupant when hands are empty
                            // (previously this re-picked the occupant, leaving the carry tile+line open).
                            if (wasKey < 0)
                            {
                                var squad = _preplan.Management.Army.FirstOrDefault(a => a.Slot == hitSlot);
                                if (squad != null)
                                {
                                    _carryKey = squad.Troop.Key;
                                    _carryCount = squad.Count;
                                }
                            }
                        }
                        else
                        {
                            // Clip to the reserve viewport: below-the-fold portraits project
                            // rects under the window and must not phantom-pick on map clicks.
                            var clip = GameController.IngameState.IngameUi.ConquerorsArmyWindow?.ReserveList?.GetClientRectCache;
                            var hitReserve = reservesNow.FirstOrDefault(r =>
                                click.X >= r.Rect.Left && click.X <= r.Rect.Right && click.Y >= r.Rect.Top && click.Y <= r.Rect.Bottom
                                && (clip is not { } c || (click.X >= c.Left && click.X <= c.Right && click.Y >= c.Top && click.Y <= c.Bottom)));
                            // A click on the roster while holding a squad puts it back down (the game
                            // may reflow the grid, so the portrait under the cursor can be a different
                            // one) — never treat that as a fresh pickup, or the pill survives the
                            // put-down showing a squad nothing is holding.
                            if (hitReserve != null && wasKey < 0)
                            {
                                _carryKey = hitReserve.TroopKey;
                                _carryCount = hitReserve.Count;
                            }
                        }
                    }
                }
            }
        }

        _mouseWasDown = down;

        var now = Environment.TickCount64;
        if (now < _heldNextTick)
            return;
        _heldNextTick = now + 100;
        if (_dragSlot >= 0 && _dragKey >= 0)
            _heldCache = (_dragKey, _dragCount);
        else if (_carryKey >= 0)
            _heldCache = (_carryKey, _carryCount);
        else if (now < _heldSuppressUntil)
            _heldCache = null;
        else
        {
            // The frame the game leaves behind after a put-down is the squad we just returned:
            // ignore it until the game reports a different squad, or nothing at all.
            var read = _reader.ReadHeld();
            if (read is { } r && _heldIgnored is { } ig && ig.TroopKey == r.TroopKey && ig.Count == r.Count)
            {
                _heldCache = null;
            }
            else
            {
                _heldCache = read;
                if (read != null)
                    _heldIgnored = null;
            }
        }
    }

    // Prediction audit: snapshot army + predicted losses at solve time; when the battle
    // object clears, compare actual army counts and log predicted vs actual. This is the
    // calibration data for tuning CombatConstants from real outcomes.
    // Unknown property ids are logged once each (deduped) instead of silently scored as zero.
    // This also explicitly covers legacy ids we chose not to model (e.g. flat Motivating,
    // which occurs on no shipped troop type): if one ever appears, it shows up here.
    private void LogUnknownProps(IEnumerable<SquadState> squads)
    {
        foreach (var prop in squads.SelectMany(s => s.Troop.UnknownProps).Distinct())
            if (_logged.Add($"unknown:{prop}"))
                LogMessage($"{Name}: unscored property '{prop}' (present in data, not modelled)", 10);
    }

    private static float PredictedLost(PlanCandidate plan) => plan.Rows.Sum(r => r.Squad.Troop.Has(Trait.NeverRemoved) ? 0
        : r.Squad.Troop.Has(Trait.AlwaysRemoved) ? r.Squad.Count : r.LostTroops);

    private void CaptureAudit()
    {
        // Recaptured on every completed solve before the battle starts, so the prediction
        // always matches the latest plan. Stock totals (army+reserves) are transfer-invariant.
        if (_battle == null || _plans == null || !_plans.TryGetValue(ActiveObjective(), out var plan))
            return;
        _auditBefore = new Dictionary<int, int>();
        foreach (var s in _battle.Management.Stock)
            _auditBefore[s.Troop.Key] = _auditBefore.GetValueOrDefault(s.Troop.Key) + s.Count;
        _auditPredictedLost = PredictedLost(plan);
        _auditPredictedDealt = plan.Metrics.CappedDealt;
        _auditKey = string.Join(",", _battle.Enemy.Select(e => $"{e.Troop.Key}x{e.Count}"));
        _auditPending = true;
        _auditStarted = false;
    }

    private void UpdateAudit()
    {
        // Started = battle object present but placement button gone. Checked independently of
        // _battle (which is null exactly when the battle starts, since TryReadBattle gates on it).
        if (_auditPending && !_auditStarted
            && GameController.IngameState.ServerData.ConquerorsBattle != null
            && GameController.IngameState.IngameUi.ConquerorsBattleWindow?.StartBattleButton is not { IsVisible: true })
        {
            _auditStarted = true;
            // Recapture for the objective actually in use when the battle starts:
            // switching strategy is a dictionary lookup, so no solve completion fires.
            if (_plans != null && _plans.TryGetValue(ActiveObjective(), out var plan))
            {
                _auditPredictedLost = PredictedLost(plan);
                _auditPredictedDealt = plan.Metrics.CappedDealt;
            }
        }

        if (_battle != null)
        {
            _battleNullSince = 0;
            return;
        }

        if (!_auditPending || !_auditStarted || GameController.IngameState.ServerData.ConquerorsBattle != null)
        {
            _battleNullSince = 0;
            return;
        }

        var now = Environment.TickCount64;
        if (_battleNullSince == 0)
            _battleNullSince = now;
        if (now - _battleNullSince < 2000)
            return;
        if (_reader.ReadManagement() is not { } mgmt)
            return;
        var after = new Dictionary<int, int>();
        foreach (var s in mgmt.Stock)
            after[s.Troop.Key] = after.GetValueOrDefault(s.Troop.Key) + s.Count;
        var actual = 0;
        foreach (var (key, before) in _auditBefore)
            actual += Math.Max(0, before - after.GetValueOrDefault(key));
        LogMessage($"{Name}: audit [{_auditKey}] predicted lost {_auditPredictedLost:0.0} troops (dealt {_auditPredictedDealt:0}), actual lost {actual} troops", 10);
        _auditPending = false;
        _auditStarted = false;
        _battleNullSince = 0;
    }

    private static string BattleKey(BattleInfo info) =>
        string.Join(";", info.Management.Army.Select(s => $"{s.Troop.Key},{s.Count},{s.Slot}"))
        + "|" + string.Join(";", info.Management.Stock.Select(s => $"{s.Troop.Key},{s.Count}"))
        + "|" + string.Join(";", info.Enemy.Select(s => $"{s.Row},{s.Col},{s.Troop.Key},{s.Count}"))
        + "|" + string.Join(";", info.Placed.Select(s => $"{s.Slot},{s.Troop.Key},{s.Count},{s.Row},{s.Col}"));

    private void UpdateBattle()
    {
        var readBattle = _reader.TryReadBattle(out var info) ? info : null;
        if (readBattle == null)
        {
            // The read is deliberately strict, so a single bad frame happens. Hold the last good
            // battle briefly instead of dropping the plans and restarting a multi-second solve.
            var miss = Environment.TickCount64;
            if (_battleLostAt == 0)
                _battleLostAt = miss;
            if (_battle != null && miss - _battleLostAt < 400)
                return;
            _battle = null;
            if (_solving != null)
            {
                _cancelSolving?.Cancel();
                _solving = null;
                _solvingKey = null;
            }

            _plans = null;
            _plansKey = null;
            _planObjective = null;
            _battleKey = null;
            return;
        }

        _battleLostAt = 0;
        _battle = readBattle;

        var key = BattleKey(_battle)
            + $"|{Settings.SoftLinePenalty.Value}|{Settings.LossWeight.Value}|{Settings.CapDealt.Value}|{Settings.CombatRounds.Value}";
        if (key != _battleKey)
        {
            _battleKey = key;
            // Keep the previous plan on screen while the new one solves (no empty flash).
            _planObjective = null;
            _solveFaultKey = null;
            if (_solving != null)
            {
                _cancelSolving?.Cancel();
                _cancelSolving = null;
                _solving = null;
                _solvingKey = null;
            }
        }

        if (_solving is { IsCompleted: true } solved)
        {
            _solving = null;
            if (_solvingKey == _battleKey && solved.IsCompletedSuccessfully)
            {
                _plans = solved.Result;
                _plansKey = _battleKey;
                _plansArmy = _solveArmy;
                _plansStock = _solveStock;
                _solvedAtTick = Environment.TickCount64;
                LogMessage($"{Name}: placement solve {Environment.TickCount64 - _solvingStartedTick}ms ({ActiveObjective()})", 10);
                CaptureAudit();
                if (_battle != null)
                    LogUnknownProps(_battle.Management.Army.Concat(_battle.Enemy));
            }
            else if (_solvingKey == _battleKey && solved.IsCanceled)
            {
                // superseded by a newer key: silent
            }
            else if (_solvingKey == _battleKey)
            {
                Fail($"placement solve failed: {solved.Exception?.GetBaseException().Message}");
                _solveFaultKey = _battleKey;
                _solveFaultTick = Environment.TickCount64;
                _plans = null;
                _plansKey = null;
            }

            if (_solvingKey != _battleKey)
                _solvingKey = null;
        }

        // Fault latch with 10s backoff: retry periodically instead of locking forever.
        var faultBackoff = _solveFaultKey == _battleKey && Environment.TickCount64 - _solveFaultTick < 10000;
        if (_solving != null || _battleKey == null || faultBackoff || _plansKey == _battleKey)
            return;
        _solvingKey = _battleKey;
        _cancelSolving?.Dispose();
        _cancelSolving = new CancellationTokenSource();
        var snapshot = _battle;
        _solveArmy = snapshot.Management.Army;
        _solveStock = snapshot.Management.Stock;
        var stockTotals = snapshot.Management.Stock.ToDictionary(s => s.Troop.Key, s => s.Count);
        var request = new PlacementRequest(
            snapshot.Management.Army,
            snapshot.Enemy,
            snapshot.BlockedZone,
            snapshot.Rows,
            snapshot.Cols,
            CombatConstants.Default,
            Rounds: Math.Clamp(Settings.CombatRounds.Value, 1, 20),
            snapshotCapDealt(),
            Settings.SoftLinePenalty.Value,
            Settings.LossWeight.Value,
            PlacedZones(snapshot),
            LossWeights: Solver.ComputeLossWeights(snapshot.Management.Army, stockTotals),
            Token: _cancelSolving.Token);
        _solvingStartedTick = Environment.TickCount64;
        _solving = Task.Run(() => Solver.SolvePlacement(request));

        bool snapshotCapDealt() => Settings.CapDealt.Value;
    }

    private static int[]? PlacedZones(BattleInfo info)
    {
        var zones = new int[info.Management.Army.Length];
        Array.Fill(zones, -1);
        var indexBySlot = new Dictionary<int, int>();
        for (var i = 0; i < info.Management.Army.Length; i++)
            indexBySlot[info.Management.Army[i].Slot] = i;
        foreach (var placed in info.Placed)
        {
            if (placed.Slot < 0 || !indexBySlot.TryGetValue(placed.Slot, out var idx))
                continue;
            var squad = info.Management.Army[idx];
            if (squad.Troop.Key == placed.Troop.Key && squad.Count == placed.Count)
                zones[idx] = placed.Row * info.Cols + placed.Col;
        }

        return zones;
    }

    private void UpdatePreplan()
    {
        _preplan = _reader.TryReadPreplan(out var info) ? info : null;
        if (_preplan == null)
        {
            CancelChoosing();
            _chosen = null;
            _chosenKey = null;
            _chosenSlots = null;
            _preplanKey = null;
            return;
        }

        var key = string.Join(";", _preplan.Management.Stock.Select(s => $"{s.Troop.Key},{s.Count}"))
            + "|" + string.Join(";", _preplan.Enemy.Select(s => $"{s.Row},{s.Col},{s.Troop.Key},{s.Count}"))
            + $"|{_preplan.Siege}|req{_preplan.RequiredPower}|{Settings.LossWeight.Value}|{Settings.CapDealt.Value}|{Settings.CombatRounds.Value}|{ActiveObjective()}|soft{Settings.SoftLinePenalty.Value}";
        if (key != _preplanKey)
        {
            _preplanKey = key;
            // Keep the previous chosen squads on screen while the new solve runs.
            _chooseFaultKey = null;
            CancelChoosing();
        }

        if (_choosing is { IsCompleted: true } chosenTask)
        {
            _choosing = null;
            _cancelChoosing = null;
            if (_choosingKey == _preplanKey && chosenTask.IsCompletedSuccessfully)
            {
                _prevChosen = _chosen;
                _prevChosenSlots = _chosenSlots;
                // Null the slot array before publishing the new squad array: Render pairs the two,
                // and a longer new array with the old (shorter) slots would index out of range.
                _chosenSlots = null;
                _chosen = chosenTask.Result;
                _chosenKey = _preplanKey;
                LogMessage($"{Name}: planner solve {Environment.TickCount64 - _choosingStartedTick}ms ({ActiveObjective()})", 10);
                LogUnknownProps(_chosen.Concat(_preplan.Enemy));
            }
            else if (_choosingKey == _preplanKey && chosenTask.IsCanceled)
            {
                // superseded by a newer key: silent
            }
            else if (_choosingKey == _preplanKey)
            {
                Fail($"planner solve failed: {chosenTask.Exception?.GetBaseException().Message}");
                _chooseFaultKey = _preplanKey;
                _chooseFaultTick = Environment.TickCount64;
                _chosen = null;
                _chosenKey = null;
                _chosenSlots = null;
            }

            _choosingKey = null;
        }

        var chooseFaultBackoff = _chooseFaultKey == _preplanKey && Environment.TickCount64 - _chooseFaultTick < 10000;
        if (_chosenKey != _preplanKey && _choosing == null && _choosingKey == null && !chooseFaultBackoff)
        {
            _choosingKey = _preplanKey;
            _cancelChoosing = new CancellationTokenSource();
            var token = _cancelChoosing.Token;
            var snapshot = _preplan;
            var cols = 4;
            var rows = 2;
            var blocked = snapshot.Siege ? Combat.BackRow * cols + 1 : -1;
            // Snapshot settings on the main thread: the worker must not read Settings live,
            // or it can solve with parameters its key doesn't describe.
            var searchRounds = Math.Min(2, Math.Clamp(Settings.CombatRounds.Value, 1, 20));
            var capDealt = Settings.CapDealt.Value;
            var lossWeight = Settings.LossWeight.Value;
            var softPenalty = Settings.SoftLinePenalty.Value;
            var requiredPower = snapshot.RequiredPower;
            var objective = ActiveObjective();
            _choosingStartedTick = Environment.TickCount64;
            _choosing = Task.Run(() => Solver.ChooseStock(
                snapshot.Management.Stock, snapshot.Enemy, snapshot.Siege, rows, cols, blocked,
                CombatConstants.Default, searchRounds, capDealt, lossWeight, token, objective, softPenalty, requiredPower), token);
        }

        // Manual army<->reserve transfers don't change stock totals (or the key), but they do
        // change where chosen squads already sit: recompute slot assignments on layout change.
        var layoutSig = string.Join(";", _preplan.Management.Army.Select(a => $"{a.Slot}:{a.Troop.Key}x{a.Count}"));
        if (layoutSig != _armyLayoutSig)
        {
            _armyLayoutSig = layoutSig;
            if (_chosen != null)
                _chosenSlots = null;
        }

        if (_chosen != null && _chosenSlots == null)
        {
            _reader.ArmySlots(out var slots);
            _chosenSlots = Solver.AssignSlots(_chosen, _preplan.Management.Army, slots, 4, _lastSlots);
            _lastSlots = _chosenSlots;
            // Flash slots whose assignment changed vs the previous plan, so an update is visible.
            var oldBySlot = new Dictionary<int, (int, int)>();
            if (_prevChosen != null && _prevChosenSlots != null)
                for (var j = 0; j < _prevChosen.Length && j < _prevChosenSlots.Length; j++)
                    if (_prevChosenSlots[j] >= 0)
                        oldBySlot[_prevChosenSlots[j]] = (_prevChosen[j].Troop.Key, _prevChosen[j].Count);
            var newBySlot = new Dictionary<int, (int, int)>();
            for (var j = 0; j < _chosen.Length && j < _chosenSlots.Length; j++)
                if (_chosenSlots[j] >= 0)
                    newBySlot[_chosenSlots[j]] = (_chosen[j].Troop.Key, _chosen[j].Count);
            _changedSlots = new HashSet<int>();
            foreach (var slot in oldBySlot.Keys.Union(newBySlot.Keys))
            {
                var had = oldBySlot.TryGetValue(slot, out var o);
                var has = newBySlot.TryGetValue(slot, out var n);
                if (had != has || (had && o != n))
                    _changedSlots.Add(slot);
            }

            _changedAtTick = Environment.TickCount64;
            _prevChosen = null;
            _prevChosenSlots = null;
        }
    }

    private void CancelChoosing()
    {
        try
        {
            _cancelChoosing?.Cancel();
            _cancelChoosing?.Dispose();
        }
        catch
        {
            // disposal race with a worker that already finished: nothing to do
        }

        _cancelChoosing = null;
        _choosing = null;
        _choosingKey = null;
    }

    public override void OnUnload()
    {
        try
        {
            _altheaWriteChain.Wait(1000);
        }
        catch
        {
            // best effort only
        }

        // Do not leave a worker solving for several seconds into a cache nobody will read. Every
        // call is guarded: a throw here would abort the HUD's reload.
        try
        {
            _cancelSolving?.Cancel();
            _cancelSolving?.Dispose();
        }
        catch
        {
            // best effort only
        }

        try
        {
            _cancelChoosing?.Cancel();
            _cancelChoosing?.Dispose();
        }
        catch
        {
            // best effort only
        }

        _cancelSolving = null;
        _solving = null;
        _cancelChoosing = null;
        _choosing = null;
    }

    // The plans' dense indices refer to the army they were solved for. While a previous plan is
    // kept on screen through a re-solve, only draw it when the live army and stock still match,
    // otherwise every badge would point at the wrong squad.
    private bool PlansMatchArmy(BattleInfo live)
    {
        if (_plansArmy == null || _plansStock == null)
            return false;
        if (live.Management.Army.Length != _plansArmy.Length || live.Management.Stock.Length != _plansStock.Length)
            return false;
        for (var i = 0; i < _plansArmy.Length; i++)
            if (live.Management.Army[i].Troop.Key != _plansArmy[i].Troop.Key || live.Management.Army[i].Count != _plansArmy[i].Count)
                return false;
        for (var i = 0; i < _plansStock.Length; i++)
            if (live.Management.Stock[i].Troop.Key != _plansStock[i].Troop.Key || live.Management.Stock[i].Count != _plansStock[i].Count)
                return false;
        return true;
    }

    public override void Render()
    {
        try
        {
            var chipsDrawn = false;
            if (_battle is { } battle && _battleKey is { } key)
            {
                var objective = ActiveObjective();
                if (_plans != null && _plans.TryGetValue(objective, out var plan)
                    && (_plansKey == key || PlansMatchArmy(battle)))
                {
                    _ui.DrawBattle(Graphics, Settings, battle, plan, objective, _solvedAtTick, battle.Placed, _heldCache,
                        _reader.ReadBattlePanelRects());
                    chipsDrawn = true;
                }
                else
                {
                    // Still solving (or the army changed underneath the old plan): keep the
                    // strategy selector available instead of going dark for the whole solve.
                    _ui.DrawBattleChips(Graphics, Settings, objective, _reader.ReadBattlePanelRects());
                    chipsDrawn = true;
                }
            }

            if (_preplan is { } preplan && _chosen is { } chosen && _chosenSlots is { } slots)
            {
                var slotRects = _reader.ReadArmySlotRects();
                var reserves = slotRects == null ? [] : _reader.ReadReservePortraits();
                var split = slotRects == null ? null : _reader.ReadSplit(reserves);
                var button = slotRects == null
                    ? GameController.IngameState.IngameUi.WorldMap?.Conquerors?.AttackMissionWindow?.AttackButton?.GetClientRectCache
                    : null;
                _ui.DrawPreplan(Graphics, Settings, preplan, chosen, slots, slotRects, reserves, button, split, _heldCache, ActiveObjective(), _choosing != null, _changedSlots, _changedAtTick, _reader.ReadSplitRect());
                chipsDrawn = true;
            }
            else if (_reader.ArmyWindowVisible)
            {
                _ui.DrawPlannerChips(Graphics, Settings, ActiveObjective(), _choosing != null, _heldCache != null,
                    _reader.ReadReservePortraits());
                chipsDrawn = true;
            }

            _ui.DrawBattlePowerLoss(Graphics, Settings, _bpPhase, _bpBasePlayer, _bpBaseEnemy,
                _bpCurPlayer, _bpCurEnemy, _bpRect, _bpRectKnown, _bpBaselineKnown);

            if (!chipsDrawn)
                _ui.ClearChips();
        }
        catch (Exception e)
        {
            Fail($"{e.GetType().Name}: {e.Message}");
        }
    }
}
