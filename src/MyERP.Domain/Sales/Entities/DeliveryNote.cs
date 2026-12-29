using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Accounting.DomainServices;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Sales.Entities;

/// <summary>
/// Delivery Note — records goods dispatched to customer.
/// Maps to ERPNext stock/doctype/delivery_note.
/// Links to Sales Order and subsequently to Sales Invoice.
/// </summary>
public class DeliveryNote : FullAuditedAggregateRoot<Guid>, IMultiTenant, IAccountableDocument, IAmendable
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }
    public Guid? BranchId { get; set; }

    public string DeliveryNumber { get; set; } = null!;
    public DateTime PostingDate { get; set; }

    public Guid CustomerId { get; set; }

    /// <summary>Reference to Sales Order this delivery fulfills.</summary>
    public Guid? SalesOrderId { get; set; }

    /// <summary>Reference to Pick List this delivery fulfills.</summary>
    public Guid? PickListId { get; set; }

    /// <summary>Target warehouse from which goods are dispatched.</summary>
    public Guid WarehouseId { get; set; }

    /// <summary>Shipping address (free text or link).</summary>
    public string? ShippingAddress { get; set; }

    /// <summary>Billing address (auto-resolved from SO or Customer).</summary>
    public Guid? BillingAddressId { get; set; }

    /// <summary>Shipping address reference (auto-resolved from SO or Customer).</summary>
    public Guid? ShippingAddressId { get; set; }

    /// <summary>Billing contact person (Contact ID).</summary>
    public Guid? ContactPersonId { get; set; }

    /// <summary>Shipping contact person (Contact ID) per ERPNext PR #58159.</summary>
    public Guid? ShippingContactPersonId { get; set; }

    /// <summary>Transporter name or reference.</summary>
    public string? Transporter { get; set; }

    /// <summary>LR (Lorry Receipt) or tracking number.</summary>
    public string? TrackingNumber { get; set; }

    public string CurrencyCode { get; set; } = "MYR";
    public decimal NetTotal { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal GrandTotal { get; set; }

    /// <summary>Whether this is a return delivery (reversal).</summary>
    public bool IsReturn { get; set; }

    /// <summary>If IsReturn, reference to the original delivery note.</summary>
    public Guid? ReturnAgainstId { get; set; }

    public string? Notes { get; set; }

    // Amendment support
    public Guid? AmendedFromId { get; set; }
    public int AmendmentIndex { get; set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    /// <summary>Exchange rate for multi-currency deliveries (transaction → company currency).</summary>
    public decimal ExchangeRate { get; set; } = 1m;

    // IAccountableDocument
    string IAccountableDocument.DocumentType => "DeliveryNote";
    Guid? IAccountableDocument.CustomerId => CustomerId;
    Guid? IAccountableDocument.SupplierId => null;

    /// <summary>
    /// Total stock cost at valuation rate (for COGS GL posting).
    /// Calculated during submit as SUM(item.StockQty × item.ValuationRate).
    /// Per ERPNext: GL entry uses actual stock cost, NOT selling price. Negative on a return.
    /// </summary>
    public decimal StockCostTotal { get; set; }
    decimal IAccountableDocument.StockCostTotal => StockCostTotal;

    private readonly List<DeliveryNoteItem> _items = new();
    /// <summary>Rows in document order (Idx), since the database gives no ordering guarantee.</summary>
    public IReadOnlyList<DeliveryNoteItem> Items => _items.OrderBy(i => i.Idx).ThenBy(i => i.CreationTime).ToList();

    /// <summary>
    /// Billing completion percentage (0-100).
    /// Uses weighted sum-of-min formula per ERPNext StatusUpdater / StockController (PR #58869, PR #58953).
    /// Excludes closed rows (settled by close, per ERPNext PR #57596).
    /// Preserves original basis when 100% returned.
    /// </summary>
    public decimal PerBilled
    {
        get
        {
            if (!_items.Any()) return 0m;
            var openItems = _items.Where(i => !i.IsClosed).ToList();
            var basis = openItems.Count > 0 ? openItems : _items;
            if (basis.Count == 0) return 0m;

            decimal EffectiveBilledQty(DeliveryNoteItem i) =>
                Math.Abs(i.BilledQty) + (IsReturn ? Math.Abs(i.SettledQty) : 0m);

            var basisTotal = basis.Sum(i => Math.Max(0, Math.Abs(i.Quantity) - Math.Abs(i.ReturnedQty)) * i.UnitPrice);
            if (basisTotal > 0)
            {
                var billedAmount = basis.Sum(i => Math.Min(Math.Max(0, Math.Abs(i.Quantity) - Math.Abs(i.ReturnedQty)), EffectiveBilledQty(i)) * i.UnitPrice);
                return Math.Min(100m, Math.Round(billedAmount / basisTotal * 100m, 2));
            }

            var totalNetQty = basis.Sum(i => Math.Max(0, Math.Abs(i.Quantity) - Math.Abs(i.ReturnedQty)));
            if (totalNetQty > 0)
            {
                var billedQty = basis.Sum(i => Math.Min(Math.Max(0, Math.Abs(i.Quantity) - Math.Abs(i.ReturnedQty)), EffectiveBilledQty(i)));
                return Math.Min(100m, Math.Round(billedQty / totalNetQty * 100m, 2));
            }

            // All items returned or net is 0. Per ERPNext commit 8290a83591 & PR #60602:
            // Fall back to original amount/qty basis to determine if it was actually billed before return.
            // If never billed, PerBilled stays 0 (enabling status "Return Issued"). If billed prior to return, PerBilled stays 100.
            var origTotal = basis.Sum(i => Math.Abs(i.Quantity) * i.UnitPrice);
            if (origTotal > 0)
            {
                var billedAmt = basis.Sum(i => Math.Min(Math.Abs(i.Quantity), EffectiveBilledQty(i)) * i.UnitPrice);
                return Math.Min(100m, Math.Round(billedAmt / origTotal * 100m, 2));
            }

            var origQty = basis.Sum(i => Math.Abs(i.Quantity));
            if (origQty > 0)
            {
                var billedQty = basis.Sum(i => Math.Min(Math.Abs(i.Quantity), EffectiveBilledQty(i)));
                return Math.Min(100m, Math.Round(billedQty / origQty * 100m, 2));
            }

            return 0m;
        }
    }

    /// <summary>
    /// Percentage of delivered quantity returned.
    /// Per ERPNext: SUM(returned_qty) / SUM(qty) * 100.
    /// </summary>
    public decimal PerReturned
    {
        get
        {
            if (!_items.Any()) return 0;
            var totalQty = _items.Sum(i => Math.Abs(i.Quantity));
            if (totalQty == 0) return 0;
            var totalReturned = _items.Sum(i => Math.Abs(i.ReturnedQty));
            return Math.Round(totalReturned / totalQty * 100m, 2);
        }
    }

    /// <summary>
    /// Delivery Note Billing Status indicator per ERPNext status updater (PR #58953, PR #58869, commit 8290a83591):
    /// Draft -> To Bill (0%) -> Partially Billed (0-100%) -> Completed (100%) / Return / Return Issued (100% returned) / Cancelled / Closed
    /// </summary>
    public string BillingStatus
    {
        get
        {
            if (Status == DocumentStatus.Draft) return "Draft";
            if (Status == DocumentStatus.Cancelled) return "Cancelled";
            if (Status == DocumentStatus.Closed) return "Closed";
            // Per ERPNext commit 8290a83591: Completed takes precedence over Return Issued when fully billed
            if (PerBilled >= 100m) return "Completed";
            if (IsReturn) return "Return";
            if (PerReturned >= 100m) return "Return Issued";
            if (PerBilled > 0m || _items.Any(i => i.BilledQty > 0)) return "Partially Billed";
            return "To Bill";
        }
    }

    public void UpdateBillingStatus()
    {
        // PerBilled and PerReturned are computed dynamically from item-level BilledQty and ReturnedQty
    }

    /// <summary>
    /// Installation completion percentage. Uses MIN% formula per ERPNext StatusUpdater.
    /// Excludes closed rows.
    /// </summary>
    public decimal PerInstalled
    {
        get
        {
            if (!_items.Any()) return 0;
            var openItems = _items.Where(i => !i.IsClosed).ToList();
            var basis = openItems.Count > 0 ? openItems : _items;
            return Math.Round(basis.Min(i =>
            {
                var netQty = Math.Max(0, Math.Abs(i.Quantity) - Math.Abs(i.ReturnedQty));
                return netQty == 0 ? 100 : Math.Min(100, Math.Abs(i.InstalledQty) / netQty * 100);
            }), 2);
        }
    }

    /// <summary>
    /// Delivery Note Installation Status indicator per ERPNext status updater:
    /// Not Installed -> Partially Installed -> Installed
    /// </summary>
    public string InstallationStatus
    {
        get
        {
            if (Status == DocumentStatus.Draft || Status == DocumentStatus.Cancelled) return "Not Installed";
            if (PerInstalled >= 100m) return "Installed";
            if (PerInstalled > 0m || _items.Any(i => i.InstalledQty > 0)) return "Partially Installed";
            return "Not Installed";
        }
    }

    protected DeliveryNote() { }

    public DeliveryNote(Guid id, Guid companyId, Guid customerId, Guid warehouseId, string deliveryNumber, DateTime postingDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        CustomerId = Check.NotDefaultOrNull<Guid>(customerId, nameof(customerId));
        WarehouseId = Check.NotDefaultOrNull<Guid>(warehouseId, nameof(warehouseId));
        DeliveryNumber = Check.NotNullOrWhiteSpace(deliveryNumber, nameof(deliveryNumber), 50);
        PostingDate = postingDate;
        TenantId = tenantId;
    }

    public void AddItem(Guid itemId, string description, decimal quantity, decimal unitPrice, decimal taxAmount, string uom = "Unit", Guid? salesOrderItemId = null, Guid? pickListItemId = null)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Per DO-NOT: returns must always have negative qty
        if (!IsReturn && quantity <= 0)
            throw new ArgumentException("Quantity must be positive for non-return delivery notes.", nameof(quantity));
        if (IsReturn && quantity >= 0)
            throw new ArgumentException("Quantity must be negative for return delivery notes.", nameof(quantity));

        var newItem = new DeliveryNoteItem(
            Guid.NewGuid(), Id, itemId, description, quantity, unitPrice, taxAmount, uom, salesOrderItemId, pickListItemId);
        newItem.Idx = _items.Count;
        _items.Add(newItem);

        RecalculateTotals();
    }

    public void ClearItems()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        _items.Clear();
        RecalculateTotals();
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!_items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Auto-correct conversion factor when UOM equals StockUOM (gotcha #6171)
        foreach (var item in _items)
        {
            if (!string.IsNullOrEmpty(item.Uom) && !string.IsNullOrEmpty(item.StockUom)
                && string.Equals(item.Uom, item.StockUom, StringComparison.OrdinalIgnoreCase)
                && item.ConversionFactor != 1.0m)
            {
                item.ConversionFactor = 1.0m;
            }
        }

        if (IsReturn && !_items.Any(i => i.Quantity < 0))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "At least one item must be entered with negative quantity in a return document.");
        }

        Status = DocumentStatus.Submitted;
        AddLocalEvent(new DeliveryNoteSubmittedEvent(this));
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>Closes an individual item row (per ERPNext PR #57596).</summary>
    public void CloseItem(Guid itemRowId)
    {
        var item = _items.FirstOrDefault(i => i.Id == itemRowId);
        if (item == null || item.IsClosed) return;
        if (Math.Abs(item.BilledQty) >= Math.Abs(item.Quantity))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Item {item.Description} is already completed in full, so there is nothing to close.");
        }
        item.IsClosed = true;
        if (_items.All(i => i.IsClosed))
        {
            Status = DocumentStatus.Closed;
        }
    }

    /// <summary>Reopens an individual item row.</summary>
    public void ReopenItem(Guid itemRowId)
    {
        var item = _items.FirstOrDefault(i => i.Id == itemRowId);
        if (item == null || !item.IsClosed) return;
        item.IsClosed = false;
        if (Status == DocumentStatus.Closed)
        {
            Status = DocumentStatus.Submitted;
        }
    }

    /// <summary>Closes the Delivery Note.</summary>
    public void Close()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Closed;
    }

    /// <summary>Reopens a closed Delivery Note.</summary>
    public void Reopen()
    {
        if (Status != DocumentStatus.Closed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (_items.Count > 0 && _items.All(i => i.IsClosed))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Every row of Delivery Note is closed. Reopen the rows you need instead.");
        }
        Status = DocumentStatus.Submitted;
    }

    private void RecalculateTotals()
    {
        NetTotal = _items.Sum(i => i.LineTotal);
        TaxAmount = _items.Sum(i => i.TaxAmount);
        GrandTotal = NetTotal + TaxAmount;
    }

    /// <summary>
    /// Resolves the Delivery Note item row indicator color by comparing <paramref name="stockQty"/>
    /// (in stock UOM) against <paramref name="actualQty"/> (also in stock UOM) when the document is a draft
    /// per ERPNext commit 094131955a (<c>delivery_note.js</c>).
    /// </summary>
    public static string GetDeliveryNoteItemIndicatorColor(
        bool isRowClosed,
        DocumentStatus docStatus,
        decimal stockQty,
        decimal actualQty,
        decimal billedAmt = 0m,
        decimal amount = 0m)
    {
        if (isRowClosed)
        {
            return "green";
        }

        if (docStatus == DocumentStatus.Draft)
        {
            return stockQty <= actualQty ? "green" : "orange";
        }

        if (amount != 0m && Math.Abs(billedAmt) >= Math.Abs(amount))
        {
            return "green";
        }

        return "orange";
    }

    /// <summary>
    /// Resolves the incoming rate for a packed component row on an internal transfer Delivery Note / Sales Invoice:
    /// packed component quantities are already in stock UOM, so the component's <paramref name="componentStockUomRate"/>
    /// is used directly without multiplying by the parent row's <c>conversion_factor</c>
    /// per ERPNext commit 540104bf4f (<c>selling_controller.py</c>).
    /// </summary>
    public static decimal ResolveInternalTransferPackedItemIncomingRate(
        decimal componentStockUomRate,
        decimal parentConversionFactor)
    {
        _ = parentConversionFactor;
        return componentStockUomRate;
    }

    /// <summary>
    /// Determines whether a Product Bundle parent row's rate should be calculated from its packed component prices:
    /// skips bundle rows whose quantity is zero so dividing component total by <c>bundleRowQty</c> never throws
    /// <see cref="DivideByZeroException"/> per ERPNext commit e83c4870ff (<c>selling_controller.py</c>).
    /// </summary>
    public static bool ShouldPriceBundleRowFromComponents(bool setPriceFromChildren, decimal bundleRowQty)
    {
        return setPriceFromChildren && bundleRowQty != 0m;
    }

    /// <summary>
    /// Resolves the reservable items and quantities for a Sales Order row when creating/updating Stock Reservation Entries:
    /// inspects the order's own <paramref name="orderPackedItemsForRow"/> first even if the Product Bundle was disabled
    /// after the Sales Order was submitted per ERPNext commit 4b918aa560 (<c>sales_order.py</c>).
    /// </summary>
    public static List<(Guid ItemId, Guid WarehouseId, decimal QtyToReserve, Guid? PackedItemId)> ResolveReservableItemsForSalesOrderRow(
        Guid salesOrderRowId,
        Guid rowItemId,
        Guid rowWarehouseId,
        decimal rowStockQtyToReserve,
        decimal rowTotalStockQty,
        IEnumerable<(Guid PackedItemId, Guid ParentDetailDocName, Guid ItemId, Guid WarehouseId, decimal PackedQty)>? orderPackedItemsForRow)
    {
        var matchingPacked = (orderPackedItemsForRow ?? Enumerable.Empty<(Guid PackedItemId, Guid ParentDetailDocName, Guid ItemId, Guid WarehouseId, decimal PackedQty)>())
            .Where(p => p.ParentDetailDocName == salesOrderRowId)
            .ToList();

        if (matchingPacked.Count > 0 && rowTotalStockQty > 0m)
        {
            var ratio = rowStockQtyToReserve / rowTotalStockQty;
            return matchingPacked
                .Select(p => (p.ItemId, p.WarehouseId != Guid.Empty ? p.WarehouseId : rowWarehouseId, Math.Round(p.PackedQty * ratio, 4, MidpointRounding.AwayFromZero), (Guid?)p.PackedItemId))
                .ToList();
        }

        return new List<(Guid ItemId, Guid WarehouseId, decimal QtyToReserve, Guid? PackedItemId)>
        {
            (rowItemId, rowWarehouseId, rowStockQtyToReserve, null)
        };
    }

    /// <summary>
    /// Returns the Delivery Note rows eligible for packing per ERPNext PR #71854
    /// (<c>PackingService.get_rows_to_pack</c> &amp; <c>mapper.make_packing_slip</c>):
    /// skips Delivery Note item rows marked <see cref="DeliveryNotePackableRow.IsProductBundle"/>
    /// (regardless of whether the Product Bundle master was later deactivated) and appends all
    /// <paramref name="packedItems"/> component rows.
    /// </summary>
    public static IReadOnlyList<DeliveryNotePackableRow> GetRowsToPack(
        IEnumerable<DeliveryNotePackableRow>? items,
        IEnumerable<DeliveryNotePackableRow>? packedItems)
    {
        var result = new List<DeliveryNotePackableRow>();
        if (items != null)
        {
            foreach (var item in items)
            {
                if (!item.IsProductBundle)
                {
                    result.Add(item);
                }
            }
        }

        if (packedItems != null)
        {
            result.AddRange(packedItems);
        }

        return result;
    }

    /// <summary>
    /// Returns true when at least one non-bundle item or packed component still has
    /// <c>PackedQty &lt; Qty</c> per ERPNext PR #71854 (<c>PackingService.has_unpacked_items</c>).
    /// </summary>
    public static bool HasUnpackedItems(
        IEnumerable<DeliveryNotePackableRow>? items,
        IEnumerable<DeliveryNotePackableRow>? packedItems,
        int precision = 4)
    {
        return GetRowsToPack(items, packedItems)
            .Any(row => !row.IsClosed
                && Math.Round(row.PackedQty, precision, MidpointRounding.AwayFromZero)
                    < Math.Round(row.Qty, precision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Validates that when a Delivery Note has submitted Packing Slips, every packable row with
    /// non-zero <c>PackedQty</c> has <c>PackedQty == Qty</c>, skipping Product Bundle parent rows
    /// via their own <see cref="DeliveryNotePackableRow.IsProductBundle"/> flag per ERPNext PR #71854.
    /// </summary>
    public static void ValidatePackedQuantitiesMatchDeliveryQty(
        bool hasSubmittedPackingSlip,
        IEnumerable<DeliveryNotePackableRow>? items,
        IEnumerable<DeliveryNotePackableRow>? packedItems,
        int precision = 4)
    {
        if (!hasSubmittedPackingSlip)
        {
            return;
        }

        foreach (var row in GetRowsToPack(items, packedItems))
        {
            var packed = Math.Round(row.PackedQty, precision, MidpointRounding.AwayFromZero);
            var qty = Math.Round(row.Qty, precision, MidpointRounding.AwayFromZero);
            if (packed != 0m && packed != qty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", row.RowIndex)
                    .WithData("packedQty", packed)
                    .WithData("qty", qty)
                    .WithData("detail", $"Row {row.RowIndex}: Packed Qty ({packed}) must be equal to Delivery Note Qty ({qty}).");
            }
        }
    }

    /// <summary>
    /// Computes the remaining creditable return quantity in stock units per ERPNext PR #69453
    /// (<c>delivery_note/services/billing_status.py: get_creditable_qty</c>):
    /// - Credits the full return stock qty when rounded <paramref name="billedAmount"/> matches rounded
    ///   <paramref name="deliveredAmount"/> (avoiding rounding shortfalls on split/discounted invoices).
    /// - Deducts <paramref name="alreadyCreditedStockQty"/> so a sales return is never credited twice.
    /// </summary>
    public static decimal CalculateRemainingCreditableReturnStockQty(
        decimal returnStockQty,
        decimal deliveredStockQty,
        decimal billedStockQty,
        decimal billedAmount,
        decimal deliveredAmount,
        decimal alreadyCreditedStockQty,
        int qtyPrecision = 4,
        int amountPrecision = 2)
    {
        var absReturn = Math.Abs(returnStockQty);
        var absDelivered = Math.Abs(deliveredStockQty);
        if (absReturn <= 0m || absDelivered <= 0m)
        {
            return 0m;
        }

        var isFullyBilledByAmount = deliveredAmount != 0m
            && Math.Round(Math.Abs(billedAmount), amountPrecision, MidpointRounding.AwayFromZero)
                >= Math.Round(Math.Abs(deliveredAmount), amountPrecision, MidpointRounding.AwayFromZero);

        var maxCreditableFromBilling = isFullyBilledByAmount
            ? absReturn
            : Math.Min(absReturn, Math.Max(0m, Math.Abs(billedStockQty)));

        var remaining = maxCreditableFromBilling - Math.Max(0m, Math.Abs(alreadyCreditedStockQty));
        return Math.Max(0m, Math.Round(remaining, qtyPrecision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Computes the remaining quantity eligible to be received on an internal Purchase Receipt
    /// against an internal Delivery Note row per ERPNext PR #61507 (<c>queries.py: get_delivery_notes_to_be_received</c>):
    /// <c>returned_qty</c> is stored in stock UOM, so it is divided by <paramref name="conversionFactor"/>
    /// before subtracting <c>received_qty + returned_tx_qty</c> from <paramref name="qty"/>.
    /// </summary>
    public static decimal CalculatePendingInternalReceiptQty(
        decimal qty,
        decimal receivedQty,
        decimal returnedStockQty,
        decimal conversionFactor,
        int precision = 4)
    {
        if (qty <= 0m)
        {
            return 0m;
        }

        var cf = conversionFactor != 0m ? conversionFactor : 1m;
        var returnedInTxUom = Math.Abs(returnedStockQty) / cf;
        var pending = qty - (Math.Max(0m, receivedQty) + returnedInTxUom);
        return Math.Max(0m, Math.Round(pending, precision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Filters Delivery Notes that have at least one pending non-closed, non-bundle-parent item row
    /// receivable into <paramref name="receivingCompanyId"/> per ERPNext PR #61507
    /// (<c>get_delivery_notes_to_be_received</c>).
    /// </summary>
    public static List<Guid> FilterDeliveryNotesEligibleForInternalReceipt(
        Guid receivingCompanyId,
        IEnumerable<InternalDeliveryNoteReceiptCandidate> candidates,
        ISet<Guid>? allowedReceivingCompanyIds = null)
    {
        if (receivingCompanyId == Guid.Empty || candidates == null)
        {
            return new List<Guid>();
        }

        if (allowedReceivingCompanyIds != null && allowedReceivingCompanyIds.Count > 0
            && !allowedReceivingCompanyIds.Contains(receivingCompanyId))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("companyId", receivingCompanyId)
                .WithData("detail", $"You are not permitted to receive into Company {receivingCompanyId}.");
        }

        return candidates
            .Where(c => c.IsSubmitted
                && c.IsInternalTransfer
                && c.TargetCompanyId == receivingCompanyId
                && !c.IsClosed
                && !c.IsProductBundleParent
                && CalculatePendingInternalReceiptQty(c.Qty, c.ReceivedQty, c.ReturnedStockQty, c.ConversionFactor) > 0m)
            .Select(c => c.DeliveryNoteId)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Determines whether over-delivery quantity limits apply to an item row per ERPNext PR #62987
    /// (<c>status_updater.py: _get_over_limit_rows</c>): active submitted Product Bundles move real
    /// stock through their packed items and must be limited like stock items (except for installations).
    /// </summary>
    public static bool ShouldCheckOverDeliveryLimitForItem(
        bool isQtyCheck,
        bool isInstallation,
        bool isStockItem,
        bool isActiveSubmittedProductBundle)
    {
        if (!isQtyCheck || isInstallation)
        {
            return true;
        }

        return isStockItem || isActiveSubmittedProductBundle;
    }

    /// <summary>
    /// Determines whether return status updaters should be attached on submit/cancel per ERPNext PR #62987
    /// (<c>delivery_note.py: update_status_updater_args</c>): attaches lazily when <c>isReturn</c> is set
    /// after construction (e.g. server-built <c>make_return_doc</c>), guarding against duplicate appends.
    /// </summary>
    public static bool ShouldAttachReturnStatusUpdaters(bool isReturn, bool returnUpdatersAlreadyAttached)
        => isReturn && !returnUpdatersAlreadyAttached;
}

public readonly record struct InternalDeliveryNoteReceiptCandidate(
    Guid DeliveryNoteId,
    Guid TargetCompanyId,
    bool IsSubmitted,
    bool IsInternalTransfer,
    bool IsClosed,
    bool IsProductBundleParent,
    decimal Qty,
    decimal ReceivedQty,
    decimal ReturnedStockQty,
    decimal ConversionFactor = 1m);

/// <summary>Row projection for Delivery Note packing-slip eligibility and validation (ERPNext PR #71854).</summary>
public readonly record struct DeliveryNotePackableRow(
    int RowIndex,
    Guid ItemId,
    decimal Qty,
    decimal PackedQty,
    bool IsProductBundle = false,
    bool IsClosed = false);
