using System.Collections.Generic;
using System.Linq;
using System.Text;
using GatherBuddy.AutoHookIntegration.Models;
using GatherBuddy.Plugin;
using Lumina.Excel.Sheets;

namespace GatherBuddy.Helpers;

// Fork-only diagnostics; the tag keeps them greppable and out of upstream PRs.
public static class ForkTrace
{
    public static void Info(string message)
        => GatherBuddy.Log.Information($"[fork] {message}");

    public static string Named(uint itemId)
        => $"{ItemName(itemId)} ({itemId})";

    public static string Named(int itemId)
        => itemId < 0 ? "none" : Named((uint)itemId);

    public static string ItemName(uint itemId)
    {
        var sheet = Dalamud.GameData.GetExcelSheet<Item>();
        if (sheet != null && sheet.TryGetRow(itemId, out var item))
            return item.Name.ExtractText();
        if (itemId >= 1_000_000 && sheet != null && sheet.TryGetRow(itemId - 1_000_000, out var hq))
            return hq.Name.ExtractText() + " HQ";
        return "unknown item";
    }

    // called inside the preset export: a line that cannot be made must not cost the preset
    public static string Describe(AHCustomPresetConfig preset)
    {
        try
        {
            return Described(preset);
        }
        catch (System.Exception e)
        {
            return $"preset '{preset.PresetName}': not described ({e.Message})";
        }
    }

    private static string Described(AHCustomPresetConfig preset)
    {
        var sb = new StringBuilder($"preset '{preset.PresetName}': bait ");
        sb.Append(preset.ListOfBaits.Count == 0 ? "none" : string.Join("; ", preset.ListOfBaits.Select(DescribeHook)));
        if (preset.ListOfMooch.Count > 0)
            sb.Append(" | mooch ").Append(string.Join("; ", preset.ListOfMooch.Select(DescribeHook)));
        var rules = preset.ListOfFish
            .Where(f => f.Enabled && (f.Mooch is { Enabled: true } || f.NeverMooch || f.SurfaceSlap.Enabled || f.IdenticalCast.Enabled))
            .ToList();
        if (rules.Count > 0)
            sb.Append(" | on catch ").Append(string.Join("; ", rules.Select(DescribeRule)));
        if (preset.ExtraCfg is { Enabled: true } extra)
        {
            sb.Append(" | forced bait ").Append(extra.ForceBaitSwap ? Named(extra.ForcedBaitId) : "off");
            if (extra.Triggers.Count > 0)
                sb.Append(" | triggers ").Append(string.Join("; ", extra.Triggers.Select(DescribeTrigger)));
        }

        return sb.ToString();
    }

    private static string DescribeTrigger(AHExtraTrigger trigger)
    {
        var groups = (trigger.ConditionSet?.Groups ?? []).Select(g
            => string.Join(g.CombineMode == AHConditionGroup.CombineAny ? " or " : " and ", g.Conditions.Select(DescribeCondition)));
        var then = new List<string>();
        if (trigger.SwapPreset)
            then.Add($"preset '{trigger.PresetToSwap}'");
        if (trigger.SwapBait)
            then.Add($"bait {Named(trigger.BaitToSwap.Id)}");
        return $"{(trigger.Enabled ? "" : "(off) ")}{string.Join(", and ", groups)} -> {(then.Count == 0 ? "nothing" : string.Join(" + ", then))}";
    }

    private static string DescribeCondition(AHCondition condition)
    {
        var p = condition.Parameters;
        return condition.Type switch
        {
            "IntuitionActiveCD" => p.ContainsKey("inv") ? "no intuition" : "intuition",
            "FishCountCD"       => $"{(p.GetValueOrDefault("id") is uint fish ? Named(fish) : "a fish")} caught {p.GetValueOrDefault("op")} {p.GetValueOrDefault("val")}",
            _                   => condition.Type,
        };
    }

    private static string DescribeHook(AHHookConfig hook)
    {
        var tugs = Tugs(hook.NormalHook);
        var s    = $"{Named(hook.BaitFish.Id)} -> {(tugs.Length == 0 ? "no tug enabled" : tugs)}";
        if (hook.IntuitionHook.UseCustomStatusHook)
            s += $" (under intuition: {Tugs(hook.IntuitionHook)})";
        if (hook.NormalHook.CastLures is { Enabled: true } lure)
            s += $", lure {Named(lure.Id)}";
        if (hook.NormalHook.StopAfterCaught)
            s += $", stop after {hook.NormalHook.StopAfterCaughtLimit}";
        return s;
    }

    private static string Tugs(AHBaseHookset set)
    {
        var parts = new List<string>();
        AddTug(parts, "!", set.PatienceWeak);
        AddTug(parts, "!!", set.PatienceStrong);
        AddTug(parts, "!!!", set.PatienceLegendary);
        if (set.UseDoubleHook)
            parts.Add("double hook");
        if (set.UseTripleHook)
            parts.Add("triple hook");
        return string.Join(", ", parts);
    }

    private static void AddTug(List<string> parts, string tug, AHBaseBiteConfig bite)
    {
        if (!bite.HooksetEnabled)
            return;
        var s = $"{tug} {bite.HooksetType}";
        if (bite.HookTimerEnabled)
            s += $" {bite.MinHookTimer:0.#}-{bite.MaxHookTimer:0.#}s";
        parts.Add(s);
    }

    private static string DescribeRule(AHFishConfig fish)
    {
        var parts = new List<string>();
        if (fish.Mooch is { Enabled: true })
            parts.Add("mooch");
        if (fish.NeverMooch)
            parts.Add("never mooch");
        if (fish.SurfaceSlap.Enabled)
            parts.Add("surface slap");
        if (fish.IdenticalCast.Enabled)
            parts.Add("identical cast");
        return $"{Named(fish.Fish.Id)}: {string.Join(", ", parts)}";
    }
}
