using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Manufacturing.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Manufacturing.DomainServices;

/// <summary>
/// Converts a BOM Creator staging tree into real Bills of Materials in one pass.
/// Walks the tree top-down but resolves children first (post-order) so that a sub-assembly's
/// BOM exists before its parent's BomItem.SubBomId is set.
///
/// Per ERPNext (bom_creator.py create_bom / _create_bom): one BOM is created per item that is
/// either the top-level finished good or marked is_expandable, using only the rows whose
/// FgItemId equals that item.
///
/// Source: erpnext/manufacturing/doctype/bom_creator/bom_creator.py
/// </summary>
public class BomCreatorService : DomainService
{
    /// <summary>Maximum number of design parts permitted in a BOM Creator hierarchy (ERPNext PR #65966).</summary>
    public const int MaxDesignParts = 5000;

    private readonly IRepository<BillOfMaterials, Guid> _bomRepository;

    public BomCreatorService(IRepository<BillOfMaterials, Guid> bomRepository)
    {
        _bomRepository = bomRepository;
    }

    /// <summary>Generates the full BOM tree from a draft BOM Creator. Marks it Completed or Failed.</summary>
    public Task CreateBomsAsync(BomCreator creator, Func<Guid, Task<string>> generateBomNumberAsync)
        => CreateBomsAsync(creator, generateBomNumberAsync, MaxDesignParts);

    /// <summary>Generates the full BOM tree with an explicit maximum part count limit.</summary>
    public async Task CreateBomsAsync(BomCreator creator, Func<Guid, Task<string>> generateBomNumberAsync, int maxParts)
    {
        creator.Validate();

        var createdBomIds = new Dictionary<Guid, Guid>();
        var partCounter = new int[1];
        try
        {
            await CreateBomForItemAsync(creator, creator.FinishedGoodItemId, creator.Qty, creator.Uom,
                creator.RoutingId, createdBomIds, generateBomNumberAsync, new HashSet<Guid> { creator.FinishedGoodItemId },
                partCounter, maxParts);
            creator.RecalculateCost();
            creator.MarkCompleted();
        }
        catch (Exception ex)
        {
            creator.MarkFailed(ex.Message);
            throw;
        }
    }

    private async Task<Guid> CreateBomForItemAsync(BomCreator creator, Guid fgItemId, decimal qty, string? uom,
        Guid? routingId, Dictionary<Guid, Guid> createdBomIds, Func<Guid, Task<string>> generateBomNumberAsync,
        HashSet<Guid> ancestorItemIds, int[] partCounter, int maxParts)
    {
        partCounter[0]++;
        if (partCounter[0] > maxParts)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"BOM Creator design hierarchy exceeds maximum limit of {maxParts} parts.");
        }

        if (createdBomIds.TryGetValue(fgItemId, out var existingBomId))
            return existingBomId;

        var children = creator.Items.Where(i => i.FgItemId == fgItemId).ToList();

        var bomNumber = await generateBomNumberAsync(fgItemId);
        var bom = new BillOfMaterials(Guid.NewGuid(), creator.CompanyId, bomNumber, fgItemId, creator.TenantId)
        {
            Quantity = qty,
            Uom = uom,
            RoutingId = routingId,
            IsDefault = true,
        };

        foreach (var child in children)
        {
            Guid? subBomId = null;
            if (child.IsExpandable)
            {
                // Guard against a cyclic staging tree (item A expandable into B expandable back
                // into A) — without this, recursion never terminates and crashes the process with
                // a StackOverflowException instead of a catchable BusinessException.
                if (!ancestorItemIds.Add(child.ItemId))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.BomCycleDetected)
                        .WithData("itemId", child.ItemId);
                }

                // Sub-assemblies are recipes for 1 unit; the parent BomItem.Qty carries the consumed quantity.
                subBomId = await CreateBomForItemAsync(creator, child.ItemId, 1m, child.Uom,
                    null, createdBomIds, generateBomNumberAsync, ancestorItemIds, partCounter, maxParts);

                ancestorItemIds.Remove(child.ItemId);
            }
            else
            {
                partCounter[0]++;
                if (partCounter[0] > maxParts)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"BOM Creator design hierarchy exceeds maximum limit of {maxParts} parts.");
                }
            }

            var bomItem = new BomItem(Guid.NewGuid(), bom.Id, child.ItemId, child.ItemName,
                child.Qty, child.Rate, child.Uom, child.ConversionFactor, child.StockUom)
            {
                SubBomId = subBomId,
                IsPhantom = child.IsPhantomItem,
            };
            bom.Items.Add(bomItem);
            child.BomCreated = true;
        }

        bom.RecalculateCost();
        await _bomRepository.InsertAsync(bom);
        createdBomIds[fgItemId] = bom.Id;
        return bom.Id;
    }

    /// <summary>
    /// Evaluates a Plant Floor process formula design (sequences, parallel weight splits, stage yield
    /// flows, linear balance-ingredient solving, stage outputs, and design validation problems)
    /// per ERPNext PR #63842 (<c>bom_creator/process_formula.py: ProcessFormula</c>).
    /// </summary>
    public static ProcessFormulaResult EvaluateProcessFormula(ProcessFormulaInput input)
    {
        const decimal weightTolerance = 0.001m;
        const int qtyPrecision = 9;

        var stages = (input.Operations ?? Array.Empty<ProcessFormulaStageInput>())
            .Where(s => s.BomNodeId == 0)
            .ToList();
        var allMaterials = input.Materials ?? Array.Empty<ProcessFormulaMaterialInput>();
        var materials = allMaterials
            .Where(m => m.BomNodeId == 0 && !m.FromOperationId.HasValue)
            .ToList();

        var packingStage = stages.Count > 0 && stages[^1].IsPackingMachine ? stages[^1] : null;
        var processStages = stages.Where(s => !ReferenceEquals(s, packingStage)).ToList();
        int? packingId = packingStage?.OperationId;

        var rawMaterials = materials.Where(m => m.OperationId != packingId).ToList();
        var packingMaterials = materials.Where(m => m.OperationId == packingId).ToList();
        var packingItemCodes = packingMaterials
            .Where(m => !string.IsNullOrWhiteSpace(m.ItemCode))
            .Select(m => m.ItemCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Group operations into sequences; first operation cannot be parallel.
        var sequences = new List<List<ProcessFormulaStageInput>>();
        var sequenceIdByOp = new Dictionary<int, int>();
        for (var i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            if (i > 0 && sequences.Count > 0 && stage.IsParallel)
            {
                sequences[^1].Add(stage);
            }
            else
            {
                sequences.Add(new List<ProcessFormulaStageInput> { stage });
            }

            sequenceIdByOp[stage.OperationId] = sequences.Count;
        }

        // Stage outputs (semi-finished goods) unless skip_semi_finished_goods is enabled.
        var stageOutputs = input.SkipSemiFinishedGoods
            ? new Dictionary<int, string>()
            : processStages
                .Where(s => !string.IsNullOrWhiteSpace(s.OutputItemCode))
                .ToDictionary(s => s.OperationId, s => s.OutputItemCode!);

        var weightFactors = input.WeightFactorsByItemCode ?? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        decimal GetFactor(string? itemCode) =>
            !string.IsNullOrWhiteSpace(itemCode) && weightFactors.TryGetValue(itemCode, out var f) ? f : 0m;
        decimal GetWeight(string? itemCode, decimal qty)
        {
            var f = GetFactor(itemCode);
            return f > 0m ? qty / f : 0m;
        }
        decimal GetStockQty(string? itemCode, decimal weight) => weight * GetFactor(itemCode);

        var balanceRow = rawMaterials.FirstOrDefault(m => m.IsBalanceItem);
        var canCompute = input.OutputWeightPerUnit > 0m
            && !string.IsNullOrWhiteSpace(input.WeightUom)
            && packingStage != null
            && processStages.Count > 0
            && processStages.All(s => s.YieldPercentage > 0m && s.YieldPercentage <= 100m)
            && rawMaterials.All(m => GetFactor(m.ItemCode) > 0m);

        Dictionary<int, decimal> GetChargedWeights(decimal balanceWeight)
        {
            var charged = new Dictionary<int, decimal>();
            foreach (var row in rawMaterials)
            {
                var w = row.IsBalanceItem ? balanceWeight : GetWeight(row.ItemCode, row.Qty);
                charged[row.OperationId] = charged.GetValueOrDefault(row.OperationId, 0m) + w;
            }
            return charged;
        }

        (Dictionary<int, (decimal InputWeight, decimal OutputWeight)> Flows, decimal Carried) GetFlows(
            Dictionary<int, decimal> charged)
        {
            var flows = new Dictionary<int, (decimal, decimal)>();
            var carried = 0m;
            foreach (var seq in sequences)
            {
                var processSeq = seq.Where(s => !ReferenceEquals(s, packingStage)).ToList();
                if (processSeq.Count == 0)
                {
                    continue;
                }

                var share = carried / processSeq.Count;
                var nextCarried = 0m;
                foreach (var stage in processSeq)
                {
                    var inputW = share + charged.GetValueOrDefault(stage.OperationId, 0m);
                    var outputW = inputW * stage.YieldPercentage / 100m;
                    flows[stage.OperationId] = (inputW, outputW);
                    nextCarried += outputW;
                }

                carried = nextCarried;
            }
            return (flows, carried);
        }

        var balanceWeight = 0m;
        var chargedBalanceWeight = 0m;
        decimal? solvedBalanceQty = null;
        var chargedWeight = 0m;
        var madeWeight = 0m;
        var stageResults = new List<ProcessFormulaStageResult>();

        if (canCompute)
        {
            var emptyCarried = GetFlows(GetChargedWeights(0m)).Carried;
            var unitCarried = GetFlows(GetChargedWeights(1m)).Carried - emptyCarried;
            balanceWeight = unitCarried > 0m ? (input.OutputWeightPerUnit - emptyCarried) / unitCarried : 0m;
            chargedBalanceWeight = balanceRow != null ? balanceWeight : 0m;

            var finalCharged = GetChargedWeights(chargedBalanceWeight);
            var (flows, carried) = GetFlows(finalCharged);
            chargedWeight = finalCharged.Values.Sum();
            madeWeight = carried;

            if (balanceRow != null)
            {
                solvedBalanceQty = Math.Round(Math.Max(GetStockQty(balanceRow.ItemCode, chargedBalanceWeight), 0m), qtyPrecision, MidpointRounding.AwayFromZero);
            }

            foreach (var stage in stages)
            {
                var isPacking = ReferenceEquals(stage, packingStage);
                var (inW, outW) = flows.TryGetValue(stage.OperationId, out var pair) ? pair : (0m, 0m);
                var outputQty = 0m;
                var makesItem = isPacking || stageOutputs.ContainsKey(stage.OperationId);
                if (isPacking)
                {
                    outputQty = 1m;
                }
                else if (stageOutputs.TryGetValue(stage.OperationId, out var outItem))
                {
                    outputQty = Math.Round(GetStockQty(outItem, outW), qtyPrecision, MidpointRounding.AwayFromZero);
                }

                stageResults.Add(new ProcessFormulaStageResult(
                    stage.OperationId,
                    sequenceIdByOp[stage.OperationId],
                    isPacking,
                    inW,
                    outW,
                    inW - outW,
                    outputQty,
                    makesItem ? outputQty * input.BatchQty : 0m));
            }
        }
        else
        {
            foreach (var stage in stages)
            {
                stageResults.Add(new ProcessFormulaStageResult(
                    stage.OperationId,
                    sequenceIdByOp[stage.OperationId],
                    ReferenceEquals(stage, packingStage),
                    0m, 0m, 0m, 0m, 0m));
            }
        }

        // Validation problems (product, formula, stage, material rows).
        var problems = new List<string>();
        var batch = input.BatchQty > 0m ? input.BatchQty : 1m;

        // Product problems
        if (!string.IsNullOrWhiteSpace(input.FinishedGoodItemCode)
            && (input.OutputWeightPerUnit <= 0m || string.IsNullOrWhiteSpace(input.WeightUom)))
        {
            problems.Add($"Set Weight Per Unit and Weight UOM on {input.FinishedGoodItemCode}");
        }
        if (string.IsNullOrWhiteSpace(input.RawMaterialWarehouse))
        {
            problems.Add("Set the Raw Material Warehouse");
        }

        // Formula problems
        if (rawMaterials.Count == 0)
        {
            problems.Add("Add at least one raw material");
        }
        else
        {
            var rawItems = rawMaterials.Select(r => r.ItemCode).ToList();
            var duplicates = rawItems
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (duplicates.Count > 0)
            {
                problems.Add($"Raw material {string.Join(", ", duplicates)} is in the formula more than once");
            }
            if (rawMaterials.Count(r => r.IsBalanceItem) > 1)
            {
                problems.Add("Only one raw material can be the balance item");
            }
            if (rawMaterials.Any(r => !r.IsBalanceItem && r.Qty <= 0m))
            {
                problems.Add("Every raw material needs a quantity above zero");
            }
            if (canCompute)
            {
                if (balanceRow != null && balanceWeight <= 0m)
                {
                    problems.Add($"The other raw materials already make the batch, so {balanceRow.ItemCode} has nothing to top up");
                }
                else if (balanceRow == null && Math.Abs(madeWeight - input.OutputWeightPerUnit) > input.OutputWeightPerUnit * weightTolerance)
                {
                    problems.Add(
                        $"The formula makes {Math.Round(madeWeight * batch, 3)} {input.WeightUom} but the batch needs {Math.Round(input.OutputWeightPerUnit * batch, 3)} {input.WeightUom}. Change a quantity or pick a balance item.");
                }
            }
            if (!string.IsNullOrWhiteSpace(input.WeightUom))
            {
                foreach (var itemCode in rawItems.Where(c => !string.IsNullOrWhiteSpace(c) && !packingItemCodes.Contains(c)))
                {
                    if (GetFactor(itemCode) <= 0m)
                    {
                        problems.Add($"Set the Weight Per Unit of {itemCode}, or add {input.WeightUom} to its units of measure");
                    }
                }
            }
        }

        // Stage problems
        string StageName(int opId)
        {
            for (var i = 0; i < stages.Count; i++)
            {
                if (stages[i].OperationId == opId)
                    return !string.IsNullOrWhiteSpace(stages[i].OperationName) ? stages[i].OperationName! : $"operation {i + 1}";
            }
            return $"operation {opId}";
        }

        if (processStages.Count == 0)
            problems.Add("Add at least one process operation before packing");
        if (stages.Count > 0 && packingStage == null)
            problems.Add("End with exactly one packing operation, a Filling Line or a Bagging Line");
        if (processStages.Any(s => s.IsPackingMachine))
            problems.Add("Only the last operation can pack the finished good");
        if (packingStage != null && packingMaterials.Count == 0)
            problems.Add("Add at least one packing material");

        foreach (var row in rawMaterials)
        {
            if (packingItemCodes.Contains(row.ItemCode) && packingId.HasValue)
            {
                problems.Add($"Remove {row.ItemCode} from the materials of {StageName(row.OperationId)}. It is already a packing material of {StageName(packingId.Value)}.");
            }
        }

        var duplicateOutputs = stageOutputs.Values
            .GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase);
        foreach (var dupOut in duplicateOutputs)
        {
            problems.Add($"{dupOut} is made by more than one operation. Give each operation its own semi-finished good.");
        }

        for (var i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            var number = i + 1;
            if (string.IsNullOrWhiteSpace(stage.OperationName))
                problems.Add($"Select an Operation for operation {number}");
            if (string.IsNullOrWhiteSpace(stage.WorkstationName))
                problems.Add($"Operation {number} needs a Workstation");
            else if (string.IsNullOrWhiteSpace(stage.WorkstationWarehouse))
                problems.Add($"Set a warehouse on workstation {stage.WorkstationName}");

            if (!ReferenceEquals(stage, packingStage))
            {
                if (stage.YieldPercentage <= 0m || stage.YieldPercentage > 100m)
                    problems.Add($"Operation {number} needs a yield above 0% and up to 100%");
                if (!string.IsNullOrWhiteSpace(input.WeightUom)
                    && stageOutputs.TryGetValue(stage.OperationId, out var outCode)
                    && GetFactor(outCode) <= 0m)
                {
                    problems.Add($"Set the Weight Per Unit of {outCode}, or add {input.WeightUom} to its units of measure");
                }
            }
        }

        if (stages.Count > 1 && sequences[^1].Count > 1)
        {
            problems.Add("Clear Parallel on the last operation. It runs on its own, after all other operations.");
        }

        if (processStages.Count > 0 && sequences.Count > 0)
        {
            var chargedOps = rawMaterials.Select(r => r.OperationId).ToHashSet();
            foreach (var stage in sequences[0])
            {
                if (!ReferenceEquals(stage, packingStage) && !chargedOps.Contains(stage.OperationId))
                {
                    problems.Add($"Operation {stages.IndexOf(stage) + 1} starts the process, so give it at least one raw material");
                }
            }
        }

        // Material row problems
        if (allMaterials.Any(m => m.BomNodeId == 0 && m.FromOperationId.HasValue))
        {
            problems.Add("Remove the stage outputs from the materials. Each stage passes its output on by Sequence ID.");
        }
        var makers = stageOutputs.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var row in materials)
        {
            if (!string.IsNullOrWhiteSpace(input.FinishedGoodItemCode)
                && string.Equals(row.ItemCode, input.FinishedGoodItemCode, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"Remove {row.ItemCode} from the materials of {StageName(row.OperationId)}. It is the finished good of this design.");
            }
            else if (makers.TryGetValue(row.ItemCode, out var makerOpId))
            {
                problems.Add($"Remove {row.ItemCode} from the materials of {StageName(row.OperationId)}. It is made by {StageName(makerOpId)}, which passes it to the next operation.");
            }
            if (!string.IsNullOrWhiteSpace(row.Uom)
                && !string.IsNullOrWhiteSpace(row.StockUom)
                && !string.Equals(row.Uom, row.StockUom, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"Use the stock UOM {row.StockUom} for {row.ItemCode}");
            }
        }

        return new ProcessFormulaResult(
            canCompute,
            balanceWeight,
            solvedBalanceQty,
            chargedWeight,
            madeWeight,
            stageResults,
            problems);
    }

    // ── PR #71685: BOM Creator per-level routing, parallel operation sequences, and secondary items ──

    /// <summary>
    /// Groups operation indices into sequential steps where consecutive <c>IsParallel</c> rows share
    /// the same sequence group per ERPNext PR #71685 (<c>part_stages.py: PartStages.sequences</c>).
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<int>> GroupPartStageSequences(
        IReadOnlyList<PartStageOperationInput>? rows)
    {
        var sequences = new List<List<int>>();
        if (rows == null || rows.Count == 0)
        {
            return sequences;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            if (sequences.Count > 0 && rows[i].IsParallel)
            {
                sequences[^1].Add(i);
            }
            else
            {
                sequences.Add(new List<int> { i });
            }
        }

        return sequences;
    }

    /// <summary>
    /// Determines whether a part stage sequence tracks intermediate outputs per ERPNext PR #71685
    /// (<c>part_stages.py: PartStages.is_tracked</c>): true when <paramref name="skipSemiFinishedGoods"/>
    /// is enabled, any non-final row declares an <c>OutputItemCode</c>, or any row is subcontracted.
    /// </summary>
    public static bool IsPartStageTracked(
        IReadOnlyList<PartStageOperationInput>? rows,
        bool skipSemiFinishedGoods)
    {
        if (rows == null || rows.Count == 0)
        {
            return false;
        }

        if (skipSemiFinishedGoods)
        {
            return true;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].IsSubcontracted)
            {
                return true;
            }

            if (i < rows.Count - 1 && !string.IsNullOrWhiteSpace(rows[i].OutputItemCode))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the previous sequence's operation indices whose outputs feed operation <paramref name="operationIndex"/>
    /// per ERPNext PR #71685 (<c>part_stages.py: PartStages.get_previous_outputs</c>):
    /// within a parallel group, ONLY the first operation in the group consumes the previous sequence's
    /// outputs so each upstream output is consumed exactly once.
    /// </summary>
    public static IReadOnlyList<int> GetPreviousSequenceOutputIndices(
        IReadOnlyList<PartStageOperationInput>? rows,
        int operationIndex,
        bool skipSemiFinishedGoods)
    {
        if (rows == null || operationIndex < 0 || operationIndex >= rows.Count)
        {
            return Array.Empty<int>();
        }

        if (skipSemiFinishedGoods || !IsPartStageTracked(rows, skipSemiFinishedGoods))
        {
            return Array.Empty<int>();
        }

        var sequences = GroupPartStageSequences(rows);
        for (int pos = 0; pos < sequences.Count; pos++)
        {
            if (sequences[pos].Contains(operationIndex))
            {
                return pos > 0 && sequences[pos][0] == operationIndex
                    ? sequences[pos - 1]
                    : Array.Empty<int>();
            }
        }

        return Array.Empty<int>();
    }

    /// <summary>
    /// Validates that the last operation of a multi-operation stage does not have <c>IsParallel</c> set
    /// per ERPNext PR #71685 (<c>part_stages.py: PartStages.get_problems</c>).
    /// </summary>
    public static string? ValidateFinalOperationNotParallel(
        string levelName,
        IReadOnlyList<PartStageOperationInput>? rows)
    {
        if (rows == null || rows.Count <= 1)
        {
            return null;
        }

        var sequences = GroupPartStageSequences(rows);
        if (sequences.Count > 0 && sequences[^1].Count > 1)
        {
            return $"{levelName}: clear Parallel Operation on the last operation. It runs on its own, after all other operations.";
        }

        return null;
    }

    /// <summary>
    /// Validates BOM Creator secondary items (co-products, by-products, scrap) and process loss percentages
    /// across design levels per ERPNext PR #71685 (<c>secondary_items.py: SecondaryItems.validate</c>):
    /// - Process Loss % on root, parts, and secondary rows must be strictly &lt; 100.
    /// - Secondary items must target an assembly BOM node (<c>{0}</c> for process manufacturing).
    /// - Quantity must be &gt; 0; duplicate <c>(BomNodeId, ItemCode, SecondaryItemType)</c> rejected.
    /// - Self-referencing secondary item rejected unless <c>ValuationType == "Valuation Rate"</c>.
    /// - Zeroes <c>CostAllocationPer</c> unless <c>"% of Component Cost"</c> and zeroes <c>Cost</c> unless <c>"Manual"</c>.
    /// - Total <c>CostAllocationPer</c> per BOM node cannot exceed 100%.
    /// </summary>
    public static IReadOnlyList<BomCreatorSecondaryItemInput> ValidateAndNormalizeSecondaryItems(
        bool isProcessManufacturing,
        string rootLevelName,
        decimal rootProcessLossPercentage,
        IReadOnlyDictionary<int, string> nodeItemCodeByNodeId,
        IReadOnlyDictionary<int, string> levelNameByNodeId,
        IReadOnlyDictionary<int, decimal>? partProcessLossByNodeId,
        IReadOnlySet<int> assemblyNodeIds,
        IReadOnlyList<BomCreatorSecondaryItemInput>? secondaryItems)
    {
        if (rootProcessLossPercentage >= 100m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"The Process Loss % of {rootLevelName} must be less than 100.");
        }

        if (partProcessLossByNodeId != null)
        {
            foreach (var (nodeId, lossPer) in partProcessLossByNodeId)
            {
                if (lossPer >= 100m)
                {
                    var name = levelNameByNodeId.TryGetValue(nodeId, out var lvl) ? lvl : nodeId.ToString();
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"The Process Loss % of {name} must be less than 100.");
                }
            }
        }

        var normalized = new List<BomCreatorSecondaryItemInput>();
        if (secondaryItems == null || secondaryItems.Count == 0)
        {
            return normalized;
        }

        var validLevels = isProcessManufacturing ? new HashSet<int> { 0 } : new HashSet<int>(assemblyNodeIds) { 0 };
        var seen = new HashSet<(int BomNodeId, string ItemCode, string SecondaryItemType)>();
        var allocatedByNode = new Dictionary<int, decimal>();
        var valuationTypesByNode = new Dictionary<int, HashSet<string>>();

        for (int i = 0; i < secondaryItems.Count; i++)
        {
            var row = secondaryItems[i];
            var label = $"Secondary Items row #{i + 1}";

            if (!validLevels.Contains(row.BomNodeId))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"{label}: {row.ItemCode} is not made by a BOM of this design.");
            }

            if (row.Qty <= 0m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"{label}: set the quantity of {row.ItemCode}.");
            }

            if (row.ProcessLossPer >= 100m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"{label}: the Process Loss % must be less than 100.");
            }

            var key = (row.BomNodeId, (row.ItemCode ?? string.Empty).Trim().ToUpperInvariant(), (row.SecondaryItemType ?? string.Empty).Trim().ToUpperInvariant());
            if (!seen.Add(key))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"{label}: {row.ItemCode} is already a {row.SecondaryItemType} of this BOM.");
            }

            var nodeItem = nodeItemCodeByNodeId.TryGetValue(row.BomNodeId, out var ni) ? ni : null;
            if (!string.Equals(row.ValuationType?.Trim(), "Valuation Rate", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(nodeItem)
                && string.Equals(row.ItemCode?.Trim(), nodeItem.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"{label}: the item made by the BOM cannot be its own secondary item.");
            }

            var normalizedValuationType = string.IsNullOrWhiteSpace(row.ValuationType)
                ? "% of Component Cost"
                : row.ValuationType.Trim();
            if (!valuationTypesByNode.TryGetValue(row.BomNodeId, out var nodeValuationTypes))
            {
                nodeValuationTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                valuationTypesByNode[row.BomNodeId] = nodeValuationTypes;
            }
            nodeValuationTypes.Add(normalizedValuationType);

            var effectiveAlloc = string.Equals(normalizedValuationType, "% of Component Cost", StringComparison.OrdinalIgnoreCase)
                ? row.CostAllocationPer
                : 0m;
            var effectiveCost = string.Equals(normalizedValuationType, "Manual", StringComparison.OrdinalIgnoreCase)
                ? row.Cost
                : 0m;

            allocatedByNode[row.BomNodeId] = allocatedByNode.GetValueOrDefault(row.BomNodeId, 0m) + effectiveAlloc;
            normalized.Add(row with { CostAllocationPer = effectiveAlloc, Cost = effectiveCost });
        }

        // Per ERPNext PR #73026: secondary items on the same BOM node cannot mix % of Component Cost
        // with own-cost valuation types (Valuation Rate or Manual).
        foreach (var (nodeId, nodeValuationTypes) in valuationTypesByNode)
        {
            if (nodeValuationTypes.Contains("% of Component Cost")
                && (nodeValuationTypes.Contains("Valuation Rate") || nodeValuationTypes.Contains("Manual")))
            {
                var levelName = levelNameByNodeId.TryGetValue(nodeId, out var ln) ? ln : rootLevelName;
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("title", "Mixed Valuation Types")
                    .WithData("detail",
                        $"Secondary items of {levelName} cannot mix '% of Component Cost' with 'Valuation Rate' or 'Manual'. Use '% of Component Cost' for all secondary items, or use only 'Valuation Rate' and 'Manual'.");
            }
        }

        foreach (var (nodeId, total) in allocatedByNode)
        {
            if (Math.Round(total, 6, MidpointRounding.AwayFromZero) > 100m)
            {
                var levelName = levelNameByNodeId.TryGetValue(nodeId, out var ln) ? ln : rootLevelName;
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"The secondary items of {levelName} take {Math.Round(total, 2, MidpointRounding.AwayFromZero)}% of the cost. It cannot be more than 100%.");
            }
        }

        return normalized;
    }

    /// <summary>
    /// Scales BOM Creator secondary item rows for a target BOM node (factor = 1 for process manufacturing
    /// batch entries, else <paramref name="bomQuantity"/> for discrete per-unit entries) and reports any
    /// whole-number-UOM fractional process-loss quantities per ERPNext PR #71685 (<c>secondary_items.py</c>).
    /// </summary>
    public static (IReadOnlyList<BomCreatorSecondaryItemInput> ScaledRows, IReadOnlyList<string> WholeNumberLossProblems)
        BuildScaledSecondaryItemsAndCheckWholeNumberLoss(
            bool isProcessManufacturing,
            int nodeId,
            string nodeItemCode,
            decimal bomQuantity,
            decimal nodeProcessLossPercentage,
            IReadOnlyList<BomCreatorSecondaryItemInput>? secondaryItems,
            IReadOnlySet<string>? wholeNumberUomItemCodes,
            int precision = 4)
    {
        var factor = isProcessManufacturing ? 1m : bomQuantity;
        var scaled = new List<BomCreatorSecondaryItemInput>();
        var losses = new List<(string ItemCode, decimal LossQty)>();

        var effectiveNodeLoss = isProcessManufacturing ? 0m : nodeProcessLossPercentage;
        if (effectiveNodeLoss > 0m)
        {
            losses.Add((nodeItemCode, bomQuantity * effectiveNodeLoss / 100m));
        }

        if (secondaryItems != null)
        {
            foreach (var row in secondaryItems.Where(r => r.BomNodeId == nodeId))
            {
                var scaledQty = row.Qty * factor;
                var scaledCost = row.Cost * factor;
                scaled.Add(row with { Qty = scaledQty, Cost = scaledCost });

                if (row.ProcessLossPer > 0m)
                {
                    losses.Add((row.ItemCode, scaledQty * row.ProcessLossPer / 100m));
                }
            }
        }

        var problems = new List<string>();
        if (wholeNumberUomItemCodes != null && wholeNumberUomItemCodes.Count > 0)
        {
            foreach (var (itemCode, rawLoss) in losses)
            {
                var roundedLoss = Math.Round(rawLoss, precision, MidpointRounding.AwayFromZero);
                if (wholeNumberUomItemCodes.Contains(itemCode) && roundedLoss % 1m != 0m)
                {
                    problems.Add($"The process loss of {itemCode} is {roundedLoss}, but its unit of measure takes only whole numbers.");
                }
            }
        }

        return (scaled, problems);
    }

    /// <summary>
    /// Validates duplicate assembly mappings in a BOM Creator Part Tree per ERPNext PR #71685
    /// (<c>part_tree_plan.py: PartTreePlan.get_assembly_problems</c> &amp; <c>get_assembly_settings</c>):
    /// when two assembly nodes map to the same <c>ItemCode</c>, checks first that their raw materials match
    /// and then that their operations, sorted secondary items, and process loss percentage also match.
    /// </summary>
    public static IReadOnlyList<string> ValidateDuplicateAssemblySettings(
        IReadOnlyList<AssemblyNodeSettingsSnapshot>? assemblies)
    {
        var problems = new List<string>();
        if (assemblies == null || assemblies.Count < 2)
        {
            return problems;
        }

        var firstByItem = new Dictionary<string, AssemblyNodeSettingsSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in assemblies)
        {
            if (string.IsNullOrWhiteSpace(node.ItemCode))
            {
                continue;
            }

            if (!firstByItem.TryGetValue(node.ItemCode, out var other))
            {
                firstByItem[node.ItemCode] = node;
                continue;
            }

            if (!SequenceEqualNormalized(other.Materials, node.Materials))
            {
                problems.Add($"Assemblies {other.PartName} and {node.PartName} are mapped to item {node.ItemCode} but have different raw materials.");
            }
            else if (other.ProcessLossPercentage != node.ProcessLossPercentage
                || !SequenceEqualNormalized(other.SecondaryItems, node.SecondaryItems)
                || !SequenceEqualNormalized(other.Operations, node.Operations))
            {
                problems.Add($"Assemblies {other.PartName} and {node.PartName} are mapped to item {node.ItemCode} but have different operations, secondary items or process loss.");
            }
        }

        return problems;
    }

    private static bool SequenceEqualNormalized<T>(IReadOnlyList<T>? left, IReadOnlyList<T>? right)
    {
        var l = left ?? Array.Empty<T>();
        var r = right ?? Array.Empty<T>();
        return l.Count == r.Count && l.SequenceEqual(r);
    }

    /// <summary>
    /// Validates Process Formula material/stage conflicts introduced in ERPNext PR #71685
    /// (<c>process_formula.py</c>):
    /// - Finished good item cannot appear in any stage's materials.
    /// - A stage output item cannot appear in any stage's materials (stages pass outputs by Sequence ID).
    /// - A packing material cannot also appear as a raw material of an earlier stage.
    /// - The last stage cannot have <c>IsParallel</c> set when multiple stages exist.
    /// </summary>
    public static IReadOnlyList<string> ValidateProcessFormulaConflicts(
        string finishedGoodItemCode,
        IReadOnlyList<ProcessFormulaStageInput> stages,
        IReadOnlyList<ProcessFormulaMaterialInput> materials)
    {
        var problems = new List<string>();
        if (stages == null || stages.Count == 0)
        {
            return problems;
        }

        var stageNameById = new Dictionary<int, string>();
        for (int i = 0; i < stages.Count; i++)
        {
            stageNameById[stages[i].OperationId] = !string.IsNullOrWhiteSpace(stages[i].OperationName)
                ? stages[i].OperationName!.Trim()
                : $"operation {i + 1}";
        }

        var packingStage = stages.FirstOrDefault(s => s.IsPackingMachine);
        var packingId = packingStage?.OperationId;
        var packingItemCodes = new HashSet<string>(
            (materials ?? Array.Empty<ProcessFormulaMaterialInput>())
                .Where(m => packingId.HasValue && m.OperationId == packingId.Value && !string.IsNullOrWhiteSpace(m.ItemCode))
                .Select(m => m.ItemCode.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var makers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in stages)
        {
            if (packingId.HasValue && stage.OperationId == packingId.Value) continue;
            if (!string.IsNullOrWhiteSpace(stage.OutputItemCode)
                && !string.Equals(stage.OutputItemCode.Trim(), finishedGoodItemCode?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                makers.TryAdd(stage.OutputItemCode.Trim(), stage.OperationId);
            }
        }

        foreach (var row in materials ?? Array.Empty<ProcessFormulaMaterialInput>())
        {
            var code = row.ItemCode?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(code)) continue;

            var stageName = stageNameById.TryGetValue(row.OperationId, out var sn) ? sn : $"operation {row.OperationId}";

            if (!string.IsNullOrWhiteSpace(finishedGoodItemCode)
                && string.Equals(code, finishedGoodItemCode.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"Remove {code} from the materials of {stageName}. It is the finished good of this design.");
            }
            else if (makers.TryGetValue(code, out var makerOpId))
            {
                var makerName = stageNameById.TryGetValue(makerOpId, out var mn) ? mn : $"operation {makerOpId}";
                problems.Add($"Remove {code} from the materials of {stageName}. It is made by {makerName}, which passes it to the next operation.");
            }

            if (packingId.HasValue && row.OperationId != packingId.Value && packingItemCodes.Contains(code))
            {
                var packingName = stageNameById.TryGetValue(packingId.Value, out var pn) ? pn : $"operation {packingId.Value}";
                problems.Add($"Remove {code} from the materials of {stageName}. It is already a packing material of {packingName}.");
            }
        }

        if (stages.Count > 1)
        {
            var sequences = GroupPartStageSequences(
                stages.Select(s => new PartStageOperationInput(s.OperationId, s.OperationName ?? string.Empty, s.OutputItemCode, s.IsParallel)).ToList());
            if (sequences.Count > 0 && sequences[^1].Count > 1)
            {
                problems.Add("Clear Parallel on the last operation. It runs on its own, after all other operations.");
            }
        }

        return problems;
    }

    /// <summary>
    /// Computes normalized <c>SequenceId</c>, <c>OutputItemCode</c>, and <c>BatchOutputQuantity</c> for
    /// Process Formula stages per ERPNext PR #71685 (<c>process_formula.py: set_sequence_ids</c>,
    /// <c>set_finished_good_output</c>, <c>set_batch_output_quantities</c>).
    /// </summary>
    public static IReadOnlyList<ProcessStageNormalizedOutput> NormalizeProcessStageOutputs(
        string finishedGoodItemCode,
        decimal batchQty,
        bool skipSemiFinishedGoods,
        IReadOnlyList<(ProcessFormulaStageInput Stage, decimal PerUnitOutputQty)> stages)
    {
        if (stages == null || stages.Count == 0)
        {
            return Array.Empty<ProcessStageNormalizedOutput>();
        }

        var normalizedInputs = new List<PartStageOperationInput>(stages.Count);
        for (int i = 0; i < stages.Count; i++)
        {
            var s = stages[i].Stage;
            normalizedInputs.Add(new PartStageOperationInput(
                s.OperationId,
                s.OperationName ?? string.Empty,
                s.OutputItemCode,
                IsParallel: i > 0 && s.IsParallel));
        }

        var sequences = GroupPartStageSequences(normalizedInputs);
        var seqByIndex = new int[stages.Count];
        for (int seqIdx = 0; seqIdx < sequences.Count; seqIdx++)
        {
            foreach (var opIdx in sequences[seqIdx])
            {
                seqByIndex[opIdx] = seqIdx + 1;
            }
        }

        var results = new List<ProcessStageNormalizedOutput>(stages.Count);
        for (int i = 0; i < stages.Count; i++)
        {
            var (stage, perUnitOutput) = stages[i];
            string? outputItem = stage.OutputItemCode;
            if (skipSemiFinishedGoods
                || string.Equals(outputItem?.Trim(), finishedGoodItemCode?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                outputItem = null;
            }

            if (i == stages.Count - 1)
            {
                outputItem = finishedGoodItemCode;
            }

            var makesItem = stage.IsPackingMachine || !string.IsNullOrWhiteSpace(outputItem);
            var batchOutput = makesItem ? perUnitOutput * batchQty : 0m;

            results.Add(new ProcessStageNormalizedOutput(
                stage.OperationId,
                seqByIndex[i],
                IsParallel: i > 0 && stage.IsParallel,
                OutputItemCode: outputItem,
                BatchOutputQuantity: batchOutput));
        }

        return results;
    }

    /// <summary>
    /// Resolves the top-level part index in a STEP/CAD mesh hierarchy path per ERPNext PR #70462
    /// (<c>design_view.js: get_top_index</c>): starts immediately after the root design/part node when present,
    /// otherwise at the first non-empty path segment.
    /// </summary>
    public static int ResolveDesignTopIndex(
        IReadOnlyList<string?>? path,
        string? designName,
        string? rootPartNumber)
    {
        if (path == null || path.Count == 0)
        {
            return -1;
        }

        for (int i = 0; i < path.Count; i++)
        {
            var segment = path[i];
            if (string.IsNullOrEmpty(segment)) continue;
            if ((!string.IsNullOrEmpty(designName) && string.Equals(segment, designName, StringComparison.Ordinal))
                || (!string.IsNullOrEmpty(rootPartNumber) && string.Equals(segment, rootPartNumber, StringComparison.Ordinal)))
            {
                return i + 1;
            }
        }

        for (int i = 0; i < path.Count; i++)
        {
            if (!string.IsNullOrEmpty(path[i]))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Matches a STEP/CAD mesh path against a BOM Creator part node (including meshes named after solid bodies
    /// inside nested sub-assemblies) per ERPNext PR #70462 (<c>design_view.js: get_matcher</c>):
    /// - Anchors on the top-most ancestor at <see cref="ResolveDesignTopIndex"/>.
    /// - Advances strictly through intermediate ancestors when present in the path.
    /// - Matches if any remaining segment (starting at <c>index</c> for a top-level part, or <c>index + 1</c>
    ///   for a child part) matches any of the part's names (part name, part number, or body/mesh aliases).
    /// </summary>
    public static bool DoesDesignPathMatchPart(
        IReadOnlyList<string?>? path,
        BomDesignPartNode part,
        IReadOnlyList<BomDesignPartNode>? ancestors,
        string? designName = null,
        string? rootPartNumber = null)
    {
        if (path == null || path.Count == 0)
        {
            return false;
        }

        var ancestorList = ancestors ?? Array.Empty<BomDesignPartNode>();
        var top = ancestorList.Count > 0 ? ancestorList[0] : part;
        var index = ResolveDesignTopIndex(path, designName, rootPartNumber);
        if (index < 0 || index >= path.Count || !MatchesNodeName(top, path[index]))
        {
            return false;
        }

        for (int a = 1; a < ancestorList.Count; a++)
        {
            var ancestor = ancestorList[a];
            for (int pos = index + 1; pos < path.Count; pos++)
            {
                if (MatchesNodeName(ancestor, path[pos]))
                {
                    index = pos;
                    break;
                }
            }
        }

        var start = ReferenceEquals(top, part) && ancestorList.Count == 0 ? index : index + 1;
        for (int pos = start; pos < path.Count; pos++)
        {
            if (MatchesPartOrAlias(part, path[pos]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesNodeName(BomDesignPartNode node, string? segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return false;
        }

        return (!string.IsNullOrEmpty(node.PartName) && string.Equals(node.PartName, segment, StringComparison.Ordinal))
            || (!string.IsNullOrEmpty(node.PartNumber) && string.Equals(node.PartNumber, segment, StringComparison.Ordinal));
    }

    private static bool MatchesPartOrAlias(BomDesignPartNode part, string? segment)
    {
        if (MatchesNodeName(part, segment))
        {
            return true;
        }

        if (part.Aliases == null || string.IsNullOrEmpty(segment))
        {
            return false;
        }

        for (int i = 0; i < part.Aliases.Count; i++)
        {
            if (string.Equals(part.Aliases[i], segment, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

public sealed record BomDesignPartNode(
    string? PartName,
    string? PartNumber,
    IReadOnlyList<string>? Aliases = null);

public sealed record AssemblyNodeSettingsSnapshot(
    int NodeId,
    string PartName,
    string ItemCode,
    decimal ProcessLossPercentage,
    IReadOnlyList<string> Materials,
    IReadOnlyList<string> SecondaryItems,
    IReadOnlyList<string> Operations);

public sealed record ProcessStageNormalizedOutput(
    int OperationId,
    int SequenceId,
    bool IsParallel,
    string? OutputItemCode,
    decimal BatchOutputQuantity);

public sealed record PartStageOperationInput(
    int OperationId,
    string OperationName,
    string? OutputItemCode = null,
    bool IsParallel = false,
    bool IsSubcontracted = false);

public sealed record BomCreatorSecondaryItemInput(
    int BomNodeId,
    string SecondaryItemType,
    string ItemCode,
    decimal Qty,
    string? Uom = null,
    string ValuationType = "% of Component Cost",
    decimal CostAllocationPer = 0m,
    decimal Cost = 0m,
    decimal ProcessLossPer = 0m);

public sealed record ProcessFormulaInput(
    string FinishedGoodItemCode,
    decimal BatchQty,
    decimal OutputWeightPerUnit,
    string? WeightUom,
    string? RawMaterialWarehouse,
    bool SkipSemiFinishedGoods,
    IReadOnlyList<ProcessFormulaStageInput> Operations,
    IReadOnlyList<ProcessFormulaMaterialInput> Materials,
    IReadOnlyDictionary<string, decimal>? WeightFactorsByItemCode = null);

public sealed record ProcessFormulaStageInput(
    int OperationId,
    string? OperationName,
    string? WorkstationName,
    string? WorkstationWarehouse,
    bool IsPackingMachine,
    decimal YieldPercentage = 100m,
    bool IsParallel = false,
    string? OutputItemCode = null,
    int BomNodeId = 0);

public sealed record ProcessFormulaMaterialInput(
    int OperationId,
    string ItemCode,
    decimal Qty,
    bool IsBalanceItem = false,
    string? Uom = null,
    string? StockUom = null,
    int? FromOperationId = null,
    int BomNodeId = 0);

public sealed record ProcessFormulaStageResult(
    int OperationId,
    int SequenceId,
    bool IsPackingStage,
    decimal InputWeight,
    decimal OutputWeight,
    decimal WeightLoss,
    decimal OutputQty,
    decimal BatchOutputQty);

public sealed record ProcessFormulaResult(
    bool CanCompute,
    decimal BalanceWeight,
    decimal? SolvedBalanceQty,
    decimal ChargedWeight,
    decimal MadeWeight,
    IReadOnlyList<ProcessFormulaStageResult> Stages,
    IReadOnlyList<string> Problems);
