using System.Drawing;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;

namespace ConquerorHelper;

public class ConquerorHelperSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new ToggleNode(true);

    // Steady = balanced trade; Safeguard = cheapest wipe; Overwhelm = max damage;
    // Blitz = fastest wipe; Bodyguard = no squad gets wiped. Applies instantly (all plans
    // precomputed); also clickable on the strategy chips above the battlefield.
    public ListNode Objective { get; set; } = new ListNode { Values = [Solver.Steady, Solver.Safeguard, Solver.Overwhelm, Solver.Blitz, Solver.Bodyguard], Value = Solver.Steady };

    // Virtual losses charged when a melee squad sits in the back row or a ranged squad in the front row.
    // 30 = a line-break costs 30% of that squad's strength in the score (soft preference, not a hard rule).
    [Menu("Line-break penalty %")]
    public RangeNode<int> SoftLinePenalty { get; set; } = new RangeNode<int>(30, 0, 100);

    // Steady objective only: HP charged per expected troop lost.
    [Menu("Loss weight per troop (balanced)")]
    public RangeNode<int> LossWeight { get; set; } = new RangeNode<int>(10, 0, 200);

    [Menu("Combat rounds simulated")]
    public RangeNode<int> CombatRounds { get; set; } = new RangeNode<int>(10, 1, 20);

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

    public ColorNode NumberColor { get; set; } = new ColorNode(Color.White);
    public ColorNode CorrectColor { get; set; } = new ColorNode(Color.Lime);
    public ColorNode NextColor { get; set; } = new ColorNode(Color.Gold);
    public ColorNode WarnColor { get; set; } = new ColorNode(Color.OrangeRed);
    public RangeNode<int> LineThickness { get; set; } = new RangeNode<int>(6, 1, 15);
}
