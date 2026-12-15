using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Numerics;
using ExileCore2;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Helpers;
using Graphics = ExileCore2.Graphics;
using RectangleF = ExileCore2.Shared.RectangleF;

// All drawing. Battle badges carry portrait + slot + lane + troop name (not a bare number);
// animations are time-based (pulse / pop-in) so they cost nothing when idle and need no state
// beyond the solve timestamp. Hover preview hit-tests the mouse against projected cell polygons.

namespace ConquerorHelper;

public sealed class DrawUi(GameController game, GameReader? reader = null)
{
    private readonly GameReader? _reader = reader;

    private const float BadgePadding = 0.15f;

    // Game portrait paths are atlas textures, not files. Verified live: Graphics.DrawImage
    // throws FileNotFoundException for them and InitImage cannot register them, so portraits
    // are never attempted — badges use a coloured tile + initials instead (zero spam).
    private bool DrawPortrait(Graphics gfx, string path, RectangleF rect) => false;

    public static string LaneTag(int zone, int cols) => zone < 0 ? "BENCH" : $"{(zone / cols == Combat.FrontRow ? "F" : "B")}{zone % cols + 1}";

    public static string LaneWords(int zone, int cols) => zone < 0 ? "benched" : $"{(zone / cols == Combat.FrontRow ? "Front" : "Back")} lane {zone % cols + 1}";

    public static string LaneWordsShort(int zone, int cols) => zone < 0 ? "BENCHED" : $"to {(zone / cols == Combat.FrontRow ? "Front" : "Back")} {zone % cols + 1}";

    private sealed class CellGeom
    {
        public Vector2 Centre;
    }

    private CellGeom Geom(BattleInfo info, int zone)
    {
        var row = zone / info.Cols;
        var col = zone % info.Cols;
        var camera = game.IngameState.Camera.ConquerorsCamera!;
        var grid = info.Battle.CellCenter(false, row, col);
        var centre = grid.GridToWorld();
        var terrainZ = game.IngameState.Data.GetTerrainHeightAt(grid);
        return new CellGeom { Centre = camera.Project(new Vector3(centre, terrainZ)) };
    }

    private float PopScale(long solvedAtTick)
    {
        var age = Environment.TickCount64 - solvedAtTick;
        if (age < 0 || age > 350)
            return 1f;
        var t = age / 350f;
        return 0.7f + 0.3f * (1f - (1f - t) * (1f - t));
    }

    public (string Name, RectangleF Rect)[] LastChips { get; private set; } = [];

    // Troop filter chip in the army header: cycles All -> Melee -> Ranged -> Support -> Daze.
    // Matching portraits stay bright, everything else dims. Replaces the old R/M/S/D letter
    // boxes on every portrait, which were clutter at a glance.
    public RectangleF? LastFilterChip { get; private set; }

    private static readonly string[] TroopFilters = ["All", "Melee", "Ranged", "Support", "Daze"];
    private int _troopFilter;

    public void CycleTroopFilter() => _troopFilter = (_troopFilter + 1) % TroopFilters.Length;

    private bool MatchesFilter(TroopDef troop) => TroopFilters[_troopFilter] switch
    {
        "Melee" => !troop.Ranged,
        "Ranged" => troop.Ranged,
        "Support" => Solver.IsSupport(troop),
        "Daze" => troop.Has(Trait.DazesFrontline) || troop.Has(Trait.DazeRanged),
        _ => true,
    };

    // The game's popup/tooltip card (e.g. troop detail on hover). Anything of ours underneath
    // it must not draw, or it scribbles over the card's text.
    private RectangleF? TooltipRect()
    {
        var popup = game.IngameState.IngameUi.PopUpWindow;
        if (popup == null || !popup.IsVisible)
            return null;
        var rect = popup.GetClientRectCache;
        return rect.Width > 0 && rect.Height > 0 ? rect : null;
    }

    private static bool Intersects(RectangleF a, RectangleF b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    // The troop detail card is a hover-spawned element we couldn't locate reliably in the tree;
    // the game anchors it above the hovered portrait (~430x330). Estimate that rect so overlays
    // under the card (including neighbouring slots it covers) stay hidden while it is open.
    private RectangleF EstimatedTooltipRect(RectangleF hovered)
    {
        var screenW = game.IngameState.IngameUi.Root.GetClientRectCache.Width;
        if (screenW <= 0)
            screenW = 1728;
        const float w = 430f;
        const float h = 330f;
        var left = Math.Clamp(hovered.Left - 140f, 8f, Math.Max(8f, screenW - w - 8f));
        var top = hovered.Top - h - 6f;
        if (top < 8f)
            top = hovered.Bottom + 6f;
        return new RectangleF(left, top, w, h);
    }

    public void ClearChips()
    {
        LastChips = [];
        LastFilterChip = null;
    }

    public void DrawBattle(
        Graphics gfx,
        ConquerorHelperSettings settings,
        BattleInfo info,
        PlanCandidate plan,
        string objective,
        long solvedAtTick,
        IReadOnlyList<SquadState> placed,
        (int TroopKey, int Count)? held,
        RectangleF[]? panelRects = null)
    {
        // The planner's filter chip does not exist in this view; never leave its rect clickable.
        LastFilterChip = null;
        // The camera can vanish between the solve and this frame; every projection below needs it.
        if (game.IngameState.Camera.ConquerorsCamera == null)
            return;
        var cols = info.Cols;
        var pop = settings.Animations.Value ? PopScale(solvedAtTick) : 1f;
        var tooltip = TooltipRect();
        var geoms = new Dictionary<int, CellGeom>();
        CellGeom G(int zone) => geoms.TryGetValue(zone, out var g) ? g : geoms[zone] = Geom(info, zone);

        bool IsPlacedOk(UnitRow row) => placed.Any(p => p.Troop.Key == row.Squad.Troop.Key && p.Count == row.Squad.Count && p.Row * cols + p.Col == row.Zone);
        bool IsPlaced(UnitRow row) => placed.Any(p => p.Troop.Key == row.Squad.Troop.Key && p.Count == row.Squad.Count);

        UnitRow? next = null;
        foreach (var row in plan.Rows)
            if (!IsPlacedOk(row)) { next = row; break; }

        // Match on troop first, exact count second: a carried stack that no longer matches a row
        // still needs its pill and arrow, the same way the planner behaves.
        var heldRow = held is { } h
            ? plan.Rows.Where(r => r.Squad.Troop.Key == h.TroopKey)
                .OrderBy(r => r.Squad.Count == h.Count ? 0 : 1)
                .FirstOrDefault()
            : null;
        // No troop card while a squad is in hand, so nothing of ours has to step aside for one.
        if (tooltip == null && panelRects != null && held == null)
        {
            var mouse = Input.MousePosition;
            foreach (var r in panelRects)
                if (mouse.X >= r.Left && mouse.X <= r.Right && mouse.Y >= r.Top && mouse.Y <= r.Bottom)
                {
                    tooltip = EstimatedTooltipRect(r);
                    break;
                }
        }
        // One shared phase for every pulse this frame: badge and panel portrait flash in sync.
        var pulsePhase = (Environment.TickCount64 % 1400) / 1400f;

        foreach (var row in plan.Rows)
        {
            var geom = G(row.Zone);
            var badgeRect = BadgeRect(row, geom.Centre, settings, pop);
            if (tooltip is { } trBadge && Intersects(badgeRect, trBadge))
                continue;
            var highlighted = row == heldRow || (heldRow == null && row == next);
            // While a squad is in hand the carry arrow does the pointing; no pulse under it.
            if (settings.Animations.Value && highlighted && heldRow == null)
                PulseFrame(gfx, badgeRect, settings.NextColor.Value, settings.LineThickness.Value, pulsePhase);

            DrawBattleBadge(gfx, settings, row, geom.Centre, pop, cols, IsPlacedOk(row), highlighted, 200, row == heldRow,
                heldRow == null && row == next);
        }

        // Carrying (click-to-pick-up): curved arrow from the cursor tile edge into the destination badge.
        if (heldRow != null)
        {
            var mouse = Input.MousePosition;
            var destRect = BadgeRect(heldRow, G(heldRow.Zone).Centre, settings, pop);
            var carry = CarryRect(mouse);
            if (settings.MoveArrows.Value)
                DrawFlowArrow(gfx, EdgeToward(carry, new Vector2(destRect.Center.X, destRect.Center.Y)),
                    EdgeToward(destRect, new Vector2(carry.Center.X, carry.Center.Y)),
                    settings.NextColor.Value, settings.Animations.Value, 3f, tooltip);
            DrawCarryTile(gfx, settings, mouse, $"{heldRow.Squad.Slot + 1}", heldRow.Squad.Troop.Name);
        }

        DrawPanelTags(gfx, settings, info, plan, next?.Squad.Slot ?? -1, heldRow?.Squad.Slot ?? -1, panelRects, pulsePhase);
        DrawBattleChipsHere(gfx, settings, objective, panelRects);
        if (settings.ShowBreakdown.Value)
            DrawBreakdown(gfx, settings, info, plan, IsPlacedOk, IsPlaced);

        // No hover card: dense badges always carry target + expected outcome.

    }

    // Running battle-power losses, drawn just above the game's own bar. Phase 2 is mid-fight;
    // phase 3 is after the bar panel hid at battle end, when the summary stays on its last
    // known spot. Numbers are power lost from the frozen start-of-fight baseline: exact
    // per-troop losses are not readable mid-fight, power is the live indicator.
    private string? _bpLossText;
    private (int, int, int, int, bool, bool) _bpLossKey;
    private Vector2 _bpLossSize;

    public void DrawBattlePowerLoss(Graphics gfx, ConquerorHelperSettings settings, int phase,
        int basePlayer, int baseEnemy, int curPlayer, int curEnemy, RectangleF anchor, bool anchorKnown, bool baselineKnown)
    {
        // Without a placement-phase baseline (plugin enabled mid-fight) the numbers would only
        // count losses since that moment — fail closed and show nothing rather than mislead.
        if (!settings.ShowPowerLoss.Value || !anchorKnown || !baselineKnown || (phase != 2 && phase != 3))
            return;
        var lostP = Math.Max(0, basePlayer - curPlayer);
        var lostE = Math.Max(0, baseEnemy - curEnemy);
        var pctP = basePlayer > 0 ? (int)Math.Round(lostP * 100.0 / basePlayer) : 0;
        var pctE = baseEnemy > 0 ? (int)Math.Round(lostE * 100.0 / baseEnemy) : 0;
        var key = (lostP, lostE, pctP, pctE, phase == 3, baselineKnown);
        if (_bpLossText == null || _bpLossKey != key)
        {
            _bpLossKey = key;
            _bpLossText = phase == 3
                ? $"Battle over: You lost {lostP} ({pctP}%) | Enemy lost {lostE} ({pctE}%)"
                : $"You lost {lostP} ({pctP}%) | Enemy lost {lostE} ({pctE}%)";
            _bpLossSize = gfx.MeasureText(_bpLossText);
        }

        var text = _bpLossText;
        var size = _bpLossSize;
        var rect = new RectangleF(anchor.Center.X - size.X / 2f - 10f, anchor.Top - size.Y - 12f, size.X + 20f, size.Y + 8f);
        gfx.DrawBox(rect, Color.FromArgb(190, Color.Black), 6f);
        gfx.DrawFrame(rect, settings.NextColor.Value, 1);
        gfx.DrawText(text, new Vector2(rect.X + 10f, rect.Y + 4f), Color.White);
    }

    // Chip geometry depends only on the strategy names, so it is built once.
    private static readonly float[] ChipWidths = Solver.Objectives.Select(o => 34f + o.Length * 8.5f).ToArray();
    private static readonly float ChipTotal = ChipWidths.Sum() + 8f * (ChipWidths.Length - 1);

    // The strategy selector on its own, for the battle view while a plan is still solving.
    public void DrawBattleChips(Graphics gfx, ConquerorHelperSettings settings, string objective, RectangleF[]? panelRects = null)
    {
        LastFilterChip = null;
        DrawBattleChipsHere(gfx, settings, objective, panelRects);
    }

    // Battle chips stand vertically just right of the bottom-left unit panel, in the same stack
    // style as the planner selector. Anchoring to the panel's own rects keeps them clear of the
    // slots you click to place a squad (bottom-centre covered those) and of the Start Battle
    // button in the middle of the bottom edge.
    private void DrawBattleChipsHere(Graphics gfx, ConquerorHelperSettings settings, string objective, RectangleF[]? panelRects)
    {
        var screenWidth = game.Window.GetWindowRectangleTimeCache.Width;
        if (screenWidth <= 0)
            screenWidth = game.IngameState.IngameUi.Root.GetClientRectCache.Width;
        var screenHeight = game.Window.GetWindowRectangleTimeCache.Height;
        if (screenHeight <= 0)
            screenHeight = 1080;

        var stackHeight = Solver.Objectives.Length * 28f + (Solver.Objectives.Length - 1) * 6f;
        float left;
        float top;
        if (panelRects is { Length: > 0 })
        {
            left = panelRects.Max(r => r.Right) + 16f;
            var panelTop = panelRects.Min(r => r.Top);
            var panelBottom = panelRects.Max(r => r.Bottom);
            top = panelTop + Math.Max(0f, (panelBottom - panelTop - stackHeight) / 2f);
        }
        else
        {
            left = screenWidth * 0.28f;
            top = screenHeight * 0.79f;
        }

        left = Math.Clamp(left, 8f, Math.Max(8f, screenWidth - ChipWidths.Max() - 8f));
        top = Math.Clamp(top, 62f, Math.Max(62f, screenHeight - stackHeight - 8f));
        DrawObjectiveChipsVertical(gfx, settings, objective, left, top);
    }

    // Vertical stack of the strategy chips, left-aligned like the planner selector.
    private void DrawObjectiveChipsVertical(Graphics gfx, ConquerorHelperSettings settings, string activeObjective, float left, float top)
    {
        const float h = 28f;
        var chips = new List<(string, RectangleF)>(Solver.Objectives.Length);
        var y = top;
        for (var i = 0; i < Solver.Objectives.Length; i++)
        {
            var name = Solver.Objectives[i];
            var rect = new RectangleF(left, y, ChipWidths[i], h);
            chips.Add((name, rect));
            var active = name == activeObjective;
            gfx.DrawBox(rect, Color.FromArgb(210, Color.Black), 7f);
            gfx.DrawFrame(rect, active ? settings.NextColor.Value : Color.DimGray, active ? 2 : 1);
            gfx.DrawText(name, new Vector2(rect.Center.X, y + 5), active ? settings.NextColor.Value : Color.White, FontAlign.Center);
            y += h + 6f;
        }

        LastChips = chips.ToArray();
    }

    // Clickable objective selector (rects cached in LastChips for the Tick click test).
    private void DrawObjectiveChips(Graphics gfx, ConquerorHelperSettings settings, string activeObjective, float centreX, float y)
    {
        // Fixed equal widths: MeasureText overestimates, which skewed the row off-centre.
        var widths = ChipWidths;
        var x = centreX - ChipTotal / 2f;
        const float h = 28f;
        var chips = new List<(string, RectangleF)>(widths.Length);
        {
            for (var i = 0; i < Solver.Objectives.Length; i++)
            {
                var name = Solver.Objectives[i];
                var rect = new RectangleF(x, y, widths[i], h);
                chips.Add((name, rect));
                var active = name == activeObjective;
                gfx.DrawBox(rect, Color.FromArgb(210, Color.Black), 7f);
                gfx.DrawFrame(rect, active ? settings.NextColor.Value : Color.DimGray, active ? 2 : 1);
                gfx.DrawText(name, new Vector2(rect.Center.X, y + 5), active ? settings.NextColor.Value : Color.White, FontAlign.Center);
                x += widths[i] + 8f;
            }
        }

        LastChips = chips.ToArray();
    }

    // Strategy selector inside the planner (army) panel, in the empty area below the army
    // slots. Inside the panel matters: clicks below/outside the panel pass through to the
    // game map and dismiss the mission window underneath.
    public void DrawPlannerChips(Graphics gfx, ConquerorHelperSettings settings, string activeObjective, bool solving = false,
        bool carrying = false, ReservePortrait[]? reserves = null, RectangleF? avoid = null)
    {
        var window = game.IngameState.IngameUi.ConquerorsArmyWindow;
        if (window is not { IsVisible: true })
            return;
        // Tooltip card rect: actual popup if visible, else estimated from the hovered
        // slot/portrait. Only chips/descriptions actually under the card are hidden; hovering a
        // portrait elsewhere must not blank the selector. While carrying, the game shows no card,
        // so nothing is estimated and the selector stays put. The portraits are passed in: this
        // used to walk the reserve list a second time every frame.
        var mouse = Input.MousePosition;
        RectangleF? hovered = null;
        if (!carrying)
        {
            foreach (var t in window.ArmyTroops)
            {
                var r = t.GetClientRectCache;
                if (mouse.X >= r.Left && mouse.X <= r.Right && mouse.Y >= r.Top && mouse.Y <= r.Bottom)
                {
                    hovered = r;
                    break;
                }
            }

            if (hovered == null && reserves != null)
                foreach (var p in reserves)
                    if (mouse.X >= p.Rect.Left && mouse.X <= p.Rect.Right && mouse.Y >= p.Rect.Top && mouse.Y <= p.Rect.Bottom)
                    {
                        hovered = p.Rect;
                        break;
                    }
        }

        var tooltip = TooltipRect() ?? (carrying ? null : hovered is { } hr ? EstimatedTooltipRect(hr) : null);

        // Anything under the tooltip card, or under the split dialog when one is open, stays clean.
        bool Covered(RectangleF r) =>
            (tooltip is { } t && Intersects(r, t)) || (avoid is { } a && Intersects(r, a));

        float x;
        float y;
        float rightEdge;
        if (window.ArmyTroops.Count > 0)
        {
            var first = window.ArmyTroops[0].GetClientRectCache;
            var last = window.ArmyTroops[^1].GetClientRectCache;
            x = first.Left;
            y = last.Bottom + 12;
            rightEdge = last.Right;
        }
        else
        {
            var rect = window.GetClientRectCache;
            x = rect.Left + 16;
            y = rect.Bottom - 190;
            rightEdge = rect.Right - 16;
        }

        // One-line plain-English description per strategy, drawn right of its button.
        string[] descriptions = ["Wipe enemy, fair trade", "Cheapest wipe in troops", "Most damage dealt", "Fastest wipe", "No squad wiped out"];
        var chips = new List<(string, RectangleF)>();
        for (var i = 0; i < Solver.Objectives.Length; i++)
        {
            var name = Solver.Objectives[i];
            var rect = new RectangleF(x, y, 150, 28);
            if (Covered(rect))
            {
                y += 34;
                continue;
            }

            chips.Add((name, rect));
            var active = name == activeObjective;
            gfx.DrawBox(rect, Color.FromArgb(210, Color.Black), 7f);
            gfx.DrawFrame(rect, active ? settings.NextColor.Value : Color.DimGray, active ? 2 : 1);
            gfx.DrawText(name, new Vector2(rect.Center.X, y + 5), active ? settings.NextColor.Value : Color.White, FontAlign.Center);
            var desc = descriptions[Math.Min(i, descriptions.Length - 1)];
            var avail = rightEdge - (rect.Right + 10);
            while (desc.Length > 4 && gfx.MeasureText(desc).X > avail)
                desc = desc[..^1];
            var descRect = new RectangleF(rect.Right + 10, y, gfx.MeasureText(desc).X, 28);
            if (!Covered(descRect))
                gfx.DrawText(desc, new Vector2(rect.Right + 10, y + 5), active ? settings.NextColor.Value : Color.Silver);
            y += 34;
        }

        if (solving)
        {
            var updRect = new RectangleF(x, y + 2, gfx.MeasureText("Updating plan...").X, 20);
            if (!Covered(updRect))
                gfx.DrawText("Updating plan...", new Vector2(x, y + 2), settings.NextColor.Value);
        }
        LastChips = chips.ToArray();
    }

    private static RectangleF BadgeRect(UnitRow row, Vector2 centre, ConquerorHelperSettings settings, float pop) =>
        new(centre.X - 140f * pop, centre.Y - 39f * pop, 280f * pop, 78f * pop);

    private static void PulseFrame(Graphics gfx, RectangleF rect, Color color, int thickness, float phase)
    {
        var grow = phase * 14f;
        var alpha = (int)((1f - phase) * 220);
        gfx.DrawFrame(new RectangleF(rect.Left - grow, rect.Top - grow, rect.Width + grow * 2, rect.Height + grow * 2), Color.FromArgb(alpha, color), thickness);
    }

    // ---- Flow arrows (IncursionHelper look: faint S-bend, marching dashes, arrowhead) ----
    // "Pick this up here, put it down there": a cubic curve from the source portrait to the
    // destination slot with dashes travelling toward the destination, reusing two lists so a
    // frame with several pending moves allocates nothing.

    private readonly List<Vector2> _arcPoints = [];
    private readonly List<float> _arcCumLen = [];
    private readonly List<int> _matchScratch = [];

    private static readonly long DashEpoch = Stopwatch.GetTimestamp();

    // 0..30 px, one cycle every 600 ms. Stopwatch, not Environment.TickCount64: the latter only
    // advances in ~15.6 ms steps, which made the dashes jerk forward instead of gliding.
    private static float DashPhase()
    {
        var ms = (Stopwatch.GetTimestamp() - DashEpoch) * (1000.0 / Stopwatch.Frequency);
        return (float)(ms % 600.0 * 0.05);
    }

    private Vector2 PointAtArcDistance(float dist)
    {
        if (dist <= 0 || _arcCumLen.Count == 0)
            return _arcPoints[0];
        for (var i = 1; i < _arcCumLen.Count; i++)
        {
            if (dist > _arcCumLen[i])
                continue;
            var segLen = _arcCumLen[i] - _arcCumLen[i - 1];
            var f = segLen <= 0 ? 0f : (dist - _arcCumLen[i - 1]) / segLen;
            return _arcPoints[i - 1] + (_arcPoints[i] - _arcPoints[i - 1]) * f;
        }

        return _arcPoints[^1];
    }

    private static void DrawArrowHead(Graphics gfx, Vector2 tip, Vector2 dir, float radius, Color color)
    {
        var perp = new Vector2(-dir.Y, dir.X);
        var headLen = radius * 0.9f;
        var headHalf = radius * 0.55f;
        gfx.DrawTriangleFilledMultiColor(tip - dir * headLen + perp * headHalf,
            tip - dir * headLen - perp * headHalf, tip, color, color, color);
    }

    // Where a line to `toward` leaves this rect: on the edge, not the centre, so the curve
    // starts at the portrait's border and the arrowhead touches the slot it points at.
    private static Vector2 EdgeToward(RectangleF rect, Vector2 toward)
    {
        var c = new Vector2(rect.Center.X, rect.Center.Y);
        var dx = toward.X - c.X;
        var dy = toward.Y - c.Y;
        if (Math.Abs(dx) < 0.01f && Math.Abs(dy) < 0.01f)
            return c;
        var sx = Math.Abs(dx) < 0.01f ? float.MaxValue : rect.Width / 2f / Math.Abs(dx);
        var sy = Math.Abs(dy) < 0.01f ? float.MaxValue : rect.Height / 2f / Math.Abs(dy);
        return c + new Vector2(dx, dy) * Math.Min(sx, sy);
    }

    /// <summary>
    /// Curved connector from <paramref name="from"/> to <paramref name="to"/>: dim base line,
    /// bright dashes marching toward the destination, arrowhead at the tip. The whole arrow is
    /// dropped when its path runs under the game's troop card (<paramref name="avoid"/>).
    /// </summary>
    private void DrawFlowArrow(Graphics gfx, Vector2 from, Vector2 to, Color color, bool animate,
        float thickness = 2f, RectangleF? avoid = null)
    {
        var reachX = Math.Clamp((to.X - from.X) * 0.45f, -180f, 180f);
        if (Math.Abs(reachX) < 28f)
            reachX = reachX < 0 ? -28f : 28f;
        var c1 = new Vector2(from.X + reachX, from.Y);
        var c2 = new Vector2(to.X - reachX, to.Y);

        const int segments = 24;
        _arcPoints.Clear();
        _arcCumLen.Clear();
        var prev = from;
        var lastPrev = from;
        for (var i = 0; i <= segments; i++)
        {
            var t = (double)i / segments;
            var u = 1 - t;
            var pt = new Vector2(
                (float)(u * u * u * from.X + 3 * u * u * t * c1.X + 3 * u * t * t * c2.X + t * t * t * to.X),
                (float)(u * u * u * from.Y + 3 * u * u * t * c1.Y + 3 * u * t * t * c2.Y + t * t * t * to.Y));
            _arcPoints.Add(pt);
            _arcCumLen.Add(i == 0 ? 0f : _arcCumLen[^1] + Vector2.Distance(prev, pt));
            if (i > 0)
                lastPrev = prev;
            prev = pt;
        }

        if (_arcPoints.Count < 2)
            return;
        var totalLen = _arcCumLen[^1];
        if (totalLen < 24f)
            return;

        if (avoid is { } card)
        {
            foreach (var pt in _arcPoints)
                if (pt.X >= card.Left && pt.X <= card.Right && pt.Y >= card.Top && pt.Y <= card.Bottom)
                    return;
        }

        // The panel art is busy, so the curve has to be visible on its own. Only the move in focus
        // animates: it keeps a dim base and marches bright dashes over it. Everything else is a
        // plain solid line, faded back so the focus stays the one your eye follows.
        if (!animate)
        {
            var solid = Color.FromArgb(170, color);
            for (var i = 1; i < _arcPoints.Count; i++)
                gfx.DrawLine(_arcPoints[i - 1], _arcPoints[i], thickness + 0.4f, solid);
        }
        else
        {
            var baseColor = Color.FromArgb(120, color);
            for (var i = 1; i < _arcPoints.Count; i++)
                gfx.DrawLine(_arcPoints[i - 1], _arcPoints[i], thickness + 0.4f, baseColor);

            var flowColor = Color.FromArgb(245, color);
            const float dashLen = 16f;
            const float cycle = 30f;
            var phase = DashPhase();
            var maxEnd = totalLen - 16f;
            for (var d = phase - cycle; d < maxEnd; d += cycle)
            {
                var startD = Math.Max(d, 0f);
                var endD = Math.Min(d + dashLen, maxEnd);
                if (endD <= startD)
                    continue;
                gfx.DrawLine(PointAtArcDistance(startD), PointAtArcDistance(endD), thickness + 1.6f, flowColor);
            }
        }

        var endDir = _arcPoints[^1] - lastPrev;
        var endLen = endDir.Length();
        if (endLen >= 0.001f)
            DrawArrowHead(gfx, _arcPoints[^1], endDir / endLen, 13f, color);
    }

    // Carried squad as a compact pill down-right of the pointer. An 84x84 opaque tile under the
    // cursor read as a rendering glitch on pickup: it buried the portrait underneath and fought
    // with the game's own troop card spawning at the cursor.
    private RectangleF CarryRect(Vector2 mouse)
    {
        var screenW = game.Window.GetWindowRectangleTimeCache.Width;
        if (screenW <= 0)
            screenW = 1920;
        const float w = 160f;
        var x = Math.Min(mouse.X + 16f, screenW - w - 8f);
        return new RectangleF(x, mouse.Y + 18f, w, 26f);
    }

    // The filter chip in the army window header, right of the "YOUR ARMY" text: that text is
    // the only dead space in the window, and the chip sits inside the panel so clicks land on
    // the overlay instead of falling through to the game underneath.
    private static readonly string[] TroopFilterLabels = TroopFilters.Select(f => $"Filter: {f}").ToArray();

    private void DrawTroopFilterChip(Graphics gfx, ConquerorHelperSettings settings, RectangleF? avoid)
    {
        var window = game.IngameState.IngameUi.ConquerorsArmyWindow;
        if (window is not { IsVisible: true })
        {
            LastFilterChip = null;
            return;
        }

        var wr = window.GetClientRectCache;
        if (wr.Width <= 0)
        {
            LastFilterChip = null;
            return;
        }

        var label = TroopFilterLabels[_troopFilter];
        var rect = new RectangleF(wr.Left + 150f, wr.Top + 8f, 34f + label.Length * 8.5f, 28f);
        // Never scribble over the split dialog or the troop card, and never leave a live
        // click rect for a chip that is not on screen.
        if ((avoid is { } av && Intersects(rect, av)) || (TooltipRect() is { } tt && Intersects(rect, tt)))
        {
            LastFilterChip = null;
            return;
        }

        LastFilterChip = rect;
        var active = _troopFilter != 0;
        gfx.DrawBox(rect, Color.FromArgb(210, Color.Black), 7f);
        gfx.DrawFrame(rect, active ? settings.NextColor.Value : Color.DimGray, active ? 2 : 1);
        gfx.DrawText(label, new Vector2(rect.Center.X, rect.Y + 5), active ? settings.NextColor.Value : Color.White, FontAlign.Center);
    }

    private void DrawCarryTile(Graphics gfx, ConquerorHelperSettings settings, Vector2 mouse, string number, string name)
    {
        var rect = CarryRect(mouse);
        var label = number.Length == 0 ? name : $"{number}  {name}";
        while (label.Length > 5 && gfx.MeasureText(label).X > rect.Width - 14f)
            label = label[..^1];
        gfx.DrawBox(rect, Color.FromArgb(190, Color.Black), 6f);
        gfx.DrawFrame(rect, Color.Orange, 2);
        gfx.DrawText(label, new Vector2(rect.X + 7, rect.Y + 5), Color.Orange);
    }

    private void DrawBattleBadge(Graphics gfx, ConquerorHelperSettings settings, UnitRow row, Vector2 centre, float pop, int cols, bool placedOk, bool highlight, int alpha, bool held = false, bool current = false)
    {
        var rect = BadgeRect(row, centre, settings, pop);
        var h = rect.Height;
        var color = highlight ? settings.NextColor.Value : placedOk ? settings.CorrectColor.Value : settings.NumberColor.Value;
        gfx.DrawBox(rect, Color.FromArgb(alpha, Color.Black), 6f);
        var portrait = new RectangleF(rect.X + 5 * pop, rect.Y + 5 * pop, h - 10 * pop, h - 10 * pop);
        if (!DrawPortrait(gfx, row.Squad.Troop.PortraitSmall, portrait))
        {
            gfx.DrawBox(portrait, Color.FromArgb(alpha, placedOk ? Color.DarkGreen : Color.DimGray), 4f);
            gfx.DrawText($"{row.Squad.Slot + 1}", new Vector2(portrait.Center.X, portrait.Y + 24), Color.FromArgb(alpha, Color.White), FontAlign.Center);
        }

        // Squad in hand (orange) and the move to do right now (its highlight colour): the whole
        // portrait takes a wash rather than only a frame, matching the planner.
        if (held)
            gfx.DrawBox(portrait, Color.FromArgb(58, Color.Orange), 4f);
        else if (current)
            gfx.DrawBox(portrait, Color.FromArgb(70, settings.NextColor.Value), 4f);
        gfx.DrawFrame(rect, Color.FromArgb(alpha, color), highlight ? 3 : Math.Max(1, (int)(settings.LineThickness.Value * 0.6f)));
        var textX = rect.X + portrait.Width + 10 * pop;
        var avail = rect.Right - 8 - textX;
        string Fit(string s)
        {
            var t = s;
            var truncated = false;
            while (t.Length > 4 && gfx.MeasureText(t).X > avail)
            {
                t = t[..^1];
                truncated = true;
            }

            return truncated ? t + "~" : t;
        }

        gfx.DrawText(Fit(row.Squad.Troop.Name), new Vector2(textX, rect.Y + 4), Color.FromArgb(alpha, Color.White));
        gfx.DrawText(Fit($"{row.Squad.Count} vs {row.TargetName}{row.CounterMark}"), new Vector2(textX, rect.Y + 26), Color.FromArgb(alpha, Color.White));
        var losePct = row.Squad.Count > 0 ? (int)Math.Clamp(row.LostTroops / row.Squad.Count * 100f, 0f, 100f) : 0;
        gfx.DrawText($"We Lose {losePct}%", new Vector2(textX, rect.Y + 48), Color.FromArgb(alpha, color));
    }

    private void DrawPanelTags(Graphics gfx, ConquerorHelperSettings settings, BattleInfo info, PlanCandidate plan, int nextSlot, int heldSlot, RectangleF[]? panelRects, float pulsePhase)
    {
        if (panelRects == null)
            return;
        // Hoisted: TooltipRect() reads the popup window and its rect, and this loop runs per squad.
        var tooltip = TooltipRect();
        {
            for (var i = 0; i < info.Management.Army.Length; i++)
            {
                var squad = info.Management.Army[i];
                // Panel rects are slot-indexed; the army array is dense (empty slots skipped).
                if (squad.Slot < 0 || squad.Slot >= panelRects.Length)
                    continue;
                var rect = panelRects[squad.Slot];
                if (rect.Width <= 0 || (tooltip is { } trPanel && Intersects(rect, trPanel)))
                    continue;
                var zone = i < plan.ZoneByUnit.Length ? plan.ZoneByUnit[i] : -1;
                if (settings.Animations.Value && squad.Slot == nextSlot && heldSlot < 0)
                    PulseFrame(gfx, rect, settings.NextColor.Value, 2, pulsePhase);
                if (squad.Slot == heldSlot)
                    gfx.DrawFrame(rect, Color.Orange, 3);
                if (zone < 0)
                {
                    gfx.DrawBox(rect, Color.FromArgb(120, Color.Black));
                    gfx.DrawTextWithBackground("BENCHED", new Vector2(rect.Center.X, rect.Center.Y), settings.WarnColor.Value, FontAlign.Center, Color.Transparent);
                }
                // No destination text on the portrait: the link is the shared slot number
                // (game number here = badge number) plus the synced pulse.
            }
        }
    }

    private void DrawBreakdown(
        Graphics gfx,
        ConquerorHelperSettings settings,
        BattleInfo info,
        PlanCandidate plan,
        Func<UnitRow, bool> isPlacedOk,
        Func<UnitRow, bool> isPlaced)
    {
        var lines = new List<(string Prefix, string PrefixKind, string Text)>();
        var benched = new List<string>();
        var bySlot = info.Management.Army.Select((s, i) => (Squad: s, Index: i)).OrderBy(x => x.Squad.Slot).ToArray();
        foreach (var (squad, index) in bySlot)
        {
            var zone = index < plan.ZoneByUnit.Length ? plan.ZoneByUnit[index] : -1;
            if (zone < 0)
            {
                benched.Add($"{squad.Slot + 1}:{squad.Count} {squad.Troop.Name}");
                continue;
            }

            var row = plan.Rows.FirstOrDefault(r => r.Squad.Troop.Key == squad.Troop.Key && r.Squad.Count == squad.Count && r.Zone == zone);
            if (row == null)
                continue;
            var kind = isPlacedOk(row) ? "ok" : isPlaced(row) ? "moved" : "pend";
            var prefix = kind == "ok" ? "[ok] " : kind == "moved" ? "[moved] " : "[plan] ";
            var killPct = row.TargetStrength > 0 ? (int)Math.Clamp(row.DealtCapped / row.TargetStrength * 100f, 0f, 100f) : 0;
            var losePct = row.Squad.Count > 0 ? (int)Math.Clamp(row.LostTroops / row.Squad.Count * 100f, 0f, 100f) : 0;
            lines.Add((prefix, kind, $"{squad.Slot + 1} {squad.Troop.Name} ({squad.Count}) -> {LaneWords(zone, info.Cols)} — We Kill {killPct}% · We Lose {losePct}% ({row.LostTroops:0} troops)"));
        }

        if (benched.Count > 0)
            lines.Add(("[bench] ", "bench", string.Join(", ", benched)));
        lines.Add(("", "tot", $"Totals ({plan.Objective}): dealt to enemy {plan.Metrics.CappedDealt:0} HP · we lose {plan.Metrics.LostStrength:0} HP ({plan.Metrics.LostTroopsWeighted:0.0} troops weighted)"));

        var origin = new Vector2(24, 76);
        {
            var width = 6f;
            var height = 6f;
            foreach (var (prefix, _, rest) in lines)
            {
                width = Math.Max(width, gfx.MeasureText(prefix + rest).X + 16f);
                height += gfx.MeasureText(prefix + rest).Y + 3f;
            }

            gfx.DrawBox(new RectangleF(origin.X - 8, origin.Y - 6, width * 1.07f + 16, height), Color.FromArgb(190, Color.Black), 6f);
            var pos = origin;
            foreach (var (prefix, kind, rest) in lines)
            {
                var pcol = kind switch { "ok" => settings.CorrectColor.Value, "moved" => settings.WarnColor.Value, "bench" => Color.Gray, "tot" => Color.Gold, _ => Color.SkyBlue };
                if (prefix.Length > 0)
                    gfx.DrawText(prefix, pos, pcol);
                var restPos = prefix.Length > 0 ? pos + new Vector2(gfx.MeasureText(prefix).X, 0) : pos;
                gfx.DrawText(rest, restPos, kind == "bench" ? Color.Gray : Color.White);
                pos.Y += gfx.MeasureText(prefix + rest).Y + 3f;
            }
        }
    }

    public void DrawPreplan(
        Graphics gfx,
        ConquerorHelperSettings settings,
        PreplanInfo info,
        SquadState[] chosen,
        int[] chosenSlots,
        RectangleF[]? armySlots,
        ReservePortrait[] reserves,
        RectangleF? attackButton,
        SplitInfo? split,
        (int TroopKey, int Count)? held,
        string objective,
        bool solving,
        IReadOnlyCollection<int> changedSlots,
        long changedAtTick,
        RectangleF? splitRectIn = null)
    {
        // Keep-clear rect for whichever split popup is open: the confirmation window (reserve
        // splits, rect hoisted from the reader so it is read once per Render, not twice) or the
        // currency shift-click menu (army-stack splits, verified live in the dev tree). It must
        // not depend on ReadSplit resolving the troop.
        var splitRect = splitRectIn ?? _reader?.CurrencySplitRect();

        if (splitRect == null && split is { } resolved)
        {
            var r = resolved.Rect;
            if (r.Width > 0 && r.Height > 0)
                splitRect = new RectangleF(r.Left - 14f, r.Top - 14f, r.Width + 28f, r.Height + 28f);
        }

        // Carrying a squad: the game shows no troop card, so no overlay has to step aside for one.
        // The split dialog, when open, is a modal over the roster: chips under it stay clean too.
        DrawPlannerChips(gfx, settings, objective, solving, carrying: held != null, reserves, avoid: splitRect);
        DrawTroopFilterChip(gfx, settings, splitRect);
        // Planned fielded power against the mission's minimum, right of the filter chip.
        if (info.RequiredPower > 0 && LastFilterChip is { } powerChip)
        {
            long fieldedPower = 0;
            foreach (var s in chosen)
                fieldedPower += (long)s.Troop.Power * s.Count;
            var meets = fieldedPower >= info.RequiredPower;
            var powerRect = new RectangleF(powerChip.Right + 12, powerChip.Y, 190, 28);
            if (TooltipRect() is not { } tt || !Intersects(powerRect, tt))
                gfx.DrawTextWithBackground($"Power {fieldedPower} / {info.RequiredPower}",
                    new Vector2(powerChip.Right + 12, powerChip.Y + 5), meets ? Color.Lime : Color.OrangeRed,
                    FontAlign.Left, Color.FromArgb(180, Color.Black));
        }
        // Stock lookups by troop key, built once per frame instead of a lambda scan per portrait.
        var stockDefs = new Dictionary<int, TroopDef>(info.Management.Stock.Length);
        var stockCounts = new Dictionary<int, int>(info.Management.Stock.Length);
        foreach (var s in info.Management.Stock)
        {
            stockDefs[s.Troop.Key] = s.Troop;
            stockCounts[s.Troop.Key] = s.Count;
        }

        var pending = new List<int>(chosen.Length);
        for (var i = 0; i < chosen.Length; i++)
        {
            // Plain loop: a lambda here allocated a closure per chosen squad per frame.
            var inPlace = false;
            if (chosenSlots[i] >= 0)
                foreach (var a in info.Management.Army)
                    if (a.Slot == chosenSlots[i] && a.Troop.Key == chosen[i].Troop.Key && a.Count == chosen[i].Count)
                    {
                        inPlace = true;
                        break;
                    }

            if (!inPlace)
                pending.Add(i);
        }

        if (armySlots is { Length: > 0 })
        {
            var mousePos = Input.MousePosition;
            var tooltip = TooltipRect();
            if (tooltip == null && held == null)
            {
                RectangleF? hovered = null;
                foreach (var r in armySlots)
                    if (Inside(r, mousePos)) { hovered = r; break; }
                if (hovered == null)
                    foreach (var p in reserves)
                        if (Inside(p.Rect, mousePos)) { hovered = p.Rect; break; }
                if (hovered is { } hr)
                    tooltip = EstimatedTooltipRect(hr);
            }

            // The split dialog is modal over the roster: nothing of ours draws under it.
            // (splitRect was computed above, straight off the confirmation window.)
            var pulsePhase = (Environment.TickCount64 % 1400) / 1400f;
            var nextPending = pending.Count > 0 ? pending[0] : -1;
            // Each pending move gets its own colour, shared by its source and destination
            // so a swap can be traced at a glance. The next move pulses in its colour.
            Color[] pairColors =
            [
                Color.FromArgb(255, 140, 66), Color.FromArgb(76, 201, 240), Color.FromArgb(247, 37, 133),
                Color.FromArgb(181, 101, 216), Color.FromArgb(255, 209, 102), Color.FromArgb(6, 214, 160),
                Color.FromArgb(239, 71, 111), Color.FromArgb(17, 138, 178),
            ];
            Color PairColor(int chosenIndex)
            {
                var ord = pending.IndexOf(chosenIndex);
                return ord >= 0 ? pairColors[ord % pairColors.Length] : settings.NextColor.Value;
            }
            bool Inside(RectangleF c, Vector2 p) => p.X >= c.Left && p.X <= c.Right && p.Y >= c.Top && p.Y <= c.Bottom;
            foreach (var squad in info.Management.Army)
            {
                // Reverse search by hand: ToList().IndexOf allocated a list per squad per frame.
                var idx = -1;
                for (var c = 0; c < chosenSlots.Length; c++)
                    if (chosenSlots[c] == squad.Slot)
                    {
                        idx = c;
                        break;
                    }

                var correct = idx >= 0 && chosen[idx].Troop.Key == squad.Troop.Key && chosen[idx].Count == squad.Count;
                // Done slots fade back — darker plus a green wash over the whole portrait — so the
                // eye lands on what still needs moving. Slots waiting on a move keep full colour.
                if (correct && squad.Slot < armySlots.Length && (held != null || !Inside(armySlots[squad.Slot], mousePos))
                    && (tooltip is not { } trDim || !Intersects(armySlots[squad.Slot], trDim))
                    && (splitRect is not { } sd0 || !Intersects(armySlots[squad.Slot], sd0)))
                {
                    gfx.DrawBox(armySlots[squad.Slot], Color.FromArgb(105, Color.Black));
                    gfx.DrawBox(armySlots[squad.Slot], Color.FromArgb(48, Color.Lime));
                }
            }

            // Which pending move the squad in hand belongs to (best count match first). While it is
            // held, that move's static arrow and pulse sit out: the carry pill and its own arrow
            // are the guidance, and the old ones come back if it is put down again.
            var heldMatchIdx = held is { } heldNow
                ? pending.OrderBy(i => chosen[i].Count == heldNow.Count ? 0 : 1)
                    .FirstOrDefault(i => chosen[i].Troop.Key == heldNow.TroopKey, -1)
                : -1;

            var clipRect = game.IngameState.IngameUi.ConquerorsArmyWindow?.ReserveList?.GetClientRectCache;

            // Where a pending move's squad sits inside the army: an exact stack elsewhere (a move
            // or swap), else a larger stack of the same troop that the move must be split out of.
            // A split has no reserve portrait to point at, so exact-count matching alone left
            // those moves with no line and nothing saying a split was needed.
            SquadState? ArmySourceFor(int idx)
            {
                var dest = chosenSlots[idx];
                if (dest < 0)
                    return null;
                SquadState? splitSrc = null;
                foreach (var a in info.Management.Army)
                {
                    if (a.Troop.Key != chosen[idx].Troop.Key || a.Slot < 0 || a.Slot == dest || a.Slot >= armySlots.Length)
                        continue;
                    if (a.Count == chosen[idx].Count)
                        return a;
                    if (a.Count > chosen[idx].Count && (splitSrc == null || a.Count > splitSrc.Count))
                        splitSrc = a;
                }

                return splitSrc;
            }

            // Destinations fed by splitting one army stack, grouped by that stack's slot, so the
            // source gets one "split to ..." label however many parts it feeds.
            var splitDestsBySource = new Dictionary<int, List<int>>();
            foreach (var i in pending)
            {
                var srcSquad = ArmySourceFor(i);
                if (srcSquad == null || srcSquad.Count <= chosen[i].Count)
                    continue;
                if (!splitDestsBySource.TryGetValue(srcSquad.Slot, out var dests))
                    splitDestsBySource[srcSquad.Slot] = dests = [];
                dests.Add(chosenSlots[i]);
            }

            for (var i = 0; i < chosen.Length; i++)
            {
                var slot = chosenSlots[i];
                if (slot < 0 || slot >= armySlots.Length)
                    continue;
                var rect = armySlots[slot];
                // The game's hover tooltip covers this slot (or its rect intersects the tooltip
                // card covering neighbouring slots): suppress our overlay there. While carrying
                // there is no card, and the cursor is on its way to the destination, so keep it.
                if ((held == null && Inside(rect, mousePos)) || (tooltip is { } trSlot && Intersects(rect, trSlot))
                    || (splitRect is { } ss0 && Intersects(rect, ss0)))
                    continue;
                var isPending = pending.Contains(i);
                var pair = PairColor(i);
                var color = isPending ? pair : settings.CorrectColor.Value;
                // Every pending move takes the finished slots' whole-portrait treatment in its own
                // pair colour — darken plus tint, under the number tile. The move to do right now
                // is the strongest of them.
                if (isPending && i != heldMatchIdx)
                {
                    var wash = i == nextPending ? 70 : 52;
                    gfx.DrawBox(rect, Color.FromArgb(wash, Color.Black));
                    gfx.DrawBox(rect, Color.FromArgb(wash, pair));
                }

                if (!isPending)
                    gfx.DrawFrame(rect, settings.CorrectColor.Value, 2);
                else if (settings.Animations.Value && i == nextPending && i != heldMatchIdx)
                    PulseFrame(gfx, rect, pair, 2, pulsePhase);
                else
                    gfx.DrawFrame(rect, pair, 2);
                var tile = new RectangleF(rect.X + 4, rect.Y + 4, 26, 26);
                gfx.DrawBox(tile, Color.FromArgb(210, Color.Black), 4f);
                gfx.DrawFrame(tile, color, 1);
                gfx.DrawText($"{slot + 1}", new Vector2(tile.Center.X, tile.Y + 3), color, FontAlign.Center);
                if (isPending)
                {
                    // Within-army source: an exact stack elsewhere, or a larger stack this move
                    // must be split out of (its destination says where the part comes from).
                    var src = ArmySourceFor(i);
                    var isSplit = src != null && src.Count > chosen[i].Count;
                    if (chosen[i].Count < stockCounts.GetValueOrDefault(chosen[i].Troop.Key))
                    {
                        var destLabel = isSplit ? $"{chosen[i].Count} from {src!.Slot + 1}" : $"{chosen[i].Count}";
                        gfx.DrawTextWithBackground(destLabel, new Vector2(rect.Center.X, rect.Bottom - 26), color, FontAlign.Center, Color.FromArgb(180, Color.Black));
                    }

                    if (src != null)
                    {
                        var srect = armySlots[src.Slot];
                        var stile = new RectangleF(srect.Right - 30, srect.Y + 4, 26, 26);
                        gfx.DrawBox(stile, Color.FromArgb(210, Color.Black), 4f);
                        gfx.DrawFrame(stile, pair, 1);
                        gfx.DrawText($"{slot + 1}", new Vector2(stile.Center.X, stile.Y + 3), pair, FontAlign.Center);

                        // Say the split out loud on the stack it comes from, once per source.
                        if (isSplit && splitDestsBySource.TryGetValue(src.Slot, out var dests) && dests[0] == slot)
                        {
                            var label = dests.Count == 1
                                ? $"split {chosen[i].Count} to {slot + 1}"
                                : $"split to {string.Join(", ", dests.Select(d => d + 1))}";
                            if (gfx.MeasureText(label).X > srect.Width - 12f)
                                label = $"split to {slot + 1}";
                            gfx.DrawTextWithBackground(label, new Vector2(srect.Center.X, srect.Bottom - 50), pair, FontAlign.Center, Color.FromArgb(180, Color.Black));
                        }
                    }
                }

                if (changedSlots.Contains(slot))
                {
                    var age = Environment.TickCount64 - changedAtTick;
                    if (age >= 0 && age < 2000)
                    {
                        var alpha = (int)(255 * (1f - age / 2000f));
                        gfx.DrawFrame(rect, Color.FromArgb(Math.Clamp(alpha, 0, 255), Color.White), 3);
                    }
                }

                // Filter active and the squad actually in this slot is not it: fade it back.
                // (Keyed on the occupant, not the planned troop — during a pending move the
                // destination label and the portrait under it are different troops.)
                if (_troopFilter != 0)
                {
                    var occupant = chosen[i].Troop;
                    foreach (var a in info.Management.Army)
                        if (a.Slot == slot)
                        {
                            occupant = a.Troop;
                            break;
                        }

                    if (!MatchesFilter(occupant))
                        gfx.DrawBox(rect, Color.FromArgb(140, Color.Black), 4f);
                }
            }

            // Clip to the reserve list viewport: below-the-fold portraits report rects under
            // the window (game clips them visually, we must too).
            var clip = clipRect;
            foreach (var portrait in reserves)
            {
                if (clip is { } c && !Inside(c, portrait.Rect.Center))
                    continue;
                // Game tooltip is covering this portrait (or its card overlaps it): don't draw underneath.
                // Same for the split dialog, which sits modally over the portrait being split.
                if ((held == null && Inside(portrait.Rect, mousePos)) || (tooltip is { } trRes && Intersects(portrait.Rect, trRes))
                    || (splitRect is { } ss1 && Intersects(portrait.Rect, ss1)))
                    continue;
                // Reused across portraits: this used to build a list (and a closure) per portrait.
                _matchScratch.Clear();
                foreach (var i in pending)
                    if (chosen[i].Troop.Key == portrait.TroopKey)
                        _matchScratch.Add(i);
                var matches = _matchScratch;
                // Whole-portrait washes, drawn under the role boxes and number tiles: the squad in
                // hand (orange) and the one the current move wants (its pair colour).
                var isHeldPortrait = held is { } hh && hh.TroopKey == portrait.TroopKey && hh.Count == portrait.Count;
                // One portrait can feed several moves (same troop, different counts): the move to do
                // now wins the tint, otherwise the first move that wants this portrait.
                var washIdx = matches.Count == 0 ? -1
                    : matches.Contains(nextPending) && nextPending != heldMatchIdx ? nextPending
                    : matches[0];
                var isCurrentPortrait = washIdx >= 0 && washIdx == nextPending && nextPending != heldMatchIdx;
                if (isHeldPortrait)
                {
                    gfx.DrawBox(portrait.Rect, Color.FromArgb(58, Color.Orange));
                }
                else if (washIdx >= 0 && washIdx != heldMatchIdx)
                {
                    var wash = isCurrentPortrait ? 70 : 52;
                    gfx.DrawBox(portrait.Rect, Color.FromArgb(wash, Color.Black));
                    gfx.DrawBox(portrait.Rect, Color.FromArgb(wash, PairColor(washIdx)));
                }

                if (stockDefs.TryGetValue(portrait.TroopKey, out var stockDef))
                {
                    if (_troopFilter != 0 && !MatchesFilter(stockDef))
                        gfx.DrawBox(portrait.Rect, Color.FromArgb(140, Color.Black));
                    else if (_troopFilter != 0)
                        gfx.DrawFrame(portrait.Rect, Color.White, 2);
                }
                if (matches.Count == 0)
                {
                    if (isHeldPortrait)
                        gfx.DrawFrame(portrait.Rect, Color.Orange, 3);
                    continue;
                }

                if (isHeldPortrait)
                    gfx.DrawFrame(portrait.Rect, Color.Orange, 3);
                else if (settings.Animations.Value && isCurrentPortrait)
                    PulseFrame(gfx, portrait.Rect, PairColor(nextPending), 2, pulsePhase);
                else
                    gfx.DrawFrame(portrait.Rect, PairColor(matches[0]), 1);
                // The move only wants part of this stack: say so on the portrait itself.
                if (washIdx >= 0 && portrait.Count > chosen[washIdx].Count)
                    gfx.DrawTextWithBackground($"split {chosen[washIdx].Count}", new Vector2(portrait.Rect.Center.X, portrait.Rect.Bottom - 48), PairColor(washIdx), FontAlign.Center, Color.FromArgb(180, Color.Black));
                var offset = 0f;
                foreach (var i in matches)
                {
                    var tile = new RectangleF(portrait.Rect.X + 2 + offset, portrait.Rect.Y + 2, 24, 24);
                    offset += 28f;
                    if (clip is { } c2 && !Inside(c2, tile.Center))
                        continue;
                    var tileColor = PairColor(i);
                    gfx.DrawBox(tile, Color.FromArgb(210, Color.Black), 4f);
                    gfx.DrawFrame(tile, tileColor, 1);
                    gfx.DrawText($"{chosenSlots[i] + 1}", new Vector2(tile.Center.X, tile.Y + 2), tileColor, FontAlign.Center);
                }
            }

            // Guides on top of everything: each pending move curves from where that squad sits now
            // (army slot, else its reserve portrait) to the slot it belongs in. The next move
            // marches its dashes; the rest hold still. Drawn after the frames and number tiles so
            // a line is never buried under our own overlay.
            if (settings.MoveArrows.Value)
            {
                foreach (var i in pending)
                {
                    if (i == heldMatchIdx)
                        continue;
                    var slot = chosenSlots[i];
                    if (slot < 0 || slot >= armySlots.Length)
                        continue;
                    var dstRect = armySlots[slot];
                    RectangleF? srcRect = null;
                    // The destination slot already holds a larger stack of this troop: that stack
                    // is split in place, so no reserve portrait should be pointed at instead.
                    var destSquad = info.Management.Army.FirstOrDefault(a => a.Slot == slot);
                    var armySrc = ArmySourceFor(i);
                    if (destSquad != null && destSquad.Troop.Key == chosen[i].Troop.Key && destSquad.Count > chosen[i].Count)
                        srcRect = dstRect;
                    else if (armySrc != null)
                        srcRect = armySlots[armySrc.Slot];
                    else
                    {
                        var portrait = reserves.FirstOrDefault(p => p.TroopKey == chosen[i].Troop.Key && p.Count == chosen[i].Count)
                                       ?? reserves.FirstOrDefault(p => p.TroopKey == chosen[i].Troop.Key);
                        // Below-the-fold portraits sit under the window: the game clips them, we must too.
                        if (portrait != null && portrait.Rect.Width > 0f && (clipRect is not { } cr || Inside(cr, portrait.Rect.Center)))
                            srcRect = portrait.Rect;
                    }

                    if (srcRect is not { } src)
                        continue;
                    var srcCentre = new Vector2(src.Center.X, src.Center.Y);
                    var dstCentre = new Vector2(dstRect.Center.X, dstRect.Center.Y);
                    if (Vector2.Distance(srcCentre, dstCentre) < 30f)
                        continue;
                    DrawFlowArrow(gfx, EdgeToward(src, dstCentre), EdgeToward(dstRect, srcCentre),
                        PairColor(i), settings.Animations.Value && i == nextPending, 2f, splitRect ?? tooltip);
                }
            }

            if (held is { } heldInfo)
            {
                var matchIdx = heldMatchIdx;
                var mouse = Input.MousePosition;
                // Name what is actually in hand; the slot number only when the plan wants that
                // exact squad somewhere (otherwise a number would point at the wrong move).
                var heldName = info.Management.Stock.FirstOrDefault(s => s.Troop.Key == heldInfo.TroopKey)?.Troop.Name
                               ?? info.Management.Army.FirstOrDefault(a => a.Troop.Key == heldInfo.TroopKey)?.Troop.Name
                               ?? "";
                var number = matchIdx >= 0 ? $"{chosenSlots[matchIdx] + 1}" : "";
                // While the split dialog is open it owns the screen (and the cursor is on its
                // slider): no carry arrow or pill over it, the "Select N" prompt is the guidance.
                if (splitRect == null && matchIdx >= 0 && chosenSlots[matchIdx] >= 0 && chosenSlots[matchIdx] < armySlots.Length)
                {
                    // Carried: the arrow leaves the cursor tile and marches into the destination slot.
                    var destRect = armySlots[chosenSlots[matchIdx]];
                    var carry = CarryRect(mouse);
                    DrawFlowArrow(gfx, EdgeToward(carry, new Vector2(destRect.Center.X, destRect.Center.Y)),
                        EdgeToward(destRect, new Vector2(carry.Center.X, carry.Center.Y)),
                        PairColor(matchIdx), settings.Animations.Value, 3f, tooltip);
                }

                if (splitRect == null)
                    DrawCarryTile(gfx, settings, mouse, number, heldName);
            }

            if (split is { } s && pending.Any(i => chosen[i].Troop.Key == s.TroopKey && chosen[i].Count <= s.Max))
            {
                var wanted = pending.Select(i => chosen[i]).Where(c => c.Troop.Key == s.TroopKey && c.Count <= s.Max)
                    .OrderBy(c => Math.Abs(c.Count - s.Value)).First();
                var color = wanted.Count == s.Value ? settings.CorrectColor.Value : settings.NumberColor.Value;
                gfx.DrawTextWithBackground($"Select {wanted.Count}", new Vector2(s.Rect.Center.X, s.Rect.Center.Y), color, FontAlign.Center, Color.Black);
            }
        }
        else if (attackButton is { } button && (pending.Count > 0 || info.Management.Army.Length != chosen.Length))
        {
            gfx.DrawFrame(button, settings.NumberColor.Value, settings.LineThickness.Value);
        }
    }
}
