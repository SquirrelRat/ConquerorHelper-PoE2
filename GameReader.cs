using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Windows.Forms;
using ExileCore2;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Elements.Conquerors;
using ExileCore2.PoEMemory.FilesInMemory.Conquerors;
using ExileCore2.PoEMemory.MemoryObjects.Conquerors;
using RectangleF = ExileCore2.Shared.RectangleF;

// Verified-live reads only (checked through the bridge against the running game):
//  ServerData.Conquerors / ConquerorsBattle, Camera.ConquerorsCamera,
//  IngameUi.ConquerorsArmyWindow (ArmyTroops; reserves via ReserveList sections —
//  the ReserveTroops getter returns a single empty frame, verified live),
//  IngameUi.WorldMap.Conquerors.AttackMissionWindow (frames stay populated when hidden),
//  IngameUi.ConquerorsBattleWindow (StartBattleButton gate, Army.Troops),
//  IngameUi.ConquerorsConfirmationWindow (slider fields; stale while hidden),
//  Files.ConquerorsTroopTypes / ConquerorsMissionEnemyTroops.

namespace ConquerorHelper;

public sealed record ManagementInfo(SquadState[] Army, SquadState[] Stock, int Supplies, int ArmyPower);

public sealed record BattleInfo(
    ManagementInfo Management,
    SquadState[] Enemy,
    SquadState[] Placed,
    int BlockedZone,
    int Rows,
    int Cols,
    ConquerorsBattle Battle);

public sealed record PreplanInfo(
    ManagementInfo Management,
    SquadState[] Enemy,
    int RequiredPower,
    bool Siege);

public sealed record ReservePortrait(int TroopKey, int Count, RectangleF Rect, long FrameAddress);

public sealed record AltheaSlot(TroopDef? Troop, int Count, RectangleF Rect);

public sealed record SplitInfo(int TroopKey, int Value, int Max, RectangleF Rect);

public sealed class GameReader(GameController game, Func<string, bool> fail)
{
    private const int MaxCount = 100000;

    private readonly Dictionary<int, TroopDef> _defs = new();
    private bool _defsBuilt;
    private List<ConquerorsMissionEnemyTroop>? _siegesFrom;
    private HashSet<string> _siegeArmies = new();

    // Atlas (maps) mission enemy source: the popup grid element and the last enemy read from
    // it, kept while the army window is open after the popup closes.
    private Element? _atlasPopup;
    private long _nextPopupSearch;
    private SquadState[]? _atlasEnemy;
    private int _atlasRequired;
    private string? _requiredSig;
    private int _requiredValue;

    public bool ArmySlots(out int slots)
    {
        slots = ConquerorsState.ArmySlotCount;
        return slots > 0;
    }

    public Vector2 MousePosition => Input.MousePosition;

    public bool LeftMouseDown => Input.IsKeyDown(Keys.LButton);

    public bool RightMouseDown => Input.IsKeyDown(Keys.RButton);

    public bool EscapeDown => Input.IsKeyDown(Keys.Escape);

    public TroopDef? Def(int key)
    {
        BuildDefs();
        return _defs.GetValueOrDefault(key);
    }

    private void BuildDefs()
    {
        if (_defsBuilt)
            return;
        var entries = game.Files.ConquerorsTroopTypes.EntriesList;
        if (entries == null || entries.Count == 0)
            return; // not loaded yet: retry next call instead of poisoning the cache
        foreach (var type in entries)
        {
            if (type == null)
                continue;
            var tags = type.Tags.Select(x => x?.Id).Where(x => x != null).Cast<string>().ToHashSet();
            var taken = new Dictionary<string, float>();
            foreach (var r in type.Resistances.Select(x => x?.Id).Where(x => x != null).Cast<string>())
                if (TraitParser.TryTakenMultiplier(r, out var kind, out var m))
                    taken[kind] = m;
            var (traits, elements, effective, unknown) = TraitParser.Parse(
                type.Properties.Select(x => x?.Id).Where(x => x != null).Cast<string>());
            _defs[type.Key] = new TroopDef(
                type.Key, type.Name ?? type.Id ?? "?", type.Description ?? "", type.Power,
                tags.Contains("Ranged"), type.SmallPortrait ?? "", tags, taken, effective, traits, elements, unknown,
                type.UnitType?.Life ?? 0, type.UnitType?.Damage ?? 0, type.UnitType?.Range ?? 0);
        }

        _defsBuilt = true;
    }

    private SquadState? ToSquad(ConquerorsTroopType? type, int count, int slot, int row, int col)
    {
        if (type == null || count <= 0 || count > MaxCount)
            return null;
        if (Def(type.Key) is not { } def)
        {
            fail($"unknown troop key {type.Key}");
            return null;
        }

        return new SquadState(def, count, slot, row, col);
    }

    public ManagementInfo? ReadManagement()
    {
        var mgmt = game.IngameState.ServerData.Conquerors;
        // Live collections: treat a missing list as a failed read, not a crash.
        if (mgmt?.Army is not { } armyRows || armyRows.Count != ArmySlotCount())
            return null;
        var army = new List<SquadState>();
        for (var slot = 0; slot < armyRows.Count; slot++)
        {
            var troops = armyRows[slot];
            if (troops == null)
                continue; // empty slot entry (observed live)
            if (troops.Count is < 0 or > MaxCount)
                return null;
            if (troops.Count == 0)
                continue;
            if (troops.Type == null || ToSquad(troops.Type, troops.Count, slot, -1, -1) is not { } s)
                return null; // fail closed: a partial army shifts every dense index
            army.Add(s);
        }

        var totals = new Dictionary<int, int>();
        if (mgmt.Reserves is not { } reserveRows)
            return null;
        foreach (var troops in reserveRows)
        {
            if (troops == null || troops.Count == 0)
                continue;
            if (troops.Count is < 0 or > MaxCount || troops.Type == null)
                return null;
            totals[troops.Type.Key] = totals.GetValueOrDefault(troops.Type.Key) + troops.Count;
        }

        foreach (var s in army)
            totals[s.Troop.Key] = totals.GetValueOrDefault(s.Troop.Key) + s.Count;
        var stock = new List<SquadState>();
        foreach (var (key, count) in totals.OrderBy(x => x.Key))
        {
            // Defs are built lazily and retry while the files load: fail closed here for the same
            // reason the army loop does, or the planner solves against a stock that is missing
            // troops and caches that answer under a key built from it.
            if (Def(key) is not { } def)
                return null;
            stock.Add(new SquadState(def, count, -1, -1, -1));
        }

        return new ManagementInfo(army.ToArray(), stock.ToArray(), mgmt.Supplies, mgmt.ArmyPower);
    }

    public bool TryReadBattle(out BattleInfo? info)
    {
        info = null;
        var battle = game.IngameState.ServerData.ConquerorsBattle;
        var ui = game.IngameState.IngameUi;
        if (battle == null || ui.ConquerorsBattleWindow?.StartBattleButton is not { IsVisible: true })
            return false;
        if (ReadManagement() is not { } mgmt)
            return false;
        if (game.IngameState.Camera.ConquerorsCamera == null)
        {
            fail("battle camera not found");
            return false;
        }

        var rows = battle.Columns;
        var cols = battle.Lanes;
        if (rows != 2 || cols is < 1 or > 4)
        {
            fail($"battle grid is {rows}x{cols}, expected up to 2x4");
            return false;
        }

        var enemy = ReadFormation(battle.EnemyPlacements, placed: false, cols);
        var placed = ReadFormation(battle.PlayerPlacements, placed: true, cols);
        if (enemy == null || placed == null || enemy.Length == 0)
            return false;

        var blocked = -1;
        if (battle.CatapultCell is { } cell)
        {
            if (cell.X < 0 || cell.X >= rows || cell.Y < 0 || cell.Y >= cols)
                return fail("bad catapult cell");
            blocked = cell.X * cols + cell.Y;
        }
        info = new BattleInfo(mgmt, enemy, placed, blocked, rows, cols, battle);
        return true;
    }

    private SquadState[]? ReadFormation(IReadOnlyList<ConquerorsPlacement>? placements, bool placed, int cols)
    {
        if (placements == null)
            return null;
        var list = new List<SquadState>();
        foreach (var p in placements)
        {
            if (p == null || p.Type == null || p.Count is < 0 or > MaxCount)
            {
                fail($"bad {(placed ? "player" : "enemy")} placement");
                return null;
            }
            if (p.Count == 0)
                continue;
            if (p.Column is < 0 or > 1 || p.Lane < 0 || p.Lane >= cols)
                return null;
            if (ToSquad(p.Type, p.Count, placed ? p.ArmySlot : -1, p.Column, p.Lane) is { } s)
                list.Add(s);
            else if (p.Count > 0)
                return null;
        }

        return list.ToArray();
    }

    public bool TryReadPreplan(out PreplanInfo? info)
    {
        info = null;
        if (game.IngameState.ServerData.ConquerorsBattle != null)
            return false;
        var ui = game.IngameState.IngameUi;
        var attack = ui.WorldMap?.Conquerors?.AttackMissionWindow;
        var armyVisible = ui.ConquerorsArmyWindow is { IsVisible: true };
        var worldMapVisible = ui.WorldMap is { IsVisible: true };
        // Cheap gate before the roster read: no Conquerors surface open, no per-tick management
        // allocation in ordinary gameplay.
        if (!(attack is { IsVisible: true }) && !armyVisible && !worldMapVisible)
            return false;
        if (ReadManagement() is not { } mgmt)
            return false;

        // Enemy sources by presence, not by read success: a visible source with empty frames
        // fails closed instead of silently substituting another mission's enemy. Priority:
        // attack window (campaign), atlas popup mission element (maps), then the last atlas
        // enemy while the army window is open (army-window-alone planning, as in campaign).
        SquadState[]? enemy = null;
        var requiredPower = 0;
        var haveSource = false;
        if (attack is { IsVisible: true })
        {
            enemy = ReadEnemyFrames(attack.EnemyTroops);
            haveSource = true;
            if (enemy != null)
                requiredPower = ResolveRequired(enemy, attack);
        }
        else
        {
            haveSource = ReadAtlasMissionEnemy(out enemy);
            if (enemy != null)
                requiredPower = _atlasRequired;
        }

        if (!haveSource && armyVisible)
        {
            enemy = _atlasEnemy;
            requiredPower = _atlasRequired;
        }

        if (enemy == null || enemy.Length == 0)
            return false;
        info = new PreplanInfo(mgmt, enemy, requiredPower, IsSiege(enemy));
        return true;
    }

    private SquadState[]? ReadEnemyFrames(IReadOnlyList<ConquerorsTroopFrame>? frames)
    {
        if (frames == null)
            return null;
        var enemy = new List<SquadState>();
        for (var i = 0; i < Math.Min(frames.Count, 8); i++)
        {
            var frame = frames[i];
            if (frame is not { IsEmpty: false, IsVisibleLocal: true } || frame.TroopType is not { } type)
                continue;
            if (ToSquad(type, frame.Count, -1, i / 4, i % 4) is { } s)
                enemy.Add(s);
            else
            {
                // Fail closed: a visible enemy squad we cannot read must not silently
                // shrink the enemy (ToSquad already logs unknown keys).
                fail("enemy frame unreadable");
                return null;
            }
        }

        return enemy.Count > 0 ? enemy.ToArray() : null;
    }

    // Maps flow: clicking a castle on the atlas opens the SELECTED popup (AtlasMapCoWPopupSelected
    // texture on a direct WorldMap child) whose mission element carries the enemy troops and the
    // Required power text. Hovering a node shows the sibling unselected popup instead — that
    // preview must not trigger solves, so only the selected texture counts as a source here.
    // The popup element is cached while it stays visible; every read of the cached wrapper is
    // guarded, and a wrapper that throws or goes stale is dropped and re-searched (throttled).
    // Returns true when a selected popup is present (enemy may still be null if its frames are
    // unreadable this tick).
    private bool ReadAtlasMissionEnemy(out SquadState[]? enemy)
    {
        enemy = null;
        var worldMap = game.IngameState.IngameUi.WorldMap;
        if (worldMap is not { IsVisible: true })
            return false;
        try
        {
            if (_atlasPopup == null || !_atlasPopup.IsVisible || !HasTexture(_atlasPopup, AtlasPopupSelectedTexture))
            {
                _atlasPopup = null;
                var now = Environment.TickCount64;
                if (now < _nextPopupSearch)
                    return false;
                _nextPopupSearch = now + 500;
                _atlasPopup = FindSelectedPopup(worldMap);
                if (_atlasPopup == null)
                    return false;
                // New popup identity: never serve the previous mission's cached enemy.
                _atlasEnemy = null;
                _atlasRequired = 0;
            }

            var section = FindMissionSection(_atlasPopup);
            if (section == null)
                return true;
            var mission = section.AsObject<ConquerorsMissionElement>();
            enemy = ReadEnemyFrames(mission?.EnemyTroops);
            if (enemy != null)
            {
                _atlasEnemy = enemy;
                _atlasRequired = ResolveRequired(enemy, section);
            }

            return true;
        }
        catch
        {
            // Fail closed: report the failure, drop the stale enemy, throttle the retry,
            // and claim a source exists so callers never fall back to the previous mission.
            fail("atlas enemy read failed");
            _atlasPopup = null;
            _atlasEnemy = null;
            _atlasRequired = 0;
            _nextPopupSearch = Environment.TickCount64 + 500;
            return true;
        }
    }

    // Clears the atlas popup/enemy cache. Called on area change so a previous area's enemy can
    // never be presented as the current mission.
    public void ResetAtlasCache()
    {
        _atlasPopup = null;
        _atlasEnemy = null;
        _atlasRequired = 0;
        _requiredSig = null;
        _requiredValue = 0;
        _nextPopupSearch = 0;
        _reserveCache = null;
        _reserveCacheAt = 0;
        _altheaCache = null;
        _altheaCacheAt = 0;
    }

    // The mission's minimum army power exists only as a text node ("Required:" label with the
    // number beside it — verified live in both popup flows; no typed property carries it).
    // Resolved once per distinct enemy composition and cached by that signature.
    private int ResolveRequired(SquadState[] enemy, Element root)
    {
        var sig = string.Join(";", enemy.Select(e => $"{e.Troop.Key}:{e.Count}@{e.Row},{e.Col}"));
        if (sig == _requiredSig)
            return _requiredValue;
        var value = FindRequiredPower(root);
        if (value > 0)
        {
            _requiredSig = sig;
            _requiredValue = value;
        }

        return value;
    }

    private static int FindRequiredPower(Element root)
    {
        Element? label = null;
        var visited = 0;
        void Walk(Element el, int depth)
        {
            if (label != null || el == null || depth > 6 || visited >= 2000)
                return;
            visited++;
            try
            {
                if ((el.TextNoTags ?? "").Trim() == "Required:")
                {
                    label = el;
                    return;
                }

                foreach (var c in el.Children)
                {
                    if (label != null || visited >= 2000)
                        break;
                    Walk(c, depth + 1);
                }
            }
            catch
            {
                // unreadable element: skip it
            }
        }

        Walk(root, 0);
        if (label?.Parent is not { } labelParent)
            return 0;
        var result = 0;
        var visited2 = 0;
        void WalkValue(Element el, int depth)
        {
            if (result > 0 || el == null || depth > 4 || visited2 >= 500)
                return;
            visited2++;
            try
            {
                var txt = (el.TextNoTags ?? "").Trim();
                if (txt.Length >= 2 && txt.All(ch => char.IsDigit(ch) || ch == ',')
                    && int.TryParse(txt.Replace(",", ""), out var n) && n > 0)
                {
                    result = n;
                    return;
                }

                foreach (var c in el.Children)
                {
                    if (result > 0 || visited2 >= 500)
                        break;
                    WalkValue(c, depth + 1);
                }
            }
            catch
            {
                // unreadable element: skip it
            }
        }

        WalkValue(labelParent, 0);
        return result;
    }

    private const string AtlasPopupSelectedTexture = "AtlasMapCoWPopupSelected.dds";

    private static bool HasTexture(Element element, string texture) =>
        element.TextureName?.EndsWith(texture, StringComparison.OrdinalIgnoreCase) == true;

    private static Element? FindSelectedPopup(Element worldMap)
    {
        foreach (var child in worldMap.Children)
        {
            try
            {
                if (child.IsVisible && HasTexture(child, AtlasPopupSelectedTexture))
                    return child;
            }
            catch
            {
                // unreadable child: keep scanning
            }
        }

        return null;
    }

    // The mission section inside the selected popup: verified live at popup child [1][25] in
    // both popup states. Validated by its mission element actually carrying enemy frames; if
    // the direct path ever moves, fall back to a bounded subtree search for it.
    private static Element? FindMissionSection(Element popup)
    {
        try
        {
            var direct = popup.GetChildAtIndex(1)?.GetChildAtIndex(25);
            if (direct != null && direct.AsObject<ConquerorsMissionElement>()?.EnemyTroops != null)
                return direct;
        }
        catch
        {
            // fall through to the search
        }

        Element? found = null;
        var visited = 0;
        void Walk(Element el, int depth)
        {
            if (found != null || el == null || depth > 6 || visited >= 2000)
                return;
            visited++;
            try
            {
                if (el.AsObject<ConquerorsMissionElement>()?.EnemyTroops != null)
                {
                    found = el;
                    return;
                }

                foreach (var c in el.Children)
                {
                    if (found != null || visited >= 2000)
                        break;
                    Walk(c, depth + 1);
                }
            }
            catch
            {
                // a single unreadable element must not abort the search
            }
        }

        Walk(popup, 0);
        return found;
    }

    public bool IsSiege(IReadOnlyList<SquadState> enemy)
    {
        var rows = game.Files.ConquerorsMissionEnemyTroops?.EntriesList;
        if (rows == null)
            return false;
        if (!ReferenceEquals(rows, _siegesFrom))
        {
            if (rows.Count == 0)
                return false;
            var armies = new HashSet<string>();
            foreach (var mission in rows.GroupBy(x => x.Mission))
            {
                if (mission.Key is not { Fortified: true })
                    continue;
                var parts = new List<(int, int)>();
                var bad = false;
                foreach (var row in mission)
                {
                    if (row.TroopType is not { } type) { bad = true; break; }
                    parts.Add((type.Key, row.Count));
                }

                if (!bad)
                    armies.Add(ArmyKey(parts));
            }

            _siegeArmies = armies;
            _siegesFrom = rows;
        }

        return _siegeArmies.Contains(ArmyKey(enemy.Select(x => (x.Troop.Key, x.Count))));
    }

    private static string ArmyKey(IEnumerable<(int Troop, int Count)> squads) =>
        string.Join(";", squads.OrderBy(x => x).Select(x => $"{x.Item1},{x.Item2}"));

    public bool ArmyWindowVisible => game.IngameState.IngameUi.ConquerorsArmyWindow is { IsVisible: true };

    public bool BattleWindowVisible => game.IngameState.IngameUi.ConquerorsBattleWindow is { IsVisible: true };

    public bool BattleStartVisible => game.IngameState.IngameUi.ConquerorsBattleWindow?.StartBattleButton is { IsVisible: true };

    public bool BattleObjectPresent => game.IngameState.ServerData.ConquerorsBattle != null;

    // The game's own battle-power bar (You vs Enemy) at the bottom of the screen. Its numbers
    // move live as squads take damage, and the last values stay readable after the panel hides
    // at battle end (verified live: IsValid stays true with the final numbers).
    public (bool Valid, bool Visible, int Player, int Enemy, RectangleF Rect)? ReadBattlePower()
    {
        var el = game.IngameState.IngameUi.ConquerorsBattlePower;
        if (el == null)
            return null;
        return (el.IsValid, el.IsVisible, el.PlayerPower, el.EnemyPower, el.GetClientRectCache);
    }

    // Confirmation-window slider panel rect (reserve splits). Expanded a little to cover the
    // dialog chrome. Shared by the planner draw and the Tick click guard.
    public RectangleF? ReadSplitRect()
    {
        var window = game.IngameState.IngameUi.ConquerorsConfirmationWindow;
        if (window is not { IsVisible: true, SliderPanel: { } panel })
            return null;
        var r = panel.GetClientRectCache;
        return r.Width > 0 && r.Height > 0 ? Expand(r, 14f) : null;
    }

    // The currency shift-click menu is the split popup for army stacks (verified live in the
    // dev tree: (CurrencyShiftClickMenu)134->0, panel 242x119 at the cursor). Rect expanded 10px.
    public RectangleF? CurrencySplitRect()
    {
        var menu = game.IngameState.IngameUi.CurrencyShiftClickMenu;
        if (menu is not { IsVisible: true } || menu.ChildCount == 0)
            return null;
        var panel = menu.GetChildAtIndex(0);
        if (panel is not { IsVisibleLocal: true })
            return null;
        var r = panel.GetClientRectCache;
        return r.Width > 0 && r.Height > 0 ? Expand(r, 10f) : null;
    }

    public bool CurrencySplitVisible() => CurrencySplitRect() != null;

    // Althea's Army strength: the Commander section of the army window (ArmySection child 1,
    // eight troop slots under her portrait, present only after her quest unlocks). Her troops
    // are moved out of ServerData Reserves into her slots, so the planner stock (Army +
    // Reserves) already excludes them; this reads her assigned strength (sum Power*Count,
    // matching the number the game shows) back from the slot frames for display. Path
    // verified live: section[1][0][1][1][0..7] are ConquerorsTroopFrames.
    private AltheaSlot[]? _altheaCache;
    private long _altheaCacheAt;

    public AltheaSlot[] ReadAltheaSlots()
    {
        var now = Environment.TickCount64;
        if (_altheaCache is { } cached && now - _altheaCacheAt < 100)
            return cached;
        try
        {
            var section = game.IngameState.IngameUi.ConquerorsArmyWindow?.ArmySection;
            if (section is not { IsVisibleLocal: true } || section.ChildCount <= 1)
                return [];
            var branch = section.GetChildAtIndex(1);
            if (branch is not { IsVisibleLocal: true } || branch.ChildCount <= 0)
                return [];
            var mid = branch.GetChildAtIndex(0);
            if (mid is not { IsVisibleLocal: true } || mid.ChildCount <= 1)
                return [];
            var inner = mid.GetChildAtIndex(1);
            if (inner is not { IsVisibleLocal: true } || inner.ChildCount <= 1)
                return [];
            var slots = inner.GetChildAtIndex(1);
            if (slots is not { IsVisibleLocal: true })
                return [];
            var result = new List<AltheaSlot>();
            for (var i = 0; i < slots.ChildCount && i < 16; i++)
            {
                var el = slots.GetChildAtIndex(i);
                if (el == null)
                {
                    result.Add(new AltheaSlot(null, 0, default));
                    continue;
                }

                var rect = el.GetClientRectCache;
                var frame = el.AsObject<ExileCore2.PoEMemory.Elements.Conquerors.ConquerorsTroopFrame>();
                if (frame is { IsEmpty: false } && frame.TroopType is { } type && Def(type.Key) is { } def
                    && frame.Count is > 0 and <= MaxCount)
                    result.Add(new AltheaSlot(def, frame.Count, rect));
                else
                    result.Add(new AltheaSlot(null, 0, rect));
            }

            _altheaCache = result.ToArray();
            _altheaCacheAt = now;
            return _altheaCache;
        }
        catch
        {
            fail("Althea slots unreadable");
            _altheaCache = [];
            _altheaCacheAt = now;
            return [];
        }
    }

    public long ReadAltheaPower()
    {
        long power = 0;
        foreach (var slot in ReadAltheaSlots())
            if (slot.Troop is { } troop)
                power += (long)troop.Power * slot.Count;
        return power;
    }

    // The atlas army-summary panel at the bottom-centre of the world map (your fielded
    // army under its commander's portrait): WorldMap child 16, child 3, verified live
    // (rect 775,930 370x132 at 1728x1080, troop-count texts inside). Overlay chip stacks
    // must not draw over it when it is open.
    public RectangleF? AtlasArmyPanelRect()
    {
        var worldMap = game.IngameState.IngameUi.WorldMap;
        if (worldMap is not { IsVisible: true } || worldMap.ChildCount <= 16)
            return null;
        var branch = worldMap.GetChildAtIndex(16);
        if (branch is not { IsVisibleLocal: true } || branch.ChildCount <= 3)
            return null;
        var panel = branch.GetChildAtIndex(3);
        if (panel is not { IsVisibleLocal: true })
            return null;
        var r = panel.GetClientRectCache;
        return r.Width > 0 && r.Height > 0 ? r : null;
    }

    private static RectangleF Expand(RectangleF r, float by) =>
        new(r.Left - by, r.Top - by, r.Width + by * 2f, r.Height + by * 2f);

    // Panel rects are slot-indexed (one frame per army slot, including empties): require the
    // full slot count so callers can index by Squad.Slot safely.
    public RectangleF[]? ReadBattlePanelRects()
    {
        var window = game.IngameState.IngameUi.ConquerorsBattleWindow;
        if (window is not { IsVisible: true } || window.Army?.Troops == null
            || window.Army.Troops.Count < ArmySlotCount() || window.Army.Troops.Any(x => x == null))
            return null;
        return window.Army.Troops.Select(x => x.GetClientRectCache).ToArray();
    }

    public RectangleF[]? ReadArmySlotRects()
    {
        var window = game.IngameState.IngameUi.ConquerorsArmyWindow;
        var troops = window?.ArmyTroops;
        if (window is not { IsVisible: true } || troops == null
            || troops.Count < ArmySlotCount() || troops.Any(x => x == null))
            return null;
        return troops.Take(ArmySlotCount()).Select(x => x.GetClientRectCache).ToArray();
    }

    private int ArmySlotCount() => ConquerorsState.ArmySlotCount;

    // The overlay walks the reserve list every frame, and the click test walks it again. Rects
    // only change on scroll or transfer, so a ~30 Hz snapshot removes a full UI walk from most
    // frames. Nothing reads this off the main thread.
    private ReservePortrait[]? _reserveCache;
    private long _reserveCacheAt;
    private long _reserveRetryAt;

    public ReservePortrait[] ReadReservePortraits()
    {
        var now = Environment.TickCount64;
        if (now < _reserveRetryAt)
            return _reserveCache ?? [];
        if (_reserveCache is { } cached && now - _reserveCacheAt < 33)
            return cached;
        try
        {
            _reserveCache = ReadReservePortraitsUncached();
            _reserveCacheAt = now;
        }
        catch
        {
            // A throwing walk must not retry every frame: serve last-good and back off.
            fail("reserve portraits unreadable");
            _reserveRetryAt = now + 1000;
            return _reserveCache ?? [];
        }

        return _reserveCache;
    }

    private ReservePortrait[] ReadReservePortraitsUncached()
    {
        var window = game.IngameState.IngameUi.ConquerorsArmyWindow;
        if (window is not { IsVisible: true, ReserveList: { } list })
            return [];
        // Below-the-fold frames report rects under the window. Skip them before the AsObject
        // conversion: they were always discarded by the drawing and click paths anyway.
        var clip = list.GetClientRectCache;
        var result = new List<ReservePortrait>();
        foreach (var section in list.Children)
            foreach (var frame in section.Children)
            {
                if (!frame.IsVisibleLocal)
                    continue;
                var rect = frame.GetClientRectCache;
                if (clip.Width > 0 && clip.Height > 0
                    && (rect.Center.X < clip.Left || rect.Center.X > clip.Right || rect.Center.Y < clip.Top || rect.Center.Y > clip.Bottom))
                    continue;
                var troop = frame.AsObject<ConquerorsTroopFrame>();
                if (troop is { IsEmpty: false } && troop.TroopType is { } type && Def(type.Key) != null
                    && troop.Count is > 0 and <= MaxCount)
                    result.Add(new ReservePortrait(type.Key, troop.Count, rect, frame.Address));
            }

        return result.ToArray();
    }

    public SplitInfo? ReadSplit(ReservePortrait[] reserve)
    {
        var window = game.IngameState.IngameUi.ConquerorsConfirmationWindow;
        if (window is not { IsVisible: true, SliderPanel: { } panel } || window.Slider == null || window.SourceFrame is not { } source)
            return null;
        int troopKey;
        var byFrame = reserve.FirstOrDefault(x => x.FrameAddress == source.Address || x.FrameAddress == source.Parent?.Address);
        if (byFrame != null)
            troopKey = byFrame.TroopKey;
        else if (TryFrameTroop(source, out troopKey) || source.Parent is { } parent && TryFrameTroop(parent, out troopKey))
        {
            // resolved directly from the source element
        }
        else
            return null;
        if (window.SliderMax <= 0 || window.SliderMax > MaxCount || window.SliderValue < 0 || window.SliderValue > window.SliderMax)
            return null;
        return new SplitInfo(troopKey, window.SliderValue, window.SliderMax, panel.GetClientRectCache);
    }

    private bool TryFrameTroop(ExileCore2.PoEMemory.Element element, out int troopKey)
    {
        var frame = element.AsObject<ConquerorsTroopFrame>();
        if (frame is { IsEmpty: false } && frame.TroopType is { } type)
        {
            troopKey = type.Key;
            return true;
        }

        troopKey = -1;
        return false;
    }

    public (int TroopKey, int Count)? ReadHeld()
    {
        foreach (var window in game.IngameState.IngameUi.Children)
        {
            try
            {
                if (window is not { IsVisible: true } || window.ChildCount <= 0)
                    continue;
                var child = window.GetChildAtIndex(0);
                if (child is not { ChildCount: > 0, IsVisibleLocal: true })
                    continue;
                var frame = child.AsObject<ConquerorsTroopFrame>();
                if (frame is { IsEmpty: false } && frame.TroopType is { } type && frame.Count is > 0 and <= MaxCount)
                    return (type.Key, frame.Count);
            }
            catch
            {
                // One stale top-level window must not kill the whole scan.
                continue;
            }
        }

        return null;
    }
}
