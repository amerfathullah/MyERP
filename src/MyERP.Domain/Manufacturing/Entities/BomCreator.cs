using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Manufacturing;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Manufacturing.Entities;

/// <summary>
/// BOM Creator — a staging tree for building a multi-level Bill of Materials in one pass.
/// Rows reference their parent item via <see cref="BomCreatorItem.FgItemId"/> (the item they are a
/// component of, either the top-level finished good or another expandable row's item). Running
/// <see cref="MyERP.Manufacturing.DomainServices.BomCreatorService.CreateBomsAsync"/> walks the tree
/// bottom-up and creates one Bill of Materials per expandable item, linking sub-assemblies via
/// BomItem.SubBomId.
/// Maps to ERPNext manufacturing/doctype/bom_creator.
/// </summary>
public class BomCreator : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public Guid FinishedGoodItemId { get; set; }
    public decimal Qty { get; set; } = 1;
    public string? Uom { get; set; }

    public bool IsPhantom { get; set; }
    public Guid? RoutingId { get; set; }
    public Guid? DefaultWarehouseId { get; set; }

    /// <summary>Valuation Rate, Last Purchase Rate, or Price List.</summary>
    public string RmCostAsPer { get; set; } = "Valuation Rate";
    public decimal RawMaterialCost { get; set; }
    public string? Remarks { get; set; }

    public BomCreatorStatus Status { get; private set; } = BomCreatorStatus.Draft;
    public string? ErrorLog { get; private set; }

    private readonly List<BomCreatorItem> _items = new();
    public IReadOnlyList<BomCreatorItem> Items => _items.AsReadOnly();

    protected BomCreator() { }

    public BomCreator(Guid id, Guid companyId, Guid finishedGoodItemId, decimal qty, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        FinishedGoodItemId = finishedGoodItemId;
        Qty = qty;
        TenantId = tenantId;
    }

    public void Validate()
    {
        if (!_items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.BomCreatorRequiresItems);
        if (Status != BomCreatorStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.BomCreatorAlreadyProcessed);

        // Check for duplicate items under the same parent (per ERPNext PR #58614)
        // and prevent cycle / self-referencing hierarchy (per ERPNext PR #60625 / commit dbfab05d86)
        var seen = new HashSet<(Guid ItemId, Guid FgItemId)>();
        var parentByItem = _items
            .Where(i => i.IsExpandable)
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.First().FgItemId);

        foreach (var item in _items)
        {
            if (item.ItemId == item.FgItemId || item.ItemId == FinishedGoodItemId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.BomCycleDetected)
                    .WithData("itemId", item.ItemId)
                    .WithData("fgItemId", item.FgItemId)
                    .WithData("detail", $"Item '{item.ItemName}' cannot be used as a raw material of itself or the root finished good.");
            }

            if (!seen.Add((item.ItemId, item.FgItemId)))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("itemId", item.ItemId)
                    .WithData("fgItemId", item.FgItemId)
                    .WithData("detail", $"Item '{item.ItemName}' added multiple times under the same parent.");
            }

            // Walk ancestor chain to detect multi-level cycle
            var visitedAncestors = new HashSet<Guid> { item.ItemId };
            var currentParent = item.FgItemId;
            while (currentParent != Guid.Empty && currentParent != FinishedGoodItemId)
            {
                if (!visitedAncestors.Add(currentParent))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.BomCycleDetected)
                        .WithData("itemId", item.ItemId)
                        .WithData("fgItemId", item.FgItemId)
                        .WithData("detail", $"Cycle detected in BOM Creator hierarchy involving item '{item.ItemName}'.");
                }

                if (!parentByItem.TryGetValue(currentParent, out var nextParent))
                    break;

                currentParent = nextParent;
            }
        }
    }

    public BomCreatorItem AddItem(Guid itemId, string itemName, Guid fgItemId, decimal qty, decimal rate,
        bool isExpandable = false, string? uom = null, decimal conversionFactor = 1m, string stockUom = "Unit")
    {
        var item = new BomCreatorItem(Guid.NewGuid(), Id, itemId, itemName, fgItemId, qty, rate,
            isExpandable, uom, conversionFactor, stockUom);
        _items.Add(item);
        return item;
    }

    public void ClearItems() => _items.Clear();

    public void RecalculateCost()
    {
        // Per ERPNext PR #54090: divide sub-assembly cost by qty to get per-unit rate
        foreach (var item in _items.Where(i => i.IsExpandable))
        {
            var subCost = _items.Where(sub => sub.FgItemId == item.ItemId).Sum(sub => sub.Amount);
            if (item.Qty > 0)
            {
                item.Rate = (subCost / item.Qty) * item.ConversionFactor;
            }
        }
        RawMaterialCost = _items.Where(i => i.FgItemId == FinishedGoodItemId).Sum(i => i.Amount);
    }

    public void MarkCompleted()
    {
        Status = BomCreatorStatus.Completed;
        ErrorLog = null;
    }

    public void MarkFailed(string errorMessage)
    {
        Status = BomCreatorStatus.Failed;
        ErrorLog = errorMessage;
    }

    /// <summary>
    /// Resets stale UOM/conversion factor and BOM carried over from a previous item when a BOM Creator
    /// part row changes its item on save, then snaps to the new item's stock UOM when the row's UOM has
    /// no valid conversion factor, per ERPNext PR #70550 (commit af5d60dea4).
    /// </summary>
    public static BomCreatorPartUomResolution ResolvePartUomAndBomOnSave(
        Guid currentItemId,
        string newItemStockUom,
        string? currentUom,
        decimal currentConversionFactor,
        Guid? currentBomId,
        decimal qty,
        decimal? lookedUpUomConversionFactor,
        BomCreatorSavedPartSnapshot? savedPart = null)
    {
        var conversionFactor = currentConversionFactor;
        var bomId = currentBomId;

        if (savedPart.HasValue && savedPart.Value.ItemId != currentItemId)
        {
            if (string.Equals(currentUom?.Trim(), savedPart.Value.Uom?.Trim(), StringComparison.OrdinalIgnoreCase)
                && conversionFactor == savedPart.Value.ConversionFactor)
            {
                conversionFactor = 0m;
            }

            if (bomId == savedPart.Value.BomId)
            {
                bomId = null;
            }
        }

        var factor = (lookedUpUomConversionFactor ?? 0m) > 0m
            ? lookedUpUomConversionFactor!.Value
            : conversionFactor;

        var effectiveUom = string.IsNullOrWhiteSpace(currentUom) ? null : currentUom.Trim();
        if (string.IsNullOrWhiteSpace(effectiveUom)
            || string.Equals(effectiveUom, newItemStockUom.Trim(), StringComparison.OrdinalIgnoreCase)
            || factor <= 0m)
        {
            effectiveUom = newItemStockUom.Trim();
            factor = 1m;
        }

        return new BomCreatorPartUomResolution(
            Uom: effectiveUom,
            StockUom: newItemStockUom.Trim(),
            ConversionFactor: factor,
            StockQty: qty * factor,
            BomId: bomId);
    }

    /// <summary>
    /// Validates before submit that every intermediate semi-finished good produced by a non-final
    /// operation stage is consumed by at least one operation material or stage input
    /// (ERPNext PR #71349: <c>OperationPlan.validate_semi_finished_goods_are_used</c>).
    /// </summary>
    public static void ValidateSemiFinishedGoodsAreUsed(
        bool producesItemAtEachOperation,
        IReadOnlyList<BomCreatorOperationStage> operations,
        IEnumerable<(Guid ItemId, Guid? OperationId)> materials,
        IEnumerable<Guid>? stageInputItemIds = null)
    {
        if (!producesItemAtEachOperation || operations == null || operations.Count <= 1)
            return;

        var used = new HashSet<Guid>();
        if (materials != null)
        {
            foreach (var mat in materials)
            {
                if (mat.OperationId.HasValue && mat.OperationId.Value != Guid.Empty && mat.ItemId != Guid.Empty)
                {
                    used.Add(mat.ItemId);
                }
            }
        }

        if (stageInputItemIds != null)
        {
            foreach (var inputId in stageInputItemIds)
            {
                if (inputId != Guid.Empty)
                    used.Add(inputId);
            }
        }

        var problems = new List<string>();
        // Every non-final operation stage's semi-finished output must be consumed by a later operation.
        for (int i = 0; i < operations.Count - 1; i++)
        {
            var stage = operations[i];
            if (stage.OutputItemId.HasValue
                && stage.OutputItemId.Value != Guid.Empty
                && !used.Contains(stage.OutputItemId.Value))
            {
                var outputLabel = string.IsNullOrWhiteSpace(stage.OutputItemCode)
                    ? stage.OutputItemId.Value.ToString()
                    : stage.OutputItemCode;
                problems.Add(
                    $"The operation {stage.OperationName} makes {outputLabel}, but no later operation uses it. Add {outputLabel} as a material to at least one operation after {stage.OperationName}, or clear its Semi-finished Good.");
            }
        }

        if (problems.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", string.Join(" ", problems));
        }
    }
}

public sealed record BomCreatorOperationStage(
    string OperationName,
    Guid? OutputItemId,
    string? OutputItemCode = null);

public readonly record struct BomCreatorSavedPartSnapshot(
    Guid ItemId,
    string? Uom,
    decimal ConversionFactor,
    Guid? BomId);

public readonly record struct BomCreatorPartUomResolution(
    string Uom,
    string StockUom,
    decimal ConversionFactor,
    decimal StockQty,
    Guid? BomId);

/// <summary>
/// A single row of a BOM Creator's staging tree. <see cref="FgItemId"/> points at the item this
/// row is a component of (top-level finished good, or another row's ItemId when nested).
/// </summary>
public class BomCreatorItem : Entity<Guid>
{
    public Guid BomCreatorId { get; set; }

    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;

    /// <summary>The item (top-level FG or another row's ItemId) this row is a component of.</summary>
    public Guid FgItemId { get; set; }

    /// <summary>When true, this item gets its own generated BOM (a sub-assembly) instead of being a plain raw material.</summary>
    public bool IsExpandable { get; set; }

    public decimal Qty { get; set; } = 1;
    public decimal Rate { get; set; }
    public decimal Amount => Qty * Rate;
    public string? Uom { get; set; }
    public decimal ConversionFactor { get; set; } = 1m;
    public string StockUom { get; set; } = "Unit";

    public Guid? OperationId { get; set; }
    public bool IsSubcontracted { get; set; }
    public bool IsPhantomItem { get; set; }
    public bool SourcedBySupplier { get; set; }
    public string? Instruction { get; set; }

    /// <summary>Set once this row's BOM has been generated (only meaningful when IsExpandable).</summary>
    public bool BomCreated { get; set; }

    protected BomCreatorItem() { }

    public BomCreatorItem(Guid id, Guid bomCreatorId, Guid itemId, string itemName, Guid fgItemId,
        decimal qty, decimal rate, bool isExpandable, string? uom, decimal conversionFactor, string stockUom) : base(id)
    {
        BomCreatorId = bomCreatorId;
        ItemId = itemId;
        ItemName = itemName;
        FgItemId = fgItemId;
        Qty = qty;
        Rate = rate;
        IsExpandable = isExpandable;
        Uom = uom;
        ConversionFactor = conversionFactor;
        StockUom = stockUom;
    }

    public override object[] GetKeys() => new object[] { Id };
}
