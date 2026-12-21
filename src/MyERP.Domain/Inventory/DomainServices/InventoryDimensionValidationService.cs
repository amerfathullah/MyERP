using System;
using System.Collections.Generic;
using Volo.Abp;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Server-side mandatory Inventory Dimension enforcement for stock transactions.
/// Port of ERPNext PRs #71878 &amp; #71879 (<c>StockController.validate_inventory_dimension_mandatory</c>):
/// - Skips cancelled documents (<c>isCancelled == true</c>) so cancellation is never blocked.
/// - Skips Sales Invoice and Purchase Invoice when <c>updateStock == false</c> (moves no stock).
/// - Skips draft documents when <c>ignoreMandatory == true</c> (enforced on submit).
/// - Skips non-stock / service item rows (<c>isStockItem == false</c>).
/// - Evaluates optional condition predicates per dimension before throwing.
/// </summary>
public class InventoryDimensionValidationService : DomainService
{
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
}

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
    Guid? TargetWarehouseId = null);
