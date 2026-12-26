using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;
using MyERP.Core;

namespace MyERP.Inventory.Entities;

/// <summary>
/// Serial and Batch Bundle — modern system for tracking serial/batch items in stock transactions.
/// Each stock movement creates a bundle document tracking which specific serial numbers
/// and/or batches are involved, along with their valuation rates.
/// Replaces old comma-separated serial_no field.
/// Maps to ERPNext stock/doctype/serial_and_batch_bundle.
/// </summary>
public class SerialAndBatchBundle : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public Guid ItemId { get; set; }
    public Guid WarehouseId { get; set; }

    /// <summary>Inward (receiving) or Outward (consuming).</summary>
    public BundleTransactionType TypeOfTransaction { get; set; }

    /// <summary>Total quantity across all entries (must equal parent transaction line qty).</summary>
    public decimal TotalQty { get; set; }

    /// <summary>Average incoming/outgoing rate across entries.</summary>
    public decimal AvgRate { get; set; }

    /// <summary>Total stock value of this bundle (sum of entry qty × rate).</summary>
    public decimal TotalAmount { get; set; }

    /// <summary>Source voucher (Stock Entry, Purchase Receipt, Delivery Note, etc.).</summary>
    public string VoucherType { get; set; } = null!;
    public Guid VoucherId { get; set; }

    /// <summary>Specific row in the voucher this bundle belongs to.</summary>
    public Guid? VoucherDetailId { get; set; }

    /// <summary>Voucher document status (Draft, Submitted, Cancelled).</summary>
    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    /// <summary>Whether this bundle has been cancelled (audit trail preservation).</summary>
    public bool IsCancelled { get; set; }

    /// <summary>Whether this bundle is for rejected quantity.</summary>
    public bool IsRejected { get; set; }

    /// <summary>Posting date/time of the parent transaction.</summary>
    public DateTime PostingDate { get; set; }

    /// <summary>Item has serial number tracking.</summary>
    public bool HasSerialNo { get; set; }

    /// <summary>Item has batch tracking.</summary>
    public bool HasBatchNo { get; set; }

    /// <summary>Individual serial/batch entries in this bundle.</summary>
    public ICollection<SerialAndBatchEntry> Entries { get; private set; } = new List<SerialAndBatchEntry>();

    protected SerialAndBatchBundle() { }

    public SerialAndBatchBundle(Guid id, Guid companyId, Guid itemId, Guid warehouseId,
        BundleTransactionType typeOfTransaction, string voucherType, Guid voucherId,
        DateTime postingDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        ItemId = Check.NotDefaultOrNull<Guid>(itemId, nameof(itemId));
        WarehouseId = Check.NotDefaultOrNull<Guid>(warehouseId, nameof(warehouseId));
        TypeOfTransaction = typeOfTransaction;
        VoucherType = voucherType;
        VoucherId = voucherId;
        PostingDate = postingDate;
        TenantId = tenantId;
    }

    /// <summary>Add a serial/batch entry to this bundle.</summary>
    public void AddEntry(SerialAndBatchEntry entry)
    {
        if (IsCancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", "Bundle is cancelled");

        Entries.Add(entry);
        Recalculate();
    }

    /// <summary>
    /// Recalculate totals from entries.
    /// Per ERPNext PR #58994 / commit 825d24f406:
    /// Calculate batch bundle valuation per unit using absolute total quantity.
    /// </summary>
    public void Recalculate()
    {
        TotalQty = Entries.Sum(e => e.Qty);
        TotalAmount = Entries.Sum(e => e.Qty * e.IncomingRate);
        var absQty = Math.Abs(TotalQty);
        AvgRate = absQty != 0 ? Math.Round(Math.Abs(TotalAmount / absQty), 4) : 0m;
    }

    /// <summary>
    /// Calculates the valuation rate per unit across all entries in the bundle.
    /// Per ERPNext PR #58994 / commit 825d24f406:
    /// returns abs(total_amount / total_qty) to ensure rate is per-unit rather than entire bundle amount.
    /// </summary>
    public decimal CalculateUnitValuationRate()
    {
        var absQty = Math.Abs(TotalQty);
        if (absQty == 0) return 0m;
        return Math.Round(Math.Abs(TotalAmount / absQty), 4);
    }

    /// <summary>
    /// Submits this bundle, linking voucher number if provided.
    /// Per ERPNext commit ad25636afb: skips submission if already submitted (e.g. backdated reconciliation).
    /// </summary>
    public void Submit(string? voucherNo = null)
    {
        if (Status != DocumentStatus.Draft) return;
        Status = DocumentStatus.Submitted;
    }

    /// <summary>Mark as cancelled (preserves audit trail — never deleted).</summary>
    public void Cancel()
    {
        Status = DocumentStatus.Cancelled;
        IsCancelled = true;
    }

    /// <summary>Restores a cancelled bundle when active stock ledger entries still link to it.</summary>
    public void RestoreSubmitted()
    {
        Status = DocumentStatus.Submitted;
        IsCancelled = false;
    }

    /// <summary>Validate bundle qty matches transaction line qty.</summary>
    public void ValidateQtyMatch(decimal transactionQty, int precision = 4)
    {
        var absTransactionQty = Math.Abs(transactionQty);
        if (Math.Round(TotalQty, precision) != Math.Round(absTransactionQty, precision))
            throw new BusinessException(MyERPDomainErrorCodes.BundleQtyMismatch)
                .WithData("bundleQty", TotalQty)
                .WithData("transactionQty", absTransactionQty);
    }

    /// <summary>
    /// Maps raw material entry to finished good serial or batch for traceability (ERPNext PR #59706).
    /// </summary>
    public void MapEntryToFinishedGood(Guid entryId, string? fgSerialNo, string? fgBatchNo)
    {
        if (IsCancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", "Bundle is cancelled");

        var entry = Entries.FirstOrDefault(e => e.Id == entryId)
            ?? throw new BusinessException(MyERPDomainErrorCodes.ItemNotFound)
                .WithData("entryId", entryId);

        entry.SetFinishedGoodMapping(fgSerialNo, fgBatchNo);
    }

    /// <summary>
    /// Auto-maps raw material serial / batch entries to finished good serial / batches for traceability (ERPNext PR #59706).
    /// Spreads serialized raw materials evenly across finished goods; links batch raw material when single finished good.
    /// </summary>
    public void AutoMapToFinishedGoods(IEnumerable<(string? FgSerialNo, string? FgBatchNo)> finishedGoods)
    {
        var fgList = finishedGoods.ToList();
        if (fgList.Count == 0) return;

        var unmapped = Entries.Where(e => string.IsNullOrWhiteSpace(e.FgSerialNo) && string.IsNullOrWhiteSpace(e.FgBatchNo)).ToList();
        if (unmapped.Count == 0) return;

        if (fgList.Count == 1)
        {
            var singleFg = fgList[0];
            foreach (var entry in unmapped)
            {
                entry.SetFinishedGoodMapping(singleFg.FgSerialNo, singleFg.FgBatchNo);
            }
        }
        else
        {
            // For multiple finished goods, spread serialized entries evenly across FGs
            var fgIndex = 0;
            foreach (var entry in unmapped)
            {
                if (!string.IsNullOrWhiteSpace(entry.SerialNo))
                {
                    var fg = fgList[fgIndex % fgList.Count];
                    entry.SetFinishedGoodMapping(fg.FgSerialNo, fg.FgBatchNo);
                    fgIndex++;
                }
            }
        }
    }

    /// <summary>
    /// Calculates transfer incoming rates by batch/serial from an outward bundle and row additional cost.
    /// Per ERPNext PR #59657 / commit 1cf560fbc7:
    /// Keeps each batch's rate through a material transfer, adding proportional additional cost.
    /// </summary>
    public static Dictionary<(string? SerialNo, Guid? BatchId), decimal> CalculateTransferRates(
        SerialAndBatchBundle outwardBundle,
        decimal additionalCost,
        decimal transferQty)
    {
        var rates = new Dictionary<(string? SerialNo, Guid? BatchId), decimal>();
        var additionalCostPerUnit = transferQty > 0 ? (additionalCost / transferQty) : 0m;

        foreach (var entry in outwardBundle.Entries)
        {
            var key = (entry.SerialNo, entry.BatchId);
            rates[key] = entry.IncomingRate + additionalCostPerUnit;
        }

        return rates;
    }

    /// <summary>
    /// Applies transfer rates from an outward bundle to this inward bundle.
    /// Preserves batch-wise valuation rates plus additional costs across material transfer.
    /// Per ERPNext PR #60629 / commit 6e580e3f18: Each entry starts from the row rate (defaultRate),
    /// so an entry without an outward match does not inherit an earlier entry's transfer rate.
    /// </summary>
    public void ApplyTransferRates(SerialAndBatchBundle outwardBundle, decimal additionalCost, decimal transferQty, decimal defaultRate = 0m)
    {
        var rates = CalculateTransferRates(outwardBundle, additionalCost, transferQty);
        var additionalCostPerUnit = transferQty > 0 ? (additionalCost / transferQty) : 0m;

        foreach (var entry in Entries)
        {
            if (rates.TryGetValue((entry.SerialNo, entry.BatchId), out var transferRate))
            {
                entry.IncomingRate = transferRate;
            }
            else if (entry.BatchId.HasValue)
            {
                var match = outwardBundle.Entries.FirstOrDefault(e => e.BatchId == entry.BatchId);
                if (match != null)
                {
                    entry.IncomingRate = match.IncomingRate + additionalCostPerUnit;
                }
                else if (defaultRate > 0)
                {
                    entry.IncomingRate = defaultRate + additionalCostPerUnit;
                }
            }
            else if (!string.IsNullOrWhiteSpace(entry.SerialNo))
            {
                var match = outwardBundle.Entries.FirstOrDefault(e => e.SerialNo == entry.SerialNo);
                if (match != null)
                {
                    entry.IncomingRate = match.IncomingRate + additionalCostPerUnit;
                }
                else if (defaultRate > 0)
                {
                    entry.IncomingRate = defaultRate + additionalCostPerUnit;
                }
            }
            else if (defaultRate > 0)
            {
                entry.IncomingRate = defaultRate + additionalCostPerUnit;
            }
        }

        Recalculate();
    }

    /// <summary>
    /// Adjusts the final non-serial entry's quantity so all entries sum to the exact rounded stock quantity
    /// posted on the ledger entry (preventing rounding residue on internal transfers / rejected returns).
    /// Per ERPNext PR #66747 (set_entries_total_qty): no-op when HasSerialNo is true or entries are empty.
    /// </summary>
    public void SetEntriesTotalQty(decimal totalQty, int precision = 4)
    {
        if (HasSerialNo || Entries.Count == 0)
        {
            return;
        }

        var entryList = Entries.ToList();
        var absTotal = Math.Abs(totalQty);
        var sign = TypeOfTransaction == BundleTransactionType.Outward && entryList.Any(e => e.Qty < 0m)
            ? -1m
            : 1m;

        var prefixSum = entryList.Take(entryList.Count - 1).Sum(e => Math.Abs(e.Qty));
        var lastMagnitude = Math.Max(0m, Math.Round(absTotal - prefixSum, precision));
        entryList[^1].Qty = sign * lastMagnitude;

        Recalculate();
    }

    /// <summary>
    /// Creates an internal-transfer or reversal Serial and Batch Bundle sized to the exact posted stock quantity.
    /// Per ERPNext PR #66747 and PR #66762:
    /// - Optionally excludes serial numbers (e.g. rejected serials on accepted bundle or vice versa).
    /// - Caps non-serial bundle entry total to <paramref name="targetStockQty"/> via <see cref="SetEntriesTotalQty"/>.
    /// </summary>
    public static SerialAndBatchBundle CreateTransferPackage(
        Guid id,
        Guid companyId,
        Guid itemId,
        Guid warehouseId,
        BundleTransactionType typeOfTransaction,
        string voucherType,
        Guid voucherId,
        DateTime postingDate,
        IEnumerable<SerialAndBatchEntry> sourceEntries,
        decimal? targetStockQty = null,
        bool hasSerialNo = false,
        bool hasBatchNo = false,
        IEnumerable<string>? excludeSerialNos = null,
        Guid? tenantId = null,
        int precision = 4)
    {
        var excluded = excludeSerialNos != null
            ? new HashSet<string>(
                excludeSerialNos.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
                StringComparer.OrdinalIgnoreCase)
            : null;

        var bundle = new SerialAndBatchBundle(
            id, companyId, itemId, warehouseId, typeOfTransaction,
            voucherType, voucherId, postingDate, tenantId)
        {
            HasSerialNo = hasSerialNo,
            HasBatchNo = hasBatchNo
        };

        var sign = typeOfTransaction == BundleTransactionType.Outward ? -1m : 1m;
        foreach (var src in sourceEntries)
        {
            if (!string.IsNullOrWhiteSpace(src.SerialNo) && excluded?.Contains(src.SerialNo.Trim()) == true)
            {
                continue;
            }

            var qtyMagnitude = hasSerialNo ? Math.Abs(src.Qty) : Math.Abs(src.Qty);
            bundle.AddEntry(new SerialAndBatchEntry(
                Guid.NewGuid(),
                bundle.Id,
                sign * qtyMagnitude,
                src.IncomingRate,
                src.SerialNo,
                src.BatchId,
                tenantId,
                src.FgSerialNo,
                src.FgBatchNo)
            {
                WarehouseId = warehouseId
            });
        }

        if (targetStockQty.HasValue && targetStockQty.Value != 0m && !hasSerialNo)
        {
            bundle.SetEntriesTotalQty(targetStockQty.Value, precision);
        }

        return bundle;
    }

    /// <summary>
    /// Refuses rate, quantity, or valuation edits on a submitted Serial and Batch Bundle
    /// per ERPNext PR #70099 (<c>serial_and_batch_bundle.json</c> / <c>serial_and_batch_entry.json</c>
    /// removed <c>allow_on_submit</c> on <c>avg_rate</c>, <c>total_amount</c>, <c>total_qty</c>, and <c>incoming_rate</c>).
    /// </summary>
    public void ValidateRateAndValueEditAllowed()
    {
        if (Status == DocumentStatus.Submitted || IsCancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("bundleId", Id)
                .WithData("status", Status.ToString())
                .WithData("detail", "Cannot modify rates, quantities, or totals on a submitted or cancelled Serial and Batch Bundle.");
        }
    }

    /// <summary>
    /// Collects bundle IDs and unbundled batch reservations for unconsolidated POS Invoices
    /// per ERPNext PR #70644 (<c>reservations.py: get_reserved_batches_for_pos</c>):
    /// - Collects every row's <c>SerialAndBatchBundleId</c> regardless of <c>UseSerialBatchFields</c>.
    /// - For legacy rows without a bundle, accumulates <c>StockQty * -1</c> (in stock UOM, not transaction UOM)
    ///   per <c>(BatchId, WarehouseId)</c>, skipping any row that already references a bundle.
    /// </summary>
    public static (IReadOnlyList<Guid> BundleIds, IReadOnlyDictionary<(Guid BatchId, Guid WarehouseId), decimal> UnbundledReservedQuantities)
        AggregateUnconsolidatedPosReservedBatches(
            IEnumerable<(Guid? BatchId, Guid WarehouseId, decimal StockQty, Guid? SerialAndBatchBundleId)> posRows,
            IReadOnlySet<Guid>? filterBatchIds = null)
    {
        var bundleIds = new List<Guid>();
        var bundleIdSet = new HashSet<Guid>();
        var unbundled = new Dictionary<(Guid BatchId, Guid WarehouseId), decimal>();

        if (posRows == null)
        {
            return (bundleIds, unbundled);
        }

        foreach (var row in posRows)
        {
            if (row.SerialAndBatchBundleId.HasValue && row.SerialAndBatchBundleId.Value != Guid.Empty)
            {
                if (bundleIdSet.Add(row.SerialAndBatchBundleId.Value))
                {
                    bundleIds.Add(row.SerialAndBatchBundleId.Value);
                }
                continue;
            }

            if (!row.BatchId.HasValue || row.BatchId.Value == Guid.Empty)
            {
                continue;
            }

            if (filterBatchIds != null && filterBatchIds.Count > 0 && !filterBatchIds.Contains(row.BatchId.Value))
            {
                continue;
            }

            var key = (row.BatchId.Value, row.WarehouseId);
            unbundled[key] = unbundled.GetValueOrDefault(key, 0m) + (row.StockQty * -1m);
        }

        return (bundleIds, unbundled);
    }

    /// <summary>
    /// Determines whether serial-number auto-picking for a single-batch outward bundle should
    /// include expired batches per ERPNext PR #70969 (<c>creation.py: SerialBatchCreation</c> /
    /// <c>serial_nos.py: set_batch_filter</c>): enabled only for <c>Stock Entry</c>, which
    /// validates batch expiry by purpose.
    /// </summary>
    public static bool ShouldIncludeExpiredBatchesForSerialAutoPick(string? voucherType)
    {
        if (string.IsNullOrWhiteSpace(voucherType))
            return false;

        var normalized = voucherType.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        return normalized.Equals("StockEntry", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Subtracts batch quantities already received out of transit by prior internal receipts
    /// (net of returns) from a delivered row's batch map before building accepted/rejected
    /// receipt bundles per ERPNext PR #71139 (<c>buying_controller.py: get_received_batch_qty</c>).
    /// </summary>
    public static IReadOnlyDictionary<Guid, decimal> SubtractPriorInternalReceiptBatchQuantities(
        IReadOnlyDictionary<Guid, decimal> deliveredBatchQuantities,
        IReadOnlyDictionary<Guid, decimal>? priorReceivedBatchQuantities,
        int precision = 4)
    {
        var remaining = new Dictionary<Guid, decimal>();
        if (deliveredBatchQuantities == null)
            return remaining;

        foreach (var (batchId, deliveredQty) in deliveredBatchQuantities)
        {
            var received = priorReceivedBatchQuantities != null && priorReceivedBatchQuantities.TryGetValue(batchId, out var r)
                ? r
                : 0m;
            var net = Math.Round(deliveredQty - received, precision, MidpointRounding.AwayFromZero);
            if (net > 0m)
            {
                remaining[batchId] = net;
            }
        }

        return remaining;
    }

    /// <summary>
    /// Relinks this bundle to a new voucher (for example during POS Invoice consolidation into a
    /// Sales Invoice) and propagates synced voucher/cancellation fields to child entries per
    /// ERPNext PR #65322 (<c>serial_and_batch_bundle.py: set_serial_and_batch_values</c>).
    /// Child entries receive <c>is_cancelled = false</c>, <c>voucher_type</c>, <c>voucher_no</c>,
    /// <c>voucher_detail_no</c>, <c>posting_date</c>, and <c>warehouse</c>, while <c>returned_against</c>
    /// remains header-only.
    /// </summary>
    public BundleVoucherSyncValues RelinkToVoucher(
        string voucherType,
        Guid voucherId,
        Guid? voucherDetailId = null,
        DateTime? postingDate = null,
        Guid? warehouseId = null,
        Guid? returnedAgainstId = null)
    {
        Check.NotNullOrWhiteSpace(voucherType, nameof(voucherType));
        Check.NotDefaultOrNull<Guid>(voucherId, nameof(voucherId));

        IsCancelled = false;
        if (Status == DocumentStatus.Cancelled)
        {
            Status = DocumentStatus.Submitted;
        }

        VoucherType = voucherType.Trim();
        VoucherId = voucherId;
        if (voucherDetailId.HasValue)
        {
            VoucherDetailId = voucherDetailId.Value;
        }
        if (postingDate.HasValue)
        {
            PostingDate = postingDate.Value;
        }
        if (warehouseId.HasValue)
        {
            WarehouseId = warehouseId.Value;
        }

        foreach (var entry in Entries)
        {
            if (warehouseId.HasValue)
            {
                entry.WarehouseId = warehouseId.Value;
            }
        }

        Recalculate();

        return new BundleVoucherSyncValues(
            IsCancelled: false,
            VoucherType: VoucherType,
            VoucherId: VoucherId,
            VoucherDetailId: VoucherDetailId,
            PostingDate: PostingDate,
            WarehouseId: WarehouseId,
            HeaderReturnedAgainstId: returnedAgainstId,
            EntryFieldsExcludesReturnedAgainst: true,
            SyncedEntryCount: Entries.Count);
    }

    /// <summary>
    /// Voucher types whose Serial and Batch Bundles only reserve stock rather than posting
    /// stock ledger movements (ERPNext PR #65445: <c>RESERVING_VOUCHER_TYPES = ("Pick List", "POS Invoice")</c>).
    /// A POS Invoice's bundle moves to its consolidated Sales Invoice on consolidation.
    /// </summary>
    public static readonly IReadOnlyList<string> ReservingVoucherTypes = new[]
    {
        "PickList",
        "Pick List",
        "PosInvoice",
        "POS Invoice",
    };

    /// <summary>Returns true when <paramref name="voucherType"/> is a reserving-only bundle voucher type (PR #65445).</summary>
    public static bool IsReservingVoucherType(string? voucherType)
    {
        if (string.IsNullOrWhiteSpace(voucherType))
        {
            return false;
        }

        var trimmed = voucherType.Trim();
        return ReservingVoucherTypes.Any(t => string.Equals(t, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Accumulates already-picked batch quantities from a bundle's entries keyed by
    /// <c>(WarehouseId, BatchId)</c> per ERPNext PR #65308 (<c>serial_batch_bundle_service.py: add_picked_batches</c>).
    /// </summary>
    public static void AccumulatePickedBatchQuantities(
        IDictionary<(Guid WarehouseId, Guid BatchId), decimal> pickedBatches,
        IEnumerable<(Guid WarehouseId, Guid? BatchId, decimal Qty)> entries)
    {
        if (pickedBatches == null || entries == null)
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (!entry.BatchId.HasValue || entry.BatchId.Value == Guid.Empty)
                continue;

            var absQty = Math.Abs(entry.Qty);
            if (absQty <= 0m)
                continue;

            var key = (entry.WarehouseId, entry.BatchId.Value);
            pickedBatches[key] = (pickedBatches.TryGetValue(key, out var existing) ? existing : 0m) + absQty;
        }
    }

    /// <summary>
    /// Subtracts batch quantities already picked by earlier packed rows on the same document from
    /// available warehouse batch stock per ERPNext PR #65308 (<c>selling_controller.py</c> /
    /// <c>serial_batch_bundle_service.py</c>), omitting fully exhausted batches.
    /// </summary>
    public static List<(Guid BatchId, decimal AvailableQty)> SubtractAlreadyPickedBatchQuantities(
        Guid warehouseId,
        IEnumerable<(Guid BatchId, decimal AvailableQty)> availableBatches,
        IReadOnlyDictionary<(Guid WarehouseId, Guid BatchId), decimal>? alreadyPickedBatches,
        int precision = 4)
    {
        var remaining = new List<(Guid BatchId, decimal AvailableQty)>();
        if (availableBatches == null)
        {
            return remaining;
        }

        foreach (var (batchId, availableQty) in availableBatches)
        {
            var taken = alreadyPickedBatches != null
                && alreadyPickedBatches.TryGetValue((warehouseId, batchId), out var picked)
                ? picked
                : 0m;
            var net = Math.Round(availableQty - taken, precision, MidpointRounding.AwayFromZero);
            if (net > 0m)
            {
                remaining.Add((batchId, net));
            }
        }

        return remaining;
    }

    /// <summary>
    /// Resolves the <c>(ItemId, ReferenceDetailId)</c> lookup key for a packed return item using the
    /// caller's reference-detail map (e.g. <c>si_detail</c> on Sales Invoice returns or <c>dn_detail</c>
    /// on Delivery Note returns) per ERPNext PR #63902 (<c>serial_batch_bundle_service.py: get_value_for_packed_item</c>),
    /// instead of hardcoding <c>dn_detail</c>.
    /// </summary>
    public static (Guid ItemId, Guid ReferenceDetailId)? ResolvePackedItemReturnBundleLookupKey(
        Guid packedItemId,
        Guid parentDetailId,
        IReadOnlyDictionary<Guid, Guid?>? parentRowReferenceDetailIds)
    {
        if (packedItemId == Guid.Empty || parentDetailId == Guid.Empty || parentRowReferenceDetailIds == null)
        {
            return null;
        }

        if (parentRowReferenceDetailIds.TryGetValue(parentDetailId, out var referenceDetailId)
            && referenceDetailId.HasValue
            && referenceDetailId.Value != Guid.Empty)
        {
            return (packedItemId, referenceDetailId.Value);
        }

        return null;
    }

    /// <summary>
    /// Resolves source voucher IDs whose reserved serial numbers may be delivered by the current
    /// voucher per ERPNext PR #63179 (<c>serial_and_batch_bundle.py: get_available_serial_nos / get_reserved_voucher_details</c>):
    /// includes <c>Sales Invoice</c> alongside <c>Delivery Note</c> so stock-updating Sales Invoices
    /// can deliver serial numbers reserved against their linked Sales Order.
    /// </summary>
    public static IReadOnlyList<Guid> ResolveReservedSourceVoucherIdsForSerialLookup(
        string? voucherType,
        Guid? againstSalesOrderId,
        Guid? voucherRowLinkedSourceId = null)
    {
        if (string.IsNullOrWhiteSpace(voucherType))
        {
            return Array.Empty<Guid>();
        }

        var normalized = voucherType.Trim();
        var isDeliveryOrSalesInvoice =
            normalized.Equals("Delivery Note", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("DeliveryNote", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("Sales Invoice", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("SalesInvoice", StringComparison.OrdinalIgnoreCase);

        if (isDeliveryOrSalesInvoice && againstSalesOrderId.HasValue && againstSalesOrderId.Value != Guid.Empty)
        {
            return new[] { againstSalesOrderId.Value };
        }

        if (GetReservedVoucherSourceMapping(normalized) != null
            && voucherRowLinkedSourceId.HasValue
            && voucherRowLinkedSourceId.Value != Guid.Empty)
        {
            return new[] { voucherRowLinkedSourceId.Value };
        }

        return Array.Empty<Guid>();
    }

    /// <summary>
    /// Returns the child-table / header link field used to look up reserved source vouchers for a
    /// voucher type per ERPNext PR #63179 (<c>get_reserved_voucher_details</c>).
    /// </summary>
    public static (string SourceTable, string LinkField)? GetReservedVoucherSourceMapping(string? voucherType)
    {
        if (string.IsNullOrWhiteSpace(voucherType))
        {
            return null;
        }

        return voucherType.Trim() switch
        {
            "Delivery Note" or "DeliveryNote" => ("Delivery Note Item", "against_sales_order"),
            "Sales Invoice" or "SalesInvoice" => ("Sales Invoice Item", "sales_order"),
            "Stock Entry" or "StockEntry" => ("Stock Entry", "work_order"),
            "Work Order" or "WorkOrder" => ("Work Order", "production_plan"),
            "Pick List" or "PickList" => ("Pick List", "work_order"),
            _ => null
        };
    }
}

public sealed record BundleVoucherSyncValues(
    bool IsCancelled,
    string VoucherType,
    Guid VoucherId,
    Guid? VoucherDetailId,
    DateTime PostingDate,
    Guid WarehouseId,
    Guid? HeaderReturnedAgainstId,
    bool EntryFieldsExcludesReturnedAgainst,
    int SyncedEntryCount);

/// <summary>
/// Individual entry within a Serial and Batch Bundle.
/// Each row represents one serial number or one batch allocation.
/// </summary>
public class SerialAndBatchEntry : FullAuditedEntity<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid SerialAndBatchBundleId { get; set; }

    /// <summary>Serial number (for serial-tracked items).</summary>
    public string? SerialNo { get; set; }

    /// <summary>Batch number (for batch-tracked items).</summary>
    public Guid? BatchId { get; set; }

    /// <summary>Finished good serial no this raw material was consumed into (Manufacture / Repack). Per ERPNext PR #59706.</summary>
    public string? FgSerialNo { get; set; }

    /// <summary>Finished good batch this raw material was consumed into (Manufacture / Repack). Per ERPNext PR #59706.</summary>
    public string? FgBatchNo { get; set; }

    /// <summary>Quantity for this entry (usually 1 for serial, variable for batch).</summary>
    public decimal Qty { get; set; }

    /// <summary>Valuation/incoming rate for this specific serial/batch.</summary>
    public decimal IncomingRate { get; set; }

    /// <summary>Stock value for this entry (Qty × IncomingRate).</summary>
    public decimal StockValueDifference => Qty * IncomingRate;

    /// <summary>Warehouse (normally matches parent, but can differ for transfers).</summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>FIFO/LIFO stock queue JSON for non-batchwise valuation scenarios.</summary>
    public string? StockQueue { get; set; }

    protected SerialAndBatchEntry() { }

    public SerialAndBatchEntry(Guid id, Guid serialAndBatchBundleId, decimal qty, decimal incomingRate,
        string? serialNo = null, Guid? batchId = null, Guid? tenantId = null,
        string? fgSerialNo = null, string? fgBatchNo = null)
        : base(id)
    {
        SerialAndBatchBundleId = serialAndBatchBundleId;
        Qty = qty;
        IncomingRate = incomingRate;
        SerialNo = serialNo;
        BatchId = batchId;
        TenantId = tenantId;
        FgSerialNo = fgSerialNo;
        FgBatchNo = fgBatchNo;
    }

    public void SetFinishedGoodMapping(string? fgSerialNo, string? fgBatchNo)
    {
        FgSerialNo = fgSerialNo;
        FgBatchNo = fgBatchNo;
    }
}

/// <summary>Bundle direction: Inward (receiving stock) or Outward (consuming stock).</summary>
public enum BundleTransactionType
{
    Inward = 0,
    Outward = 1
}
