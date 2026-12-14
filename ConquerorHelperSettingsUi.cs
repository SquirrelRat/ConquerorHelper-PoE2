using System;
using System.Drawing;
using System.Linq;
using System.Numerics;
using System.Reflection;
using ExileCore2.Shared.Nodes;
using Hexa.NET.ImGui;
using UiHelpers = SquirrelUi;

// House-shell settings window (sidebar + content, pill toggles, custom sliders),
// adapted from SquirrelStash. Writes go straight back into the same settings nodes,
// so saved settings stay compatible with the auto-generated UI values.
namespace ConquerorHelper;

public partial class ConquerorHelper
{
    private int _settingsTab;

    private static readonly string[] ObjectiveSubs =
        ["Fair trade", "Cheapest wipe", "Max damage", "Fastest wipe", "No squad lost"];

    private string PluginVersion() =>
        typeof(ConquerorHelper).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "Plugin.Version")?.Value
        ?? typeof(ConquerorHelper).Assembly.GetName().Version?.ToString(2) ?? "";

    public override void DrawSettings()
    {
        UiHelpers.PushSettingsStyle();
        try
        {
            if (ImGui.BeginChild("##chSide", new Vector2(140, 0), ImGuiChildFlags.None, ImGuiWindowFlags.None))
            {
                if (UiHelpers.SidebarRow("General", null, _settingsTab == 0, "ch0", 0)) _settingsTab = 0;
                if (UiHelpers.SidebarRow("Display", null, _settingsTab == 1, "ch1", 0)) _settingsTab = 1;
                if (UiHelpers.SidebarRow("Colours", null, _settingsTab == 2, "ch2", 0)) _settingsTab = 2;
            }
            ImGui.EndChild();
            ImGui.SameLine();

            if (ImGui.BeginChild("##chMain", new Vector2(0, 0), ImGuiChildFlags.Borders, ImGuiWindowFlags.None))
            {
                UiHelpers.HouseHeader("ConquerorHelper", PluginVersion());
                switch (_settingsTab)
                {
                    case 0: DrawGeneralTab(); break;
                    case 1: DrawDisplayTab(); break;
                    default: DrawColoursTab(); break;
                }
            }
            ImGui.EndChild();
        }
        finally
        {
            UiHelpers.PopSettingsStyle();
        }
    }

    private void DrawGeneralTab()
    {
        UiHelpers.SectionHeader("Plugin");
        var enabled = HouseRows.Toggle("Enable", Settings.Enable.Value, "enable",
            "Turns the plugin on or off.");
        if (enabled != Settings.Enable.Value) Settings.Enable.Value = enabled;

        UiHelpers.SectionHeader("Strategy");
        for (var i = 0; i < Solver.Objectives.Length; i++)
        {
            if (UiHelpers.SidebarRow(Solver.Objectives[i], ObjectiveSubs[Math.Min(i, ObjectiveSubs.Length - 1)],
                    ActiveObjective() == Solver.Objectives[i], "obj" + i, 0))
                Settings.Objective.Value = Solver.Objectives[i];
        }

        UiHelpers.SectionHeader("Solver");
        HouseRows.NodeSlider(Settings.SoftLinePenalty, "Line-break penalty %", "softLine",
            "Virtual losses when a melee squad sits in the back row or a ranged squad in front.");
        HouseRows.NodeSlider(Settings.LossWeight, "Loss weight per troop", "lossWeight",
            "Balanced strategy only: HP charged per expected troop lost.");
        HouseRows.NodeSlider(Settings.CombatRounds, "Combat rounds simulated", "rounds",
            "Planner search is capped at 2 rounds for speed.");
        var cap = HouseRows.Toggle("Cap dealt at enemy strength", Settings.CapDealt.Value, "capDealt",
            "Counts damage dealt no higher than the enemy's total strength.");
        if (cap != Settings.CapDealt.Value) Settings.CapDealt.Value = cap;
    }

    private void DrawDisplayTab()
    {
        UiHelpers.SectionHeader("Overlay");
        var anim = HouseRows.Toggle("Animations (pulse / pop-in)", Settings.Animations.Value, "anim");
        if (anim != Settings.Animations.Value) Settings.Animations.Value = anim;
        var arrows = HouseRows.Toggle("Move arrows (source to slot)", Settings.MoveArrows.Value, "arrows",
            "Curved line from the squad's portrait to the slot it belongs in, dashes pointing at the destination.");
        if (arrows != Settings.MoveArrows.Value) Settings.MoveArrows.Value = arrows;
        var pl = HouseRows.Toggle("Battle power losses", Settings.ShowPowerLoss.Value, "powerLoss",
            "Running losses over the battle-power bar, and a final total when the fight ends.");
        if (pl != Settings.ShowPowerLoss.Value) Settings.ShowPowerLoss.Value = pl;
        var bd = HouseRows.Toggle("Show breakdown panel", Settings.ShowBreakdown.Value, "breakdown");
        if (bd != Settings.ShowBreakdown.Value) Settings.ShowBreakdown.Value = bd;
        HouseRows.NodeSlider(Settings.LineThickness, "Line thickness", "thickness");
    }

    private void DrawColoursTab()
    {
        UiHelpers.SectionHeader("Badge colours");
        ColourRow(Settings.NumberColor, "Default (unplaced)", "numColor");
        ColourRow(Settings.CorrectColor, "Correctly placed", "okColor");
        ColourRow(Settings.NextColor, "Highlighted / next", "nextColor");
        ColourRow(Settings.WarnColor, "Warning / benched", "warnColor");
    }

    private static void ColourRow(ColorNode node, string label, string id)
    {
        var c = node.Value;
        var v = new Vector4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);
        var start = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(start + new Vector2(44, 3));
        ImGui.Text(label);
        ImGui.SetCursorScreenPos(start + new Vector2(270, 0));
        ImGui.SetNextItemWidth(220);
        if (ImGui.ColorEdit4("##" + id, ref v, ImGuiColorEditFlags.AlphaBar))
            node.Value = Color.FromArgb((int)(v.W * 255), (int)(v.X * 255), (int)(v.Y * 255), (int)(v.Z * 255));
        ImGui.SetCursorScreenPos(new Vector2(start.X, start.Y + ImGui.GetTextLineHeight() + 8));
    }
}
