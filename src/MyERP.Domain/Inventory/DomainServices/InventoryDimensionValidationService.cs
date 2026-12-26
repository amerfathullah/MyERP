using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Server-side mandatory Inventory Dimension enforcement for stock transactions.
/// Port of ERPNext PRs #71878 &amp; #71879 (<c>StockController.validate_inventory_dimension_mandatory</c> &amp;
/// <c>inventory_dimension.py: get_mandatory_inventory_dimensions / get_mandatory_dimension_fields</c>):
/// - Skips cancelled documents (<c>isCancelled == true</c>) so cancellation is never blocked.
/// - Skips Sales Invoice and Purchase Invoice when <c>updateStock == false</c> (moves no stock).
/// - Skips draft documents when <c>ignoreMandatory == true</c> (enforced on submit).
/// - Skips non-stock / service item rows (<c>isStockItem == false</c>).
/// - Resolves source, rejected (<c>rejected_{field}</c>), and transfer (<c>to_{field}</c> / <c>from_{field}</c>)
///   mandatory fields per child document type.
/// </summary>
public class InventoryDimensionValidationService : DomainService
{
    private static readonly Dictionary<string, string> MandatorySourceConditions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Stock Entry Detail"] = "doc.s_warehouse",
        ["StockEntryItem"] = "doc.s_warehouse",
        ["Purchase Receipt Item"] = "doc.qty",
        ["PurchaseReceiptItem"] = "doc.qty",
        ["Purchase Invoice Item"] = "doc.qty",
        ["PurchaseInvoiceItem"] = "doc.qty",
        ["Subcontracting Receipt Supplied Item"] = "doc.reference_name",
        ["SubcontractingReceiptSuppliedItem"] = "doc.reference_name",
        ["Packed Item"] = "doc.parent_detail_docname and parent.doctype in ('Delivery Note', 'Sales Invoice', 'POS Invoice')",
        ["PackedItem"] = "doc.parent_detail_docname and parent.doctype in ('Delivery Note', 'Sales Invoice', 'POS Invoice')",
    };

    private static readonly Dictionary<string, (string Prefix, string Condition)> TransferDimensionFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Stock Entry Detail"] = ("to_", "doc.t_warehouse"),
        ["StockEntryItem"] = ("to_", "doc.t_warehouse"),
        ["Delivery Note Item"] = ("to_", "parent.is_internal_customer == 1"),
        ["DeliveryNoteItem"] = ("to_", "parent.is_internal_customer == 1"),
        ["Sales Invoice Item"] = ("to_", "parent.is_internal_customer == 1"),
        ["SalesInvoiceItem"] = ("to_", "parent.is_internal_customer == 1"),
        ["Purchase Receipt Item"] = ("from_", "parent.is_internal_supplier == 1"),
        ["PurchaseReceiptItem"] = ("from_", "parent.is_internal_supplier == 1"),
        ["Purchase Invoice Item"] = ("from_", "parent.is_internal_supplier == 1"),
        ["PurchaseInvoiceItem"] = ("from_", "parent.is_internal_supplier == 1"),
    };

    private static readonly HashSet<string> RejectedDimensionDocTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Purchase Receipt Item",
        "PurchaseReceiptItem",
        "Purchase Invoice Item",
        "PurchaseInvoiceItem",
    };

    /// <summary>
    /// Joins non-empty condition fragments with <c> and </c> wrapped in parentheses per ERPNext PR #71878
    /// (<c>inventory_dimension.py: join_conditions</c>). Returns null when all inputs are blank.
    /// </summary>
    public static string? JoinConditions(params string?[] conditions)
    {
        var nonEmpty = conditions
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => $"({c!.Trim()})")
            .ToList();

        return nonEmpty.Count == 0 ? null : string.Join(" and ", nonEmpty);
    }

    /// <summary>
    /// Filters configured Inventory Dimensions to those mandatory (always or conditionally via
    /// <see cref="InventoryDimensionDefinition.MandatoryDependsOnBackend"/>) for <paramref name="childDocumentType"/>
    /// per ERPNext PR #71878 (<c>get_mandatory_inventory_dimensions</c>).
    /// </summary>
    public static IReadOnlyList<InventoryDimensionDefinition> GetMandatoryInventoryDimensions(
        string childDocumentType,
        IEnumerable<InventoryDimensionDefinition>? dimensions)
    {
        if (string.IsNullOrWhiteSpace(childDocumentType) || dimensions == null)
        {
            return Array.Empty<InventoryDimensionDefinition>();
        }

        var normalized = childDocumentType.Trim();
        return dimensions
            .Where(d => (d.ApplyToAllDocumentTypes || string.Equals(d.DocumentType?.Trim(), normalized, StringComparison.OrdinalIgnoreCase))
                && (d.IsRequired || !string.IsNullOrWhiteSpace(d.MandatoryDependsOnBackend)))
            .ToList();
    }

    /// <summary>
    /// Returns the <c>(FieldName, Condition)</c> pairs that a row of <paramref name="childDocumentType"/>
    /// must populate for <paramref name="dimension"/> per ERPNext PR #71878 (<c>get_mandatory_dimension_fields</c>):
    /// - Base source field (plus doctype source condition &amp; optional backend condition)
    /// - <c>rejected_{source_fieldname}</c> on Purchase Receipt / Purchase Invoice rows when <c>doc.rejected_qty &gt; 0</c>
    /// - Transfer target/source field (<c>to_</c> / <c>from_</c>) on Stock Entry &amp; internal transfer rows.
    /// </summary>
    public static IReadOnlyList<MandatoryInventoryDimensionField> GetMandatoryDimensionFields(
        string childDocumentType,
        InventoryDimensionDefinition dimension)
    {
        var fieldName = dimension.SourceFieldName;
        var backendCondition = dimension.IsRequired ? null : dimension.MandatoryDependsOnBackend?.Trim();
        MandatorySourceConditions.TryGetValue(childDocumentType.Trim(), out var sourceCondition);
        var condition = JoinConditions(sourceCondition, backendCondition);

        var fields = new List<MandatoryInventoryDimensionField>
        {
            new(fieldName, condition),
        };

        if (RejectedDimensionDocTypes.Contains(childDocumentType.Trim()))
        {
            // Per ERPNext PR #72517: rejected dimension depends on rejected_qty > 0 and backend condition,
            // independent of accepted qty (`doc.qty`), so 100%-rejected rows require rejected_{field} only.
            fields.Add(new MandatoryInventoryDimensionField(
                $"rejected_{fieldName}",
                JoinConditions("doc.rejected_qty > 0", backendCondition)));
        }

        if (TransferDimensionFields.TryGetValue(childDocumentType.Trim(), out var transfer))
        {
            fields.Add(new MandatoryInventoryDimensionField(
                transfer.Prefix + fieldName,
                JoinConditions(transfer.Condition, backendCondition)));
        }

        return fields;
    }

    public static bool ShouldSkipMandatoryInventoryDimensionCheck(
        string? documentType,
        bool isCancelled,
        bool isDraft,
        bool ignoreMandatory,
        bool updateStock = true)
    {
        if (isCancelled)
        {
            return true;
        }

        var normalized = documentType?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim() ?? string.Empty;
        // Per ERPNext PR #72517: POS Invoice without Update Stock moves no stock either
        var isStockUpdateOptionalInvoice =
            string.Equals(normalized, "SalesInvoice", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "POSInvoice", StringComparison.OrdinalIgnoreCase);

        if (isStockUpdateOptionalInvoice && !updateStock)
        {
            return true;
        }

        if (isDraft && ignoreMandatory)
        {
            return true;
        }

        return false;
    }

    public static void ValidateMandatoryDimensions(
        string? documentType,
        bool isCancelled,
        bool isDraft,
        bool ignoreMandatory,
        bool updateStock,
        IReadOnlyList<InventoryDimensionRule> mandatoryDimensions,
        IReadOnlyList<InventoryDimensionRowSnapshot> rows)
    {
        if (ShouldSkipMandatoryInventoryDimensionCheck(documentType, isCancelled, isDraft, ignoreMandatory, updateStock))
        {
            return;
        }

        if (mandatoryDimensions == null || mandatoryDimensions.Count == 0 || rows == null || rows.Count == 0)
        {
            return;
        }

        foreach (var dimension in mandatoryDimensions)
        {
            foreach (var row in rows)
            {
                if (!row.IsStockItem)
                {
                    continue;
                }

                if (dimension.Condition != null && !dimension.Condition(row))
                {
                    continue;
                }

                var hasValue = row.DimensionValues != null
                    && row.DimensionValues.TryGetValue(dimension.FieldName, out var val)
                    && !string.IsNullOrWhiteSpace(val);

                if (!hasValue)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("row", row.RowIndex)
                        .WithData("dimension", dimension.DimensionName)
                        .WithData("fieldName", dimension.FieldName)
                        .WithData("detail",
                            $"Row #{row.RowIndex}: {dimension.FieldLabel} is mandatory for the Inventory Dimension {dimension.DimensionName}.");
                }
            }
        }
    }

    /// <summary>
    /// Validates mandatory Inventory Dimension fields (source, rejected, and transfer) for a child table
    /// using ERPNext PR #71878's built-in doctype condition matrix.
    /// </summary>
    public static void ValidateMandatoryDimensions(
        string? parentDocumentType,
        string childDocumentType,
        bool isCancelled,
        bool isDraft,
        bool ignoreMandatory,
        bool updateStock,
        IReadOnlyList<InventoryDimensionDefinition> dimensions,
        IReadOnlyList<InventoryDimensionRowSnapshot> rows,
        Func<string, InventoryDimensionRowSnapshot, bool>? backendConditionEvaluator = null)
    {
        if (ShouldSkipMandatoryInventoryDimensionCheck(parentDocumentType, isCancelled, isDraft, ignoreMandatory, updateStock))
        {
            return;
        }

        // Per ERPNext PR #72517: supplied raw material rows are rebuilt on every save,
        // so enforce mandatory inventory dimensions on them at submit rather than draft save.
        var normalizedChild = childDocumentType.Trim();
        if (isDraft && (string.Equals(normalizedChild, "Subcontracting Receipt Supplied Item", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedChild, "SubcontractingReceiptSuppliedItem", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var mandatoryDimensions = GetMandatoryInventoryDimensions(childDocumentType, dimensions);
        if (mandatoryDimensions.Count == 0 || rows == null || rows.Count == 0)
        {
            return;
        }
        foreach (var dimension in mandatoryDimensions)
        {
            var backendCondition = dimension.IsRequired ? null : dimension.MandatoryDependsOnBackend?.Trim();
            var fields = GetMandatoryDimensionFields(normalizedChild, dimension);

            foreach (var row in rows)
            {
                if (!row.IsStockItem)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(backendCondition)
                    && backendConditionEvaluator != null
                    && !backendConditionEvaluator(backendCondition, row))
                {
                    continue;
                }

                foreach (var field in fields)
                {
                    if (!IsBuiltInFieldConditionMet(normalizedChild, field.FieldName, dimension.SourceFieldName, parentDocumentType, row))
                    {
                        continue;
                    }

                    var hasValue = row.DimensionValues != null
                        && row.DimensionValues.TryGetValue(field.FieldName, out var val)
                        && !string.IsNullOrWhiteSpace(val);

                    if (!hasValue)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("row", row.RowIndex)
                            .WithData("dimension", dimension.DimensionName)
                            .WithData("fieldName", field.FieldName)
                            .WithData("detail",
                                $"Row #{row.RowIndex}: {field.FieldName} is mandatory for the Inventory Dimension {dimension.DimensionName}.");
                    }
                }
            }
        }
    }

    private static bool IsBuiltInFieldConditionMet(
        string childDocumentType,
        string fieldName,
        string sourceFieldName,
        string? parentDocumentType,
        InventoryDimensionRowSnapshot row)
    {
        if (string.Equals(fieldName, $"rejected_{sourceFieldName}", StringComparison.OrdinalIgnoreCase))
        {
            return row.RejectedQty > 0m;
        }

        if (string.Equals(fieldName, $"to_{sourceFieldName}", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(childDocumentType, "Stock Entry Detail", StringComparison.OrdinalIgnoreCase)
                || string.Equals(childDocumentType, "StockEntryItem", StringComparison.OrdinalIgnoreCase))
            {
                return row.TargetWarehouseId.HasValue;
            }

            return row.IsInternalCustomer;
        }

        if (string.Equals(fieldName, $"from_{sourceFieldName}", StringComparison.OrdinalIgnoreCase))
        {
            return row.IsInternalSupplier;
        }

        if (string.Equals(childDocumentType, "Stock Entry Detail", StringComparison.OrdinalIgnoreCase)
            || string.Equals(childDocumentType, "StockEntryItem", StringComparison.OrdinalIgnoreCase))
        {
            return row.SourceWarehouseId.HasValue;
        }

        if (string.Equals(childDocumentType, "Subcontracting Receipt Supplied Item", StringComparison.OrdinalIgnoreCase)
            || string.Equals(childDocumentType, "SubcontractingReceiptSuppliedItem", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(row.ReferenceName);
        }

        if (string.Equals(childDocumentType, "Packed Item", StringComparison.OrdinalIgnoreCase)
            || string.Equals(childDocumentType, "PackedItem", StringComparison.OrdinalIgnoreCase))
        {
            var normalizedParent = parentDocumentType?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim() ?? string.Empty;
            var isDeliveryOrInvoice =
                string.Equals(normalizedParent, "DeliveryNote", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedParent, "SalesInvoice", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedParent, "POSInvoice", StringComparison.OrdinalIgnoreCase);
            return !string.IsNullOrWhiteSpace(row.ParentDetailDocName) && isDeliveryOrInvoice;
        }

        if (RejectedDimensionDocTypes.Contains(childDocumentType))
        {
            // Per ERPNext PR #72517: base accepted dimension on PR/PI rows is required only when accepted qty > 0
            return row.AcceptedQty > 0m;
        }

        return true;
    }

    /// <summary>
    /// Validates Inventory Dimension balance when an inward entry is cancelled (and across future entries)
    /// per ERPNext PR #72514 (<c>StockLedgerEntry.validate_future_dimension_balance_after_voucher</c>):
    /// - Skips non-negative ledger changes and skips repost entries (<paramref name="isRepostEntry"/> = true,
    ///   e.g. Landed Cost Voucher / recreate_stock_ledgers where entries are immediately re-posted).
    /// - On normal cancel (<paramref name="isCancelled"/> = true), rejects if balance after previous transaction
    ///   is already negative or if any subsequent dimension movement drives balance below zero.
    /// </summary>
    public static void ValidateInventoryDimensionBalanceOnCancel(
        decimal actualQty,
        decimal availableQtyAfterPrevTransaction,
        IEnumerable<decimal>? futureDimensionQtys,
        bool isCancelled,
        bool isRepostEntry,
        string dimensionLabel,
        int precision = 2)
    {
        if (actualQty >= 0m || (isCancelled && isRepostEntry))
        {
            return;
        }

        var balance = Math.Round(availableQtyAfterPrevTransaction, precision, MidpointRounding.AwayFromZero);
        if (isCancelled && balance < 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                .WithData("dimension", dimensionLabel)
                .WithData("balance", balance)
                .WithData("detail", $"Insufficient stock balance ({balance}) for Inventory Dimension {dimensionLabel} after cancelling inward entry.");
        }

        if (futureDimensionQtys == null)
        {
            return;
        }

        foreach (var futureQty in futureDimensionQtys)
        {
            balance = Math.Round(balance + futureQty, precision, MidpointRounding.AwayFromZero);
            if (balance < 0m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                    .WithData("dimension", dimensionLabel)
                    .WithData("balance", balance)
                    .WithData("detail", $"Future stock balance ({balance}) becomes negative for Inventory Dimension {dimensionLabel}.");
            }
        }
    }

    /// <summary>
    /// Maps transit inventory dimension values from an internal transfer delivery/invoice onto its
    /// counterpart internal transfer receipt (<c>from_{field}</c> &lt;- source <c>to_{field}</c>)
    /// per ERPNext PR #72516 (<c>sales_invoice/mapper.py</c> / <c>delivery_note.py</c>).
    /// </summary>
    public static Dictionary<string, string?> MapInternalTransferTransitDimensions(
        IReadOnlyDictionary<string, string?>? sourceRowDimensions,
        IEnumerable<string> dimensionSourceFieldNames)
    {
        var mapped = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (sourceRowDimensions == null || dimensionSourceFieldNames == null)
        {
            return mapped;
        }

        foreach (var fieldName in dimensionSourceFieldNames)
        {
            if (string.IsNullOrWhiteSpace(fieldName))
                continue;

            var trimmed = fieldName.Trim();
            var transitKey = $"to_{trimmed}";
            if (sourceRowDimensions.TryGetValue(transitKey, out var transitVal) && !string.IsNullOrWhiteSpace(transitVal))
            {
                mapped[$"from_{trimmed}"] = transitVal;
            }
        }

        return mapped;
    }

    /// <summary>
    /// Extracts a plain field-value dictionary for Inventory Dimension condition evaluation per
    /// ERPNext PR #65949 (<c>inventory_dimension.py: get_field_values</c>): excludes virtual fields
    /// and callable/non-data values, and always includes <c>doctype</c> when provided.
    /// </summary>
    public static Dictionary<string, object?> BuildConditionFieldValues(
        string? documentType,
        IReadOnlyDictionary<string, object?>? fieldValues,
        ISet<string>? virtualFieldNames = null)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (fieldValues != null)
        {
            foreach (var kvp in fieldValues)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key))
                    continue;

                var key = kvp.Key.Trim();
                if (virtualFieldNames != null && virtualFieldNames.Contains(key))
                    continue;

                // Never expose delegates/methods in condition evaluation bags
                if (kvp.Value is Delegate)
                    continue;

                values[key] = kvp.Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(documentType))
        {
            values["doctype"] = documentType.Trim();
        }

        return values;
    }

    /// <summary>
    /// Builds the sanitized <c>doc</c> (and optional <c>parent</c>) field-value context for evaluating
    /// Inventory Dimension conditions per ERPNext PR #65949 (<c>get_condition_values</c>), ensuring
    /// condition expressions run against plain field values rather than live document instances.
    /// </summary>
    public static InventoryDimensionConditionContext BuildConditionEvaluationContext(
        string? documentType,
        IReadOnlyDictionary<string, object?>? docFieldValues,
        string? parentDocumentType = null,
        IReadOnlyDictionary<string, object?>? parentFieldValues = null,
        ISet<string>? docVirtualFields = null,
        ISet<string>? parentVirtualFields = null)
    {
        var docBag = BuildConditionFieldValues(documentType, docFieldValues, docVirtualFields);
        Dictionary<string, object?>? parentBag = null;
        if (parentFieldValues != null || !string.IsNullOrWhiteSpace(parentDocumentType))
        {
            parentBag = BuildConditionFieldValues(parentDocumentType, parentFieldValues, parentVirtualFields);
        }

        return new InventoryDimensionConditionContext(docBag, parentBag);
    }

    /// <summary>
    /// Filters Inventory Dimension rules whose conditions pass against the sanitized plain field-value
    /// context (PR #65949) rather than live document objects.
    /// </summary>
    public static List<InventoryDimensionDefinition> EvaluateInventoryDimensionsOnFieldValues(
        IReadOnlyList<InventoryDimensionDefinition> dimensions,
        InventoryDimensionConditionContext context,
        Func<string, InventoryDimensionConditionContext, bool>? conditionEvaluator = null)
    {
        var matched = new List<InventoryDimensionDefinition>();
        if (dimensions == null || dimensions.Count == 0)
        {
            return matched;
        }

        foreach (var dimension in dimensions)
        {
            var cond = dimension.MandatoryDependsOnBackend?.Trim();
            if (!string.IsNullOrWhiteSpace(cond)
                && conditionEvaluator != null
                && !conditionEvaluator(cond, context))
            {
                continue;
            }

            matched.Add(dimension);
        }

        return matched;
    }

    /// <summary>
    /// Compares expected vs actual Inventory Dimension values on a Stock Ledger Entry (e.g., End Transit
    /// Stock Entry) per ERPNext PR #63859 (<c>stock_ledger_entry.py</c>): treats empty/whitespace strings
    /// and <c>null</c> identically as unset (<c>"Not Set"</c>) so blank-vs-null never raises a spurious mismatch.
    /// </summary>
    public static List<string> FindInventoryDimensionMismatches(
        IEnumerable<(string DimensionName, string FieldName)> dimensions,
        IReadOnlyDictionary<string, string?>? expectedValues,
        IReadOnlyDictionary<string, string?>? actualValues)
    {
        var mismatches = new List<string>();
        if (dimensions == null)
        {
            return mismatches;
        }

        foreach (var (dimensionName, fieldName) in dimensions)
        {
            if (string.IsNullOrWhiteSpace(fieldName))
                continue;

            var key = fieldName.Trim();
            string? expected = null;
            if (expectedValues != null && expectedValues.TryGetValue(key, out var rawExpected) && !string.IsNullOrWhiteSpace(rawExpected))
            {
                expected = rawExpected.Trim();
            }

            string? actual = null;
            if (actualValues != null && actualValues.TryGetValue(key, out var rawActual) && !string.IsNullOrWhiteSpace(rawActual))
            {
                actual = rawActual.Trim();
            }

            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                mismatches.Add($"{dimensionName}: expected \"{expected ?? "Not Set"}\", got \"{actual ?? "Not Set"}\"");
            }
        }

        return mismatches;
    }
}

public sealed record InventoryDimensionConditionContext(
    IReadOnlyDictionary<string, object?> Doc,
    IReadOnlyDictionary<string, object?>? Parent = null);

public sealed record InventoryDimensionDefinition(
    string DimensionName,
    string SourceFieldName,
    string? DocumentType,
    bool ApplyToAllDocumentTypes,
    bool IsRequired,
    string? MandatoryDependsOnBackend = null);

public readonly record struct MandatoryInventoryDimensionField(
    string FieldName,
    string? Condition);

public sealed record InventoryDimensionRule(
    string DimensionName,
    string FieldName,
    string FieldLabel,
    Func<InventoryDimensionRowSnapshot, bool>? Condition = null);

public sealed record InventoryDimensionRowSnapshot(
    int RowIndex,
    bool IsStockItem,
    IReadOnlyDictionary<string, string?>? DimensionValues,
    Guid? SourceWarehouseId = null,
    Guid? TargetWarehouseId = null,
    decimal RejectedQty = 0m,
    bool IsInternalCustomer = false,
    bool IsInternalSupplier = false,
    string? ReferenceName = null,
    string? ParentDetailDocName = null,
    decimal AcceptedQty = 1m);
