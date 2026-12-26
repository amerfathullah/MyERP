using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Validates Serial and Batch Bundle (SABB) company isolation on stock movements.
/// Per ERPNext PR #58608: validates that any bundle referenced by a transaction line
/// belongs to the same Company as the parent document.
/// </summary>
public class SerialBatchBundleValidationService : DomainService
{
    private readonly IRepository<SerialAndBatchBundle, Guid> _bundleRepository;

    public SerialBatchBundleValidationService(IRepository<SerialAndBatchBundle, Guid> bundleRepository)
    {
        _bundleRepository = bundleRepository;
    }

    /// <summary>
    /// Validates that all bundles referenced in the transaction match the expected company
    /// and do not belong to another draft voucher (ERPNext PR #58608 / PR #66994).
    /// </summary>
    public async Task ValidateBundleCompanyAsync(
        Guid expectedCompanyId,
        IEnumerable<Guid?> bundleIds,
        bool isInternalTransfer = false,
        string? expectedVoucherType = null,
        Guid? expectedVoucherId = null)
    {
        var validBundleIds = bundleIds
            .Where(id => id.HasValue && id.Value != Guid.Empty)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        if (!validBundleIds.Any())
            return;

        var bundles = await _bundleRepository.GetListAsync(b => validBundleIds.Contains(b.Id));
        var bundleMap = bundles.ToDictionary(b => b.Id);

        foreach (var bundleId in validBundleIds)
        {
            if (bundleMap.TryGetValue(bundleId, out var bundle))
            {
                if (bundle.IsCancelled)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                        .WithData("bundleId", bundle.Id)
                        .WithData("reason", $"Serial and Batch Bundle {bundle.Id} is cancelled and cannot be used in a stock transaction");
                }

                if (bundle.CompanyId != expectedCompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyRestrictionBlocked)
                        .WithData("bundleId", bundle.Id)
                        .WithData("bundleCompanyId", bundle.CompanyId)
                        .WithData("expectedCompanyId", expectedCompanyId)
                        .WithData("reason", $"Serial and Batch Bundle {bundle.Id} belongs to company {bundle.CompanyId}, not {expectedCompanyId}");
                }

                // ERPNext PR #66994: a draft cannot take over the Serial and Batch Bundle of another draft voucher
                if (bundle.Status == Core.DocumentStatus.Draft
                    && expectedVoucherId.HasValue
                    && bundle.VoucherId != Guid.Empty
                    && (bundle.VoucherId != expectedVoucherId.Value
                        || (!string.IsNullOrWhiteSpace(expectedVoucherType)
                            && !string.Equals(bundle.VoucherType, expectedVoucherType, StringComparison.OrdinalIgnoreCase))))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("bundleId", bundle.Id)
                        .WithData("voucherType", bundle.VoucherType)
                        .WithData("voucherId", bundle.VoucherId)
                        .WithData("detail",
                            $"Serial and Batch Bundle {bundle.Id} belongs to draft {bundle.VoucherType} {bundle.VoucherId}. Select or create another bundle.");
                }
            }
        }
    }

    /// <summary>
    /// Filters batches from a source document row for a return transaction.
    /// Per ERPNext commits dd07d12215 & c9257731eb (filter_serial_batches):
    /// When a purchase/subcontracting return row had multiple batches on the source document and one or more
    /// of those batches are no longer in the warehouse, skip unavailable batches if the remaining batches
    /// cover the return quantity, and throw only when NO batch is available in the warehouse.
    /// </summary>
    public static Dictionary<Guid, decimal> FilterReturnBatches(
        IReadOnlyDictionary<Guid, decimal> sourceBatches,
        decimal requiredReturnQty,
        Guid warehouseId,
        IReadOnlyDictionary<Guid, decimal> availableBatchQuantitiesInWarehouse,
        bool isPurchaseReturn = true,
        bool isInternalCustomer = false)
    {
        var filteredBatches = new Dictionary<Guid, decimal>();
        var qty = Math.Abs(requiredReturnQty);
        if (qty <= 0 || sourceBatches == null || sourceBatches.Count == 0)
        {
            return filteredBatches;
        }

        Guid? unavailableBatchId = null;

        foreach (var (batchId, rawBatchQty) in sourceBatches)
        {
            if (qty <= 0)
            {
                break;
            }

            var batchQty = isInternalCustomer ? -rawBatchQty : Math.Abs(rawBatchQty);

            if (isPurchaseReturn)
            {
                var availableInWh = availableBatchQuantitiesInWarehouse.GetValueOrDefault(batchId, 0m);
                batchQty = Math.Min(batchQty, availableInWh);

                if (batchQty <= 0)
                {
                    unavailableBatchId ??= batchId;
                    continue;
                }
            }

            if (batchQty > qty)
            {
                filteredBatches[batchId] = qty;
                qty = 0m;
            }
            else
            {
                filteredBatches[batchId] = filteredBatches.GetValueOrDefault(batchId, 0m) + batchQty;
                qty -= batchQty;
            }
        }

        if (unavailableBatchId.HasValue && filteredBatches.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                .WithData("batchId", unavailableBatchId.Value)
                .WithData("warehouseId", warehouseId)
                .WithData("detail", $"Batch {unavailableBatchId.Value} is not available in warehouse {warehouseId}.");
        }

        return filteredBatches;
    }

    /// <summary>
    /// Filters batches by batch number from a source document row for a return transaction.
    /// Per ERPNext PR #64590 (commits c919eeb108 & c4b462c136):
    /// Capped by available batch quantity in warehouse; skips unavailable batches if other batches cover the return.
    /// </summary>
    public static Dictionary<string, decimal> FilterReturnBatches(
        IReadOnlyDictionary<string, decimal> sourceBatches,
        decimal requiredReturnQty,
        Guid warehouseId,
        IReadOnlyDictionary<string, decimal> availableBatchQuantitiesInWarehouse,
        bool isPurchaseReturn = true,
        bool isInternalCustomer = false)
    {
        var filteredBatches = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var qty = Math.Abs(requiredReturnQty);
        if (qty <= 0 || sourceBatches == null || sourceBatches.Count == 0)
        {
            return filteredBatches;
        }

        string? unavailableBatchNo = null;

        foreach (var (batchNo, rawBatchQty) in sourceBatches)
        {
            if (qty <= 0)
            {
                break;
            }

            var batchQty = isInternalCustomer ? -rawBatchQty : Math.Abs(rawBatchQty);

            if (isPurchaseReturn)
            {
                var availableInWh = availableBatchQuantitiesInWarehouse.GetValueOrDefault(batchNo, 0m);
                batchQty = Math.Min(batchQty, availableInWh);

                if (batchQty <= 0)
                {
                    unavailableBatchNo ??= batchNo;
                    continue;
                }
            }

            if (batchQty > qty)
            {
                filteredBatches[batchNo] = qty;
                qty = 0m;
            }
            else
            {
                filteredBatches[batchNo] = filteredBatches.GetValueOrDefault(batchNo, 0m) + batchQty;
                qty -= batchQty;
            }
        }

        if (unavailableBatchNo != null && filteredBatches.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                .WithData("batchNo", unavailableBatchNo)
                .WithData("warehouseId", warehouseId)
                .WithData("detail", $"Batch {unavailableBatchNo} is not available in warehouse {warehouseId}.");
        }

        return filteredBatches;
    }

    /// <summary>
    /// Resolves current warehouse batch balances from the Stock Ledger and filters source return batches.
    /// </summary>
    public async Task<Dictionary<Guid, decimal>> FilterReturnBatchesAsync(
        IReadOnlyDictionary<Guid, decimal> sourceBatches,
        decimal requiredReturnQty,
        Guid warehouseId,
        IRepository<StockLedgerEntry, Guid> sleRepository,
        bool isPurchaseReturn = true,
        bool isInternalCustomer = false)
    {
        if (sourceBatches == null || sourceBatches.Count == 0 || Math.Abs(requiredReturnQty) <= 0)
        {
            return new Dictionary<Guid, decimal>();
        }

        var batchIds = sourceBatches.Keys.ToList();
        var sleQuery = await sleRepository.GetQueryableAsync();
        var availableMap = sleQuery
            .Where(s => !s.IsCancelled
                     && s.WarehouseId == warehouseId
                     && s.BatchId.HasValue
                     && batchIds.Contains(s.BatchId.Value))
            .GroupBy(s => s.BatchId!.Value)
            .Select(g => new { BatchId = g.Key, Qty = g.Sum(s => s.QuantityChange) })
            .ToDictionary(x => x.BatchId, x => x.Qty);

        return FilterReturnBatches(
            sourceBatches,
            requiredReturnQty,
            warehouseId,
            availableMap,
            isPurchaseReturn,
            isInternalCustomer);
    }

    /// <summary>
    /// Determines whether a return row needs an accepted-qty Serial and Batch Bundle lookup.
    /// Per ERPNext commits 2f2d383015 and 889b5fa479:
    /// Return rows with zero accepted qty (e.g. returning only rejected qty from a fully-rejected receipt)
    /// or with ReturnQtyFromRejectedWarehouse = true must be excluded from accepted-qty bundle lookup
    /// so they do not fail with "No Serial / Batches are available for return" before the rejected bundle loop.
    /// </summary>
    public static bool NeedsAcceptedReturnBundle(
        decimal acceptedQty,
        bool returnQtyFromRejectedWarehouse,
        Guid? existingAcceptedBundleId = null,
        bool useSerialBatchFields = false)
    {
        if (useSerialBatchFields || returnQtyFromRejectedWarehouse)
        {
            return false;
        }

        return Math.Abs(acceptedQty) > 0m
            && (!existingAcceptedBundleId.HasValue || existingAcceptedBundleId.Value == Guid.Empty);
    }

    /// <summary>
    /// Determines whether a return row needs a rejected-qty Serial and Batch Bundle lookup.
    /// Per ERPNext commit b96fbf92df (needs_rejected_bundle):
    /// - If ReturnQtyFromRejectedWarehouse is true, the rejected return bundle lives in SerialAndBatchBundleId
    ///   (existingAcceptedBundleId), so it only needs one if existingAcceptedBundleId is not set.
    /// - Otherwise, it needs one only when RejectedWarehouseId is set, RejectedQty != 0, and
    ///   RejectedSerialAndBatchBundleId (existingRejectedBundleId) is not yet set.
    /// </summary>
    public static bool NeedsRejectedReturnBundle(
        decimal rejectedQty,
        Guid? rejectedWarehouseId,
        bool returnQtyFromRejectedWarehouse,
        Guid? existingAcceptedBundleId = null,
        Guid? existingRejectedBundleId = null,
        bool useSerialBatchFields = false)
    {
        if (useSerialBatchFields)
        {
            return false;
        }

        if (returnQtyFromRejectedWarehouse)
        {
            return !existingAcceptedBundleId.HasValue || existingAcceptedBundleId.Value == Guid.Empty;
        }

        return rejectedWarehouseId.HasValue
            && rejectedWarehouseId.Value != Guid.Empty
            && Math.Abs(rejectedQty) > 0m
            && (!existingRejectedBundleId.HasValue || existingRejectedBundleId.Value == Guid.Empty);
    }

    /// <summary>
    /// Drops picked serial numbers and deducts picked batch quantities so subsequent return rows against the same
    /// source row do not pick them again.
    /// Per ERPNext PR #64590 (commits 9403e3df8d, c919eeb108, c4b462c136).
    /// </summary>
    public static void RemovePickedSerialBatches(
        ISet<string> availableSerialNos,
        IDictionary<Guid, decimal> availableBatches,
        IEnumerable<string> pickedSerialNos,
        IReadOnlyDictionary<Guid, decimal> pickedBatches,
        bool isInternalCustomer = false,
        int precision = 4)
    {
        foreach (var sn in pickedSerialNos)
        {
            availableSerialNos.Remove(sn);
        }

        var sign = isInternalCustomer ? -1m : 1m;
        foreach (var (batchId, pickedQty) in pickedBatches)
        {
            if (availableBatches.TryGetValue(batchId, out var currentQty))
            {
                var remaining = Math.Round(currentQty - (sign * pickedQty), precision);
                if (remaining <= 0)
                {
                    availableBatches.Remove(batchId);
                }
                else
                {
                    availableBatches[batchId] = remaining;
                }
            }
        }
    }

    /// <summary>
    /// Drops picked serial numbers and deducts picked batch quantities by batch number so subsequent return rows against the same
    /// source row do not pick them again.
    /// Per ERPNext PR #64590 (commits 9403e3df8d, c919eeb108, c4b462c136).
    /// </summary>
    public static void RemovePickedSerialBatches(
        ISet<string> availableSerialNos,
        IDictionary<string, decimal> availableBatches,
        IEnumerable<string> pickedSerialNos,
        IReadOnlyDictionary<string, decimal> pickedBatches,
        bool isInternalCustomer = false,
        int precision = 4)
    {
        foreach (var sn in pickedSerialNos)
        {
            availableSerialNos.Remove(sn);
        }

        var sign = isInternalCustomer ? -1m : 1m;
        foreach (var (batchNo, pickedQty) in pickedBatches)
        {
            if (availableBatches.TryGetValue(batchNo, out var currentQty))
            {
                var remaining = Math.Round(currentQty - (sign * pickedQty), precision);
                if (remaining <= 0)
                {
                    availableBatches.Remove(batchNo);
                }
                else
                {
                    availableBatches[batchNo] = remaining;
                }
            }
        }
    }

    /// <summary>
    /// Sequentially picks serial numbers and batch quantities for a return line from an available pool,
    /// depleting the pool so subsequent return lines against the same original line pick different serials
    /// and the remaining batch quantity.
    /// Per ERPNext PR #64590 (commits 9403e3df8d, c919eeb108, c4b462c136).
    /// </summary>
    public static PickedSerialBatchResult PickSerialBatchesForReturn(
        ReturnSerialBatchPool pool,
        decimal requiredQty,
        Guid warehouseId,
        IReadOnlyDictionary<Guid, decimal>? availableBatchQtyInWh = null,
        IReadOnlyDictionary<string, decimal>? availableBatchQtyByNoInWh = null,
        bool isPurchaseReturn = true,
        bool isInternalCustomer = false,
        int precision = 4)
    {
        var result = new PickedSerialBatchResult();
        var qty = Math.Abs(requiredQty);
        if (qty <= 0) return result;

        // Serialized items: pick distinct serial numbers up to requiredQty
        if (pool.SerialNos.Count > 0)
        {
            var countToPick = (int)Math.Min(qty, pool.SerialNos.Count);
            result.SerialNos.AddRange(pool.SerialNos.Take(countToPick));
        }

        // Batched items by Guid:
        if (pool.Batches.Count > 0)
        {
            var filtered = FilterReturnBatches(
                pool.Batches,
                qty,
                warehouseId,
                availableBatchQtyInWh ?? new Dictionary<Guid, decimal>(),
                isPurchaseReturn,
                isInternalCustomer);

            foreach (var (bId, bQty) in filtered)
            {
                result.Batches[bId] = bQty;
            }
        }

        // Batched items by string batch number:
        if (pool.BatchesByNo.Count > 0)
        {
            var filtered = FilterReturnBatches(
                pool.BatchesByNo,
                qty,
                warehouseId,
                availableBatchQtyByNoInWh ?? new Dictionary<string, decimal>(),
                isPurchaseReturn,
                isInternalCustomer);

            foreach (var (bNo, bQty) in filtered)
            {
                result.BatchesByNo[bNo] = bQty;
            }
        }

        // Deduct picked serials and batches from pool
        RemovePickedSerialBatches(
            pool.SerialNos,
            pool.Batches,
            result.SerialNos,
            result.Batches,
            isInternalCustomer,
            precision);

        RemovePickedSerialBatches(
            pool.SerialNos,
            pool.BatchesByNo,
            result.SerialNos,
            result.BatchesByNo,
            isInternalCustomer,
            precision);

        return result;
    }

    /// <summary>
    /// Updates available batch quantities by adjusting reservation quantities.
    /// Per ERPNext PR #64860 (commits 6caabeb477, 73c5f3a6b4):
    /// A reservation of a batch that is not available (e.g. expired or not present in warehouse) has nothing
    /// to reduce. When addMissing is false, missing batches are skipped and not added to the pool.
    /// </summary>
    public static void UpdateAvailableBatches(
        IDictionary<Guid, decimal> availableBatches,
        IEnumerable<KeyValuePair<Guid, decimal>> batchAdjustments,
        bool addMissing = true,
        int precision = 4)
    {
        foreach (var (batchId, qty) in batchAdjustments)
        {
            if (availableBatches.TryGetValue(batchId, out var currentQty))
            {
                availableBatches[batchId] = Math.Round(currentQty + qty, precision);
            }
            else if (addMissing)
            {
                availableBatches[batchId] = Math.Round(qty, precision);
            }
        }
    }

    /// <summary>
    /// Updates available batch quantities by batch number.
    /// Per ERPNext PR #64860 (commits 6caabeb477, 73c5f3a6b4):
    /// When addMissing is false, reservations of batches that are not available are skipped.
    /// </summary>
    public static void UpdateAvailableBatches(
        IDictionary<string, decimal> availableBatches,
        IEnumerable<KeyValuePair<string, decimal>> batchAdjustments,
        bool addMissing = true,
        int precision = 4)
    {
        foreach (var (batchNo, qty) in batchAdjustments)
        {
            if (availableBatches.TryGetValue(batchNo, out var currentQty))
            {
                availableBatches[batchNo] = Math.Round(currentQty + qty, precision);
            }
            else if (addMissing)
            {
                availableBatches[batchNo] = Math.Round(qty, precision);
            }
        }
    }

    /// <summary>
    /// Checks if batch validation (disabled or expired) is needed for a transaction.
    /// Per ERPNext PR #65127 (commits 260f861238, 5fd78f5a90, b3c2658f7f):
    /// - An invoice without Update Stock moves no stock, so its batches were checked when they moved (e.g. on Delivery Note).
    /// - A consolidated invoice repeats POS Invoices whose batches were already checked when sold; a batch disabled
    ///   or expired before the closing must not block the POS closing or consolidated invoice submission.
    /// - Non-invoices (Delivery Note, Purchase Receipt, Stock Entry) always require batch checks.
    /// </summary>
    public static bool IsBatchCheckNeeded(
        string voucherType,
        bool updateStock = true,
        bool isConsolidated = false)
    {
        if (isConsolidated)
        {
            return false;
        }

        var isInvoice = string.Equals(voucherType, "Sales Invoice", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(voucherType, "Purchase Invoice", StringComparison.OrdinalIgnoreCase);

        return !isInvoice || updateStock;
    }

    /// <summary>
    /// Validates whether a batch can be used in an outward transaction on a given posting date.
    /// Per ERPNext PR #65127: skips validation if IsBatchCheckNeeded returns false or if purpose is Material Issue / Material Transfer.
    /// </summary>
    public static void ValidateBatchUsable(
        string batchNo,
        DateTime? expiryDate,
        bool disabled,
        DateTime postingDate,
        string voucherType,
        bool updateStock = true,
        bool isConsolidated = false,
        bool isMaterialIssue = false)
    {
        if (!IsBatchCheckNeeded(voucherType, updateStock, isConsolidated))
        {
            return;
        }

        if (disabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("batchNo", batchNo)
                .WithData("detail", $"Batch {batchNo} is disabled.");
        }

        if (!isMaterialIssue && expiryDate.HasValue && expiryDate.Value.Date < postingDate.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("batchNo", batchNo)
                .WithData("expiryDate", expiryDate.Value)
                .WithData("postingDate", postingDate)
                .WithData("detail", $"Batch {batchNo} has expired on {expiryDate.Value:yyyy-MM-dd}.");
        }
    }

    /// <summary>
    /// Resizes or removes the draft Serial and Batch Bundle of an internal transfer receipt row
    /// when its accepted or rejected stock quantity changes on a saved draft receipt.
    /// Per ERPNext commits 4c5fec17e2, 436188ea40, 27ea54fc6e, efd4a58548, 3d4ae9bb2e, 78a6ceb4a3, and f449a8fb26:
    /// - Return receipts (<paramref name="isReturn"/> = true) and non-internal receipts do not resize or remove transfer packages.
    /// - Compares stock qty (<c>qty * conversionFactor</c>) so UOM/conversion-factor changes resize the package even when transaction qty is unchanged.
    /// - When stock qty drops to 0 (accepted qty goes to 0 or rejected qty goes to 0), removes the draft package owned by the row (<c>VoucherDetailId == rowId</c>) and clears the row's bundle reference.
    /// - When stock qty changes to a positive value, resizes the single batch entry of the draft package owned by the row and recalculates bundle totals.
    /// </summary>
    public static DraftPackageSyncResult ResizeOrRemoveDraftInternalReceiptPackage(
        Guid rowId,
        decimal newQty,
        decimal newConversionFactor,
        decimal? oldQty,
        decimal? oldConversionFactor,
        SerialAndBatchBundle? package,
        bool isInternalReceipt = true,
        bool isReturn = false,
        bool isNewReceipt = false,
        int precision = 4)
    {
        if (!isInternalReceipt || isReturn || package == null)
        {
            return new DraftPackageSyncResult(package?.Id, Removed: false, Resized: false);
        }

        var factor = newConversionFactor > 0m ? newConversionFactor : 1m;
        var newStockQty = Math.Round(newQty * factor, precision);

        // If qty drops to 0 (accepted or rejected stock cleared), remove draft package owned by this row
        if (newStockQty == 0m)
        {
            if (package.Status == Core.DocumentStatus.Draft && package.VoucherDetailId == rowId)
            {
                package.Cancel();
                return new DraftPackageSyncResult(null, Removed: true, Resized: false);
            }

            return new DraftPackageSyncResult(package.Id, Removed: false, Resized: false);
        }

        if (isNewReceipt || !oldQty.HasValue)
        {
            return new DraftPackageSyncResult(package.Id, Removed: false, Resized: false);
        }

        var prevFactor = oldConversionFactor.HasValue && oldConversionFactor.Value > 0m
            ? oldConversionFactor.Value
            : 1m;
        var oldStockQty = Math.Round(oldQty.Value * prevFactor, precision);

        if (oldStockQty == newStockQty)
        {
            return new DraftPackageSyncResult(package.Id, Removed: false, Resized: false);
        }

        var nonSerialEntries = package.Entries
            .Where(e => string.IsNullOrWhiteSpace(e.SerialNo))
            .ToList();

        if (package.Status != Core.DocumentStatus.Draft
            || package.VoucherDetailId != rowId
            || nonSerialEntries.Count != 1)
        {
            return new DraftPackageSyncResult(package.Id, Removed: false, Resized: false);
        }

        var singleBatchEntry = nonSerialEntries[0];
        var sign = singleBatchEntry.Qty < 0m ? -1m : 1m;
        singleBatchEntry.Qty = sign * Math.Abs(newStockQty);
        package.Recalculate();

        return new DraftPackageSyncResult(package.Id, Removed: false, Resized: true);
    }

    /// <summary>
    /// Splits a Stock Entry row across multiple reserved batches while preserving
    /// <c>UseSerialBatchFields = true</c> on every overflow batch row.
    /// Per ERPNext commit 36fb8a7028:
    /// Overflow batch rows copied from the source row must have <c>UseSerialBatchFields = true</c>
    /// so subsequent validation does not re-auto-pick a batch without the reservation.
    /// </summary>
    public static List<ReservedBatchSplitRow> SplitStockEntryRowAcrossReservedBatches(
        Guid itemId,
        decimal requestedQty,
        IReadOnlyList<(Guid BatchId, string BatchNo, decimal AvailableReservedQty)> reservedBatches,
        int precision = 4)
    {
        var rows = new List<ReservedBatchSplitRow>();
        var remaining = Math.Round(requestedQty, precision);
        if (remaining <= 0m || reservedBatches == null || reservedBatches.Count == 0)
        {
            return rows;
        }

        var isFirst = true;
        foreach (var (batchId, batchNo, availableReservedQty) in reservedBatches)
        {
            if (remaining <= 0m)
                break;

            if (availableReservedQty <= 0m)
                continue;

            var allocQty = Math.Round(Math.Min(remaining, availableReservedQty), precision);
            if (allocQty <= 0m)
                continue;

            rows.Add(new ReservedBatchSplitRow(
                ItemId: itemId,
                BatchId: batchId,
                BatchNo: batchNo,
                Quantity: allocQty,
                UseSerialBatchFields: true,
                IsOverflowRow: !isFirst));

            remaining = Math.Round(remaining - allocQty, precision);
            isFirst = false;
        }

        return rows;
    }

    /// <summary>
    /// Resolves item rate and price list rate when a batch is auto-picked on an outward transaction row.
    /// Per ERPNext commit eba5799d6a:
    /// When a batch is auto-picked on a rate-locked row (e.g. linked to a source Sales Order row),
    /// keeps the source rate instead of overwriting with the batch-based item price.
    /// </summary>
    public static (decimal Rate, decimal PriceListRate) ResolveBatchAutoPickRate(
        decimal currentRate,
        decimal currentPriceListRate,
        decimal? batchBasedItemPrice,
        bool hasLockedRate)
    {
        if (!hasLockedRate && batchBasedItemPrice.HasValue && batchBasedItemPrice.Value != 0m)
        {
            return (batchBasedItemPrice.Value, batchBasedItemPrice.Value);
        }

        return (currentRate, currentPriceListRate);
    }

    /// <summary>
    /// Computes the stock quantity of each kept packed row for a Product Bundle component during re-pack / auto-pick.
    /// Per ERPNext commit 51a94d8372 (get_kept_component_rows / get_current_packed_items):
    /// Each kept stale packed row of a component packed from multiple Pick List locations takes its
    /// location's <c>packQty</c>, rather than every kept row taking the full component stock quantity.
    /// </summary>
    public static List<(Guid PackedRowId, decimal Qty)> GetKeptComponentPackedRowQuantities(
        IReadOnlyList<Guid> stalePackedRowIds,
        decimal componentStockQtyPerUnit,
        decimal bundleRowStockQty,
        IReadOnlyList<decimal>? pickListLocationPackQuantities = null,
        int precision = 4)
    {
        var result = new List<(Guid PackedRowId, decimal Qty)>();
        if (stalePackedRowIds == null || stalePackedRowIds.Count == 0)
        {
            return result;
        }

        var fullComponentQty = Math.Round(componentStockQtyPerUnit * bundleRowStockQty, precision);
        var remainingStale = new Queue<Guid>(stalePackedRowIds);

        if (pickListLocationPackQuantities != null && pickListLocationPackQuantities.Count > 0)
        {
            foreach (var locQty in pickListLocationPackQuantities)
            {
                if (remainingStale.Count == 0)
                    break;

                var packedRowId = remainingStale.Dequeue();
                result.Add((packedRowId, Math.Round(locQty, precision)));
            }
        }
        else if (remainingStale.Count > 0)
        {
            result.Add((remainingStale.Dequeue(), fullComponentQty));
        }

        return result;
    }

    /// <summary>
    /// Pairs each component occurrence of a Product Bundle on a Return document with its delivered packed rows
    /// per ERPNext commit 926b3cd52d (get_component_order_rows):
    /// Delivered packed rows split across multiple warehouses share the same <c>SalesOrderPackedItemId</c>
    /// (or their own row ID when not from a Sales Order). Grouping by <c>SalesOrderPackedItemId ?? DeliveredPackedRowId</c>
    /// ensures that when a component appears twice in the same bundle and its first occurrence was delivered from two
    /// warehouses, the first occurrence pairs with both of its delivered rows and the second occurrence pairs with its own.
    /// </summary>
    public static List<(int ComponentIndex, Guid ComponentItemId, Guid? DeliveredPackedRowId)> PairReturnComponentOrderRows(
        Guid parentBundleItemId,
        IReadOnlyList<(int ComponentIndex, Guid ComponentItemId)> bundleComponents,
        IReadOnlyList<(Guid DeliveredPackedRowId, Guid ParentItemId, Guid ComponentItemId, Guid? SalesOrderPackedItemId)> deliveredPackedRows,
        bool isReturn)
    {
        var result = new List<(int ComponentIndex, Guid ComponentItemId, Guid? DeliveredPackedRowId)>();
        if (bundleComponents == null || bundleComponents.Count == 0)
        {
            return result;
        }

        var availableRows = (deliveredPackedRows ?? Array.Empty<(Guid, Guid, Guid, Guid?)>())
            .Where(r => r.ParentItemId == parentBundleItemId)
            .ToList();

        if (!isReturn)
        {
            var mutable = new List<(Guid DeliveredPackedRowId, Guid ParentItemId, Guid ComponentItemId, Guid? SalesOrderPackedItemId)>(availableRows);
            foreach (var comp in bundleComponents)
            {
                var matchIdx = mutable.FindIndex(r => r.ComponentItemId == comp.ComponentItemId);
                if (matchIdx >= 0)
                {
                    var match = mutable[matchIdx];
                    mutable.RemoveAt(matchIdx);
                    result.Add((comp.ComponentIndex, comp.ComponentItemId, match.DeliveredPackedRowId));
                }
                else
                {
                    result.Add((comp.ComponentIndex, comp.ComponentItemId, null));
                }
            }
            return result;
        }

        var groupedByOccurrence = new Dictionary<Guid, List<(Guid DeliveredPackedRowId, Guid ParentItemId, Guid ComponentItemId, Guid? SalesOrderPackedItemId)>>();
        var firstRows = new List<(Guid GroupKey, Guid ComponentItemId)>();

        foreach (var row in availableRows)
        {
            var key = row.SalesOrderPackedItemId ?? row.DeliveredPackedRowId;
            if (!groupedByOccurrence.TryGetValue(key, out var list))
            {
                list = new List<(Guid, Guid, Guid, Guid?)>();
                groupedByOccurrence[key] = list;
                firstRows.Add((key, row.ComponentItemId));
            }
            list.Add(row);
        }

        foreach (var comp in bundleComponents)
        {
            var firstIdx = firstRows.FindIndex(f => f.ComponentItemId == comp.ComponentItemId);
            if (firstIdx >= 0)
            {
                var groupKey = firstRows[firstIdx].GroupKey;
                firstRows.RemoveAt(firstIdx);
                foreach (var deliveredRow in groupedByOccurrence[groupKey])
                {
                    result.Add((comp.ComponentIndex, comp.ComponentItemId, deliveredRow.DeliveredPackedRowId));
                }
            }
            else
            {
                result.Add((comp.ComponentIndex, comp.ComponentItemId, null));
            }
        }

        return result;
    }

    /// <summary>
    /// Allocates Pick List row quantities for packing a Product Bundle component per ERPNext commit ae4fab557c:
    /// Caps each Pick List row's <c>packQty</c> at <c>Min(Round(PickedQty - DeliveredQty, deliveredQtyPrecision), remainingQty)</c>
    /// while rounding the remaining <c>qty</c> left to pack to <paramref name="packedQtyPrecision"/>.
    /// </summary>
    public static List<(Guid PickListRowId, decimal PackQty)> AllocatePickedQtyForPacking(
        IReadOnlyList<(Guid PickListRowId, decimal PickedQty, decimal DeliveredQty)> pickListRows,
        decimal requiredPackQty,
        int deliveredQtyPrecision = 4,
        int packedQtyPrecision = 4)
    {
        var locations = new List<(Guid PickListRowId, decimal PackQty)>();
        if (pickListRows == null || pickListRows.Count == 0)
        {
            return locations;
        }

        var remaining = requiredPackQty;
        foreach (var row in pickListRows)
        {
            var available = Math.Round(row.PickedQty - row.DeliveredQty, deliveredQtyPrecision, MidpointRounding.AwayFromZero);
            var packQty = Math.Min(available, remaining);
            if (packQty > 0m)
            {
                locations.Add((row.PickListRowId, packQty));
                remaining = Math.Round(remaining - packQty, packedQtyPrecision, MidpointRounding.AwayFromZero);
            }
        }

        return locations;
    }

    /// <summary>
    /// Resolves the incoming rate for a returned packed item's batch across all Serial and Batch Bundles
    /// of the parent bundle row per ERPNext commits 3eea52f18c and 1d46e4a453:
    /// Checks all bundles of the parent bundle row so a batch delivered from any split packed row is accepted,
    /// while sorting the delivered packed row's own bundle last so its rate wins when multiple packed rows
    /// delivered the same batch at different warehouse rates.
    /// </summary>
    public static decimal? ResolveReturnPackedItemBatchRate(
        Guid batchId,
        Guid? deliveredPackedItemBundleId,
        IEnumerable<(Guid BundleId, Guid BatchId, decimal IncomingRate)> bundleRowEntries)
    {
        if (bundleRowEntries == null)
        {
            return null;
        }

        var matches = bundleRowEntries
            .Where(e => e.BatchId == batchId)
            .OrderBy(e => deliveredPackedItemBundleId.HasValue && e.BundleId == deliveredPackedItemBundleId.Value ? 1 : 0)
            .ToList();

        if (matches.Count == 0)
        {
            return null;
        }

        return matches[^1].IncomingRate;
    }

    /// <summary>
    /// Determines whether a Packed Item row matches a Stock Ledger Entry during valuation rate reposting
    /// per ERPNext commits 428918d86a and c0fe71cee9 (stock_ledger.py update_rate_on_delivery_and_sales_return):
    /// Matches on <c>(ParentDetailId, ItemId)</c>; when the SLE has a <c>SerialAndBatchBundleId</c>, matches by
    /// <c>SerialAndBatchBundleId</c> first (since an internal transfer return takes the packed row's bundle out
    /// of the target warehouse), and otherwise matches by <c>WarehouseId</c>.
    /// </summary>
    public static bool MatchesPackedItemForRateRepost(
        Guid packedParentDetailId,
        Guid packedItemId,
        Guid packedWarehouseId,
        Guid? packedSerialAndBatchBundleId,
        Guid sleVoucherDetailId,
        Guid sleItemId,
        Guid sleWarehouseId,
        Guid? sleSerialAndBatchBundleId)
    {
        if (packedParentDetailId != sleVoucherDetailId ||
            packedItemId != sleItemId)
        {
            return false;
        }

        if (sleSerialAndBatchBundleId.HasValue && sleSerialAndBatchBundleId.Value != Guid.Empty)
        {
            return packedSerialAndBatchBundleId == sleSerialAndBatchBundleId;
        }

        return packedWarehouseId == sleWarehouseId;
    }

    /// <summary>
    /// Validates that a draft voucher does not take over a Serial and Batch Bundle that belongs to another draft voucher
    /// per ERPNext commit 2fda0bb04c (validate_not_linked_to_another_draft).
    /// </summary>
    public static void ValidateBundleNotLinkedToAnotherDraft(
        SerialAndBatchBundle bundle,
        string currentVoucherType,
        Guid currentVoucherId,
        int rowNumber,
        Func<string, Guid, bool> isVoucherDraft)
    {
        if (bundle == null ||
            string.IsNullOrWhiteSpace(bundle.VoucherType) ||
            bundle.VoucherId == Guid.Empty)
        {
            return;
        }

        if (string.Equals(bundle.VoucherType, currentVoucherType, StringComparison.OrdinalIgnoreCase) &&
            bundle.VoucherId == currentVoucherId)
        {
            return;
        }

        if (isVoucherDraft != null && !isVoucherDraft(bundle.VoucherType, bundle.VoucherId))
        {
            return;
        }

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("detail", $"Row #{rowNumber}: Serial and Batch Bundle {bundle.Id} belongs to {bundle.VoucherType} {bundle.VoucherId}. Select or create another bundle.");
    }

    /// <summary>
    /// Picks available batches up to <paramref name="requiredQty"/> while keeping the unrounded remaining quantity
    /// after each batch per ERPNext commit dcaf1a81c0 (get_qty_based_available_batches) so fractional batch quantities
    /// sum to the full requested stock quantity without rounding drift.
    /// </summary>
    public static List<(Guid BatchId, string BatchNo, decimal Qty)> PickQtyBasedAvailableBatches(
        IReadOnlyList<(Guid BatchId, string BatchNo, decimal AvailableQty)> availableBatches,
        decimal requiredQty,
        int precision = 4)
    {
        var picked = new List<(Guid BatchId, string BatchNo, decimal Qty)>();
        if (availableBatches == null || availableBatches.Count == 0)
        {
            return picked;
        }

        var remaining = requiredQty;
        foreach (var batch in availableBatches)
        {
            if (Math.Round(remaining, precision, MidpointRounding.AwayFromZero) <= 0m)
            {
                break;
            }

            if (batch.AvailableQty <= 0m)
            {
                continue;
            }

            if (remaining > batch.AvailableQty)
            {
                picked.Add((batch.BatchId, batch.BatchNo, batch.AvailableQty));
                remaining -= batch.AvailableQty;
            }
            else
            {
                picked.Add((batch.BatchId, batch.BatchNo, remaining));
                break;
            }
        }

        return picked;
    }

    /// <summary>
    /// Allocates returned quantities across split delivered packed rows of a Product Bundle component row-by-row
    /// up to what is left to return on each delivered row per ERPNext commits ff83c45efe, bb77453ba8, and bc6c911436:
    /// - Groups delivered rows by component occurrence (<c>ComponentIndex</c>), so a component repeated in a bundle
    ///   fills only its own split rows.
    /// - Updates <paramref name="returnedPackedQtyByDeliveredRowId"/> in place as each return row is allocated, so
    ///   subsequent return rows in the same document take back what is left after earlier rows.
    /// </summary>
    public static Dictionary<Guid, decimal> AllocateSplitBundleReturnPackedQuantities(
        decimal returnBundleRowStockQty,
        IReadOnlyList<(int ComponentIndex, Guid DeliveredPackedRowId, decimal DeliveredQty, decimal QtyPerBundleUnit)> componentDeliveredRows,
        IDictionary<Guid, decimal> returnedPackedQtyByDeliveredRowId,
        int precision = 4)
    {
        var returnQtyByDeliveredRow = new Dictionary<Guid, decimal>();
        if (componentDeliveredRows == null || componentDeliveredRows.Count == 0)
        {
            return returnQtyByDeliveredRow;
        }

        var byOccurrence = componentDeliveredRows
            .GroupBy(r => r.ComponentIndex)
            .ToList();

        foreach (var group in byOccurrence)
        {
            var rows = group.ToList();
            if (rows.Count < 2)
            {
                continue;
            }

            var totalToReturn = Math.Round(
                Math.Abs(returnBundleRowStockQty) * rows.Sum(r => r.QtyPerBundleUnit),
                precision,
                MidpointRounding.AwayFromZero);

            foreach (var row in rows)
            {
                returnQtyByDeliveredRow[row.DeliveredPackedRowId] = 0m;
            }

            var remaining = totalToReturn;
            Guid? lastAllocatedRowId = null;
            foreach (var row in rows)
            {
                var alreadyReturned = returnedPackedQtyByDeliveredRowId != null &&
                                      returnedPackedQtyByDeliveredRowId.TryGetValue(row.DeliveredPackedRowId, out var prev)
                    ? prev
                    : 0m;
                var availableToReturn = Math.Max(0m, Math.Round(row.DeliveredQty - alreadyReturned, precision, MidpointRounding.AwayFromZero));
                var packQty = Math.Min(availableToReturn, remaining);
                if (packQty > 0m)
                {
                    returnQtyByDeliveredRow[row.DeliveredPackedRowId] = -Math.Round(packQty, precision, MidpointRounding.AwayFromZero);
                    if (returnedPackedQtyByDeliveredRowId != null)
                    {
                        returnedPackedQtyByDeliveredRowId[row.DeliveredPackedRowId] = alreadyReturned + packQty;
                    }
                    remaining = Math.Round(remaining - packQty, precision, MidpointRounding.AwayFromZero);
                    lastAllocatedRowId = row.DeliveredPackedRowId;
                }
            }

            if (remaining > 0m)
            {
                var targetRowId = lastAllocatedRowId ?? rows[0].DeliveredPackedRowId;
                var currentNeg = returnQtyByDeliveredRow.GetValueOrDefault(targetRowId, 0m);
                var updatedAbs = Math.Round(Math.Abs(currentNeg) + remaining, precision, MidpointRounding.AwayFromZero);
                returnQtyByDeliveredRow[targetRowId] = -updatedAbs;
                if (returnedPackedQtyByDeliveredRowId != null)
                {
                    var prev = returnedPackedQtyByDeliveredRowId.TryGetValue(targetRowId, out var p) ? p : 0m;
                    returnedPackedQtyByDeliveredRowId[targetRowId] = prev + remaining;
                }
            }
        }

        return returnQtyByDeliveredRow;
    }

    /// <summary>
    /// Computes the quantity-weighted delivered valuation rate for a returned packed item (or its Stock Ledger Entry)
    /// across the delivered packed rows it reverses per ERPNext commits 8bcb291efd and bd09247690:
    /// Returns <c>0m</c> (not <c>null</c>) when the delivered packed row was explicitly valued at <c>0m</c>,
    /// so callers do not fall back to another row's non-zero ledger entry.
    /// </summary>
    public static decimal? ResolveReturnedPackedItemRate(
        IReadOnlyList<(Guid ReturnAgainstPackedItemId, decimal ReturnedQty)> returnedRows,
        IReadOnlyDictionary<Guid, decimal> deliveredRateByPackedItemId,
        int precision = 4)
    {
        if (returnedRows == null || returnedRows.Count == 0 || deliveredRateByPackedItemId == null || deliveredRateByPackedItemId.Count == 0)
        {
            return null;
        }

        decimal weightedSum = 0m;
        decimal totalQty = 0m;
        var anyMatched = false;

        foreach (var row in returnedRows)
        {
            if (row.ReturnAgainstPackedItemId == Guid.Empty)
            {
                continue;
            }

            if (!deliveredRateByPackedItemId.TryGetValue(row.ReturnAgainstPackedItemId, out var deliveredRate))
            {
                continue;
            }

            anyMatched = true;
            var weight = Math.Abs(row.ReturnedQty) > 0m ? Math.Abs(row.ReturnedQty) : 1m;
            weightedSum += deliveredRate * weight;
            totalQty += weight;
        }

        if (!anyMatched || totalQty <= 0m)
        {
            return null;
        }

        return Math.Round(weightedSum / totalQty, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Filters available batch quantities by subtracting batch quantities already taken by other rows on the document
    /// (both direct <c>BatchId</c> rows and rows taking batches via a <c>SerialAndBatchBundle</c>)
    /// per ERPNext commits 61879f601b, d1afcd5a73, b54c2ca3eb, fa1a5657e9, and c3526aa253:
    /// - Includes rows in the target <paramref name="warehouseId"/> as well as rows with no warehouse assigned yet.
    /// - Counts each row at its stock quantity rounded to <paramref name="precision"/> (<c>b54c2ca3eb</c>).
    /// - Removes batches whose remaining available quantity is &lt;= 0.
    /// </summary>
    public static Dictionary<Guid, decimal> FilterAvailableBatchesTakenByDocumentRows(
        IReadOnlyDictionary<Guid, decimal> availableBatches,
        Guid warehouseId,
        IEnumerable<(Guid? WarehouseId, Guid? BatchId, decimal StockQty, IReadOnlyList<(Guid BatchId, decimal Qty)>? BundleBatchEntries)> documentRows,
        int precision = 4)
    {
        var filtered = new Dictionary<Guid, decimal>();
        if (availableBatches == null)
        {
            return filtered;
        }

        foreach (var (bId, qty) in availableBatches)
        {
            if (qty > 0m)
            {
                filtered[bId] = qty;
            }
        }

        if (documentRows == null)
        {
            return filtered;
        }

        foreach (var row in documentRows)
        {
            if (row.WarehouseId.HasValue && row.WarehouseId.Value != Guid.Empty && row.WarehouseId.Value != warehouseId)
            {
                continue;
            }

            if (row.BatchId.HasValue && row.BatchId.Value != Guid.Empty)
            {
                if (filtered.TryGetValue(row.BatchId.Value, out var avail))
                {
                    var taken = Math.Round(row.StockQty, precision, MidpointRounding.AwayFromZero);
                    var next = Math.Round(avail - taken, precision, MidpointRounding.AwayFromZero);
                    if (next <= 0m)
                        filtered.Remove(row.BatchId.Value);
                    else
                        filtered[row.BatchId.Value] = next;
                }
            }
            else if (row.BundleBatchEntries != null)
            {
                foreach (var entry in row.BundleBatchEntries)
                {
                    if (filtered.TryGetValue(entry.BatchId, out var avail))
                    {
                        var taken = Math.Round(Math.Abs(entry.Qty), precision, MidpointRounding.AwayFromZero);
                        var next = Math.Round(avail - taken, precision, MidpointRounding.AwayFromZero);
                        if (next <= 0m)
                            filtered.Remove(entry.BatchId);
                        else
                            filtered[entry.BatchId] = next;
                    }
                }
            }
        }

        return filtered;
    }

    /// <summary>
    /// Sizes the entries of a non-serialized material-transfer Serial and Batch Bundle (e.g. the in-transit package
    /// of an internal receipt or return that includes a rejected bundle) so the last entry absorbs any difference
    /// and the entries sum to the exact stock quantity posted by the voucher
    /// per ERPNext commits a9b6c77284 and 764214128a (set_entries_total_qty).
    /// </summary>
    public static List<(Guid EntryId, decimal Qty)> ResizeTransferBundleEntriesToTotalStockQty(
        IReadOnlyList<(Guid EntryId, decimal Qty)> entries,
        decimal totalPostedStockQty,
        bool hasSerialNo)
    {
        var result = new List<(Guid EntryId, decimal Qty)>();
        if (entries == null || entries.Count == 0)
        {
            return result;
        }

        if (hasSerialNo || totalPostedStockQty == 0m)
        {
            foreach (var e in entries)
            {
                result.Add((e.EntryId, Math.Abs(e.Qty)));
            }
            return result;
        }

        var priorSum = 0m;
        for (var i = 0; i < entries.Count - 1; i++)
        {
            var absQty = Math.Abs(entries[i].Qty);
            result.Add((entries[i].EntryId, absQty));
            priorSum += absQty;
        }

        var lastQty = Math.Abs(totalPostedStockQty) - priorSum;
        result.Add((entries[^1].EntryId, lastQty));
        return result;
    }

    /// <summary>
    /// Determines whether an inward Serial and Batch Entry was posted before <paramref name="currentSlePostingDateTime"/>
    /// (breaking ties on the same posting datetime by checking whether the inward bundle's own active SLE was created
    /// before <paramref name="currentSleCreationTime"/>) per ERPNext commit 995b851ba1
    /// (<c>get_posted_before_sle_condition</c> in <c>serial_batch_bundle.py</c>).
    /// </summary>
    public static bool IsBundleEntryPostedBeforeSle(
        DateTime bundleEntryPostingDateTime,
        bool hasActiveBundleSle,
        DateTime? bundleSleCreationTime,
        DateTime currentSlePostingDateTime,
        DateTime? currentSleCreationTime)
    {
        if (bundleEntryPostingDateTime < currentSlePostingDateTime)
        {
            return true;
        }

        if (bundleEntryPostingDateTime > currentSlePostingDateTime || !hasActiveBundleSle)
        {
            return false;
        }

        if (currentSleCreationTime.HasValue)
        {
            return bundleSleCreationTime.HasValue && bundleSleCreationTime.Value < currentSleCreationTime.Value;
        }

        return true;
    }

    /// <summary>
    /// Resolves the incoming valuation rate of a returned serial number or batch row during Repost Item Valuation
    /// per ERPNext commit 89ad66af48 (<c>serial_and_batch_bundle.py</c>):
    /// Only falls back to the average rate across returned serials/batches when <paramref name="matchedValuationRate"/>
    /// is <c>null</c> (<c>valuation_rate is None</c>), preserving an explicit <c>0m</c> valuation rate on a returned serial or batch.
    /// </summary>
    public static decimal ResolveRepostReturnedSerialOrBatchValuationRate(
        decimal? matchedValuationRate,
        bool throughRepostItemValuation,
        IReadOnlyCollection<decimal>? fallbackPoolRates)
    {
        if (matchedValuationRate.HasValue)
        {
            return matchedValuationRate.Value;
        }

        if (throughRepostItemValuation && fallbackPoolRates != null && fallbackPoolRates.Count > 0)
        {
            return fallbackPoolRates.Sum() / fallbackPoolRates.Count;
        }

        return 0m;
    }

    /// <summary>
    /// Resolves the incoming rate to store on a Packed Item row after its Serial and Batch Bundle is auto-picked
    /// on submit per ERPNext PR #68372 (commit 4ed5d68047) and PR #68294 (commit 5b9c476c29,
    /// <c>set_incoming_rate_from_bundle</c>):
    /// - When serial numbers are valued as a pool (<paramref name="hasSerialNo"/> and serial-no-wise valuation is
    ///   disabled via item flag or stock setting), the bundle carries no rate of its own (<c>avg_rate == 0</c>),
    ///   so the packed row keeps its <paramref name="currentIncomingRate"/>.
    /// - Otherwise sets the packed row's incoming rate from <paramref name="bundleAvgRate"/> rounded to
    ///   <paramref name="precision"/> (because validate looked up the incoming rate before serial/batch nos were picked).
    /// </summary>
    public static decimal ResolvePackedItemIncomingRateFromBundle(
        decimal currentIncomingRate,
        decimal bundleAvgRate,
        bool hasSerialNo,
        bool useSerialNoWiseValuation,
        bool disableSerialNoWiseValuationSetting = false,
        int precision = 4)
    {
        var isSerialNoValuedAsPool = hasSerialNo && (!useSerialNoWiseValuation || disableSerialNoWiseValuationSetting);
        if (isSerialNoValuedAsPool)
        {
            return currentIncomingRate;
        }

        return Math.Round(bundleAvgRate, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Resolves the absolute stock-UOM target quantity for the Serial / Batch Selector
    /// per ERPNext PR #67381 (commits da4e711c5a, 69c7afaa46 in <c>serial_no_batch_selector.js</c>):
    /// when selecting for rejected items (<paramref name="isRejected"/> is true), converts
    /// <paramref name="rejectedQty"/> into stock UOM via <paramref name="conversionFactor"/> and rounds
    /// at <paramref name="stockQtyPrecision"/>.
    /// </summary>
    public static decimal ResolveSelectorTargetStockQty(
        decimal stockQty,
        decimal transferQty,
        decimal qty,
        bool isRejected,
        decimal rejectedQty,
        decimal conversionFactor = 1m,
        int stockQtyPrecision = 4)
    {
        decimal resolved;
        if (isRejected)
        {
            var factor = conversionFactor != 0m ? conversionFactor : 1m;
            resolved = Math.Round(rejectedQty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);
        }
        else
        {
            resolved = stockQty != 0m ? stockQty : (transferQty != 0m ? transferQty : qty);
        }

        return Math.Abs(resolved);
    }

    /// <summary>
    /// Computes batch quantities already claimed by current document rows (items + packed rows + linked bundles),
    /// keyed by <c>(BatchId, WarehouseId)</c>, per ERPNext PR #66299 (<c>serial_batch_bundle_service.py: get_batches_used_in_rows</c>):
    /// rounds each direct row's quantity (<c>Qty</c> for Packed Item rows, <c>StockQty</c> for normal item rows)
    /// to <paramref name="entryQtyPrecision"/> before negating so remaining batch availability matches bundle precision.
    /// </summary>
    public static Dictionary<(Guid BatchId, Guid WarehouseId), decimal> CalculateBatchesUsedInRows(
        IEnumerable<DocumentBatchRowUsage>? documentRows,
        IEnumerable<(Guid BundleId, Guid BatchId, Guid WarehouseId, decimal Qty)>? bundleEntries = null,
        int entryQtyPrecision = 4)
    {
        var usedByBatchWarehouse = new Dictionary<(Guid BatchId, Guid WarehouseId), decimal>();
        if (documentRows == null)
        {
            return usedByBatchWarehouse;
        }

        var referencedBundleIds = new HashSet<Guid>();
        foreach (var row in documentRows)
        {
            if (row.SerialAndBatchBundleId.HasValue)
            {
                referencedBundleIds.Add(row.SerialAndBatchBundleId.Value);
            }
            else if (row.BatchId.HasValue && row.WarehouseId.HasValue)
            {
                var rawQty = row.IsPackedRow ? row.Qty : row.StockQty;
                var roundedQty = Math.Round(rawQty, entryQtyPrecision, MidpointRounding.AwayFromZero);
                var key = (row.BatchId.Value, row.WarehouseId.Value);
                usedByBatchWarehouse[key] = usedByBatchWarehouse.GetValueOrDefault(key) - roundedQty;
            }
        }

        if (referencedBundleIds.Count > 0 && bundleEntries != null)
        {
            foreach (var entry in bundleEntries)
            {
                if (!referencedBundleIds.Contains(entry.BundleId))
                {
                    continue;
                }

                var key = (entry.BatchId, entry.WarehouseId);
                usedByBatchWarehouse[key] = usedByBatchWarehouse.GetValueOrDefault(key) + entry.Qty;
            }
        }

        return usedByBatchWarehouse;
    }

    /// <summary>
    /// Determines whether the Serial and Batch selector dialog must prompt for quantity-mismatch confirmation
    /// per ERPNext PR #65669 (<c>serial_no_batch_selector.js</c>):
    /// compares the total selected entry quantity against the item row's target quantity (<paramref name="itemTargetQty"/>),
    /// NOT the dialog's transient <c>qty_to_fetch</c> input, rounded to 6 decimal places.
    /// </summary>
    public static bool RequiresSelectorQuantityMismatchConfirmation(
        decimal totalSelectedQty,
        decimal itemTargetQty)
    {
        return Math.Round(totalSelectedQty, 6, MidpointRounding.AwayFromZero)
            != Math.Round(itemTargetQty, 6, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Resolves the stock-UOM bundle quantity and warehouse for a return row's rejected/return-from-rejected
    /// Serial and Batch Bundle per ERPNext PR #66260 (<c>sales_and_purchase_return.py: get_return_bundle_qty</c>,
    /// <c>serial_batch_bundle_service.py</c>):
    /// - When <paramref name="returnQtyFromRejectedWarehouse"/> is true, uses <paramref name="stockQty"/> (not transaction <c>qty</c>)
    ///   with the row's accepted/main warehouse.
    /// - Otherwise converts <paramref name="rejectedQty"/> (transaction UOM) into stock UOM via <paramref name="conversionFactor"/>
    ///   with <paramref name="rejectedWarehouseId"/>.
    /// </summary>
    public static (decimal BundleStockQty, Guid? WarehouseId) ResolveReturnRejectedBundleQtyAndWarehouse(
        bool returnQtyFromRejectedWarehouse,
        decimal stockQty,
        decimal rejectedQty,
        decimal conversionFactor,
        Guid? warehouseId,
        Guid? rejectedWarehouseId,
        int stockQtyPrecision = 4)
    {
        if (returnQtyFromRejectedWarehouse)
        {
            return (stockQty, warehouseId);
        }

        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var rejectedStockQty = Math.Round(rejectedQty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);
        return (rejectedStockQty, rejectedWarehouseId);
    }

    /// <summary>
    /// Converts the Serial and Batch Selector bundle's total stock quantity back into the transaction
    /// row's own UOM (<c>abs(bundleTotalStockQty) / conversionFactor</c>) per ERPNext PR #67380
    /// (<c>transaction.js: show_serial_batch_selector</c>).
    /// </summary>
    public static decimal ConvertSelectorBundleQtyToRowUom(
        decimal bundleTotalStockQty,
        decimal conversionFactor,
        int qtyPrecision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        return Math.Round(Math.Abs(bundleTotalStockQty) / factor, qtyPrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Resolves the reference row link field and bundle field looked up when opening the Serial and Batch
    /// Selector on a return row per ERPNext PR #66600 (<c>serial_and_batch_bundle.py: get_reference_serial_and_batch_bundle</c>):
    /// - Checks <paramref name="rejectedQty"/> when <paramref name="isRejected"/> is true, otherwise <paramref name="qty"/>;
    ///   returns <c>null</c> if the checked qty is non-negative.
    /// - Supports all 6 returnable child DocTypes including <c>Subcontracting Receipt Item</c>.
    /// - Picks <c>rejected_serial_and_batch_bundle</c> when <paramref name="isRejected"/> or
    ///   <paramref name="returnQtyFromRejectedWarehouse"/> is true, else <c>serial_and_batch_bundle</c>.
    /// </summary>
    public static (string SourceRowField, string BundleField)? ResolveReferenceSerialAndBatchBundleField(
        string? childDocType,
        bool isRejected,
        bool returnQtyFromRejectedWarehouse,
        decimal qty,
        decimal rejectedQty)
    {
        var checkedQty = isRejected ? rejectedQty : qty;
        if (checkedQty >= 0m || string.IsNullOrWhiteSpace(childDocType))
        {
            return null;
        }

        var sourceField = childDocType.Trim() switch
        {
            "Sales Invoice Item" => "sales_invoice_item",
            "Delivery Note Item" => "dn_detail",
            "Purchase Receipt Item" => "purchase_receipt_item",
            "Purchase Invoice Item" => "purchase_invoice_item",
            "POS Invoice Item" => "pos_invoice_item",
            "Subcontracting Receipt Item" => "subcontracting_receipt_item",
            _ => null
        };

        if (sourceField == null)
        {
            return null;
        }

        var fromRejected = isRejected || returnQtyFromRejectedWarehouse;
        var bundleField = fromRejected ? "rejected_serial_and_batch_bundle" : "serial_and_batch_bundle";
        return (sourceField, bundleField);
    }

    /// <summary>
    /// Determines whether the Serial and Batch Package Selector should preserve the initial rows it opened
    /// with rather than re-fetching and replacing them per ERPNext PR #66600
    /// (<c>serial_no_batch_selector.js</c>): keeps initial rows while <paramref name="keepInitialRows"/> is true
    /// and <c>(qty, warehouse, basedOn)</c> remain unchanged.
    /// </summary>
    public static bool ShouldKeepInitialSelectorRows(
        bool keepInitialRows,
        decimal qty,
        decimal initialQty,
        Guid? warehouseId,
        Guid? initialWarehouseId,
        string? basedOn,
        string? initialBasedOn)
    {
        if (!keepInitialRows)
        {
            return false;
        }

        var resolvedWh = warehouseId ?? initialWarehouseId;
        var resolvedBasedOn = string.IsNullOrWhiteSpace(basedOn) ? initialBasedOn : basedOn;
        return qty == initialQty
            && resolvedWh == initialWarehouseId
            && string.Equals(resolvedBasedOn, initialBasedOn, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Converts a Serial and Batch Inline Editor bundle stock quantity back to the transaction row's
    /// UOM quantity per ERPNext PR #66596 (<c>serial_batch_inline_editor.js: get_sbie_row_qty</c>):
    /// - Uses <paramref name="conversionFactor"/> when the row has a stock/transfer qty field, else <c>1</c>.
    /// - Preserves <c>abs(currentRowQty)</c> when <c>Round(absRowQty * factor, stockQtyPrecision)</c> already
    ///   equals <c>Round(bundleStockQty, stockQtyPrecision)</c> so dividing back by a fractional factor never drifts.
    /// - Negates the result for return documents except Stock Entry.
    /// </summary>
    public static decimal ResolveInlineEditorRowQtyFromStockQty(
        decimal currentRowQty,
        decimal bundleStockQty,
        decimal conversionFactor,
        bool hasStockQtyField,
        bool isReturn,
        bool isStockEntry,
        int rowQtyPrecision = 4,
        int stockQtyPrecision = 4)
    {
        var effectiveFactor = hasStockQtyField && conversionFactor > 0m ? conversionFactor : 1m;
        var absRowQty = Math.Abs(currentRowQty);

        var rowQty = Math.Round(absRowQty * effectiveFactor, stockQtyPrecision, MidpointRounding.AwayFromZero)
            == Math.Round(bundleStockQty, stockQtyPrecision, MidpointRounding.AwayFromZero)
            ? absRowQty
            : Math.Round(bundleStockQty / effectiveFactor, rowQtyPrecision, MidpointRounding.AwayFromZero);

        return isReturn && !isStockEntry && rowQty != 0m ? -Math.Abs(rowQty) : rowQty;
    }

    /// <summary>
    /// Enforces warehouse select permissions when fetching auto serial/batch selector rows per ERPNext PR #66000
    /// (<c>serial_and_batch_bundle.py: get_auto_data</c> / <c>get_auto_data_rows_in_warehouses</c>):
    /// - Throws if an explicit <paramref name="requestedWarehouseId"/> is not in <paramref name="permittedWarehouseIds"/>.
    /// - Filters candidate rows to <paramref name="permittedWarehouseIds"/> and caps to <paramref name="requestedQty"/>
    ///   (count slice for serial items, greedy qty allocation for batch items).
    /// </summary>
    public static IReadOnlyList<(Guid WarehouseId, string? SerialNo, Guid? BatchId, decimal Qty)> FilterAutoSerialBatchDataByPermittedWarehouses(
        Guid? requestedWarehouseId,
        IReadOnlySet<Guid>? permittedWarehouseIds,
        IEnumerable<(Guid WarehouseId, string? SerialNo, Guid? BatchId, decimal Qty)>? candidateRows,
        bool hasSerialNo,
        decimal requestedQty)
    {
        var allowed = permittedWarehouseIds ?? new HashSet<Guid>();
        if (requestedWarehouseId.HasValue
            && requestedWarehouseId.Value != Guid.Empty
            && !allowed.Contains(requestedWarehouseId.Value))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("warehouseId", requestedWarehouseId.Value)
                .WithData("detail", "No select permission for the requested warehouse.");
        }

        if (allowed.Count == 0 || candidateRows == null)
        {
            return Array.Empty<(Guid, string?, Guid?, decimal)>();
        }

        var permittedRows = candidateRows
            .Where(r => allowed.Contains(r.WarehouseId)
                && (!requestedWarehouseId.HasValue || requestedWarehouseId.Value == Guid.Empty || r.WarehouseId == requestedWarehouseId.Value))
            .ToList();

        if (requestedQty <= 0m)
        {
            return permittedRows;
        }

        if (hasSerialNo)
        {
            return permittedRows.Take((int)Math.Truncate(requestedQty)).ToList();
        }

        var selected = new List<(Guid WarehouseId, string? SerialNo, Guid? BatchId, decimal Qty)>();
        var remaining = requestedQty;
        foreach (var row in permittedRows)
        {
            if (remaining <= 0m)
            {
                break;
            }

            if (row.Qty <= 0m)
            {
                continue;
            }

            var take = Math.Min(row.Qty, remaining);
            selected.Add((row.WarehouseId, row.SerialNo, row.BatchId, take));
            remaining -= take;
        }

        return selected;
    }

    /// <summary>
    /// Combines primary item rows and Product Bundle packed item rows for batch/serial field
    /// validation per ERPNext PR #69178 (<c>SerialBatchBundleService</c>), because packed rows
    /// using direct batch fields only receive their bundle at submit time.
    /// </summary>
    public static IReadOnlyList<TRow> CollectRowsForBatchFieldValidation<TRow>(
        IEnumerable<TRow>? itemRows,
        IEnumerable<TRow>? packedRows)
    {
        var result = new List<TRow>();
        if (itemRows != null) result.AddRange(itemRows);
        if (packedRows != null) result.AddRange(packedRows);
        return result;
    }

    /// <summary>
    /// Resolves primary and included Serial and Batch Bundle IDs when returning stock to an internal
    /// source warehouse per ERPNext PR #69497 (<c>buying_controller.py: get_returned_source_package</c>):
    /// when returning ONLY rejected qty (<paramref name="acceptedBundleId"/> is null), promotes
    /// <paramref name="rejectedBundleId"/> to the primary package with no secondary include bundle.
    /// </summary>
    public static (Guid? PrimaryBundleId, Guid? IncludeBundleId) ResolveReturnedSourceBundles(
        Guid? acceptedBundleId,
        Guid? rejectedBundleId)
    {
        if (!acceptedBundleId.HasValue || acceptedBundleId.Value == Guid.Empty)
        {
            return (rejectedBundleId, null);
        }

        return (acceptedBundleId, rejectedBundleId);
    }

    /// <summary>
    /// Resolves <c>VoucherDetailId</c> when cloning an outward Serial and Batch Bundle for a material
    /// or internal transfer per ERPNext PR #69228 (<c>stock_controller.py: make_bundle_for_material_transfer</c>):
    /// clears <paramref name="existingVoucherDetailId"/> when the target <paramref name="targetVoucherType"/>
    /// differs from the source <paramref name="sourceVoucherType"/>.
    /// </summary>
    public static Guid? ResolveClonedTransferVoucherDetailId(
        string? sourceVoucherType,
        string? targetVoucherType,
        Guid? existingVoucherDetailId)
    {
        return string.Equals(sourceVoucherType, targetVoucherType, StringComparison.OrdinalIgnoreCase)
            ? existingVoucherDetailId
            : null;
    }

    /// <summary>
    /// Aggregates serial numbers and batch quantities already received by earlier submitted End Transit
    /// Stock Entries per ERPNext PR #69814 (<c>stock_entry.py: get_serial_batch_received_from_transit</c>).
    /// When an entry carries a serial number it is tracked in <see cref="TransitReceivedSummary.SerialNos"/>;
    /// otherwise its absolute quantity is accumulated under <see cref="TransitReceivedSummary.BatchQty"/>.
    /// </summary>
    public static TransitReceivedSummary AggregateReceivedFromTransit(
        IEnumerable<(string? SerialNo, string? BatchNo, decimal Qty)>? receivedEntries)
    {
        var serialNos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var batchQty = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        if (receivedEntries != null)
        {
            foreach (var entry in receivedEntries)
            {
                if (!string.IsNullOrWhiteSpace(entry.SerialNo))
                {
                    serialNos.Add(entry.SerialNo.Trim());
                }
                else if (!string.IsNullOrWhiteSpace(entry.BatchNo))
                {
                    var key = entry.BatchNo.Trim();
                    batchQty[key] = batchQty.GetValueOrDefault(key, 0m) + Math.Abs(entry.Qty);
                }
            }
        }

        return new TransitReceivedSummary(serialNos, batchQty);
    }

    /// <summary>
    /// Filters an outward transit bundle down to only the serial numbers and batch quantities still in transit
    /// per ERPNext PR #69814 (<c>stock_controller.py: make_bundle_for_material_transfer</c> and
    /// <c>remove_batch_qty</c>): removes already-received serial numbers, deducts already-received batch
    /// quantities sequentially (dropping depleted rows), and re-indexes remaining entries starting from 1.
    /// </summary>
    public static IReadOnlyList<TransitBundleEntry> FilterRemainingTransitBundleEntries(
        IEnumerable<TransitBundleEntry>? sourceEntries,
        IEnumerable<string>? excludeSerialNos = null,
        IDictionary<string, decimal>? excludeBatchQty = null,
        int precision = 6)
    {
        if (sourceEntries == null)
            return Array.Empty<TransitBundleEntry>();

        var excludedSerialSet = excludeSerialNos != null
            ? new HashSet<string>(
                excludeSerialNos.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
                StringComparer.OrdinalIgnoreCase)
            : null;

        var remainingBatchExclusions = excludeBatchQty != null
            ? new Dictionary<string, decimal>(
                excludeBatchQty
                    .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && kv.Value > 0m)
                    .Select(kv => new KeyValuePair<string, decimal>(kv.Key.Trim(), kv.Value)),
                StringComparer.OrdinalIgnoreCase)
            : null;

        var surviving = new List<TransitBundleEntry>();

        foreach (var row in sourceEntries)
        {
            if (excludedSerialSet != null
                && !string.IsNullOrWhiteSpace(row.SerialNo)
                && excludedSerialSet.Contains(row.SerialNo.Trim()))
            {
                continue;
            }

            var qty = Math.Abs(row.Qty);
            if (remainingBatchExclusions != null
                && string.IsNullOrWhiteSpace(row.SerialNo)
                && !string.IsNullOrWhiteSpace(row.BatchNo))
            {
                var batchKey = row.BatchNo.Trim();
                if (remainingBatchExclusions.TryGetValue(batchKey, out var toExclude) && toExclude > 0m)
                {
                    var used = Math.Min(qty, toExclude);
                    remainingBatchExclusions[batchKey] = toExclude - used;
                    qty = Math.Round(qty - used, precision, MidpointRounding.AwayFromZero);
                }
            }

            if (qty <= 0m)
                continue;

            surviving.Add(row with { Idx = surviving.Count + 1, Qty = qty });
        }

        return surviving;
    }

    /// <summary>Default UTF-8 byte budget per serial-number regex batch (under DB ~30 KB regex limit, ERPNext PR #70316).</summary>
    public const int DefaultSerialNoRegexBatchBytes = 10_000;

    /// <summary>Regex template for legacy newline-delimited SLE serial_no text lookup (ERPNext PR #70316).</summary>
    public const string LegacySleSerialNoPatternTemplate = @"\n({0})\n";

    /// <summary>Regex template for legacy inventory dimension SLE serial_no check (ERPNext PR #70355).</summary>
    public const string LegacyInventoryDimensionSerialNoPatternTemplate = @"[\n,][[:space:]]*({0})[[:space:]]*[\n,]";

    /// <summary>
    /// Splits regex-escaped serial numbers into UTF-8 byte-bounded batches so legacy SLE regex
    /// lookups never exceed database pattern limits per ERPNext PR #70316 (<c>get_regex_batches</c>)
    /// and PR #70355.
    /// </summary>
    public static List<List<string>> GetSerialNoRegexBatches(
        IEnumerable<string?>? serialNos,
        int maxBatchBytes = DefaultSerialNoRegexBatchBytes)
    {
        var result = new List<List<string>>();
        if (serialNos == null)
        {
            return result;
        }

        var limit = maxBatchBytes > 0 ? maxBatchBytes : DefaultSerialNoRegexBatchBytes;
        var currentBatch = new List<string>();
        var currentBytes = 0;

        foreach (var raw in serialNos)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var escaped = Regex.Escape(raw.Trim());
            var escapedBytes = Encoding.UTF8.GetByteCount(escaped);

            if (currentBatch.Count > 0 && currentBytes + escapedBytes > limit)
            {
                result.Add(currentBatch);
                currentBatch = new List<string>();
                currentBytes = 0;
            }

            currentBatch.Add(escaped);
            currentBytes += escapedBytes + 1; // +1 for '|' separator
        }

        if (currentBatch.Count > 0)
        {
            result.Add(currentBatch);
        }

        return result;
    }

    /// <summary>
    /// Builds chunked regex patterns for legacy SLE <c>serial_no</c> text matching per ERPNext
    /// PR #70316 (<c>get_legacy_serial_no_condition</c>) and PR #70355 (inventory dimension check).
    /// </summary>
    public static List<string> BuildLegacySerialNoRegexPatterns(
        IEnumerable<string?>? serialNos,
        string patternTemplate = LegacySleSerialNoPatternTemplate,
        int maxBatchBytes = DefaultSerialNoRegexBatchBytes)
    {
        var batches = GetSerialNoRegexBatches(serialNos, maxBatchBytes);
        return batches
            .Select(batch => string.Format(patternTemplate, string.Join("|", batch)))
            .ToList();
    }

    /// <summary>
    /// Returns deduplicated batch numbers to query for non-batchwise valuation on inward Serial and Batch
    /// Bundles per ERPNext PR #70346 (<c>BundleValuation</c>):
    /// skips querying completely when valuation method is neither FIFO nor LIFO or when no batch numbers exist.
    /// </summary>
    public static List<string> GetNonBatchwiseValuationCandidateBatchNumbers(
        IEnumerable<string?>? entryBatchNos,
        ValuationMethod valuationMethod)
    {
        if (entryBatchNos == null || valuationMethod is not (ValuationMethod.FIFO or ValuationMethod.LIFO))
        {
            return new List<string>();
        }

        return entryBatchNos
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => b!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Computes each depleted batch's latest valuation rate from prior ledger entries per ERPNext PR #70408
    /// (commit <c>b063701202</c>, <c>BatchNoValuation.get_last_batch_rates</c>):
    /// - Filters to submitted, non-cancelled <c>Inward</c>/<c>Outward</c> entries excluding <c>Pick List</c>
    ///   with non-zero <c>Qty</c> posted prior to the current ledger entry.
    /// - Orders by <c>PostingDateTime</c> desc, then <c>SleCreationTime ?? EntryCreationTime</c> desc
    ///   (unconsolidated POS Invoices without an SLE fall back to the entry's own creation timestamp).
    /// - Returns <c>|StockValueDifference / Qty|</c> for each batch's newest qualifying entry.
    /// </summary>
    public static Dictionary<string, decimal> GetLastBatchRates(
        IEnumerable<string> emptyBatchNos,
        IEnumerable<BatchValuationLedgerRow> historyEntries,
        DateTime? currentPostingDateTime = null,
        DateTime? currentCreationTime = null,
        string? excludeVoucherType = null,
        Guid? excludeVoucherId = null,
        Guid? excludeVoucherDetailId = null)
    {
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (emptyBatchNos == null || historyEntries == null)
            return result;

        var targetBatches = emptyBatchNos
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => b.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (targetBatches.Count == 0)
            return result;

        var qualifying = historyEntries
            .Where(e =>
                !string.IsNullOrWhiteSpace(e.BatchNo)
                && targetBatches.Contains(e.BatchNo.Trim())
                && e.IsSubmitted
                && !e.IsCancelled
                && (string.Equals(e.TypeOfTransaction, "Inward", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.TypeOfTransaction, "Outward", StringComparison.OrdinalIgnoreCase))
                && !string.Equals(e.VoucherType, "Pick List", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(e.VoucherType, "PickList", StringComparison.OrdinalIgnoreCase)
                && e.Qty != 0m
                && (!excludeVoucherDetailId.HasValue || e.VoucherDetailId != excludeVoucherDetailId.Value)
                && (!excludeVoucherId.HasValue
                    || excludeVoucherDetailId.HasValue
                    || e.VoucherId != excludeVoucherId.Value
                    || (!string.IsNullOrWhiteSpace(excludeVoucherType)
                        && !string.Equals(e.VoucherType, excludeVoucherType, StringComparison.OrdinalIgnoreCase)))
                && (!currentPostingDateTime.HasValue
                    || e.PostingDateTime < currentPostingDateTime.Value
                    || (e.PostingDateTime == currentPostingDateTime.Value
                        && (!currentCreationTime.HasValue
                            || (e.SleCreationTime ?? e.EntryCreationTime) < currentCreationTime.Value))))
            .OrderByDescending(e => e.PostingDateTime)
            .ThenByDescending(e => e.SleCreationTime ?? e.EntryCreationTime);

        foreach (var entry in qualifying)
        {
            var key = entry.BatchNo.Trim();
            if (!result.ContainsKey(key))
            {
                result[key] = Math.Abs(entry.StockValueDifference / entry.Qty);
            }
        }

        return result;
    }

    /// <summary>
    /// Resolves a batch's average valuation rate per ERPNext PR #70408 (<c>BatchNoValuation.set_stock_value_difference</c>):
    /// uses <c>stockValueDifference / availableQty</c> when stock remains, otherwise falls back to the batch's
    /// latest known historical rate (or <c>0</c> if none exists).
    /// </summary>
    public static decimal ResolveBatchAverageRate(
        string batchNo,
        decimal availableQty,
        decimal stockValueDifference,
        IReadOnlyDictionary<string, decimal>? lastBatchRates)
    {
        if (availableQty != 0m)
        {
            return stockValueDifference / availableQty;
        }

        if (!string.IsNullOrWhiteSpace(batchNo)
            && lastBatchRates != null
            && lastBatchRates.TryGetValue(batchNo.Trim(), out var lastRate))
        {
            return lastRate;
        }

        return 0m;
    }

    /// <summary>
    /// Aggregates un-consolidated POS Invoice batch reservations in stock UOM per
    /// ERPNext PR #70644 (commit 9ced1803dd, <c>get_reserved_batches_for_pos</c>):
    /// - Rows linked to a <c>SerialAndBatchBundleId</c> are resolved through their bundle ledger entries
    ///   (regardless of <c>UseSerialBatchFields</c>).
    /// - Legacy rows without a bundle aggregate <c>-StockQty</c> (stock UOM, never transaction <c>Qty</c>)
    ///   keyed by <c>(BatchNo, WarehouseId)</c>.
    /// </summary>
    public static (List<Guid> BundleIdsToQuery, Dictionary<(string BatchNo, Guid WarehouseId), decimal> ReservedBatchQtyInStockUom)
        AggregatePosReservedBatchesInStockUom(
            IEnumerable<PosBatchReservationRow>? posInvoiceRows,
            IReadOnlySet<string>? batchNoFilter = null)
    {
        var bundleIds = new List<Guid>();
        var reserved = new Dictionary<(string BatchNo, Guid WarehouseId), decimal>();

        if (posInvoiceRows == null)
        {
            return (bundleIds, reserved);
        }

        foreach (var row in posInvoiceRows)
        {
            if (row.SerialAndBatchBundleId.HasValue && row.SerialAndBatchBundleId.Value != Guid.Empty)
            {
                bundleIds.Add(row.SerialAndBatchBundleId.Value);
                continue;
            }

            if (string.IsNullOrWhiteSpace(row.BatchNo) || !row.WarehouseId.HasValue || row.WarehouseId.Value == Guid.Empty)
            {
                continue;
            }

            var batchNo = row.BatchNo.Trim();
            if (batchNoFilter != null && batchNoFilter.Count > 0 && !batchNoFilter.Contains(batchNo))
            {
                continue;
            }

            var key = (batchNo, row.WarehouseId.Value);
            var delta = row.StockQty * -1m;
            reserved[key] = reserved.TryGetValue(key, out var existing) ? existing + delta : delta;
        }

        return (bundleIds, reserved);
    }

    /// <summary>
    /// Determines whether a source transaction row's legacy serial/batch fields are complete enough
    /// to copy directly onto a return row (ERPNext PR #70645 / <c>sales_and_purchase_return.py: has_complete_serial_batch_fields</c>):
    /// returns <c>true</c> if <paramref name="serialNo"/> is present, <c>false</c> if <paramref name="batchNo"/>
    /// is also missing, and <c>!itemHasSerialNo</c> when only <paramref name="batchNo"/> is present.
    /// </summary>
    public static bool HasCompleteSerialBatchFields(
        string? serialNo,
        string? batchNo,
        bool itemHasSerialNo)
    {
        if (!string.IsNullOrWhiteSpace(serialNo))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(batchNo))
        {
            return false;
        }

        return !itemHasSerialNo;
    }

    /// <summary>
    /// Resolves whether a return row created from a bundled source row should keep legacy
    /// <c>UseSerialBatchFields</c> or clear legacy fields and fall back to bundle-based return
    /// so delivered serial numbers of a serial-and-batch item are not dropped (ERPNext PR #70645).
    /// </summary>
    public static ReturnSerialBatchModeResult ResolveReturnSerialBatchMode(
        Guid? sourceSerialAndBatchBundleId,
        bool sourceUseSerialBatchFields,
        string? sourceSerialNo,
        string? sourceBatchNo,
        bool itemHasSerialNo)
    {
        var hasBundle = sourceSerialAndBatchBundleId.HasValue && sourceSerialAndBatchBundleId.Value != Guid.Empty;
        if (hasBundle
            && sourceUseSerialBatchFields
            && !HasCompleteSerialBatchFields(sourceSerialNo, sourceBatchNo, itemHasSerialNo))
        {
            return new ReturnSerialBatchModeResult(UseSerialBatchFields: false, SerialNo: null, BatchNo: null);
        }

        return new ReturnSerialBatchModeResult(
            UseSerialBatchFields: sourceUseSerialBatchFields,
            SerialNo: sourceSerialNo,
            BatchNo: sourceBatchNo);
    }

    /// <summary>
    /// Resolves the effective creation timestamp of a Serial and Batch Bundle row for ledger ordering
    /// per ERPNext PR #71067 (<c>batch_stock.py: set_ledger_creation</c>):
    /// a bundle saved in draft predates its posted Stock Ledger Entry, so use the SLE's creation time
    /// whenever an active SLE exists for that bundle.
    /// </summary>
    public static DateTime ResolveBundleLedgerCreationTime(
        Guid bundleId,
        DateTime bundleCreationTime,
        IReadOnlyDictionary<Guid, DateTime>? sleCreationByBundleId)
    {
        if (sleCreationByBundleId != null && sleCreationByBundleId.TryGetValue(bundleId, out var sleCreation))
        {
            return sleCreation;
        }

        return bundleCreationTime;
    }

    /// <summary>
    /// Validates that cancelling a backdated <c>Inward</c> Serial and Batch Bundle does not leave
    /// any subsequent batch transaction with a negative running balance per ERPNext PR #71067
    /// (<c>batch_stock.py: on_cancel -> validate_future_batch_quantity</c>).
    /// Remaining ledger rows are ordered by <c>(PostingDateTime, EffectiveCreationTime, BundleId)</c>
    /// using SLE creation timestamps via <see cref="ResolveBundleLedgerCreationTime"/>.
    /// </summary>
    public static void ValidateInwardBundleCancellationFutureBatchBalance(
        Guid cancellingBundleId,
        DateTime cancellingPostingDateTime,
        IEnumerable<InwardBatchCancellationEntry>? entries,
        IReadOnlyDictionary<Guid, DateTime>? sleCreationByBundleId = null,
        int precision = 4)
    {
        if (entries == null)
        {
            return;
        }

        var allEntries = entries.ToList();
        var affectedKeys = allEntries
            .Where(e => e.BundleId == cancellingBundleId && e.Qty > 0m)
            .Select(e => (e.BatchId, e.WarehouseId))
            .ToHashSet();

        if (affectedKeys.Count == 0)
        {
            return;
        }

        var remaining = allEntries
            .Where(e => e.BundleId != cancellingBundleId && affectedKeys.Contains((e.BatchId, e.WarehouseId)))
            .GroupBy(e => (e.BatchId, e.WarehouseId));

        foreach (var group in remaining)
        {
            var ordered = group
                .OrderBy(e => e.PostingDateTime)
                .ThenBy(e => ResolveBundleLedgerCreationTime(e.BundleId, e.BundleCreationTime, sleCreationByBundleId))
                .ThenBy(e => e.BundleId)
                .ToList();

            decimal runningQty = 0m;
            foreach (var row in ordered)
            {
                runningQty += row.Qty;
                if (row.PostingDateTime >= cancellingPostingDateTime
                    && Math.Round(runningQty, precision, MidpointRounding.AwayFromZero) < 0m)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                        .WithData("batchId", group.Key.BatchId)
                        .WithData("warehouseId", group.Key.WarehouseId)
                        .WithData("postingDateTime", row.PostingDateTime)
                        .WithData("shortageQty", Math.Abs(Math.Round(runningQty, precision, MidpointRounding.AwayFromZero)))
                        .WithData("detail", $"Cancelling inward bundle {cancellingBundleId} would cause negative stock for batch {group.Key.BatchId} in warehouse {group.Key.WarehouseId} on {row.PostingDateTime:O}.");
                }
            }
        }
    }

    private static readonly HashSet<string> ReservedBatchCheckedVoucherTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DeliveryNote",
        "Delivery Note",
        "SalesInvoice",
        "Sales Invoice",
        "StockEntry",
        "Stock Entry",
        "StockReconciliation",
        "Stock Reconciliation",
        // Per ERPNext PR #71876: purchase returns cannot take a batch reserved for a Sales Order
        "PurchaseReceipt",
        "Purchase Receipt",
        "PurchaseInvoice",
        "Purchase Invoice",
    };

    /// <summary>
    /// Returns the <c>(BatchId, WarehouseId)</c> pairs that the voucher reduces, net of its inward entries
    /// (ERPNext PR #71611 &amp; PR #71612 / <c>SerialBatchValidationService.get_outward_batch_keys</c>).
    /// Vouchers that do not net-reduce a batch in a warehouse are excluded.
    /// </summary>
    public static HashSet<(Guid BatchId, Guid WarehouseId)> GetOutwardBatchKeys(
        IEnumerable<VoucherBatchBundleEntry>? voucherEntries)
    {
        var keys = new HashSet<(Guid BatchId, Guid WarehouseId)>();
        if (voucherEntries == null)
        {
            return keys;
        }

        foreach (var group in voucherEntries
            .Where(e => e.IsSubmitted && e.BatchId != Guid.Empty && e.WarehouseId != Guid.Empty)
            .GroupBy(e => (e.BatchId, e.WarehouseId)))
        {
            if (group.Sum(e => e.Qty) < 0m)
            {
                keys.Add(group.Key);
            }
        }

        return keys;
    }

    /// <summary>
    /// Computes the lowest quantity of <paramref name="batchId"/> in <paramref name="warehouseId"/>
    /// at <paramref name="fromDateTime"/> and after each subsequent voucher in ledger order
    /// (<c>PostingDateTime</c>, then <c>Min(SleCreationTime)</c>)
    /// per ERPNext PR #71611 (<c>get_lowest_batch_qty_after</c>).
    /// </summary>
    public static decimal GetLowestBatchQtyAfter(
        Guid batchId,
        Guid warehouseId,
        DateTime fromDateTime,
        decimal balanceAtFromDateTime,
        IEnumerable<FutureBatchLedgerMovement>? futureMovements)
    {
        var qty = balanceAtFromDateTime;
        var lowestQty = balanceAtFromDateTime;

        if (futureMovements == null)
        {
            return lowestQty;
        }

        var orderedVoucherDeltas = futureMovements
            .Where(m => !m.IsCancelled
                && m.PostingDateTime > fromDateTime
                && m.BatchId == batchId
                && m.WarehouseId == warehouseId)
            .GroupBy(m => (m.PostingDateTime, VoucherType: m.VoucherType ?? string.Empty, m.VoucherId))
            .Select(g => new
            {
                g.Key.PostingDateTime,
                MinCreation = g.Min(x => x.SleCreationTime),
                DeltaQty = g.Sum(x => x.Qty),
            })
            .OrderBy(x => x.PostingDateTime)
            .ThenBy(x => x.MinCreation)
            .ToList();

        foreach (var step in orderedVoucherDeltas)
        {
            qty += step.DeltaQty;
            if (qty < lowestQty)
            {
                lowestQty = qty;
            }
        }

        return lowestQty;
    }

    /// <summary>
    /// Validates that submitting an outward stock voucher does not drop any reserved batch below its
    /// outstanding reserved quantity at <c>max(voucherPostingDateTime, currentDateTime)</c> or after
    /// any subsequent voucher in ledger order, scoped only to <c>(BatchId, WarehouseId)</c> pairs
    /// net-reduced by the voucher and excluding reservations owned by <paramref name="ownVoucherIds"/>
    /// (ERPNext PR #71611 &amp; PR #71612 / <c>SerialBatchValidationService.validate_reserved_batches</c>).
    /// </summary>
    public static void ValidateReservedBatchConflict(
        string voucherType,
        DateTime voucherPostingDateTime,
        DateTime currentDateTime,
        IEnumerable<VoucherBatchBundleEntry>? voucherEntries,
        IEnumerable<ReservedBatchAllocationSnapshot>? reservations,
        IReadOnlyDictionary<(Guid BatchId, Guid WarehouseId), decimal>? balanceAtCheckStartByKey,
        IEnumerable<FutureBatchLedgerMovement>? futureMovements = null,
        IReadOnlyCollection<Guid>? ownVoucherIds = null,
        int precision = 4)
    {
        if (string.IsNullOrWhiteSpace(voucherType) || !ReservedBatchCheckedVoucherTypes.Contains(voucherType))
        {
            return;
        }

        var outwardKeys = GetOutwardBatchKeys(voucherEntries);
        if (outwardKeys.Count == 0 || reservations == null)
        {
            return;
        }

        var ownSet = ownVoucherIds != null ? new HashSet<Guid>(ownVoucherIds) : null;
        var outstandingByKey = new Dictionary<(Guid BatchId, Guid WarehouseId), decimal>();

        foreach (var res in reservations)
        {
            var key = (res.BatchId, res.WarehouseId);
            if (!outwardKeys.Contains(key))
            {
                continue;
            }

            if (ownSet != null && res.VoucherId != Guid.Empty && ownSet.Contains(res.VoucherId))
            {
                continue;
            }

            var outstanding = res.ReservedQty - res.DeliveredQty;
            if (outstanding <= 0m)
            {
                continue;
            }

            outstandingByKey[key] = outstandingByKey.GetValueOrDefault(key, 0m) + outstanding;
        }

        if (outstandingByKey.Count == 0)
        {
            return;
        }

        // Reservations are current: check from now, or from the voucher's posting time if it is later.
        var fromDateTime = voucherPostingDateTime > currentDateTime ? voucherPostingDateTime : currentDateTime;
        var futureList = futureMovements?.ToList();

        foreach (var (key, reservedQty) in outstandingByKey)
        {
            var roundedReserved = Math.Round(reservedQty, precision, MidpointRounding.AwayFromZero);
            if (roundedReserved <= 0m)
            {
                continue;
            }

            var balanceAtFrom = balanceAtCheckStartByKey != null && balanceAtCheckStartByKey.TryGetValue(key, out var bal)
                ? bal
                : 0m;

            var lowestQty = GetLowestBatchQtyAfter(key.BatchId, key.WarehouseId, fromDateTime, balanceAtFrom, futureList);
            var roundedLowest = Math.Round(lowestQty, precision, MidpointRounding.AwayFromZero);

            if (roundedLowest < roundedReserved)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                    .WithData("batchId", key.BatchId)
                    .WithData("warehouseId", key.WarehouseId)
                    .WithData("reservedQty", roundedReserved)
                    .WithData("availableQty", roundedLowest)
                    .WithData("fromDateTime", fromDateTime)
                    .WithData("detail", $"Reserved Batch Conflict: Batch {key.BatchId} in warehouse {key.WarehouseId} would drop to {roundedLowest}, below reserved quantity {roundedReserved}.");
            }
        }
    }

    /// <summary>
    /// Resolves a <c>Packed Item</c> row's <c>incoming_rate</c> from the Serial and Batch Bundle
    /// picked on submit per ERPNext PR #68170 (<c>packed_item.py: set_incoming_rate_from_bundle</c>):
    /// uses <c>Round(bundleAvgRate, precision)</c> unless serial-no-wise valuation is disabled
    /// (pooled serial numbers carry no individual rate of their own).
    /// </summary>
    public static decimal ResolvePackedItemIncomingRateFromBundle(
        decimal bundleAvgRate,
        bool serialNoWiseValuationDisabled,
        decimal existingIncomingRate,
        int precision = 4)
    {
        if (serialNoWiseValuationDisabled)
        {
            return existingIncomingRate;
        }

        return Math.Round(bundleAvgRate, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes the resized stock-UOM quantity for a single-entry Serial and Batch package on a draft
    /// internal receipt when the row's quantity or UOM changes per ERPNext PR #66827 (commit c8f96d33d0,
    /// <c>buying_controller.py: set_serial_and_batch_bundle</c>).
    /// Returns <c>null</c> when the package does not have exactly one entry (multi-entry packages are
    /// not auto-resized).
    /// </summary>
    public static decimal? CalculateDraftInternalReceiptSinglePackageStockQty(
        decimal rowQty,
        decimal conversionFactor,
        int packageEntryCount,
        int stockQtyPrecision = 4)
    {
        if (packageEntryCount != 1)
        {
            return null;
        }

        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        return Math.Round(rowQty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Returns <c>true</c> when outward batch negative-stock validation on a Serial and Batch Bundle
    /// should be deferred to the parent voucher after its inward rows are posted per ERPNext commit
    /// c50f56b44a (<c>BundleBatchStock.is_checked_by_voucher</c>):
    /// - Always deferred for <c>Stock Reconciliation</c>.
    /// - Deferred for <c>Stock Entry</c> during submit (e.g. backdated Repack of a batch into itself).
    /// </summary>
    public static bool ShouldDeferOutwardBatchValidationToVoucher(string? voucherType, bool isSubmitted)
    {
        if (string.IsNullOrWhiteSpace(voucherType))
        {
            return false;
        }

        var normalized = voucherType.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        if (string.Equals(normalized, "StockReconciliation", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return isSubmitted && string.Equals(normalized, "StockEntry", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves serial numbers and batches that are unchanged across a Stock Reconciliation row and may be
    /// ignored when checking for future transactions per ERPNext PR #72314 (commits 81195f6bd5 &amp; 9e0e7ecdca,
    /// <c>BundleFutureTransactions.get_ignore_serial_batch_for_stock_reco</c> &amp; <c>get_stock_reco_details</c>):
    /// - When cancelling a Stock Reconciliation, only <c>newSerialNos ∩ currentSerialNos</c> are ignored;
    ///   serial numbers REMOVED by the reconciliation (present in <paramref name="currentBundleSerialNos"/>
    ///   but absent from the reconciled inward bundle) are NOT ignored so cancellation is blocked if those
    ///   serial numbers were used in later transactions.
    /// - If cancellation already cleared the row's <c>SerialAndBatchBundleId</c> link, callers pass the
    ///   submitted Inward bundle's serial numbers via <paramref name="fallbackInwardBundleSerialNos"/>.
    /// </summary>
    public static (HashSet<string> IgnoreSerialNos, HashSet<string> IgnoreBatchNos) GetIgnoredSerialsAndBatchesForStockReconciliation(
        bool hasSerialNo,
        bool hasBatchNo,
        bool isCancelled,
        IEnumerable<string>? currentBundleSerialNos,
        IEnumerable<string>? newBundleSerialNos,
        IEnumerable<string>? currentBundleBatchNos = null,
        IEnumerable<string>? newBundleBatchNos = null,
        IEnumerable<string>? fallbackInwardBundleSerialNos = null)
    {
        var currentSerials = new HashSet<string>(
            (currentBundleSerialNos ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var currentBatches = new HashSet<string>(
            (currentBundleBatchNos ?? Array.Empty<string>()).Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => b.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var resolvedNewSerialSource = newBundleSerialNos != null && newBundleSerialNos.Any()
            ? newBundleSerialNos
            : fallbackInwardBundleSerialNos;
        var newSerials = hasSerialNo
            ? new HashSet<string>(
                (resolvedNewSerialSource ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
                StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (isCancelled)
        {
            var keptSerials = new HashSet<string>(newSerials, StringComparer.OrdinalIgnoreCase);
            keptSerials.IntersectWith(currentSerials);
            return (keptSerials, currentBatches);
        }

        var newBatches = !hasSerialNo && hasBatchNo
            ? new HashSet<string>(
                (newBundleBatchNos ?? Array.Empty<string>()).Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => b.Trim()),
                StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var intersectedSerials = new HashSet<string>(newSerials, StringComparer.OrdinalIgnoreCase);
        intersectedSerials.IntersectWith(currentSerials);

        var intersectedBatches = new HashSet<string>(newBatches, StringComparer.OrdinalIgnoreCase);
        intersectedBatches.IntersectWith(currentBatches);

        return (intersectedSerials, intersectedBatches);
    }

    /// <summary>
    /// Formats the error message listing serial numbers or batches that exist in later transactions
    /// per ERPNext PR #72314 (commit a58acec563, <c>BundleFutureTransactions.get_future_entries_message</c>).
    /// Distinguishes all-Stock-Reconciliation future entries, cancellation blocks, and backdated post blocks,
    /// naming every conflicting serial/batch and its later transaction.
    /// </summary>
    public static string BuildFutureTransactionErrorMessage(
        bool hasSerialNo,
        bool isCancelled,
        IReadOnlyList<(string Number, string VoucherType, string VoucherNo)> futureEntries)
    {
        if (futureEntries == null || futureEntries.Count == 0)
        {
            return string.Empty;
        }

        var label = hasSerialNo ? "Serial Nos" : "Batches";
        var allStockReco = futureEntries.All(e =>
            string.Equals(e.VoucherType?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim(),
                "StockReconciliation", StringComparison.OrdinalIgnoreCase));

        string header;
        if (allStockReco)
        {
            header = "Since the stock reconciliation exists for future dates, cancel it first. For Serial/Batch, if you want to make a backdated transaction, avoid using stock reconciliation.";
        }
        else if (isCancelled)
        {
            header = $"You cannot cancel this transaction because the {label} below are used in later transactions. Cancel those transactions first.";
        }
        else
        {
            header = $"You cannot post this backdated transaction because the {label} below are used in later transactions. Cancel those transactions first, or post this transaction after them.";
        }

        var details = string.Join(", ", futureEntries.Select(e => $"{e.Number} in {e.VoucherType} {e.VoucherNo}"));
        return $"{header} ({details})";
    }

    /// <summary>
    /// Computes per-<c>(BatchId, WarehouseId)</c> own-voucher IDs as the INTERSECTION of source order IDs
    /// across every outward row consuming that batch in that warehouse per ERPNext PR #71865
    /// (<c>SerialBatchValidationService.get_own_vouchers</c>).
    /// Prevents a multi-order Delivery Note or Sales Invoice fulfilling SO-1 and SO-2 from consuming a
    /// batch reserved exclusively for SO-1 on SO-2's row.
    /// </summary>
    public static Dictionary<(Guid BatchId, Guid WarehouseId), HashSet<Guid>> ResolveOwnVouchersPerOutwardBatchKey(
        IEnumerable<OutwardBatchRowUsage>? outwardRows)
    {
        var result = new Dictionary<(Guid BatchId, Guid WarehouseId), HashSet<Guid>>();
        if (outwardRows == null)
        {
            return result;
        }

        foreach (var group in outwardRows
            .Where(r => r.IsSubmitted && r.BatchId != Guid.Empty && r.WarehouseId != Guid.Empty)
            .GroupBy(r => (r.BatchId, r.WarehouseId)))
        {
            if (group.Sum(r => r.Qty) >= 0m)
            {
                continue;
            }

            var outwardRowVouchers = group
                .Where(r => r.Qty < 0m)
                .Select(r => new HashSet<Guid>((r.LinkedOrderIds ?? Array.Empty<Guid>()).Where(id => id != Guid.Empty)))
                .ToList();

            if (outwardRowVouchers.Count == 0)
            {
                result[group.Key] = new HashSet<Guid>();
                continue;
            }

            var intersection = new HashSet<Guid>(outwardRowVouchers[0]);
            for (int i = 1; i < outwardRowVouchers.Count; i++)
            {
                intersection.IntersectWith(outwardRowVouchers[i]);
            }

            result[group.Key] = intersection;
        }

        return result;
    }

    /// <summary>
    /// Row-aware reserved batch conflict check combining PR #71876 (Purchase Returns) and PR #71865
    /// (per-batch-warehouse intersection of own vouchers across outward rows).
    /// </summary>
    public static void ValidateReservedBatchConflictByRow(
        string voucherType,
        DateTime voucherPostingDateTime,
        DateTime currentDateTime,
        IEnumerable<OutwardBatchRowUsage>? outwardRows,
        IEnumerable<ReservedBatchAllocationSnapshot>? reservations,
        IReadOnlyDictionary<(Guid BatchId, Guid WarehouseId), decimal>? balanceAtCheckStartByKey,
        IEnumerable<FutureBatchLedgerMovement>? futureMovements = null,
        int precision = 4)
    {
        if (string.IsNullOrWhiteSpace(voucherType) || !ReservedBatchCheckedVoucherTypes.Contains(voucherType))
        {
            return;
        }

        var ownByKey = ResolveOwnVouchersPerOutwardBatchKey(outwardRows);
        if (ownByKey.Count == 0 || reservations == null)
        {
            return;
        }

        var outstandingByKey = new Dictionary<(Guid BatchId, Guid WarehouseId), decimal>();
        foreach (var res in reservations)
        {
            var key = (res.BatchId, res.WarehouseId);
            if (!ownByKey.TryGetValue(key, out var ownVouchers))
            {
                continue;
            }

            if (res.VoucherId != Guid.Empty && ownVouchers.Contains(res.VoucherId))
            {
                continue;
            }

            var outstanding = res.ReservedQty - res.DeliveredQty;
            if (outstanding <= 0m)
            {
                continue;
            }

            outstandingByKey[key] = outstandingByKey.GetValueOrDefault(key, 0m) + outstanding;
        }

        if (outstandingByKey.Count == 0)
        {
            return;
        }

        var fromDateTime = voucherPostingDateTime > currentDateTime ? voucherPostingDateTime : currentDateTime;
        var futureList = futureMovements?.ToList();

        foreach (var (key, reservedQty) in outstandingByKey)
        {
            var roundedReserved = Math.Round(reservedQty, precision, MidpointRounding.AwayFromZero);
            if (roundedReserved <= 0m)
            {
                continue;
            }

            var balanceAtFrom = balanceAtCheckStartByKey != null && balanceAtCheckStartByKey.TryGetValue(key, out var bal)
                ? bal
                : 0m;

            var lowestQty = GetLowestBatchQtyAfter(key.BatchId, key.WarehouseId, fromDateTime, balanceAtFrom, futureList);
            var roundedLowest = Math.Round(lowestQty, precision, MidpointRounding.AwayFromZero);

            if (roundedLowest < roundedReserved)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                    .WithData("batchId", key.BatchId)
                    .WithData("warehouseId", key.WarehouseId)
                    .WithData("reservedQty", roundedReserved)
                    .WithData("availableQty", roundedLowest)
                    .WithData("detail",
                        $"Batch {key.BatchId} in warehouse {key.WarehouseId} has {roundedReserved} reserved for another order, leaving only {roundedLowest} available.");
            }
        }
    }

    /// <summary>
    /// Blocks submitting an Inward Serial and Batch Bundle when any of its serial numbers already exist
    /// in another submitted, non-cancelled Inward bundle belonging to the same voucher row (e.g. accepted
    /// warehouse bundle and rejected warehouse bundle on the same Purchase Receipt row)
    /// per ERPNext PR #71882 (<c>BundleValidation.validate_serial_nos_in_same_row</c>).
    /// </summary>
    public static void ValidateSerialNosNotDuplicatedInSameRowInwardBundles(
        Guid currentBundleId,
        string voucherType,
        Guid voucherId,
        Guid voucherDetailId,
        IEnumerable<string>? currentBundleSerialNos,
        IEnumerable<RowInwardBundleSerialSnapshot>? siblingBundles)
    {
        if (currentBundleSerialNos == null || siblingBundles == null)
        {
            return;
        }

        var currentSerialSet = new HashSet<string>(
            currentBundleSerialNos.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
            StringComparer.OrdinalIgnoreCase);

        if (currentSerialSet.Count == 0)
        {
            return;
        }

        foreach (var sibling in siblingBundles)
        {
            if (sibling.BundleId == currentBundleId
                || !sibling.IsSubmitted
                || sibling.IsCancelled
                || !string.Equals(sibling.TypeOfTransaction, "Inward", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(sibling.VoucherType, voucherType, StringComparison.OrdinalIgnoreCase)
                || sibling.VoucherId != voucherId
                || sibling.VoucherDetailId != voucherDetailId)
            {
                continue;
            }

            foreach (var sn in sibling.SerialNos ?? Array.Empty<string>())
            {
                var trimmed = sn?.Trim();
                if (!string.IsNullOrEmpty(trimmed) && currentSerialSet.Contains(trimmed))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("serialNo", trimmed)
                        .WithData("warehouseId", sibling.WarehouseId)
                        .WithData("detail", $"Serial No {trimmed} is already present in the warehouse {sibling.WarehouseName ?? sibling.WarehouseId.ToString()}.");
                }
            }
        }
    }

    /// <summary>
    /// Returns true when outward batch future-quantity validation must be deferred from bundle submit
    /// until the parent voucher finishes posting its inward/target legs per ERPNext PR #72038
    /// (<c>BundleBatchStock.is_checked_by_voucher</c>):
    /// defers for <c>Stock Reconciliation</c> and submitted <c>Stock Entry</c> documents.
    /// </summary>
    public static bool IsOutwardBatchCheckDeferredToVoucher(string? voucherType, bool isSubmitted)
    {
        if (string.IsNullOrWhiteSpace(voucherType))
        {
            return false;
        }

        var normalized = voucherType.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        if (normalized.Equals("StockReconciliation", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return isSubmitted && normalized.Equals("StockEntry", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when auto-creating an outward Serial and Batch Bundle should be skipped because the
    /// row (including a Packed Item) already carries explicit serial/batch values per ERPNext PR #65495
    /// (<c>selling_controller.py: get_serial_and_batch_bundle</c>).
    /// </summary>
    public static bool ShouldSkipAutoOutwardBundleCreation(
        bool useSerialBatchFields,
        string? serialNo,
        string? batchNo)
    {
        return useSerialBatchFields
            || !string.IsNullOrWhiteSpace(serialNo)
            || !string.IsNullOrWhiteSpace(batchNo);
    }

    /// <summary>
    /// Resolves unchanged serial numbers and batch numbers to skip during a Stock Reconciliation
    /// per ERPNext PR #65500 (<c>serial_and_batch_bundle.py: get_serial_and_batch_nos_to_ignore</c>):
    /// when reconciling a serial-and-batch item by batch with unchanged quantity (<c>currentQty == countedQty</c>),
    /// intersects current and new bundle serial numbers so unchanged serials are skipped alongside the batch.
    /// </summary>
    public static (IReadOnlyList<string> UnchangedSerialNos, IReadOnlyList<string> UnchangedBatchNos)
        GetUnchangedSerialsAndBatchesForReconciliation(
            bool hasSerialNo,
            string? batchNo,
            decimal currentQty,
            decimal countedQty,
            IEnumerable<string>? currentBundleSerials,
            IEnumerable<string>? newBundleSerials)
    {
        if (string.IsNullOrWhiteSpace(batchNo) || currentQty != countedQty)
        {
            return (Array.Empty<string>(), Array.Empty<string>());
        }

        var unchangedBatches = new[] { batchNo.Trim() };
        if (!hasSerialNo || currentBundleSerials == null || newBundleSerials == null)
        {
            return (Array.Empty<string>(), unchangedBatches);
        }

        var currentSet = new HashSet<string>(
            currentBundleSerials.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
            StringComparer.Ordinal);
        var unchangedSerials = newBundleSerials
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Where(s => currentSet.Contains(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return (unchangedSerials, unchangedBatches);
    }

    /// <summary>
    /// Removes serial numbers and decrements batch quantities already taken by earlier deliveries of a
    /// Pick List row when duplicating a Pick List Serial and Batch Bundle for the next Delivery Note
    /// per ERPNext PRs #65435 &amp; #65379 (<c>selling_controller.py: remove_delivered_entries</c>).
    /// </summary>
    public static IReadOnlyList<PickListBundleEntry> RemoveDeliveredEntriesFromPickListBundle(
        IEnumerable<PickListBundleEntry>? bundleEntries,
        IEnumerable<PickListBundleEntry>? priorDeliveredEntries,
        int precision = 4)
    {
        if (bundleEntries == null)
        {
            return Array.Empty<PickListBundleEntry>();
        }

        var deliveredSerials = new HashSet<string>(StringComparer.Ordinal);
        var deliveredBatchQty = new Dictionary<string, decimal>(StringComparer.Ordinal);

        if (priorDeliveredEntries != null)
        {
            foreach (var d in priorDeliveredEntries)
            {
                if (!string.IsNullOrWhiteSpace(d.SerialNo))
                {
                    deliveredSerials.Add(d.SerialNo.Trim());
                }
                else if (!string.IsNullOrWhiteSpace(d.BatchNo))
                {
                    var b = d.BatchNo.Trim();
                    deliveredBatchQty[b] = deliveredBatchQty.GetValueOrDefault(b, 0m) + Math.Abs(d.Qty);
                }
            }
        }

        var remaining = new List<PickListBundleEntry>();
        foreach (var row in bundleEntries)
        {
            if (!string.IsNullOrWhiteSpace(row.SerialNo))
            {
                if (!deliveredSerials.Contains(row.SerialNo.Trim()))
                {
                    remaining.Add(row);
                }
                continue;
            }

            if (!string.IsNullOrWhiteSpace(row.BatchNo))
            {
                var b = row.BatchNo.Trim();
                var alreadyDelivered = deliveredBatchQty.GetValueOrDefault(b, 0m);
                var absQty = Math.Abs(row.Qty);
                var taken = Math.Min(alreadyDelivered, absQty);
                deliveredBatchQty[b] = alreadyDelivered - taken;

                var leftAbs = Math.Round(absQty - taken, precision, MidpointRounding.AwayFromZero);
                if (leftAbs > 0m)
                {
                    var signedQty = row.Qty < 0m ? -leftAbs : leftAbs;
                    remaining.Add(row with { Qty = signedQty });
                }
                continue;
            }

            remaining.Add(row);
        }

        return remaining;
    }

    /// <summary>
    /// Determines whether a Serial and Batch Bundle should appear in the Serial and Batch Summary report
    /// per ERPNext PR #65380 (<c>serial_and_batch_summary.py</c>):
    /// Pick List bundles only reserve stock and are excluded unless the user explicitly filters by Pick List.
    /// </summary>
    public static bool ShouldIncludeBundleInSummaryReport(
        string? bundleVoucherType,
        string? requestedVoucherTypeFilter)
    {
        var isPickList = string.Equals(
            bundleVoucherType?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim(),
            "PickList",
            StringComparison.OrdinalIgnoreCase);

        if (!isPickList)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(requestedVoucherTypeFilter)
            && string.Equals(
                requestedVoucherTypeFilter.Replace(" ", string.Empty, StringComparison.Ordinal).Trim(),
                "PickList",
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines whether a Serial and Batch Bundle belongs in valuation ledger lots per ERPNext PR #65380
    /// (<c>valuation_adjustment.py: get_ledger_lots</c>): Pick List bundles move no stock and are always excluded.
    /// </summary>
    public static bool ShouldIncludeBundleInValuationLedgerLots(string? bundleVoucherType)
    {
        var normalized = bundleVoucherType?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim() ?? string.Empty;
        return !normalized.Equals("PickList", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Collects serial numbers currently in use across a document's main item rows and active packed item rows
    /// per ERPNext PR #65352 (<c>serial_batch_bundle_service.py</c>): skips stale packed rows whose parent
    /// bundle item row was removed from the document so removed rows do not block serial selection.
    /// </summary>
    public static IReadOnlyDictionary<Guid, HashSet<string>> CollectInUseSerialsExcludingRemovedPackedItems(
        IEnumerable<(Guid ItemId, IEnumerable<string>? SerialNos)>? itemRows,
        IEnumerable<(Guid ParentDetailId, Guid ItemId, IEnumerable<string>? SerialNos)>? packedRows,
        IReadOnlySet<Guid>? activeParentDetailIds)
    {
        var inUseByItem = new Dictionary<Guid, HashSet<string>>();

        void AddSerials(Guid itemId, IEnumerable<string>? serials)
        {
            if (serials == null) return;
            foreach (var sn in serials)
            {
                if (string.IsNullOrWhiteSpace(sn)) continue;
                if (!inUseByItem.TryGetValue(itemId, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    inUseByItem[itemId] = set;
                }
                set.Add(sn.Trim());
            }
        }

        if (itemRows != null)
        {
            foreach (var (itemId, serials) in itemRows)
            {
                AddSerials(itemId, serials);
            }
        }

        if (packedRows != null && activeParentDetailIds != null && activeParentDetailIds.Count > 0)
        {
            foreach (var (parentDetailId, itemId, serials) in packedRows)
            {
                if (!activeParentDetailIds.Contains(parentDetailId))
                {
                    continue;
                }

                AddSerials(itemId, serials);
            }
        }

        return inUseByItem;
    }

    /// <summary>
    /// Computes effective stock quantity for a document row whose <c>StockQty</c> may not yet be populated
    /// (e.g. API-inserted rows) per ERPNext PR #65436 (<c>get_item_details.py: get_row_stock_qty</c>).
    /// </summary>
    public static decimal ResolveRowStockQty(
        decimal qty,
        decimal? stockQty,
        decimal? conversionFactor = null,
        decimal? uomConversionFactor = null)
    {
        if (stockQty.HasValue && stockQty.Value != 0m)
        {
            return stockQty.Value;
        }

        var factor = conversionFactor.HasValue && conversionFactor.Value > 0m
            ? conversionFactor.Value
            : (uomConversionFactor.HasValue && uomConversionFactor.Value > 0m ? uomConversionFactor.Value : 1m);

        return qty * factor;
    }

    /// <summary>
    /// Deducts batch quantities already assigned on earlier rows of a document (including rows without
    /// pre-populated <c>StockQty</c>) from the available batch pool and drops depleted batches per ERPNext PR #65436
    /// (<c>get_item_details.py: filter_batches</c>).
    /// </summary>
    public static void FilterAvailableBatchesByDocumentRows(
        IDictionary<string, decimal> availableBatches,
        IEnumerable<(string? BatchNo, decimal Qty, decimal? StockQty, decimal? ConversionFactor, decimal? UomConversionFactor)>? rows,
        int precision = 4)
    {
        if (availableBatches == null || rows == null)
        {
            return;
        }

        foreach (var (batchNo, qty, stockQty, conversionFactor, uomConversionFactor) in rows)
        {
            if (string.IsNullOrWhiteSpace(batchNo))
            {
                continue;
            }

            var key = batchNo.Trim();
            if (!availableBatches.TryGetValue(key, out var currentQty))
            {
                continue;
            }

            var rowStockQty = ResolveRowStockQty(qty, stockQty, conversionFactor, uomConversionFactor);
            var remaining = Math.Round(currentQty - rowStockQty, precision, MidpointRounding.AwayFromZero);
            if (remaining <= 0m)
            {
                availableBatches.Remove(key);
            }
            else
            {
                availableBatches[key] = remaining;
            }
        }
    }

    /// <summary>
    /// Collects negative outward batch quantities already taken by rows with explicit <c>BatchNo</c>
    /// (excluding rows already holding a bundle, and excluding Packed Item rows without
    /// <c>UseSerialBatchFields</c>) per ERPNext PRs #65353 and #65376
    /// (<c>serial_batch_bundle_service.py: get_batches_used_in_rows</c>).
    /// </summary>
    public static IReadOnlyDictionary<(string BatchNo, Guid WarehouseId), decimal> CollectBatchesUsedByEarlierRows(
        IEnumerable<(bool IsPackedRow, Guid? SerialAndBatchBundleId, string? BatchNo, Guid WarehouseId, bool UseSerialBatchFields, decimal Qty, decimal StockQty)>? rows)
    {
        var used = new Dictionary<(string BatchNo, Guid WarehouseId), decimal>();
        if (rows == null)
        {
            return used;
        }

        foreach (var row in rows)
        {
            if (row.SerialAndBatchBundleId.HasValue && row.SerialAndBatchBundleId.Value != Guid.Empty)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(row.BatchNo))
            {
                continue;
            }

            // A packed row without UseSerialBatchFields gets an auto-picked bundle that ignores its batch_no
            if (row.IsPackedRow && !row.UseSerialBatchFields)
            {
                continue;
            }

            var qty = row.IsPackedRow ? row.Qty : row.StockQty;
            var key = (row.BatchNo.Trim(), row.WarehouseId);
            used[key] = used.GetValueOrDefault(key, 0m) - qty;
        }

        return used;
    }

    /// <summary>
    /// Determines whether POS Invoice auto-picking should ignore the current voucher's own reserved batch qty
    /// because it is already included in <c>already_picked_batches</c> per ERPNext PR #65353
    /// (<c>serial_batch_bundle.py: SerialBatchCreation</c>).
    /// </summary>
    public static bool ShouldIgnoreOwnVoucherForPosAlreadyPickedBatches(
        string? voucherType,
        bool hasAlreadyPickedBatches)
    {
        if (!hasAlreadyPickedBatches || string.IsNullOrWhiteSpace(voucherType))
        {
            return false;
        }

        var normalized = voucherType.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        return normalized.Equals("POSInvoice", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines whether newly auto-picked batch entries should be added to the running
    /// <c>picked_batches</c> pool per ERPNext PR #65353: returns <c>false</c> when the row already
    /// carried its own <c>BatchNo</c> (which was pre-counted before auto-picking).
    /// </summary>
    public static bool ShouldAddAutoPickedBatchEntriesToPool(string? rowBatchNo)
    {
        return string.IsNullOrWhiteSpace(rowBatchNo);
    }

    /// <summary>
    /// Collects serial numbers and batch quantities held by draft Outward Serial and Batch Bundles
    /// attached to the same voucher's rows (main items and packed items) so submit-time auto-picking
    /// skips them per ERPNext PR #65309 (<c>serial_batch_bundle.py: get_entries_held_by_voucher</c>).
    /// </summary>
    public static (IReadOnlyList<string> IgnoreSerialNos, IReadOnlyDictionary<(string BatchNo, Guid WarehouseId), decimal> AlreadyPickedBatches)
        CollectEntriesHeldByVoucherDraftBundles(
            decimal sleActualQty,
            Guid itemId,
            IEnumerable<(Guid BundleId, Guid ItemId, string TypeOfTransaction, bool IsDraft, Guid WarehouseId, string? SerialNo, string? BatchNo, decimal Qty)>? bundleEntries,
            IReadOnlySet<Guid>? voucherRowBundleIds)
    {
        var ignoreSerials = new List<string>();
        var heldBatches = new Dictionary<(string BatchNo, Guid WarehouseId), decimal>();

        if (sleActualQty > 0m || bundleEntries == null || voucherRowBundleIds == null || voucherRowBundleIds.Count == 0)
        {
            return (ignoreSerials, heldBatches);
        }

        foreach (var entry in bundleEntries)
        {
            if (!entry.IsDraft
                || entry.ItemId != itemId
                || !voucherRowBundleIds.Contains(entry.BundleId)
                || !string.Equals(entry.TypeOfTransaction, "Outward", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(entry.SerialNo))
            {
                ignoreSerials.Add(entry.SerialNo.Trim());
            }

            if (!string.IsNullOrWhiteSpace(entry.BatchNo))
            {
                var key = (entry.BatchNo.Trim(), entry.WarehouseId);
                heldBatches[key] = heldBatches.GetValueOrDefault(key, 0m) + entry.Qty;
            }
        }

        return (ignoreSerials, heldBatches);
    }

    /// <summary>
    /// Determines whether a row's serial/batch selector should filter batches as Inward per ERPNext PR #62842
    /// (<c>serial_no_batch_selector.js</c>): returns <c>true</c> for non-return Purchase Receipt / Purchase Invoice
    /// rows, or for ANY Stock Entry row without a source warehouse (<c>sourceWarehouseId == null</c>).
    /// </summary>
    public static bool IsInwardBatchSelectionRow(
        string? doctype,
        bool isReturn,
        Guid? sourceWarehouseId)
    {
        var normalized = (doctype ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        if (!isReturn && (normalized.Equals("PurchaseReceipt", StringComparison.OrdinalIgnoreCase)
                       || normalized.Equals("PurchaseInvoice", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (normalized.Equals("StockEntry", StringComparison.OrdinalIgnoreCase))
        {
            return !sourceWarehouseId.HasValue || sourceWarehouseId.Value == Guid.Empty;
        }

        return false;
    }

    /// <summary>
    /// Returns the default <c>ToDate</c> for the Batch Item Expiry Status report (<c>today + 30 days</c>)
    /// per ERPNext PR #60835 (<c>batch_item_expiry_status.js</c>).
    /// </summary>
    public static DateTime GetDefaultBatchExpiryReportToDate(DateTime today) => today.Date.AddDays(30);

    /// <summary>
    /// Filters active positive-qty batches for the Batch Item Expiry Status report by <c>ExpiryDate</c>
    /// within <c>[fromDate, toDate]</c> (rather than batch creation date) and orders by
    /// <c>(ExpiryDate, CreationTime)</c> per ERPNext PR #60835 (<c>batch_item_expiry_status.py</c>).
    /// </summary>
    public static IReadOnlyList<(string BatchNo, DateTime ExpiryDate, DateTime CreationTime, decimal BatchQty)>
        FilterBatchesByExpiryWindow(
            IEnumerable<(string BatchNo, bool IsDisabled, decimal BatchQty, DateTime? ExpiryDate, DateTime CreationTime)>? batches,
            DateTime fromDate,
            DateTime toDate)
    {
        if (batches == null)
        {
            return Array.Empty<(string, DateTime, DateTime, decimal)>();
        }

        var from = fromDate.Date;
        var to = toDate.Date;
        return batches
            .Where(b => !b.IsDisabled
                && b.BatchQty > 0m
                && b.ExpiryDate.HasValue
                && b.ExpiryDate.Value.Date >= from
                && b.ExpiryDate.Value.Date <= to)
            .OrderBy(b => b.ExpiryDate!.Value.Date)
            .ThenBy(b => b.CreationTime)
            .Select(b => (b.BatchNo, b.ExpiryDate!.Value.Date, b.CreationTime, b.BatchQty))
            .ToList();
    }

    /// <summary>
    /// Indicates whether the Available Batch Report should pre-filter <c>batch.batch_qty &gt; 0</c>
    /// when <c>to_date == today()</c> per ERPNext PR #60833 (<c>available_batch_report.py</c>):
    /// returns <c>false</c> so ledger balances up to <c>to_date 23:59:59</c> are always authoritative.
    /// </summary>
    public static bool ShouldPreFilterPositiveBatchQtyOnReportDate() => false;

    /// <summary>
    /// Determines whether a non-serialized batch without batch-wise valuation should be valued using a
    /// stock valuation queue (<c>FIFOValuation</c> or <c>LIFOValuation</c>) per ERPNext PR #60532
    /// (<c>serial_and_batch_bundle.py</c>): applies to BOTH <c>FIFO</c> and <c>LIFO</c> valuation methods.
    /// </summary>
    public static bool ShouldUseQueueValuationForNonBatchwiseBatch(
        bool hasSerialNo,
        string? valuationMethod,
        bool isNonBatchwiseValuationBatch)
    {
        if (hasSerialNo || !isNonBatchwiseValuationBatch)
        {
            return false;
        }

        var normalized = valuationMethod?.Trim() ?? string.Empty;
        return normalized.Equals("FIFO", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("LIFO", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Aggregates delivered quantities per batch across EVERY entry of an original Serial and Batch Bundle
    /// when limiting sales return quantities per ERPNext PR #72552 (<c>BundleReturn.get_available_batches</c>):
    /// a delivery bundle may hold the same batch across multiple rows, so quantities must be summed per batch
    /// rather than overwritten by the last entry.
    /// </summary>
    public static Dictionary<string, decimal> AggregateDeliveredBatchQuantitiesFromBundleEntries(
        IEnumerable<(string BatchNo, decimal Qty)>? entries)
    {
        var totals = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (entries == null)
        {
            return totals;
        }

        foreach (var (batchNo, qty) in entries)
        {
            if (string.IsNullOrWhiteSpace(batchNo))
            {
                continue;
            }

            var key = batchNo.Trim();
            totals[key] = totals.GetValueOrDefault(key, 0m) + Math.Abs(qty);
        }

        return totals;
    }

    /// <summary>
    /// Computes the quantity-weighted average incoming/delivery rate per batch across all entries
    /// belonging to the last delivered bundle for each batch per ERPNext PR #72574
    /// (<c>BundleReturn.get_valuation_rate_for_return</c> / <c>get_average_rate</c>).
    /// Prevents taking only the last entry's rate when a batch was split across multiple bundle entries.
    /// </summary>
    public static Dictionary<string, decimal> CalculateWeightedBatchReturnRates(
        IEnumerable<(string BundleName, string BatchNo, decimal Qty, decimal IncomingRate)>? entries)
    {
        var rates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (entries == null)
        {
            return rates;
        }

        var grouped = new Dictionary<(string Bundle, string Batch), List<(decimal Qty, decimal Rate)>>();
        var lastBundleByBatch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (bundleName, batchNo, qty, incomingRate) in entries)
        {
            if (string.IsNullOrWhiteSpace(batchNo))
            {
                continue;
            }

            var batchKey = batchNo.Trim();
            var bundleKey = bundleName?.Trim() ?? string.Empty;
            var groupKey = (bundleKey, batchKey.ToUpperInvariant());
            if (!grouped.TryGetValue(groupKey, out var list))
            {
                list = new List<(decimal, decimal)>();
                grouped[groupKey] = list;
            }

            list.Add((qty, incomingRate));
            lastBundleByBatch[batchKey] = bundleKey;
        }

        foreach (var (batchKey, bundleKey) in lastBundleByBatch)
        {
            var batchEntries = grouped[(bundleKey, batchKey.ToUpperInvariant())];
            var totalQty = batchEntries.Sum(e => Math.Abs(e.Qty));
            rates[batchKey] = totalQty > 0m
                ? batchEntries.Sum(e => Math.Abs(e.Qty) * e.Rate) / totalQty
                : batchEntries[^1].Rate;
        }

        return rates;
    }

    /// <summary>
    /// Checks whether a batch is valid (not yet expired) as of the voucher's <paramref name="postingDate"/>
    /// per ERPNext PR #72399 (<c>availability/batches.py</c>).
    /// </summary>
    public static bool IsBatchValidOnPostingDate(DateTime? expiryDate, DateTime postingDate)
        => !expiryDate.HasValue || expiryDate.Value.Date >= postingDate.Date;

    /// <summary>
    /// Caps available batch quantity at <paramref name="postingDateQty"/> by what remains after later ledger
    /// entries (<paramref name="futureNetQty"/>) for outward auto-pick, while preserving the exact historical
    /// balance when <paramref name="forStockLevels"/> is true per ERPNext PR #72399
    /// (<c>filter_zero_near_batches</c>).
    /// </summary>
    public static decimal CapAvailableBatchQtyByFutureBalance(
        decimal postingDateQty,
        decimal? futureNetQty,
        bool forStockLevels = false)
    {
        if (forStockLevels || postingDateQty <= 0m || !futureNetQty.HasValue)
        {
            return postingDateQty;
        }

        return Math.Max(Math.Min(postingDateQty, futureNetQty.Value), 0m);
    }

    /// <summary>
    /// Determines whether serial numbers held by open POS Invoices should be excluded from the serial lookup
    /// per ERPNext PR #71517 (<c>availability/serial_nos.py</c> / <c>validation.py</c>):
    /// returns <c>false</c> when <paramref name="forStockLevels"/> is true (inward duplicate-serial validation)
    /// so receiving a serial held by an open POS Invoice is rejected as already in stock.
    /// </summary>
    public static bool ShouldExcludePosReservedSerialNos(bool forStockLevels)
        => !forStockLevels;

    /// <summary>
    /// Determines whether a Stock Reconciliation row missing a Serial and Batch Bundle must throw
    /// per ERPNext PR #72387 (<c>StockReconciliation.validate_data</c>):
    /// requires a bundle whenever <paramref name="rowQty"/> is non-zero, OR for zero-qty batch rows when
    /// warehouse is unset or the warehouse currently holds non-zero stock.
    /// </summary>
    public static bool RequiresSerialBatchBundleForReconciliationRow(
        bool hasBatchNo,
        bool hasSerialNo,
        bool hasBundleOrSerialBatchFields,
        decimal rowQty,
        bool hasWarehouse,
        decimal currentWarehouseQty)
    {
        if ((!hasBatchNo && !hasSerialNo) || hasBundleOrSerialBatchFields)
        {
            return false;
        }

        if (rowQty != 0m)
        {
            return true;
        }

        return hasBatchNo && (!hasWarehouse || currentWarehouseQty != 0m);
    }

    /// <summary>
    /// Rounds each Serial and Batch Bundle entry derived from Stock Reservations as the step between
    /// rounded running totals and drops entries that round to zero per ERPNext PR #72447
    /// (<c>stock_reservation_entry.py: round_to_ledger_qty</c>).
    /// </summary>
    public static List<(string Key, decimal Qty)> RoundReservationBundleEntriesToLedgerQty(
        IEnumerable<(string Key, decimal Qty)>? entries,
        int precision = 3)
    {
        var result = new List<(string Key, decimal Qty)>();
        if (entries == null)
        {
            return result;
        }

        decimal runningQty = 0m;
        decimal roundedBefore = 0m;
        foreach (var (key, qty) in entries)
        {
            runningQty += qty;
            var roundedQty = Math.Round(runningQty, precision, MidpointRounding.AwayFromZero);
            var step = Math.Round(roundedQty - roundedBefore, precision, MidpointRounding.AwayFromZero);
            roundedBefore = roundedQty;
            if (step != 0m)
            {
                result.Add((key, step));
            }
        }

        return result;
    }

    /// <summary>
    /// Returns <paramref name="fullQty"/> when <paramref name="qty"/> falls short of it by strictly less than
    /// one precision unit (<c>10^-precision</c>), comparing the shortfall at 9 decimals so float noise does not
    /// close a reservation short by a full unit per ERPNext PR #72447
    /// (<c>stock_reservation_entry.py: get_qty_up_to_rounding</c>).
    /// </summary>
    public static decimal GetQtyUpToRounding(decimal qty, decimal fullQty, int precision = 3)
    {
        var unit = 1m;
        for (int i = 0; i < precision; i++)
        {
            unit /= 10m;
        }

        var shortfall = Math.Round(fullQty - qty, 9, MidpointRounding.AwayFromZero);
        return shortfall < unit ? fullQty : qty;
    }

    /// <summary>
    /// Selects outward Serial and Batch Bundles to value the inward side of a transfer per ERPNext PR #72801
    /// (<c>BundleValuation.get_outward_valuation_rates</c>):
    /// ignores leftover unused draft bundles whenever at least one submitted outward bundle exists.
    /// </summary>
    public static List<string> SelectOutwardBundlesForTransferValuation(
        IEnumerable<(string BundleName, bool IsSubmitted)>? outwardBundles)
    {
        if (outwardBundles == null)
        {
            return new List<string>();
        }

        var list = outwardBundles.Where(b => !string.IsNullOrWhiteSpace(b.BundleName)).ToList();
        var submitted = list.Where(b => b.IsSubmitted).Select(b => b.BundleName).ToList();
        return submitted.Count > 0 ? submitted : list.Select(b => b.BundleName).ToList();
    }

    /// <summary>
    /// Merges duplicate <c>(SerialNo, BatchNo)</c> reservation bundle entries into a single entry per
    /// batch/serial summing quantities at ledger precision per ERPNext PR #72553
    /// (<c>stock_reservation_entry.py: merge_batch_entries</c>).
    /// </summary>
    public static List<(string? SerialNo, string? BatchNo, decimal Qty)> MergeReservationBundleEntries(
        IEnumerable<(string? SerialNo, string? BatchNo, decimal Qty)>? entries,
        int precision = 3)
    {
        var merged = new Dictionary<(string? SerialNo, string? BatchNo), decimal>();
        var order = new List<(string? SerialNo, string? BatchNo)>();
        if (entries == null)
        {
            return new List<(string?, string?, decimal)>();
        }

        foreach (var (serialNo, batchNo, qty) in entries)
        {
            var normSerial = string.IsNullOrWhiteSpace(serialNo) ? null : serialNo.Trim();
            var normBatch = string.IsNullOrWhiteSpace(batchNo) ? null : batchNo.Trim();
            var key = (normSerial, normBatch);
            if (merged.ContainsKey(key))
            {
                merged[key] = Math.Round(merged[key] + qty, precision, MidpointRounding.AwayFromZero);
            }
            else
            {
                merged[key] = Math.Round(qty, precision, MidpointRounding.AwayFromZero);
                order.Add(key);
            }
        }

        return order.Select(k => (k.SerialNo, k.BatchNo, merged[k])).ToList();
    }

    /// <summary>
    /// Determines whether an outward Stock Ledger Entry carries a stale stored <c>outgoing_rate</c>
    /// that must be cleared during reposting per ERPNext PR #72377
    /// (<c>update_entries_after.has_stale_outgoing_rate</c>):
    /// clears stored outgoing rate on non-return outward Stock Entry, Delivery Note, Sales Invoice,
    /// and Subcontracting Receipt rows (while preserving serial-no-wise outgoing rates set by repost).
    /// </summary>
    public static bool HasStaleOutgoingRateOnRepost(
        string? voucherType,
        decimal actualQty,
        decimal outgoingRate,
        bool isReturn,
        bool hasStaleSerialNoWiseOutgoingRate = false)
    {
        if (actualQty >= 0m || string.IsNullOrWhiteSpace(voucherType))
        {
            return false;
        }

        var normalized = voucherType.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        if (normalized.Equals("StockEntry", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var isSalesOrSubconOutward =
            normalized.Equals("DeliveryNote", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("SalesInvoice", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("SubcontractingReceipt", StringComparison.OrdinalIgnoreCase);

        return isSalesOrSubconOutward
            && outgoingRate != 0m
            && !hasStaleSerialNoWiseOutgoingRate
            && !isReturn;
    }

    /// <summary>
    /// Filters auto-picked serial candidates by checking batch expiry inline against
    /// <paramref name="expiryFrom"/> (coalescing missing/non-expiring batch expiry dates to
    /// <see cref="DateTime.MaxValue"/>) per ERPNext PR #72706
    /// (<c>serial_batch_bundle/availability/serial_nos.py: get_serial_nos_based_on_filters</c>),
    /// avoiding an unindexed full-table Batch scan per row.
    /// </summary>
    public static IReadOnlyList<SerialBatchExpiryCandidate> FilterSerialsExcludingExpiredBatches(
        IEnumerable<SerialBatchExpiryCandidate>? candidates,
        DateTime expiryFrom,
        bool excludeExpiredBatches)
    {
        if (candidates == null)
        {
            return Array.Empty<SerialBatchExpiryCandidate>();
        }

        if (!excludeExpiredBatches)
        {
            return candidates.ToList();
        }

        var cutoff = expiryFrom.Date;
        return candidates
            .Where(c => (c.BatchExpiryDate?.Date ?? DateTime.MaxValue.Date) >= cutoff)
            .ToList();
    }
}

public readonly record struct SerialBatchExpiryCandidate(
    string SerialNo,
    string? BatchNo,
    DateTime? BatchExpiryDate);

public readonly record struct PickListBundleEntry(
    string? SerialNo,
    string? BatchNo,
    decimal Qty);

/// <summary>Outward batch bundle row with its linked order IDs for per-row own-voucher intersection (ERPNext PR #71865).</summary>
public readonly record struct OutwardBatchRowUsage(
    Guid BatchId,
    Guid WarehouseId,
    decimal Qty,
    IReadOnlyCollection<Guid>? LinkedOrderIds,
    bool IsSubmitted = true);

/// <summary>Sibling Inward bundle snapshot on the same voucher detail row for duplicate serial validation (ERPNext PR #71882).</summary>
public readonly record struct RowInwardBundleSerialSnapshot(
    Guid BundleId,
    string VoucherType,
    Guid VoucherId,
    Guid VoucherDetailId,
    Guid WarehouseId,
    string? WarehouseName,
    string TypeOfTransaction,
    bool IsSubmitted,
    bool IsCancelled,
    IReadOnlyCollection<string>? SerialNos);

/// <summary>Submitted bundle entry used to identify net-outward (Batch, Warehouse) keys (ERPNext PR #71611/#71612).</summary>
public readonly record struct VoucherBatchBundleEntry(
    Guid BatchId,
    Guid WarehouseId,
    decimal Qty,
    bool IsSubmitted = true);

/// <summary>Active Stock Reservation Entry batch row used for reserved-batch conflict validation (ERPNext PR #71611).</summary>
public readonly record struct ReservedBatchAllocationSnapshot(
    Guid VoucherId,
    Guid BatchId,
    Guid WarehouseId,
    decimal ReservedQty,
    decimal DeliveredQty = 0m);

/// <summary>Future stock ledger batch movement walked in (PostingDateTime, Min(SleCreationTime)) order (ERPNext PR #71611).</summary>
public readonly record struct FutureBatchLedgerMovement(
    Guid BatchId,
    Guid WarehouseId,
    decimal Qty,
    DateTime PostingDateTime,
    DateTime SleCreationTime,
    string VoucherType,
    Guid VoucherId,
    bool IsCancelled = false);

/// <summary>Batch ledger row used to simulate future batch balance when cancelling an Inward bundle (ERPNext PR #71067).</summary>
public readonly record struct InwardBatchCancellationEntry(
    Guid BundleId,
    Guid BatchId,
    Guid WarehouseId,
    decimal Qty,
    DateTime PostingDateTime,
    DateTime BundleCreationTime);

public readonly record struct ReturnSerialBatchModeResult(
    bool UseSerialBatchFields,
    string? SerialNo,
    string? BatchNo);

/// <summary>Un-consolidated POS Invoice item row for stock-UOM batch reservation aggregation (ERPNext PR #70644).</summary>
public readonly record struct PosBatchReservationRow(
    string? BatchNo,
    decimal Qty,
    decimal StockQty,
    Guid? WarehouseId,
    Guid? SerialAndBatchBundleId,
    bool IsReturn = false);

/// <summary>Historical Serial and Batch Entry row used for empty-batch last-rate valuation fallback (ERPNext PR #70408).</summary>
public readonly record struct BatchValuationLedgerRow(
    string BatchNo,
    decimal Qty,
    decimal StockValueDifference,
    DateTime PostingDateTime,
    DateTime EntryCreationTime,
    DateTime? SleCreationTime = null,
    bool IsSubmitted = true,
    bool IsCancelled = false,
    string TypeOfTransaction = "Inward",
    string VoucherType = "PurchaseReceipt",
    Guid? VoucherId = null,
    Guid? VoucherDetailId = null);

/// <summary>Serial numbers and batch quantities already received by earlier submitted End Transit entries (ERPNext PR #69814).</summary>
public sealed record TransitReceivedSummary(
    HashSet<string> SerialNos,
    Dictionary<string, decimal> BatchQty);

/// <summary>Entry in a transit transfer Serial and Batch Bundle (ERPNext PR #69814).</summary>
public sealed record TransitBundleEntry(
    int Idx,
    string? SerialNo,
    string? BatchNo,
    decimal Qty);

public readonly record struct DocumentBatchRowUsage(
    bool IsPackedRow,
    Guid? SerialAndBatchBundleId,
    Guid? BatchId,
    Guid? WarehouseId,
    decimal Qty,
    decimal StockQty);

/// <summary>Result of syncing a draft internal receipt row's Serial and Batch Bundle.</summary>
public record DraftPackageSyncResult(
    Guid? BundleId,
    bool Removed,
    bool Resized);

/// <summary>Represents a Stock Entry row split across reserved batches (ERPNext commit 36fb8a7028).</summary>
public record ReservedBatchSplitRow(
    Guid ItemId,
    Guid BatchId,
    string BatchNo,
    decimal Quantity,
    bool UseSerialBatchFields,
    bool IsOverflowRow);

/// <summary>
/// Pool of available serial numbers and batches available on an original transaction line for return allocation.
/// </summary>
public class ReturnSerialBatchPool
{
    public HashSet<string> SerialNos { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<Guid, decimal> Batches { get; set; } = new();
    public Dictionary<string, decimal> BatchesByNo { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public ReturnSerialBatchPool() { }

    public ReturnSerialBatchPool(
        IEnumerable<string>? serialNos = null,
        IDictionary<Guid, decimal>? batches = null,
        IDictionary<string, decimal>? batchesByNo = null)
    {
        if (serialNos != null)
        {
            foreach (var sn in serialNos)
            {
                if (!string.IsNullOrWhiteSpace(sn))
                    SerialNos.Add(sn.Trim());
            }
        }

        if (batches != null)
        {
            foreach (var (bId, qty) in batches)
                Batches[bId] = qty;
        }

        if (batchesByNo != null)
        {
            foreach (var (bNo, qty) in batchesByNo)
                BatchesByNo[bNo] = qty;
        }
    }
}

/// <summary>
/// Result of serial numbers and batches picked for a single return row.
/// </summary>
public class PickedSerialBatchResult
{
    public List<string> SerialNos { get; set; } = new();
    public Dictionary<Guid, decimal> Batches { get; set; } = new();
    public Dictionary<string, decimal> BatchesByNo { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
