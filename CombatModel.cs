using System;
using System.Collections.Generic;
using System.Linq;

// Pure combat maths: no game types, fully exercised by Tests/.
// Model notes (inferred from tool/tooltip values in game data, flagged where guessed):
//  - A squad's strength is Count * Power. Damage is dealt in strength points.
//  - Combat runs in simultaneous rounds; dead squads stop dealing and stop taking damage.
//    Evaluated over several rounds so a squad that dies in round 1 does not keep fighting.
//  - Buff reach rules (adjacent / same lane / same row-or-lane) encode the tooltip behaviours
//    ("infuses adjacent melee allies", "buffs the frontline from behind", ...).
//  - ThrownWeapon and UnholyMagic mechanics are not fully documented anywhere; they are modelled
//    as flagged guesses below and their constants live here so they are easy to correct.

namespace ConquerorHelper;

public sealed record SquadState(TroopDef Troop, int Count, int Slot, int Row, int Col);

public sealed class CombatConstants
{
    public float Effective { get; init; } = 2f;
    public float HitsTwice { get; init; } = 2f;
    public float Vulnerable { get; init; } = 2f;
    public float Resistant { get; init; } = 0.5f;
    public float Sturdy { get; init; } = 2f;
    public float Intangible { get; init; } = 10f;
    public float BlocksRanged { get; init; } = 4f;
    public float Grounded { get; init; } = 2f;
    public float MotivatingPercent { get; init; } = 1.5f;
    public float BuffsAlliesAttack { get; init; } = 2f;
    public float LifeAura { get; init; } = 1.5f;
    public float IntangibleAura { get; init; } = 10f;
    public float Siphon { get; init; } = 2f;
    public float VampiricPerOther { get; init; } = 0.2f;
    public float Unleashed { get; init; } = 2f;
    // Unholy magic vs undead is undocumented: neutral (1) until the audit calibrates it.
    // Immunity is exact per its description ("Takes no damage from Unholy Magic").
    public float UnholyVsUndead { get; init; } = 1f;
    public float UnholyImmuneFactor { get; init; } = 0f;
    // Vampiric/Unleashed descriptions grant "more Damage AND Life", so OwnMul legitimately acts
    // as both offence multiplier and toughness divisor. Scale 1 = full effect; 0 = offence only.
    public float OwnMulDefenceScale { get; init; } = 1f;

    public static CombatConstants Default { get; } = new();
}

public sealed record UnitRow(SquadState Squad, int Zone, float DealtCapped, float DealtRaw, float LostStrength, float LostTroops, string TargetName = "", float TargetStrength = 0, string CounterMark = "");

public sealed record Evaluation(
    float CappedDealt,
    float RawDealt,
    float LostStrength,
    float LostTroops,
    float LostTroopsWeighted,
    float[] RemainingStrength,
    UnitRow[] Rows,
    int RoundsToWipe = 0,
    float MaxLossPct = 0,
    float EffectiveLostStrength = 0)
{
    public float Margin => CappedDealt - LostStrength;
}

public static class Combat
{
    public const int BackRow = 0;
    public const int FrontRow = 1;

    private static readonly int[] RowsFrontFirst = [FrontRow, BackRow];
    private static readonly int[] RowsBackFirst = [BackRow, FrontRow];

    // Real per-entity stats from the game's unit types (Life/Damage), with Power-based fallback
    // only where a type carries none. StrengthOf is the squad HP pool; damage output scales
    // with the alive fraction via DamagePerUnit/LifePerUnit.
    public static float LifeOf(TroopDef troop) => troop.LifePerUnit > 0 ? troop.LifePerUnit : Math.Max(1, troop.Power) * 20f;
    public static float DamageOf(TroopDef troop) => troop.DamagePerUnit > 0 ? troop.DamagePerUnit : Math.Max(1, troop.Power) * 2f;
    public static float StrengthOf(SquadState squad) => squad.Count * LifeOf(squad.Troop);

    public static float MatchupMultiplier(TroopDef attacker, TroopDef defender, int elementsMask, bool armourBroken, CombatConstants c)
    {
        var offence = 1f;
        if (attacker.EffectiveAgainst.Overlaps(defender.Tags))
            offence *= c.Effective;
        if (attacker.Has(Trait.HitsTwice))
            offence *= c.HitsTwice;
        if (attacker.Has(Trait.UnholyMagic))
        {
            if (defender.Has(Trait.ImmunityUnholy))
                offence *= c.UnholyImmuneFactor;
            else if (defender.Tags.Contains("Undead"))
                offence *= c.UnholyVsUndead;
        }

        var toughness = 1f;
        if (elementsMask == 0)
        {
            offence *= defender.Taken("Physical");
            if (defender.Has(Trait.Sturdy))
                toughness *= c.Sturdy;
            if (defender.Has(Trait.Intangible))
                toughness *= c.Intangible;
        }
        else
        {
            var best = 0f;
            string? bestName = null;
            foreach (var (bit, name) in Elements.All)
            {
                if ((elementsMask & bit) == 0)
                    continue;
                var taken = defender.Taken(name);
                if (taken > best)
                {
                    best = taken;
                    bestName = name;
                }
            }

            offence *= best;
            // Grounded ("Resistant to Lightning") only bites when lightning is the element actually used.
            if (bestName == "Lightning" && defender.Has(Trait.Grounded))
                toughness *= c.Grounded;
        }

        // ThrownWeapon "counts as Melee" per its description, so it is not blocked even if Ranged-tagged.
        if (attacker.Ranged && !attacker.Has(Trait.ThrownWeapon) && defender.Has(Trait.BlocksRanged) && !armourBroken)
            toughness *= c.BlocksRanged;
        return offence / toughness;
    }

    /// <summary>Zone index of the unit's target: nearest lane first (ties to the lower lane), front row before back unless TargetsBackLine.</summary>
    public static int TargetZone(TroopDef unit, int col, TroopDef?[] board, int cols, bool[] alive)
    {
        // ThrownWeapon counts as Melee (trait text; the troops carrying it are Melee-tagged in the
        // files): no evidence they reach the back row over a front line, so they target front-first
        // like other melee. Only TargetsBackLine seeks the back row.
        var rows = unit.Has(Trait.TargetsBackLine) ? RowsBackFirst : RowsFrontFirst;
        // Lane order by distance, ties to the lower lane — generated without allocations
        // (this runs per attacker per round inside the solver's innermost loop).
        for (var d = 0; d < cols; d++)
        {
            for (var s = 0; s < (d == 0 ? 1 : 2); s++)
            {
                var lane = d == 0 ? col : s == 0 ? col - d : col + d;
                if (lane < 0 || lane >= cols)
                    continue;
                foreach (var row in rows)
                {
                    var zone = row * cols + lane;
                    if (zone < board.Length && board[zone] != null && alive[zone])
                        return zone;
                }
            }
        }

        return -1;
    }

    private sealed class Buffs
    {
        public float AttackMul = 1f;
        public int Elements;
        public bool Life;
        public bool IntangibleAura;
        public float OwnMul = 1f;
    }

    private static Buffs Received(int unitIdx, int zone, SquadState?[] board, float[] strengths, int cols, CombatConstants c)
    {
        var unit = board[zone]!.Troop;
        var buffs = new Buffs { Elements = unit.ElementsMask };
        var row = zone / cols;
        var col = zone % cols;
        var vampires = 0;
        for (var vz = 0; vz < board.Length; vz++)
            if (board[vz] is { } giver0 && giver0.Troop.Has(Trait.Vampiric) && strengths[vz] > 0)
                vampires++;

        var motivating = false;
        var attackBuff = false;
        var intangible = false;
        var hasAdjacentAlly = false;
        for (var other = 0; other < board.Length; other++)
        {
            var giver = board[other];
            if (other == zone || giver == null || strengths[other] <= 0)
                continue;
            var orow = other / cols;
            var ocol = other % cols;
            var adjacent = Math.Abs(orow - row) + Math.Abs(ocol - col) == 1;
            if (adjacent)
                hasAdjacentAlly = true;
            // "Aligned" is the same lane (same column either row), per the game's own keyword text.
            if (giver.Troop.Has(Trait.MotivatingPercent) && ocol == col)
                motivating = true;
            if (giver.Troop.Has(Trait.BuffsAllies) && ocol == col && orow == BackRow && row == FrontRow)
                attackBuff = true;
            if (giver.Troop.Has(Trait.AlliesIntangible) && ocol == col && orow == BackRow && row == FrontRow)
                intangible = true;
            if (adjacent)
            {
                if (!unit.Ranged)
                {
                    if (giver.Troop.Has(Trait.EmpowerFire))
                        buffs.Elements |= Elements.Fire;
                    if (giver.Troop.Has(Trait.EmpowerLightning))
                        buffs.Elements |= Elements.Lightning;
                }

                if (giver.Troop.Has(Trait.BuffLife))
                    buffs.Life = true;
            }
        }

        if (motivating)
            buffs.AttackMul *= c.MotivatingPercent;
        if (attackBuff)
            buffs.AttackMul *= c.BuffsAlliesAttack;
        buffs.IntangibleAura = intangible;

        var ownMul = 1f;
        if (unit.Has(Trait.Vampiric))
            ownMul *= 1f + c.VampiricPerOther * Math.Max(0, vampires - 1);
        if (unit.Has(Trait.Unleashed) && !hasAdjacentAlly)
            ownMul *= c.Unleashed;
        buffs.OwnMul = ownMul;
        return buffs;
    }

    private static float ToughnessBuff(Buffs buffs, int attackerElements, CombatConstants c) =>
        (buffs.Life ? c.LifeAura : 1f) * (buffs.IntangibleAura && attackerElements == 0 ? c.IntangibleAura : 1f);

    /// <summary>
    /// <summary>
    /// Simulates up to <paramref name="rounds"/> simultaneous exchanges, stopping when a side is wiped.
    /// Each squad attacks exactly one target per round (targeting re-picked for survivors each round);
    /// damage pools per target. <paramref name="ownZoneByUnit"/> maps own unit index -> zone or -1 (benched).
    /// <paramref name="lossWeights"/> optionally scales expected troop losses per own unit (scarcity).
    /// </summary>
    public static Evaluation Evaluate(
        SquadState[] own,
        SquadState[] enemy,
        int[] ownZoneByUnit,
        int cols,
        CombatConstants c,
        int rounds = 10,
        bool capDealt = true,
        float[]? lossWeights = null)
    {
        var rows = 2;
        foreach (var s in own)
            rows = Math.Max(rows, s.Row + 1);
        foreach (var s in enemy)
            rows = Math.Max(rows, s.Row + 1);
        var zoneCount = rows * cols;
        var ownBoard = new SquadState?[zoneCount];
        var foeBoard = new SquadState?[zoneCount];
        // Explicit zone->unit maps: SquadState is a record, so IndexOf by value conflates
        // identical split squads. Identity must come from these maps, never from equality.
        var ownIdxByZone = new int[zoneCount];
        var foeIdxByZone = new int[zoneCount];
        Array.Fill(ownIdxByZone, -1);
        Array.Fill(foeIdxByZone, -1);
        var ownStr = new float[own.Length];
        var foeStr = new float[enemy.Length];
        for (var i = 0; i < own.Length; i++)
        {
            ownStr[i] = StrengthOf(own[i]);
            var z = i < ownZoneByUnit.Length ? ownZoneByUnit[i] : -1;
            if (z >= 0 && z < zoneCount)
            {
                ownBoard[z] = own[i];
                ownIdxByZone[z] = i;
            }
        }

        for (var i = 0; i < enemy.Length; i++)
        {
            foeStr[i] = StrengthOf(enemy[i]);
            var z = enemy[i].Row * cols + enemy[i].Col;
            if (z >= 0 && z < zoneCount)
            {
                foeBoard[z] = enemy[i];
                foeIdxByZone[z] = i;
            }
        }

        float[] ZoneStrengths(int[] idxByZone, float[] str)
        {
            var zs = new float[zoneCount];
            for (var z = 0; z < zoneCount; z++)
                if (idxByZone[z] >= 0)
                    zs[z] = str[idxByZone[z]];
            return zs;
        }

        var cappedDealt = 0f;
        var rawDealt = 0f;
        var wipeRound = 0;
        var foeStr0 = (float[])foeStr.Clone();
        var lastTargetName = new string[own.Length];
        var lastTargetStrength = new float[own.Length];
        var lastTargetIdx = new int[own.Length];
        Array.Fill(lastTargetIdx, -1);
        var lostStrength = new float[own.Length];
        var dealtCappedByUnit = new float[own.Length];
        var dealtRawByUnit = new float[own.Length];

        var ownDefs = ownBoard.Select(x => x?.Troop).ToArray();
        var foeDefs = foeBoard.Select(x => x?.Troop).ToArray();
        for (var round = 0; round < rounds; round++)
        {
            var ownZoneStr = ZoneStrengths(ownIdxByZone, ownStr);
            var foeZoneStr = ZoneStrengths(foeIdxByZone, foeStr);
            var ownAlive = new bool[zoneCount];
            var foeAlive = new bool[zoneCount];
            for (var z = 0; z < zoneCount; z++)
            {
                ownAlive[z] = ownZoneStr[z] > 0;
                foeAlive[z] = foeZoneStr[z] > 0;
            }
            if (!ownAlive.Any(x => x) || !foeAlive.Any(x => x))
                break;

            var foeBuffs = new Buffs?[zoneCount];
            var foeAttack = new float[enemy.Length];
            var foeElements = new int[enemy.Length];
            var foeDazes = new int[cols];
            var foeSiphons = new bool[cols];
            for (var z = 0; z < zoneCount; z++)
            {
                var foe = foeBoard[z];
                var idx = foeIdxByZone[z];
                if (foe == null || idx < 0 || foeStr[idx] <= 0)
                    continue;
                var b = Received(idx, z, foeBoard, foeZoneStr, cols, c);
                foeBuffs[z] = b;
                foeElements[idx] = b.Elements;
                foeAttack[idx] = foeStr[idx] * (DamageOf(foe.Troop) / LifeOf(foe.Troop)) * b.AttackMul * b.OwnMul;
                foeDazes[foe.Col] |= foe.Troop.Has(Trait.DazesFrontline) ? 1 << FrontRow : 0;
                foeDazes[foe.Col] |= foe.Troop.Has(Trait.DazeRanged) ? 1 << BackRow : 0;
                if (foe.Troop.Has(Trait.Siphoning))
                    foeSiphons[foe.Col] = true;
            }

            var ownDazes = new int[cols];
            var ownSiphons = new bool[cols];
            for (var z = 0; z < zoneCount; z++)
            {
                var u = ownBoard[z];
                var uidx = ownIdxByZone[z];
                if (u == null || uidx < 0 || ownStr[uidx] <= 0)
                    continue;
                var ucol = z % cols;
                ownDazes[ucol] |= u.Troop.Has(Trait.DazesFrontline) ? 1 << FrontRow : 0;
                ownDazes[ucol] |= u.Troop.Has(Trait.DazeRanged) ? 1 << BackRow : 0;
                if (u.Troop.Has(Trait.Siphoning))
                    ownSiphons[ucol] = true;
            }

            // Targets + armour-breaking sets (both directions).
            var ownTargetZone = new int[own.Length];
            var brokenFoes = new HashSet<int>();
            for (var i = 0; i < own.Length; i++)
            {
                ownTargetZone[i] = -1;
                var zone = i < ownZoneByUnit.Length ? ownZoneByUnit[i] : -1;
                if (zone < 0 || ownStr[i] <= 0)
                    continue;
                var tz = TargetZone(own[i].Troop, own[i].ColOf(zone, cols), foeDefs, cols, foeAlive);
                ownTargetZone[i] = tz;
                // ArmourBreaking: "Adjacent Enemy Troops cannot Block Damage". Across the shared
                // grid the meaningful adjacency is front-row vs front-row (same lane or next-door):
                // a front breaker breaks the enemy front opposite/ beside it.
                if (zone / cols == FrontRow && !own[i].Troop.Ranged && own[i].Troop.Has(Trait.ArmourBreaking)
                    && (own[i].Troop.Has(Trait.Unstoppable) || (foeDazes[zone % cols] & (1 << (zone / cols))) == 0))
                {
                    var bc = zone % cols;
                    foreach (var ac in new[] { bc - 1, bc, bc + 1 })
                    {
                        if (ac < 0 || ac >= cols)
                            continue;
                        var az = FrontRow * cols + ac;
                        if (foeIdxByZone[az] >= 0)
                            brokenFoes.Add(foeIdxByZone[az]);
                    }
                }
            }

            var foeTargetZone = new int[enemy.Length];
            var brokenOwn = new HashSet<int>();
            for (var i = 0; i < enemy.Length; i++)
            {
                foeTargetZone[i] = -1;
                if (foeStr[i] <= 0)
                    continue;
                var zone = enemy[i].Row * cols + enemy[i].Col;
                var tz = TargetZone(enemy[i].Troop, enemy[i].Col, ownDefs, cols, ownAlive);
                foeTargetZone[i] = tz;
                if (enemy[i].Row == FrontRow && !enemy[i].Troop.Ranged && enemy[i].Troop.Has(Trait.ArmourBreaking)
                    && (enemy[i].Troop.Has(Trait.Unstoppable) || (ownDazes[enemy[i].Col] & (1 << enemy[i].Row)) == 0))
                {
                    var bc = enemy[i].Col;
                    foreach (var ac in new[] { bc - 1, bc, bc + 1 })
                    {
                        if (ac < 0 || ac >= cols)
                            continue;
                        var az = FrontRow * cols + ac;
                        if (ownIdxByZone[az] >= 0)
                            brokenOwn.Add(ownIdxByZone[az]);
                    }
                }
            }

            var dealtThisRound = new float[own.Length];
            var lostThisRound = new float[own.Length];
            var foeDamageTaken = new float[enemy.Length];

            var ownBuffs = new Buffs?[own.Length];
            for (var i = 0; i < own.Length; i++)
            {
                var zone = i < ownZoneByUnit.Length ? ownZoneByUnit[i] : -1;
                if (zone >= 0 && ownStr[i] > 0)
                    ownBuffs[i] = Received(i, zone, ownBoard, ownZoneStr, cols, c);
            }

            // Own attackers: each deals to its single target; damage pools per enemy squad.
            for (var i = 0; i < own.Length; i++)
            {
                var zone = i < ownZoneByUnit.Length ? ownZoneByUnit[i] : -1;
                if (zone < 0 || ownStr[i] <= 0)
                    continue;
                var unit = own[i];
                var tz = ownTargetZone[i];
                if (tz < 0)
                    continue;
                var foeIdx = foeIdxByZone[tz];
                lastTargetName[i] = enemy[foeIdx].Troop.Name;
                lastTargetStrength[i] = foeStr0[foeIdx];
                lastTargetIdx[i] = foeIdx;
                var foe = enemy[foeIdx];
                var row = zone / cols;
                var col = zone % cols;
                var buffs = ownBuffs[i]!;
                if (unit.Troop.Has(Trait.Unstoppable) || (foeDazes[col] & (1 << row)) == 0)
                {
                    var els = buffs.Elements;
                    var m = MatchupMultiplier(unit.Troop, foe.Troop, els, brokenFoes.Contains(foeIdx), c);
                    var dmg = ownStr[i] * (DamageOf(unit.Troop) / LifeOf(unit.Troop)) * buffs.AttackMul * buffs.OwnMul * m
                        / (ToughnessBuff(foeBuffs[tz]!, els, c) * (float)Math.Pow(foeBuffs[tz]!.OwnMul, c.OwnMulDefenceScale));
                    if (ownSiphons[foe.Col])
                        dmg *= c.Siphon;
                    dealtThisRound[i] = dmg;
                    foeDamageTaken[foeIdx] += dmg;
                }
            }

            // Enemy attackers: each enemy squad hits exactly one own squad per round.
            for (var j = 0; j < enemy.Length; j++)
            {
                if (foeStr[j] <= 0)
                    continue;
                var tz = foeTargetZone[j];
                if (tz < 0)
                    continue;
                var foe = enemy[j];
                var ownIdx = ownIdxByZone[tz];
                if (ownIdx < 0 || ownStr[ownIdx] <= 0)
                    continue;
                if (!foe.Troop.Has(Trait.Unstoppable) && (ownDazes[foe.Col] & (1 << foe.Row)) != 0)
                    continue;
                var unit = own[ownIdx];
                var buffs = ownBuffs[ownIdx]!;
                var fm = MatchupMultiplier(foe.Troop, unit.Troop, foeElements[j], brokenOwn.Contains(ownIdx), c);
                var hit = foeAttack[j] * fm / ToughnessBuff(buffs, foeElements[j], c);
                if (foeSiphons[unit.ColOf(tz, cols)])
                    hit *= c.Siphon;
                lostThisRound[ownIdx] += hit / Math.Max(0.0001f, (float)Math.Pow(buffs.OwnMul, c.OwnMulDefenceScale));
            }

            for (var j = 0; j < enemy.Length; j++)
            {
                var before = foeStr[j];
                if (before <= 0)
                    continue;
                var raw = foeDamageTaken[j];
                rawDealt += raw;
                var capped = capDealt ? Math.Min(raw, before) : raw;
                cappedDealt += capped;
                if (raw > 0)
                {
                    for (var i = 0; i < own.Length; i++)
                    {
                        if (dealtThisRound[i] <= 0)
                            continue;
                        var tz = ownTargetZone[i];
                        if (tz >= 0 && foeIdxByZone[tz] == j)
                        {
                            dealtRawByUnit[i] += dealtThisRound[i];
                            dealtCappedByUnit[i] += capped * (dealtThisRound[i] / raw);
                        }
                    }
                }

                foeStr[j] = Math.Max(0, before - raw);
            }

            if (wipeRound == 0 && foeStr.All(x => x <= 0))
                wipeRound = round + 1;

            for (var i = 0; i < own.Length; i++)
            {
                if (ownStr[i] <= 0 || lostThisRound[i] <= 0)
                    continue;
                var lost = Math.Min(ownStr[i], lostThisRound[i]);
                lostStrength[i] += lost;
                ownStr[i] -= lost;
            }
        }

        var rowsOut = new List<UnitRow>();
        float totalLost = 0, totalLostTroops = 0, totalWeighted = 0, maxLossPct = 0, effectiveLost = 0;
        for (var i = 0; i < own.Length; i++)
        {
            var zone = i < ownZoneByUnit.Length ? ownZoneByUnit[i] : -1;
            var lostTroops = lostStrength[i] / LifeOf(own[i].Troop);
            totalLost += lostStrength[i];
            totalLostTroops += lostTroops;
            var weight = lossWeights != null && i < lossWeights.Length ? lossWeights[i] : 1f;
            float weighted;
            if (zone < 0 || own[i].Troop.Has(Trait.NeverRemoved))
                weighted = 0;
            else if (own[i].Troop.Has(Trait.AlwaysRemoved))
                weighted = own[i].Count * weight;
            else
                weighted = lostTroops * weight;
            totalWeighted += weighted;
            if (zone >= 0 && !own[i].Troop.Has(Trait.NeverRemoved))
                effectiveLost += lostStrength[i];
            if (zone >= 0 && own[i].Count > 0 && !own[i].Troop.Has(Trait.NeverRemoved))
            {
                var pct = own[i].Troop.Has(Trait.AlwaysRemoved) ? 100f : lostTroops / own[i].Count * 100f;
                maxLossPct = Math.Max(maxLossPct, pct);
            }
            if (zone >= 0)
            {
                var mark = "";
                if (lastTargetIdx[i] >= 0)
                {
                    var foeDef = enemy[lastTargetIdx[i]].Troop;
                    var weCounter = own[i].Troop.EffectiveAgainst.Overlaps(foeDef.Tags);
                    var theyCounter = foeDef.EffectiveAgainst.Overlaps(own[i].Troop.Tags);
                    mark = weCounter && theyCounter ? " +!" : weCounter ? " +" : theyCounter ? " !" : "";
                }

                rowsOut.Add(new UnitRow(own[i], zone, dealtCappedByUnit[i], dealtRawByUnit[i], lostStrength[i], lostTroops, lastTargetName[i] ?? "", lastTargetStrength[i], mark));
            }
        }

        return new Evaluation(cappedDealt, rawDealt, totalLost, totalLostTroops, totalWeighted, ownStr, rowsOut.ToArray(),
            wipeRound == 0 ? rounds + 1 : wipeRound, maxLossPct, effectiveLost);
    }
}

internal static class SquadZoneExt
{
    public static int ColOf(this SquadState squad, int zone, int cols) => zone % cols;
}
