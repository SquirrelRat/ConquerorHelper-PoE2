using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// Pure placement/planner search. No game types.
//
// Placement: exhaustive search over line-respecting boards (melee front / ranged back pools,
// benching allowed), then a local soft-line improvement pass (moves, swaps, bench/deploy) so a
// line-break can still win when the matchup gain beats the penalty. One hybrid objective
// scores every board (the five named strategies were scrapped in Phase 2).
//
// Planner (stock -> squads): hill-climb over how each stocked troop type is split into squads,
// scored by the placement solver in hard-line mode for speed. The final chosen squads are
// re-solved with soft lines by the caller.

namespace ConquerorHelper;

public sealed record PlanCandidate(
    int[] ZoneByUnit,
    UnitRow[] Rows,
    Evaluation Metrics,
    float SoftPenaltyStrength,
    int[] BenchedSlots,
    // Improving boards recorded during the search (replay visualisation), or null when
    // recording was off (planner path). Decimated to <= 240 frames by SolvePlacement.
    int[][]? History = null);

// Published by the deep planner search while it runs (worker thread): the best EXACT-scored
// squads so far, how many candidates have been screened/confirmed, and elapsed time. The UI
// shows BestSquads live; IsFinal marks the settled result (same squads ChooseStock returns).
public sealed record PlannerProgress(
    SquadState[] BestSquads,
    int Candidates,
    int ExactConfirmed,
    double ElapsedMs,
    bool IsFinal);

public sealed record PlacementRequest(
    SquadState[] Own,
    SquadState[] Enemy,
    int BlockedZone,
    int Rows,
    int Cols,
    CombatConstants Constants,
    int Rounds,
    bool CapDealt,
    float SoftLinePenaltyPct,
    float LossWeight,
    int[]? PlacedZoneByUnit,
    bool LocalSoft = true,
    float[]? LossWeights = null,
    CancellationToken Token = default,
    bool RecordHistory = false);

public static class Solver
{
    // One hybrid objective (the five named strategies were scrapped: audit showed they
    // produce identical boards in most fights - gates dominate contested fights, and
    // saturated fights tie on primary scores). Ordering: wipe tier, damage-vs-losses
    // scalar (LossWeight slider tunes the trade), worst-squad loss, rounds, damage.

    // Placement results by (squads, enemy, search settings): switching objective re-uses the
    // same per-parts evaluations instead of re-solving from scratch.
    private static readonly ConcurrentDictionary<string, PlanCandidate> PlansCache = new();

    // Buff/aura troops (DrawUi's troop filter uses this same mask — one definition, here).
    private const Trait SupportTraits = Trait.MotivatingPercent | Trait.BuffsAllies | Trait.EmpowerFire
        | Trait.EmpowerLightning | Trait.BuffLife | Trait.AlliesIntangible;

    public static bool IsSupport(TroopDef troop) => (troop.Traits & SupportTraits) != 0;

    // Ranged-like for row discipline: the Ranged tag, a back-line targeting trait, or a
    // 255-range unit type (the Ezomyte Longbowman is Melee-tagged with Range 255 in the files
    // but fights from the back like every other 255-range troop).
    public static bool IsRangedLike(TroopDef troop) =>
        troop.Ranged || troop.Has(Trait.TargetsBackLine) || troop.Range >= 255;

    // Supports prefer the back row even when melee-tagged: standing in front without cover got
    // the Hornbearer mauled (30% lost vs ~2% predicted) while the lanes behind stayed safe.
    // Preference only, not a hard rule: the exhaustive search may still spill a support into
    // the front row when the back is full, at the usual line-break penalty.
    public static int PreferredRow(SquadState unit) =>
        IsSupport(unit.Troop) || IsRangedLike(unit.Troop) ? Combat.BackRow : Combat.FrontRow;

    private sealed class Best
    {
        public double[] Score = [];
        public int Kept;
        public int[] ZoneByUnit = [];
        public Evaluation Metrics = null!;
        public float Penalty;
    }

    // The single hybrid objective. Wipe tier first (a wipe always beats a non-wipe, even a
    // cheap one - this replaces Steady's old ability to decline a costly wipe). Then the
    // damage-vs-losses scalar (3x capped dealt carries kill progress so benching everyone
    // scores 0 and never beats an even trade; LossWeight charges scarcity-weighted troops).
    // Worst-squad loss and rounds follow as tie-breaks only; damage last.
    private static double[] ScoreTuple(Evaluation m, float penaltyStrength, float lossWeight, float enemyTotalStrength)
    {
        var lostAdj = m.EffectiveLostStrength + penaltyStrength;
        // Wipe tier scaled far past the Beats tolerance (a bare 1.0 would tie with 0 at eps=1).
        // Round/troop/percent components are likewise scaled so sub-unit differences (1 round,
        // 0.01 troops, 1%) clear the epsilon floor instead of tying.
        var wipes = enemyTotalStrength > 0 && m.CappedDealt >= enemyTotalStrength * 0.999f ? 1e12 : 0.0;
        return [wipes, 3.0 * m.CappedDealt - lostAdj - lossWeight * m.LostTroopsWeighted, -m.MaxLossPct * 100, -m.RoundsToWipe * 1000.0, m.CappedDealt];
    }

    /// <summary>Scarcity weight per squad: fielding most of a type's total stock costs more per troop lost.
    /// Fraction is the type's total fielded count (all squads of the type) over its stock total.</summary>
    public static float[] ComputeLossWeights(SquadState[] own, IReadOnlyDictionary<int, int> stockTotals)
    {
        var fielded = new Dictionary<int, int>();
        foreach (var s in own)
            fielded[s.Troop.Key] = fielded.GetValueOrDefault(s.Troop.Key) + s.Count;
        var weights = new float[own.Length];
        for (var i = 0; i < own.Length; i++)
        {
            var total = stockTotals.GetValueOrDefault(own[i].Troop.Key, own[i].Count);
            var fraction = total > 0 ? Math.Min(1.0, fielded[own[i].Troop.Key] / (double)total) : 1.0;
            weights[i] = (float)(1.0 + 1.5 * fraction);
        }

        return weights;
    }

    private static bool Beats(double[] score, int kept, Best than)
    {
        var len = Math.Min(score.Length, than.Score.Length);
        for (var i = 0; i < len; i++)
        {
            var eps = Math.Max(1.0, Math.Abs(than.Score[i]) * 0.001);
            if (score[i] > than.Score[i] + eps)
                return true;
            if (score[i] < than.Score[i] - eps)
                return false;
        }

        return kept > than.Kept;
    }

    private static float SoftPenalty(PlacementRequest req, int[] zoneByUnit)
    {
        if (req.SoftLinePenaltyPct <= 0)
            return 0;
        var penalty = 0f;
        for (var i = 0; i < zoneByUnit.Length; i++)
        {
            var zone = zoneByUnit[i];
            if (zone < 0)
                continue;
            var row = zone / req.Cols;
            if (row != PreferredRow(req.Own[i]))
                penalty += req.SoftLinePenaltyPct / 100f * Combat.StrengthOf(req.Own[i]);
        }

        return penalty;
    }

    private static int KeptCount(PlacementRequest req, int[] zoneByUnit)
    {
        if (req.PlacedZoneByUnit == null)
            return 0;
        var kept = 0;
        for (var i = 0; i < zoneByUnit.Length && i < req.PlacedZoneByUnit.Length; i++)
            if (zoneByUnit[i] >= 0 && zoneByUnit[i] == req.PlacedZoneByUnit[i])
                kept++;
        return kept;
    }

    // Defender rule (hard constraint): a board with anything placed in the back row but
    // nothing placed in the front row leaves the back row indefended - enemies target
    // front-first, so with no front presence they simply shoot the back row directly.
    // Callers only reject on this when a front-capable squad exists in the fielded set:
    // an all-ranged stock has no defender to field and must still be usable alone.
    private static bool BackWithoutFront(int[] zoneByUnit, int cols)
    {
        var hasBack = false;
        var hasFront = false;
        foreach (var zone in zoneByUnit)
        {
            if (zone < 0)
                continue;
            if (zone / cols == Combat.BackRow)
                hasBack = true;
            else if (zone / cols == Combat.FrontRow)
                hasFront = true;
        }

        return hasBack && !hasFront;
    }

    private static Evaluation EvaluateBoard(PlacementRequest req, int[] zoneByUnit) =>
        Combat.Evaluate(req.Own, req.Enemy, zoneByUnit, req.Cols, req.Constants, req.Rounds, req.CapDealt, req.LossWeights);

    // Cheap stand-in for the exhaustive placement, used to rank stock splits before the exact
    // search: strongest squads first, each in its preferred row, one evaluation. The exact
    // search is reserved for the few candidates this likes best.
    private static int[] GreedyZones(SquadState[] squads, int rows, int cols, int blockedZone)
    {
        var zones = new int[squads.Length];
        Array.Fill(zones, -1);
        var taken = new bool[rows * cols];
        if (blockedZone >= 0 && blockedZone < taken.Length)
            taken[blockedZone] = true;
        var order = new int[squads.Length];
        for (var i = 0; i < order.Length; i++)
            order[i] = i;
        for (var i = 1; i < order.Length; i++)
        {
            // Strongest first, insertion sort: no delegate and no allocation per candidate.
            var key = order[i];
            var strength = Combat.StrengthOf(squads[key]);
            var j = i - 1;
            while (j >= 0 && Combat.StrengthOf(squads[order[j]]) < strength)
            {
                order[j + 1] = order[j];
                j--;
            }

            order[j + 1] = key;
        }

        var frontSpills = 0;
        foreach (var i in order)
        {
            var pref = PreferredRow(squads[i]);
            for (var pass = 0; pass < 2; pass++)
            {
                var row = pass == 0 ? pref : rows - 1 - pref;
                if (row < 0 || row >= rows)
                    continue;
                // Mirror the exact solver: at most two supports spill into the front.
                if (pass == 1 && rows == 2 && row == Combat.FrontRow && IsSupport(squads[i].Troop) && frontSpills >= 2)
                    break;
                // Hard row discipline on the spill pass too: ranged-like troops never take a
                // front zone, plain melee never takes a back zone — they bench instead.
                if (pass == 1 && rows == 2 && IsRangedLike(squads[i].Troop) && !IsSupport(squads[i].Troop)
                    && row == Combat.FrontRow)
                    continue;
                if (pass == 1 && rows == 2 && !IsRangedLike(squads[i].Troop) && !IsSupport(squads[i].Troop)
                    && row == Combat.BackRow)
                    continue;
                var placed = false;
                for (var col = 0; col < cols; col++)
                {
                    var zone = row * cols + col;
                    if (taken[zone])
                        continue;
                    taken[zone] = true;
                    zones[i] = zone;
                    placed = true;
                    break;
                }

                if (placed)
                {
                    if (pass == 1 && rows == 2 && row == Combat.FrontRow && IsSupport(squads[i].Troop))
                        frontSpills++;
                    break;
                }
            }
        }

        // Defender rule: pass 0 already fronts every front-preferred squad it can, so this
        // only fires in odd corners (e.g. the one free front zone was blocked). Move the
        // strongest benched front-capable squad (front-preferred, or a support) up front.
        if (rows == 2 && BackWithoutFront(zones, cols))
        {
            var defender = -1;
            var defenderStrength = -1f;
            for (var i = 0; i < squads.Length; i++)
            {
                if (zones[i] >= 0)
                    continue;
                if (PreferredRow(squads[i]) != Combat.FrontRow && !IsSupport(squads[i].Troop))
                    continue;
                var strength = Combat.StrengthOf(squads[i]);
                if (strength > defenderStrength)
                {
                    defenderStrength = strength;
                    defender = i;
                }
            }

            if (defender >= 0)
                for (var col = 0; col < cols; col++)
                {
                    var zone = Combat.FrontRow * cols + col;
                    if (taken[zone])
                        continue;
                    taken[zone] = true;
                    zones[defender] = zone;
                    break;
                }
        }

        return zones;
    }

    private static long FieldedPower(SquadState[] squads)
    {
        long power = 0;
        foreach (var s in squads)
            power += (long)s.Troop.Power * s.Count;
        return power;
    }

    // Gate power counts only squads that actually place (zone >= 0): benched bodies do
    // not help meet the required-power gate or the enemy margin.
    private static long FieldedPowerPlaced(SquadState[] squads, int[] zones)
    {
        long power = 0;
        for (var i = 0; i < squads.Length && i < zones.Length; i++)
            if (zones[i] >= 0)
                power += (long)squads[i].Troop.Power * squads[i].Count;
        return power;
    }

    // Tie-break appended after the primary tuple, in BOTH paths (planner proxy/exact and
    // battle Consider/LocalImprove): when the fight is saturated (a wipe at no loss, which
    // happens whenever the fielded force overwhelms the enemy inside the search rounds)
    // the primary scores tie exactly, and this strips unneeded troops - fewest placed
    // troops wins. Counts cover PLACED squads only (zones[i] >= 0): benched bodies must
    // not win ties on phantom power/troops.
    private static double[] AppendTieBreak(double[] score, SquadState[] squads, int[] zones)
    {
        long troops = 0;
        for (var i = 0; i < squads.Length && i < zones.Length; i++)
            if (zones[i] >= 0)
                troops += squads[i].Count;
        // Scaled x100 like the other count components: unscaled, a 1-troop difference (1.0)
        // never clears Beats' eps floor (>= 1) and the bench decision never fires.
        return [.. score, -(double)troops * 100];
    }

    // Power gates, prepended to every planner score, in order: meet the mission's required
    // power (the hard attack gate), climb toward it, then reach a winning margin over the
    // enemy (125% of enemy power — merely matching it was annihilated in the simplified
    // away-from-camera sim even at 92%), then climb toward that. Both capped components go
    // flat once their tier is met, so above the margin the hybrid score alone decides. With
    // neither requirement nor enemy power known the objective score passes through unchanged.
    private static double[] WithPowerGate(double[] objectiveScore, long fieldedPower, int requiredPower, long enemyPower)
    {
        if (requiredPower <= 0 && enemyPower <= 0)
            return objectiveScore;
        var margin = enemyPower * 5 / 4;
        var gated = new double[objectiveScore.Length + 4];
        gated[0] = requiredPower > 0 && fieldedPower >= requiredPower ? 1 : 0;
        gated[1] = requiredPower > 0 ? Math.Min(fieldedPower, requiredPower) : 0;
        gated[2] = margin > 0 && fieldedPower >= margin ? 1 : 0;
        gated[3] = margin > 0 ? Math.Min(fieldedPower, margin) : 0;
        Array.Copy(objectiveScore, 0, gated, 4, objectiveScore.Length);
        return gated;
    }

    private static double[] ProxyScore(SquadState[] squads, SquadState[] enemy, int rows, int cols,
        int blockedZone, CombatConstants constants, int rounds, bool capDealt, float lossWeight, float enemyTotalStrength,
        float softLinePenaltyPct, int requiredPower, long enemyPower, IReadOnlyDictionary<int, int> stockTotals)
    {
        var zones = GreedyZones(squads, rows, cols, blockedZone);
        // Same scarcity weights as the exact path: scoring the proxy unweighted ranked
        // neighbours differently (up to 2.5x on scarce types) from the confirmation scores.
        var metrics = Combat.Evaluate(squads, enemy, zones, cols, constants, Math.Min(rounds, 2), capDealt,
            ComputeLossWeights(squads, stockTotals));
        var penalty = 0f;
        if (softLinePenaltyPct > 0)
            for (var i = 0; i < squads.Length; i++)
                if (zones[i] >= 0 && zones[i] / cols != PreferredRow(squads[i]))
                    penalty += softLinePenaltyPct / 100f * Combat.StrengthOf(squads[i]);
        var objectiveScore = AppendTieBreak(
            ScoreTuple(metrics, penalty, lossWeight, enemyTotalStrength), squads, zones);
        return WithPowerGate(objectiveScore, FieldedPowerPlaced(squads, zones), requiredPower, enemyPower);
    }

    // Same ordering as Beats, without building a Best object per comparison. When the
    // scores carry power gates (planner path), the first four components are integers/
    // booleans and MUST compare exactly: with eps >= 1 the 0/1 gate flags near the
    // crossing compared as ties, and the hill-climb could stop 1 power short of the
    // hard required-power gate.
    private static int CompareScore(double[] a, double[] b, bool gates = false)
    {
        var len = Math.Min(a.Length, b.Length);
        for (var i = 0; i < len; i++)
        {
            var eps = gates && i < 4 ? 0.0 : Math.Max(1.0, Math.Abs(b[i]) * 0.001);
            if (a[i] > b[i] + eps)
                return 1;
            if (a[i] < b[i] - eps)
                return -1;
        }

        return 0;
    }

    public static PlanCandidate SolvePlacement(PlacementRequest req)
    {
        if (req.Own.Length > 30 || req.Rows < 2 || req.Cols < 1)
        {
            var emptyZones = Enumerable.Repeat(-1, req.Own.Length).ToArray();
            var emptyMetrics = new Evaluation(0, 0, 0, 0, 0, [], [], req.Rounds + 1, 0, 0);
            return new PlanCandidate(emptyZones, [], emptyMetrics, 0, []);
        }

        var zones = new List<int>();
        for (var row = req.Rows - 1; row >= 0; row--)
            for (var col = 0; col < req.Cols; col++)
            {
                var zone = row * req.Cols + col;
                if (zone != req.BlockedZone)
                    zones.Add(zone);
            }

        var enemyTotalStrength = req.Enemy.Sum(Combat.StrengthOf);
        var best = new Best { Score = [-1e18, -1e18, -1e18, -1e18, -1e18] };
        var board = new int[req.Own.Length];
        Array.Fill(board, -1);
        // Row preference and front-spill eligibility, computed once: Arrange is the hot loop.
        // Only the two strongest supports may spill into the front row — with every support
        // eligible, the leaf count explodes combinatorially (measured x209 worst bound).
        var prefRow = new int[req.Own.Length];
        var spillOk = new bool[req.Own.Length];
        for (var i = 0; i < req.Own.Length; i++)
            prefRow[i] = PreferredRow(req.Own[i]);
        var spillLeft = 2;
        foreach (var i in req.Own.Select((u, idx) => idx).Where(i => IsSupport(req.Own[i].Troop))
                     .OrderByDescending(i => Combat.StrengthOf(req.Own[i])))
        {
            if (spillLeft-- <= 0)
                break;
            spillOk[i] = true;
        }

        // Defender rule applies only when this fielded set actually contains a squad that
        // could stand in front (front-preferred, or a spill-eligible support).
        var frontCapableExists = req.Rows == 2
            && req.Own.Where((u, i) => prefRow[i] == Combat.FrontRow || spillOk[i]).Any();

        var spare = new int[req.Rows];
        foreach (var zone in zones)
            spare[zone / req.Cols]++;
        for (var i = 0; i < req.Own.Length; i++)
            spare[prefRow[i]]--;
        // +1 voluntary bench per row: the exhaustive pass (not just local search) may bench
        // one squad per row on merit instead of being forced to deploy every preferred unit.
        for (var r = 0; r < spare.Length; r++)
            spare[r] = Math.Max(0, spare[r] + 1);

        List<int[]>? history = req.RecordHistory ? [] : null;
        void Consider(int[] candidate)
        {
            if (frontCapableExists && BackWithoutFront(candidate, req.Cols))
                return;
            var metrics = EvaluateBoard(req, candidate);
            var penalty = SoftPenalty(req, candidate);
            var kept = KeptCount(req, candidate);
            var score = AppendTieBreak(
                ScoreTuple(metrics, penalty, req.LossWeight, enemyTotalStrength), req.Own, candidate);
            if (Beats(score, kept, best))
            {
                best.Score = score;
                best.Kept = kept;
                best.ZoneByUnit = (int[])candidate.Clone();
                best.Metrics = metrics;
                best.Penalty = penalty;
                history?.Add((int[])candidate.Clone());
            }
        }

        void Arrange(int position, int used)
        {
            req.Token.ThrowIfCancellationRequested();
            if (position == zones.Count)
            {
                Consider(board);
                return;
            }

            var zone = zones[position];
            var row = zone / req.Cols;
            for (var i = 0; i < req.Own.Length; i++)
            {
                if ((used & (1 << i)) != 0)
                    continue;
                // The two strongest supports may spill into the front row when the back row is
                // full; the line-break penalty in the score keeps that the exception.
                if (prefRow[i] != row && !(prefRow[i] == Combat.BackRow && row == Combat.FrontRow && spillOk[i]))
                    continue;
                // Identical squads are interchangeable, so only the lowest still-free index may
                // take this spot. That enumerates each distinct arrangement once: stock splits
                // produce several equal squads, which otherwise multiply the leaf count.
                var twin = false;
                for (var j = 0; j < i; j++)
                {
                    if ((used & (1 << j)) != 0)
                        continue;
                    if (req.Own[j].Troop.Key == req.Own[i].Troop.Key && req.Own[j].Count == req.Own[i].Count)
                    {
                        twin = true;
                        break;
                    }
                }

                if (twin)
                    continue;
                board[i] = zone;
                Arrange(position + 1, used | (1 << i));
                board[i] = -1;
            }

            if (spare[row] > 0)
            {
                spare[row]--;
                Arrange(position + 1, used);
                spare[row]++;
            }
        }

        Arrange(0, 0);

        if (req.LocalSoft)
            LocalImprove(req, best, enemyTotalStrength, history);

        var benched = new List<int>();
        for (var i = 0; i < req.Own.Length; i++)
            if (best.ZoneByUnit[i] < 0)
                benched.Add(req.Own[i].Slot);
        int[][]? frames = null;
        if (history != null && history.Count > 0)
        {
            // Decimate long searches to <= 240 replay frames (keep first and last).
            if (history.Count <= 240)
                frames = history.ToArray();
            else
            {
                var stride = (history.Count + 239) / 240;
                var picked = new List<int[]>();
                for (var i = 0; i < history.Count; i += stride)
                    picked.Add(history[i]);
                if (!ReferenceEquals(picked[^1], history[^1]))
                    picked.Add(history[^1]);
                frames = picked.ToArray();
            }
        }

        return new PlanCandidate(best.ZoneByUnit, best.Metrics.Rows, best.Metrics, best.Penalty, benched.ToArray(), frames);
    }

    private static void LocalImprove(PlacementRequest req, Best best, float enemyTotalStrength, List<int[]>? history = null)
    {
        // Hard row discipline, matching Arrange: ranged-like troops never stand in the front
        // row (the Minimise Losses search was sacrificing cheap Sharpshooters as blockers for
        // a weighted-loss gain the real battle punishes), plain melee never hides in back.
        // Supports may spill front only among the two strongest, as in Arrange.
        var spillOkLocal = new bool[req.Own.Length];
        var spillLeft = 2;
        foreach (var i in req.Own.Select((u, idx) => idx).Where(i => IsSupport(req.Own[i].Troop))
                     .OrderByDescending(i => Combat.StrengthOf(req.Own[i])))
        {
            if (spillLeft-- <= 0)
                break;
            spillOkLocal[i] = true;
        }

        var frontCapableLocal = req.Rows == 2
            && req.Own.Where((u, i) => PreferredRow(u) == Combat.FrontRow || spillOkLocal[i]).Any();

        bool RowOk(int idx, int zone)
        {
            if (req.Rows != 2 || zone < 0)
                return true;
            var front = zone / req.Cols == Combat.FrontRow;
            var supp = IsSupport(req.Own[idx].Troop);
            var rangedLike = IsRangedLike(req.Own[idx].Troop);
            return front ? (supp ? spillOkLocal[idx] : !rangedLike) : (rangedLike || supp);
        }

        var allZones = Enumerable.Range(0, req.Rows * req.Cols).Where(z => z != req.BlockedZone).ToArray();
        var current = (int[])best.ZoneByUnit.Clone();
        for (var iter = 0; iter < 25; iter++)
        {
            req.Token.ThrowIfCancellationRequested();
            int[]? bestNeighbour = null;
            double[]? bestScore = null;
            var bestKept = 0;
            Evaluation? bestMetrics = null;
            var bestPenalty = 0f;

            void Try(int[] candidate)
            {
                for (var i = 0; i < candidate.Length; i++)
                    if (!RowOk(i, candidate[i]))
                        return;
                if (frontCapableLocal && BackWithoutFront(candidate, req.Cols))
                    return;
                var metrics = EvaluateBoard(req, candidate);
                var penalty = SoftPenalty(req, candidate);
                var kept = KeptCount(req, candidate);
                var score = AppendTieBreak(
                    ScoreTuple(metrics, penalty, req.LossWeight, enemyTotalStrength), req.Own, candidate);
                var probe = new Best { Score = best.Score, Kept = best.Kept };
                var betterThanCurrent = bestNeighbour == null
                    ? Beats(score, kept, probe)
                    : Beats(score, kept, new Best { Score = bestScore!, Kept = bestKept });
                if (!betterThanCurrent)
                    return;
                bestNeighbour = (int[])candidate.Clone();
                bestScore = score;
                bestKept = kept;
                bestMetrics = metrics;
                bestPenalty = penalty;
            }

            var occupied = new HashSet<int>(current.Where(z => z >= 0));
            for (var i = 0; i < current.Length; i++)
            {
                if (current[i] >= 0)
                {
                    var bench = (int[])current.Clone();
                    bench[i] = -1;
                    Try(bench);
                    foreach (var zone in allZones)
                    {
                        if (occupied.Contains(zone))
                            continue;
                        var move = (int[])current.Clone();
                        move[i] = zone;
                        Try(move);
                    }

                    for (var j = i + 1; j < current.Length; j++)
                    {
                        if (current[j] < 0)
                            continue;
                        var swap = (int[])current.Clone();
                        (swap[i], swap[j]) = (swap[j], swap[i]);
                        Try(swap);
                    }
                }
                else
                {
                    foreach (var zone in allZones)
                    {
                        if (occupied.Contains(zone))
                            continue;
                        var deploy = (int[])current.Clone();
                        deploy[i] = zone;
                        Try(deploy);
                    }
                }
            }

            if (bestNeighbour == null)
                break;
            current = bestNeighbour;
            best.Score = bestScore!;
            best.Kept = bestKept;
            best.ZoneByUnit = (int[])bestNeighbour.Clone();
            best.Metrics = bestMetrics!;
            best.Penalty = bestPenalty;
            history?.Add((int[])best.ZoneByUnit.Clone());
        }
    }

    /// <summary>
    /// Chooses which squads to field from total stock (army + reserves) against an enemy.
    /// Hill-climb over per-type squad counts, scored by hard-line placement under the hybrid objective.
    /// With deepBudgetMs &gt; 0 the hill-climb result seeds a time-boxed deep search: batches of
    /// split candidates (systematic neighbours, mutations of the incumbent/elites, random
    /// restarts) are proxy-screened in parallel, the best few per batch are exact-confirmed,
    /// and progress (best exact squads so far) is published via <paramref name="progress"/>.
    /// deepBudgetMs &lt;= 0 keeps the old fast behaviour exactly.
    /// </summary>
    public static SquadState[] ChooseStock(
        SquadState[] stock,
        SquadState[] enemy,
        bool siege,
        int rows,
        int cols,
        int blockedZone,
        CombatConstants constants,
        int rounds,
        bool capDealt,
        float lossWeight,
        CancellationToken token,
        float softLinePenaltyPct = 30,
        int requiredPower = 0,
        int deepBudgetMs = 0,
        Action<PlannerProgress>? progress = null)
    {
        var stopwatch = Stopwatch.StartNew();
        if (rows < 2 || cols < 1 || stock.Length == 0)
            return [];
        var capacity = new int[rows];
        for (var r = 0; r < rows; r++)
            capacity[r] = cols;
        // Blocked zone (incl. the siege lane, passed as blockedZone by the caller) reduces its row.
        if (blockedZone >= 0 && blockedZone / cols < rows)
            capacity[blockedZone / cols] = Math.Max(0, capacity[blockedZone / cols] - 1);

        SquadState[] Split(int[] parts)
        {
            var squads = new List<SquadState>();
            for (var i = 0; i < stock.Length; i++)
            {
                for (var part = 0; part < parts[i]; part++)
                {
                    var count = stock[i].Count / parts[i] + (part < stock[i].Count % parts[i] ? 1 : 0);
                    squads.Add(new SquadState(stock[i].Troop, count, -1, -1, -1));
                }
            }

            return squads.ToArray();
        }

        var stockTotals = new Dictionary<int, int>();
        foreach (var s in stock)
            stockTotals[s.Troop.Key] = stockTotals.GetValueOrDefault(s.Troop.Key) + s.Count;
        var enemyTotalStrength = enemy.Sum(Combat.StrengthOf);
        var enemyPower = FieldedPower(enemy);
        var enemySig = string.Join(";", enemy.Select(e => $"{e.Troop.Key},{e.Count},{e.Row},{e.Col}"));
        var stockSig = string.Join(",", stockTotals.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}:{kv.Value}"))
            + $"|k{constants.Effective}/{constants.Sturdy}/{constants.Intangible}/{constants.BlocksRanged}";

        var scoreCache = new ConcurrentDictionary<string, (double[] Score, SquadState[] Squads)>();

        (double[] Score, SquadState[] Squads) ScoreParts(int[] parts) =>
            scoreCache.GetOrAdd(string.Join(",", parts), _ => ScorePartsUncached(parts));

        (double[] Score, SquadState[] Squads) ScorePartsUncached(int[] parts)
        {
            var squads = Split(parts);
            if (squads.Length == 0)
                return ([-1e18, 0], squads);
            var weights = ComputeLossWeights(squads, stockTotals);
            var cacheKey = $"{string.Join(",", parts)}|{enemySig}|{rows}x{cols}|b{blockedZone}|r{rounds}|c{capDealt}|w{lossWeight}|p{softLinePenaltyPct}|req{requiredPower}|{stockSig}";
            if (PlansCache.Count > 1024)
                PlansCache.Clear();
            var plans = PlansCache.GetOrAdd(cacheKey, _ => SolvePlacement(new PlacementRequest(squads, enemy, blockedZone, rows, cols, constants, rounds, capDealt, softLinePenaltyPct, lossWeight, null, LocalSoft: false, LossWeights: weights, Token: token)));
            var plan = plans;
            var penalty = SoftPenalty(new PlacementRequest(squads, enemy, blockedZone, rows, cols, constants, rounds, capDealt, softLinePenaltyPct, lossWeight, null), plan.ZoneByUnit);
            var objectiveScore = AppendTieBreak(
                ScoreTuple(plan.Metrics, penalty, lossWeight, enemyTotalStrength), squads, plan.ZoneByUnit);
            return (WithPowerGate(objectiveScore, FieldedPowerPlaced(squads, plan.ZoneByUnit), requiredPower, enemyPower), squads);
        }

        // Defender rule (planner level): a split that fields anything behind the front row
        // must also field a front-row squad - a front-preferred part, or back-row overflow
        // that spills a support into the front. Only when the stock has a front-preferred
        // type at all: an all-ranged/support stock has no defender to field.
        var stockHasFrontPref = stock.Any(s => s.Count > 0 && PreferredRow(s) == Combat.FrontRow);

        bool Fits(int[] parts)
        {
            var used = new int[rows];
            var total = 0;
            var supportBack = 0;
            var capacityTotal = 0;
            for (var r = 0; r < rows; r++)
                capacityTotal += capacity[r];
            for (var i = 0; i < stock.Length; i++)
            {
                if (parts[i] > stock[i].Count)
                    return false;
                var pref = PreferredRow(stock[i]);
                used[pref] += parts[i];
                total += parts[i];
                if (pref == Combat.BackRow && IsSupport(stock[i].Troop))
                    supportBack += parts[i];
            }

            if (total > capacityTotal)
                return false;
            // Back-row overflow may spill into the front only up to the number of back-row
            // support parts, capped at 2 — Arrange only ever spills the two strongest
            // supports, so crediting more here let the gates pass with bodies that would
            // actually bench. Ranged overflow would just be benched, so it does not fit.
            if (used[Combat.BackRow] - capacity[Combat.BackRow] > Math.Min(2, supportBack))
                return false;
            for (var r = 0; r < rows; r++)
            {
                if (r != Combat.BackRow && used[r] > capacity[r])
                    return false;
            }

            if (rows == 2 && stockHasFrontPref && used[Combat.BackRow] > 0 && used[Combat.FrontRow] == 0)
            {
                var spill = used[Combat.BackRow] - capacity[Combat.BackRow];
                if (spill <= 0)
                    return false;
            }

            return true;
        }

        var parts0 = new int[stock.Length];
        foreach (var i in stock.Select((s, idx) => idx).OrderByDescending(i => (long)stock[i].Count * stock[i].Troop.Power))
        {
            var row = PreferredRow(stock[i]);
            if (parts0.Where((p, idx) => PreferredRow(stock[idx]) == row).Sum() < capacity[row])
                parts0[i] = 1;
        }

        var current = ScoreParts(parts0);
        var currentParts = parts0;
        for (var round = 0; round < 8; round++)
        {
            token.ThrowIfCancellationRequested();
            var neighbours = new List<int[]>();
            for (var add = -1; add < stock.Length; add++)
            {
                for (var drop = -1; drop < stock.Length; drop++)
                {
                    if (drop == add || (add < 0 && drop < 0))
                        continue;
                    var candidate = (int[])currentParts.Clone();
                    if (add >= 0)
                    {
                        if (candidate[add] >= stock[add].Count)
                            continue;
                        candidate[add]++;
                    }

                    if (drop >= 0)
                    {
                        if (candidate[drop] <= 0)
                            continue;
                        candidate[drop]--;
                    }

                    if (Fits(candidate))
                        neighbours.Add(candidate);
                }
            }

            // Rank with the proxy, then confirm only the few it likes best with the exact
            // placement. Scoring every neighbour exactly is what made this take seconds.
            var proxy = new (double[] Score, int Index)[neighbours.Count];
            var parOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2)),
                CancellationToken = token,
            };
            Parallel.For(0, neighbours.Count, parOpts, i =>
            {
                var squads = Split(neighbours[i]);
                proxy[i] = (squads.Length == 0
                    ? new[] { -1e18, 0.0 }
                    : ProxyScore(squads, enemy, rows, cols, blockedZone, constants, rounds, capDealt, lossWeight, enemyTotalStrength, softLinePenaltyPct, requiredPower, enemyPower, stockTotals),
                    i);
            });
            var gated = requiredPower > 0 || enemyPower > 0;
            // Proxy ordering is score-only (unstable sort on ties is pre-existing; the
            // exact-confirm gate governs acceptance). Deterministic fallbacks were tried
            // and removed in Phase 2 review: generation-order and fewer-troops tie-breaks
            // both ranked keep-scarce swaps into the confirm cut and stalled the climb.
            Array.Sort(proxy, (a, b) => CompareScore(b.Score, a.Score, gated));

            (double[] Score, SquadState[] Squads)? bestNeighbour = null;
            int[]? bestParts = null;
            var confirmed = 0;
            foreach (var (_, index) in proxy)
            {
                if (confirmed >= 2)
                    break;
                confirmed++;
                var exact = ScoreParts(neighbours[index]);
                if (bestNeighbour == null || CompareScore(exact.Score, bestNeighbour.Value.Score, gated) > 0)
                {
                    bestNeighbour = exact;
                    bestParts = neighbours[index];
                }
            }

            if (bestNeighbour == null || CompareScore(bestNeighbour.Value.Score, current.Score, gated) <= 0)
                break;
            current = bestNeighbour.Value;
            currentParts = bestParts!;
        }

        if (deepBudgetMs > 0)
        {
            // Deep phase: the hill-climb incumbent seeds a time-boxed search. Candidates are
            // proxy-screened in parallel batches; only the best few per batch (plus the best
            // pool overall at the end) pay for the exact placement solve, so thousands of
            // splits can be looked at in the budget. The incumbent is only ever replaced by an
            // EXACT score that beats it (or ties it with fewer returned troops - see ConfirmTop),
            // so deep search can never return a worse plan than the fast search - it can only
            // find splits the +-1 hill-climb (and its top-2 confirm cut) stalled on. Seeded RNG:
            // generation order is deterministic; how many batches
            // fit in the budget is not, and no result depends on an exact batch count.
            token.ThrowIfCancellationRequested();
            var rng = new Random(20261215);
            var gatedDeep = requiredPower > 0 || enemyPower > 0;
            var exactDone = new HashSet<string> { string.Join(",", currentParts) };
            var seenParts = new HashSet<string>(exactDone);
            var elites = new List<(double[] Score, int[] Parts)>();
            var candidates = 0;
            var exactConfirmed = 0;
            var currentTroops = current.Squads.Sum(s => s.Count);

            void Publish(bool isFinal) => progress?.Invoke(
                new PlannerProgress(current.Squads, candidates, exactConfirmed, stopwatch.ElapsedMilliseconds, isFinal));

            int[] Mutate(int[] from)
            {
                var candidate = (int[])from.Clone();
                var edits = 1 + rng.Next(4);
                for (var e = 0; e < edits; e++)
                {
                    var i = rng.Next(stock.Length);
                    switch (rng.Next(4))
                    {
                        case 0:
                            candidate[i] = 0;
                            break;
                        case 1:
                            candidate[i] = Math.Min(stock[i].Count, candidate[i] + 1 + rng.Next(2));
                            break;
                        case 2:
                            candidate[i] = Math.Max(0, candidate[i] - 1 - rng.Next(2));
                            break;
                        default:
                            candidate[i] = rng.Next(Math.Min(stock[i].Count, 4) + 1);
                            break;
                    }
                }

                return candidate;
            }

            int[] RandomRestartParts()
            {
                var parts = new int[stock.Length];
                var used = new int[rows];
                // Random order keys: stronger types still tend to be considered, capacity rules.
                var order = Enumerable.Range(0, stock.Length)
                    .OrderByDescending(i => (long)stock[i].Count * stock[i].Troop.Power * (1 + rng.Next(3)))
                    .ToArray();
                foreach (var i in order)
                {
                    if (rng.Next(3) == 0)
                        continue;
                    var pref = PreferredRow(stock[i]);
                    var room = capacity[pref] - used[pref];
                    var want = Math.Min(Math.Min(stock[i].Count, room), 1 + rng.Next(3));
                    if (want <= 0)
                        continue;
                    parts[i] = want;
                    used[pref] += want;
                }

                return parts;
            }

            List<int[]> SystematicNeighbours(int[] from)
            {
                var list = new List<int[]>();
                void AddCandidate(int[] candidate)
                {
                    if (Fits(candidate))
                        list.Add(candidate);
                }

                for (var i = 0; i < stock.Length; i++)
                {
                    foreach (var value in new[] { 0, 1, from[i] + 1, from[i] - 1, from[i] + 2, from[i] - 2 })
                    {
                        var candidate = (int[])from.Clone();
                        candidate[i] = Math.Clamp(value, 0, stock[i].Count);
                        AddCandidate(candidate);
                    }

                    for (var j = i + 1; j < stock.Length; j++)
                    {
                        var dropBoth = (int[])from.Clone();
                        dropBoth[i] = 0;
                        dropBoth[j] = 0;
                        AddCandidate(dropBoth);
                        var shiftDown = (int[])from.Clone();
                        if (shiftDown[j] > 0)
                        {
                            shiftDown[i]++;
                            shiftDown[j]--;
                            AddCandidate(shiftDown);
                        }

                        var shiftUp = (int[])from.Clone();
                        if (shiftUp[i] > 0)
                        {
                            shiftUp[i]--;
                            shiftUp[j]++;
                            AddCandidate(shiftUp);
                        }
                    }
                }

                return list;
            }

            void ConfirmTop(List<(double[] Score, int[] Parts)> ranked, int maxConfirm)
            {
                var confirmedHere = 0;
                foreach (var (_, parts) in ranked)
                {
                    if (confirmedHere >= maxConfirm)
                        break;
                    token.ThrowIfCancellationRequested();
                    if (!exactDone.Add(string.Join(",", parts)))
                        continue;
                    confirmedHere++;
                    exactConfirmed++;
                    var exact = ScoreParts(parts);
                    // Tie-break beyond the exact score: on a saturated fight the placement
                    // benches unneeded squads, so a 2-squad split and the 1-squad split inside
                    // it score IDENTICALLY (same placed troops). The returned list is what the
                    // user is told to move, though - prefer fewer returned troops on an exact
                    // tie, even though the objective cannot tell them apart.
                    var exactTroops = exact.Squads.Sum(s => s.Count);
                    var cmp = CompareScore(exact.Score, current.Score, gatedDeep);
                    if (cmp > 0 || (cmp == 0 && exactTroops < currentTroops))
                    {
                        current = exact;
                        currentParts = (int[])parts.Clone();
                        currentTroops = exactTroops;
                    }
                }
            }

            Publish(false);
            var batchIndex = 0;
            while (stopwatch.ElapsedMilliseconds < deepBudgetMs)
            {
                token.ThrowIfCancellationRequested();
                var batch = new List<int[]>();
                if (batchIndex == 0)
                {
                    foreach (var candidate in SystematicNeighbours(currentParts))
                        if (seenParts.Add(string.Join(",", candidate)))
                            batch.Add(candidate);
                }
                else
                {
                    var attempts = 0;
                    while (batch.Count < 250 && attempts++ < 750)
                    {
                        var roll = rng.NextDouble();
                        int[] candidate;
                        if (roll < 0.55)
                            candidate = Mutate(currentParts);
                        else if (roll < 0.8 && elites.Count > 0)
                            candidate = Mutate(elites[rng.Next(elites.Count)].Parts);
                        else
                            candidate = RandomRestartParts();
                        if (Fits(candidate) && seenParts.Add(string.Join(",", candidate)))
                            batch.Add(candidate);
                    }
                }

                if (batch.Count == 0)
                    break; // every legal split has been screened: stop early, budget or not
                var parOptsDeep = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2)),
                    CancellationToken = token,
                };
                var scored = new (double[] Score, int[] Parts)[batch.Count];
                Parallel.For(0, batch.Count, parOptsDeep, i =>
                {
                    var squads = Split(batch[i]);
                    scored[i] = (squads.Length == 0
                        ? new[] { -1e18, 0.0 }
                        : ProxyScore(squads, enemy, rows, cols, blockedZone, constants, rounds, capDealt, lossWeight, enemyTotalStrength, softLinePenaltyPct, requiredPower, enemyPower, stockTotals),
                        batch[i]);
                });
                candidates += batch.Count;
                var ranked = scored
                    .OrderByDescending(x => x.Score, Comparer<double[]>.Create((a, b) => CompareScore(a, b, gatedDeep)))
                    .Select(x => (x.Score, x.Parts))
                    .ToList();
                // Keep the best proxy candidates overall as mutation parents for later batches.
                var eliteKeys = new HashSet<string>(elites.Select(e => string.Join(",", e.Parts)));
                foreach (var entry in ranked.Take(10))
                    if (eliteKeys.Add(string.Join(",", entry.Parts)))
                        elites.Add(entry);
                elites.Sort((a, b) => CompareScore(b.Score, a.Score, gatedDeep));
                if (elites.Count > 16)
                    elites.RemoveRange(16, elites.Count - 16);
                ConfirmTop(ranked, 6);
                Publish(false);
                batchIndex++;
            }

            // Final exact check of the best pool the proxy liked and no batch got to confirm.
            ConfirmTop(elites, 8);
            Publish(true);
        }

        return current.Squads;
    }

    /// <summary>
    /// Assigns chosen squads to army slots: exact troop+count matches keep their slot (previous
    /// assignment preferred), then line discipline (melee top/front slots, ranged bottom/back),
    /// then any free slot. Slot layout: row 0 (slots 0..cols-1) is the front line.
    /// </summary>
    public static int[] AssignSlots(SquadState[] chosen, SquadState[] currentArmy, int armySlots, int cols, int[]? previous = null)
    {
        var slots = Enumerable.Repeat(-1, chosen.Length).ToArray();
        var taken = new bool[armySlots];

        void Take(int i, int slot)
        {
            slots[i] = slot;
            taken[slot] = true;
        }

        bool Free(int slot) => slot >= 0 && slot < armySlots && !taken[slot];

        // Only the two strongest supports may ever spill into front slots (mirrors the
        // placement solver's cap) - gated by identity, not by arrival order.
        var topSupports = new HashSet<int>(chosen
            .Select((s, i) => (s, i))
            .Where(x => IsSupport(x.s.Troop))
            .OrderByDescending(x => Combat.StrengthOf(x.s))
            .Take(2)
            .Select(x => x.i));

        // Exact matches currently in the army, previous assignment first among equals.
        foreach (var squad in currentArmy)
        {
            if (squad.Slot < 0 || !Free(squad.Slot))
                continue;
            var match = -1;
            for (var i = 0; i < chosen.Length; i++)
            {
                if (slots[i] >= 0 || chosen[i].Troop.Key != squad.Troop.Key || chosen[i].Count != squad.Count)
                    continue;
                // A support or ranged-like troop already sitting in a front army slot keeps it
                // only as a last resort: deferring here lets the preferred-row pass below
                // move it to the back (or bench it, for ranged-like troops).
                if ((IsSupport(chosen[i].Troop) || IsRangedLike(chosen[i].Troop)) && squad.Slot < cols)
                    continue;
                // Symmetric: a plain front-line troop sitting in a back slot also defers,
                // so the preferred-row pass can move it forward (or bench it).
                if (PreferredRow(chosen[i]) == Combat.FrontRow && !IsSupport(chosen[i].Troop) && squad.Slot >= cols)
                    continue;
                if (previous != null && i < previous.Length && previous[i] == squad.Slot)
                {
                    match = i;
                    break;
                }

                match = i;
            }

            if (match >= 0)
                Take(match, squad.Slot);
        }

        // Remaining: previous slot if still free, else first free slot in the preferred row, else any.
        for (var i = 0; i < chosen.Length; i++)
        {
            if (slots[i] >= 0)
                continue;
            var prevSlot = previous != null && i < previous.Length ? previous[i] : -1;
            if (previous != null && i < previous.Length && Free(prevSlot)
                && !((IsSupport(chosen[i].Troop) || IsRangedLike(chosen[i].Troop)) && prevSlot >= 0 && prevSlot < cols)
                && !(PreferredRow(chosen[i]) == Combat.FrontRow && !IsSupport(chosen[i].Troop) && prevSlot >= cols))
            {
                Take(i, prevSlot);
                continue;
            }

            var preferredRow = PreferredRow(chosen[i]) == Combat.FrontRow ? 0 : 1;
            var slot = -1;
            for (var s = preferredRow * cols; s < Math.Min(armySlots, (preferredRow + 1) * cols); s++)
                if (Free(s)) { slot = s; break; }
            if (slot < 0 && IsSupport(chosen[i].Troop) && topSupports.Contains(i))
            {
                // Fallback mirrors the sim's row discipline: only the two strongest supports
                // may spill into a front slot; ranged-like troops and plain melee bench
                // rather than break the line (plain melee previously took any free slot,
                // including back slots, in this branch).
                var frontSupports = 0;
                for (var j = 0; j < chosen.Length; j++)
                    if (slots[j] >= 0 && slots[j] < cols && IsSupport(chosen[j].Troop))
                        frontSupports++;
                if (frontSupports < 2)
                    for (var s = 0; s < Math.Min(armySlots, cols); s++)
                        if (Free(s))
                        {
                            slot = s;
                            break;
                        }
            }

            if (slot >= 0)
                Take(i, slot);
        }

        return slots;
    }
}
