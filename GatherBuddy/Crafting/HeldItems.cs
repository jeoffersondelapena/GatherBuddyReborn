using System;
using System.Collections.Concurrent;
using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.ForkLogic;
using Lumina.Excel.Sheets;

namespace GatherBuddy.Crafting;

public static unsafe class HeldItems
{
    private static readonly ConcurrentDictionary<uint, short> Lowest = new();

    // fork: the game's count leaves collectable copies out unless a collectability is named
    public static int Nq(InventoryManager* inventory, uint itemId)
    {
        var plain = inventory->GetInventoryItemCount(itemId, false, false, false);
        var lowest = LowestCounted(itemId);
        return lowest == 0 ? plain : plain + inventory->GetInventoryItemCount(itemId, false, false, false, lowest);
    }

    private static short LowestCounted(uint itemId)
    {
        if (Lowest.TryGetValue(itemId, out var known))
            return known;
        var collectable = false;
        try
        {
            collectable = Dalamud.GameData.GetExcelSheet<Item>().TryGetRow(itemId, out var item) && item.AlwaysCollectable;
            var firstTier = collectable && RecipeManager.GetRecipeForItem(itemId) is { } recipe ? CraftingStateBuilder.BuildRecipeInfo(recipe).QualityMin1 : 0;
            return Lowest[itemId] = QueueRules.LowestCountedCollectability(collectable, firstTier);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Warning($"[HeldItems] The hand-in rating of item {itemId} could not be read ({ex.Message}); "
              + (collectable ? "any collectable copy of it counts" : "its collectable copies are not counted"));
            return Lowest[itemId] = QueueRules.LowestCountedCollectability(collectable, 0);
        }
    }
}
