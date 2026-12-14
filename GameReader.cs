using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Windows.Forms;
using ExileCore2;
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
    bool AttackVisible,
    bool ArmyVisible,
    bool Siege);

public sealed record ReservePortrait(int TroopKey, int Count, RectangleF Rect, long FrameAddress);

public sealed record SplitInfo(int TroopKey, int Value, int Max, RectangleF Rect);

public sealed class GameReader(GameController game, Func<string, bool> fail)
{
    private const int MaxCount = 100000;

    private readonly Dictionary<int, TroopDef> _defs = new();
    private bool _defsBuilt;
    private List<ConquerorsMissionEnemyTroop>? _siegesFrom;
    private HashSet<string> _siegeArmies = new();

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
            return fail("battle camera not found");

        var rows = battle.Columns;
        var cols = battle.Lanes;
        if (rows != 2 || cols is < 1 or > 4)
            return fail($"battle grid is {rows}x{cols}, expected up to 2x4");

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
            if (p.Type == null || p.Count is < 0 or > MaxCount)
                return fail($"bad {(placed ? "player" : "enemy")} placement") ? null : null;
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
        if (attack == null || !(attack.IsVisible || armyVisible))
            return false;
        if (ReadManagement() is not { } mgmt)
            return false;

        if (attack.EnemyTroops is not { } enemyTroops)
            return false;
        var enemy = new List<SquadState>();
        for (var i = 0; i < Math.Min(enemyTroops.Count, 8); i++)
        {
            var frame = enemyTroops[i];
            if (frame is not { IsEmpty: false, IsVisibleLocal: true } || frame.TroopType is not { } type)
                continue;
            if (ToSquad(type, frame.Count, -1, i / 4, i % 4) is { } s)
                enemy.Add(s);
        }

        if (enemy.Count == 0)
            return false;
        info = new PreplanInfo(mgmt, enemy.ToArray(), attack.IsVisible, armyVisible, IsSiege(enemy));
        return true;
    }

    public bool IsSiege(List<SquadState> enemy)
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
        if (window is not { IsVisible: true } || window.ArmyTroops.Count < ArmySlotCount())
            return null;
        return window.ArmyTroops.Take(ArmySlotCount()).Select(x => x.GetClientRectCache).ToArray();
    }

    private int ArmySlotCount() => ConquerorsState.ArmySlotCount;

    // The overlay walks the reserve list every frame, and the click test walks it again. Rects
    // only change on scroll or transfer, so a ~30 Hz snapshot removes a full UI walk from most
    // frames. Nothing reads this off the main thread.
    private ReservePortrait[]? _reserveCache;
    private long _reserveCacheAt;

    public ReservePortrait[] ReadReservePortraits()
    {
        var now = Environment.TickCount64;
        if (_reserveCache is { } cached && now - _reserveCacheAt < 33)
            return cached;
        _reserveCache = ReadReservePortraitsUncached();
        _reserveCacheAt = now;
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
                if (troop is { IsEmpty: false } && troop.TroopType is { } type && Def(type.Key) != null)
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
            if (!window.IsVisible || window.ChildCount == 0)
                continue;
            var child = window.GetChildAtIndex(0);
            if (child is not { ChildCount: > 0, IsVisibleLocal: true })
                continue;
            var frame = child.AsObject<ConquerorsTroopFrame>();
            if (frame is { IsEmpty: false } && frame.TroopType is { } type && frame.Count is > 0 and <= MaxCount)
                return (type.Key, frame.Count);
        }

        return null;
    }
}
