using GatherBuddy.Config.Settings;
using Dalamud.Plugin.Services;
using GatherBuddy.Classes;
using GatherBuddy.AutoGather.Extensions;
using GatherBuddy.ForkLogic;
using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.Interfaces;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;

namespace GatherBuddy.AutoGather.Lists;

public class ManualOrderSortMode : ISortMode<AutoGatherList>
{
    public IEnumerable<FileSystem<AutoGatherList>.IPath> GetChildren(FileSystem<AutoGatherList>.Folder folder)
    {
        var leaves = new List<FileSystem<AutoGatherList>.Leaf>(folder.GetLeaves());
        leaves.Sort(static (lhs, rhs) =>
        {
            var order = lhs.Value.Order.CompareTo(rhs.Value.Order);
            return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare(lhs.Name, rhs.Name);
        });
        var children = new List<FileSystem<AutoGatherList>.IPath>(folder.GetSubFolders());
        children.AddRange(leaves);
        return children;
    }
}

public partial class AutoGatherListsManager : IDisposable
{
    public event Action? ActiveItemsChanged;
    internal int ActiveItemsRevision { get; private set; }

    private const string FileName = "auto_gather_lists.json";
    public const  string TemporaryListName = "Crafting Materials (Auto-Generated)";

    private const string NoState = "<none>";

    private string? _sharedJson;
    private string? _stateFor = NoState;
    private bool    _stateBroken;

    // lists a crafting run switched off for its own gathering; they stay on in the character's file
    public HashSet<AutoGatherList> PausedByRun { get; } = [];
    private const string FileNameFallback = "gather_window.json";

    private static readonly ConfigSiblingFile SaveFile = new(FileName, 1);

    private readonly FileSystem<AutoGatherList> _fileSystem;
    private readonly List<(IGatherable Item, uint Quantity)> _activeItems = [];
    private readonly List<(IGatherable Item, uint Quantity)> _fallbackItems = [];
    private readonly HashSet<IGatherable> _localInventoryActiveItems = [];
    public static ManualOrderSortMode SortMode { get; } = new();

    public FileSystem<AutoGatherList> FileSystem
        => _fileSystem;

    public IEnumerable<AutoGatherList> Lists
        => _fileSystem.Values;

    public ReadOnlyCollection<(IGatherable Item, uint Quantity)> ActiveItems
        => _activeItems.AsReadOnly();

    public ReadOnlyCollection<(IGatherable Item, uint Quantity)> FallbackItems
        => _fallbackItems.AsReadOnly();

    internal bool UsesRetainerInventory(IGatherable item)
        => CountsRetainers(item) && !Crafting.RetainerStage.Gathering.Skipped;

    private bool CountsRetainers(IGatherable item)
        => !_localInventoryActiveItems.Contains(GatherableSources.Canonical(item)) && !_onTopActiveItems.Contains(GatherableSources.Canonical(item));

    // fork: what a gathering run buys first: of each item a gil vendor sells, the share of the lists that buy it
    // the master switch on the fork page can forbid buying or buy whatever is sold, whatever a list says
    private static bool Buys(bool insteadOfWaiting, bool insteadOfGathering, bool waits)
    {
        var (waiting, gathering) = ListRules.MaterialsFlags(ListRules.EffectiveMaterials(Crafting.CraftingListDefinition.Master,
            ListRules.MaterialsOf(insteadOfWaiting, insteadOfGathering)));
        return GatherRules.Buys(waiting, gathering, waits);
    }

    internal List<(uint ItemId, uint Target)> BuyTargets()
    {
        var targets = new List<(uint, uint)>();
        foreach (var (item, quantity) in _activeItems)
        {
            var toBuy = GatherRules.ToBuy(Missing(item, quantity), _keptForGathering.GetValueOrDefault(item));
            if (!GatherRules.BuyInstead(Crafting.MaterialSourceClassifier.IsSoldForGil(item.ItemId), toBuy))
                continue;

            targets.Add((item.ItemId, (uint)(Vulcan.Vendors.VendorBuyListManager.HeldCount(item.ItemId) + toBuy)));
        }

        return targets;
    }

    private static bool Waits(IGatherable item)
        => GatherRules.Waits(item is Classes.Gatherable ? item.InternalLocationId : null, item is Classes.Fish ? item.InternalLocationId : null,
            Helpers.Diadem.ApprovedToRawItemIds.ContainsKey(item.ItemId));

    internal Dictionary<uint, int> RetainerTargets()
        => _activeItems.Where(i => CountsRetainers(i.Item))
            .GroupBy(i => i.Item.ItemId)
            .ToDictionary(g => g.Key, g => (int)Math.Min(g.Sum(i => (long)i.Quantity), int.MaxValue));

    // fork: an on-top item's baseline is the bags alone, so retainer stock never counts for it
    private readonly HashSet<IGatherable> _onTopActiveItems = [];
    private readonly Dictionary<IGatherable, uint> _keptForGathering = new();
    private readonly Dictionary<uint, int> _heldAtStart = new();

    internal void ForgetHeldAtStart()
        => _heldAtStart.Clear();

    internal int? HeldAtStart(IGatherable item)
    {
        if (!_onTopActiveItems.Contains(GatherableSources.Canonical(item)))
            return null;
        if (!_heldAtStart.TryGetValue(item.ItemId, out var held))
            _heldAtStart[item.ItemId] = held = item.GetInventoryCount();
        return held;
    }

    internal bool StillNeeded(IGatherable item, uint quantity)
        => GatherRules.StillNeeded(item.GetTotalCount(UsesRetainerInventory(item)), HeldAtStart(item), quantity);

    internal int Missing(IGatherable item, uint quantity)
        => GatherRules.Missing(item.GetTotalCount(UsesRetainerInventory(item)), HeldAtStart(item), quantity);

    public AutoGatherListsManager()
    {
        _fileSystem = new FileSystem<AutoGatherList>();
        _fileSystem.Changed += OnFileSystemChanged;
        Dalamud.Framework.Update += OnUpdate;
    }

    private AutoGatherListsManager(AutoGatherList.Config[] configs, string rawText, int version)
    {
        _fileSystem = new FileSystem<AutoGatherList>();
        var change = false;

        foreach (var cfg in configs)
        {
            if (cfg.Name == TemporaryListName)
                continue;
            change |= AutoGatherList.FromConfig(cfg, out var list);

            var folderPath = string.IsNullOrEmpty(list.FolderPath) ? string.Empty : list.FolderPath;

            if (folderPath == list.Name)
            {
                folderPath = string.Empty;
                change = true;
            }

            var folderNames = folderPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

            var folder = _fileSystem.Root;
            foreach (var folderName in folderNames)
            {
                (folder, _) = _fileSystem.FindOrCreateFolder(folder, folderName);
            }

            try
            {
                _fileSystem.CreateLeaf(folder, list.Name, list);
            }
            catch
            {
                _fileSystem.CreateDuplicateLeaf(folder, list.Name, list);
                change = true;
            }
        }

        ApplyCharacterState(CharacterListState.Key());
        var normalized = SharedData(SharedLists()).ToString(Formatting.None);
        // a file still in the old layout is written once in upstream's new one, so the list tools meet one layout
        if (version > 0 && (normalized == rawText || ListStateRules.SameJson(normalized, rawText)))
            _sharedJson = normalized;
        global::GatherBuddy.Helpers.ForkTrace.Info($"gather lists: {configs.Length} read from layout {version}; "
          + (version == 0     ? "the old layout, so the file is written again in the new one"
          : _sharedJson != null ? "the file is as this window would write it"
                                : "the file differs from what this window would write, so its next save rewrites it"));
        if (change || version == 0)
        {
            Save();
        }

        _fileSystem.Changed += OnFileSystemChanged;
        SetActiveItems();
        Dalamud.Framework.Update += OnUpdate;
    }

    private List<AutoGatherList> SharedLists()
    {
        var lists = _fileSystem.Values.Where(l => l.Name != TemporaryListName).ToList();
        foreach (var list in lists)
            if (_fileSystem.TryGetValue(list, out var leaf))
                list.FolderPath = leaf.Parent.IsRoot ? string.Empty : leaf.Parent.FullName();
        return lists;
    }

    // on/off is the run, so it is kept per character; everything else, ticks included, is the list
    private static JToken SharedData(IEnumerable<AutoGatherList> lists)
        => JToken.FromObject(lists.Select(l => new AutoGatherList.Config(l) { Enabled = false }).ToList());

    private void ApplyCharacterState(string? key)
    {
        var state = key == null ? null : CharacterListState.Load(key);
        foreach (var list in SharedLists())
        {
            list.Enabled = ListStateRules.For(state, CharacterListState.KeyOf(list)).Enabled;
        }

        PausedByRun.Clear();
        _stateFor    = key;
        _stateBroken = false;
    }

    private void SaveCharacterState(IEnumerable<AutoGatherList> lists)
    {
        var key = CharacterListState.Key();
        if (_stateBroken || !ListStateRules.MayWrite(_stateFor, key))
            return;

        CharacterListState.Save(key!, ListStateRules.Capture(lists.Select(l => new ListStateRules.ListView(
            CharacterListState.KeyOf(l), l.Enabled || PausedByRun.Contains(l)))));
    }

    // checked every frame: a missed or early login event must not leave one character's lists under another's name
    private void OnUpdate(IFramework framework)
    {
        var key = CharacterListState.Key();
        if (key == _stateFor)
            return;

        try
        {
            ApplyCharacterState(key);
            SetActiveItems();
        }
        catch (Exception e)
        {
            _stateFor    = key;
            _stateBroken = true;
            GatherBuddy.Log.Error($"[CharacterListState] list state not applied, this character's file is left alone until the next login:\n{e}");
            ConfigStore.Report($"A character's list switches could not be applied ({e.GetType().Name}); that character's lists stay as they are until the next login.");
        }
    }

    private void OnFileSystemChanged(FileSystemChangeType type, FileSystem<AutoGatherList>.IPath changedObject, FileSystem<AutoGatherList>.IPath? previousParent, FileSystem<AutoGatherList>.IPath? newParent)
    {
        // Not renumbering the source folder on ObjectRemoved or ObjectMoved makes the numbering sparse, but it's fine for ordering.
        if (type is FileSystemChangeType.ObjectMoved or FileSystemChangeType.LeafAdded && changedObject is FileSystem<AutoGatherList>.Leaf newLeaf)
        {
            int? maxOrder = null;
            foreach (var leaf in newLeaf.Parent.GetLeaves())
            {
                if (leaf != newLeaf && (maxOrder == null || leaf.Value.Order > maxOrder.Value))
                {
                    maxOrder = leaf.Value.Order;
                }
            }

            newLeaf.Value.Order = (maxOrder ?? 0) + 1;
            Save();
        }
    }

    public void Dispose()
    {
        Dalamud.Framework.Update -= OnUpdate;
        GC.SuppressFinalize(this);
    }

    // the gathering and fishing logs of the logged-in character
    private static bool IsLogged(IGatherable item)
        => item switch
        {
            Gatherable g => QuestManager.IsGatheringItemGathered((ushort)g.GatheringId),
            Fish f       => GatherBuddy.FishLog?.IsUnlocked(f) ?? false,
            _            => false,
        };

    private static readonly List<string> _skippedAsLogged = [];

    private static bool SkipAsLogged(IGatherable item)
    {
        if (!IsLogged(item))
            return false;
        _skippedAsLogged.Add(item.Name[GatherBuddy.Language]);
        return true;
    }

    // one line per refresh, so the always-on log stays readable
    private static void ReportSkippedAsLogged()
    {
        if (_skippedAsLogged.Count == 0)
            return;
        var shown = string.Join(", ", _skippedAsLogged.Take(12)) + (_skippedAsLogged.Count > 12 ? $", +{_skippedAsLogged.Count - 12} more" : "");
        GatherBuddy.Log.Information($"[AutoGather] Skip Logged Items left out {_skippedAsLogged.Count} item(s) already in the log: {shown}");
        _skippedAsLogged.Clear();
    }

    public void SetActiveItems(bool removeCompletedItems = false)
    {
        RefreshActiveItems();
        if (removeCompletedItems && RemoveCompletedItemsFromEnabledLists(null))
        {
            Save();
            RefreshActiveItems();
        }

        ActiveItemsRevision++;
        ActiveItemsChanged?.Invoke();
    }

    private void RefreshActiveItems()
    {
        _activeItems.Clear();
        _fallbackItems.Clear();
        _localInventoryActiveItems.Clear();
        _onTopActiveItems.Clear();
        _keptForGathering.Clear();

        var items = _fileSystem.Root.GetAllDescendants(SortMode)
            .OfType<FileSystem<AutoGatherList>.Leaf>()
            .Select(leaf => leaf.Value)
            .Where(l => l.Enabled)
            .SelectMany(l => l.Items.Select(i => (Item: i, Quantity: l.Quantities[i], l.Fallback, ItemEnabled: l.EnabledItems[i], l.UsesRetainerInventory, l.SkipLoggedItems, l.CountHeld, l.BuyInsteadOfWaiting, l.BuyInsteadOfGathering)))
            .Where(i => i.ItemEnabled && !(i.SkipLoggedItems && SkipAsLogged(i.Item)))
            .GroupBy(i => (i.Item, i.Fallback))
            .Select(x => (x.Key.Item, Quantity: (uint)Math.Min(x.Sum(g => g.Quantity), uint.MaxValue), x.Key.Fallback, UsesRetainerInventory: x.All(g => g.UsesRetainerInventory),
                OnTop: x.Any(g => !g.CountHeld),
                KeptForGathering: (uint)Math.Min(x.Where(g => !Buys(g.BuyInsteadOfWaiting, g.BuyInsteadOfGathering, Waits(x.Key.Item)))
                    .Sum(g => (long)g.Quantity), uint.MaxValue)));

        foreach (var (item, quantity, fallback, usesRetainerInventory, onTop, keptForGathering) in items)
        {
            if (fallback)
            {
                _fallbackItems.Add((item, quantity));
            }
            else
            {
                if (!usesRetainerInventory)
                    _localInventoryActiveItems.Add(item);
                if (onTop)
                    _onTopActiveItems.Add(item);
                if (keptForGathering > 0)
                    _keptForGathering[item] = keptForGathering;
                _activeItems.Add((item, quantity));
            }
        }

        ReportSkippedAsLogged();
    }

    public void Save()
    {
        try
        {
            var lists = SharedLists();
            var data  = SharedData(lists);
            var text  = data.ToString(Formatting.None);
            if (ListStateRules.SharedNeedsWrite(text, _sharedJson, SaveFile.LastWriteFailed))
            {
                if (text == _sharedJson)
                    global::GatherBuddy.Helpers.ForkTrace.Info("gather lists: the last write of the shared file failed, writing it again");
                SaveFile.Save(() => data);
                _sharedJson = text;
            }

            SaveCharacterState(lists);
        }
        catch (Exception e)
        {
            GatherBuddy.Log.Error($"Error serializing auto-gather lists data:\n{e}");
            ConfigStore.Report($"The gathering lists could not be saved ({e.GetType().Name}).");
        }
    }

    public static AutoGatherListsManager Load()
    {
        static AutoGatherListsManager Parse(JToken token, int version)
            => new(token.ToObject<AutoGatherList.Config[]>() ?? throw new InvalidDataException("The file is empty."), token.ToString(Formatting.None),
                version);

        var existed = SaveFile.Exists;
        var manager = SaveFile.Load(Parse, "Auto-gather lists");
        if (manager == null && !existed)
        {
            manager = new ConfigSiblingFile(FileNameFallback, 1).Load(Parse, "Auto-gather lists from the gather window", false);
        }

        return manager ?? new AutoGatherListsManager();
    }
}
