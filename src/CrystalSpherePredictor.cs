using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereItems;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;

namespace PredictEverything;

public class CrystalSpherePredictor
{
    public static CrystalSpherePredictor? Instance { get; private set; }

    // RNG state — a frozen snapshot of the event generator plus the draws it had already consumed.
    private RngCompat.Snapshot _rngBase = null!;
    private int _baseCounter;
    public int BaseCounter => _baseCounter;

    // Player info
    private Player _player = null!;
    private int _actIndex;
    private decimal _upgradeScaling;

    // Egg relics
    private bool _hasEggAttack;
    private bool _hasEggSkill;
    private bool _hasEggPower;

    // Card pools
    private List<CardModel> _rarePool = null!;
    private List<CardModel> _uncommonPool = null!;
    private List<CardModel> _commonPool = null!;

    // Potion predictions — updated dynamically on reveal
    private CrystalSpherePotion[] _potionItems = null!;
    private PotionModel[] _cachedCommonOptions = null!;
    private PotionModel[] _cachedRareOptions = null!;
    /// <summary>Centralized potion tracking (replaces scattered _potionNames, _potionPredictions, PotionRevealed).</summary>
    public PotionColumnData PotionData { get; private set; } = null!;

    // Frozen potion sequences: counter baseCounter+0, +1, +2 for common; +0, +1 for rare
    public PotionPrediction[] CommonPotionSequence { get; private set; } = null!;
    public PotionPrediction[] RarePotionSequence { get; private set; } = null!;

    // Precomputed predictions
    public OffsetPrediction[] Predictions { get; private set; } = null!;
    public const int MaxOffset = 30; // max CardPredictionOffset: 3P+7G+1R+18(3cards)=29, rounded up
    public bool IsActive => Predictions != null;
    public int DivinationCount => _minigame?.DivinationCount ?? -1;

    /// <summary>
    /// Called by patches when CompleteMinigame fires — all divinations exhausted.
    /// Triggers UI refresh to show the "all resolved" message.
    /// </summary>
    public void NotifyComplete()
    {
        StateChanged?.Invoke();
        PlanChanged?.Invoke();
    }

    // State tracking — counts items revealed so far (for Populate RNG tracking)
    private int _goldsRevealed;
    private int _cardColumnsRevealed;
    private int _relicsRevealed;
    public int CurrentOffset { get; private set; } = 0;
    public ColumnState Rare { get; } = new(ColumnType.Rare);
    public ColumnState Uncommon { get; } = new(ColumnType.Uncommon);
    public ColumnState Common { get; } = new(ColumnType.Common);
    public ColumnState Relic { get; } = new(ColumnType.Relic);
    public ColumnState CommonPotionColumn { get; } = new(ColumnType.CommonPotion);
    public ColumnState RarePotionColumn { get; } = new(ColumnType.RarePotion);
    public int TotalPotionCount => PotionData?.TotalCount ?? 0;
    public int RevealedPotionCount => PotionData?.RevealedCount ?? 0;
    public int PlannedPotionCount { get; private set; }
    public int UnrevealedCommonCount => PotionData?.UnrevealedCommonCount ?? 0;
    public int UnrevealedRareCount => PotionData?.UnrevealedRareCount ?? 0;
    public bool[] PotionRevealed => PotionData?.Revealed ?? System.Array.Empty<bool>();
    public Dictionary<(string n, bool u), List<int>> RareCardMap { get; private set; } = null!;
    public Dictionary<(string n, bool u), List<int>> UncommonCardMap { get; private set; } = null!;
    public Dictionary<(string n, bool u), List<int>> CommonCardMap { get; private set; } = null!;
    public Dictionary<string, List<int>> RelicMap { get; private set; } = null!;
    public Dictionary<string, int> CommonPotionMap { get; private set; } = null!;
    public Dictionary<string, int> RarePotionMap { get; private set; } = null!;
    public List<(string n, bool u)> RareCardList { get; private set; } = null!;
    public List<(string n, bool u)> UncommonCardList { get; private set; } = null!;
    public List<(string n, bool u)> CommonCardList { get; private set; } = null!;
    public List<string> RelicList { get; private set; } = null!;

    // Events
    public event Action? StateChanged;
    public event Action? PlanChanged;

    // Reflection cache
    private static readonly FieldInfo? _dequesField = typeof(RelicGrabBag)
        .GetField("_deques", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly PropertyInfo? _upgradeScalingProp = typeof(CardFactory)
        .GetProperty("UpgradedCardOddScaling", BindingFlags.NonPublic | BindingFlags.Static);
    private static readonly FieldInfo? _rarityField = typeof(CrystalSphereCardReward)
        .GetField("_rarity", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo? _potionRarityField = typeof(CrystalSpherePotion)
        .GetField("_rarity", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo? _isBigField = typeof(CrystalSphereGold)
        .GetField("_isBig", BindingFlags.NonPublic | BindingFlags.Instance);

    // Minigame reference for grid-aware pathfinding
    private CrystalSphereMinigame _minigame = null!;

    // =============== Public API ===============

    public void Initialize(Rng rng, Player player, CrystalSphereMinigame minigame)
    {
        Instance = this;
        // Snapshot rather than a seed+counter pair: v0.108 dropped both, and a frozen state is what
        // the offsets are actually expressed in. Read-only: capturing never advances the live stream.
        _rngBase = RngCompat.Capture(rng);
        _baseCounter = _rngBase.Count;
        _player = player;
        _minigame = minigame;
        _actIndex = player.RunState.CurrentActIndex;
        _upgradeScaling = (decimal)(_upgradeScalingProp?.GetValue(null) ?? 0.125m);

        // Check egg relics
        _hasEggAttack = player.Relics.Any(r => r is MoltenEgg);
        _hasEggSkill = player.Relics.Any(r => r is ToxicEgg);
        _hasEggPower = player.Relics.Any(r => r is FrozenEgg);

        // Build card pools
        _rarePool = BuildCardPool(player, CardRarity.Rare);
        _uncommonPool = BuildCardPool(player, CardRarity.Uncommon);
        _commonPool = BuildCardPool(player, CardRarity.Common);

        if (_rarePool == null || _uncommonPool == null || _commonPool == null)
        {
            Predictions = null!;
            ModLogger.Warn("Card pool build failed — predictions disabled");
            return;
        }

        // v0.107.1: Potions selected at reveal time via ToReward → rng.NextItem().
        // Cache rarity-filtered pools at init so predictions are deterministic.
        _potionItems = minigame.Items.OfType<CrystalSpherePotion>().ToArray();
        var totalPotionCount = _potionItems.Length;
        _cachedCommonOptions = PotionOptions(_player)
            .Where(p => p.Rarity == PotionRarity.Common).ToArray();
        _cachedRareOptions = PotionOptions(_player)
            .Where(p => p.Rarity == PotionRarity.Rare).ToArray();
        ModLogger.Info($"Potion options cached: common={_cachedCommonOptions.Length}, rare={_cachedRareOptions.Length}");
        var potionNames = new string[totalPotionCount];
        var potionPredictions = new PotionPrediction?[totalPotionCount];
        var potionRarities = new PotionRarity[totalPotionCount];
        for (int i = 0; i < totalPotionCount; i++)
        {
            var item = _potionItems[i];
            var rarity = (PotionRarity?)_potionRarityField?.GetValue(item) ?? PotionRarity.Common;
            potionRarities[i] = rarity;
            var prng = RngAt(_baseCounter + i);
            var options = rarity == PotionRarity.Rare ? _cachedRareOptions : _cachedCommonOptions;
            var potion = prng.NextItem(options);
            string name = potion?.Title?.GetFormattedText() ?? "?";
            potionNames[i] = name;
            potionPredictions[i] = new PotionPrediction(name, potion);
        }
        PotionData = new PotionColumnData
        {
            TotalCount = totalPotionCount,
            RevealedCount = 0,
            Revealed = new bool[totalPotionCount],
            Names = potionNames,
            Predictions = potionPredictions,
            Rarities = potionRarities,
            LockedAt = Enumerable.Repeat(-1, totalPotionCount).ToArray()
        };
        ModLogger.Info($"Potion init: common=[{string.Join(", ", potionNames.Where((_, i) => potionRarities[i] == PotionRarity.Common))}] rare=[{string.Join(", ", potionNames.Where((_, i) => potionRarities[i] == PotionRarity.Rare))}]");

        // Frozen potion sequences — same in every row, computed once at init.
        // Both cover counters baseCounter+0, +1, +2 because any of the 3 potion reveals
        // could be common or rare depending on which physical item the player clicks.
        CommonPotionSequence = new PotionPrediction[3];
        RarePotionSequence = new PotionPrediction[3];
        for (int i = 0; i < 3; i++)
        {
            CommonPotionSequence[i] = PredictPotionByRarityAndCounter(PotionRarity.Common, _baseCounter + i);
            RarePotionSequence[i] = PredictPotionByRarityAndCounter(PotionRarity.Rare, _baseCounter + i);
        }
        ModLogger.Info($"Potion seq: CP=[{string.Join(", ", CommonPotionSequence.Select(p => p.Name))}] RP=[{string.Join(", ", RarePotionSequence.Select(p => p.Name))}]");

        // Precompute all offset predictions
        Predictions = new OffsetPrediction[MaxOffset + 1];
        for (int i = 0; i <= MaxOffset; i++)
            Predictions[i] = PredictAtOffset(i);

        CurrentOffset = 0;
        _cardColumnsRevealed = 0;
        _goldsRevealed = 0;
        _relicsRevealed = 0;
        PlannedPotionCount = 0;
        _plannedPotionTotal = 0;
        foreach (var col in new[] { Rare, Uncommon, Common, Relic })
        { col.LockedAt = -1; col.PlannedOffsets.Clear(); }
        BuildCardMaps();

        ModLogger.Info($"Predictor initialized — baseCounter={_baseCounter}, " +
            $"rarePool={_rarePool.Count}, uncommonPool={_uncommonPool.Count}, commonPool={_commonPool.Count}, " +
            $"potions={TotalPotionCount}, hasEggs=[A:{_hasEggAttack},S:{_hasEggSkill},P:{_hasEggPower}]");

        // Dump all predictions (verbose only)
        if (PredictEverythingConfig.Instance.VerboseLogging)
        {
            for (int i = 0; i <= MaxOffset; i++)
            {
                var p = Predictions[i];
                ModLogger.Info($"  Offset {i,2}: " +
                    $"R=[{string.Join("|", p.RareCards.Select(c => c.Upgraded ? c.Name + "+" : c.Name))}] " +
                    $"U=[{string.Join("|", p.UncommonCards.Select(c => c.Upgraded ? c.Name + "+" : c.Name))}] " +
                    $"C=[{string.Join("|", p.CommonCards.Select(c => c.Upgraded ? c.Name + "+" : c.Name))}] " +
                    $"Relic=[{p.Relic.Name}] " +
                    $"CP=[{p.CommonPotion?.Name ?? "?"}] RP=[{p.RarePotion?.Name ?? "?"}]");
            }
        }
    }

    public OffsetPrediction GetPrediction(int offset)
    {
        if (offset < 0 || offset > MaxOffset) return null!;
        return Predictions[offset];
    }

    // Phase 1 (ToReward): ALL revealed potions consume 1 RNG each, before ANY Populate.
    // Phase 2 (Populate): Golds(1 RNG, NextInt), Relics(~1 RNG, PullNextRelicFromFront),
    //                      Cards(6 RNG, 3×NextItem+3×NextFloat), all in reveal order.
    // RevealedPotionCount tracks actual potions revealed (NOT TotalPotionCount).
    // Potion ToReward advances shared RNG before Populate, so ALL cards/relics see it.
    public int CardPredictionOffset => RevealedPotionCount + _goldsRevealed + _relicsRevealed + _cardColumnsRevealed * 6;

    /// <summary>
    /// Potions the current plan commits to revealing, counted from the start of the potion
    /// sequence (ComputeOptimalPath sets maxPotionIdx + 1). 0 when no potion is planned.
    /// A total, not a remaining count, so it stays valid as planned potions get revealed.
    /// </summary>
    private int _plannedPotionTotal;

    /// <summary>
    /// How many potions will offset the next reveal. Settlement runs every potion's ToReward
    /// (Phase 1) before any Populate (Phase 2), so a card/relic's counter is
    /// base + (potions revealed by the end) + its own Phase 2 cost, and the end count is
    /// unknowable while playing. Assume the plan is followed — but never assume fewer potions
    /// than were already revealed, since an unplanned reveal still shifts everything.
    /// </summary>
    private int AssumedPotionCount => Math.Max(RevealedPotionCount, _plannedPotionTotal);

    /// <summary>
    /// The Predictions row the next non-potion reveal lands on. extraPotions covers potions one
    /// click would uncover beyond what the plan accounts for (the hover preview with no plan).
    /// </summary>
    public int Phase2OffsetFor(int extraPotions) =>
        Math.Max(AssumedPotionCount, RevealedPotionCount + extraPotions)
        + _goldsRevealed + _relicsRevealed + _cardColumnsRevealed * 6;

    public int EffectiveCardPredictionOffset => Phase2OffsetFor(0);

    public void OnGoldRevealed()
    {
        _goldsRevealed++;
        CurrentOffset++;
        StateChanged?.Invoke();
        PlanChanged?.Invoke();
    }

    public void OnColumnRevealed(ColumnType col, int rngCost)
    {
        // Freeze the row the prediction was shown at, so the end-of-event accuracy report
        // compares that frozen prediction against the settled actuals.
        int offset = EffectiveCardPredictionOffset;
        GetColumnState(col).LockedAt = offset;
        GetColumnState(col).PlannedOffsets.Add(offset);
        if (col == ColumnType.Relic)
            _relicsRevealed++;
        else
            _cardColumnsRevealed++;
        CurrentOffset += rngCost;
        StateChanged?.Invoke();
        PlanChanged?.Invoke();
        if (PredictEverythingConfig.Instance.VerboseLogging)
            ModLogger.Info($"{col} locked at offset {offset} (rngCost={rngCost}) cardPredictionOffset={CardPredictionOffset}");
    }

    public void OnPotionRevealed(CrystalSpherePotion item)
    {
        var rarity = (PotionRarity?)_potionRarityField?.GetValue(item) ?? PotionRarity.Common;
        int counter = _baseCounter + PotionData.RevealedCount;
        for (int i = 0; i < _potionItems.Length; i++)
        {
            if (_potionItems[i] == item)
            {
                PotionData.Revealed[i] = true;
                PotionData.LockedAt[i] = CurrentOffset;
                break;
            }
        }
        PotionData.RevealedCount++;

        // Potion ToReward consumes 1 RNG on the SHARED RNG object before any Populate.
        // Already-locked rows are NOT shifted: EffectiveCardPredictionOffset budgets for every
        // potion the plan will reveal, so those rows were already the final ones. Shifting them
        // here is what made the frozen prediction silently match the actual after the fact.
        CurrentOffset++;
        // Mark the matching potion column as locked so ComputePlan won't retry it.
        // Potion PlannedOffsets are reveal offsets (not shifted to Predictions index).
        // CardPredictionOffset already includes this potion (+1), so reveal = cur - 1.
        int revealOff = CardPredictionOffset - 1;
        var potCol = rarity == PotionRarity.Rare ? RarePotionColumn : CommonPotionColumn;
        if (potCol.HasPlan && potCol.LockedAt < 0 && potCol.PlannedOffsets.Contains(revealOff))
        {
            potCol.LockedAt = revealOff;
            if (PredictEverythingConfig.Instance.VerboseLogging)
                ModLogger.Info($"  {potCol.Type} locked at offset {revealOff}");
        }
        StateChanged?.Invoke();
        PlanChanged?.Invoke();
        if (PredictEverythingConfig.Instance.VerboseLogging)
            ModLogger.Info($"Potion revealed (#{PotionData.RevealedCount}/{PotionData.TotalCount} rarity={rarity} counter={counter}) at CurrentOffset={CurrentOffset}");
    }

    /// <summary>Notify that the RevealedPotionCount has changed (for external consumers tracking the property).</summary>
    private void RevealedPotionCountPropertyUpdated() { }

    public bool IsPotionRevealed(int index)
    {
        return PotionData?.IsRevealed(index) ?? false;
    }

    public void TogglePlan(ColumnType col, int row)
    {
        var state = GetColumnState(col);
        if (state.PlannedOffsets.Contains(row))
        {
            state.PlannedOffsets.Remove(row);
            if (PredictEverythingConfig.Instance.VerboseLogging)
                ModLogger.Info($"  Plan: UNPLAN {col}[{row}] → planned=[{string.Join(",", state.PlannedOffsets)}]");
        }
        else if (state.PlannedOffsets.Count < state.MaxPlans)
        {
            state.PlannedOffsets.Add(row);
            if (PredictEverythingConfig.Instance.VerboseLogging)
            {
                string extra = col == ColumnType.CommonPotion || col == ColumnType.RarePotion
                    ? $" potIdx={GetPotionPlanIndex(row)}" : "";
                ModLogger.Info($"  Plan: ADD {col}[{row}]{extra} → planned=[{string.Join(",", state.PlannedOffsets)}]");
            }
        }
        else if (state.MaxPlans == 1)
        {
            // Single-plan columns: replace existing
            state.PlannedOffsets.Clear();
            state.PlannedOffsets.Add(row);
            if (PredictEverythingConfig.Instance.VerboseLogging)
                ModLogger.Info($"  Plan: REPLACE {col}[{row}] (max={state.MaxPlans}) → planned=[{string.Join(",", state.PlannedOffsets)}]");
        }
        PlanChanged?.Invoke();
    }

    private enum PlanState { NoPlan, AllResolved, HasPath, Infeasible }

    public (bool feasible, string sequence, string? error, int stepCount) ComputePlan()
    {
        var swPlan = Stopwatch.StartNew();
        var (state, rawPath, goldCells, error) = ComputeRawPath();

        if (state == PlanState.Infeasible) return (false, "", error, 0);
        if (state == PlanState.AllResolved) return (true, I18n.Tr("plan_all_resolved"), null, 0);
        if (state == PlanState.NoPlan || rawPath == null) return (true, "", null, 0);

        int cur = CardPredictionOffset;
        int potIdx = RevealedPotionCount; // global potion counter shared by CP and RP
        var steps = new List<string>();
        foreach (var (type, offset, itemLabel, benefit) in rawPath)
        {
            string label;
            if (itemLabel != null)
            {
                // Filler stone — append prediction name for potions
                string? extra = itemLabel switch
                {
                    "白药水" => (potIdx < CommonPotionSequence?.Length ? CommonPotionSequence[potIdx]?.Name : null),
                    "金药水" => (potIdx < RarePotionSequence?.Length ? RarePotionSequence[potIdx]?.Name : null),
                    _ => null
                };
                if (extra != null) potIdx++;
                label = extra != null ? $"{itemLabel}@{offset}({extra})" : $"{itemLabel}@{offset}";
                steps.Add(label);
                cur = offset + benefit;
            }
            else
            {
                var col = type!.Value;
                bool isPot = col == ColumnType.CommonPotion || col == ColumnType.RarePotion;
                string? potName = null;
                if (isPot)
                {
                    potName = col == ColumnType.CommonPotion
                        ? (potIdx < CommonPotionSequence?.Length ? CommonPotionSequence[potIdx]?.Name : null)
                        : (potIdx < RarePotionSequence?.Length ? RarePotionSequence[potIdx]?.Name : null);
                    potIdx++;
                }
                label = col switch
                {
                    ColumnType.CommonPotion => $"白药水@{offset}({potName ?? "?"})",
                    ColumnType.RarePotion => $"金药水@{offset}({potName ?? "?"})",
                    _ => GetColumnState(col).Label + $"@{offset}"
                };
                steps.Add(label);
                cur = offset + GetColumnState(col).RngCost;
            }
        }
        var sequence = string.Join(" → ", steps);
        if (PredictEverythingConfig.Instance.VerboseLogging)
            ModLogger.Info($"  Plan ({swPlan.Elapsed.TotalMilliseconds:F1}ms): {sequence} (goldCells={goldCells} offset: {CardPredictionOffset}→{cur})");
        return (true, sequence, null, steps.Count);
    }

    /// <summary>
    /// The raw click sequence for the current manual plan — the single source of truth shared by
    /// ComputePlan (which formats it as text) and GetPlanSteps (which the board overlay resolves
    /// onto grid cells). Read-only: never mutates PlannedOffsets.
    /// </summary>
    private (PlanState state,
        List<(ColumnType? type, int offset, string? label, int benefit)>? raw,
        int goldCells, string? error) ComputeRawPath(bool log = true)
    {
        // Minigame over — all divination clicks exhausted
        if (_minigame != null && _minigame.DivinationCount == 0)
            return (PlanState.AllResolved, null, 0, null);

        var allColumns = new (ColumnType type, ColumnState state)[] {
            (ColumnType.Rare, Rare), (ColumnType.Uncommon, Uncommon),
            (ColumnType.Common, Common), (ColumnType.Relic, Relic),
            (ColumnType.CommonPotion, CommonPotionColumn),
            (ColumnType.RarePotion, RarePotionColumn)
        };
        var pending = allColumns
            .Where(x => x.state.HasPlan)
            .SelectMany(x => x.state.PlannedOffsets.Select(o => (col: x.type, offset: o,
                           cost: x.state.RngCost, resolved: x.state.IsLocked)))
            .ToList();

        if (pending.Count == 0)
        {
            if (log && PredictEverythingConfig.Instance.VerboseLogging)
                ModLogger.Info($"╔══ MANUAL PLAN ────────────────────────────────────────────");
            return (PlanState.NoPlan, null, 0, null);
        }

        var unresolved = pending.Where(x => !x.resolved)
            .OrderBy(x => x.offset).ToList();

        if (unresolved.Count == 0)
            return (PlanState.AllResolved, null, 0, null);

        if (log && PredictEverythingConfig.Instance.VerboseLogging)
        {
            var planDesc = string.Join(", ", pending.Select(x =>
                $"{(x.resolved ? "✓" : "?")}{x.col}@{x.offset}(cost={x.cost})"));
            ModLogger.Info($"╔══ MANUAL PLAN ────────────────────────────────────────────");
            ModLogger.Info($"║ Mode: Manual Row Select");
            ModLogger.Info($"║ Planned: {planDesc}");
            ModLogger.Info($"║ Current CardPredictionOffset: {CardPredictionOffset}");
            ModLogger.Info($"║ RevealedPotionCount: {RevealedPotionCount}  Golds: {_goldsRevealed}  Cards: {_cardColumnsRevealed}  Relics: {_relicsRevealed}");
            ModLogger.Info($"╚════════════════════════════════════════════════════════════");
        }

        // Build grid targets from manually planned offsets
        var gridTargets = new List<GridTarget>();
        int shift = PlannedPotionCount;
        foreach (var item in unresolved)
        {
            var state = GetColumnState(item.col);
            TargetKind kind = item.col switch
            {
                ColumnType.Relic => TargetKind.ExactRelic,
                ColumnType.CommonPotion => TargetKind.FlexiblePotion,
                ColumnType.RarePotion => TargetKind.FlexiblePotion,
                _ => TargetKind.ExactCard
            };
            int cellCost = item.col switch
            {
                ColumnType.Relic => 16,                  // 4×4 relic
                ColumnType.CommonPotion => 3,            // 1×3 potion
                ColumnType.RarePotion => 4,              // 2×2 potion
                _ => 4                                   // 2×2 card
            };
            // Cards/relics: PlannedOffsets stores Predictions indices (shifted for display).
            // Convert back to reveal offset for pathfinder. Potions: not shifted.
            int revealOff = item.offset;
            bool isPot = item.col == ColumnType.CommonPotion || item.col == ColumnType.RarePotion;
            if (shift > 0 && !isPot)
                revealOff -= shift;
            gridTargets.Add(new GridTarget
            {
                Kind = kind,
                ColumnType = item.col,
                TargetOffset = revealOff,
                Cost = cellCost,
                Benefit = item.cost,
                Label = state.Label,
            });
        }

        // Exclude all planned column types from the filler stone pool —
        // those items must be revealed at their planned offsets, not used as fillers.
        var plannedTypes = new HashSet<ColumnType>(pending.Select(x => x.col));
        var stones = BuildGridStonePool(plannedTypes);

        // Quick pre-filter: total gap must not exceed available stone benefit
        var fixedTargets = gridTargets.Where(t => t.TargetOffset.HasValue)
            .OrderBy(t => t.TargetOffset!.Value).ToList();
        if (fixedTargets.Count > 0)
        {
            int maxFill = stones.Sum(s => s.RngBenefit);
            int totalGap = fixedTargets[0].TargetOffset!.Value - CardPredictionOffset;
            for (int i = 1; i < fixedTargets.Count; i++)
                totalGap += fixedTargets[i].TargetOffset!.Value
                    - (fixedTargets[i - 1].TargetOffset!.Value + fixedTargets[i - 1].Benefit);
            if (totalGap > maxFill)
            {
                if (log && PredictEverythingConfig.Instance.VerboseLogging)
                    ModLogger.Info($"  Plan: INFEASIBLE — total gap {totalGap} > available benefit {maxFill}");
                return (PlanState.Infeasible, null, 0, string.Format(I18n.Tr("error_no_path"), CardPredictionOffset));
            }
        }

        var (rawPath, goldCells) = UnifiedPathFinder.FindPath(gridTargets, stones, CardPredictionOffset,
            maxGoldCells: stones.Sum(s => s.GridCost)); // all remaining items are available
        if (rawPath == null)
        {
            if (log && PredictEverythingConfig.Instance.VerboseLogging)
                ModLogger.Info($"  Plan: INFEASIBLE — grid DP found no path from offset {CardPredictionOffset}");
            return (PlanState.Infeasible, null, 0, string.Format(I18n.Tr("error_no_path"), CardPredictionOffset));
        }

        return (PlanState.HasPath, rawPath, goldCells, null);
    }

    /// <summary>
    /// Raw plan path for the board overlay: (target type or filler label, RNG offset, label, benefit).
    /// Null when there is no plan, everything is already revealed, or the path is infeasible.
    /// </summary>
    public List<(ColumnType? type, int offset, string? label, int benefit)>? GetPlanSteps()
        => ComputeRawPath(log: false).raw;

    /// <summary>The minigame this predictor was initialized for (null before Initialize).</summary>
    public CrystalSphereMinigame? Minigame => _minigame;

    public void Reset()
    {
        Instance = null;
        StateChanged = null;
        PlanChanged = null;
    }

    public bool IsColumnLocked(ColumnType col)
    {
        return col switch
        {
            ColumnType.Rare => Rare.IsLocked,
            ColumnType.Uncommon => Uncommon.IsLocked,
            ColumnType.Common => Common.IsLocked,
            ColumnType.Relic => Relic.IsLocked,
            ColumnType.CommonPotion => PotionData.UnrevealedCommonCount == 0,
            ColumnType.RarePotion => PotionData.UnrevealedRareCount == 0,
            _ => false
        };
    }

    public bool IsColumnPlannedAt(ColumnType col, int row)
    {
        var state = GetColumnState(col);
        return state.PlannedOffsets.Contains(row);
    }

    private ColumnState GetColumnState(ColumnType col) => col switch
    {
        ColumnType.Rare => Rare,
        ColumnType.Uncommon => Uncommon,
        ColumnType.Common => Common,
        ColumnType.Relic => Relic,
        ColumnType.CommonPotion => CommonPotionColumn,
        ColumnType.RarePotion => RarePotionColumn,
        _ => throw new ArgumentOutOfRangeException(nameof(col))
    };

    public bool IsPotionLockedAt(int row) => PotionData?.IsLockedAt(row) ?? false;

    public bool IsCommonPotionLockedAt(int row)
    {
        if (PotionData == null) return false;
        for (int i = 0; i < PotionData.TotalCount; i++)
            if (PotionData.LockedAt[i] == row && PotionData.Rarities[i] == PotionRarity.Common)
                return true;
        return false;
    }

    public bool IsRarePotionLockedAt(int row)
    {
        if (PotionData == null) return false;
        for (int i = 0; i < PotionData.TotalCount; i++)
            if (PotionData.LockedAt[i] == row && PotionData.Rarities[i] == PotionRarity.Rare)
                return true;
        return false;
    }

    public bool IsCommonPotionPlannedAt(int row) => CommonPotionColumn.PlannedOffsets.Contains(row);
    public bool IsRarePotionPlannedAt(int row) => RarePotionColumn.PlannedOffsets.Contains(row);

    /// <summary>
    /// Get the frozen-sequence index for a planned potion at a given row.
    /// Global index = RevealedPotionCount + position among all potion plans (sorted by offset).
    /// Already-revealed potions consumed counters 0..N-1; future plans start from counter N.
    /// </summary>
    public int GetPotionPlanIndex(int row)
    {
        var offsets = new List<int>();
        offsets.AddRange(CommonPotionColumn.PlannedOffsets);
        offsets.AddRange(RarePotionColumn.PlannedOffsets);
        offsets.Sort();
        int pos = offsets.IndexOf(row);
        return pos >= 0 ? PotionData.RevealedCount + pos : -1;
    }

    // =============== Initialization helpers ===============

    private List<CardModel> BuildCardPool(Player player, CardRarity rarity)
    {
        try
        {
            var options = new CardCreationOptions(
                new[] { player.Character.CardPool },
                CardCreationSource.Other,
                CardRarityOddsType.Uniform,
                c => c.Rarity == rarity);
            options = Hook.ModifyCardRewardCreationOptions(player.RunState, player, options);
            var cards = options.GetPossibleCards(player);
            // Filter out Basic and Curse
            cards = cards.Where(c => c.Rarity != CardRarity.Basic && c.Rarity != CardRarity.Curse);
            // Replicate CardFactory.FilterForPlayerCount (private method)
            if (player.RunState.Players.Count > 1)
                cards = cards.Where(c => c.MultiplayerConstraint != CardMultiplayerConstraint.SingleplayerOnly);
            else
                cards = cards.Where(c => c.MultiplayerConstraint != CardMultiplayerConstraint.MultiplayerOnly);
            return cards.ToList();
        }
        catch (Exception ex) { ModLogger.Error($"BuildCardPool({rarity}) failed: {ex.Message}"); return null!; }
    }

    // =============== Prediction methods ===============

    private OffsetPrediction PredictAtOffset(int offset)
    {
        // Potion predictions frozen at init: counter = baseCounter + offset.
        // Each row shows "if next reveal is a potion of this rarity, what would you get."
        // Treated as infinite supply — predictions never change after init.
        PotionPrediction? commonP = null;
        if (_cachedCommonOptions.Length > 0)
            commonP = PredictPotionByRarityAndCounter(PotionRarity.Common, _baseCounter + offset);
        PotionPrediction? rareP = null;
        if (_cachedRareOptions.Length > 0)
            rareP = PredictPotionByRarityAndCounter(PotionRarity.Rare, _baseCounter + offset);
        return new OffsetPrediction
        {
            RareCards = PredictCards(_rarePool, offset, CardRarity.Rare),
            UncommonCards = PredictCards(_uncommonPool, offset, CardRarity.Uncommon),
            CommonCards = PredictCards(_commonPool, offset, CardRarity.Common),
            Relic = PredictRelic(offset),
            CommonPotion = commonP,
            RarePotion = rareP
        };
    }

    /// <summary>
    /// A fresh generator replaying the event's own stream from <paramref name="counter"/> draws in.
    /// Always a private copy — the live generator is never handed out or advanced.
    /// </summary>
    private Rng RngAt(int counter) => RngCompat.At(_rngBase, counter);

    /// <summary>
    /// PotionFactory.GetPotionOptions lost its blacklist parameter in v0.108. The newer one-argument
    /// body is the older one minus that filter, so dropping an empty blacklist yields exactly the same
    /// options; resolved by reflection so one build serves both game generations.
    /// </summary>
    private static IEnumerable<PotionModel> PotionOptions(Player player)
    {
        try
        {
            if (_potionOptionsOne != null)
                return (IEnumerable<PotionModel>)_potionOptionsOne.Invoke(null, new object[] { player })!;
            if (_potionOptionsTwo != null)
                return (IEnumerable<PotionModel>)_potionOptionsTwo.Invoke(null,
                    new object[] { player, System.Array.Empty<PotionModel>() })!;
        }
        catch (Exception e)
        {
            ModLogger.Error("PotionOptions lookup failed", e);
        }
        return System.Array.Empty<PotionModel>();
    }

    private static readonly MethodInfo? _potionOptionsOne = typeof(PotionFactory)
        .GetMethod("GetPotionOptions", new[] { typeof(Player) });
    private static readonly MethodInfo? _potionOptionsTwo = typeof(PotionFactory)
        .GetMethod("GetPotionOptions", new[] { typeof(Player), typeof(IEnumerable<PotionModel>) });

    private CardPrediction[] PredictCards(List<CardModel> pool, int offset, CardRarity rarity)
    {
        var rng = RngAt(_baseCounter + offset);
        var result = new CardPrediction[3];
        var chosen = new HashSet<CardModel>();

        for (int i = 0; i < 3; i++)
        {
            var available = pool.Where(c => !chosen.Contains(c)).ToArray();
            if (available.Length == 0)
            {
                result[i] = new CardPrediction("?", false, null);
                continue;
            }
            var card = rng.NextItem(available)!;
            chosen.Add(card);

            // The game rolls for the upgrade *before* asking whether the card can be upgraded
            // (CardFactory.RollForUpgrade), so this draw happens for every card in the column —
            // skipping it for a non-upgradable card would desync the rest of the column.
            float roll = rng.NextFloat();
            bool upgraded = false;
            if (card.IsUpgradable)
            {
                decimal num = (decimal)roll;
                decimal baseChance = 0m;
                if (rarity != CardRarity.Rare)
                    baseChance += _actIndex * _upgradeScaling;
                baseChance = Hook.ModifyCardRewardUpgradeOdds(_player.RunState, _player, card, baseChance);
                upgraded = num <= baseChance;
            }
            result[i] = new CardPrediction(card.Title, upgraded, card);
        }

        // Egg post-processing — STS2 upgrades ALL matching-type cards unconditionally
        // via TryModifyCardRewardOptionsLate → EggRelicHelper.UpgradeValidCards()
        if (_hasEggAttack || _hasEggSkill || _hasEggPower)
        {
            for (int i = 0; i < 3; i++)
            {
                var cp = result[i];
                if (cp.Card != null && cp.Card.IsUpgradable && !cp.Upgraded)
                {
                    if ((_hasEggAttack && cp.Card.Type == CardType.Attack)
                     || (_hasEggSkill && cp.Card.Type == CardType.Skill)
                     || (_hasEggPower && cp.Card.Type == CardType.Power))
                    {
                        result[i] = cp with { Upgraded = true };
                    }
                }
            }
        }
        return result;
    }

    private RelicPrediction PredictRelic(int offset)
    {
        try
        {
            var rng = RngAt(_baseCounter + offset);
            float roll = rng.NextFloat();
            RelicRarity rarity = roll < 0.50f ? RelicRarity.Common
                               : roll < 0.83f ? RelicRarity.Uncommon
                               : RelicRarity.Rare;

            // Read _deques from RelicGrabBag via reflection (NEVER call PullFromFront — it removes items)
            var deques = (Dictionary<RelicRarity, List<RelicModel>>?) _dequesField?.GetValue(_player.RelicGrabBag);
            if (deques == null) return new RelicPrediction("?", "?", null, null);

            // Fallback rarity chain: Shop→Common, Common→Uncommon, Uncommon→Rare, else→None
            while ((int)rarity > 0)
            {
                if (deques.TryGetValue(rarity, out var queue))
                {
                    var relic = queue.FirstOrDefault(r => r.IsAllowed(_player.RunState));
                    if (relic != null)
                        return new RelicPrediction(relic.Title.GetFormattedText(), rarity.ToString(), relic.BigIcon, relic);
                }
                rarity = rarity switch
                {
                    RelicRarity.Shop => RelicRarity.Common,
                    RelicRarity.Common => RelicRarity.Uncommon,
                    RelicRarity.Uncommon => RelicRarity.Rare,
                    _ => RelicRarity.None
                };
            }
            return new RelicPrediction("?", "?", null, null);
        }
        catch (Exception ex)
        {
            if (PredictEverythingConfig.Instance.VerboseLogging)
                ModLogger.Warn($"PredictRelic({offset}) failed: {ex.Message}");
            return new RelicPrediction("?", "?", null, null);
        }
    }

    // =============== Potion prediction helpers (v0.107.1) ===============

    /// <summary>
    /// Predict which potion ToReward will select at a specific RNG counter for a given rarity.
    /// Counter should be baseCounter + RevealedPotionCount (before increment).
    /// </summary>
    private PotionPrediction PredictPotionByRarityAndCounter(PotionRarity rarity, int counter)
    {
        try
        {
            var options = rarity == PotionRarity.Rare ? _cachedRareOptions : _cachedCommonOptions;
            if (options == null || options.Length == 0) return new PotionPrediction("?", null);
            var rng = RngAt(counter);
            var potion = rng.NextItem(options);
            return new PotionPrediction(potion?.Title?.GetFormattedText() ?? "?", potion);
        }
        catch { return new PotionPrediction("?", null); }
    }

    /// <summary>Get the Nth potion's display name (updated on reveal).</summary>
    public string? GetPotionName(int index)
    {
        return PotionData != null && index >= 0 && index < PotionData.TotalCount
            ? PotionData.Names[index] : null;
    }

    /// <summary>Get the Nth potion model for hover tooltip.</summary>
    public PotionModel? GetPotionModel(int index)
    {
        return PotionData != null && index >= 0 && index < PotionData.TotalCount
            ? PotionData.Predictions[index]?.Potion : null;
    }

    /// <summary>
    /// Count how many potion items of a given rarity exist.
    /// </summary>
    public int GetPotionCount(bool isRare)
    {
        if (_potionItems == null) return 0;
        return _potionItems.Count(p => (PotionRarity?)_potionRarityField?.GetValue(p)
            == (isRare ? PotionRarity.Rare : PotionRarity.Common));
    }

    /// <summary>Called from Potion_ToReward_Postfix to record the actual revealed name.</summary>
    public void UpdateActualPotionName(CrystalSpherePotion item, string actualName)
    {
        for (int i = 0; i < _potionItems.Length; i++)
        {
            if (_potionItems[i] == item)
            {
                ModLogger.Info($"UpdateActualPotionName: matched i={i} old=[{PotionData.Names[i]}] new=[{actualName}]");
                PotionData.Names[i] = actualName;
                return;
            }
        }
        ModLogger.Warn($"UpdateActualPotionName: NO MATCH for item, _potionItems.Length={_potionItems.Length} actual=[{actualName}]");
    }

    /// <summary>Get the frozen-sequence name for a potion locked at a given row.</summary>
    public string? GetPotionLockedNameAt(int row, PotionRarity rarity)
    {
        if (PotionData == null) return null;
        var allLocked = new List<int>();
        for (int i = 0; i < PotionData.TotalCount; i++)
            if (PotionData.LockedAt[i] >= 0)
                allLocked.Add(PotionData.LockedAt[i]);
        allLocked.Sort();
        int globalIdx = allLocked.IndexOf(row);
        if (globalIdx < 0) return null;
        var seq = rarity == PotionRarity.Rare ? RarePotionSequence : CommonPotionSequence;
        return seq != null && globalIdx < seq.Length ? seq[globalIdx].Name : null;
    }

    /// <summary>Get revealed potion names for a rarity, computed from frozen sequences.</summary>
    public List<string> GetPotionRevealedNames(PotionRarity rarity)
    {
        var result = new List<string>();
        if (PotionData == null) return result;
        var allLocked = new List<int>();
        for (int i = 0; i < PotionData.TotalCount; i++)
            if (PotionData.Revealed[i])
                allLocked.Add(PotionData.LockedAt[i]);
        allLocked.Sort();
        var seq = rarity == PotionRarity.Rare ? RarePotionSequence : CommonPotionSequence;
        for (int gi = 0; gi < allLocked.Count; gi++)
        {
            int row = allLocked[gi];
            bool matchesRarity = false;
            for (int i = 0; i < PotionData.TotalCount; i++)
                if (PotionData.LockedAt[i] == row && PotionData.Rarities[i] == rarity)
                    { matchesRarity = true; break; }
            if (matchesRarity && seq != null && gi < seq.Length)
                result.Add(seq[gi].Name ?? "?");
        }
        return result;
    }

    private void BuildCardMaps()
    {
        RareCardMap = new(); UncommonCardMap = new(); CommonCardMap = new(); RelicMap = new();
        CommonPotionMap = new(); RarePotionMap = new();
        for (int off = 0; off <= MaxOffset; off++)
        {
            var p = Predictions[off];
            foreach (var c in p.RareCards.Where(c => c.Card != null))
            { var k = (c.Name, c.Upgraded); if (!RareCardMap.ContainsKey(k)) RareCardMap[k] = new List<int>(); RareCardMap[k].Add(off); }
            foreach (var c in p.UncommonCards.Where(c => c.Card != null))
            { var k = (c.Name, c.Upgraded); if (!UncommonCardMap.ContainsKey(k)) UncommonCardMap[k] = new List<int>(); UncommonCardMap[k].Add(off); }
            foreach (var c in p.CommonCards.Where(c => c.Card != null))
            { var k = (c.Name, c.Upgraded); if (!CommonCardMap.ContainsKey(k)) CommonCardMap[k] = new List<int>(); CommonCardMap[k].Add(off); }
            if (p.Relic.Name != "?" && !RelicMap.ContainsKey(p.Relic.Name)) RelicMap[p.Relic.Name] = new List<int>();
            if (p.Relic.Name != "?" && !RelicMap[p.Relic.Name].Contains(off)) RelicMap[p.Relic.Name].Add(off);
            if (p.CommonPotion?.Name is string cn && cn != "?" && !CommonPotionMap.ContainsKey(cn)) CommonPotionMap[cn] = off;
            if (p.RarePotion?.Name is string rn && rn != "?" && !RarePotionMap.ContainsKey(rn)) RarePotionMap[rn] = off;
        }
        RareCardList = RareCardMap.Keys.OrderBy(k => k.u).ThenBy(k => k.n).ToList();
        UncommonCardList = UncommonCardMap.Keys.OrderBy(k => k.u).ThenBy(k => k.n).ToList();
        CommonCardList = CommonCardMap.Keys.OrderBy(k => k.u).ThenBy(k => k.n).ToList();
        RelicList = RelicMap.Keys.OrderBy(n => n).ToList();
    }

    public (bool f, string s, string? e) ComputeOptimalPath(
        (string n, bool u)? rt, (string n, bool u)? ut, (string n, bool u)? ct, string? relT, int? commonPotT, int? rarePotT,
        int? commonPotIdx = null, int? rarePotIdx = null)
    {
        Rare.PlannedOffsets.Clear(); Uncommon.PlannedOffsets.Clear(); Common.PlannedOffsets.Clear();
        Relic.PlannedOffsets.Clear(); CommonPotionColumn.PlannedOffsets.Clear(); RarePotionColumn.PlannedOffsets.Clear();
        _plannedPotionTotal = 0; // re-set below only if this search yields a usable plan
        var sw = Stopwatch.StartNew();

        // === Potion prerequisite expansion (global-counter-aware) ===
        // CP and RP share a single global potion counter. Each flex slot greedily
        // prefers CP (3 grid cells) over RP (4 cells), respecting board item limits.
        var potionExact = new Dictionary<int, ColumnType>(); // globalIdx -> column type
        if (commonPotIdx.HasValue) potionExact[commonPotIdx.Value] = ColumnType.CommonPotion;
        if (rarePotIdx.HasValue) potionExact[rarePotIdx.Value] = ColumnType.RarePotion;

        int maxPotionIdx = potionExact.Count > 0 ? potionExact.Keys.Max() : -1;
        int availCommon = UnrevealedCommonCount;
        int availRare = UnrevealedRareCount;

        // Reserve items for user-specified exact slots first, then assign flex slots
        int cpExact = potionExact.Values.Count(t => t == ColumnType.CommonPotion);
        int rpExact = potionExact.Values.Count(t => t == ColumnType.RarePotion);
        bool overflow = cpExact > availCommon || rpExact > availRare;
        int cpFlex = overflow ? 0 : availCommon - cpExact;
        int rpFlex = overflow ? 0 : availRare - rpExact;
        int cpUsed = 0, rpUsed = 0;

        var potionTargets = new List<(ColumnType type, int globalIdx, bool isExact, PotionRarity? rarity)>();
        if (!overflow)
            for (int idx = RevealedPotionCount; idx <= maxPotionIdx; idx++)
        {
            PotionRarity? rarity = null;
            bool isExact;
            ColumnType type;
            if (potionExact.TryGetValue(idx, out var exactType))
            {
                isExact = true;
                if (exactType == ColumnType.CommonPotion)
                    { type = ColumnType.CommonPotion; rarity = PotionRarity.Common; cpUsed++; }
                else
                    { type = ColumnType.RarePotion; rarity = PotionRarity.Rare; rpUsed++; }
            }
            else
            {
                isExact = false;
                if (cpFlex > 0)
                    { type = ColumnType.CommonPotion; cpFlex--; cpUsed++; }
                else if (rpFlex > 0)
                    { type = ColumnType.RarePotion; rpFlex--; rpUsed++; }
                else
                    { overflow = true; break; }
            }
            potionTargets.Add((type, idx, isExact, rarity));
        }
        if (overflow)
        {
            int totalNeeded = maxPotionIdx - RevealedPotionCount + 1;
            ModLogger.Info($"  Potion overflow: need {totalNeeded} reveals (avail CP×{availCommon} RP×{availRare}) — insufficient ({sw.Elapsed.TotalMilliseconds:F1}ms)");
            return (false, "", string.Format(I18n.Tr("error_potion_overflow"), totalNeeded, availCommon + availRare));
        }

        // Card/relic: Predictions index = Phase 2 Populate offset.
        // Reveal offset = Predictions index - potionShift (Phase 1 RNG shifts everything).
        // Filter: only offsets reachable from current position.
        // Store raw Predictions indices for display; convert to reveal offsets for pathfinder.
        int potionShift = maxPotionIdx >= 0
            ? maxPotionIdx - RevealedPotionCount + 1 : 0;
        int[]? rarePred = rt.HasValue ? FindCardOffsets(RareCardMap, rt.Value)
            .Where(o => o - potionShift >= CardPredictionOffset).ToArray() : null;
        int[]? uncPred = ut.HasValue ? FindCardOffsets(UncommonCardMap, ut.Value)
            .Where(o => o - potionShift >= CardPredictionOffset).ToArray() : null;
        int[]? comPred = ct.HasValue ? FindCardOffsets(CommonCardMap, ct.Value)
            .Where(o => o - potionShift >= CardPredictionOffset).ToArray() : null;
        int[]? relPred = relT != null && RelicMap.TryGetValue(relT, out var ro)
            ? ro.Where(o => o - potionShift >= CardPredictionOffset).ToArray() : null;
        // Reveal offsets for pathfinder
        int[]? rareOff = rarePred?.Select(o => o - potionShift).ToArray();
        int[]? uncOff = uncPred?.Select(o => o - potionShift).ToArray();
        int[]? comOff = comPred?.Select(o => o - potionShift).ToArray();
        int[]? relOff = relPred?.Select(o => o - potionShift).ToArray();

        if (PredictEverythingConfig.Instance.VerboseLogging && potionTargets.Count > 0)
        {
            var ptDesc = string.Join(", ", potionTargets.Select(p =>
                $"{(p.isExact ? "EXACT" : "flex")} {p.type}@{p.globalIdx}{(p.rarity.HasValue ? $"({p.rarity})" : "")}"));
            ModLogger.Info($"  Potion allocation: [{ptDesc}] (avail CP×{availCommon} RP×{availRare}, used CP×{cpUsed} RP×{rpUsed})");
        }

        // Build potion GridTargets (no fixed offset — auto-place at cur)
        var potionGridTargets = potionTargets.Select(p => new GridTarget
        {
            Kind = p.isExact ? TargetKind.ExactPotion : TargetKind.FlexiblePotion,
            ColumnType = p.type,
            TargetOffset = null,
            RevealIndex = p.globalIdx,
            Benefit = 1,
            Cost = p.type == ColumnType.CommonPotion ? 3 : 4,
            PotionRarity = p.rarity,
            Label = GetColumnState(p.type).Label,
        }).ToList();

        PlannedPotionCount = potionTargets.Count;
        // The plan reveals potion sequence entries 0..maxPotionIdx, so that is the end count the
        // next reveal's counter will be offset by. Stays put as those potions get revealed.
        _plannedPotionTotal = maxPotionIdx + 1;

        bool hasTarget = rareOff != null || uncOff != null || comOff != null || relOff != null || potionTargets.Count > 0;
        if (!hasTarget) { ModLogger.Info($"  OptPath ({sw.Elapsed.TotalMilliseconds:F1}ms): no targets"); return (true, "", null); }

        // Card/relic target groups (potion is handled separately)
        var targetGroups = new List<(ColumnType t, int[] offs, int benefit)>();
        if (rareOff != null) targetGroups.Add((ColumnType.Rare, rareOff, 6));
        if (uncOff != null) targetGroups.Add((ColumnType.Uncommon, uncOff, 6));
        if (comOff != null) targetGroups.Add((ColumnType.Common, comOff, 6));
        if (relOff != null) targetGroups.Add((ColumnType.Relic, relOff, 1));

        // Exclude potion column types from stone pool
        var targetTypes = new HashSet<ColumnType>(targetGroups.Select(g => g.t));
        foreach (var pt in potionTargets) targetTypes.Add(pt.type);
        var t0 = sw.Elapsed;
        var gridStones = BuildGridStonePool(targetTypes);
        var t1 = sw.Elapsed;
        if (PredictEverythingConfig.Instance.VerboseLogging)
            ModLogger.Info($"  [{(t1 - t0).TotalMilliseconds:F1}ms] Stone pool built: {gridStones.Count} items");

        var best = FindBestPathGrid(targetGroups, potionGridTargets, gridStones);
        var t2 = sw.Elapsed;
        if (PredictEverythingConfig.Instance.VerboseLogging)
            ModLogger.Info($"  [{(t2 - t1).TotalMilliseconds:F1}ms] FindBestPathGrid done");
        // Legacy fallback only when no potion targets (legacy can't handle index-based ordering)
        if (best == null && potionGridTargets.Count == 0)
        {
            var stonePoolFull = BuildStonePool();
            var stonePoolNoRelic = stonePoolFull.Where(s => s.type != ColumnType.Relic).ToList();
            best = FindBestPath(targetGroups, stonePoolNoRelic);
            if (best == null && relT == null && !Relic.IsLocked && hasTarget)
                best = FindBestPath(targetGroups, stonePoolFull);
        }

        if (best == null)
        {
            ModLogger.Info($"  OptPath result ({sw.Elapsed.TotalMilliseconds:F1}ms): INFEASIBLE (no path from offset {CardPredictionOffset})");
            return (false, "", string.Format(I18n.Tr("error_no_path"), CardPredictionOffset));
        }

        var targetedTypes = new HashSet<ColumnType>(targetGroups.Select(g => g.t));
        foreach (var pt in potionTargets)
            targetedTypes.Add(pt.type);
        foreach (var (type, offset, _, _) in best)
        {
            if (type.HasValue && targetedTypes.Contains(type.Value))
            {
                // Card/relic: convert reveal offset back to Predictions index for display.
                // Potions: keep reveal offset as-is (pathfinder needs it).
                bool isPot = type == ColumnType.CommonPotion || type == ColumnType.RarePotion;
                int storedOff = isPot ? offset : offset + potionShift;
                GetColumnState(type.Value).PlannedOffsets.Add(storedOff);
            }
        }
        PlanChanged?.Invoke();

        var steps = new List<string>();
        int pos = CardPredictionOffset;
        int potIdx = RevealedPotionCount;
        foreach (var (type, offset, itemLabel, benefit) in best)
        {
            string label;
            if (itemLabel != null)
            {
                string? extra = itemLabel switch
                {
                    "白药水" => (potIdx < CommonPotionSequence?.Length ? CommonPotionSequence[potIdx]?.Name : null),
                    "金药水" => (potIdx < RarePotionSequence?.Length ? RarePotionSequence[potIdx]?.Name : null),
                    _ => null
                };
                if (extra != null) potIdx++;
                label = extra != null ? $"{itemLabel}@{offset}({extra})" : $"{itemLabel}@{offset}";
                steps.Add(label);
                pos = offset + benefit;
            }
            else
            {
                var col = type!.Value;
                bool isPot = col == ColumnType.CommonPotion || col == ColumnType.RarePotion;
                string? potName = null;
                if (isPot)
                {
                    potName = col == ColumnType.CommonPotion
                        ? (potIdx < CommonPotionSequence?.Length ? CommonPotionSequence[potIdx]?.Name : null)
                        : (potIdx < RarePotionSequence?.Length ? RarePotionSequence[potIdx]?.Name : null);
                    potIdx++;
                }
                label = col switch
                {
                    ColumnType.CommonPotion => $"白药水@{offset}({potName ?? "?"})",
                    ColumnType.RarePotion => $"金药水@{offset}({potName ?? "?"})",
                    _ => GetColumnState(col).Label + $"@{offset}"
                };
                steps.Add(label);
                pos = offset + GetColumnState(col).RngCost;
            }
        }
        var sequenceStr = string.Join(" -> ", steps);
        if (PredictEverythingConfig.Instance.VerboseLogging)
            ModLogger.Info($"  OptPath result ({sw.Elapsed.TotalMilliseconds:F1}ms): [{sequenceStr}] end={pos}");
        return (true, sequenceStr, null);
    }

    // =============== Grid inventory ===============

    /// <summary>
    /// Scan all items on the CrystalSphere grid and return inventory summary:
    /// item type label, total count, remaining (unrevealed), grid size, RNG benefit.
    /// </summary>
    public List<GridInventoryEntry> GetGridInventory()
    {
        var result = new List<GridInventoryEntry>();
        if (_minigame == null) return result;

        // Aggregate: (label, size, benefit) → count
        var totals = new Dictionary<(string label, string size, int benefit), int>();
        var remainings = new Dictionary<(string label, string size, int benefit), int>();
        // Ordered by benefit desc then size asc
        var order = new List<(string label, string size, int benefit)>();

        foreach (var item in _minigame.Items)
        {
            string label;
            int benefit;
            switch (item)
            {
                case CrystalSphereGold gold:
                    bool isBig = (bool?)_isBigField?.GetValue(gold) == true;
                    label = isBig ? I18n.Tr("gold_big_label") : I18n.Tr("gold_small_label");
                    benefit = 1;
                    break;
                case CrystalSpherePotion potion:
                    var r = (PotionRarity?)_potionRarityField?.GetValue(potion) ?? PotionRarity.Common;
                    label = r == PotionRarity.Rare ? I18n.Tr("col_rare_potion") : I18n.Tr("col_common_potion");
                    benefit = 1;
                    break;
                case CrystalSphereCardReward card:
                    var rarity = (CardRarity?)_rarityField?.GetValue(card) ?? CardRarity.Common;
                    label = rarity switch
                    {
                        CardRarity.Rare => I18n.Tr("col_rare"),
                        CardRarity.Uncommon => I18n.Tr("col_uncommon"),
                        _ => I18n.Tr("col_common")
                    };
                    benefit = 6;
                    break;
                case CrystalSphereRelic:
                    label = I18n.Tr("col_relic");
                    benefit = 1;
                    break;
                case CrystalSphereCurse:
                    label = I18n.Tr("curse_label");
                    benefit = 0;
                    break;
                default: continue;
            }
            string size = $"{item.Size.X}×{item.Size.Y}";
            var key = (label, size, benefit);

            if (!totals.ContainsKey(key))
            {
                totals[key] = 0;
                remainings[key] = 0;
                order.Add(key);
            }
            totals[key]++;

            // Check if ALL cells are revealed — item only consumed when fully uncovered
            bool allRevealed = true;
            for (int x = 0; x < item.Size.X && allRevealed; x++)
                for (int y = 0; y < item.Size.Y && allRevealed; y++)
                {
                    int px = item.Position.X + x;
                    int py = item.Position.Y + y;
                    if (px >= 0 && px < _minigame.GridSize.X
                        && py >= 0 && py < _minigame.GridSize.Y
                        && _minigame.cells[px, py].IsHidden)
                        allRevealed = false;
                }
            if (!allRevealed) remainings[key]++;
        }

        foreach (var key in order)
        {
            var label = key.label;
            Color labelColor = label switch
            {
                _ when label == I18n.Tr("col_rare") => Colors.RareAccent,
                _ when label == I18n.Tr("col_uncommon") => Colors.UncommonAccent,
                _ when label == I18n.Tr("col_common") => Colors.CommonAccent,
                _ when label == I18n.Tr("col_relic") => Colors.RelicAccent,
                _ when label == I18n.Tr("col_common_potion") => Colors.PotionAccent,
                _ when label == I18n.Tr("col_rare_potion") => Colors.PotionAccent,
                _ when label == I18n.Tr("curse_label") => Colors.CurseColor,
                _ when label == I18n.Tr("gold_small_label") => Colors.PlannedColor,
                _ when label == I18n.Tr("gold_big_label") => Colors.PlannedColor,
                _ => Colors.TextPrimary,
            };
            result.Add(new GridInventoryEntry
            {
                Label = label,
                Total = totals[key],
                Remaining = remainings[key],
                CellSize = key.size,
                RngBenefit = key.benefit,
                LabelColor = labelColor,
            });
        }
        return result;
    }

    // =============== Stone pool ===============

    /// <summary>
    /// Map a board item to its column type and RNG benefit. Gold and curse use the
    /// <see cref="ColumnType.Rare"/> sentinel — they aren't columns — so a filler step is
    /// matched by "benefit 6 means any card column, otherwise by DisplayLabel".
    /// </summary>
    private (ColumnType colType, int benefit)? ClassifyItem(CrystalSphereItem item)
    {
        switch (item)
        {
            case CrystalSphereGold:
                return (ColumnType.Rare, 1);
            case CrystalSpherePotion potion:
                var r = (PotionRarity?)_potionRarityField?.GetValue(potion) ?? PotionRarity.Common;
                return (r == PotionRarity.Rare ? ColumnType.RarePotion : ColumnType.CommonPotion, 1);
            case CrystalSphereCardReward card:
                var rarity = (CardRarity?)_rarityField?.GetValue(card) ?? CardRarity.Common;
                return (rarity switch
                {
                    CardRarity.Rare => ColumnType.Rare,
                    CardRarity.Uncommon => ColumnType.Uncommon,
                    _ => ColumnType.Common
                }, 6);
            case CrystalSphereRelic:
                return (ColumnType.Relic, 1);
            case CrystalSphereCurse:
                return (ColumnType.Rare, 0);
            default:
                return null;
        }
    }

    /// <summary>
    /// Every item on the board as a GridItem, revealed ones included. GridItem.DisplayLabel is
    /// the very label the plan path prints, so the board overlay can bind a plan step back to
    /// concrete items without re-deriving categories.
    /// </summary>
    public List<GridItem> GetAllItems()
    {
        var list = new List<GridItem>();
        if (_minigame == null) return list;

        int gw = _minigame.GridSize.X, gh = _minigame.GridSize.Y;
        foreach (var item in _minigame.Items)
        {
            var classified = ClassifyItem(item);
            if (classified == null) continue;

            bool revealed = true;
            for (int x = 0; x < item.Size.X && revealed; x++)
                for (int y = 0; y < item.Size.Y; y++)
                {
                    int px = item.Position.X + x, py = item.Position.Y + y;
                    if (px < 0 || px >= gw || py < 0 || py >= gh || _minigame.cells[px, py].IsHidden)
                    { revealed = false; break; }
                }

            list.Add(GridItem.FromItem(item, classified.Value.colType, classified.Value.benefit, revealed));
        }
        return list;
    }


    /// <summary>
    /// Build the pool of available stepping stones from real grid items.
    /// Each unrevealed, non-target item contributes its grid cell cost and RNG benefit.
    /// Small golds (1 cell, +1 offset) are the cheapest stepping stones.
    /// </summary>
    private List<GridItem> BuildGridStonePool(HashSet<ColumnType>? excludeColumns = null)
    {
        var pool = new List<GridItem>();
        if (_minigame == null) return pool;

        foreach (var item in _minigame.Items)
        {
            // Check if any cell of this item is already revealed
            bool revealed = false;
            for (int x = 0; x < item.Size.X && !revealed; x++)
                for (int y = 0; y < item.Size.Y && !revealed; y++)
                {
                    int px = item.Position.X + x;
                    int py = item.Position.Y + y;
                    if (px >= 0 && px < _minigame.GridSize.X
                        && py >= 0 && py < _minigame.GridSize.Y
                        && !_minigame.cells[px, py].IsHidden)
                        revealed = true;
                }
            if (revealed) continue;

            var classified = ClassifyItem(item);
            if (classified == null) continue;
            var (colType, benefit) = classified.Value;

            // Gold/curse use sentinel ColumnType — never excluded from stone pool
            if (item is not CrystalSphereGold && item is not CrystalSphereCurse
                && excludeColumns?.Contains(colType) == true) continue;

            pool.Add(GridItem.FromItem(item, colType, benefit, false));
        }

        if (PredictEverythingConfig.Instance.VerboseLogging)
        {
            var byLabel = pool.GroupBy(s => s.DisplayLabel)
                .Select(g => $"{g.Key}:{g.Count()}")
                .ToList();
            ModLogger.Info($"  Stone pool: {pool.Count} items [{string.Join(", ", byLabel)}] totalBenefit={pool.Sum(s => s.RngBenefit)} totalCells={pool.Sum(s => s.GridCost)}");
        }

        return pool;
    }

    // Legacy wrapper — called by existing code, delegates to grid pool
    private List<(ColumnType type, int cost)> BuildStonePool()
    {
        // Fall back to old RNG-cost model when minigame not available
        if (_minigame == null)
            return BuildStonePoolLegacy();

        var pool = new List<(ColumnType type, int cost)>();
        foreach (var gi in BuildGridStonePool())
        {
            if (gi.ColumnType != ColumnType.Rare || gi.Source is CrystalSphereCardReward)
                pool.Add((gi.ColumnType, gi.RngBenefit));
        }
        // Add gold slots (max 7x 1-offset advances)
        for (int i = 0; i < 7; i++)
            pool.Add((ColumnType.Rare, 1)); // gold placeholder
        return pool;
    }

    private List<(ColumnType type, int cost)> BuildStonePoolLegacy()
    {
        var pool = new List<(ColumnType type, int cost)>();
        if (!Rare.IsLocked) pool.Add((ColumnType.Rare, 6));
        if (!Uncommon.IsLocked) pool.Add((ColumnType.Uncommon, 6));
        if (!Common.IsLocked) pool.Add((ColumnType.Common, 6));
        if (!Relic.IsLocked) pool.Add((ColumnType.Relic, 1));
        for (int i = 0; i < TotalPotionCount; i++)
        {
            if (!PotionData.IsRevealed(i))
                pool.Add((PotionData.Rarities[i] == PotionRarity.Rare
                    ? ColumnType.RarePotion : ColumnType.CommonPotion, 1));
        }
        return pool;
    }

    // =============== Pathfinding helpers ===============

    /// <summary>
    /// Find the first offset where a specific card appears in the prediction map.
    /// </summary>
    private static int[] FindCardOffsets(
        Dictionary<(string n, bool u), List<int>> map, (string n, bool u) target)
    {
        if (map.TryGetValue(target, out var offsets))
            return offsets.ToArray();
        return Array.Empty<int>();
    }

    /// <summary>
    /// Try all combinations of (one offset per target group) and return the best path.
    /// Best = fewest gold used, then earliest end offset.
    /// </summary>
    private List<(ColumnType?, int, string?, int)>? FindBestPath(
        List<(ColumnType t, int[] offs, int cost)> targetGroups,
        List<(ColumnType type, int cost)> stonePool)
    {
        var combos = CartesianProduct(targetGroups.Select(g => g.offs).ToArray());
        if (combos.Count == 0) return null;

        // Sort combos by total distance from CardPredictionOffset (closest first)
        combos = combos.OrderBy(c => c.Sum(o => Math.Abs(o - CardPredictionOffset))).ToList();

        List<(ColumnType?, int, string?, int)>? best = null;
        int bestGold = int.MaxValue;
        int bestEnd = int.MaxValue;
        int attempts = 0;

        foreach (var combo in combos)
        {
            attempts++;
            if (attempts > 60 && best != null) break;

            var targets = new List<(ColumnType type, int offset, int cost)>();
            for (int i = 0; i < targetGroups.Count; i++)
                targets.Add((targetGroups[i].t, combo[i], targetGroups[i].cost));

            var (path, gold) = UnifiedPathFinder.FindPath(targets, stonePool, CardPredictionOffset, 7);
            if (path == null || gold > 7) continue;

            int endOffset = path[^1].offset + (path[^1].type is { } t ? GetColumnState(t).RngCost : path[^1].benefit);
            if (gold < bestGold || (gold == bestGold && endOffset < bestEnd))
            {
                bestGold = gold;
                bestEnd = endOffset;
                best = path;
                if (gold == 0) break;
            }
        }

        return best;
    }

    /// <summary>
    /// Grid-aware version: prepends sorted potion targets before card/relic combos.
    /// Potion targets auto-place at cur (TargetOffset=null), no Cartesian product needed.
    /// </summary>
    private List<(ColumnType?, int, string?, int)>? FindBestPathGrid(
        List<(ColumnType t, int[] offs, int benefit)> targetGroups,
        List<GridTarget> potionTargets,
        List<GridItem> gridStones)
    {
        var combos = targetGroups.Count > 0
            ? CartesianProduct(targetGroups.Select(g => g.offs).ToArray())
            : new List<int[]> { System.Array.Empty<int>() };
        if (combos.Count == 0) return null;

        combos = combos.OrderBy(c => c.Sum(o => Math.Abs(o - CardPredictionOffset))).ToList();

        if (PredictEverythingConfig.Instance.VerboseLogging)
            ModLogger.Info($"  Step 3 — Cartesian product: {combos.Count} combos");

        // Pre-compute gap reachability: which gap values can be exactly filled
        // by the stone pool. One subset-sum DP, then per-combo O(1) check.
        int maxComboOff = combos.Count > 0 ? combos.Max(c => c.Length > 0 ? c.Max() : 0) : 0;
        int maxGap = Math.Max(maxComboOff - CardPredictionOffset, 0);
        var canFill = new bool[maxGap + 1];
        canFill[0] = true;
        foreach (var stone in gridStones)
        {
            int b = stone.RngBenefit;
            if (b <= 0 || b > maxGap) continue;
            for (int g = maxGap - b; g >= 0; g--)
                if (canFill[g]) canFill[g + b] = true;
        }

        List<(ColumnType?, int, string?, int)>? best = null;
        int bestGoldCells = int.MaxValue;
        int attempts = 0;

        foreach (var combo in combos)
        {
            attempts++;
            var targets = new List<GridTarget>();

            // Potion targets first (sorted by RevealIndex), auto-place at cur
            foreach (var pt in potionTargets)
                targets.Add(pt);

            // Card/relic targets
            for (int i = 0; i < targetGroups.Count; i++)
            {
                targets.Add(new GridTarget
                {
                    Kind = targetGroups[i].t == ColumnType.Relic ? TargetKind.ExactRelic : TargetKind.ExactCard,
                    ColumnType = targetGroups[i].t,
                    TargetOffset = combo[i],
                    Benefit = targetGroups[i].benefit,
                    Cost = targetGroups[i].benefit == 6 ? 4
                         : targetGroups[i].t == ColumnType.Relic ? 16 : 1,
                    Label = GetColumnState(targetGroups[i].t).Label,
                });
            }

            // Pre-filter: prune combos that can't possibly work.
            // Rule 1 — structural overlap
            // Rule 2 — total gap > available stone benefit
            // Rule 3 — any individual gap not exactly reachable by stones
            {
                var sorted = targets.Where(t => t.TargetOffset.HasValue)
                    .OrderBy(t => t.TargetOffset!.Value).ToList();
                bool conflict = false;
                int totalGap = sorted.Count > 0 ? sorted[0].TargetOffset!.Value - CardPredictionOffset : 0;
                bool skip = false;
                if (totalGap > 0 && totalGap <= maxGap && !canFill[totalGap]) skip = true;
                for (int i = 1; i < sorted.Count && !conflict && !skip; i++)
                {
                    int prevEnd = sorted[i - 1].TargetOffset!.Value + sorted[i - 1].Benefit;
                    int gap = sorted[i].TargetOffset!.Value - prevEnd;
                    if (gap < 0) conflict = true;
                    else
                    {
                        totalGap += gap;
                        if (gap > 0 && gap <= maxGap && !canFill[gap]) skip = true;
                    }
                }
                if (conflict || skip) continue;
                int maxFill = gridStones.Sum(s => s.RngBenefit);
                if (totalGap > maxFill) continue;
            }

            if (PredictEverythingConfig.Instance.VerboseLogging)
            {
                var tc = string.Join(", ", targets.Select(t =>
                    t.TargetOffset.HasValue ? $"{t.ColumnType}@{t.TargetOffset}(c={t.Cost},b={t.Benefit})"
                    : $"{t.ColumnType}@idx{t.RevealIndex}(c={t.Cost},b={t.Benefit})"));
                ModLogger.Info($"    Try #{attempts}: [{tc}]");
            }

            var (path, goldCells) = UnifiedPathFinder.FindPath(targets, gridStones, CardPredictionOffset,
                maxGoldCells: gridStones.Sum(s => s.GridCost));
            if (path == null)
            {
                if (PredictEverythingConfig.Instance.VerboseLogging)
                    ModLogger.Info($"      → INFEASIBLE");
                continue;
            }

            if (PredictEverythingConfig.Instance.VerboseLogging)
                ModLogger.Info($"      → FEASIBLE goldCells={goldCells} pathLen={path.Count}");

            if (goldCells < bestGoldCells || (goldCells == bestGoldCells && path.Count < best?.Count))
            {
                bestGoldCells = goldCells;
                best = path;
                if (goldCells == 0) break; // theoretical optimum — stop immediately
            }
        }

        if (best == null && PredictEverythingConfig.Instance.VerboseLogging)
            ModLogger.Info($"  All {attempts} grid combos failed, falling back to legacy");

        return best;
    }

    /// <summary>
    /// Compute the Cartesian product of N arrays.
    /// Each element of the result is an array of N values (one from each input array).
    /// </summary>
    private static List<int[]> CartesianProduct(int[][] arrays)
    {
        var result = new List<int[]>();
        if (arrays.Length == 0) return result;

        var indices = new int[arrays.Length];
        void Recurse(int depth)
        {
            if (depth == arrays.Length)
            {
                result.Add((int[])indices.Clone());
                return;
            }
            foreach (var val in arrays[depth])
            {
                indices[depth] = val;
                Recurse(depth + 1);
            }
        }
        Recurse(0);
        return result;
    }
}
