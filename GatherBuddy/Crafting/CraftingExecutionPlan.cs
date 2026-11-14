using GatherBuddy.Plugin;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace GatherBuddy.Crafting;

public sealed class CraftingExecutionPlan
{
    private readonly CraftingListDefinition _planningSnapshot;
    private readonly bool _useRetainerCraftableAvailability;

    public int ListId { get; }
    public string ListName { get; }
    public int Version { get; private set; }
    public bool SkipIfEnough { get; }
    public bool SkipFinalIfEnough { get; }
    public bool RetainerRestock { get; }
    public bool CountHeld { get; }
    public bool BuyInsteadOfWaiting { get; }
    public bool BuyInsteadOfGathering { get; }
    public CraftingListPlan ResolvedPlan { get; private set; }

    internal List<CraftingListItem> Queue { get; private set; } = [];
    internal List<CraftingListItem> OriginalRecipes { get; private set; } = [];
    internal Dictionary<uint, int> Materials { get; private set; } = [];
    internal Dictionary<uint, int> Precrafts { get; private set; } = [];
    internal Dictionary<uint, int> RetainerConsumedCraftables { get; private set; } = [];
    internal Dictionary<uint, IngredientQualityDemand> IngredientDemands { get; private set; } = [];
    internal CraftingListDefinition PlanningSnapshot => _planningSnapshot;

    public IReadOnlyList<CraftingListItem> QueueView => Queue;
    public IReadOnlyList<CraftingListItem> OriginalRecipesView => OriginalRecipes;
    public IReadOnlyDictionary<uint, int> MaterialsView => Materials;
    public IReadOnlyDictionary<uint, int> PrecraftsView => Precrafts;
    public IReadOnlyDictionary<uint, int> RetainerConsumedCraftablesView => RetainerConsumedCraftables;
    public IReadOnlyDictionary<uint, IngredientQualityDemand> IngredientDemandsView => IngredientDemands;

    private CraftingExecutionPlan(
        CraftingListDefinition planningSnapshot,
        bool useRetainerCraftableAvailability,
        CraftingListPlan resolvedPlan)
    {
        _planningSnapshot = planningSnapshot;
        _useRetainerCraftableAvailability = useRetainerCraftableAvailability;
        ListId = planningSnapshot.ID;
        ListName = planningSnapshot.Name;
        SkipIfEnough = planningSnapshot.SkipIfEnough;
        SkipFinalIfEnough = planningSnapshot.SkipFinalIfEnough;
        RetainerRestock = planningSnapshot.RetainerRestock;
        CountHeld = planningSnapshot.CountHeld;
        (BuyInsteadOfWaiting, BuyInsteadOfGathering) = ForkLogic.ListRules.MaterialsFlags(planningSnapshot.EffectiveMaterials);
        ApplyResolvedPlan(resolvedPlan);
    }

    public static CraftingExecutionPlan Create(CraftingListDefinition list)
    {
        var planningSnapshot = list.CreateRetainerPlanningSnapshot();
        var useRetainerCraftableAvailability = (planningSnapshot.SkipIfEnough || planningSnapshot.SkipFinalIfEnough)
            && planningSnapshot.RetainerRestock
            && AllaganTools.Enabled;
        var resolvedPlan = planningSnapshot.CreatePlan(useRetainerCraftableAvailability);
        return new CraftingExecutionPlan(planningSnapshot, useRetainerCraftableAvailability, resolvedPlan);
    }

    public bool MatchesList(int listId)
        => ListId == listId;

    public void RefreshForRetainerWithdrawal()
    {
        if (!_useRetainerCraftableAvailability)
        {
            return;
        }

        ApplyResolvedPlan(_planningSnapshot.CreatePlan(true));
    }

    public void RefreshFromCurrentInventory()
        => ApplyResolvedPlan(_planningSnapshot.CreatePlan(false));

    // fork: the same plan again, gates and bags re-read, after the player fixed something at a pause
    public void Replan()
        => ApplyResolvedPlan(_planningSnapshot.CreatePlan(_useRetainerCraftableAvailability));

    private IReadOnlyDictionary<uint, int>? _heldBefore;

    // fork: set once as a run starts, so a later refresh of the plan keeps the same baseline
    public void SourceOnTopOf(IReadOnlyDictionary<uint, int> heldBefore)
    {
        _heldBefore = heldBefore;
        Materials   = ForkLogic.QueueRules.OnTop(ResolvedPlan.Materials, _heldBefore);
    }

    public Dictionary<uint, IngredientQualityDemand> BuildQualityTargetsForItems(IReadOnlyDictionary<uint, int> requestedItems)
    {
        var targets = new Dictionary<uint, IngredientQualityDemand>(requestedItems.Count);
        foreach (var itemId in requestedItems.Keys)
        {
            targets.Add(itemId, IngredientDemands.GetValueOrDefault(itemId));
        }

        foreach (var (itemId, totalNeeded) in requestedItems)
        {
            var target = targets[itemId];
            if (target.Total < totalNeeded)
            {
                targets[itemId] = target.Add(IngredientQualityDemand.FromPreferHQ(totalNeeded - target.Total));
                continue;
            }

            if (target.Total > totalNeeded)
            {
                targets[itemId] = target.ConsumeUnknownQuality(target.Total - totalNeeded, out _);
            }
        }

        return targets;
    }

    [MemberNotNull(nameof(ResolvedPlan))]
    private void ApplyResolvedPlan(CraftingListPlan resolvedPlan)
    {
        Version++;
        ResolvedPlan = resolvedPlan;
        Materials = ForkLogic.QueueRules.OnTop(resolvedPlan.Materials, _heldBefore);
        Precrafts = [with(resolvedPlan.Precrafts)];
        RetainerConsumedCraftables = [with(resolvedPlan.RetainerConsumedCraftables)];
        IngredientDemands = [with(resolvedPlan.IngredientDemands)];
        OriginalRecipes = resolvedPlan.OriginalRecipes.ConvertAll(item => new CraftingListItem(item.RecipeId, item.Quantity)
        {
            IsOriginalRecipe = true,
        });
        Queue = CraftingListQueueBuilder.CreateExpandedQueue(_planningSnapshot, resolvedPlan);
    }
}
