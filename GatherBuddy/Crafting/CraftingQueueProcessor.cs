using Dalamud.Game.ClientState.Conditions;
using GatherBuddy.ForkLogic;
using GatherBuddy.Helpers;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Automation;
using GatherBuddy.Plugin;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

public class CraftingQueueProcessor
{
    private static readonly List<CraftingListItem> EmptyQueue = [];
    private static readonly Dictionary<uint, int> EmptyCounts = [];
    private static readonly Dictionary<uint, IngredientQualityDemand> EmptyIngredientDemands = [];
    public enum QueueState
    {
        Idle,
        NavigatingToRetainerBell,
        WithdrawingFromRetainer,
        WaitingForGather,
        WaitingForJobSwitch,
        Repairing,
        ExtractingMateria,
        WaitingForRaphaelSolution,
        ReadyForCraft,
        Crafting,
        Complete
    }

    private QueueState _currentState = QueueState.Idle;

    // fork: whether this run went anywhere (bell, vendor, gathering) or crafted anything yet; until it has, a pause stays where the run was started
    private bool _setOut;

    internal bool SetOut
        => _setOut;

    internal void NoteSetOut(bool setOut)
        => _setOut |= setOut;
    private CraftingExecutionPlan? _executionPlan = null;
    private int _currentQueueIndex = 0;
    private readonly List<Func<CraftingTasks.TaskResult>> _tasks = [];
    private RaphaelSolveCoordinator? _raphaelCoordinator = null;
    private CraftingListConsumableSettings? _listConsumables = null;
    private DateTime _consumableDelayUntil = DateTime.MinValue;
    private bool _retainerRestock = false;
    private RetainerTaskExecutor? _retainerExecutor = null;
    private RetainerBellNavigator? _retainerBellNavigator = null;
    private BellTravel? _bellTravel;
    private bool _bellTravelTried;
    private bool _retainersHeld;
    private (int Bags, int Index) _neededMarkedAt = (-1, -1);

    private bool _paused = false;
    private bool _pausedDuringGather = false;
    private uint _currentProcessedRecipeId = 0;
    private int _currentProcessedRecipeCount = 0;
    private int _currentProcessedRecipeTotal = 0;
    private DateTime _craftHangSince = DateTime.MinValue;
    private int _startRetries;
    private int _startRetriesIndex = -1;
    private bool _lastCraftWasQuickSynth = false;
    private readonly Dictionary<string, RaphaelSolveRequest> _enqueuedRaphaelRequests = [];
    private uint _jobSwitchRequestedFor = 0u;
    private readonly Dictionary<uint, int> _missingIngredientFailures = [];
    private readonly HashSet<uint> _deferredForLevel = new();
    private readonly HashSet<uint> _deferredBehindLevel = new();

    // fork: a pause over crafts the run cannot make; each button's continuation is decided by whoever paused
    private bool _craftsHeld;
    private System.Action? _onLeaveOut;
    private System.Action? _onRecheck;
    private readonly Dictionary<uint, bool> _hqOutcomes = new();
    private int _hqBefore;
    private readonly Dictionary<uint, string> _runReasons = new();
    private string _pauseReason = string.Empty;

    private List<CraftingListItem> QueueItems => _executionPlan?.Queue ?? EmptyQueue;
    private Dictionary<uint, int> MaterialTargets => _executionPlan?.Materials ?? EmptyCounts;
    private Dictionary<uint, int> RetainerPrecraftTargets => _executionPlan?.RetainerConsumedCraftables ?? EmptyCounts;
    private Dictionary<uint, IngredientQualityDemand> IngredientDemandTargets => _executionPlan?.IngredientDemands ?? EmptyIngredientDemands;
    private CraftingListDefinition? PlanningSnapshot => _executionPlan?.PlanningSnapshot;

    public QueueState CurrentState => _currentState;
    public int CurrentQueueIndex => _currentQueueIndex;
    public int QueueCount => QueueItems.Count;
    public IReadOnlyList<CraftingListItem> Queue => QueueItems;
    public CraftingListItem? CurrentRecipeItem => _currentQueueIndex < QueueItems.Count ? QueueItems[_currentQueueIndex] : null;
    public bool Paused => _paused;
    public string PauseReason => _pauseReason;
    public uint CurrentProcessedRecipeId => _currentProcessedRecipeId;
    public int CurrentProcessedRecipeCount => _currentProcessedRecipeCount;
    public int CurrentProcessedRecipeTotal => _currentProcessedRecipeTotal;
    public CraftingListConsumableSettings? ListConsumables => _listConsumables;
    public bool HasPendingTasks() => _tasks.Count > 0;

    public delegate void StateChangedHandler(QueueState state);
    public delegate void QueueCompletedHandler();

    public event StateChangedHandler? StateChanged;
    public event QueueCompletedHandler? QueueCompleted;

    public CraftingQueueProcessor()
    {
        CraftingGameInterop.CraftFinished += OnCraftFinished;
        CraftingGameInterop.QuickSynthProgress += OnQuickSynthProgress;
    }

    public void StartQueue(CraftingExecutionPlan executionPlan, CraftingListConsumableSettings? listConsumables = null, RaphaelSolveCoordinator? raphaelCoordinator = null)
    {
        Prepare(executionPlan, listConsumables, raphaelCoordinator);
        Begin();
    }

    // fork: a run prepared but not begun can pause over crafts it cannot make before anything moves
    public void Prepare(CraftingExecutionPlan executionPlan, CraftingListConsumableSettings? listConsumables = null, RaphaelSolveCoordinator? raphaelCoordinator = null)
    {
        YesAlready.Lock();
        _executionPlan = executionPlan;
        _currentQueueIndex = 0;
        _raphaelCoordinator = raphaelCoordinator;
        _listConsumables = listConsumables;
        _consumableDelayUntil = DateTime.MinValue;
        _enqueuedRaphaelRequests.Clear();
        _jobSwitchRequestedFor = 0u;
        _missingIngredientFailures.Clear();
        _deferredForLevel.Clear();
        _deferredBehindLevel.Clear();
        _craftsHeld = false;
        _onLeaveOut = null;
        _onRecheck = null;
        _hqOutcomes.Clear();
        _runReasons.Clear();
        _pauseReason = string.Empty;
        _retainerRestock = executionPlan.RetainerRestock;
        _retainerExecutor = null;
        _retainerBellNavigator = null;
        _bellTravel = null;
        _bellTravelTried = false;
        _setOut = false;
        _neededMarkedAt = (-1, -1);
        _repairedFrom = -1;
        RepairPause.BeginRun();
        _currentState = QueueState.WaitingForGather;
    }

    public void Begin()
    {
        var hasRetainerWork = _retainerRestock && AllaganTools.Enabled
            && (MaterialTargets.Count > 0 || RetainerPrecraftTargets.Count > 0);

        if (hasRetainerWork)
        {
            GatherBuddy.Log.Information("[CraftingQueueProcessor] Retainer restock enabled");
            if (GatherBuddy.Config.VulcanRetainerBellConfig.AutoNavigateToRetainerBell)
            {
                GatherBuddy.Log.Debug("[CraftingQueueProcessor] Auto-navigation to retainer bell enabled");
                _currentState = QueueState.NavigatingToRetainerBell;
                QueueRetainerBellNavigationTasks();
            }
            else
            {
                GatherBuddy.Log.Debug("[CraftingQueueProcessor] Proceeding directly to retainer withdrawal");
                _currentState = QueueState.WithdrawingFromRetainer;
                QueueRetainerWithdrawalTasks();
            }
        }
        else
        {
            _currentState = QueueState.WaitingForGather;
        }
        GatherBuddy.Log.Information($"[CraftingQueueProcessor] Starting queue with {QueueItems.Count} recipes");
        StateChanged?.Invoke(_currentState);

        if (_raphaelCoordinator != null)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Evaluating queue for upfront Raphael solves using effective execution context");
            EnqueueRaphaelSolvesFromCraftStates(QueueItems);
        }
    }

    public void OnGatherComplete()
    {
        if (_currentState != QueueState.WaitingForGather)
        {
            return;
        }

        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Gather complete, moving to job check");
        YesAlready.Lock();
        CraftingGatherBridge.DeleteTemporaryGatherList();

        _currentState = QueueState.WaitingForJobSwitch;
        StateChanged?.Invoke(_currentState);
    }

    public void Update()
    {
        MarkNeededFromBags();
        if (_paused)
        {
            return;
        }

        ProcessTasks();

        switch (_currentState)
        {
            case QueueState.Idle:
                break;
            case QueueState.NavigatingToRetainerBell:
                break;
            case QueueState.WithdrawingFromRetainer:
                break;
            case QueueState.WaitingForGather:
                break;
            case QueueState.WaitingForJobSwitch:
                UpdateJobSwitch();
                break;
            case QueueState.Repairing:
                break;
            case QueueState.ExtractingMateria:
                break;
            case QueueState.WaitingForRaphaelSolution:
                CheckRaphaelSolutionReady();
                break;
            case QueueState.ReadyForCraft:
                StartNextCraft();
                break;
            case QueueState.Crafting:
                if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.QuickSynthesis &&
                    (NeedsRepair() || NeedsMateria()))
                {
                    GatherBuddy.Log.Information("[CraftingQueueProcessor] Interrupting quick synth for repair/materia");
                    CloseQuickSynthWindow();
                }
                else if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleNormal)
                {
                    if (HandlePreparationFailure())
                    {
                        break;
                    }

                    if (_craftHangSince == DateTime.MinValue)
                    {
                        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Game returned to IdleNormal while in Crafting state, starting hang watchdog");
                        _craftHangSince = DateTime.Now;
                    }
                    else if ((DateTime.Now - _craftHangSince).TotalSeconds > 3.0)
                    {
                        if (IsInventoryFull())
                        {
                            _craftHangSince = DateTime.MinValue;
                            PauseForInventoryFull("Queue paused because crafting cannot continue with a full inventory.");
                            break;
                        }
                        GatherBuddy.Log.Warning("[CraftingQueueProcessor] Craft hang detected: game idle but craft never started, auto-recovering to WaitingForJobSwitch");
                        _craftHangSince = DateTime.MinValue;
                        if (_startRetriesIndex != _currentQueueIndex)
                        {
                            _startRetriesIndex = _currentQueueIndex;
                            _startRetries      = 0;
                        }
                        if (++_startRetries >= 2 && _currentQueueIndex < QueueItems.Count)
                        {
                            var stuck     = QueueItems[_currentQueueIndex];
                            var stuckItem = RecipeManager.GetRecipe(stuck.RecipeId);
                            var stuckName = stuckItem != null ? stuckItem.Value.ItemResult.Value.Name.ExtractText() : $"Recipe {stuck.RecipeId}";
                            Communicator.PrintError($"[GatherBuddy] '{stuckName}' would not start twice, so the game is not offering this recipe; skipping it (fork).");
                            GatherBuddy.Log.Warning($"[CraftingQueueProcessor] '{stuckName}' (recipe {stuck.RecipeId}) never started after {_startRetries} attempts; skipping it");
                            SkippedRecipes.Remember(stuck.RecipeId, "would not start");
                            _runReasons[stuck.RecipeId] = "the game would not start it";
                            SkipRemainingRecipeInstances(stuck.RecipeId);
                            break;
                        }
                        _currentState = QueueState.WaitingForJobSwitch;
                        StateChanged?.Invoke(_currentState);
                    }
                }
                else
                {
                    _craftHangSince = DateTime.MinValue;
                }
                break;
            case QueueState.Complete:

                break;
        }
    }

    private void ProcessTasks()
    {
        while (_tasks.Count > 0)
        {
            var task   = _tasks[0];
            var result = task();
            switch (result)
            {
                case CraftingTasks.TaskResult.Done:
                    _tasks.Remove(task);
                    break;
                case CraftingTasks.TaskResult.Retry:
                    return;
                case CraftingTasks.TaskResult.Abort:
                    _tasks.Clear();
                    if (_currentState == QueueState.Repairing)
                    {
                        GatherBuddy.Log.Warning("[CraftingQueueProcessor] Repair task aborted, recovering to WaitingForJobSwitch");
                        CraftingTasks.ResetRepairState();
                        _currentState = QueueState.WaitingForJobSwitch;
                        StateChanged?.Invoke(_currentState);
                    }
                    return;
            }
        }
    }

    private unsafe void UpdateJobSwitch()
    {
        if (_currentQueueIndex >= QueueItems.Count)
        {
            CompleteQueue();
            return;
        }

        while (_currentQueueIndex < QueueItems.Count && QueueItems[_currentQueueIndex].Options.Skipping)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] UpdateJobSwitch: skipping recipe {QueueItems[_currentQueueIndex].RecipeId}");
            _currentQueueIndex++;
        }

        if (_currentQueueIndex >= QueueItems.Count)
        {
            CompleteQueue();
            return;
        }

        var recipeItem = QueueItems[_currentQueueIndex];
        var recipe = RecipeManager.GetRecipe(recipeItem.RecipeId);
        if (recipe == null)
        {
            GatherBuddy.Log.Error($"[CraftingQueueProcessor] Could not find recipe {recipeItem.RecipeId}");
            SkipToNextRecipe();
            return;
        }

        var requiredJob = (uint)(recipe.Value.CraftType.RowId + 8);
        var currentJob = Dalamud.Objects.LocalPlayer?.ClassJob.RowId ?? 0;

        if (currentJob != requiredJob)
        {
            if (Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.BetweenAreas51] ||
                Lifestream.Enabled && Lifestream.IsBusy() || !GenericHelpers.IsScreenReady())
            {
                GatherBuddy.Log.Debug("[CraftingQueueProcessor] Deferring job switch: zone transition, Lifestream active, or screen not ready");
                _jobSwitchRequestedFor = 0u;
                return;
            }

            if (_tasks.Count == 0 && _jobSwitchRequestedFor != requiredJob)
            {
                GatherBuddy.Log.Information($"[CraftingQueueProcessor] Job switch needed: {requiredJob}");
                var needExitCraft = CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleBetween;

                if (needExitCraft)
                {
                    GatherBuddy.Log.Debug("[CraftingQueueProcessor] Queueing TaskExitCraft before job switch");
                    _tasks.Add(() => CraftingTasks.TaskExitCraft());
                }

                _tasks.Add(() =>
                {
                    if (Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.BetweenAreas51])
                    {
                        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Waiting for zone transition to complete before job switch");
                        return CraftingTasks.TaskResult.Retry;
                    }
                    if (Lifestream.Enabled && Lifestream.IsBusy())
                    {
                        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Waiting for Lifestream to finish before job switch");
                        return CraftingTasks.TaskResult.Retry;
                    }
                    if (!GenericHelpers.IsScreenReady())
                    {
                        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Waiting for screen ready before job switch");
                        return CraftingTasks.TaskResult.Retry;
                    }
                    SwitchJob(requiredJob);
                    return CraftingTasks.TaskResult.Done;
                });
                _jobSwitchRequestedFor = requiredJob;
            }
            else if (_tasks.Count == 0 && _jobSwitchRequestedFor == requiredJob)
            {
                GatherBuddy.Log.Debug("[CraftingQueueProcessor] Job switch task completed but job unchanged, resetting for retry");
                _jobSwitchRequestedFor = 0u;
            }
        }
        else
        {
            _jobSwitchRequestedFor = 0u;
            TransitionToRaphaelOrCraft();
        }
    }

    private void TransitionToRaphaelOrCraft()
    {
        if (NeedsMateria())
        {
            GatherBuddy.Log.Information("[CraftingQueueProcessor] Equipment has 100% spiritbond, extracting materia");
            QueueMateriaTasks();
            _currentState = QueueState.ExtractingMateria;
            StateChanged?.Invoke(_currentState);
            return;
        }

        if (NeedsRepair())
        {
            GatherBuddy.Log.Information("[CraftingQueueProcessor] Equipment needs repair before crafting");
            QueueRepairTasks();
            _currentState = QueueState.Repairing;
            StateChanged?.Invoke(_currentState);
            return;
        }


        if (_currentQueueIndex < QueueItems.Count)
        {
            var currentItem = QueueItems[_currentQueueIndex];
            var currentRecipe = RecipeManager.GetRecipe(currentItem.RecipeId);
            if (currentRecipe != null)
            {
                var executionContext = CraftingContextResolver.ResolveExecutionContext(currentItem, currentRecipe.Value, _listConsumables);
                if (_raphaelCoordinator == null || !CraftingContextResolver.UsesRaphaelSolver(executionContext) || CraftingGameInterop.CannotStart(currentRecipe.Value))
                {
                    _currentState = QueueState.ReadyForCraft;
                    StateChanged?.Invoke(_currentState);
                    return;
                }
                var r = currentRecipe.Value;
                var isNQOnly = !r.CanHq && !r.IsExpert && !r.ItemResult.Value.AlwaysCollectable && r.RequiredQuality == 0;
                if (isNQOnly || executionContext.UseQuickSynthesis)
                {
                    _currentState = QueueState.ReadyForCraft;
                    StateChanged?.Invoke(_currentState);
                    return;
                }
            }
        }

        if (_raphaelCoordinator == null)
        {
            _currentState = QueueState.ReadyForCraft;
            StateChanged?.Invoke(_currentState);
            return;
        }

        if (_currentQueueIndex >= QueueItems.Count)
        {
            _currentState = QueueState.ReadyForCraft;
            StateChanged?.Invoke(_currentState);
            return;
        }

        var recipeItem = QueueItems[_currentQueueIndex];
        var currentRequest = BuildRaphaelRequestForItem(recipeItem);
        if (currentRequest != null && !_enqueuedRaphaelRequests.ContainsKey(currentRequest.GetKey()))
        {
            if (HasEnqueuedRaphaelRecipe(currentRequest.RecipeId))
            {
                GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Enqueuing additional Raphael variant for recipe {currentRequest.RecipeId} (key: {currentRequest.GetKey()})");
            }

            _enqueuedRaphaelRequests[currentRequest.GetKey()] = currentRequest;
            _raphaelCoordinator!.EnqueueSolvesFromRequests(new[] { currentRequest });
            _currentState = QueueState.WaitingForRaphaelSolution;
            StateChanged?.Invoke(_currentState);
            return;
        }

        if (IsRaphaelSolutionReady(recipeItem))
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Raphael solution ready for recipe {recipeItem.RecipeId}");
            _currentState = QueueState.ReadyForCraft;
            StateChanged?.Invoke(_currentState);
        }
        else if (IsRaphaelSolutionFailed(recipeItem))
        {
            SkipFailedRaphaelItem(recipeItem);
        }
        else
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Waiting for Raphael solution for recipe {recipeItem.RecipeId}");
            _currentState = QueueState.WaitingForRaphaelSolution;
            StateChanged?.Invoke(_currentState);
        }
    }

    private void CheckRaphaelSolutionReady()
    {
        if (_currentQueueIndex >= QueueItems.Count)
        {
            _currentState = QueueState.ReadyForCraft;
            StateChanged?.Invoke(_currentState);
            return;
        }

        var recipeItem = QueueItems[_currentQueueIndex];

        if (IsRaphaelSolutionReady(recipeItem))
        {
            GatherBuddy.Log.Information($"[CraftingQueueProcessor] Raphael solution ready for recipe {recipeItem.RecipeId}");
            _currentState = QueueState.ReadyForCraft;
            StateChanged?.Invoke(_currentState);
        }
        else if (IsRaphaelSolutionFailed(recipeItem))
        {
            SkipFailedRaphaelItem(recipeItem);
        }
        else
        {
            var request = BuildRaphaelRequestForItem(recipeItem);
            if (request != null && _raphaelCoordinator != null)
            {
                _raphaelCoordinator.ReenqueueIfMissing(request);
            }
        }
    }

    private bool IsRaphaelSolutionReady(CraftingListItem recipeItem)
    {
        if (_raphaelCoordinator == null)
        {
            return false;
        }

        var request = BuildRaphaelRequestForItem(recipeItem);
        if (request == null)
        {
            return false;
        }

        return _raphaelCoordinator.TryGetSolution(request, out var solution) && solution != null && !solution.IsFailed;
    }

    private bool IsRaphaelSolutionFailed(CraftingListItem recipeItem)
    {
        if (_raphaelCoordinator == null)
        {
            return false;
        }

        var request = BuildRaphaelRequestForItem(recipeItem);
        return request != null && _raphaelCoordinator.HasFailedSolution(request, out _);
    }

    private bool EnsureRaphaelSolutionReadyForCurrentCraft(CraftingListItem recipeItem, Recipe recipe, CraftingExecutionContext executionContext)
    {
        if (_raphaelCoordinator == null || !CraftingContextResolver.UsesRaphaelSolver(executionContext) || CraftingGameInterop.CannotStart(recipe))
        {
            return true;
        }

        var isNQOnly = !recipe.CanHq && !recipe.IsExpert && !recipe.ItemResult.Value.AlwaysCollectable && recipe.RequiredQuality == 0;
        if (isNQOnly)
        {
            return true;
        }

        var currentRequest = BuildRaphaelRequestForItem(recipeItem);
        if (currentRequest == null)
        {
            return true;
        }

        if (!_enqueuedRaphaelRequests.ContainsKey(currentRequest.GetKey()))
        {
            if (HasEnqueuedRaphaelRecipe(currentRequest.RecipeId))
            {
                GatherBuddy.Log.Debug($@"[CraftingQueueProcessor] Raphael request changed before craft start for recipe {currentRequest.RecipeId}, enqueueing key {currentRequest.GetKey()}");
            }

            _enqueuedRaphaelRequests[currentRequest.GetKey()] = currentRequest;
            _raphaelCoordinator.EnqueueSolvesFromRequests(new[] { currentRequest });
            _currentState = QueueState.WaitingForRaphaelSolution;
            StateChanged?.Invoke(_currentState);
            return false;
        }

        if (_raphaelCoordinator.TryGetSolution(currentRequest, out var solution) && solution != null && !solution.IsFailed)
        {
            return true;
        }

        if (_raphaelCoordinator.HasFailedSolution(currentRequest, out _))
        {
            SkipFailedRaphaelItem(recipeItem);
            return false;
        }
        _raphaelCoordinator.ReenqueueIfMissing(currentRequest);
        _currentState = QueueState.WaitingForRaphaelSolution;
        StateChanged?.Invoke(_currentState);
        return false;
    }

    private unsafe void StartNextCraft()
    {
        if (_currentQueueIndex >= QueueItems.Count)
        {
            CompleteQueue();
            return;
        }

        if (_consumableDelayUntil != DateTime.MinValue)
        {
            if (DateTime.Now < _consumableDelayUntil)
            {
                return;
            }

            _consumableDelayUntil = DateTime.MinValue;
        }

        if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.QuickSynthesis)
        {
            var isComplete = IsQuickSynthesisComplete();
            if (isComplete)
            {
                GatherBuddy.Log.Information($"[CraftingQueueProcessor] Quick synthesis complete, closing window");
                CloseQuickSynthWindow();
            }
            return;
        }

        if (CraftingGameInterop.CurrentState != CraftingGameInterop.CraftState.IdleNormal &&
            CraftingGameInterop.CurrentState != CraftingGameInterop.CraftState.IdleBetween)
        {
            return;
        }

        if (IsInventoryFull())
        {
            PauseForInventoryFull("Queue paused because crafting cannot start with a full inventory.");
            return;
        }

        var recipeItem = QueueItems[_currentQueueIndex];

        if (recipeItem.Options.Skipping)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Skipping recipe {recipeItem.RecipeId} (Skipping flag)");
            SkipToNextRecipe();
            return;
        }

        var recipe = RecipeManager.GetRecipe(recipeItem.RecipeId);
        if (recipe == null)
        {
            GatherBuddy.Log.Error($"[CraftingQueueProcessor] Could not find recipe {recipeItem.RecipeId}");
            SkipToNextRecipe();
            return;
        }

        var executionContext = CraftingContextResolver.ResolveExecutionContext(recipeItem, recipe.Value, _listConsumables);
        var consumableSettings = executionContext.ConsumableSettings;
        if (consumableSettings != null)
        {
            var allApplied = ConsumableChecker.ApplyConsumables(consumableSettings);
            if (!allApplied)
            {
                if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleBetween)
                {
                    GatherBuddy.Log.Debug("[CraftingQueueProcessor] Need to apply consumables, exiting crafting log first");
                    _tasks.Add(() => CraftingTasks.TaskExitCraft());
                    _consumableDelayUntil = DateTime.Now.AddSeconds(5);
                }
                else
                {
                    GatherBuddy.Log.Debug("[CraftingQueueProcessor] Applied consumables, delaying craft start by 3 seconds");
                    _consumableDelayUntil = DateTime.Now.AddSeconds(3);
                }
                return;
            }
        }

        if (recipeItem.Options.NQOnly && recipe.Value.CanQuickSynth && !executionContext.HasCraftedBefore)
        {
            GatherBuddy.Log.Information($"[CraftingQueueProcessor] Recipe not yet crafted — using normal craft first: {recipe.Value.ItemResult.Value.Name.ExtractText()}");
        }

        var useQuickSynthesis = executionContext.UseQuickSynthesis;
        var qualityPolicy = executionContext.QualityPolicy;
        var craftQuantity = (uint)recipeItem.Quantity;

        if (useQuickSynthesis)
        {
            var batchConsumableSettings = consumableSettings;
            var batchQualityPolicy = qualityPolicy;
            var maxBatchSize = 1;
            for (var i = _currentQueueIndex + 1; i < QueueItems.Count && maxBatchSize < 99; i++)
            {
                var nextItem = QueueItems[i];
                if (!CanBatchQuickSynth(recipeItem, nextItem, recipe.Value, batchConsumableSettings, batchQualityPolicy))
                {
                    break;
                }

                maxBatchSize++;
            }

            craftQuantity = (uint)maxBatchSize;
            GatherBuddy.Log.Information($"[CraftingQueueProcessor] Using Quick Synthesis for {recipe.Value.ItemResult.Value.Name.ExtractText()} x{craftQuantity}");
        }

        UpdateCurrentRecipeTracking((int)craftQuantity);

        CraftingGameInterop.SetQualityPolicy(qualityPolicy);

        var forceProgressOnlyUnlockCraft = executionContext.ForceProgressOnlyUnlockCraft;

        if (forceProgressOnlyUnlockCraft)
        {
            GatherBuddy.Log.Debug(
                $"[CraftingQueueProcessor] Forcing ProgressOnly solver for unlock craft of {recipe.Value.ItemResult.Value.Name.ExtractText()} to preserve NQ output");
        }

        var selectedMacroId = executionContext.SelectedMacroId;
        CraftingGameInterop.SetSelectedMacro(selectedMacroId);
        if (!string.IsNullOrEmpty(selectedMacroId))
        {
            GatherBuddy.Log.Information($"[CraftingQueueProcessor] Using macro: {selectedMacroId}");
        }
        var effectiveSolverMode = executionContext.EffectiveSolverMode;
        if (!EnsureRaphaelSolutionReadyForCurrentCraft(recipeItem, recipe.Value, executionContext))
        {
            return;
        }

        CraftingGameInterop.ReloadSolversForCraft(effectiveSolverMode, !forceProgressOnlyUnlockCraft);
        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Effective solver mode for this craft: {effectiveSolverMode}");

        _lastCraftWasQuickSynth = useQuickSynthesis;
        _hqBefore = HqHeld(recipe.Value.ItemResult.RowId);
        GatherBuddy.Log.Information($"[CraftingQueueProcessor] Starting craft {_currentQueueIndex + 1}/{QueueItems.Count}: {recipe.Value.ItemResult.Value.Name} x{craftQuantity}");
        CraftingGameInterop.StartCraft(recipe.Value, craftQuantity, useQuickSynthesis);
        _currentState = QueueState.Crafting;
        StateChanged?.Invoke(_currentState);
    }

    private bool CanBatchQuickSynth(
        CraftingListItem currentItem,
        CraftingListItem nextItem,
        Recipe recipe,
        RecipeCraftSettings? currentConsumableSettings,
        CraftingQualityPolicy currentQualityPolicy)
    {
        if (nextItem.Options.Skipping || nextItem.RecipeId != currentItem.RecipeId)
        {
            return false;
        }

        var nextExecutionContext = CraftingContextResolver.ResolveExecutionContext(nextItem, recipe, _listConsumables);
        if (!nextExecutionContext.UseQuickSynthesis)
        {
            return false;
        }

        if (!AreConsumableSettingsEquivalent(currentConsumableSettings, nextExecutionContext.ConsumableSettings))
        {
            return false;
        }

        return AreQualityPoliciesEquivalent(currentQualityPolicy, nextExecutionContext.QualityPolicy);
    }

    private static bool AreConsumableSettingsEquivalent(RecipeCraftSettings? left, RecipeCraftSettings? right)
    {
        if (left == null || right == null)
        {
            return left == right;
        }

        return left.FoodItemId == right.FoodItemId
            && left.FoodHQ == right.FoodHQ
            && left.MedicineItemId == right.MedicineItemId
            && left.MedicineHQ == right.MedicineHQ
            && left.ManualItemId == right.ManualItemId
            && left.SquadronManualItemId == right.SquadronManualItemId;
    }

    private static bool AreQualityPoliciesEquivalent(CraftingQualityPolicy left, CraftingQualityPolicy right)
    {
        if (left.OverrideMode != right.OverrideMode || left.HasExplicitHQRequirements != right.HasExplicitHQRequirements)
        {
            return false;
        }

        if (left.IngredientDemands.Count != right.IngredientDemands.Count)
        {
            return false;
        }

        foreach (var (itemId, leftDemand) in left.IngredientDemands)
        {
            if (!right.IngredientDemands.TryGetValue(itemId, out var rightDemand) || leftDemand != rightDemand)
            {
                return false;
            }
        }

        return true;
    }


    private void OnQuickSynthProgress(int current, int max)
    {
        if (current == 0)
        {
            return;
        }

        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Quick synth progress: {current}/{max}, incrementing index");
        _currentQueueIndex++;
        _currentProcessedRecipeCount++;

        if (current == max)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Quick synth batch complete");
        }
    }

    public void OnCraftFinished(Recipe? recipe, bool cancelled)
    {
        if (_currentState != QueueState.Crafting)
        {
            return;
        }

        _craftHangSince = DateTime.MinValue;

        if (recipe != null)
        {
            _missingIngredientFailures.Remove(recipe.Value.RowId);
        }

        // an attempt the recipe note refused made nothing, so only a finished craft counts as having set out
        _setOut |= !cancelled;
        if (cancelled)
        {
            if (IsInventoryFull())
            {
                PauseForInventoryFull("Queue paused because the inventory filled during crafting.");
                return;
            }
            GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Craft cancelled at index {_currentQueueIndex}");
            CompleteQueue();
            return;
        }

        if (recipe != null && _executionPlan != null && GatherBuddy.CraftingListManager.GetListByID(_executionPlan.ListId) is { AimForHq: true } list
         && list.Recipes.Any(r => r.RecipeId == recipe.Value.RowId) && CraftingListDefinition.CanComeOutHq(recipe.Value))
        {
            var hq = HqHeld(recipe.Value.ItemResult.RowId) > _hqBefore;
            _hqOutcomes[recipe.Value.RowId] = hq || _hqOutcomes.GetValueOrDefault(recipe.Value.RowId);
            if (list.NoteTried(recipe.Value.RowId))
            {
                ForkTrace.Info($"only HQ counts: {recipe.Value.ItemResult.Value.Name.ExtractText()} has had its try on '{list.Name}', came out {(hq ? "HQ" : "NQ")}");
                GatherBuddy.CraftingListManager.SaveList(list);
                GcMissions.TriedChanged(list);
            }
        }

        if (!_lastCraftWasQuickSynth)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Normal craft completed, moving to next");
            _currentQueueIndex++;
            UpdateCurrentRecipeTracking();
        }
        else
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Quick synth batch completed (index already advanced by progress events)");
        }

        if (_currentQueueIndex >= QueueItems.Count)
        {
            CompleteQueue();
        }
        else
        {
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
        }
    }

    private bool HandlePreparationFailure()
    {
        if (!CraftingGameInterop.TryConsumePreparationFailure(out var failure))
        {
            return false;
        }

        if (_currentQueueIndex >= QueueItems.Count)
        {
            return false;
        }

        var currentRecipeId = QueueItems[_currentQueueIndex].RecipeId;
        if (failure.RecipeId != currentRecipeId)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Ignoring stale preparation failure for recipe {failure.RecipeId}; current recipe is {currentRecipeId}");
            return false;
        }

        _craftHangSince = DateTime.MinValue;
        var recipe = RecipeManager.GetRecipe(failure.RecipeId);
        var itemName = recipe != null ? recipe.Value.ItemResult.Value.Name.ExtractText() : $"Recipe {failure.RecipeId}";
        if (failure.Reason == CraftingGameInterop.CraftPreparationFailureReason.RecipeLocked)
        {
            _runReasons[failure.RecipeId] = $"needs {failure.Details}";
            Communicator.PrintError($"[GatherBuddy] '{itemName}' needs {failure.Details}; skipping it (fork).");
            GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Skipping '{itemName}' (recipe {failure.RecipeId}): {failure.Details}");
            SkipRemainingRecipeInstances(failure.RecipeId);
            return true;
        }
        if (failure.Reason == CraftingGameInterop.CraftPreparationFailureReason.JobLevelTooLow)
        {
            _runReasons[failure.RecipeId] = $"needs {failure.Details.Split(" (")[0]}, yours is {failure.AvailableNQ}";
            var end = QueueItems.Count;
            if (_deferredForLevel.Add(failure.RecipeId))
            {
                var deferred = DeferRemainingInstances(failure.RecipeId);
                Communicator.PrintError($"[GatherBuddy] '{itemName}' needs {failure.Details}; trying it again at the end of the run (fork).");
                GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Deferred {deferred} instance(s) of '{itemName}' (recipe {failure.RecipeId}) to the end of the run: {failure.Details}");
            }
            else
            {
                Communicator.PrintError($"[GatherBuddy] '{itemName}' still needs {failure.Details}; skipping it (fork).");
                GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Skipping '{itemName}' (recipe {failure.RecipeId}): {failure.Details}");
            }
            SkipRemainingRecipeInstances(failure.RecipeId, end);
            return true;
        }
        var priorFailures = _missingIngredientFailures.GetValueOrDefault(failure.RecipeId);
        var failureContext = failure.Reason switch
        {
            CraftingGameInterop.CraftPreparationFailureReason.MissingMaterialsUnableToQuickSynth => "quick synthesis material pre-check",
            _ => "RecipeNote ingredient assignment",
        };

        if (priorFailures == 0)
        {
            _missingIngredientFailures[failure.RecipeId] = 1;
            GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Missing materials caused {failureContext} failure for '{itemName}' (recipe {failure.RecipeId}): {failure.Details}. Retrying once before skipping remaining instances.");
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
            return true;
        }
        _missingIngredientFailures.Remove(failure.RecipeId);
        // a precraft put off to the end of the run is not a shortage yet: the craft that needs it follows it there
        if (failure.ItemId != 0 && _deferredForLevel.Any(id => RecipeManager.GetRecipe(id)?.ItemResult.RowId == failure.ItemId) && _deferredBehindLevel.Add(failure.RecipeId))
        {
            var end      = QueueItems.Count;
            var deferred = DeferRemainingInstances(failure.RecipeId);
            _runReasons[failure.RecipeId] = $"missing {MissingName(failure)}";
            Communicator.PrintError($"[GatherBuddy] '{itemName}' is missing {Missing(failure)}, which is tried again at the end of the run; so is this (fork).");
            GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Deferred {deferred} instance(s) of '{itemName}' (recipe {failure.RecipeId}) behind its precraft: {failure.Details}");
            SkipRemainingRecipeInstances(failure.RecipeId, end);
            return true;
        }
        GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Missing materials caused {failureContext} to fail again for '{itemName}' (recipe {failure.RecipeId}): {failure.Details}. Pausing for the player.");
        var short_ = QueueItems.Where(i => !i.Options.Skipping && (i.RecipeId == failure.RecipeId || failure.ItemId != 0 && Needs(i.RecipeId, failure.ItemId)))
            .Select(i => i.RecipeId).Distinct().ToList();
        var missing = Missing(failure);
        PauseForCrafts(short_.Select(id => $"{SkippedRecipes.NameOf(id)} (missing {missing})").ToList(),
            TextRules.MissingAtCraft(itemName, missing), TextRules.MissingAtCraftReason(itemName, missing),
            () =>
            {
                foreach (var id in short_)
                {
                    _runReasons[id] = $"missing {MissingName(failure)}";
                    SkipRemainingRecipeInstances(id);
                }
                ForkTrace.Info($"crafting run: the player leaves out {string.Join(", ", short_.Select(SkippedRecipes.NameOf))}");
                _currentState = QueueState.WaitingForJobSwitch;
                StateChanged?.Invoke(_currentState);
            },
            () =>
            {
                _currentState = QueueState.WaitingForJobSwitch;
                StateChanged?.Invoke(_currentState);
            });
        return true;
    }

    private static bool Needs(uint recipeId, uint itemId)
        => RecipeManager.GetRecipe(recipeId) is { } recipe && RecipeManager.GetIngredients(recipe).Any(i => i.itemId == itemId);

    private static unsafe int HqHeld(uint itemId)
    {
        var manager = InventoryManager.Instance();
        return manager == null ? 0 : Math.Max(0, manager->GetInventoryItemCount(itemId, true, false, true));
        }

    private int DeferRemainingInstances(uint recipeId)
        => QueueRules.AppendCopies(QueueItems, _currentQueueIndex,
            item => item.RecipeId == recipeId && !item.Options.Skipping,
            item => new CraftingListItem(item.RecipeId, item.Quantity)
            {
                Options = new ListItemOptions { NQOnly = item.Options.NQOnly },
                IngredientPreferences = item.IngredientPreferences, ConsumableOverrides = item.ConsumableOverrides,
                IsOriginalRecipe = item.IsOriginalRecipe, CraftSettings = item.CraftSettings, QualityPolicy = item.QualityPolicy,
            });

    private void SkipRemainingRecipeInstances(uint recipeId, int? end = null)
    {
        var skippedCount = QueueRules.MarkRange(QueueItems, _currentQueueIndex, end ?? QueueItems.Count,
            queueItem => queueItem.RecipeId == recipeId && !queueItem.Options.Skipping,
            (queueItem, i) =>
            {
                queueItem.Options.Skipping = true;
                GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Marked queue index {i} for recipe {recipeId} as skipped after repeated missing-material preparation failure");
            });

        _missingIngredientFailures.Remove(recipeId);
        GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Marked {skippedCount} remaining instance(s) of recipe {recipeId} to skip");
        SkipToNextRecipe();
    }


    private void SkipFailedRaphaelItem(CraftingListItem recipeItem)
    {
        var recipeId = recipeItem.RecipeId;
        var recipe = RecipeManager.GetRecipe(recipeId);
        var itemName = recipe != null ? recipe.Value.ItemResult.Value.Name.ExtractText() : $"Recipe {recipeId}";

        var failureReason = "unknown";
        if (_raphaelCoordinator != null)
        {
            var request = BuildRaphaelRequestForItem(recipeItem);
            if (request != null)
            {
                _raphaelCoordinator.HasFailedSolution(request, out failureReason);
            }
        }

        GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Skipping '{itemName}' (recipe {recipeId}) - Raphael solution failed: {failureReason ?? "unknown"}");
        if (TextRules.IsNoSolution(failureReason))
        {
            _runReasons[recipeId] = "your stats cannot finish it";
            Communicator.PrintError($"[GatherBuddy] '{itemName}' cannot be finished with your current stats; skipping it (fork).");
        }
        else
        {
            var brief = DoctorNote.Brief(failureReason);
            _runReasons[recipeId] = "no Raphael solution";
            Communicator.PrintError($"[GatherBuddy] '{itemName}' has no Raphael solution ({brief}); skipping it (fork).");
            DoctorNote.Set($"the Raphael solver failed in a crafting run ({brief}); recipes that need it are skipped until it solves one again");
        }
        _currentQueueIndex++;

        if (_currentQueueIndex >= QueueItems.Count)
        {
            CompleteQueue();
        }
        else
        {
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
        }
    }

    private RaphaelSolveRequest? BuildRaphaelRequestForItem(CraftingListItem recipeItem)
    {
        var recipeId = recipeItem.RecipeId;
        var recipe = RecipeManager.GetRecipe(recipeId);
        if (recipe == null)
        {
            return null;
        }

        var isNQOnly = !recipe.Value.CanHq && !recipe.Value.IsExpert && !recipe.Value.ItemResult.Value.AlwaysCollectable && recipe.Value.RequiredQuality == 0;
        if (isNQOnly)
        {
            return null;
        }

        var executionContext = CraftingContextResolver.ResolveExecutionContext(recipeItem, recipe.Value, _listConsumables);
        if (!CraftingContextResolver.UsesRaphaelSolver(executionContext))
        {
            return null;
        }

        return CraftingContextResolver.TryBuildSimulationContext(recipe.Value, executionContext, CraftingStatsSource.PreferCurrentJobStats, out var simulationContext)
            ? simulationContext.RaphaelRequest
            : null;
    }

    private void SkipToNextRecipe()
    {
        _currentQueueIndex++;
        if (_currentQueueIndex >= QueueItems.Count)
        {
            CompleteQueue();
        }
        else
        {
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
        }
    }

    private static string MissingName(CraftingGameInterop.CraftPreparationFailure failure)
        => failure.ItemId == 0
            ? "materials"
            : Dalamud.GameData.GetExcelSheet<Item>()?.GetRowOrDefault(failure.ItemId)?.Name.ExtractText() ?? $"item {failure.ItemId}";

    private static string Missing(CraftingGameInterop.CraftPreparationFailure failure)
        => failure.ItemId == 0
            ? "materials"
            : $"{MissingName(failure)} (needs {failure.Needed}, you have {failure.AvailableNQ + failure.AvailableHQ})";

    private void AnnounceRunEnd()
    {
        var done   = QueueItems.Where(i => !i.Options.Skipping).Select(i => i.RecipeId).Distinct().ToList();
        var failed = QueueItems.Select(i => i.RecipeId).Distinct().Where(id => !done.Contains(id))
            .Select(id => _runReasons.TryGetValue(id, out var why) ? $"{SkippedRecipes.NameOf(id)} ({why})" : SkippedRecipes.NameOf(id)).ToList();
        if (QueueItems.Count == 0)
        {
            Communicator.PrintRun("[GatherBuddy] Run finished: nothing in this list was left to craft (fork).", tone: Communicator.Tone.Info);
            Dalamud.ToastGui.ShowNormal("GatherBuddy: run finished, nothing left to craft");
        }
        else if (failed.Count == 0)
        {
            Communicator.PrintRun($"[GatherBuddy] Run finished: all {done.Count} recipe(s) done (fork).", tone: Communicator.Tone.Good);
            Dalamud.ToastGui.ShowNormal("GatherBuddy: run finished");
        }
        else
        {
            ForkChat.List($"Run finished: {done.Count} recipe(s) done, {failed.Count} could not be made:", failed, 12);
            Dalamud.ToastGui.ShowNormal($"GatherBuddy: run finished, {failed.Count} not made");
        }
    }

    private void CompleteQueue()
    {
        GatherBuddy.Log.Information($"[CraftingQueueProcessor] Queue complete!");
        AnnounceRunEnd();
        RepairPause.ListAtEnd();
        if (CraftingGatherBridge.GatheredInstead is { Count: > 0 } gatheredInstead)
            ForkChat.List($"{gatheredInstead.Count} item(s) could not be bought, so the run gathered them instead:", gatheredInstead, 12);
        if (CraftingGatherBridge.BoughtInstead is { Count: > 0 } boughtInstead)
            ForkChat.List("Bought instead of crafted:", boughtInstead, 12, tone: Communicator.Tone.Info);
        if (CraftingGatherBridge.LeftOut is { Count: > 0 } leftOut)
            ForkChat.List("Left out, out of reach:", leftOut, 12, tone: Communicator.Tone.Info);
        if (_executionPlan != null && GatherBuddy.CraftingListManager.GetListByID(_executionPlan.ListId) is { AimForHq: true } hqList && _hqOutcomes.Count > 0)
        {
            var reset = MissionRules.NextReset(DateTime.UtcNow).ToLocalTime().ToString("HH:mm");
            ForkChat.List("HQ tries:", _hqOutcomes.Select(o => TextRules.HqOutcome(SkippedRecipes.NameOf(o.Key), o.Value, hqList.HqTryOncePerDay, reset)).ToList(), 12,
                tone: Communicator.Tone.Info);
        }
        if (SkippedRecipes.Count > 0)
            ForkChat.List($"{SkippedRecipes.Count} recipe(s) the game would not start stay out of runs:", SkippedRecipes.Names(), 10,
                "Retry skipped (fork) on the Crafting Lists page tries them again.", Communicator.Tone.Info);
        SkippedRecipes.LeftOutThisRun.Clear();
        YesAlready.Unlock();
        GatherBuddy.AutoGather.Enabled = false;

        var craftState = CraftingGameInterop.CurrentState;
        var needExitCraft = craftState == CraftingGameInterop.CraftState.IdleBetween ||
                            craftState == CraftingGameInterop.CraftState.WaitFinish ||
                            craftState == CraftingGameInterop.CraftState.QuickSynthesis ||
                            Dalamud.Conditions[ConditionFlag.Crafting];
        if (needExitCraft)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Queueing TaskExitCraft to close crafting log");
            _tasks.Add(() => CraftingTasks.TaskExitCraft());
        }

        _currentState = QueueState.Complete;
        StateChanged?.Invoke(_currentState);
        QueueCompleted?.Invoke();
        KeepMarks.EndRun(CraftingGatherBridge.KeepRun);
        RunChat.End();
        // fork: a run with nothing left to craft went nowhere, so it does no after-run trip
        if (QueueItems.Count > 0 && _currentQueueIndex >= QueueItems.Count && AfterRunRepair.Wanted(false))
            AfterRunRepair.Start("crafting run done", false);
    }

    private static string GetJobName(uint jobId)
    {
        return jobId switch
        {
            8 => "Carpenter",
            9 => "Blacksmith",
            10 => "Armorer",
            11 => "Goldsmith",
            12 => "Leatherworker",
            13 => "Weaver",
            14 => "Alchemist",
            15 => "Culinarian",
            _ => $"Job {jobId}"
        };
    }

    private unsafe void SwitchJob(uint jobId)
    {
        try
        {
            var gearsetModule = RaptureGearsetModule.Instance();
            if (gearsetModule == null)
            {
                GatherBuddy.Log.Error("Failed to get gearset module");
                return;
            }

            if (GearsetStatsReader.TryResolveExistingGearsetIndex(gearsetModule, jobId, out var gearsetIndex))
            {
                gearsetModule->EquipGearset(gearsetIndex);
                GatherBuddy.Log.Information($"Equipped gearset {gearsetIndex} for job {jobId}");
                return;
            }

            var jobName = GetJobName(jobId);
            GatherBuddy.Log.Error($"[CraftingQueueProcessor] No gearset found for {jobName} (Job ID: {jobId})");
            Communicator.PrintRun($"[GatherBuddy] Cannot continue crafting: No gearset found for {jobName}. Please create a gearset for this job.");
            CompleteQueue();
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"Failed to switch job: {ex.Message}");
        }
    }

    private unsafe void EnqueueRaphaelSolvesFromCraftStates(List<CraftingListItem> queue)
    {
        if (_raphaelCoordinator == null)
        {
            return;
        }

        var recipeSheet = Dalamud.GameData.GetExcelSheet<Recipe>();
        if (recipeSheet == null)
        {
            GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Cannot get recipe sheet for Raphael enqueue");
            return;
        }

        var requests = new List<RaphaelSolveRequest>();
        foreach (var item in queue)
        {
            try
            {
                if (!recipeSheet.TryGetRow(item.RecipeId, out var recipe))
                {
                    continue;
                }

                var executionContext = CraftingContextResolver.ResolveExecutionContext(item, recipe, _listConsumables);
                if (!CraftingContextResolver.UsesRaphaelSolver(executionContext))
                {
                    continue;
                }

                var isNQOnly = !recipe.CanHq && !recipe.IsExpert && !recipe.ItemResult.Value.AlwaysCollectable && recipe.RequiredQuality == 0;
                if (isNQOnly || executionContext.UseQuickSynthesis)
                {
                    continue;
                }

                if (!CraftingContextResolver.TryBuildSimulationContext(recipe, executionContext, CraftingStatsSource.AlwaysGearsetStats, out var simulationContext))
                {
                    var requiredJob = (uint)(recipe.CraftType.RowId + 8);
                    GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Could not read gearset stats for job {requiredJob}, no gearset found");
                    continue;
                }

                requests.Add(simulationContext.RaphaelRequest);
                _enqueuedRaphaelRequests.TryAdd(simulationContext.RaphaelRequest.GetKey(), simulationContext.RaphaelRequest);
            }
            catch (Exception ex)
            {
                GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Failed to read gearset stats for recipe {item.RecipeId}: {ex.Message}");
            }
        }

        if (requests.Count > 0)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Enqueuing {requests.Count} requests with effective consumables");
            _raphaelCoordinator.ClearIfAutoEnabled();
            _raphaelCoordinator.EnqueueSolvesFromRequests(requests, RaphaelSolvePriority.Background);
        }
    }


    private static bool NeedsRepair()
    {
        if (!GatherBuddy.Config.VulcanRepairConfig.Enabled)
        {
            return false;
        }

        var repairThreshold = GatherBuddy.Config.VulcanRepairConfig.RepairThreshold;
        return RepairManager.NeedsRepair(repairThreshold);
    }

    private unsafe void QueueRepairTasks()
    {
        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Queueing repair tasks");
        CraftingTasks.ResetRepairState();

        var needExitCraft = CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleBetween;
        if (needExitCraft)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Queueing TaskExitCraft before repair");
            _tasks.Add(() => CraftingTasks.TaskExitCraft());
        }

        // fork: with dark matter only there is no mender to fall back on; what the character cannot repair by hand pauses the run at home
        if (RepairPause.DarkMatterOnly)
        {
            QueueSelfRepairOnly();
            return;
        }

        var canSelfRepair = RepairManager.CanRepairAny();
        var hasRepairNPC = RepairManager.RepairNPCNearby(out var npc);
        var prioritizeNPC = GatherBuddy.Config.VulcanRepairConfig.PrioritizeNPCRepair;
        var preferredNPC = GatherBuddy.Config.VulcanRepairConfig.PreferredRepairNPC;
        ForkTrace.Info($"repair (crafting): lowest gear condition {RepairManager.GetMinEquippedPercent()}%, self repair possible={canSelfRepair}, repair NPC nearby={hasRepairNPC}, prioritize NPC={prioritizeNPC}, preferred NPC={(preferredNPC?.Name ?? "none")}");

        if (prioritizeNPC && preferredNPC != null)
        {
            if (hasRepairNPC && npc != null && npc.BaseId == preferredNPC.DataId)
            {
                var repairPrice = RepairManager.GetNPCRepairPrice();
                var gilCount = InventoryManager.Instance()->GetInventoryItemCount(1);

                if (gilCount >= repairPrice)
                {
                    GatherBuddy.Log.Information($"[CraftingQueueProcessor] Using nearby preferred NPC repair (cost: {repairPrice} gil)");
                    _tasks.Add(() => CraftingTasks.TaskInteractWithRepairNPC());
                    _tasks.Add(() => CraftingTasks.TaskSelectRepairFromMenu());
                    _tasks.Add(() => CraftingTasks.TaskExecuteRepair());
                    _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
                    _tasks.Add(() => { TransitionFromRepairComplete(); return CraftingTasks.TaskResult.Done; });
                    return;
                }
                else
                {
                    GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Not enough gil for NPC repair ({gilCount}/{repairPrice})");
                }
            }
        }

        if (prioritizeNPC && preferredNPC != null)
        {
            var repairPrice = RepairManager.GetNPCRepairPrice();
            var gilCount = InventoryManager.Instance()->GetInventoryItemCount(1);

            if (gilCount >= repairPrice)
            {
                GatherBuddy.Log.Information($"[CraftingQueueProcessor] Navigating to preferred repair NPC: {preferredNPC.Name}");
                _tasks.Add(() => CraftingTasks.TaskNavigateToRepairNPC(preferredNPC));
                _tasks.Add(() => CraftingTasks.TaskInteractWithRepairNPC());
                _tasks.Add(() => CraftingTasks.TaskSelectRepairFromMenu());
                _tasks.Add(() => CraftingTasks.TaskExecuteRepair());
                _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
                _tasks.Add(() => { TransitionFromRepairComplete(); return CraftingTasks.TaskResult.Done; });
                return;
            }
            else
            {
                GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Not enough gil for NPC repair ({gilCount}/{repairPrice})");
            }
        }

        if (prioritizeNPC && preferredNPC == null && hasRepairNPC && npc != null)
        {
            var repairPrice = RepairManager.GetNPCRepairPrice();
            var gilCount = InventoryManager.Instance()->GetInventoryItemCount(1);

            if (gilCount >= repairPrice)
            {
                GatherBuddy.Log.Information($"[CraftingQueueProcessor] Using nearby repair NPC (no preferred set, cost: {repairPrice} gil)");
                _tasks.Add(() => CraftingTasks.TaskInteractWithRepairNPC());
                _tasks.Add(() => CraftingTasks.TaskSelectRepairFromMenu());
                _tasks.Add(() => CraftingTasks.TaskExecuteRepair());
                _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
                _tasks.Add(() => { TransitionFromRepairComplete(); return CraftingTasks.TaskResult.Done; });
                return;
            }
            else
            {
                GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Not enough gil for NPC repair ({gilCount}/{repairPrice})");
            }
        }

        if (prioritizeNPC && preferredNPC == null && !hasRepairNPC)
        {
            var currentZoneNPC = FindNearestRepairNPCInCurrentZone();
            if (currentZoneNPC != null)
            {
                var repairPrice = RepairManager.GetNPCRepairPrice();
                var gilCount = InventoryManager.Instance()->GetInventoryItemCount(1);

                if (gilCount >= repairPrice)
                {
                    GatherBuddy.Log.Information($"[CraftingQueueProcessor] Navigating to nearest repair NPC in current zone: {currentZoneNPC.Name}");
                    _tasks.Add(() => CraftingTasks.TaskNavigateToRepairNPC(currentZoneNPC));
                    _tasks.Add(() => CraftingTasks.TaskInteractWithRepairNPC());
                    _tasks.Add(() => CraftingTasks.TaskSelectRepairFromMenu());
                    _tasks.Add(() => CraftingTasks.TaskExecuteRepair());
                    _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
                    _tasks.Add(() => { TransitionFromRepairComplete(); return CraftingTasks.TaskResult.Done; });
                    return;
                }
                else
                {
                    GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Not enough gil for NPC repair ({gilCount}/{repairPrice})");
                }
            }
        }

        if (canSelfRepair)
        {
            GatherBuddy.Log.Information("[CraftingQueueProcessor] Using self-repair");
            _tasks.Add(() => CraftingTasks.TaskOpenRepairWindow());
            _tasks.Add(() => CraftingTasks.TaskExecuteRepair(isSelfRepair: true));
            _tasks.Add(() => CraftingTasks.TaskWaitForRepairAutoClose());
            _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
            _tasks.Add(() => { TransitionFromRepairComplete(); return CraftingTasks.TaskResult.Done; });
            return;
        }

        GatherBuddy.Log.Error("[CraftingQueueProcessor] Cannot repair: no dark matter and no repair NPC available");
        _tasks.Add(() => { CompleteQueue(); return CraftingTasks.TaskResult.Abort; });
    }

    // the lowest condition when the Repair window was last used, -1 once the gear is whole again
    private int _repairedFrom = -1;

    private void QueueSelfRepairOnly()
    {
        var threshold = GatherBuddy.Config.VulcanRepairConfig.RepairThreshold;
        var before    = RepairManager.GetMinEquippedPercent();
        // a second pass at the same condition means the game refused what the rule allowed
        var why = RepairManager.EquippedCheck(c => Math.Ceiling(c / 300.0) < threshold).Blocker(threshold)
         ?? (_repairedFrom >= 0 && before <= _repairedFrom ? RepairRules.StillWorn(threshold) : null);
        ForkTrace.Info($"repair (crafting): lowest gear condition {before}%, dark matter only, {(why == null ? "repairing by hand" : $"paused: {why}")}");
        if (why != null)
        {
            _tasks.Add(() =>
            {
                _currentState = QueueState.WaitingForJobSwitch;
                StateChanged?.Invoke(_currentState);
                PauseForRepair(why);
                return CraftingTasks.TaskResult.Done;
            });
            return;
        }

        _repairedFrom = before;
        _tasks.Add(() => CraftingTasks.TaskOpenRepairWindow());
        _tasks.Add(() => CraftingTasks.TaskShowRepairCategory(RepairRules.Category.Equipped));
        _tasks.Add(() => CraftingTasks.TaskExecuteRepair(isSelfRepair: true));
        _tasks.Add(() => CraftingTasks.TaskWaitForRepairAutoClose());
        _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
        _tasks.Add(() =>
        {
            if (!NeedsRepair())
                _repairedFrom = -1;

            TransitionFromRepairComplete();
            return CraftingTasks.TaskResult.Done;
        });
    }

    private void PauseForRepair(string why)
    {
        _repairedFrom = -1;
        RepairPause.Paused(TextRules.Crafting, why);
        Communicator.PrintRun(TextRules.RunStopped(TextRules.Crafting, why));
        Pause($"Paused: {why}. Fix the cause and press Resume.");
        if (_setOut)
            PauseHome.Request("repair");
        else
            ForkTrace.Info("crafting run paused for repair before it went anywhere, so it stays where it was started");
    }

    private void QueueRetainerBellNavigationTasks()
    {
        if (RetainerWithdrawalNeeded() == false)
        {
            ForkTrace.Info("retainer stage: Allagan Tools shows nothing this run needs in your retainers, so no bell");
            TransitionFromRetainerWithdrawComplete();
            return;
        }

        var bell = RetainerTaskExecutor.FindNearestBellForNavigation();
        if (bell == null && !_bellTravelTried)
        {
            _bellTravelTried = true;
            _setOut          = true;
            var travel = _bellTravel = new BellTravel();
            _tasks.Add(travel.Tick);
            _tasks.Add(() =>
            {
                _bellTravel = null;
                if (travel.Failure != null)
                    PauseRetainersStoppedShort($"no summoning bell could be reached ({travel.Failure})");
                else
                    QueueRetainerBellNavigationTasks();
                return CraftingTasks.TaskResult.Done;
            });
            return;
        }

        if (bell == null)
        {
            PauseRetainersStoppedShort("no summoning bell was in sight where the trip ended");
            return;
        }

        _retainerBellNavigator = new RetainerBellNavigator();
        if (!_retainerBellNavigator.StartNavigation(bell))
        {
            GatherBuddy.Log.Warning("[CraftingQueueProcessor] Failed to start retainer bell navigation");
            _currentState = QueueState.WithdrawingFromRetainer;
            QueueRetainerWithdrawalTasks();
            return;
        }

        _setOut = true;

        _tasks.Add(() =>
        {
            if (_retainerBellNavigator == null)
            {
                return CraftingTasks.TaskResult.Done;
            }

            _retainerBellNavigator.Update();
            if (_retainerBellNavigator.IsComplete)
            {
                if (_retainerBellNavigator.IsFailed)
                {
                    GatherBuddy.Log.Warning("[CraftingQueueProcessor] Retainer bell navigation failed, proceeding to withdrawal anyway");
                }

                return CraftingTasks.TaskResult.Done;
            }
            return CraftingTasks.TaskResult.Retry;
        });

        _tasks.Add(() =>
        {
            _currentState = QueueState.WithdrawingFromRetainer;
            QueueRetainerWithdrawalTasks();
            return CraftingTasks.TaskResult.Done;
        });
    }

    private void QueueRetainerWithdrawalTasks()
    {
        RefreshRetainerRestockPlanForWithdrawal();
        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Building retainer withdrawal plan ({RetainerPrecraftTargets.Count} craftable pull target(s), {MaterialTargets.Count} leaf material(s))");

        var (combinedItems, qualityTargets) = RetainerWithdrawalTargets();
        _retainerExecutor = new RetainerTaskExecutor(combinedItems, qualityTargets, RetainerPrecraftTargets.Keys.ToHashSet());

        QueueRetainerWithdrawalExecutionTasks();
    }

    private (Dictionary<uint, int> Items, Dictionary<uint, IngredientQualityDemand> Quality) RetainerWithdrawalTargets()
    {
        var combinedItems = new Dictionary<uint, int>(MaterialTargets);
        foreach (var (k, v) in RetainerPrecraftTargets)
        {
            if (combinedItems.ContainsKey(k))
            {
                combinedItems[k] += v;
            }
            else
            {
                combinedItems[k] = v;
            }
        }

        return (combinedItems, _executionPlan?.BuildQualityTargetsForItems(combinedItems) ?? new Dictionary<uint, IngredientQualityDemand>());
    }

    // fork: answered from Allagan Tools' record before any bell, on the plan made at Start (planning again repeats its chat lines);
    // null when the record knows no retainers, and the bell decides as before
    private bool? RetainerWithdrawalNeeded()
    {
        var (items, quality) = RetainerWithdrawalTargets();
        return RetainerTaskExecutor.WouldTakeAnything(items, quality, RetainerPrecraftTargets.Keys.ToHashSet());
    }

    private void RefreshRetainerRestockPlanForWithdrawal()
    {
        if (!_retainerRestock || !AllaganTools.Enabled || _executionPlan == null)
        {
            return;
        }

        var previousMaterials = new Dictionary<uint, int>(MaterialTargets);
        var previousPrecraftItems = new Dictionary<uint, int>(RetainerPrecraftTargets);
        var previousQueueCount = QueueItems.Count;
        _executionPlan.RefreshForRetainerWithdrawal();

        LogRetainerPlanDifferences("leaf material", previousMaterials, MaterialTargets);
        LogRetainerPlanDifferences("craftable pull", previousPrecraftItems, RetainerPrecraftTargets);

        if (previousQueueCount != QueueItems.Count)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Retainer queue plan refreshed: {previousQueueCount} -> {QueueItems.Count} crafts");
        }
    }

    private bool HasEnqueuedRaphaelRecipe(uint recipeId)
    {
        foreach (var request in _enqueuedRaphaelRequests.Values)
        {
            if (request.RecipeId == recipeId)
            {
                return true;
            }
        }

        return false;
    }

    private static void LogRetainerPlanDifferences(string label, Dictionary<uint, int> previousPlan, Dictionary<uint, int> refreshedPlan)
    {
        var changes = new List<(uint ItemId, int PreviousAmount, int RefreshedAmount)>();
        foreach (var (itemId, previousAmount) in previousPlan)
        {
            var refreshedAmount = refreshedPlan.GetValueOrDefault(itemId);
            if (previousAmount != refreshedAmount)
            {
                changes.Add((itemId, previousAmount, refreshedAmount));
            }
        }

        foreach (var (itemId, refreshedAmount) in refreshedPlan)
        {
            if (refreshedAmount != 0 && !previousPlan.ContainsKey(itemId))
            {
                changes.Add((itemId, 0, refreshedAmount));
            }
        }

        changes.Sort(static (lhs, rhs) => lhs.ItemId.CompareTo(rhs.ItemId));

        if (changes.Count == 0)
        {
            return;
        }

        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Retainer {label} plan refreshed with {changes.Count} change(s)");
        foreach (var change in changes)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor]   {label}: item {change.ItemId} {change.PreviousAmount} -> {change.RefreshedAmount}");
        }
    }

    private void QueueRetainerWithdrawalExecutionTasks()
    {
        if (_retainerExecutor == null)
        {
            GatherBuddy.Log.Warning("[CraftingQueueProcessor] Retainer withdrawal executor unavailable, proceeding to gather stage");
            TransitionFromRetainerWithdrawComplete();
            return;
        }

        _tasks.Add(() =>
        {
            if (_retainerExecutor == null)
            {
                return CraftingTasks.TaskResult.Done;
            }

            var result = _retainerExecutor.Tick();
            if (result == CraftingTasks.TaskResult.Done)
            {
                if (_retainerExecutor.IsAborted)
                {
                    GatherBuddy.Log.Warning("[CraftingQueueProcessor] Retainer withdrawal aborted, rebuilding from current inventory");
                }
                else
                {
                    GatherBuddy.Log.Information("[CraftingQueueProcessor] Retainer withdrawal complete");
                }
            }
            return result;
        });

        _tasks.Add(() =>
        {
            if (_retainerExecutor?.IsAborted == true)
            {
                var bagsFull = _retainerExecutor.FullBags;
                _retainerExecutor = null;
                _currentState     = QueueState.NavigatingToRetainerBell;
                PauseRetainersStoppedShort(bagsFull ? PurchaseRules.BagsFull : "the summoning bell or the retainer window did not respond");
            }
            else
            {
            TransitionFromRetainerWithdrawComplete();
            }
            return CraftingTasks.TaskResult.Done;
        });
    }

    // fork: same pause as a buying or gathering shortfall
    private void PauseRetainersStoppedShort(string why)
    {
        _retainersHeld = true;
        var (items, quality) = RetainerWithdrawalTargets();
        var held = RetainerTaskExecutor.WouldTake(items, quality, RetainerPrecraftTargets.Keys.ToHashSet());
        PauseStoppedShort(TextRules.Retainers, why, held?.Select(kv => $"{ForkTrace.ItemName(kv.Key)} x{kv.Value}").ToList() ?? []);
    }

    private unsafe void TransitionFromRetainerWithdrawComplete()
    {
        RebuildQueueAndMaterialsFromCurrentInventory();
        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Computing remaining materials after retainer withdrawal");

        var stillGatherCount = 0;
        var inventoryMgr = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance();
        foreach (var (itemId, totalNeeded) in MaterialTargets)
        {
            var inBag = 0;
            if (inventoryMgr != null)
            {
                inBag = (int)(inventoryMgr->GetInventoryItemCount(itemId, false, false, false)
                            + inventoryMgr->GetInventoryItemCount(itemId, true, false, false));
            }

            if (inBag < totalNeeded)
            {
                stillGatherCount++;
            }
        }

        GatherBuddy.Log.Information($"[CraftingQueueProcessor] After retainer withdrawal: {stillGatherCount} item(s) still need gathering");

        _currentState = QueueState.WaitingForGather;
        StateChanged?.Invoke(_currentState);
        CraftingGatherBridge.BeginGathering(MaterialTargets);
    }
    private void RebuildQueueAndMaterialsFromCurrentInventory()
    {
        if (_executionPlan == null)
        {
            return;
        }

        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Rebuilding queue and materials from current inventory after retainer stage");
        _executionPlan.RefreshFromCurrentInventory();
        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Rebuilt post-retainer queue with {QueueItems.Count} craft(s) and {MaterialTargets.Count} leaf material(s)");
    }

    private void TransitionFromRepairComplete()
    {
        GatherBuddy.Log.Information("[CraftingQueueProcessor] Repair complete, continuing to craft");
        _currentState = QueueState.WaitingForJobSwitch;
        StateChanged?.Invoke(_currentState);
    }

    private static bool NeedsMateria()
    {
        if (!GatherBuddy.Config.VulcanMateriaConfig.Enabled)
        {
            return false;
        }

        if (!MateriaManager.IsExtractionUnlocked())
        {
            return false;
        }

        if (!MateriaManager.HasFreeInventorySlots())
        {
            return false;
        }

        return MateriaManager.IsSpiritbondReadyAny();
    }

    private void QueueMateriaTasks()
    {
        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Queueing materia extraction tasks");

        if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleBetween)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Queueing TaskExitCraft before materia extraction");
            _tasks.Add(() => CraftingTasks.TaskExitCraft());
        }

        _tasks.Add(() => CraftingTasks.TaskExtractAllMateria());
        _tasks.Add(() => { TransitionFromMateriaComplete(); return CraftingTasks.TaskResult.Done; });
    }

    private void TransitionFromMateriaComplete()
    {
        GatherBuddy.Log.Information("[CraftingQueueProcessor] Materia extraction complete, continuing to craft");
        _currentState = QueueState.WaitingForJobSwitch;
        StateChanged?.Invoke(_currentState);
    }

    private unsafe bool IsQuickSynthesisComplete()
    {
        try
        {
            var quickSynthAddon = Dalamud.GameGui.GetAddonByName("SynthesisSimple");
            if (quickSynthAddon == null || quickSynthAddon.Address == nint.Zero)
            {
                return false;
            }

            var atkUnit = (AtkUnitBase*)quickSynthAddon.Address;
            if (atkUnit == null || !atkUnit->IsVisible || atkUnit->AtkValuesCount < 5)
            {
                return false;
            }

            var current = atkUnit->AtkValues[3].Int;
            var max = atkUnit->AtkValues[4].Int;

            return current >= max && max > 0;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe void CloseQuickSynthWindow()
    {
        try
        {
            var quickSynthAddon = Dalamud.GameGui.GetAddonByName("SynthesisSimple");
            if (quickSynthAddon == null || quickSynthAddon.Address == nint.Zero)
            {
                return;
            }

            var atkUnit = (AtkUnitBase*)quickSynthAddon.Address;
            if (atkUnit == null)
            {
                return;
            }

            Callback.Fire(atkUnit, true, -1);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[CraftingQueueProcessor] Failed to close quick synth window: {ex.Message}");
        }
    }

    private static RepairNPCData? FindNearestRepairNPCInCurrentZone()
    {
        var currentTerritory = Dalamud.ClientState.TerritoryType;
        var playerPos = Dalamud.Objects.LocalPlayer?.Position;

        if (playerPos == null)
        {
            return null;
        }

        var npcsInZone = RepairNPCHelper.RepairNPCs.FindAll(npc => npc.TerritoryType == currentTerritory);

        if (npcsInZone.Count == 0)
        {
            GatherBuddy.Log.Warning($"[CraftingQueueProcessor] No repair NPCs found in current zone ({currentTerritory})");
            return null;
        }

        var nearest = npcsInZone[0];
        var nearestDistance = System.Numerics.Vector3.Distance(playerPos.Value, nearest.Position);
        for (var i = 1; i < npcsInZone.Count; i++)
        {
            var distance = System.Numerics.Vector3.Distance(playerPos.Value, npcsInZone[i].Position);
            if (distance < nearestDistance)
            {
                nearest = npcsInZone[i];
                nearestDistance = distance;
            }
        }

        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Found nearest repair NPC in zone: {nearest.Name}");
        return nearest;
    }

    // fork: a pause that waits for the player marks what the rest of the run needs; the collectables turn-in resumes by itself
    public void Pause(string? reason = null, bool forPlayer = true)
    {
        if (_paused || _currentState == QueueState.Complete || _currentState == QueueState.Idle)
        {
            return;
        }

        GatherBuddy.Log.Information("[CraftingQueueProcessor] Pausing queue");
        _paused = true;
        _pauseReason = reason ?? string.Empty;
        if (_currentState == QueueState.NavigatingToRetainerBell)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Pausing retainer bell navigation");
            _retainerBellNavigator?.Stop();
            _retainerBellNavigator = null;
            _bellTravel?.Stop();
            _bellTravel = null;
            _bellTravelTried = false;
        }
        _tasks.Clear();
        YesAlready.Unlock();

        if (_currentState == QueueState.WaitingForGather)
        {
            CraftingGatherBridge.PauseBuying();
            var gatherList = CraftingGatherBridge.GetTemporaryGatherList();
            if (gatherList != null)
            {
                GatherBuddy.Log.Debug("[CraftingQueueProcessor] Pausing auto-gather but keeping list");
                _pausedDuringGather = true;
                CraftingGatherBridge.PreserveListOnDisable = true;
                GatherBuddy.AutoGather.Enabled = false;
                CraftingGatherBridge.PreserveListOnDisable = false;
            }
        }

        if (forPlayer)
            MarkStillNeeded();
    }

    private enum Skip
    {
        Nothing,
        Buying,
        Retainers,
        Crafts,
    }

    public void Resume()
        => Resume(Skip.Nothing);

    private void Resume(Skip skip)
    {
        if (!_paused)
        {
            return;
        }

        GatherBuddy.Log.Information("[CraftingQueueProcessor] Resuming queue");
        _paused = false;
        _pauseReason = string.Empty;
        YesAlready.Lock();

        if (_retainersHeld)
        {
            _retainersHeld = false;
            if (skip == Skip.Retainers)
            {
                ForkTrace.Info("crafting run: retainers skipped by the player");
                TransitionFromRetainerWithdrawComplete();
                return;
            }
        }

        if (_craftsHeld)
        {
            _craftsHeld = false;
            var (leaveOut, recheck) = (_onLeaveOut, _onRecheck);
            (_onLeaveOut, _onRecheck) = (null, null);
            if (skip == Skip.Crafts)
                leaveOut?.Invoke();
            else
                recheck?.Invoke();
            return;
        }

        if (_currentState == QueueState.NavigatingToRetainerBell)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Resuming retainer bell navigation");
            QueueRetainerBellNavigationTasks();
            return;
        }

        if (_currentState == QueueState.WithdrawingFromRetainer)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Resuming retainer withdrawal");
            if (_retainerExecutor == null)
            {
                QueueRetainerWithdrawalTasks();
            }
            else
            {
                QueueRetainerWithdrawalExecutionTasks();
            }

            return;
        }

        if (_currentState == QueueState.WaitingForGather && (skip == Skip.Buying ? CraftingGatherBridge.SkipBuying() : CraftingGatherBridge.ResumeBuying()))
            return;

        if (_pausedDuringGather && _currentState == QueueState.WaitingForGather)
        {
            var gatherList = CraftingGatherBridge.GetTemporaryGatherList();
            if (gatherList != null && gatherList.Items.Count > 0)
            {
                GatherBuddy.Log.Debug("[CraftingQueueProcessor] Resuming auto-gather with existing list");
                GatherBuddy.AutoGather.Enabled = true;
                _pausedDuringGather = false;
            }
            else
            {
                GatherBuddy.Log.Debug("[CraftingQueueProcessor] No items to gather, moving to job switch");
                _pausedDuringGather = false;
                _currentState = QueueState.WaitingForJobSwitch;
                StateChanged?.Invoke(_currentState);
            }
        }
        else if (_currentState == QueueState.Crafting && CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleNormal)
        {
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
        }
    }

    public void Stop()
    {
        GatherBuddy.Log.Information("[CraftingQueueProcessor] Stopping queue");
        _paused = false;
        _pauseReason = string.Empty;
        _tasks.Clear();
        _retainerBellNavigator?.Stop();
        _retainerBellNavigator = null;
        _bellTravel?.Stop();
        _bellTravel = null;
        _retainersHeld = false;
        YesAlready.Unlock();

        GatherBuddy.AutoGather.Enabled = false;
        CraftingGatherBridge.DeleteTemporaryGatherList();

        CompleteQueue();
    }

    private void UpdateCurrentRecipeTracking(int batchSize = 1)
    {
        if (_currentQueueIndex >= QueueItems.Count)
        {
            return;
        }

        var currentRecipeId = QueueItems[_currentQueueIndex].RecipeId;
        if (_currentProcessedRecipeId != currentRecipeId)
        {
            _currentProcessedRecipeId = currentRecipeId;
            _currentProcessedRecipeCount = 1;
            _currentProcessedRecipeTotal = batchSize;
        }
        else
        {
            _currentProcessedRecipeCount++;
        }
    }

    public void Reset()
    {
        YesAlready.Unlock();
        _executionPlan = null;
        _currentQueueIndex = 0;
        _currentState = QueueState.Idle;
        _pauseReason = string.Empty;
        _tasks.Clear();
        _currentProcessedRecipeId = 0;
        _currentProcessedRecipeCount = 0;
        _currentProcessedRecipeTotal = 0;
        _craftHangSince = DateTime.MinValue;
        _missingIngredientFailures.Clear();
        _deferredForLevel.Clear();
        _deferredBehindLevel.Clear();
        _craftsHeld = false;
        _onLeaveOut = null;
        _onRecheck = null;
        _runReasons.Clear();
        _enqueuedRaphaelRequests.Clear();
        _jobSwitchRequestedFor = 0u;
        _retainerRestock = false;
        _retainerExecutor = null;
        _retainerBellNavigator?.Stop();
        _retainerBellNavigator = null;
        _bellTravel?.Stop();
        _bellTravel = null;
        _retainersHeld = false;
    }

    public void TestRepair()
    {
        GatherBuddy.Log.Information("[CraftingQueueProcessor] Testing repair system...");
        YesAlready.Lock();
        _currentState = QueueState.Repairing;
        StateChanged?.Invoke(_currentState);
        QueueRepairTasks();
    }

    private unsafe bool IsInventoryFull()
    {
        var inventoryManager = InventoryManager.Instance();
        return inventoryManager != null && inventoryManager->GetEmptySlotsInBag() == 0;
    }

    public bool PausedInGathering
        => _paused && _pausedDuringGather && _currentState == QueueState.WaitingForGather;

    public bool PausedInBuying
        => _paused && _currentState == QueueState.WaitingForGather && CraftingGatherBridge.BuyingHeld;

    public void PauseGatheringStoppedShort(string? reason, IReadOnlyList<string> missing)
        => PauseStoppedShort(TextRules.Gathering, reason, missing);

    public void PauseStoppedShort(string part, string? reason, IReadOnlyList<string> missing, string? message = null, string? status = null)
    {
        Communicator.PrintRun(message ?? TextRules.StoppedShort(part, reason));
        var what = part switch { TextRules.BuyList => "buying", TextRules.Retainers => "retainer", _ => "gathering" };
        ForkTrace.Info($"crafting run paused in its {what} part: {reason}; still missing: " + (missing.Count == 0 ? "nothing" : string.Join(", ", missing)));
        if (missing.Count > 0)
            ForkChat.List(part == TextRules.Retainers ? "Your retainers hold for this run:" : "Still missing:", missing, 12);
        Pause(status ?? TextRules.StoppedShortReason(part, reason));
        if (part == TextRules.Gathering)
            return;
        if (_setOut)
            PauseHome.Request(what);
        else
            ForkTrace.Info($"crafting run paused in its {what} part before it went anywhere, so it stays where it was started");
    }

    public void SkipBuying()
    {
        if (PausedInBuying)
            Resume(Skip.Buying);
    }

    public bool PausedInRetainers
        => _paused && _retainersHeld;

    public bool PausedForCrafts
        => _paused && _craftsHeld;

    public void LeaveOut()
    {
        if (PausedForCrafts)
            Resume(Skip.Crafts);
    }

    public void PauseForCrafts(IReadOnlyList<string> crafts, string message, string status, System.Action leaveOut, System.Action recheck)
    {
        _craftsHeld = true;
        _onLeaveOut = leaveOut;
        _onRecheck  = recheck;
        Communicator.PrintRun(message);
        ForkTrace.Info($"crafting run paused over crafts it cannot make: {string.Join("; ", crafts)}");
        ForkChat.List("Cannot make:", crafts, 12);
        Pause(status);
        if (_setOut)
            PauseHome.Request("crafting");
        else
            ForkTrace.Info("crafting run paused before it went anywhere, so it stays where it was started");
    }

    public void SkipRetainers()
    {
        if (PausedInRetainers)
            Resume(Skip.Retainers);
    }

    public void CraftWithWhatIsGathered()
    {
        if (!PausedInGathering)
            return;

        ForkTrace.Info("crafting run: gathering skipped by the player, crafting with what is here");
        _pausedDuringGather = false;
        CraftingGatherBridge.DeleteTemporaryGatherList();
        Resume();
    }

    private void PauseForInventoryFull(string message)
    {
        var pauseReason = $"{message} Clear inventory, then press Resume to continue the current queue.";
        GatherBuddy.Log.Warning($"[CraftingQueueProcessor] {pauseReason}");
        Communicator.PrintRun("[GatherBuddy] Run paused: your bags are full. Make room, then press Resume in the Craft Status window (fork).");
        Pause(pauseReason);
        if (_setOut)
            PauseHome.Request("crafting");
        else
            ForkTrace.Info("crafting run paused before it went anywhere, so it stays where it was started");
    }

    private void MarkStillNeeded()
        => KeepMarks.MarkPause(CraftingGatherBridge.KeepRun, StillNeededFromBags());

    private void MarkNeededFromBags()
    {
        var at = (KeepMarks.BagChanges, _currentQueueIndex);
        if (at == _neededMarkedAt || _currentState is QueueState.Idle or QueueState.Complete)
            return;

        _neededMarkedAt = at;
        KeepMarks.MarkNeeded(CraftingGatherBridge.KeepRun, StillNeededFromBags());
    }

    // What the plan counted as already owned: selling it while paused leaves a later recipe short.
    private unsafe List<(uint ItemId, int Count)> StillNeededFromBags()
    {
        var need    = new Dictionary<uint, int>();
        var produce = new Dictionary<uint, int>();
        for (var i = _currentQueueIndex; i < QueueItems.Count; i++)
        {
            var item = QueueItems[i];
            if (item.Options.Skipping)
                continue;
            var recipe = RecipeManager.GetRecipe(item.RecipeId);
            if (recipe == null)
                continue;
            var made = recipe.Value.ItemResult.RowId;
            produce[made] = produce.GetValueOrDefault(made) + item.Quantity * (int)recipe.Value.AmountResult;
            foreach (var (itemId, amount) in RecipeManager.GetIngredients(recipe.Value))
                need[itemId] = need.GetValueOrDefault(itemId) + amount * item.Quantity;
        }

        var inventory = InventoryManager.Instance();
        var keep      = new List<(uint ItemId, int Count)>();
        foreach (var (itemId, needed) in need)
        {
            var fromBags = needed - produce.GetValueOrDefault(itemId);
            if (fromBags <= 0 || itemId < 20 || inventory == null)
                continue;
            var have = inventory->GetInventoryItemCount(itemId, false, false, false) + inventory->GetInventoryItemCount(itemId, true, false, false);
            if (have > 0)
                keep.Add((itemId, Math.Min(fromBags, have)));
        }
        return keep;
    }
}
