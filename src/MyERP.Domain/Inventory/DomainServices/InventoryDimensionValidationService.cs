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
            fields.Add(new MandatoryInventoryDimensionField(
                $"rejected_{fieldName}",
                JoinConditions(condition, "doc.rejected_qty > 0")));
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
        var isStockUpdateOptionalInvoice =
            string.Equals(normalized, "SalesInvoice", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase);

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

        var mandatoryDimensions = GetMandatoryInventoryDimensions(childDocumentType, dimensions);
        if (mandatoryDimensions.Count == 0 || rows == null || rows.Count == 0)
        {
            return;
        }

        var normalizedChild = childDocumentType.Trim();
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

        return true;
    }
}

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
    string? ParentDetailDocName = null);
