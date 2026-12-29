using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Inventory.Entities;
using MyERP.Settings;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Settings;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Enforces Quality Inspection requirements on stock transactions.
/// Per ERPNext: items with inspection_required flags must have a
/// submitted+accepted QI linked before the source document can be submitted.
/// Respects ActionIfQualityInspectionNotSubmitted / ActionIfQualityInspectionRejected
/// settings (Stop blocks the transaction, Warn logs and lets it proceed).
/// </summary>
public class QualityInspectionEnforcementService : DomainService
{
    private readonly IRepository<QualityInspection, Guid> _qiRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly ISettingProvider _settingProvider;

    public QualityInspectionEnforcementService(
        IRepository<QualityInspection, Guid> qiRepository,
        IRepository<Item, Guid> itemRepository,
        ISettingProvider settingProvider)
    {
        _qiRepository = qiRepository;
        _itemRepository = itemRepository;
        _settingProvider = settingProvider;
    }

    private async Task<bool> ShouldStopAsync(string settingName)
    {
        var action = await _settingProvider.GetOrNullAsync(settingName);
        return !string.Equals(action, "Warn", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates that all items requiring QI in a Purchase Receipt have
    /// a submitted+accepted Quality Inspection linked.
    /// </summary>
    public async Task ValidateForPurchaseReceiptAsync(
        Guid receiptId, Guid[] itemIds, Guid? tenantId)
    {
        await ValidateAsync(receiptId, "PurchaseReceipt", itemIds,
            InspectionType.Incoming, i => i.InspectionRequiredBeforePurchase, tenantId);
    }

    /// <summary>
    /// Validates QI for Purchase Invoice with UpdateStock=true (direct purchase without PR).
    /// </summary>
    public async Task ValidateForPurchaseInvoiceAsync(
        Guid invoiceId, Guid[] itemIds, Guid? tenantId)
    {
        await ValidateAsync(invoiceId, "PurchaseInvoice", itemIds,
            InspectionType.Incoming, i => i.InspectionRequiredBeforePurchase, tenantId);
    }

    /// <summary>
    /// Validates QI for Subcontracting Receipt primary finished items entering stock.
    /// </summary>
    public async Task ValidateForSubcontractingReceiptAsync(
        Guid receiptId, Guid[] itemIds, Guid? tenantId)
    {
        await ValidateAsync(receiptId, "SubcontractingReceipt", itemIds,
            InspectionType.Incoming, i => i.InspectionRequiredBeforePurchase, tenantId);
    }

    /// <summary>
    /// Validates that all items requiring QI in a Delivery Note have
    /// a submitted+accepted Quality Inspection linked.
    /// </summary>
    public async Task ValidateForDeliveryNoteAsync(
        Guid deliveryNoteId, Guid[] itemIds, Guid? tenantId)
    {
        await ValidateAsync(deliveryNoteId, "DeliveryNote", itemIds,
            InspectionType.Outgoing, i => i.InspectionRequiredBeforeDelivery, tenantId);
    }

    /// <summary>
    /// Validates QI for Stock Entry outward stock movements.
    /// Only applies to Material Issue and Material Transfer types (outgoing stock).
    /// Per DO-NOT: Material Consumption for Manufacture is explicitly excluded.
    /// </summary>
    public async Task ValidateForStockEntryAsync(
        Guid stockEntryId, Guid[] itemIds, string purpose, Guid? tenantId)
    {
        // Material Consumption for Manufacture explicitly excluded per DO-NOT
        if (purpose == "MaterialConsumptionForManufacture") return;

        // Only validate outward purposes (Issue, Transfer, Send to Subcontractor)
        var outwardPurposes = new[] { "MaterialIssue", "MaterialTransfer", "SendToSubcontractor" };
        if (!outwardPurposes.Contains(purpose)) return;

        await ValidateAsync(stockEntryId, "StockEntry", itemIds,
            InspectionType.Outgoing, i => i.InspectionRequiredBeforeDelivery, tenantId);
    }

    /// <summary>
    /// Validates QI for Sales Invoice with UpdateStock=true (direct sales).
    /// </summary>
    public async Task ValidateForSalesInvoiceAsync(
        Guid invoiceId, Guid[] itemIds, Guid? tenantId)
    {
        await ValidateAsync(invoiceId, "SalesInvoice", itemIds,
            InspectionType.Outgoing, i => i.InspectionRequiredBeforeDelivery, tenantId);
    }

    /// <summary>
    /// Validates QI for manufactured Finished Goods before they enter stock.
    /// Per ERPNext: Manufacture Stock Entry FG items with inspection_required_before_delivery
    /// must have a submitted+accepted QI before production is recorded.
    /// The QI is linked to the Work Order (not the SE) for the FG item.
    /// </summary>
    public async Task ValidateForManufactureAsync(
        Guid workOrderId, Guid fgItemId, Guid? tenantId)
    {
        var item = await _itemRepository.FindAsync(fgItemId);
        if (item == null || !item.InspectionRequiredBeforeDelivery) return;

        var qiQueryable = await _qiRepository.GetQueryableAsync();
        var hasAccepted = qiQueryable
            .Any(qi => qi.ReferenceType == "WorkOrder"
                    && qi.ReferenceId == workOrderId
                    && qi.ItemId == fgItemId
                    && qi.DocStatus == Core.DocumentStatus.Submitted
                    && qi.Status == InspectionStatus.Accepted);

        if (!hasAccepted)
        {
            var hasRejected = qiQueryable
                .Any(qi => qi.ReferenceType == "WorkOrder"
                        && qi.ReferenceId == workOrderId
                        && qi.ItemId == fgItemId
                        && qi.DocStatus == Core.DocumentStatus.Submitted
                        && qi.Status == InspectionStatus.Rejected);

            if (hasRejected)
            {
                if (!await ShouldStopAsync(MyERPSettings.Stock.ActionIfQualityInspectionRejected))
                {
                    Logger.LogWarning("QI rejected for item {ItemName} on WorkOrder {WorkOrderId}, allowed to proceed (Warn action).", item.ItemName, workOrderId);
                    return;
                }

                throw new BusinessException(MyERPDomainErrorCodes.QualityInspectionRejected)
                    .WithData("items", item.ItemName)
                    .WithData("referenceType", "WorkOrder");
            }

            if (!await ShouldStopAsync(MyERPSettings.Stock.ActionIfQualityInspectionNotSubmitted))
            {
                Logger.LogWarning("QI not submitted for item {ItemName} on WorkOrder {WorkOrderId}, allowed to proceed (Warn action).", item.ItemName, workOrderId);
                return;
            }

            throw new BusinessException(MyERPDomainErrorCodes.QualityInspectionRequired)
                .WithData("items", item.ItemName)
                .WithData("referenceType", "WorkOrder");
        }
    }

    private async Task ValidateAsync(
        Guid referenceId, string referenceType, Guid[] itemIds,
        InspectionType expectedType, Func<Item, bool> requiresInspection, Guid? tenantId)
    {
        if (itemIds.Length == 0) return;

        // Per ERPNext commit fad1a32e63: allow making quality inspection after purchase or delivery
        if (referenceType is "PurchaseReceipt" or "PurchaseInvoice" or "SubcontractingReceipt" or "SalesInvoice" or "DeliveryNote")
        {
            var allowAfterStr = await _settingProvider.GetOrNullAsync(MyERPSettings.Stock.AllowToMakeQualityInspectionAfterPurchaseOrDelivery);
            if (bool.TryParse(allowAfterStr, out var allowAfter) && allowAfter) return;
        }

        // Load items to check which require inspection
        var items = await _itemRepository.GetListAsync(i => itemIds.Contains(i.Id));
        var requiresQi = items.Where(requiresInspection).ToList();

        if (!requiresQi.Any()) return;

        // Separate submitted Accepted vs Rejected QIs so submitted-but-Rejected QIs are governed by
        // ActionIfQualityInspectionRejected rather than misclassified as missing/unsubmitted.
        var qiQueryable = await _qiRepository.GetQueryableAsync();
        var submittedQis = qiQueryable
            .Where(qi => qi.ReferenceType == referenceType
                      && qi.ReferenceId == referenceId
                      && qi.InspectionType == expectedType
                      && qi.DocStatus == Core.DocumentStatus.Submitted)
            .Select(qi => new { qi.ItemId, qi.Status })
            .ToList();

        var acceptedQis = submittedQis
            .Where(qi => qi.Status == InspectionStatus.Accepted)
            .Select(qi => qi.ItemId)
            .ToHashSet();

        var rejectedQis = submittedQis
            .Where(qi => qi.Status == InspectionStatus.Rejected)
            .Select(qi => qi.ItemId)
            .ToHashSet();

        // Find items that require QI but have no submitted QI at all
        var missingQi = requiresQi
            .Where(item => !acceptedQis.Contains(item.Id) && !rejectedQis.Contains(item.Id))
            .ToList();

        if (missingQi.Any())
        {
            var itemNames = string.Join(", ", missingQi.Select(i => i.ItemName));
            if (!await ShouldStopAsync(MyERPSettings.Stock.ActionIfQualityInspectionNotSubmitted))
            {
                Logger.LogWarning("QI not submitted for items {ItemNames} on {ReferenceType} {ReferenceId}, allowed to proceed (Warn action).", itemNames, referenceType, referenceId);
            }
            else
            {
                throw new BusinessException(MyERPDomainErrorCodes.QualityInspectionRequired)
                    .WithData("items", itemNames)
                    .WithData("referenceType", referenceType);
            }
        }

        // Check items whose submitted QI was Rejected (governed by ActionIfQualityInspectionRejected)
        var rejectedItems = requiresQi
            .Where(item => rejectedQis.Contains(item.Id) && !acceptedQis.Contains(item.Id))
            .ToList();
        if (rejectedItems.Any())
        {
            var itemNames = string.Join(", ", rejectedItems.Select(i => i.ItemName));
            if (!await ShouldStopAsync(MyERPSettings.Stock.ActionIfQualityInspectionRejected))
            {
                Logger.LogWarning("QI rejected for items {ItemNames} on {ReferenceType} {ReferenceId}, allowed to proceed (Warn action).", itemNames, referenceType, referenceId);
                return;
            }

            throw new BusinessException(MyERPDomainErrorCodes.QualityInspectionRejected)
                .WithData("items", itemNames)
                .WithData("referenceType", referenceType);
        }
    }

    /// <summary>
    /// Validates reference inputs and reads <c>Stock Entry.purpose</c> with permission enforcement for
    /// Quality Inspection <c>item_query</c> per ERPNext PR #65947 (<c>quality_inspection.py: item_query</c>):
    /// returns <c>(ShouldQuery: false, null, null)</c> when <paramref name="referenceDocType"/> or
    /// <paramref name="referenceNameFilter"/> is missing or non-string; when querying a Stock Entry,
    /// requires Stock Entry read permission before exposing its purpose or items.
    /// </summary>
    public static (bool ShouldQuery, string? ReferenceName, string? StockEntryPurpose) ResolveItemQueryReferenceAccess(
        string? referenceDocType,
        object? referenceNameFilter,
        bool hasStockEntryReadPermission,
        string? stockEntryPurpose = null)
    {
        if (string.IsNullOrWhiteSpace(referenceDocType)
            || referenceNameFilter is not string referenceName
            || string.IsNullOrWhiteSpace(referenceName))
        {
            return (false, null, null);
        }

        var normalizedType = referenceDocType.Trim();
        var isStockEntry = string.Equals(normalizedType, "Stock Entry", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedType, "StockEntry", StringComparison.OrdinalIgnoreCase);

        if (isStockEntry)
        {
            if (!hasStockEntryReadPermission)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("referenceName", referenceName)
                    .WithData("detail", $"Not permitted to read Stock Entry {referenceName}.");
            }

            return (true, referenceName, stockEntryPurpose);
        }

        return (true, referenceName, null);
    }

    private static readonly HashSet<string> SecondaryItemStockEntryPurposes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Manufacture",
        "Repack",
        "Disassemble"
    };

    /// <summary>
    /// Returns true only when a row is a genuine secondary-item row exempt from Quality Inspection
    /// per ERPNext PR #70097 (<c>quality_inspection_service.py: is_inspection_exempt_secondary_row</c>):
    /// Stock Entry only for secondary-item purposes (Manufacture, Repack, Disassemble), and otherwise
    /// ONLY Subcontracting Receipt (never Purchase Receipt).
    /// </summary>
    public static bool IsInspectionExemptSecondaryRow(string? doctype, string? stockEntryPurpose = null)
    {
        var normalized = doctype?.Trim() ?? string.Empty;
        if (string.Equals(normalized, "Stock Entry", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "StockEntry", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(stockEntryPurpose)
                && SecondaryItemStockEntryPurposes.Contains(stockEntryPurpose.Trim());
        }

        return string.Equals(normalized, "Subcontracting Receipt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates Quality Inspection references across EVERY row even when inspection is allowed after
    /// purchase/delivery per ERPNext PR #70097 (<c>QualityInspectionService</c>):
    /// rows without a QI are skipped via <c>continue</c> (not <c>return</c>), so later rows with
    /// mismatched or foreign QI links are still rejected.
    /// </summary>
    public static void ValidateQualityInspectionLinksAcrossAllRows(
        bool allowQiAfterPurchaseOrDelivery,
        IEnumerable<(int RowIdx, string? QualityInspectionId, bool IsForeignOrInvalidLink)> rows)
    {
        if (rows == null)
            return;

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.QualityInspectionId))
            {
                if (allowQiAfterPurchaseOrDelivery)
                    continue;

                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", row.RowIdx)
                    .WithData("detail", $"Row #{row.RowIdx}: Quality Inspection is required.");
            }

            if (row.IsForeignOrInvalidLink)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", row.RowIdx)
                    .WithData("qualityInspection", row.QualityInspectionId)
                    .WithData("detail", $"Row #{row.RowIdx}: Quality Inspection '{row.QualityInspectionId}' does not belong to this document.");
            }
        }
    }

    /// <summary>
    /// Resolves the target uninspected child row reference for a Quality Inspection per ERPNext PR #70735
    /// (commit <c>12c65e3ba2</c>, <c>QualityInspection.set_child_row_reference</c> &amp; <c>get_row_batch_conditions</c>):
    /// - When <paramref name="batchNo"/> is blank, selects the lowest-<c>RowIdx</c> uninspected row.
    /// - When <paramref name="batchNo"/> is set, prefers rows carrying that batch (directly on <c>RowBatchNo</c>,
    ///   in <c>BundleBatchNumbers</c>, or in <c>RejectedBundleBatchNumbers</c> on a fully rejected row where
    ///   <c>AcceptedQty == 0</c>), then falls back to unbatched rows (no direct batch, no bundle, and not a
    ///   fully rejected row carrying a rejected bundle), ordered by <c>RowIdx</c> ascending.
    /// - Rows explicitly bound to another batch are excluded.
    /// </summary>
    public static Guid? ResolveBatchQualityInspectionTargetRow(
        string? batchNo,
        IEnumerable<QualityInspectionCandidateRow> uninspectedRows)
    {
        if (uninspectedRows == null)
            return null;

        var rows = uninspectedRows.Where(r => !r.HasQualityInspection).ToList();
        if (rows.Count == 0)
            return null;

        if (string.IsNullOrWhiteSpace(batchNo))
        {
            return rows.OrderBy(r => r.RowIdx).First().RowId;
        }

        var normalizedBatch = batchNo.Trim();
        var matched = new List<(QualityInspectionCandidateRow Row, bool HasBatch)>();

        foreach (var row in rows)
        {
            var hasRowBatch = !string.IsNullOrWhiteSpace(row.RowBatchNo);
            var hasBundle = row.BundleBatchNumbers != null && row.BundleBatchNumbers.Count > 0;
            var hasRejectedBundle = row.RejectedBundleBatchNumbers != null && row.RejectedBundleBatchNumbers.Count > 0;

            var directBatchMatch = hasRowBatch
                && string.Equals(row.RowBatchNo!.Trim(), normalizedBatch, StringComparison.OrdinalIgnoreCase);
            var bundleBatchMatch = hasBundle
                && row.BundleBatchNumbers!.Any(b => string.Equals(b?.Trim(), normalizedBatch, StringComparison.OrdinalIgnoreCase));

            var hasBatch = directBatchMatch || bundleBatchMatch;
            var hasNoBatch = !hasRowBatch && !hasBundle;

            if (hasRejectedBundle)
            {
                // Per ERPNext PR #70735: a fully rejected row holds its batch only in its rejected bundle.
                var fullyRejected = hasNoBatch && row.AcceptedQty == 0m;
                if (fullyRejected)
                {
                    var rejectedMatch = row.RejectedBundleBatchNumbers!
                        .Any(b => string.Equals(b?.Trim(), normalizedBatch, StringComparison.OrdinalIgnoreCase));
                    hasBatch = hasBatch || rejectedMatch;
                    hasNoBatch = false;
                }
            }

            if (hasBatch || hasNoBatch)
            {
                matched.Add((row, hasBatch));
            }
        }

        if (matched.Count == 0)
            return null;

        return matched
            .OrderByDescending(m => m.HasBatch)
            .ThenBy(m => m.Row.RowIdx)
            .First()
            .Row.RowId;
    }
}

/// <summary>Candidate child document row for Quality Inspection batch row matching (ERPNext PR #70735).</summary>
public readonly record struct QualityInspectionCandidateRow(
    Guid RowId,
    int RowIdx,
    string? RowBatchNo = null,
    decimal AcceptedQty = 0m,
    IReadOnlyList<string>? BundleBatchNumbers = null,
    IReadOnlyList<string>? RejectedBundleBatchNumbers = null,
    bool HasQualityInspection = false);
