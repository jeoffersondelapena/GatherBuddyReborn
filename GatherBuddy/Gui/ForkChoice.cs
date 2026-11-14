using System;
using Dalamud.Bindings.ImGui;
using RebornMaterial;

namespace GatherBuddy.Gui;

// fork: a caption and one radio per line; a greyed option stays visible, and the dot marks what the run actually does
internal static class ForkChoice
{
    public readonly record struct Option(string Label, string Tip, bool Enabled = true);

    public static void Draw(string caption, string id, int effective, ReadOnlySpan<Option> options, Action<int> choose, Action? head = null)
    {
        M3Text.Draw(caption, M3TextStyle.Label);
        ImGui.Indent();
        head?.Invoke();
        var radioHeight = M3Widgets.RadioSize().Y;
        for (var i = 0; i < options.Length; i++)
        {
            var option = options[i];
            var clicked = M3Widgets.RadioButton($"##{id}{i}", effective == i, option.Enabled);
            var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            ImGui.SameLine(0f, M3.Space1);
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + MathF.Max(0f, (radioHeight - ImGui.GetTextLineHeight()) * 0.5f));
            // the label selects too, as a plain radio button's label did
            ImGui.BeginDisabled(!option.Enabled);
            ImGui.TextUnformatted(option.Label);
            ImGui.EndDisabled();
            clicked |= option.Enabled && ImGui.IsItemClicked();
            hovered |= ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            if (hovered)
                M3Tooltip.Show(option.Tip);
            if (clicked && option.Enabled && effective != i)
                choose(i);
        }

        ImGui.Unindent();
    }

    public static void Note(string text)
        => M3Text.Draw(text, M3TextStyle.Muted, true);

    public const string MasterOff = "Buy From Vendors (fork) is off (fork page in the settings): nothing is bought, so the buying choices below are greyed, "
      + "and a material only a vendor sells stops a run before it sets out.";

    public const string MasterEverything = "Buy From Vendors (fork) buys whatever is sold on every list (fork page in the settings): the narrower choices "
      + "below are greyed until it is back on 'as each list says'.";

    public const string ByMasterOff = " Greyed: Buy From Vendors (fork) is off.";

    public const string ByMasterEverything = " Greyed: Buy From Vendors (fork) buys whatever is sold on every list.";
}
