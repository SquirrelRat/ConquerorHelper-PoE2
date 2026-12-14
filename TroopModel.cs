using System;
using System.Collections.Generic;
using System.Linq;

// Pure troop/trait model. No ExileCore types here: GameReader translates game rows into
// these records, and Tests/ exercises this file + CombatModel + Solver offline.

namespace ConquerorHelper;

[Flags]
public enum Trait
{
    None = 0,
    HitsTwice = 1 << 0,
    Sturdy = 1 << 1,
    Intangible = 1 << 2,
    BlocksRanged = 1 << 3,
    Grounded = 1 << 4,
    TargetsBackLine = 1 << 5,
    Unstoppable = 1 << 6,
    MotivatingPercent = 1 << 7,
    BuffsAllies = 1 << 8,
    EmpowerFire = 1 << 9,
    EmpowerLightning = 1 << 10,
    BuffLife = 1 << 11,
    AlliesIntangible = 1 << 12,
    Siphoning = 1 << 13,
    DazesFrontline = 1 << 14,
    DazeRanged = 1 << 15,
    Vampiric = 1 << 16,
    Unleashed = 1 << 17,
    ArmourBreaking = 1 << 18,
    ThrownWeapon = 1 << 19,
    UnholyMagic = 1 << 20,
    ImmunityUnholy = 1 << 21,
    AlwaysRemoved = 1 << 22,
    NeverRemoved = 1 << 23,
}

public static class Elements
{
    public const int Cold = 1;
    public const int Fire = 2;
    public const int Lightning = 4;

    public static readonly (int Bit, string Name)[] All = [(Cold, "Cold"), (Fire, "Fire"), (Lightning, "Lightning")];
}

/// <summary>
/// One troop type as plain data. <see cref="TakenByElement"/> maps "Cold"/"Fire"/"Lightning"/"Physical"
/// to a damage-taken multiplier (2 = vulnerable, 0.5 = resistant, absent = 1).
/// <see cref="UnknownProps"/> lists property ids we recognise as data but do not yet model —
/// surfaced in the breakdown instead of silently scored as zero.
/// </summary>
public sealed record TroopDef(
    int Key,
    string Name,
    string Description,
    int Power,
    bool Ranged,
    string PortraitSmall,
    HashSet<string> Tags,
    Dictionary<string, float> TakenByElement,
    HashSet<string> EffectiveAgainst,
    Trait Traits,
    int ElementsMask,
    string[] UnknownProps,
    float LifePerUnit = 0,
    float DamagePerUnit = 0,
    float Range = 0)
{
    public bool Has(Trait trait) => Traits.HasFlag(trait);
    public float Taken(string kind) => TakenByElement.TryGetValue(kind, out var m) ? m : 1f;
}

public static class TraitParser
{
    // Property id -> trait. Ids are the game's ConquerorsTroopProperty.Id values (verified live:
    // 32 distinct ids across 137 troop types). Legacy ids Healing/Rebirth map onto BuffLife,
    // matching their observed effect (allied-life aura); plain "Motivating" occurs on no troop
    // in the shipped data, so there is deliberately no flat-motivation trait.
    private static readonly Dictionary<string, Trait> ById = new()
    {
        ["HitsTwice"] = Trait.HitsTwice,
        ["Sturdy"] = Trait.Sturdy,
        ["Intangible"] = Trait.Intangible,
        ["BlocksRanged"] = Trait.BlocksRanged,
        ["Grounded"] = Trait.Grounded,
        ["TargetsBackLine"] = Trait.TargetsBackLine,
        ["Unstoppable"] = Trait.Unstoppable,
        ["MotivatingPercent"] = Trait.MotivatingPercent,
        ["BuffsAllies"] = Trait.BuffsAllies,
        ["EmpowersMeleeWithFire"] = Trait.EmpowerFire,
        ["EmpowersWithLightning"] = Trait.EmpowerLightning,
        ["BuffAlliedLife"] = Trait.BuffLife,
        ["Healing"] = Trait.BuffLife,
        ["Rebirth"] = Trait.BuffLife,
        ["AlliesIntangible"] = Trait.AlliesIntangible,
        ["SiphoningShot"] = Trait.Siphoning,
        ["DazesFrontline"] = Trait.DazesFrontline,
        ["DazeRanged"] = Trait.DazeRanged,
        ["Vampiric"] = Trait.Vampiric,
        ["Unleashed"] = Trait.Unleashed,
        ["ArmourBreaking"] = Trait.ArmourBreaking,
        ["ThrownWeapon"] = Trait.ThrownWeapon,
        ["UnholyMagic"] = Trait.UnholyMagic,
        ["ImmunityUndeadMagic"] = Trait.ImmunityUnholy,
        ["AlwaysRemoved"] = Trait.AlwaysRemoved,
        ["NeverRemoved"] = Trait.NeverRemoved,
    };

    private static readonly Dictionary<string, string> EffectiveTag = new()
    {
        ["EffectiveBeasts"] = "Beast",
        ["EffectiveGargantuan"] = "Gargantuan",
        ["EffectiveHumans"] = "Human",
        ["EffectiveLightweight"] = "Lightweight",
        ["EffectiveUndead"] = "Undead",
    };

    public static (Trait Traits, int Elements, HashSet<string> Effective, string[] Unknown) Parse(IEnumerable<string> propIds)
    {
        var traits = Trait.None;
        var elements = 0;
        var effective = new HashSet<string>();
        var unknown = new List<string>();
        foreach (var id in propIds)
        {
            if (EffectiveTag.TryGetValue(id, out var tag))
                effective.Add(tag);
            else if (id is "DamageCold" or "DamageFire" or "DamageLightning")
                elements |= id == "DamageCold" ? Elements.Cold : id == "DamageFire" ? Elements.Fire : Elements.Lightning;
            else if (ById.TryGetValue(id, out var trait))
                traits |= trait;
            else
                unknown.Add(id);
        }

        return (traits, elements, effective, unknown.ToArray());
    }

    /// <summary>Converts a resistance id ("FireVulnerable", "LightningResistant", ...) to a taken-multiplier entry.</summary>
    public static bool TryTakenMultiplier(string resistId, out string kind, out float multiplier)
    {
        foreach (var (bit, name) in Elements.All)
        {
            if (resistId == name + "Vulnerable") { kind = name; multiplier = CombatConstants.Default.Vulnerable; return true; }
            if (resistId == name + "Resistant") { kind = name; multiplier = CombatConstants.Default.Resistant; return true; }
        }

        if (resistId == "PhysicalVulnerable") { kind = "Physical"; multiplier = CombatConstants.Default.Vulnerable; return true; }
        if (resistId == "PhysicalResistant") { kind = "Physical"; multiplier = CombatConstants.Default.Resistant; return true; }
        kind = null;
        multiplier = 1f;
        return false;
    }
}
