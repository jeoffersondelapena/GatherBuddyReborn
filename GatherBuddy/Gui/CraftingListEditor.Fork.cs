using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using GatherBuddy.Crafting;
using GatherBuddy.ForkLogic;
using Lumina.Excel.Sheets;
using RebornMaterial;

namespace GatherBuddy.Gui;

// fork: the list options in the editor's Queue options card, and the plan notes shown with them
public partial class CraftingListEditor
{
    private const string MasterSwitch = "Works with 'Buy From Vendors (fork)' on, on the fork's page in the settings.";

    private const string Gates = "class not unlocked, level too low, book unread, quest not done, no gearset, stats too low, specialist only, or a required item "
      + "or status missing";

    private static void DrawForkOption(string label, string tooltip, bool current, Action<bool> setter, bool enabled = true)
    {
        var value = current;
        if (M3Widgets.LabeledCheckbox(label, ref value, enabled, tooltip: tooltip) && value != current)
            setter(value);
    }

    private void SaveAndReplan()
        => SaveListAndRefresh(true);

    // these take the place of upstream's skip and quick-synth switches, which the choices in DrawSourcing cover
    private void DrawForkQueueOptions()
    {
        if (Helpers.GcMissions.NoteFor(_list.Name) is { } missionNote)
            ForkChoice.Note(missionNote);
        if (GetQueueCache() is { Notes.Count: > 0 } notes)
            foreach (var note in notes.Notes)
                ForkChoice.Note(note);

        // list-wide options first; each section below owns its missing-only rule
        DrawForkOption("Skip Logged Recipes (fork)##scr",
            "Skip recipes this character has already crafted, according to the crafting log.\n"
          + "The game keeps no log for master recipes and newer special recipes, so those are never skipped.",
            _list.SkipCraftedRecipes, v =>
            {
                _list.SkipCraftedRecipes = v;
                InvalidateQueueCache();
                InvalidateMaterialCaches();
                InvalidatePresentationCaches();
                GatherBuddy.CraftingListManager.SaveList(_list);
                TriggerQueueRegeneration();
                RefreshInventoryCounts();
            });

        DrawForkOption("Aim for HQ Final Crafts (fork)##hq",
            "A final craft counts as made only when an HQ copy is held, so an NQ copy does not stop the run from crafting an HQ one; each recipe gets one "
          + "try, then any copy counts, so a recipe this crafter cannot make HQ is not crafted over and over. A final craft with no HQ form is not held to this: "
          + "with this on or off it counts by any copy, a collectable by any copy a hand-in takes. Nothing is quick-synthesised, and no precraft or "
          + "final craft is bought just because a vendor sells it, since quick synthesis and vendors give NQ: those choices below are greyed while this is on.\n"
          + "Formerly 'And Treat NQ as Missing (fork)' and 'Count Only HQ Final Crafts (fork)'.",
            _list.AimForHq, v =>
            {
                _list.AimForHq = v;
                SaveAndReplan();
                RefreshInventoryCounts();
            });
        DrawHqTries();
    }

    // the tries are shown under the box, or a list that quietly stops recrafting an NQ item would look broken
    private void DrawHqTries()
    {
        ImGui.Indent();
        var reset   = MissionRules.NextReset(DateTime.UtcNow).ToLocalTime();
        var applies = _list.AimForHq;
        DrawForkOption("Try Each Once a Day (fork)##hqday",
            $"On: a final craft that came out NQ counts as done until the daily reset (the Grand Company missions' reset, {reset:HH:mm} here), "
          + "as the GC supply list uses. Off: it counts as done for this run only, and the next run tries it again.",
            applies && _list.HqTryOncePerDay, v =>
            {
                _list.HqTryOncePerDay = v;
                InvalidateQueueCache();
                InvalidatePresentationCaches();
                GatherBuddy.CraftingListManager.SaveList(_list);
                TriggerQueueRegeneration();
            }, applies);
        if (applies && _list.TriedToday() is { Count: > 0 } tried)
            ForkChoice.Note($"Tried, so any copy counts {(_list.HqTryOncePerDay ? $"until {reset:HH:mm}" : "for this run")}: "
              + string.Join(", ", tried.Select(id => RecipeManager.GetRecipe(id)?.ItemResult.Value.Name.ExtractText() ?? $"recipe {id}")));
        ImGui.Unindent();
    }

    private void DrawGetOnlyMissingFinals()
        => DrawForkOption("Get Only Missing Final Crafts##sife",
            "A final craft is not made when enough of it is already held (an HQ copy, while aiming for HQ). Useful for resuming an interrupted list.\n"
          + "Formerly 'Craft Only Missing Final Crafts'. GatherBuddy's name: 'Include final crafts', which there only works with the precraft option on; here it "
          + "works by itself.",
            _list.SkipFinalIfEnough, v =>
            {
                _list.SkipFinalIfEnough = v;
                InvalidateQueueCache();
                InvalidateMaterialCaches();
                InvalidatePresentationCaches();
                GatherBuddy.CraftingListManager.SaveList(_list);
                TriggerQueueRegeneration();
                RefreshInventoryCounts();
            });

    private void DrawGetOnlyMissingPrecrafts()
        => DrawForkOption("Get Only Missing Precrafts##sie",
            "A precraft is not made when enough of it is already held.\nFormerly 'Craft Only Missing Precrafts'. GatherBuddy's name: 'Skip if "
          + "already have enough'.",
            _list.SkipIfEnough, v =>
            {
                _list.SkipIfEnough = v;
                InvalidateQueueCache();
                InvalidateMaterialCaches();
                InvalidatePresentationCaches();
                GatherBuddy.CraftingListManager.SaveList(_list);
                TriggerQueueRegeneration();
                RefreshInventoryCounts();
            });

    private void DrawGetOnlyMissingMaterials()
        => DrawForkOption("Get Only Missing Materials (fork)##cih",
            "On: a run gathers or buys only the materials the bags are short of, as always. Off: it gets the full amounts on top of what "
          + "the bags held when it started, so what was held is still there afterwards; every new run gets the full amounts again.\n"
          + "Formerly 'Count Items Already Held (fork)'. On a gathering list the same option is 'Get Only Missing Items (fork)'.",
            _list.CountHeld, v =>
            {
                _list.CountHeld = v;
                GatherBuddy.CraftingListManager.SaveList(_list);
            });

    // the vendor choices for materials, precrafts and final crafts, and the synthesis; aiming for HQ greys what would give NQ
    private void DrawSourcing()
    {
        var hq     = _list.AimForHq;
        var master = CraftingListDefinition.Master;
        var locked = master != VendorRuns.AsListsSay;
        var byMaster = master == VendorRuns.Off ? ForkChoice.ByMasterOff : master == VendorRuns.EverythingSold ? ForkChoice.ByMasterEverything : "";
        if (hq)
            ForkChoice.Note("Aiming for HQ final crafts: quick synthesis, buying precrafts instead of crafting and buying final crafts are greyed below.");
        if (master == VendorRuns.Off)
            ForkChoice.Note(ForkChoice.MasterOff);
        else if (master == VendorRuns.EverythingSold)
            ForkChoice.Note(ForkChoice.MasterEverything + (hq ? " This list aims for HQ, so its precrafts are bought only when out of reach." : ""));

        ForkChoice.Draw("Materials", "mat", (int)_list.EffectiveMaterials,
        [
            new("Gather all, waiting for windows", "Every material a class can gather is gathered, waiting for a time or weather window when it has one. "
              + "What no class gathers is bought from a gil vendor when one sells it.\nFormerly 'Buy Instead of Waiting (fork)' off. " + MasterSwitch + byMaster, !locked),
            new("Buy instead of waiting", "A material only a time or weather window gives is bought from a gil vendor when one sells it, instead of waiting for the "
              + "window; the rest is gathered.\nFormerly 'Buy Instead of Waiting (fork)'. " + MasterSwitch + byMaster, !locked),
            new("Buy instead of gathering", "Every material a gil vendor sells is bought; what no vendor sells is gathered, and what the vendors could not supply "
              + "is gathered instead.\nFormerly 'Buy Instead of Gathering Too (fork)'. " + MasterSwitch + byMaster, !locked),
        ], i =>
        {
            (_list.BuyInsteadOfWaiting, _list.BuyInsteadOfGathering) = ListRules.MaterialsFlags((Materials)i);
            GatherBuddy.CraftingListManager.SaveList(_list);
        }, DrawGetOnlyMissingMaterials);

        ForkChoice.Draw("Precrafts", "pre", (int)_list.EffectiveBuyPrecrafts,
        [
            new("Craft", $"Every precraft is crafted. One the character cannot start ({Gates}) is tried again at the end of the run when only the level is "
              + "short; for any other reason the run pauses before it sources anything and asks." + byMaster, !locked),
            new("Buy when out of reach", "A precraft the character cannot start now is bought from a gil vendor when one sells it, NQ, and its own materials are "
              + "not sourced; the rest is crafted. " + MasterSwitch + byMaster, !locked),
            new("Buy instead of crafting", "Every precraft a gil vendor sells is bought, NQ, instead of crafted. Greyed while aiming for HQ, since a bought "
              + "precraft is NQ. " + MasterSwitch + byMaster, !hq && !locked),
        ], i =>
        {
            _list.BuyPrecrafts = (BuyCrafts)i;
            SaveAndReplan();
        }, DrawGetOnlyMissingPrecrafts);

        var off = master == VendorRuns.Off;
        ForkChoice.Draw("Final crafts", "fin", (int)_list.EffectiveBuyFinals,
        [
            new("Craft", $"Every final craft is crafted. One the character cannot start ({Gates}) is tried again at the end of the run when only the level is "
              + "short; for any other reason the run pauses before it sources anything and asks." + (off ? byMaster : ""), !off),
            new("Buy when out of reach", "A final craft the character cannot start now is bought from a gil vendor when one sells it, NQ. Greyed while aiming for "
              + "HQ. Pointless on a log list: a bought item is never logged. " + MasterSwitch + (off ? byMaster : ""), !hq && !off),
            new("Buy instead of crafting", "Every final craft a gil vendor sells is bought, NQ, for a list that only wants the items. Greyed while aiming for HQ. "
              + MasterSwitch + (off ? byMaster : ""), !hq && !off),
        ], i =>
        {
            _list.BuyFinals = (BuyCrafts)i;
            SaveAndReplan();
        }, DrawGetOnlyMissingFinals);

        ForkChoice.Draw("Synthesis", "syn", (int)_list.EffectiveSynthesis,
        [
            new("Normal", "Every craft is synthesised normally, with the solver or macro set for it."),
            new("Quick synth precrafts", "Precrafts that allow it are quick-synthesised; final crafts are synthesised normally. Greyed while aiming for HQ, since "
              + "quick synthesis gives NQ.\nGatherBuddy's names: 'Quick synth all' with 'Precrafts only'; formerly 'Quick Synth Precrafts'.", !hq),
            new("Quick synth everything", "Precrafts and final crafts that allow it are quick-synthesised. Greyed while aiming for HQ.\nGatherBuddy's name: "
              + "'Quick synth all'; formerly 'Quick Synth Final Crafts Too'.", !hq),
        ], i =>
        {
            (_list.QuickSynthAll, _list.QuickSynthAllPrecraftsOnly) = ListRules.SynthesisFlags((Synthesis)i);
            SaveAndReplan();
        });
        ImGui.Indent();
        var nqApplies = ListRules.NqOnlyApplies(hq, _list.SynthesisChoice);
        DrawForkOption("Make only NQ when quick synthesising##qsnq",
            "Turn on the game's 'Synthesize NQ items only' for the quick-synthesised crafts.\nGatherBuddy's name: 'Prefer NQ'; formerly 'But Make Only NQ'.",
            nqApplies && _list.QuickSynthAllPreferNQ, v =>
            {
                _list.QuickSynthAllPreferNQ = v;
                SaveAndReplan();
            }, nqApplies);
        ImGui.Unindent();
    }

    // a craft the plan bought, left out or put off is said with the options, or it would just be missing from the queue
    private static List<string> PlanNotes(CraftingListPlan plan)
    {
        var notes = new List<string>();
        if (plan.OutOfReach.Count > 0)
            notes.Add("Out of reach, so the run asks before it starts: " + string.Join("; ", GateRules.Distinct(plan.OutOfReach.Select(o => $"{o.Name} ({o.Why})"))));
        if (plan.BoughtInstead.Count > 0)
            notes.Add("Bought instead of crafted: " + string.Join("; ", plan.BoughtInstead.Select(b => GateRules.Bought(ItemName(b.ItemId), b.Amount, b.Why))));
        if (plan.Deferred.Count > 0)
            notes.Add("Tried again at the end of the run: " + string.Join("; ", GateRules.Distinct(plan.Deferred.Select(d => $"{d.Name} ({d.Why})"))));
        return notes;
    }

    private static string ItemName(uint itemId)
        => Dalamud.GameData.GetExcelSheet<Item>()?.GetRowOrDefault(itemId)?.Name.ExtractText() ?? $"item {itemId}";
}
