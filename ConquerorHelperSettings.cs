using System.Drawing;
using System.Windows.Forms;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;

namespace ConquerorHelper;

public class ConquerorHelperSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new ToggleNode(true);

    // ZOMBIE NODE (Phase 2): retained one release so existing saved settings files load
    // unchanged. The five strategies were scrapped for one hybrid objective tuned by
    // LossWeight; nothing reads this anymore. Delete in the following release.
    public ListNode Objective { get; set; } = new ListNode { Values = ["Balanced", "Minimise Losses", "Maximum Damage", "Fastest Kill", "Protect Squads"], Value = "Balanced" };

    // Virtual losses charged when a melee squad sits in the back row or a ranged squad in the front row.
    // 30 = a line-break costs 30% of that squad's strength in the score (soft preference, not a hard rule).
    [Menu("Line-break penalty %")]
    public RangeNode<int> SoftLinePenalty { get; set; } = new RangeNode<int>(30, 0, 100);

    // HP charged per expected (scarcity-weighted) troop lost, on top of HP lost itself.
    // Higher preserves troops; lower trades them for damage/wipe certainty.
    [Menu("Loss weight per troop")]
    public RangeNode<int> LossWeight { get; set; } = new RangeNode<int>(10, 0, 200);

    [Menu("Combat rounds simulated")]
    public RangeNode<int> CombatRounds { get; set; } = new RangeNode<int>(10, 1, 20);

    // Seconds the army-window planner spends on the deep search (thousands of split candidates,
    // best-so-far shown live). 0 = the old quick hill-climb only. The battle placement solve is
    // exhaustive already and is not affected by this.
    [Menu("Deep planner search seconds")]
    public RangeNode<int> DeepSearchSeconds { get; set; } = new RangeNode<int>(8, 0, 15);

    [Menu("Cap dealt at enemy strength")]
    public ToggleNode CapDealt { get; set; } = new ToggleNode(true);

    [Menu("Animations (pulse / pop-in)")]
    public ToggleNode Animations { get; set; } = new ToggleNode(true);

    // Curved connector from each pending squad's source portrait to the slot it belongs in,
    // with dashes marching toward the destination.
    [Menu("Show move arrows (source to slot)")]
    public ToggleNode MoveArrows { get; set; } = new ToggleNode(true);

    [Menu("Show breakdown panel")]
    public ToggleNode ShowBreakdown { get; set; } = new ToggleNode(false);

    // Running power losses over the game's battle-power bar, and a final total when it hides.
    [Menu("Show battle power losses")]
    public ToggleNode ShowPowerLoss { get; set; } = new ToggleNode(true);

    // Toggles battle autoplace during the placement phase (same as clicking its chip).
    [Menu("Autoplace hotkey (battle placement)")]
    public HotkeyNodeV2 AutoplaceKey { get; set; } = new HotkeyNodeV2(Keys.F3);

    public ColorNode NumberColor { get; set; } = new ColorNode(Color.White);
    public ColorNode CorrectColor { get; set; } = new ColorNode(Color.Lime);
    public ColorNode NextColor { get; set; } = new ColorNode(Color.Gold);
    public ColorNode WarnColor { get; set; } = new ColorNode(Color.OrangeRed);
    public RangeNode<int> LineThickness { get; set; } = new RangeNode<int>(6, 1, 15);
}
