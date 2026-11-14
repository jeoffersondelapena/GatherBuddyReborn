using GatherBuddy.AutoGather.Collectables;
using GatherBuddy.Crafting;
using GatherBuddy.ForkLogic;
using GatherBuddy.Helpers;
using GatherBuddy.Plugin;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Linq;

namespace GatherBuddy.Vulcan.Vendors;

public sealed partial class VendorBuyListManager : IDisposable
{
    public enum StartResult
    {
        Started,
        AlreadyRunning,
        AutomationUnavailable,
        WaitingForPreviousInteraction,
        NoList,
        Empty,
        NoPendingEntries,
        VendorDataLoading,
        LocationDataLoading,
        AnotherPurchaseRunning,
    }
    private readonly record struct VendorExecutionGroup(uint NpcId, VendorMenuShopType MenuShopType, uint ShopId);
    public readonly record struct VendorTargetRequest(uint ItemId, uint TargetQuantity);
    private readonly record struct PendingEntrySelection(
        VendorBuyListEntry Entry,
        VendorShopEntry LiveEntry,
        VendorNpc Vendor,
        VendorNpcLocation Location,
        uint RemainingQuantity,
        int PriorityBucket,
        float DistanceSquared,
        uint RouteAetheryteId,
        int ListIndex,
        int TeleportCost);
    private readonly record struct VendorOrderingContext(uint TerritoryId, Vector3 Position, bool HasPosition, uint RouteAetheryteId);
    private enum PurchaseContextResolutionResult
    {
        Success,
        RetryableFailure,
        SkippableFailure,
    }
    private enum SameVendorContinuationResult
    {
        Started,
        NoCompatibleEntry,
        Failed,
    }
    private static readonly TimeSpan ShopCloseRetryDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ShopCloseTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShopCloseBlockerLogDelay = TimeSpan.FromSeconds(1);
    private const string DefaultVendorBuyListName = "Default";

    private Guid? _activeEntryId;
    private Guid? _runningListId;
    private bool     _homeAfterRun;
    private KeepRules.Run? _keepRun;
    private bool           _divided;
    private bool           _retainerPart;
    private string?        _pausedFor;
    private bool           _setOut;
    private bool     _homePending;
    private DateTime _homePendingSince;
    private bool _isRunning;
    private bool _waitingForShopClose;
    private bool _waitingForCancelledPurchase;
    private DateTime _shopCloseStartTime = DateTime.MinValue;
    private DateTime _lastShopCloseAttemptTime = DateTime.MinValue;
    private DateTime _lastShopCloseBlockerLogTime = DateTime.MinValue;
    private VendorExecutionGroup? _currentExecutionVendor;
    private readonly HashSet<Guid> _skippedEntryIds = [];
    private readonly Dictionary<Guid, string> _skipNotes = new();
    private readonly HashSet<Guid> _partiallyFulfilledEntryIds = [];
    private VendorPurchaseConstraints? _purchaseConstraints;
    private bool _runHitScripReserveLimit;
    private string _statusText = string.Empty;

    // fork: a crafting run buys on a list kept out of the settings, so it is never saved, shown, or left behind
    public enum RunPurchaseOutcome
    {
        None,
        Running,
        Finished,
        BagsFull,
        Failed,
        Stopped,
    }

    // static: upstream's GetList is static and has to find it; there is one manager
    private static VendorBuyListDefinition? _runList;
    private readonly List<string> _runNotBought = new();

    public RunPurchaseOutcome RunPurchase { get; private set; }
    public string RunPurchaseDetail { get; private set; } = string.Empty;

    public VendorBuyListManager()
    {
        EnsureVendorCachesAvailable();
        EnsureListState();
        GatherBuddy.VendorPurchaseManager.PurchaseFinished += OnPurchaseFinished;
    }

    public static IReadOnlyList<VendorBuyListDefinition> Lists
        => GatherBuddy.Config.VendorBuyLists;

    public static VendorBuyListDefinition? ActiveList
        => GetActiveList();

    public static IReadOnlyList<VendorBuyListEntry> Entries
        => ActiveList?.Entries ?? (IReadOnlyList<VendorBuyListEntry>)[];

    public bool IsRunning
        => _isRunning;

    public bool IsBusy
        => _isRunning || _waitingForShopClose || _waitingForCancelledPurchase || _activeEntryId.HasValue;

    public Guid? ActiveEntryId
        => _activeEntryId;

    public string? RunningListName
        => _isRunning && _runningListId is { } id ? GetList(id)?.Name : null;

    public Guid? RunningListId
        => _runningListId;

    public static string ActiveListName
        => ActiveList?.Name ?? DefaultVendorBuyListName;

    public string StatusText
        => _statusText;

    public bool LastRunHitScripReserveLimit { get; private set; }

    internal KeepRules.Run? KeepRun
        => _keepRun;

    // fork: whether this run started a purchase or walked to a bell; until it has, it ends or pauses where it was started
    internal bool SetOut
        => _setOut;

    public bool BuyingPaused
        => _pausedFor != null;

    // fork: a failure inside the entry loops now pauses instead of ending the run, so the loops stop on either
    private bool Going
        => _isRunning && _pausedFor == null;

    public void Dispose()
    {
        Stop();
        GatherBuddy.VendorPurchaseManager.PurchaseFinished -= OnPurchaseFinished;
    }

    public void Update()
    {
        EnsureVendorCachesAvailable();
        if (_homePending)
            UpdateHomeTrip();
        if (_retainerPart && _isRunning && !_waitingForShopClose)
        {
            var holding = RetainerStage.BuyList.Hold(out var retainerStatus);
            _setOut |= RetainerStage.BuyList.Moved;
            if (holding)
            {
                _statusText = retainerStatus;
                return;
            }

            _retainerPart = false;
            TryStartNextEntry();
            return;
        }
        if (!_waitingForShopClose)
        {
            return;
        }

        var blocker = VendorInteractionHelper.GetVendorExitBlocker();
        if (blocker == null)
        {
            ResetShopCloseWaitState();
            if (_isRunning)
            {
                TryStartNextEntry();
            }

            return;
        }

        if (DateTime.UtcNow - _lastShopCloseAttemptTime >= ShopCloseRetryDelay)
        {
            if (VendorInteractionHelper.TryExitVendorInteraction())
            {
                _lastShopCloseAttemptTime = DateTime.UtcNow;
            }
        }

        if (DateTime.UtcNow - _lastShopCloseBlockerLogTime >= ShopCloseBlockerLogDelay)
        {
            GatherBuddy.Log.Debug($"[VendorBuyListManager] Waiting for vendor interaction to close: {blocker}");
            _lastShopCloseBlockerLogTime = DateTime.UtcNow;
        }

        if (DateTime.UtcNow - _shopCloseStartTime <= ShopCloseTimeout)
        {
            return;
        }

        LastRunHitScripReserveLimit = _runHitScripReserveLimit;
        ResetShopCloseWaitState();
        GatherBuddy.Log.Error($"[VendorBuyListManager] Timed out leaving the previous vendor interaction. Last blocker: {blocker}");
        if (_isRunning && _homeAfterRun)
        {
            if (_pausedFor == null)
                PauseRun("it timed out leaving the vendor", closeShop: false);
            return;
        }

        NoteRunPurchase(RunPurchaseOutcome.Failed, "it timed out leaving the previous vendor");
        ResetExecutionState();
        _statusText = "Timed out leaving the previous vendor interaction.";
        Communicator.PrintRun("[GatherBuddyReborn] Timed out leaving the previous vendor interaction.");
    }

    public static void OpenWindow()
        => GatherBuddy.VendorBuyListWindow?.Open();

    public static bool CanAddSupportedItem(uint itemId)
    {
        EnsureVendorCachesAvailable();
        return VendorShopResolver.IsInitialized
            && TryResolveDefaultEntry(itemId, out _, out _);
    }

    public VendorBuyListDefinition CreateList(string name = DefaultVendorBuyListName, bool setActive = true)
    {
        EnsureListState();

        var list = new VendorBuyListDefinition
        {
            Name = MakeUniqueListName(name),
        };
        GatherBuddy.Config.VendorBuyLists.Add(list);
        if (setActive)
        {
            GatherBuddy.Config.ActiveVendorBuyListId = list.Id;
        }

        GatherBuddy.Config.Save();

        if (!IsBusy)
        {
            _statusText = $"Created vendor list '{list.Name}'.";
        }

        GatherBuddy.Log.Information($"[VendorBuyListManager] Created vendor list '{list.Name}'");
        return list;
    }

    public bool SetActiveList(Guid listId)
    {
        EnsureListState();
        if (IsBusy)
        {
            return false;
        }

        if (GetList(listId) == null)
        {
            return false;
        }

        if (GatherBuddy.Config.ActiveVendorBuyListId == listId)
        {
            return true;
        }

        GatherBuddy.Config.ActiveVendorBuyListId = listId;
        GatherBuddy.Config.Save();
        _statusText = $"Selected vendor list '{ActiveListName}'.";
        return true;
    }

    public bool RenameList(Guid listId, string name)
    {
        EnsureListState();
        if (IsBusy)
        {
            return false;
        }

        var list = GetList(listId);
        if (list == null)
        {
            return false;
        }

        var updatedName = MakeUniqueListName(name, listId);
        if (list.Name.Equals(updatedName, StringComparison.Ordinal))
        {
            return true;
        }

        list.Name = updatedName;
        GatherBuddy.Config.Save();
        _statusText = $"Renamed vendor list to '{updatedName}'.";
        GatherBuddy.Log.Information($"[VendorBuyListManager] Renamed vendor list {listId} to '{updatedName}'");
        return true;
    }

    public bool DeleteList(Guid listId)
    {
        EnsureListState();
        if (IsBusy || GatherBuddy.Config.VendorBuyLists.Count <= 1)
        {
            return false;
        }

        var list = GetList(listId);
        if (list == null)
        {
            return false;
        }

        GatherBuddy.Config.VendorBuyLists.Remove(list);
        if (GatherBuddy.Config.ActiveVendorBuyListId == listId)
        {
            GatherBuddy.Config.ActiveVendorBuyListId = GatherBuddy.Config.VendorBuyLists[0].Id;
        }

        GatherBuddy.Config.Save();

        _statusText = $"Deleted vendor list '{list.Name}'.";
        GatherBuddy.Log.Information($"[VendorBuyListManager] Deleted vendor list '{list.Name}'");
        return true;
    }

    public bool TryAddTarget(VendorShopEntry entry, VendorNpc vendor, uint targetQuantity, bool openWindow = true, bool announce = false)
        => TryAddTarget(GetOrCreateActiveList(), entry, vendor, targetQuantity, false, openWindow, announce);

    public bool TryAddTarget(Guid listId, VendorShopEntry entry, VendorNpc vendor, uint targetQuantity, bool selectList = false,
        bool openWindow = true, bool announce = false)
    {
        EnsureListState();
        var list = GetList(listId);
        if (list == null)
        {
            return false;
        }

        return TryAddTarget(list, entry, vendor, targetQuantity, selectList, openWindow, announce);
    }

    public bool TryIncrementTarget(uint itemId, uint amount = 1, bool openWindow = true, bool announce = false)
        => TryIncrementTarget(GetOrCreateActiveList(), itemId, amount, false, openWindow, announce);

    public bool TryIncrementTarget(Guid listId, uint itemId, uint amount = 1, bool selectList = false, bool openWindow = true, bool announce = false)
    {
        EnsureListState();
        var list = GetList(listId);
        if (list == null)
        {
            return false;
        }

        return TryIncrementTarget(list, itemId, amount, selectList, openWindow, announce);
    }

    public bool TrySetTarget(Guid listId, uint itemId, uint targetQuantity, bool selectList = false, bool openWindow = true, bool announce = false)
        => TrySetTargets(listId, [new VendorTargetRequest(itemId, targetQuantity)], selectList, openWindow, announce) > 0;

    public int TrySetTargets(Guid listId, IReadOnlyList<VendorTargetRequest> requests, bool selectList = false, bool openWindow = true,
        bool announce = false)
    {
        EnsureListState();
        var list = GetList(listId);
        if (list == null)
        {
            return 0;
        }

        return TrySetTargets(list, requests, selectList, openWindow, announce);
    }

    public void UpdateTargetQuantity(Guid entryId, uint targetQuantity)
    {
        if (!TryFindEntry(entryId, out var list, out var entry) || list == null || entry == null)
        {
            return;
        }

        var clamped = Math.Max(1u, targetQuantity);
        if (entry.TargetQuantity == clamped)
        {
            return;
        }

        entry.TargetQuantity = clamped;
        GatherBuddy.Config.Save();

        if (!IsBusy)
        {
            _statusText = $"{entry.ItemName} target set to {entry.TargetQuantity:N0} in '{list.Name}'.";
        }
    }

    public bool SetEntryEnabled(Guid entryId, bool enabled)
    {
        if (IsBusy)
        {
            GatherBuddy.Log.Debug($"[VendorBuyListManager] Ignoring enabled-state update for vendor buy list entry {entryId} because the manager is busy.");
            return false;
        }

        if (!TryFindEntry(entryId, out var list, out var entry) || list == null || entry == null)
        {
            GatherBuddy.Log.Debug($"[VendorBuyListManager] Could not find vendor buy list entry {entryId} while updating its enabled state.");
            return false;
        }

        if (entry.Enabled == enabled)
        {
            return true;
        }

        entry.Enabled = enabled;
        GatherBuddy.Config.Save();
        _statusText = $"{(enabled ? "Enabled" : "Disabled")} {entry.ItemName} in '{list.Name}'.";
        return true;
    }

    public bool UpdateEntryVendor(Guid entryId, VendorNpc vendor)
    {
        if (IsBusy)
        {
            return false;
        }

        if (!TryFindEntry(entryId, out var list, out var entry) || list == null || entry == null)
        {
            return false;
        }

        if (!TryResolveLiveEntry(entry, out var liveEntry, out _, out _) || liveEntry == null)
        {
            GatherBuddy.Log.Debug($"[VendorBuyListManager] Could not resolve live vendor options for {entry.ItemName} while updating the vendor.");
            return false;
        }

        var selectedVendor = liveEntry.Npcs.Find(npc => VendorPreferenceHelper.MatchesVendor(npc, vendor));
        if (selectedVendor == null)
        {
            GatherBuddy.Log.Debug($"[VendorBuyListManager] Could not find vendor {vendor.NpcId}/{vendor.MenuShopType}/{vendor.ShopId}/{vendor.SourceShopId}:{vendor.ShopItemIndex} for {entry.ItemName} while updating the vendor.");
            return false;
        }
        if (MatchesVendor(entry, selectedVendor))
        {
            return true;
        }

        var existing = FindMatchingEntry(list, liveEntry, selectedVendor, entry.Id);
        if (existing != null)
        {
            var mergedTargetQuantity = Math.Max(existing.TargetQuantity, entry.TargetQuantity);
            UpdateEntry(existing, liveEntry, selectedVendor, mergedTargetQuantity);
            existing.Enabled |= entry.Enabled;
            list.Entries.Remove(entry);
            GatherBuddy.Config.Save();
            _statusText = $"Merged {entry.ItemName} onto vendor '{selectedVendor.Name}' in '{list.Name}'.";
            return true;
        }

        UpdateEntry(entry, liveEntry, selectedVendor, entry.TargetQuantity);
        GatherBuddy.Config.Save();
        _statusText = $"Changed {entry.ItemName} to vendor '{selectedVendor.Name}' in '{list.Name}'.";
        return true;
    }

    public void RemoveEntry(Guid entryId)
    {
        if (!TryFindEntry(entryId, out var list, out var entry) || list == null || entry == null)
        {
            return;
        }

        if (_isRunning && _activeEntryId == entryId)
        {
            Stop();
        }

        var removed = list.Entries.Remove(entry);
        if (!removed)
        {
            return;
        }

        GatherBuddy.Config.Save();
        if (!IsBusy)
        {
            _statusText = $"Removed {entry.ItemName} from '{list.Name}'.";
        }
    }

    public void Clear()
    {
        var list = ActiveList;
        if (list == null)
        {
            return;
        }

        Stop();
        if (list.Entries.Count == 0)
        {
            return;
        }

        list.Entries.Clear();
        GatherBuddy.Config.Save();
        _statusText = $"Cleared vendor list '{list.Name}'.";
    }

    public StartResult Start(Guid? listId = null, VendorPurchaseConstraints? purchaseConstraints = null, bool homeAfterRun = false)
    {
        EnsureListState();
        if (_isRunning)
        {
            return StartResult.AlreadyRunning;
        }

        _homeAfterRun = homeAfterRun;
        _homePending  = false;
        _setOut       = false;
        if (!VendorAutomationRequirements.IsAvailable)
        {
            _statusText = VendorAutomationRequirements.UnavailableStatusText;
            return StartResult.AutomationUnavailable;
        }
        _skippedEntryIds.Clear();
        _skipNotes.Clear();
        _partiallyFulfilledEntryIds.Clear();
        _purchaseConstraints = purchaseConstraints;
        _runHitScripReserveLimit = false;
        LastRunHitScripReserveLimit = false;
        var activeList = listId.HasValue
            ? GetList(listId.Value)
            : ActiveList;
        if (activeList == null)
        {
            _statusText = "No vendor list is available.";
            return StartResult.NoList;
        }

        if (_waitingForShopClose)
        {
            _isRunning = true;
            _runningListId = activeList.Id;
            _keepRun ??= BeginKeep(activeList);
            Divide(activeList.Name);
            BeginRetainers(activeList);
            _statusText = $"Leaving the previous vendor interaction for '{activeList.Name}'.";
            return StartResult.WaitingForPreviousInteraction;
        }

        if (activeList.Entries.Count == 0)
        {
            _statusText = $"Vendor list '{activeList.Name}' is empty.";
            return StartResult.Empty;
        }

        if (GetPendingEntryCount(activeList) == 0)
        {
            _statusText = $"Vendor list '{activeList.Name}' has no enabled pending entries.";
            return StartResult.NoPendingEntries;
        }

        if (!VendorShopResolver.IsInitialized)
        {
            EnsureVendorCachesAvailable();
            _statusText = "Vendor data is still loading.";
            return StartResult.VendorDataLoading;
        }

        if (!VendorNpcLocationCache.IsInitialized)
        {
            EnsureVendorCachesAvailable();
            _statusText = VendorNpcLocationCache.IsInitializing
                ? "Vendor location data is still loading."
                : "Vendor location data is not ready yet.";
            return StartResult.LocationDataLoading;
        }

        if (GatherBuddy.VendorPurchaseManager.IsRunning)
        {
            _statusText = "Another vendor purchase is already running.";
            return StartResult.AnotherPurchaseRunning;
        }
        _currentExecutionVendor = null;

        _isRunning = true;
        _runningListId = activeList.Id;
        _keepRun ??= BeginKeep(activeList);
        Divide(activeList.Name);
        BeginRetainers(activeList);
        _waitingForCancelledPurchase = false;
        _statusText = $"Starting vendor list '{activeList.Name}'...";
        TryStartNextEntry();
        return StartResult.Started;
    }

    // what the crafting run buys are materials it will use up, not what its list counts toward, so they get no green mark
    private KeepRules.Run? BeginKeep(VendorBuyListDefinition list)
        => ReferenceEquals(list, _runList)
            ? null
            : KeepMarks.BeginRun(list.Name, "bought", list.Entries.Where(e => e.Enabled).Select(e => (e.ItemId, (int)Math.Min(e.TargetQuantity, int.MaxValue))));

    // fork: only a run started from its window; a crafting run's own buying and collectable scrip buys never visit a bell
    private void BeginRetainers(VendorBuyListDefinition list)
    {
        RetainerStage.BuyList.Begin(_homeAfterRun && list.RetainerRestock
            ? list.Entries.Where(e => GetRemainingQuantity(e) > 0)
                .GroupBy(e => e.ItemId)
                .ToDictionary(g => g.Key, g => (int)Math.Min(g.Max(e => (long)e.TargetQuantity), int.MaxValue))
            : new());
        _retainerPart = RetainerStage.BuyList.Active;
    }

    // gil shops only: a run never spends seals or scrips on its own
    public StartResult StartForRun(string name, IReadOnlyList<VendorTargetRequest> targets, out List<uint> noVendor)
    {
        noVendor = new List<uint>();
        if (IsBusy)
            return StartResult.AlreadyRunning;
        _setOut = false;
        if (!VendorShopResolver.IsInitialized)
        {
            EnsureVendorCachesAvailable();
            return StartResult.VendorDataLoading;
        }
        if (!VendorNpcLocationCache.IsInitialized)
        {
            EnsureVendorCachesAvailable();
            return StartResult.LocationDataLoading;
        }

        var list = new VendorBuyListDefinition { Name = name };
        foreach (var request in targets)
        {
            if (!TryResolveDefaultEntry(request.ItemId, out var liveEntry, out var vendor, gilOnly: true)
             || !TrySetResolvedTarget(list, liveEntry, vendor, request.TargetQuantity))
                noVendor.Add(request.ItemId);
        }
        if (list.Entries.Count == 0)
            return StartResult.Empty;

        _runList = list;
        _runNotBought.Clear();
        RunPurchaseDetail = string.Empty;
        RunPurchase       = RunPurchaseOutcome.Running;
        var result = Start(list.Id);
        if (result is not (StartResult.Started or StartResult.WaitingForPreviousInteraction))
        {
            _runList    = null;
            RunPurchase = RunPurchaseOutcome.None;
        }

        return result;
    }

    public static string WhyNoVendor(uint itemId)
    {
        var entries  = VendorShopResolver.GilShopEntries.Where(e => e.ItemId == itemId).ToList();
        var sellers  = entries.SelectMany(e => e.Npcs).Select(n => n.Name).Where(n => n.Length > 0).Distinct().ToList();
        var quest    = string.Empty;
        if (sellers.Count > 0 && entries.All(e => e.Npcs.All(n => ShopGates.Locked(n.ShopId, itemId, out quest))))
            return ForkLogic.PurchaseRules.NoVendor(sellers, ForkLogic.PurchaseRules.NoVendorCause.Quest, quest);
        var workable = entries.Any(e => e.Npcs.Any(n => VendorPurchaseManager.IsPurchaseSupported(e, n)));
        return ForkLogic.PurchaseRules.NoVendor(sellers,
            workable ? ForkLogic.PurchaseRules.NoVendorCause.LeftOut : ForkLogic.PurchaseRules.NoVendorCause.ShopKind);
    }

    // the run's own Pause or Stop: nothing is reported back, the run already knows
    public void CancelRunPurchase()
    {
        RunPurchase = RunPurchaseOutcome.None;
        if (_runList != null && _runningListId == _runList.Id)
            Stop();
        _runList = null;
        _runNotBought.Clear();
    }

    public (RunPurchaseOutcome Outcome, string Detail, List<string> NotBought) TakeRunPurchase()
    {
        var taken = (RunPurchase, RunPurchaseDetail, _runNotBought.ToList());
        RunPurchase       = RunPurchaseOutcome.None;
        RunPurchaseDetail = string.Empty;
        _runNotBought.Clear();
        _runList = null;
        return taken;
    }

    private bool RunningRunPurchase
        => _runList != null && _runningListId == _runList.Id;

    private void NoteRunPurchase(RunPurchaseOutcome outcome, string detail = "")
    {
        if (!RunningRunPurchase)
            return;

        RunPurchase       = outcome;
        RunPurchaseDetail = detail;
    }

    public void Stop()
    {
        if (!_isRunning && !_waitingForCancelledPurchase && _activeEntryId == null && !_waitingForShopClose)
        {
            return;
        }

        var shouldStopPurchase = _activeEntryId.HasValue && GatherBuddy.VendorPurchaseManager.IsRunning;
        ResetExecutionState();
        _statusText = "Vendor list stopped.";
        _activeEntryId = null;
        _waitingForCancelledPurchase = shouldStopPurchase;

        if (shouldStopPurchase)
        {
            GatherBuddy.VendorPurchaseManager.Stop();
        }
        else if (!_waitingForShopClose)
        {
            BeginShopCloseTransition("Vendor list stopped.");
        }
    }

    public static int GetPendingEntryCount()
        => GetPendingEntryCount(ActiveList);

    public static uint GetRemainingQuantity(VendorBuyListEntry entry)
    {
        if (!entry.Enabled)
        {
            return 0;
        }

        var currentCount = (uint)Math.Max(0, HeldCount(entry.ItemId));
        return entry.TargetQuantity > currentCount
            ? entry.TargetQuantity - currentCount
            : 0;
    }

    public static bool TryResolveLiveEntry(VendorBuyListEntry entry, out VendorShopEntry? liveEntry, out VendorNpc? vendor, out VendorNpcLocation? location)
    {
        liveEntry = null;
        vendor = null;
        location = null;
        var candidates = GetMatchingCandidates(entry);
        if (candidates.Count == 0)
        {
            return false;
        }

        liveEntry = candidates.Find(candidate => candidate.Npcs.Exists(npc =>
                MatchesVendor(entry, npc)))
            ?? candidates.Find(candidate => candidate.Npcs.Exists(npc =>
                MatchesVendor(entry, npc, false)))
            ?? candidates.Find(candidate => candidate.Npcs.Exists(npc => VendorPurchaseManager.IsPurchaseSupported(candidate, npc)))
            ?? candidates[0];

        var resolvedLiveEntry = liveEntry;
        var supportedVendors = VendorDevExclusions.GetSelectableNpcs(
                GetPurchasableNpcs(resolvedLiveEntry),
                "resolving a vendor buy list entry",
                entry.ItemName);
        if (supportedVendors.Count == 0)
        {
            return false;
        }

        vendor = FindMatchingVendor(supportedVendors, entry, true)
            ?? FindMatchingVendor(supportedVendors, entry, false)
            ?? VendorPreferenceHelper.ResolvePreferredNpc(resolvedLiveEntry, supportedVendors)
            ?? VendorPreferenceHelper.ResolvePreferredNpc(entry, supportedVendors)
            ?? supportedVendors[0];
        if (vendor == null)
        {
            return false;
        }

        location = VendorNpcLocationCache.TryGetFirstLocation(vendor.NpcId) ?? WhereItStands(vendor);
        if (location == null)
        {
            var fallbackVendor = VendorPreferenceHelper.ResolvePreferredNpc(resolvedLiveEntry, supportedVendors)
                ?? VendorPreferenceHelper.ResolvePreferredNpc(entry, supportedVendors)
                ?? supportedVendors[0];
            if (fallbackVendor != null)
            {
                vendor = fallbackVendor;
                location = VendorNpcLocationCache.TryGetFirstLocation(vendor.NpcId) ?? WhereItStands(vendor);
            }
        }

        return true;
    }

    // fork: a vendor hired into a house is placed nowhere in the game data, but one in sight can still be walked to
    private static VendorNpcLocation? WhereItStands(VendorNpc vendor)
    {
        if (!LiveNpcs.TryGet(vendor.NpcId, out var position))
            return null;

        var territory = Dalamud.ClientState.TerritoryType;
        var map       = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territory)?.Map.RowId ?? 0;
        return new VendorNpcLocation(vendor.NpcId, vendor.Name, territory, map, position, VendorNpcLocationSource.Unknown);
    }

    public static int HeldCount(uint itemId)
        => ItemHelper.GetHeldItemCount(itemId);

    public static int GetPendingEntryCount(VendorBuyListDefinition? list)
    {
        if (list == null)
        {
            return 0;
        }

        var count = 0;
        foreach (var entry in list.Entries)
        {
            if (GetRemainingQuantity(entry) > 0)
            {
                ++count;
            }
        }

        return count;
    }

    public static List<VendorBuyListDefinition> GetListsByCreation(bool newestFirst)
    {
        var lists = GatherBuddy.Config.VendorBuyLists;
        var sorted = new List<VendorBuyListDefinition>(lists.Count);
        foreach (var list in lists)
        {
            var index = sorted.Count;
            while (index > 0 && (newestFirst ? sorted[index - 1].CreatedAt < list.CreatedAt : sorted[index - 1].CreatedAt > list.CreatedAt))
            {
                --index;
            }

            sorted.Insert(index, list);
        }

        return sorted;
    }

    internal static List<VendorNpc> GetPurchasableNpcs(VendorShopEntry entry)
    {
        var npcs = new List<VendorNpc>(entry.Npcs.Count);
        foreach (var npc in entry.Npcs)
        {
            if (VendorPurchaseManager.IsPurchaseSupported(entry, npc))
            {
                npcs.Add(npc);
            }
        }

        return npcs;
    }

    // a buy run started from its window is a run of its own; collectable scrip purchases happen inside another run
    private void Divide(string listName)
    {
        if (!_homeAfterRun || _divided)
            return;

        RunChat.Begin(TextRules.KindLabel(TextRules.BuyList, listName));
        _divided = true;
    }

    public bool HomeTripPending
        => _homePending;

    private void ResetExecutionState()
    {
        if (RunPurchase == RunPurchaseOutcome.Running)
            NoteRunPurchase(RunPurchaseOutcome.Stopped);
        KeepMarks.EndRun(_keepRun);
        _keepRun = null;
        RetainerStage.BuyList.Reset();
        _retainerPart = false;
        _pausedFor    = null;
        if (_divided)
            RunChat.End();
        _divided = false;
        _isRunning = false;
        _activeEntryId = null;
        _runningListId = null;
        _currentExecutionVendor = null;
        _skippedEntryIds.Clear();
        _skipNotes.Clear();
        _partiallyFulfilledEntryIds.Clear();
        _purchaseConstraints = null;
        _runHitScripReserveLimit = false;
    }

    private bool IsDeferredForCurrentRun(VendorBuyListEntry entry)
        => _skippedEntryIds.Contains(entry.Id) || _partiallyFulfilledEntryIds.Contains(entry.Id);

    private void SkipEntryForCurrentRun(VendorBuyListEntry entry, string message, bool announceFailure)
    {
        if (!_skippedEntryIds.Add(entry.Id))
        {
            return;
        }

        _skipNotes[entry.Id] = $"{entry.ItemName} ({message.Split(". ")[0].TrimEnd('.')})";
        GatherBuddy.Log.Debug($"[VendorBuyListManager] Skipping {entry.ItemName} for the current vendor-list run: {message}");
        if (announceFailure)
        {
            Communicator.PrintError($"[GatherBuddyReborn] {message}");
        }
    }

    private void MarkEntryPartiallyFulfilledForCurrentRun(VendorBuyListEntry entry, string message)
    {
        if (!_partiallyFulfilledEntryIds.Add(entry.Id))
        {
            return;
        }

        GatherBuddy.Log.Debug($"[VendorBuyListManager] Deferring the remaining target for {entry.ItemName} until a future vendor-list run after a partial purchase: {message}");
    }

    private static unsafe bool BagsFull()
    {
        var inventory = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance();
        return inventory != null && inventory->GetEmptySlotsInBag() == 0;
    }

    // fork: with no free slot every later entry would only time out in turn, and what is already bought must not be sold to make room
    private void StopForFullInventory()
    {
        if (RunningRunPurchase)
        {
            NoteRunPurchase(RunPurchaseOutcome.BagsFull);
            LastRunHitScripReserveLimit = _runHitScripReserveLimit;
            ResetExecutionState();
            BeginShopCloseTransition("Stopped: your inventory is full.");
            return;
        }

        if (_homeAfterRun)
        {
            PauseRun(PurchaseRules.BagsFull);
            return;
        }

        Communicator.PrintRun("[GatherBuddy] Buy run stopped: your inventory is full. Run the list again after making room; "
          + "it only buys what is still missing (fork).");
        KeepMarks.EndRun(_keepRun);
        _keepRun = null;
        LastRunHitScripReserveLimit = _runHitScripReserveLimit;
        ResetExecutionState();
        Dalamud.ToastGui.ShowNormal("GatherBuddy: buy run stopped, inventory full");
        BeginShopCloseTransition("Stopped: your inventory is full.");
    }

    // fork: a run started from its window pauses like the other runs; collectable scrip buys happen inside another run and still stop
    private void PauseRun(string why, bool closeShop = true)
    {
        _pausedFor              = why;
        _activeEntryId          = null;
        _currentExecutionVendor = null;
        var missing = GetExecutionList() is { } list ? StillMissing(list) : [];
        Communicator.PrintRun(TextRules.RunStopped(TextRules.BuyList, why));
        ForkTrace.Info($"buy run paused: {why}; still missing: {(missing.Count == 0 ? "nothing" : string.Join(", ", missing))}");
        if (missing.Count > 0)
            ForkChat.List("Still missing:", missing, 12);
        KeepMarks.MarkPause(_keepRun, []);
        if (_setOut)
            PauseHome.Request("buying");
        else
            ForkTrace.Info("buy run paused before it went anywhere, so it stays where it was started");
        Dalamud.ToastGui.ShowNormal($"GatherBuddy: buy run paused, {why}");
        if (closeShop)
            BeginShopCloseTransition($"Paused: {why}");
        else
            _statusText = $"Paused: {why}";
    }

    private List<string> StillMissing(VendorBuyListDefinition list)
        => list.Entries.Where(e => GetRemainingQuantity(e) > 0)
            .Select(e => _skipNotes.TryGetValue(e.Id, out var note) ? note : $"{e.ItemName} ({GetRemainingQuantity(e)} still missing)")
            .ToList();

    // what was skipped or cut short is tried again, as pressing Start again would
    public void Resume()
    {
        if (_pausedFor == null || !_isRunning)
            return;

        ForkTrace.Info("buy run resumed");
        _pausedFor = null;
        _skippedEntryIds.Clear();
        _skipNotes.Clear();
        _partiallyFulfilledEntryIds.Clear();
        _statusText = "Resuming the vendor list...";
        if (!_waitingForShopClose)
            TryStartNextEntry();
    }

    private void FailCurrentRun(string message)
    {
        if (_homeAfterRun && GetExecutionList() != null)
        {
            PauseRun(message.TrimEnd('.'));
            return;
        }

        NoteRunPurchase(RunPurchaseOutcome.Failed, message);
        LastRunHitScripReserveLimit = _runHitScripReserveLimit;
        ResetExecutionState();
        _statusText = message;
        QueueHomeTrip();
    }

    // fork: a buy run started from its window ends at home like every other run; collectable scrip buys are mid-run and stay
    private void QueueHomeTrip()
    {
        if (!_homeAfterRun || !GatherBuddy.Config.AutoGatherConfig.GoHomeWhenDone)
            return;

        if (!_setOut)
        {
            ForkTrace.Info("buy run: it never set out, so it stays where it was started");
            _homeAfterRun = false;
            return;
        }

        _homeAfterRun     = false;
        _homePending      = true;
        _homePendingSince = DateTime.UtcNow;
    }

    private void UpdateHomeTrip()
    {
        if (_isRunning || _waitingForShopClose)
            return;

        if (DateTime.UtcNow - _homePendingSince > TimeSpan.FromSeconds(30))
        {
            _homePending = false;
            ForkTrace.Info("go home (after buy run): the vendor window did not close in 30 s, staying put");
            return;
        }

        if (VendorInteractionHelper.GetVendorExitBlocker() != null)
        {
            if (DateTime.UtcNow - _lastShopCloseAttemptTime >= ShopCloseRetryDelay && VendorInteractionHelper.TryExitVendorInteraction())
                _lastShopCloseAttemptTime = DateTime.UtcNow;
            return;
        }

        if (HomeNavigationHelper.TryStartReturnHome(out var error, "after buy run"))
            _homePending = false;
        else if (error != null)
        {
            _homePending = false;
            ForkTrace.Info($"go home (after buy run): {error}");
        }
    }

    private void FinishCurrentRun(VendorBuyListDefinition list)
    {
        if (RunningRunPurchase)
        {
            _runNotBought.Clear();
            _runNotBought.AddRange(StillMissing(list));
            NoteRunPurchase(RunPurchaseOutcome.Finished);
        LastRunHitScripReserveLimit = _runHitScripReserveLimit;
        ResetExecutionState();
            _statusText = $"Bought what '{list.Name}' needs.";
            return;
        }

        if (_homeAfterRun && StillMissing(list) is { Count: > 0 } missing)
        {
            PauseRun(PurchaseRules.NotBought(missing.Count));
            return;
        }

        var keepRun = _keepRun;
        _keepRun = null;
        var skippedCount = _skippedEntryIds.Count;
        var partiallyFulfilledCount = _partiallyFulfilledEntryIds.Count;
        var notBought = _skipNotes.Values.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        LastRunHitScripReserveLimit = _runHitScripReserveLimit;
        ResetExecutionState();
        QueueHomeTrip();
        if (skippedCount == 0 && partiallyFulfilledCount == 0)
        {
            _statusText = $"Vendor list '{list.Name}' complete.";
            GatherBuddy.Log.Information($"[VendorBuyListManager] Vendor list '{list.Name}' complete.");
            Communicator.Print($"[GatherBuddyReborn] Vendor list '{list.Name}' complete.");
            Communicator.PrintRun($"[GatherBuddy] Run finished: all {list.Entries.Count(e => e.Enabled)} item(s) bought (fork).",
                TextRules.KindLabel(TextRules.BuyList, list.Name), Communicator.Tone.Good);
            KeepMarks.EndRun(keepRun);
            Dalamud.ToastGui.ShowNormal("GatherBuddy: buy run finished");
            return;
        }
        if (notBought.Count > 0)
            ForkChat.List(TextRules.WithRunLabel($"Run finished: {notBought.Count} item(s) not fully bought:", TextRules.KindLabel(TextRules.BuyList, list.Name)),
                notBought, 12);
        Dalamud.ToastGui.ShowNormal($"GatherBuddy: buy run finished, {skippedCount + partiallyFulfilledCount} not fully bought");
        var resultParts = new List<string>();
        if (partiallyFulfilledCount > 0)
        {
            resultParts.Add($"{partiallyFulfilledCount} partially fulfilled entr{(partiallyFulfilledCount == 1 ? "y" : "ies")}");
        }

        if (skippedCount > 0)
        {
            resultParts.Add($"{skippedCount} skipped entr{(skippedCount == 1 ? "y" : "ies")}");
        }

        var detail = string.Join(" and ", resultParts);
        _statusText = $"Vendor list '{list.Name}' completed with {detail}.";
        GatherBuddy.Log.Warning($"[VendorBuyListManager] Vendor list '{list.Name}' completed with {detail}.");
        Communicator.PrintError($"[GatherBuddyReborn] Vendor list '{list.Name}' completed with {detail}.");
        KeepMarks.EndRun(keepRun);
    }

    private static void EnsureListState()
    {
        if (GatherBuddy.Config.EnsureVendorBuyListState())
        {
            GatherBuddy.Config.Save();
        }
    }

    private VendorBuyListDefinition GetOrCreateActiveList()
    {
        EnsureListState();
        return ActiveList ?? CreateList(DefaultVendorBuyListName);
    }

    private static VendorBuyListDefinition? GetActiveList()
    {
        EnsureListState();
        return GetList(GatherBuddy.Config.ActiveVendorBuyListId)
            ?? (GatherBuddy.Config.VendorBuyLists.Count > 0 ? GatherBuddy.Config.VendorBuyLists[0] : null);
    }

    public static VendorBuyListDefinition? GetList(Guid listId)
    {
        // fork: a run may work on a list the config does not hold
        if (_runList?.Id == listId)
        {
            return _runList;
        }

        foreach (var list in GatherBuddy.Config.VendorBuyLists)
        {
            if (list.Id == listId)
            {
                return list;
            }
        }

        return null;
    }

    private static List<VendorShopEntry> GetMatchingCandidates(VendorBuyListEntry entry)
    {
        var candidates = new List<VendorShopEntry>();
        foreach (var candidate in GetCandidateEntries(entry))
        {
            if (candidate.ItemId == entry.ItemId && candidate.Cost == entry.Cost)
            {
                candidates.Add(candidate);
            }
        }

        if (entry.ShopType != VendorShopType.GrandCompanySeals)
        {
            return candidates.FindAll(candidate => candidate.CurrencyItemId == entry.CurrencyItemId);
        }

        if (entry.GcRankIndex >= 0)
        {
            candidates = candidates.FindAll(candidate => candidate.Npcs.Exists(npc => npc.GcRankIndex == entry.GcRankIndex));
        }

        if (entry.GcCategoryIndex >= 0)
        {
            candidates = candidates.FindAll(candidate => candidate.Npcs.Exists(npc => npc.GcCategoryIndex == entry.GcCategoryIndex));
        }

        var currentCurrencyItemId = VendorShopResolver.GetCurrentGrandCompanySealCurrencyItemId();
        if (currentCurrencyItemId != 0)
        {
            return candidates.FindAll(candidate => candidate.CurrencyItemId == currentCurrencyItemId);
        }

        var savedCurrencyCandidates = candidates.FindAll(candidate => candidate.CurrencyItemId == entry.CurrencyItemId);
        return savedCurrencyCandidates.Count > 0
            ? savedCurrencyCandidates
            : candidates;
    }

    private bool TryAddTarget(VendorBuyListDefinition list, VendorShopEntry entry, VendorNpc vendor, uint targetQuantity, bool selectList,
        bool openWindow, bool announce)
    {
        if (!TrySetResolvedTarget(list, entry, vendor, targetQuantity))
        {
            return false;
        }

        if (selectList)
        {
            GatherBuddy.Config.ActiveVendorBuyListId = list.Id;
        }

        GatherBuddy.Config.Save();

        if (openWindow)
        {
            OpenWindow();
        }

        if (!IsBusy)
        {
            _statusText = $"{entry.ItemName} target set to {targetQuantity:N0} in '{list.Name}'.";
        }

        if (announce)
        {
            Communicator.Print($"[GatherBuddyReborn] Added {entry.ItemName} to '{list.Name}' with target {targetQuantity:N0}.");
        }

        return true;
    }

    private static bool TrySetResolvedTarget(VendorBuyListDefinition list, VendorShopEntry entry, VendorNpc vendor, uint targetQuantity)
    {
        if (!VendorPurchaseManager.IsPurchaseSupported(entry, vendor))
        {
            return false;
        }

        targetQuantity = Math.Max(1u, targetQuantity);

        var existing = FindMatchingEntry(list, entry, vendor);
        if (existing == null)
        {
            existing = new VendorBuyListEntry();
            list.Entries.Add(existing);
        }

        UpdateEntry(existing, entry, vendor, targetQuantity);
        existing.Enabled = true;
        return true;
    }

    private bool TryIncrementTarget(VendorBuyListDefinition list, uint itemId, uint amount, bool selectList, bool openWindow, bool announce)
    {
        amount = Math.Max(1u, amount);

        var existingEntries = list.Entries.FindAll(entry => entry.ItemId == itemId);
        if (existingEntries.Count == 1)
        {
            var existing = existingEntries[0];
            existing.TargetQuantity = SaturatingAdd(Math.Max(existing.TargetQuantity, (uint)Math.Max(0, HeldCount(itemId))), amount);
            existing.Enabled = true;
            if (selectList)
            {
                GatherBuddy.Config.ActiveVendorBuyListId = list.Id;
            }

            GatherBuddy.Config.Save();

            if (openWindow)
            {
                OpenWindow();
            }

            if (!IsBusy)
            {
                _statusText = $"{existing.ItemName} target set to {existing.TargetQuantity:N0} in '{list.Name}'.";
            }

            if (announce)
            {
                Communicator.Print($"[GatherBuddyReborn] Added {existing.ItemName} to '{list.Name}' with target {existing.TargetQuantity:N0}.");
            }

            return true;
        }

        if (!TryResolveDefaultEntry(itemId, out var liveEntry, out var vendor))
        {
            return false;
        }

        var targetQuantity = SaturatingAdd((uint)Math.Max(0, HeldCount(itemId)), amount);
        return TryAddTarget(list, liveEntry, vendor, targetQuantity, selectList, openWindow, announce);
    }

    private int TrySetTargets(VendorBuyListDefinition list, IReadOnlyList<VendorTargetRequest> requests, bool selectList, bool openWindow,
        bool announce)
    {
        var normalizedRequests = new List<VendorTargetRequest>(requests.Count);
        var requestIndexes = new Dictionary<uint, int>(requests.Count);
        foreach (var request in requests)
        {
            if (request.ItemId == 0 || request.TargetQuantity == 0)
            {
                continue;
            }

            if (!requestIndexes.TryGetValue(request.ItemId, out var requestIndex))
            {
                requestIndexes.Add(request.ItemId, normalizedRequests.Count);
                normalizedRequests.Add(request);
            }
            else if (request.TargetQuantity > normalizedRequests[requestIndex].TargetQuantity)
            {
                normalizedRequests[requestIndex] = request;
            }
        }

        if (normalizedRequests.Count == 0)
        {
            return 0;
        }

        var addedTargets = new List<(VendorShopEntry Entry, uint TargetQuantity)>();
        foreach (var request in normalizedRequests)
        {
            if (!TryResolveDefaultEntry(request.ItemId, out var liveEntry, out var vendor))
            {
                GatherBuddy.Log.Debug($"[VendorBuyListManager] Could not resolve a default vendor entry for item {request.ItemId} while setting vendor targets.");
                continue;
            }

            if (!TrySetResolvedTarget(list, liveEntry, vendor, request.TargetQuantity))
            {
                GatherBuddy.Log.Debug($"[VendorBuyListManager] Could not set a vendor target for {liveEntry.ItemName} in '{list.Name}'.");
                continue;
            }

            addedTargets.Add((liveEntry, request.TargetQuantity));
        }

        if (addedTargets.Count == 0)
        {
            return 0;
        }

        if (selectList)
        {
            GatherBuddy.Config.ActiveVendorBuyListId = list.Id;
        }

        GatherBuddy.Config.Save();

        if (openWindow)
        {
            OpenWindow();
        }

        if (!IsBusy)
        {
            _statusText = addedTargets.Count == 1
                ? $"{addedTargets[0].Entry.ItemName} target set to {addedTargets[0].TargetQuantity:N0} in '{list.Name}'."
                : $"{addedTargets.Count:N0} vendor targets updated in '{list.Name}'.";
        }

        if (announce)
        {
            if (addedTargets.Count == 1)
            {
                Communicator.Print($"[GatherBuddyReborn] Added {addedTargets[0].Entry.ItemName} to '{list.Name}' with target {addedTargets[0].TargetQuantity:N0}.");
            }
            else
            {
                Communicator.Print($"[GatherBuddyReborn] Added {addedTargets.Count:N0} items to '{list.Name}'.");
            }
        }

        return addedTargets.Count;
    }

    private VendorBuyListDefinition? GetExecutionList()
        => _runningListId.HasValue
            ? GetList(_runningListId.Value)
            : ActiveList;

    private static bool TryFindEntry(Guid entryId, out VendorBuyListDefinition? list, out VendorBuyListEntry? entry)
    {
        // fork: the run's own list too, or a skipped entry is never set aside and is retried without end
        var lists = _runList == null ? GatherBuddy.Config.VendorBuyLists : GatherBuddy.Config.VendorBuyLists.Prepend(_runList);
        foreach (var currentList in lists)
        {
            var currentEntry = currentList.Entries.Find(item => item.Id == entryId);
            if (currentEntry == null)
            {
                continue;
            }

            list = currentList;
            entry = currentEntry;
            return true;
        }

        list = null;
        entry = null;
        return false;
    }

    private static string MakeUniqueListName(string name, Guid? excludeListId = null)
    {
        var baseName = string.IsNullOrWhiteSpace(name) ? DefaultVendorBuyListName : name.Trim();
        var uniqueName = baseName;
        var suffix = 1;
        while (GatherBuddy.Config.VendorBuyLists.Exists(list =>
                   list.Name.Equals(uniqueName, StringComparison.OrdinalIgnoreCase)
                && (!excludeListId.HasValue || list.Id != excludeListId.Value)))
        {
            uniqueName = $"{baseName} ({suffix})";
            suffix++;
        }

        return uniqueName;
    }

    private static uint SaturatingAdd(uint left, uint right)
        => left > uint.MaxValue - right ? uint.MaxValue : left + right;

    private static bool MatchesVendor(VendorBuyListEntry entry, VendorNpc vendor, bool includeRoute = true)
        => entry.VendorNpcId == vendor.NpcId
        && entry.MenuShopType == vendor.MenuShopType
        && entry.ShopId == vendor.ShopId
        && (!includeRoute
         || entry.ShopType switch
         {
             VendorShopType.SpecialCurrency => (entry.SourceShopId == 0 || entry.SourceShopId == vendor.SourceShopId)
                                           && (entry.ShopItemIndex < 0 || entry.ShopItemIndex == vendor.ShopItemIndex),
             VendorShopType.GrandCompanySeals => (entry.GcRankIndex < 0 || entry.GcRankIndex == vendor.GcRankIndex)
                                             && (entry.GcCategoryIndex < 0 || entry.GcCategoryIndex == vendor.GcCategoryIndex),
             _ => true,
         });

    private static VendorNpc? FindMatchingVendor(IReadOnlyList<VendorNpc> vendors, VendorBuyListEntry entry, bool includeRoute)
    {
        for (var i = 0; i < vendors.Count; ++i)
        {
            if (MatchesVendor(entry, vendors[i], includeRoute))
            {
                return vendors[i];
            }
        }

        return null;
    }

    private static VendorBuyListEntry? FindMatchingEntry(VendorBuyListDefinition list, VendorShopEntry entry, VendorNpc vendor, Guid? excludeEntryId = null)
        => list.Entries.Find(existing =>
            (!excludeEntryId.HasValue || existing.Id != excludeEntryId.Value)
         && existing.ShopType == entry.ShopType
         && existing.ItemId == entry.ItemId
         && existing.Cost == entry.Cost
         && (entry.ShopType == VendorShopType.GrandCompanySeals
             ? existing.GcRankIndex == vendor.GcRankIndex
            && existing.GcCategoryIndex == vendor.GcCategoryIndex
             : existing.ShopType == entry.ShopType
            && existing.SourceShopId == vendor.SourceShopId
            && existing.ShopItemIndex == vendor.ShopItemIndex
            && existing.GcRankIndex == vendor.GcRankIndex
            && existing.GcCategoryIndex == vendor.GcCategoryIndex
            && existing.ItemId == entry.ItemId
            && existing.CurrencyItemId == entry.CurrencyItemId
            && existing.Cost == entry.Cost
            && existing.VendorNpcId == vendor.NpcId
            && existing.MenuShopType == vendor.MenuShopType
            && existing.ShopId == vendor.ShopId));

    private static void UpdateEntry(VendorBuyListEntry target, VendorShopEntry entry, VendorNpc vendor, uint targetQuantity)
    {
        target.ItemId = entry.ItemId;
        target.ItemName = entry.ItemName;
        target.IconId = entry.IconId;
        target.Cost = entry.Cost;
        target.CurrencyItemId = entry.CurrencyItemId;
        target.CurrencyName = entry.CurrencyName;
        target.ShopType = entry.ShopType;
        target.SourceShopId = vendor.SourceShopId;
        target.ShopItemIndex = vendor.ShopItemIndex;
        target.GcRankIndex = vendor.GcRankIndex;
        target.GcCategoryIndex = vendor.GcCategoryIndex;
        target.VendorNpcId = vendor.NpcId;
        target.VendorNpcName = vendor.Name;
        target.MenuShopType = vendor.MenuShopType;
        target.ShopId = vendor.ShopId;
        target.TargetQuantity = Math.Max(1u, targetQuantity);
    }

    private static IReadOnlyList<VendorShopEntry> GetCandidateEntries(VendorBuyListEntry entry)
        => entry.ShopType switch
        {
            VendorShopType.GilShop => VendorShopResolver.GilShopEntries,
            VendorShopType.SpecialCurrency => VendorShopResolver.SpecialShopEntries,
            VendorShopType.GrandCompanySeals => VendorShopResolver.GcShopEntries,
            _ => [],
        };

    private static bool TryResolveDefaultEntry(uint itemId, out VendorShopEntry entry, out VendorNpc vendor, bool gilOnly = false)
    {
        entry = null!;
        vendor = null!;

        if (!VendorShopResolver.IsInitialized)
        {
            return false;
        }

        var candidates = GetDefaultEntryCandidates(itemId).Where(c => !gilOnly || c.ShopType == VendorShopType.GilShop).ToList();
        foreach (var candidate in candidates)
        {
            var supportedVendors = VendorDevExclusions.GetSelectableNpcs(
                GetPurchasableNpcs(candidate),
                "resolving a default vendor buy list entry",
                candidate.ItemName);
            if (supportedVendors.Count == 0)
            {
                continue;
            }

            var preferredVendor = VendorPreferenceHelper.ResolvePreferredNpc(candidate, supportedVendors)
                ?? supportedVendors[0];
            if (preferredVendor == null)
            {
                continue;
            }

            entry = candidate;
            vendor = preferredVendor;
            return true;
        }
        if (candidates.Count > 0)
        {
            GatherBuddy.Log.Debug(
                $"[VendorBuyListManager] Could not resolve a supported default vendor entry for item {itemId}; found {candidates.Count:N0} candidate vendor entries but none had an automation-supported route.");
        }

        return false;
    }

    private static List<VendorShopEntry> GetDefaultEntryCandidates(uint itemId)
    {
        var candidates = new List<VendorShopEntry>();
        foreach (var entry in VendorShopResolver.GilShopEntries)
        {
            if (entry.ItemId == itemId)
            {
                candidates.Add(entry);
            }
        }

        foreach (var entry in VendorShopResolver.GcShopEntries)
        {
            if (entry.ItemId == itemId && VendorShopResolver.MatchesCurrentGrandCompany(entry))
            {
                candidates.Add(entry);
            }
        }

        foreach (var entry in VendorShopResolver.SpecialShopEntries)
        {
            if (entry.ItemId == itemId)
            {
                candidates.Add(entry);
            }
        }

        SortShopEntries(candidates, GetDefaultEntryPriority);
        return candidates;
    }

    private static void SortShopEntries(List<VendorShopEntry> entries, Func<VendorShopEntry, int> getPriority)
    {
        var keyedEntries = new List<(VendorShopEntry Entry, int Priority, int Index)>(entries.Count);
        for (var i = 0; i < entries.Count; ++i)
        {
            keyedEntries.Add((entries[i], getPriority(entries[i]), i));
        }

        keyedEntries.Sort(static (lhs, rhs) =>
        {
            var order = lhs.Priority.CompareTo(rhs.Priority);
            if (order != 0)
            {
                return order;
            }

            order = lhs.Entry.Cost.CompareTo(rhs.Entry.Cost);
            if (order != 0)
            {
                return order;
            }

            order = lhs.Entry.CurrencyItemId.CompareTo(rhs.Entry.CurrencyItemId);
            if (order != 0)
            {
                return order;
            }

            order = lhs.Entry.ItemId.CompareTo(rhs.Entry.ItemId);
            return order != 0 ? order : lhs.Index.CompareTo(rhs.Index);
        });
        for (var i = 0; i < keyedEntries.Count; ++i)
        {
            entries[i] = keyedEntries[i].Entry;
        }
    }

    private static int GetDefaultEntryPriority(VendorShopEntry entry)
        => entry.ShopType switch
        {
            VendorShopType.GilShop => 0,
            VendorShopType.GrandCompanySeals => 1,
            VendorShopType.SpecialCurrency => 2,
            _ => 3,
        };

    private PendingEntrySelection? GetNextPendingEntry(VendorBuyListDefinition list)
    {
        var orderingContext = CaptureVendorOrderingContext();
        PendingEntrySelection? bestSelection = null;

        for (var index = 0; index < list.Entries.Count; index++)
        {
            var entry = list.Entries[index];
            if (IsDeferredForCurrentRun(entry))
            {
                continue;
            }

            var remainingQuantity = GetRemainingQuantity(entry);
            if (remainingQuantity == 0)
            {
                continue;
            }

            var resolutionResult = TryResolvePurchaseContext(entry, out var liveEntry, out var vendor, out var location, out var errorMessage);
            if (resolutionResult != PurchaseContextResolutionResult.Success)
            {
                HandleEntryResolutionFailure(entry, errorMessage, resolutionResult);
                if (!Going)
                {
                    return null;
                }

                continue;
            }

            var routeAetheryteId = VendorNavigator.GetPrimaryRouteAetheryteId(location.TerritoryId, location.Position);
            var priorityBucket = GetVendorOrderingPriorityBucket(orderingContext, location, routeAetheryteId);
            var distanceSquared = GetVendorOrderingDistanceSquared(orderingContext, location, priorityBucket);
            var teleportCost = priorityBucket == 3 ? TeleportCosts.For(routeAetheryteId) ?? int.MaxValue : 0;
            var candidate = new PendingEntrySelection(entry, liveEntry, vendor, location, remainingQuantity, priorityBucket, distanceSquared,
                routeAetheryteId, index, teleportCost);
            if (!bestSelection.HasValue || ComparePendingEntrySelections(candidate, bestSelection.Value) < 0)
            {
                bestSelection = candidate;
            }
        }

        if (bestSelection is not { } selected)
        {
            return null;
        }

        var distanceText = selected.DistanceSquared < float.MaxValue
            ? $"{MathF.Sqrt(selected.DistanceSquared):F1}m"
            : "route-ranked";
        GatherBuddy.Log.Debug(
            $"[VendorBuyListManager] Selected {selected.Entry.ItemName} from {selected.Vendor.Name} next using ordering bucket {selected.PriorityBucket} (territory={selected.Location.TerritoryId}, route={selected.RouteAetheryteId}, distance={distanceText}).");
        return selected;
    }

    private static VendorOrderingContext CaptureVendorOrderingContext()
    {
        var territoryId = Player.Territory;
        if (!Player.Available)
        {
            return new VendorOrderingContext(territoryId, Vector3.Zero, false, 0);
        }

        var position = Player.Position;
        return new VendorOrderingContext(
            territoryId,
            position,
            position != Vector3.Zero,
            VendorNavigator.GetPrimaryRouteAetheryteId(territoryId, position));
    }

    private static int GetVendorOrderingPriorityBucket(VendorOrderingContext orderingContext, VendorNpcLocation location, uint routeAetheryteId)
    {
        if (orderingContext.TerritoryId == location.TerritoryId)
        {
            return 0;
        }

        if (VendorNavigator.IsEquivalentTerritory(orderingContext.TerritoryId, location.TerritoryId))
        {
            return 1;
        }

        if (orderingContext.RouteAetheryteId != 0 && routeAetheryteId != 0 && orderingContext.RouteAetheryteId == routeAetheryteId)
        {
            return 2;
        }

        return 3;
    }

    private static float GetVendorOrderingDistanceSquared(VendorOrderingContext orderingContext, VendorNpcLocation location, int priorityBucket)
    {
        if (!orderingContext.HasPosition || priorityBucket != 0)
        {
            return float.MaxValue;
        }

        var playerPosition = new Vector2(orderingContext.Position.X, orderingContext.Position.Z);
        var vendorPosition = new Vector2(location.Position.X, location.Position.Z);
        return Vector2.DistanceSquared(playerPosition, vendorPosition);
    }

    private static int ComparePendingEntrySelections(PendingEntrySelection left, PendingEntrySelection right)
    {
        var priorityComparison = left.PriorityBucket.CompareTo(right.PriorityBucket);
        if (priorityComparison != 0)
        {
            return priorityComparison;
        }

        var costComparison = left.TeleportCost.CompareTo(right.TeleportCost);
        if (costComparison != 0)
            return costComparison;

        var distanceComparison = left.DistanceSquared.CompareTo(right.DistanceSquared);
        if (distanceComparison != 0)
        {
            return distanceComparison;
        }

        var leftRouteAetheryteId = left.RouteAetheryteId == 0 ? uint.MaxValue : left.RouteAetheryteId;
        var rightRouteAetheryteId = right.RouteAetheryteId == 0 ? uint.MaxValue : right.RouteAetheryteId;
        var routeComparison = leftRouteAetheryteId.CompareTo(rightRouteAetheryteId);
        if (routeComparison != 0)
        {
            return routeComparison;
        }

        var territoryComparison = left.Location.TerritoryId.CompareTo(right.Location.TerritoryId);
        if (territoryComparison != 0)
        {
            return territoryComparison;
        }

        var mapComparison = left.Location.MapRowId.CompareTo(right.Location.MapRowId);
        if (mapComparison != 0)
        {
            return mapComparison;
        }

        var xComparison = left.Location.Position.X.CompareTo(right.Location.Position.X);
        if (xComparison != 0)
        {
            return xComparison;
        }

        var zComparison = left.Location.Position.Z.CompareTo(right.Location.Position.Z);
        if (zComparison != 0)
        {
            return zComparison;
        }

        return left.ListIndex.CompareTo(right.ListIndex);
    }

    private bool TryStartResolvedEntry(VendorBuyListDefinition list, VendorBuyListEntry entry, VendorShopEntry liveEntry, VendorNpc vendor, VendorNpcLocation location,
        uint remainingQuantity, bool continueCurrentVendorInteraction)
    {
        _currentExecutionVendor = new VendorExecutionGroup(vendor.NpcId, vendor.MenuShopType, vendor.ShopId);
        _activeEntryId = entry.Id;
        _statusText = $"Buying {remainingQuantity:N0}x {entry.ItemName} from {vendor.Name} in '{list.Name}'.";
        GatherBuddy.VendorPurchaseManager.StartPurchase(liveEntry, vendor, location, remainingQuantity, continueCurrentVendorInteraction,
            _purchaseConstraints);
        if (GatherBuddy.VendorPurchaseManager.IsRunning)
        {
            _setOut = true;
            return true;
        }

        _activeEntryId = null;
        if (!continueCurrentVendorInteraction)
        {
            _currentExecutionVendor = null;
        }

        SkipEntryForCurrentRun(entry, $"Failed to start vendor purchase for {entry.ItemName}. Skipping it for the current run.", true);
        return false;
    }

    private void HandleEntryResolutionFailure(VendorBuyListEntry entry, string errorMessage, PurchaseContextResolutionResult resolutionResult)
    {
        switch (resolutionResult)
        {
            case PurchaseContextResolutionResult.RetryableFailure:
                FailCurrentRun(errorMessage);
                break;
            case PurchaseContextResolutionResult.SkippableFailure:
                SkipEntryForCurrentRun(entry, $"{errorMessage} Skipping it for the current run.", true);
                break;
        }
    }

    private SameVendorContinuationResult TryContinueWithCurrentVendor(VendorExecutionGroup vendorGroup)
    {
        if (!Going)
        {
            return SameVendorContinuationResult.NoCompatibleEntry;
        }

        var list = GetExecutionList();
        if (list == null)
        {
            FailCurrentRun("The active vendor list is no longer available.");
            return SameVendorContinuationResult.Failed;
        }

        foreach (var entry in list.Entries)
        {
            if (IsDeferredForCurrentRun(entry))
            {
                continue;
            }

            var remainingQuantity = GetRemainingQuantity(entry);
            if (remainingQuantity == 0)
            {
                continue;
            }

            var resolutionResult = TryResolvePurchaseContext(entry, out var liveEntry, out var vendor, out var location, out var errorMessage);
            if (resolutionResult != PurchaseContextResolutionResult.Success)
            {
                HandleEntryResolutionFailure(entry, errorMessage, resolutionResult);
                if (!Going)
                {
                    return SameVendorContinuationResult.Failed;
                }

                continue;
            }

            var resolvedVendorGroup = new VendorExecutionGroup(vendor.NpcId, vendor.MenuShopType, vendor.ShopId);
            if (resolvedVendorGroup != vendorGroup)
            {
                continue;
            }

            if (TryStartResolvedEntry(list, entry, liveEntry, vendor, location, remainingQuantity, true))
            {
                return SameVendorContinuationResult.Started;
            }
        }

        return SameVendorContinuationResult.NoCompatibleEntry;
    }

    private void TryStartNextEntry()
    {
        if (!_isRunning || _retainerPart || _pausedFor != null)
        {
            return;
        }

        var list = GetExecutionList();
        if (list == null)
        {
            FailCurrentRun("The active vendor list is no longer available.");
            return;
        }

        while (Going)
        {
            var nextSelection = GetNextPendingEntry(list);
            if (nextSelection == null)
            {
                if (!Going)
                {
                    return;
                }

                FinishCurrentRun(list);
                return;
            }
            if (TryStartResolvedEntry(list, nextSelection.Value.Entry, nextSelection.Value.LiveEntry, nextSelection.Value.Vendor,
                    nextSelection.Value.Location, nextSelection.Value.RemainingQuantity, false))
            {
                return;
            }
        }
    }

    private static PurchaseContextResolutionResult TryResolvePurchaseContext(VendorBuyListEntry entry, out VendorShopEntry liveEntry, out VendorNpc vendor, out VendorNpcLocation location, out string errorMessage)
    {
        errorMessage = string.Empty;
        if (!VendorNpcLocationCache.IsInitialized)
        {
            EnsureVendorCachesAvailable();
            liveEntry = null!;
            vendor = null!;
            location = null!;
            errorMessage = VendorNpcLocationCache.IsInitializing
                ? "Vendor location data is still loading."
                : "Vendor location data is not ready yet.";
            return PurchaseContextResolutionResult.RetryableFailure;
        }

        if (!TryResolveLiveEntry(entry, out var resolvedEntry, out var resolvedVendor, out var resolvedLocation)
         || resolvedEntry == null
         || resolvedVendor == null)
        {
            liveEntry = null!;
            vendor = null!;
            location = null!;
            errorMessage = $"Could not resolve {entry.ItemName} in the {DescribeShopType(entry.ShopType)} vendor data.";
            return PurchaseContextResolutionResult.SkippableFailure;
        }

        if (resolvedLocation == null)
        {
            liveEntry = null!;
            vendor = null!;
            location = null!;
            errorMessage = ForkLogic.PurchaseRules.PlaceUnknown(resolvedVendor.Name);
            return PurchaseContextResolutionResult.SkippableFailure;
        }

        if (entry.ShopType == VendorShopType.GrandCompanySeals
         && (entry.CurrencyItemId != resolvedEntry.CurrencyItemId || !MatchesVendor(entry, resolvedVendor)))
        {
            UpdateEntry(entry, resolvedEntry, resolvedVendor, entry.TargetQuantity);
            GatherBuddy.Config.Save();
        }

        liveEntry = resolvedEntry;
        vendor = resolvedVendor;
        location = resolvedLocation;
        return PurchaseContextResolutionResult.Success;
    }

    private void OnPurchaseFinished(VendorPurchaseManager.PurchaseResult result)
    {
        if (_waitingForCancelledPurchase && result.State == VendorPurchaseManager.CompletionState.Cancelled)
        {
            _waitingForCancelledPurchase = false;
            _currentExecutionVendor = null;
            BeginShopCloseTransition("Vendor list stopped.");
            return;
        }

        if (!_isRunning)
        {
            return;
        }

        if (result.WasLimitedByScripReserve)
        {
            _runHitScripReserveLimit = true;
        }

        switch (result.State)
        {
            case VendorPurchaseManager.CompletionState.Completed:
                _activeEntryId = null;
                switch (TryContinueWithCurrentVendor(new VendorExecutionGroup(result.Vendor.NpcId, result.Vendor.MenuShopType, result.Vendor.ShopId)))
                {
                    case SameVendorContinuationResult.Started:
                        return;
                    case SameVendorContinuationResult.Failed:
                        BeginShopCloseTransition(_statusText);
                        return;
                }
                BeginShopCloseTransition($"Leaving {result.Vendor.Name}.");
                break;
            case VendorPurchaseManager.CompletionState.PartiallyCompleted:
                if (_activeEntryId is { } partiallyFulfilledEntryId
                 && TryFindEntry(partiallyFulfilledEntryId, out _, out var partiallyFulfilledEntry)
                 && partiallyFulfilledEntry != null)
                {
                    MarkEntryPartiallyFulfilledForCurrentRun(partiallyFulfilledEntry, result.Message);
                }

                _activeEntryId = null;

                if (!VendorInteractionHelper.IsReadyToLeaveVendor())
                {
                    switch (TryContinueWithCurrentVendor(new VendorExecutionGroup(result.Vendor.NpcId, result.Vendor.MenuShopType, result.Vendor.ShopId)))
                    {
                        case SameVendorContinuationResult.Started:
                            return;
                        case SameVendorContinuationResult.Failed:
                            BeginShopCloseTransition(_statusText);
                            return;
                    }
                }

                BeginShopCloseTransition($"Continuing the vendor list after partially purchasing {result.ItemName}.");
                break;
            case VendorPurchaseManager.CompletionState.Skipped:
                if (_activeEntryId is { } skippedEntryId && TryFindEntry(skippedEntryId, out _, out var skippedEntry) && skippedEntry != null)
                {
                    SkipEntryForCurrentRun(skippedEntry, result.Message, false);
                }

                _activeEntryId = null;

                if (!VendorInteractionHelper.IsReadyToLeaveVendor())
                {
                    switch (TryContinueWithCurrentVendor(new VendorExecutionGroup(result.Vendor.NpcId, result.Vendor.MenuShopType, result.Vendor.ShopId)))
                    {
                        case SameVendorContinuationResult.Started:
                            return;
                        case SameVendorContinuationResult.Failed:
                            BeginShopCloseTransition(_statusText);
                            return;
                    }
                }

                BeginShopCloseTransition($"Skipping {result.ItemName} and continuing the vendor list.");
                break;
            case VendorPurchaseManager.CompletionState.Cancelled:
                ResetExecutionState();
                BeginShopCloseTransition("Leaving vendor interaction.");
                break;
            case VendorPurchaseManager.CompletionState.Failed:
                if (BagsFull())
                {
                    StopForFullInventory();
                    break;
                }
                if (_activeEntryId is { } activeEntryId && TryFindEntry(activeEntryId, out _, out var failedEntry) && failedEntry != null)
                {
                    SkipEntryForCurrentRun(failedEntry, $"{result.Message} Skipping it for the current run.", false);
                }

                _activeEntryId = null;

                if (!VendorInteractionHelper.IsReadyToLeaveVendor())
                {
                    switch (TryContinueWithCurrentVendor(new VendorExecutionGroup(result.Vendor.NpcId, result.Vendor.MenuShopType, result.Vendor.ShopId)))
                    {
                        case SameVendorContinuationResult.Started:
                            return;
                        case SameVendorContinuationResult.Failed:
                            BeginShopCloseTransition(_statusText);
                            return;
                    }
                }

                BeginShopCloseTransition($"Skipping {result.ItemName} and continuing the vendor list.");
                break;
        }
    }

    private void BeginShopCloseTransition(string statusText)
    {
        _statusText = statusText;
        if (VendorInteractionHelper.IsReadyToLeaveVendor())
        {
            ResetShopCloseWaitState();
            if (_isRunning)
            {
                TryStartNextEntry();
            }

            return;
        }

        _waitingForShopClose = true;
        _shopCloseStartTime = DateTime.UtcNow;
        _lastShopCloseAttemptTime = DateTime.MinValue;
        _lastShopCloseBlockerLogTime = DateTime.MinValue;
        if (VendorInteractionHelper.TryExitVendorInteraction())
        {
            _lastShopCloseAttemptTime = DateTime.UtcNow;
        }
    }

    private void ResetShopCloseWaitState()
    {
        _waitingForShopClose = false;
        _shopCloseStartTime = DateTime.MinValue;
        _lastShopCloseAttemptTime = DateTime.MinValue;
        _lastShopCloseBlockerLogTime = DateTime.MinValue;
    }

    private static void EnsureVendorCachesAvailable()
    {
        VendorShopResolver.InitializeAsync();
        if (!VendorShopResolver.IsInitialized)
        {
            return;
        }

        VendorNpcLocationCache.InitializeAsync(VendorShopResolver.AllVendorNpcIds);
    }

    private static string DescribeShopType(VendorShopType shopType)
        => shopType switch
        {
            VendorShopType.GilShop => "gil-shop",
            VendorShopType.SpecialCurrency => "special-currency",
            VendorShopType.GrandCompanySeals => "grand-company",
            _ => "vendor",
        };
}
