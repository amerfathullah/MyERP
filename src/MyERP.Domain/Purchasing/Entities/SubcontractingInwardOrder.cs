using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Purchasing.Entities;

/// <summary>
/// Subcontracting Inward Order (SCIO) — tracks receipt of subcontracted finished goods.
/// Created from Sales Order when items are subcontracted.
/// Blocks SO item updates while SCIO exists. SO close cascades to SCIO.
/// Maps to ERPNext subcontracting/doctype/subcontracting_inward_order.
/// </summary>
public class SubcontractingInwardOrder : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string OrderNumber { get; set; } = null!;
    public DateTime OrderDate { get; set; }

    public Guid SupplierId { get; set; }

    /// <summary>Linked Sales Order (SO close cascades to SCIO).</summary>
    public Guid? SalesOrderId { get; set; }

    /// <summary>Linked Subcontracting Order for RM supply tracking.</summary>
    public Guid? SubcontractingOrderId { get; set; }

    public string CurrencyCode { get; set; } = "MYR";
    public decimal ExchangeRate { get; set; } = 1;

    public decimal NetTotal { get; set; }
    public decimal GrandTotal { get; set; }

    public SubcontractingInwardOrderStatus Status { get; private set; } = SubcontractingInwardOrderStatus.Draft;

    /// <summary>Percentage received (Min across items).</summary>
    public decimal PerReceived { get; set; }

    /// <summary>Percentage billed (Min across items).</summary>
    public decimal PerBilled { get; set; }

    public string? Notes { get; set; }

    public ICollection<SubcontractingInwardOrderItem> Items { get; private set; } = new List<SubcontractingInwardOrderItem>();

    protected SubcontractingInwardOrder() { }

    public SubcontractingInwardOrder(Guid id, Guid companyId, string orderNumber, DateTime orderDate,
        Guid supplierId, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        SupplierId = Check.NotDefaultOrNull<Guid>(supplierId, nameof(supplierId));
        OrderNumber = orderNumber;
        OrderDate = orderDate;
        TenantId = tenantId;
    }

    public void AddItem(SubcontractingInwardOrderItem item)
    {
        if (Status != SubcontractingInwardOrderStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Items.Add(item);
        RecalculateTotals();
    }

    public void Submit()
    {
        if (Status != SubcontractingInwardOrderStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        Status = SubcontractingInwardOrderStatus.Open;
    }

    public void UpdateReceivedStatus(decimal additionalReceivedQty = 0m)
    {
        if (!Items.Any()) return;
        // Per ERPNext commit ecb392f40b: count only usable qty up to required qty per line so excess on one item cannot inflate % received.
        // Per ERPNext commit cf5585b7f5: additional material rows (Quantity == 0) do not dilute required % received,
        // and receiving only additional material transitions status from Open to PartiallyReceived (Ongoing).
        var requiredItems = Items.Where(i => i.Quantity > 0).ToList();
        PerReceived = requiredItems.Count > 0
            ? Math.Round(
                requiredItems.Min(i => (Math.Min(i.ReceivedQty, i.Quantity) / i.Quantity) * 100m),
                2)
            : 0m;
        var totalReceived = Items.Sum(i => i.ReceivedQty) + additionalReceivedQty;
        if (requiredItems.Count > 0 && PerReceived >= 100m)
            Status = SubcontractingInwardOrderStatus.Completed;
        else if (totalReceived > 0m)
            Status = SubcontractingInwardOrderStatus.PartiallyReceived;
    }

    /// <summary>
    /// Resolves the ERPNext Subcontracting Inward Order lifecycle status from fulfillment percentages
    /// per ERPNext PR #68211 (commit 0187676e69): uses <c>&gt;= 100</c> (not <c>== 100</c>) for
    /// <paramref name="perReturned"/>, <paramref name="perDelivered"/>, and <paramref name="perProduced"/>
    /// so overproduction and over-delivery past 100% still advance the order status.
    /// </summary>
    public static string ResolveInwardOrderFulfillmentStatus(
        bool isSubmitted,
        string? currentStatus,
        decimal perReturned,
        decimal perDelivered,
        decimal perProduced,
        decimal perRawMaterialReceived)
    {
        if (!isSubmitted)
            return currentStatus ?? "Draft";

        if (string.Equals(currentStatus, "Draft", StringComparison.OrdinalIgnoreCase))
            return "Open";
        if (perReturned >= 100m)
            return "Returned";
        if (perDelivered >= 100m)
            return "Delivered";
        if (perProduced >= 100m)
            return "Produced";
        if (perRawMaterialReceived > 0m)
            return "Ongoing";

        return "Open";
    }

    /// <summary>
    /// Proposes pending customer-provided material quantities to receive.
    /// Per ERPNext commit c31b8c9de6: keeps fully received customer-provided materials at 0 qty
    /// instead of skipping them, while still excluding rows with no required quantity.
    /// </summary>
    public IReadOnlyList<(Guid ItemId, Guid OrderItemId, decimal ProposedQty, Guid? WarehouseId)> GetProposedMaterialFromCustomerItems()
    {
        var proposals = new List<(Guid ItemId, Guid OrderItemId, decimal ProposedQty, Guid? WarehouseId)>();
        foreach (var item in Items)
        {
            if (item.Quantity <= 0m)
                continue;

            var proposedQty = Math.Max(0m, Math.Round(item.Quantity - item.ReceivedQty, 4));
            proposals.Add((item.ItemId, item.Id, proposedQty, item.WarehouseId));
        }
        return proposals;
    }

    public void UpdateBilledStatus()
    {
        if (!Items.Any()) return;
        PerBilled = Items.Min(i => i.Quantity > 0 ? (i.BilledQty / i.Quantity) * 100m : 0);
    }

    public void Close()
    {
        if (Status == SubcontractingInwardOrderStatus.Draft ||
            Status == SubcontractingInwardOrderStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = SubcontractingInwardOrderStatus.Closed;
    }

    public void Reopen()
    {
        if (Status != SubcontractingInwardOrderStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only closed Subcontracting Inward Orders can be reopened.");
        }

        UpdateReceivedStatus();
        if (Status == SubcontractingInwardOrderStatus.Closed)
        {
            Status = SubcontractingInwardOrderStatus.Open;
        }
    }

    public void Cancel()
    {
        if (Status == SubcontractingInwardOrderStatus.Draft ||
            Status == SubcontractingInwardOrderStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = SubcontractingInwardOrderStatus.Cancelled;
    }

    private void RecalculateTotals()
    {
        NetTotal = Items.Sum(i => i.Amount);
        GrandTotal = NetTotal;
    }

    /// <summary>Max producible quantity for a given FG item based on available RM.</summary>
    public decimal GetMaxProducibleQty(Guid itemId)
    {
        var item = Items.FirstOrDefault(i => i.ItemId == itemId);
        return item?.Quantity ?? 0;
    }

    /// <summary>
    /// Refreshes each item row's <see cref="SubcontractingInwardOrderItem.SubcontractingConversionFactor"/>
    /// from its linked Sales Order Item (<c>StockQty / FgItemQty</c>) whenever both quantities are non-zero,
    /// preserving the existing ratio when the Sales Order row quantity is zero
    /// per ERPNext commits 76c448206a and a36fc2fd7a (<c>set_subcontracting_conversion_factor</c>).
    /// </summary>
    public void SyncSubcontractingConversionFactorsFromSalesOrder(
        IReadOnlyDictionary<Guid, (decimal StockQty, decimal FgItemQty)> salesOrderItemsById)
    {
        if (salesOrderItemsById == null)
        {
            return;
        }

        foreach (var item in Items)
        {
            if (item.SalesOrderItemId.HasValue &&
                salesOrderItemsById.TryGetValue(item.SalesOrderItemId.Value, out var soItem) &&
                soItem.StockQty != 0m &&
                soItem.FgItemQty != 0m)
            {
                item.SubcontractingConversionFactor = soItem.StockQty / soItem.FgItemQty;
            }
        }
    }

    /// <summary>
    /// Recounts <c>ReturnedQty</c> on submitted Subcontracting Inward Order received customer-material rows
    /// from the sum of submitted <c>Return Raw Material to Customer</c> Stock Entry detail <c>TransferQty</c> rows
    /// per ERPNext PR #68801 (<c>recalculate_returned_qty_of_customer_material_returned_in_parts.py</c>):
    /// repairs both undercounted split returns and negative/stale balances left after cancelling returns,
    /// returning only rows whose rounded recounted quantity differs from the stored <c>ReturnedQty</c>.
    /// </summary>
    public static IReadOnlyList<(Guid ReceivedItemId, Guid OrderId, decimal RecountedReturnedQty)> RecountReturnedQtyFromSplitReturns(
        IEnumerable<(Guid ReceivedItemId, Guid OrderId, bool IsSubmitted, decimal StoredReturnedQty)>? receivedItems,
        IEnumerable<(Guid ScioDetailId, Guid OrderId, bool IsSubmitted, string Purpose, decimal TransferQty)>? stockEntryReturnRows,
        int precision = 4)
    {
        if (receivedItems == null)
        {
            return Array.Empty<(Guid, Guid, decimal)>();
        }

        var summedByKey = new Dictionary<(Guid ScioDetailId, Guid OrderId), decimal>();
        if (stockEntryReturnRows != null)
        {
            foreach (var row in stockEntryReturnRows)
            {
                if (!row.IsSubmitted
                    || !string.Equals(row.Purpose, "Return Raw Material to Customer", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var key = (row.ScioDetailId, row.OrderId);
                summedByKey[key] = summedByKey.GetValueOrDefault(key, 0m) + row.TransferQty;
            }
        }

        var drifted = new List<(Guid ReceivedItemId, Guid OrderId, decimal RecountedReturnedQty)>();
        foreach (var item in receivedItems)
        {
            if (!item.IsSubmitted)
            {
                continue;
            }

            var expected = Math.Round(
                summedByKey.GetValueOrDefault((item.ReceivedItemId, item.OrderId), 0m),
                precision,
                MidpointRounding.AwayFromZero);
            var stored = Math.Round(item.StoredReturnedQty, precision, MidpointRounding.AwayFromZero);

            if (expected != stored)
            {
                drifted.Add((item.ReceivedItemId, item.OrderId, expected));
            }
        }

        return drifted;
    }

    /// <summary>
    /// Proposes customer-provided raw material quantities to receive on a Subcontracting Inward Order
    /// per ERPNext PR #68142 (<c>subcontracting_inward_order.py: make_rm_stock_entry_inward</c>):
    /// - Skips rows with <c>RequiredQty &lt;= 0</c> or <c>!IsCustomerProvidedItem</c>.
    /// - Computes <c>max(Round(RequiredQty - ReceivedQty + ReturnedQty + QtyConsumedPerUnit * ProcessLossQty, precision), 0)</c>.
    /// - Emits fully received customer-provided rows with <c>ProposedQty = 0</c> instead of skipping them.
    /// </summary>
    public static IReadOnlyList<(Guid ScioDetailId, Guid RmItemId, decimal ProposedQty, Guid? WarehouseId)>
        ProposeCustomerProvidedMaterialReceiptQuantities(
            IEnumerable<(Guid ScioDetailId, Guid RmItemId, bool IsCustomerProvidedItem, decimal RequiredQty, decimal ReceivedQty, decimal ReturnedQty, decimal QtyConsumedPerUnit, decimal ProcessLossQty, Guid? WarehouseId)>? rmItems,
            int precision = 4)
    {
        var proposals = new List<(Guid, Guid, decimal, Guid?)>();
        if (rmItems == null)
        {
            return proposals;
        }

        foreach (var rm in rmItems)
        {
            if (rm.RequiredQty <= 0m || !rm.IsCustomerProvidedItem)
            {
                continue;
            }

            var qty = Math.Round(
                rm.RequiredQty - rm.ReceivedQty + rm.ReturnedQty + (rm.QtyConsumedPerUnit * rm.ProcessLossQty),
                precision,
                MidpointRounding.AwayFromZero);

            proposals.Add((rm.ScioDetailId, rm.RmItemId, Math.Max(qty, 0m), rm.WarehouseId));
        }

        return proposals;
    }

    /// <summary>
    /// Merges repeated customer-provided raw material BOM rows for the same finished-good row into a single
    /// Subcontracting Inward Order received-material row by summing <c>RequiredQty</c>
    /// per ERPNext PR #71967 (<c>SubcontractingController.create_raw_materials_supplied</c>).
    /// </summary>
    public static IReadOnlyList<(Guid FgItemRowId, Guid RmItemId, decimal RequiredQty)> MergeRepeatedInwardRawMaterialRows(
        IEnumerable<(Guid FgItemRowId, Guid RmItemId, decimal RequiredQty)>? bomMaterialRows,
        int precision = 4)
    {
        var merged = new List<(Guid FgItemRowId, Guid RmItemId, decimal RequiredQty)>();
        var indexByKey = new Dictionary<(Guid FgItemRowId, Guid RmItemId), int>();

        foreach (var row in bomMaterialRows ?? Enumerable.Empty<(Guid, Guid, decimal)>())
        {
            var key = (row.FgItemRowId, row.RmItemId);
            if (indexByKey.TryGetValue(key, out var existingIdx))
            {
                var current = merged[existingIdx];
                merged[existingIdx] = (
                    current.FgItemRowId,
                    current.RmItemId,
                    Math.Round(current.RequiredQty + row.RequiredQty, precision, MidpointRounding.AwayFromZero));
            }
            else
            {
                indexByKey[key] = merged.Count;
                merged.Add((row.FgItemRowId, row.RmItemId, Math.Round(row.RequiredQty, precision, MidpointRounding.AwayFromZero)));
            }
        }

        return merged;
    }

    /// <summary>
    /// Proposes customer-provided raw material quantities to receive on a Subcontracting Inward Order using
    /// each merged row's proportional requirement per finished good stock unit
    /// (<c>lossQty = rm.RequiredQty * fgProcessLossQty / (fgQty * fgConversionFactor)</c>)
    /// per ERPNext PR #71967 (<c>subcontracting_inward_order.py: make_rm_stock_entry_inward</c>).
    /// Works accurately even when the same material appeared on multiple BOM rows and was merged into one received row.
    /// </summary>
    public static IReadOnlyList<(Guid ScioDetailId, Guid RmItemId, decimal ProposedQty, Guid? WarehouseId)>
        ProposeCustomerProvidedMaterialReceiptQuantitiesProportional(
            IEnumerable<(Guid ScioDetailId, Guid RmItemId, bool IsCustomerProvidedItem, decimal RequiredQty, decimal ReceivedQty, decimal ReturnedQty, decimal FgQty, decimal FgConversionFactor, decimal FgProcessLossQty, Guid? WarehouseId)>? rmItems,
            int precision = 4)
    {
        var proposals = new List<(Guid, Guid, decimal, Guid?)>();
        if (rmItems == null)
        {
            return proposals;
        }

        foreach (var rm in rmItems)
        {
            if (rm.RequiredQty <= 0m || !rm.IsCustomerProvidedItem)
            {
                continue;
            }

            var fgStockQty = rm.FgQty * (rm.FgConversionFactor > 0m ? rm.FgConversionFactor : 1m);
            var lossQty = fgStockQty > 0m
                ? (rm.RequiredQty * rm.FgProcessLossQty / fgStockQty)
                : 0m;

            var qty = Math.Round(
                rm.RequiredQty - rm.ReceivedQty + rm.ReturnedQty + lossQty,
                precision,
                MidpointRounding.AwayFromZero);

            proposals.Add((rm.ScioDetailId, rm.RmItemId, Math.Max(qty, 0m), rm.WarehouseId));
        }

        return proposals;
    }

    /// <summary>
    /// Validates that no two Subcontracting Inward Order item rows link to the same
    /// <c>SalesOrderItemId</c> per ERPNext PR #67507 (<c>subcontracting_inward_order.py: validate_with_previous_doc</c>).
    /// </summary>
    public static void ValidateUniqueSalesOrderItemLinks(
        IEnumerable<(int RowIdx, string ItemCode, Guid? SalesOrderItemId)>? items)
    {
        if (items == null)
        {
            return;
        }

        var seen = new HashSet<Guid>();
        foreach (var item in items)
        {
            if (!item.SalesOrderItemId.HasValue || item.SalesOrderItemId.Value == Guid.Empty)
            {
                continue;
            }

            if (!seen.Add(item.SalesOrderItemId.Value))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", item.RowIdx)
                    .WithData("itemCode", item.ItemCode)
                    .WithData("salesOrderItemId", item.SalesOrderItemId.Value)
                    .WithData("detail", $"Row {item.RowIdx}: Item {item.ItemCode} references a duplicate Sales Order Item row.");
            }
        }
    }

    /// <summary>
    /// Computes <c>% Raw Material Received</c> and ongoing flag for a Subcontracting Inward Order
    /// per ERPNext PR #67506 (<c>subcontracting_inward_order.py: update_status</c>):
    /// - Caps each customer-provided row's usable received qty at <c>min(ReceivedQty, RequiredQty)</c>
    ///   so excess receipt on one material cannot inflate overall <c>% Raw Material Received</c>.
    /// - Uses <c>TotalReceived &gt; 0</c> (not <c>PerRawMaterialReceived &gt; 0</c>) to determine
    ///   whether material receipt has started (<c>HasReceivedMaterial</c> -&gt; <c>Ongoing</c>).
    /// </summary>
    public static (decimal PerRawMaterialReceived, decimal TotalReceived, bool HasReceivedMaterial)
        CalculateCustomerMaterialReceiptProgress(
            IEnumerable<(bool IsCustomerProvidedItem, decimal RequiredQty, decimal ReceivedQty)>? receivedItems)
    {
        if (receivedItems == null)
        {
            return (0m, 0m, false);
        }

        decimal totalRequired = 0m;
        decimal totalReceived = 0m;
        decimal totalUsable = 0m;

        foreach (var rm in receivedItems)
        {
            if (!rm.IsCustomerProvidedItem)
            {
                continue;
            }

            totalRequired += rm.RequiredQty;
            totalReceived += rm.ReceivedQty;
            totalUsable += Math.Min(rm.ReceivedQty, rm.RequiredQty);
        }

        var perReceived = totalRequired > 0m
            ? Math.Round(totalUsable / totalRequired * 100m, 2, MidpointRounding.AwayFromZero)
            : 0m;

        return (perReceived, totalReceived, totalReceived > 0m);
    }

    /// <summary>
    /// Validates the <c>parent</c> filter and enforces <c>Subcontracting Inward Order</c> read permission
    /// in <c>get_fg_reference_names</c> per ERPNext PR #65794 (<c>subcontracting_inward_controller.py</c>):
    /// returns <c>null</c> (empty result) when <paramref name="parentFilter"/> is missing or non-string
    /// (blocking operator filters such as <c>["like", "%"]</c>), and throws when read permission is absent.
    /// </summary>
    public static string? ResolveFgReferenceNamesParentAccess(
        object? parentFilter,
        bool hasInwardOrderReadPermission)
    {
        if (parentFilter is not string parent || string.IsNullOrWhiteSpace(parent))
        {
            return null;
        }

        if (!hasInwardOrderReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("parent", parent)
                .WithData("detail", $"Not permitted to read Subcontracting Inward Order {parent}.");
        }

        return parent;
    }

    /// <summary>
    /// Blocks cancelling a Manufacturing Stock Entry linked to a Subcontracting Inward Order
    /// when its Finished Good Stock Reservation Entry already has delivered quantity (&gt; 0)
    /// per ERPNext PR #70001 (<c>SubcontractingInwardController.validate_finished_good_reservation_not_delivered</c>).
    /// </summary>
    public static void ValidateManufactureCancelNotDelivered(
        bool hasSubcontractingInwardOrder,
        string? stockEntryPurpose,
        bool hasDeliveredFinishedGoodReservation,
        string? inwardOrderNumber = null)
    {
        if (hasSubcontractingInwardOrder
            && string.Equals(stockEntryPurpose, "Manufacture", StringComparison.OrdinalIgnoreCase)
            && hasDeliveredFinishedGoodReservation)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("inwardOrder", inwardOrderNumber ?? string.Empty)
                .WithData("detail",
                    $"Cannot cancel this Manufacturing Stock Entry as its Finished Good is already delivered against {inwardOrderNumber}. Cancel that Subcontracting Delivery first.");
        }
    }

    /// <summary>
    /// Computes the producible Finished Good Work Order quantity from unconsumed received customer
    /// material per ERPNext PR #71948 (<c>SubcontractingInwardOrder.make_work_order</c>):
    /// computes <c>Round((receivedQty - returnedQty - workOrderQty) * fgOrderQty / requiredQty, precision)</c>
    /// without pre-rounding <c>requiredQty / fgOrderQty</c>, avoiding precision truncation or
    /// divide-by-zero when per-unit raw material requirement is below qty precision (e.g. 1.5 kg per 1000 FG).
    /// </summary>
    public static decimal CalculateProducibleWorkOrderQtyFromReceivedMaterial(
        decimal fgOrderQty,
        decimal receivedQty,
        decimal returnedQty,
        decimal workOrderQty,
        decimal requiredQty,
        int precision = 4)
    {
        if (requiredQty <= 0m || fgOrderQty <= 0m)
        {
            return 0m;
        }

        var availableRm = receivedQty - returnedQty - workOrderQty;
        if (availableRm <= 0m)
        {
            return 0m;
        }

        return Math.Round(availableRm * fgOrderQty / requiredQty, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Aggregates own (non-customer-provided) raw material consumption across multiple warehouses onto
    /// the Subcontracting Inward Order's BOM row (<c>WarehouseId == null</c>) whenever those warehouses
    /// have no dedicated additional-item row per ERPNext PR #72245
    /// (<c>subcontracting_inward_controller.py</c>), preventing duplicate additional-item rows and
    /// double-billing when BOM material is consumed from several warehouses.
    /// </summary>
    public static (Dictionary<Guid, decimal> UpdatedConsumedQtyByRowId, List<(Guid RmItemId, Guid WarehouseId, decimal Qty)> NewAdditionalItems)
        AllocateOwnMaterialConsumptionAcrossWarehouses(
            IReadOnlyList<ScioReceivedMaterialRowSnapshot> existingRows,
            IReadOnlyDictionary<(Guid RmItemId, Guid WarehouseId), decimal> consumedByItemWarehouse,
            int precision = 4)
    {
        var ownWarehouseRows = new HashSet<(Guid RmItemId, Guid WarehouseId)>(
            existingRows.Where(r => r.WarehouseId.HasValue).Select(r => (r.RmItemId, r.WarehouseId!.Value)));
        var usedItemWh = new HashSet<(Guid RmItemId, Guid WarehouseId)>();
        var updates = new Dictionary<Guid, decimal>();

        foreach (var row in existingRows)
        {
            decimal consumed;
            if (row.WarehouseId.HasValue)
            {
                var key = (row.RmItemId, row.WarehouseId.Value);
                consumed = consumedByItemWarehouse.TryGetValue(key, out var c) ? c : 0m;
            }
            else
            {
                var keys = consumedByItemWarehouse.Keys
                    .Where(k => k.RmItemId == row.RmItemId && !ownWarehouseRows.Contains(k) && !usedItemWh.Contains(k))
                    .ToList();
                foreach (var k in keys)
                {
                    usedItemWh.Add(k);
                }

                consumed = keys.Sum(k => consumedByItemWarehouse[k]);
            }

            updates[row.RowId] = Math.Round(row.ConsumedQty + consumed, precision, MidpointRounding.AwayFromZero);
        }

        var accounted = new HashSet<(Guid RmItemId, Guid WarehouseId)>(ownWarehouseRows);
        accounted.UnionWith(usedItemWh);

        var newAdditional = consumedByItemWarehouse
            .Where(kv => kv.Value > 0m && !accounted.Contains(kv.Key))
            .Select(kv => (kv.Key.RmItemId, kv.Key.WarehouseId, Math.Round(kv.Value, precision, MidpointRounding.AwayFromZero)))
            .ToList();

        return (updates, newAdditional);
    }

    /// <summary>
    /// Validates cancelling a Manufacturing Stock Entry against own (non-customer-provided) raw
    /// material billing per ERPNext PR #72245 (<c>subcontracting_inward_controller.py</c>):
    /// falls back from <c>(RmItemId, WarehouseId)</c> to the BOM row <c>(RmItemId, null)</c> and
    /// compares <c>BilledQty - ReturnedQty</c> against <c>max(RequiredQty, ConsumedQty - cancellingQty)</c>.
    /// </summary>
    public static void ValidateCancelOwnMaterialConsumption(
        IReadOnlyList<ScioReceivedMaterialRowSnapshot> ownRows,
        IReadOnlyList<(int RowIdx, Guid RmItemId, string ItemCode, Guid? SourceWarehouseId, decimal TransferQty)> cancellingItems,
        int precision = 4)
    {
        var rowMap = ownRows.ToDictionary(
            r => (r.RmItemId, r.IsAdditionalItem ? r.WarehouseId : (Guid?)null),
            r => r);

        var cancellingByKey = new Dictionary<(Guid RmItemId, Guid? WarehouseId), decimal>();
        foreach (var item in cancellingItems)
        {
            var key = (item.RmItemId, item.SourceWarehouseId);
            if (!rowMap.ContainsKey(key))
            {
                key = (item.RmItemId, null);
            }

            cancellingByKey[key] = cancellingByKey.GetValueOrDefault(key, 0m) + item.TransferQty;
            if (rowMap.TryGetValue(key, out var scioRow))
            {
                var netBilled = Math.Round(scioRow.BilledQty - scioRow.ReturnedQty, precision, MidpointRounding.AwayFromZero);
                var remainingBillable = Math.Round(
                    Math.Max(scioRow.RequiredQty, scioRow.ConsumedQty - cancellingByKey[key]),
                    precision,
                    MidpointRounding.AwayFromZero);

                if (netBilled > remainingBillable)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("rowIdx", item.RowIdx)
                        .WithData("itemCode", item.ItemCode)
                        .WithData("detail",
                            $"Row #{item.RowIdx}: Cannot cancel this Manufacturing Stock Entry as billed quantity of Item {item.ItemCode} cannot be greater than consumed quantity.");
                }
            }
        }
    }

    /// <summary>
    /// Builds pending Material-from-Customer Stock Entry rows for a Subcontracting Inward Order
    /// per ERPNext PR #67505 (<c>subcontracting_inward_order.py: make_rm_stock_entry</c>):
    /// computes <c>Round(RequiredQty - ReceivedQty + ReturnedQty + QtyConsumedPerUnit * ProcessLossQty, precision)</c>
    /// and skips non-customer-provided, zero-required, or already fully received rows (<c>qty &lt;= 0</c>).
    /// </summary>
    public static List<ScioPendingCustomerMaterialRow> BuildPendingCustomerProvidedMaterialRows(
        IEnumerable<ScioCustomerMaterialInput>? rows,
        int precision = 4)
    {
        var result = new List<ScioPendingCustomerMaterialRow>();
        if (rows == null)
        {
            return result;
        }

        foreach (var row in rows)
        {
            if (!row.IsCustomerProvidedItem || row.RequiredQty <= 0m)
            {
                continue;
            }

            var pendingQty = Math.Round(
                row.RequiredQty - row.ReceivedQty + row.ReturnedQty + (row.QtyConsumedPerUnit * row.ProcessLossQty),
                precision,
                MidpointRounding.AwayFromZero);

            if (pendingQty <= 0m)
            {
                continue;
            }

            result.Add(new ScioPendingCustomerMaterialRow(
                row.RowId,
                row.RmItemId,
                pendingQty,
                row.TargetWarehouseId,
                row.StockUom));
        }

        return result;
    }
}

public readonly record struct ScioCustomerMaterialInput(
    Guid RowId,
    Guid RmItemId,
    bool IsCustomerProvidedItem,
    decimal RequiredQty,
    decimal ReceivedQty,
    decimal ReturnedQty = 0m,
    decimal QtyConsumedPerUnit = 0m,
    decimal ProcessLossQty = 0m,
    Guid? TargetWarehouseId = null,
    string? StockUom = null);

public readonly record struct ScioPendingCustomerMaterialRow(
    Guid RowId,
    Guid RmItemId,
    decimal PendingQty,
    Guid? TargetWarehouseId,
    string? StockUom);

public readonly record struct ScioReceivedMaterialRowSnapshot(
    Guid RowId,
    Guid RmItemId,
    Guid? WarehouseId,
    bool IsAdditionalItem,
    decimal RequiredQty,
    decimal ConsumedQty,
    decimal BilledQty = 0m,
    decimal ReturnedQty = 0m);

/// <summary>FG item expected from subcontracting.</summary>
public class SubcontractingInwardOrderItem : FullAuditedEntity<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid SubcontractingInwardOrderId { get; set; }
    public Guid ItemId { get; set; }

    /// <summary>Linked Sales Order Item ID (ERPNext sales_order_item).</summary>
    public Guid? SalesOrderItemId { get; set; }

    /// <summary>Ratio of Sales Order Item stock_qty to fg_item_qty (ERPNext subcontracting_conversion_factor, commit 76c448206a).</summary>
    public decimal SubcontractingConversionFactor { get; set; } = 1m;

    /// <summary>BOM used for manufacturing this item.</summary>
    public Guid? BomId { get; set; }

    public decimal Quantity { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount => Quantity * Rate;

    /// <summary>Qty received so far.</summary>
    public decimal ReceivedQty { get; set; }

    /// <summary>Qty billed so far.</summary>
    public decimal BilledQty { get; set; }

    /// <summary>Pending receipt qty.</summary>
    public decimal PendingReceiptQty => Math.Max(0, Quantity - ReceivedQty);

    /// <summary>Target warehouse for received goods.</summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>Service cost per unit from subcontractor.</summary>
    public decimal ServiceCostPerQty { get; set; }

    protected SubcontractingInwardOrderItem() { }

    public SubcontractingInwardOrderItem(Guid id, Guid subcontractingInwardOrderId, Guid itemId,
        decimal quantity, decimal rate, Guid? tenantId = null)
        : base(id)
    {
        SubcontractingInwardOrderId = subcontractingInwardOrderId;
        ItemId = itemId;
        Quantity = quantity;
        Rate = rate;
        TenantId = tenantId;
    }
}
