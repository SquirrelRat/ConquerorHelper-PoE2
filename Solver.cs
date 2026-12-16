using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// Pure placement/planner search. No game types.
//
// Placement: exhaustive search over line-respecting boards (melee front / ranged back pools,
// benching allowed), then a local soft-line improvement pass (moves, swaps, bench/deploy) so a
// line-break can still win when the matchup gain beats the penalty. One pass tracks the best
// board for every objective, so switching objective per battle is a dictionary lookup.
//
// Planner (stock -> squads): hill-climb over how each stocked troop type is split into squads,
// scored by the placement solver in hard-line mode for speed. The final chosen squads are
// re-solved with soft lines by the caller.

namespace ConquerorHelper;

public sealed record PlanCandidate(
    string Objective,
    int[] ZoneByUnit,
    UnitRow[] Rows,
    Evaluation Metrics,
    float SoftPenaltyStrength,
    int[] BenchedSlots);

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
    CancellationToken Token = default);

public static class Solver
{
    // Our strategy names (not the old plugin's Surest win / Fewest losses):
    //   Steady     - wipe the enemy at a balanced trade (progress minus losses, troop-weighted).
    //   Safeguard  - wipe the enemy at minimum weighted troop cost.
    //   Overwhelm  - maximum damage/margin, troop count barely matters.
    //   Blitz      - fastest wipe (fewest rounds), then damage, then cost.
    //   Bodyguard  - wipe while minimising the worst single squad's loss %.
    public const string Steady = "Balanced";
    public const string Safeguard = "Minimise Losses";
    public const string Overwhelm = "Maximum Damage";
    public const string Blitz = "Fastest Kill";
    public const string Bodyguard = "Protect Squads";
    public static readonly string[] Objectives = [Steady, Safeguard, Overwhelm, Blitz, Bodyguard];

    // Placement results by (squads, enemy, search settings): switching objective re-uses the
    // same per-parts evaluations instead of re-solving from scratch.
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, PlanCandidate>> PlansCache = new();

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

    // Steady carries a kill-progress term (3x capped dealt): benching everyone scores 0 and
    // must never beat a plan that actually fights an even trade.
    private static double[] ScoreTuple(string objective, Evaluation m, float penaltyStrength, float lossWeight, float enemyTotalStrength)
    {
        var lostAdj = m.EffectiveLostStrength + penaltyStrength;
        // Wipe tier scaled far past the Beats tolerance (a bare 1.0 would tie with 0 at eps=1).
        // Round/troop/percent components are likewise scaled so sub-unit differences (1 round,
        // 0.01 troops, 1%) clear the epsilon floor instead of tying.
        var wipes = enemyTotalStrength > 0 && m.CappedDealt >= enemyTotalStrength * 0.999f ? 1e12 : 0.0;
        return objective switch
        {
            // Safeguard: wipes compete on weighted losses, then effective HP lost; non-wipes on damage.
            Safeguard => [wipes, wipes > 0 ? 0.0 : m.CappedDealt, -m.LostTroopsWeighted * 100, -lostAdj, m.CappedDealt],
            Overwhelm => [m.CappedDealt, m.CappedDealt - lostAdj, -m.LostTroopsWeighted * 100],
            Blitz => [-m.RoundsToWipe * 1000.0, m.CappedDealt, -m.LostTroopsWeighted * 100, -lostAdj],
            Bodyguard => [wipes, wipes > 0 ? -m.MaxLossPct * 100 : m.CappedDealt, -lostAdj, -m.LostTroopsWeighted * 100, m.CappedDealt],
            _ => [3.0 * m.CappedDealt - lostAdj - lossWeight * m.LostTroopsWeighted, -lostAdj], // Steady
        };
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

    // Objective-specific tie-breaks, appended after the primary tuple. When the fight is
    // saturated — a wipe at no loss under every objective, which happens whenever the fielded
    // force overwhelms the enemy inside the search rounds — the primary tuples tie exactly
    // and every strategy returns the seed plan unchanged. Cheapest-wipe objectives strip
    // unneeded troops on ties; Maximum Damage keeps everything and maximises raw damage.
    private static double[] AppendTieBreak(string objective, double[] score, Evaluation metrics, SquadState[] squads)
    {
        if (objective == Overwhelm)
            return [.. score, metrics.RawDealt, FieldedPower(squads)];
        long troops = 0;
        foreach (var s in squads)
            troops += s.Count;
        return [.. score, -(double)troops];
    }

    // Power gates, prepended to every planner score, in order: meet the mission's required
    // power (the hard attack gate), climb toward it, then reach a winning margin over the
    // enemy (125% of enemy power — merely matching it was annihilated in the simplified
    // away-from-camera sim even at 92%), then climb toward that. Both capped components go
    // flat once their tier is met, so above the margin the strategy alone decides. With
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

    private static double[] ProxyScore(string objective, SquadState[] squads, SquadState[] enemy, int rows, int cols,
        int blockedZone, CombatConstants constants, int rounds, bool capDealt, float lossWeight, float enemyTotalStrength,
        float softLinePenaltyPct, int requiredPower, long enemyPower)
    {
        var zones = GreedyZones(squads, rows, cols, blockedZone);
        var metrics = Combat.Evaluate(squads, enemy, zones, cols, constants, Math.Min(rounds, 2), capDealt);
        var penalty = 0f;
        if (softLinePenaltyPct > 0)
            for (var i = 0; i < squads.Length; i++)
                if (zones[i] >= 0 && zones[i] / cols != PreferredRow(squads[i]))
                    penalty += softLinePenaltyPct / 100f * Combat.StrengthOf(squads[i]);
        var objectiveScore = AppendTieBreak(objective,
            ScoreTuple(objective, metrics, penalty, lossWeight, enemyTotalStrength), metrics, squads);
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

    public static IReadOnlyDictionary<string, PlanCandidate> SolvePlacement(PlacementRequest req)
    {
        if (req.Own.Length > 30 || req.Rows < 2 || req.Cols < 1)
        {
            var emptyZones = Enumerable.Repeat(-1, req.Own.Length).ToArray();
            var emptyMetrics = new Evaluation(0, 0, 0, 0, 0, [], [], req.Rounds + 1, 0, 0);
            return Objectives.ToDictionary(o => o, o => new PlanCandidate(o, emptyZones, [], emptyMetrics, 0, []));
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
        var best = Objectives.ToDictionary(o => o, _ => new Best { Score = [-1e18, -1e18, -1e18, -1e18, -1e18] });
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

        var spare = new int[req.Rows];
        foreach (var zone in zones)
            spare[zone / req.Cols]++;
        for (var i = 0; i < req.Own.Length; i++)
            spare[prefRow[i]]--;
        // +1 voluntary bench per row: the exhaustive pass (not just local search) may bench
        // one squad per row on merit instead of being forced to deploy every preferred unit.
        for (var r = 0; r < spare.Length; r++)
            spare[r] = Math.Max(0, spare[r] + 1);

        void Consider(int[] candidate)
        {
            var metrics = EvaluateBoard(req, candidate);
            var penalty = SoftPenalty(req, candidate);
            var kept = KeptCount(req, candidate);
            foreach (var objective in Objectives)
            {
                var score = ScoreTuple(objective, metrics, penalty, req.LossWeight, enemyTotalStrength);
                var b = best[objective];
                if (Beats(score, kept, b))
                {
                    b.Score = score;
                    b.Kept = kept;
                    b.ZoneByUnit = (int[])candidate.Clone();
                    b.Metrics = metrics;
                    b.Penalty = penalty;
                }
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
            foreach (var objective in Objectives)
                LocalImprove(req, best[objective], objective, enemyTotalStrength);

        var result = new Dictionary<string, PlanCandidate>();
        foreach (var objective in Objectives)
        {
            var b = best[objective];
            var benched = new List<int>();
            for (var i = 0; i < req.Own.Length; i++)
                if (b.ZoneByUnit[i] < 0)
                    benched.Add(req.Own[i].Slot);
            result[objective] = new PlanCandidate(objective, b.ZoneByUnit, b.Metrics.Rows, b.Metrics, b.Penalty, benched.ToArray());
        }

        return result;
    }

    private static void LocalImprove(PlacementRequest req, Best best, string objective, float enemyTotalStrength)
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
                var metrics = EvaluateBoard(req, candidate);
                var penalty = SoftPenalty(req, candidate);
                var kept = KeptCount(req, candidate);
                var score = ScoreTuple(objective, metrics, penalty, req.LossWeight, enemyTotalStrength);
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
        }
    }

    /// <summary>
    /// Commander loadout advisor (v1 heuristic - no published loss formula exists yet):
    /// cheapest additional assignment from reserve stock to reach a target power for a
    /// commander's own slots. Prefers surplus types the player has NOT fielded in their own
    /// army, then highest Power per unit (fewest bodies at risk when the commander takes
    /// losses). Adding to a type already in the commander's slots costs no extra slot.
    /// Returns (troop key, count) suggestions in fill order; empty when the target is met.
    /// </summary>
    public static List<(int TroopKey, int Count)> SuggestCommanderLoadout(
        IReadOnlyList<SquadState> reserveStock,
        IReadOnlyCollection<int> fieldedTroopKeys,
        IReadOnlyCollection<int> commanderTroopKeys,
        long currentPower,
        long targetPower,
        int freeSlots)
    {
        var result = new List<(int TroopKey, int Count)>();
        if (targetPower <= currentPower)
            return result;
        var need = targetPower - currentPower;
        var need0 = need;
        var slotsLeft = Math.Max(0, freeSlots);
        var inCommander = new HashSet<int>(commanderTroopKeys);
        // Aggregate by troop first (duplicate reserve stacks of one type are one source).
        var byKey = new Dictionary<int, SquadState>();
        foreach (var s in reserveStock)
        {
            if (s.Count <= 0 || s.Troop.Power <= 0)
                continue;
            byKey[s.Troop.Key] = byKey.TryGetValue(s.Troop.Key, out var existing)
                ? existing with { Count = existing.Count + s.Count }
                : s;
        }

        // Tiers: types already in the commander's slots first (they cost no slot), then
        // surplus types, then fielded types. Within a tier, rank slot-consuming stacks by
        // DELIVERABLE power (capped at the need) so a scarce slot is never burned on a
        // tiny stack while a stack that could meet the need sits later in the list;
        // Power/unit breaks ties (fewest bodies at risk).
        foreach (var s in byKey.Values
            .OrderBy(s => inCommander.Contains(s.Troop.Key) ? 0 : fieldedTroopKeys.Contains(s.Troop.Key) ? 2 : 1)
            .ThenByDescending(s => Math.Min((long)s.Count * s.Troop.Power, need0))
            .ThenByDescending(s => s.Troop.Power))
        {
            if (need <= 0)
                break;
            var usesSlot = !inCommander.Contains(s.Troop.Key);
            if (usesSlot && slotsLeft <= 0)
                continue;
            var take = (int)Math.Min(s.Count, (need + s.Troop.Power - 1) / s.Troop.Power);
            if (usesSlot)
                slotsLeft--;
            inCommander.Add(s.Troop.Key);
            result.Add((s.Troop.Key, take));
            need -= (long)take * s.Troop.Power;
        }

        return result;
    }

    /// <summary>
    /// Chooses which squads to field from total stock (army + reserves) against an enemy.
    /// Hill-climb over per-type squad counts, scored by hard-line placement in the given objective.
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
        string objective = Steady,
        float softLinePenaltyPct = 30,
        int requiredPower = 0)
    {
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
            var plan = plans.TryGetValue(objective, out var found) ? found : plans[Steady];
            var penalty = SoftPenalty(new PlacementRequest(squads, enemy, blockedZone, rows, cols, constants, rounds, capDealt, softLinePenaltyPct, lossWeight, null), plan.ZoneByUnit);
            var objectiveScore = AppendTieBreak(objective,
                ScoreTuple(objective, plan.Metrics, penalty, lossWeight, enemyTotalStrength), plan.Metrics, squads);
            return (WithPowerGate(objectiveScore, FieldedPowerPlaced(squads, plan.ZoneByUnit), requiredPower, enemyPower), squads);
        }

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
                    : ProxyScore(objective, squads, enemy, rows, cols, blockedZone, constants, rounds, capDealt, lossWeight, enemyTotalStrength, softLinePenaltyPct, requiredPower, enemyPower),
                    i);
            });
            var gated = requiredPower > 0 || enemyPower > 0;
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
