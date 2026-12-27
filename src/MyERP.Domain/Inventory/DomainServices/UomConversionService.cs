using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Resolves UOM conversion factors for transactions.
/// Priority: item-specific conversion → global conversion → 1.0 (same UOM).
/// Per ERPNext: conversion_factor auto-resets when UOM matches stock_UOM.
/// </summary>
public class UomConversionService : DomainService
{
    private readonly IRepository<UomConversion, Guid> _repository;

    public UomConversionService(IRepository<UomConversion, Guid> repository)
    {
        _repository = repository;
    }

    /// <summary>
    /// Gets the conversion factor from transactionUom to stockUom for an item.
    /// Returns the factor to multiply transaction qty by to get stock qty.
    /// Priority: item-specific → global → 1.0 (if same UOM or no conversion found).
    /// </summary>
    public virtual async Task<decimal> GetConversionFactorAsync(
        Guid? itemId, string transactionUom, string stockUom, Guid? variantOfItemId = null)
    {
        var factor = await TryFindConversionFactorAsync(itemId, transactionUom, stockUom, variantOfItemId, templateStockUom: null);
        return factor ?? 1m;
    }

    /// <summary>
    /// Gets the conversion factor with explicit <paramref name="templateStockUom"/> so template UOM
    /// conversions are skipped when a variant has a different stock UOM per ERPNext PR #70701 (commit 0ec35a51d8).
    /// </summary>
    public async Task<decimal> GetConversionFactorAsync(
        Guid? itemId, string transactionUom, string stockUom, Guid? variantOfItemId, string? templateStockUom)
    {
        var factor = await TryFindConversionFactorAsync(itemId, transactionUom, stockUom, variantOfItemId, templateStockUom);
        return factor ?? 1m;
    }

    /// <summary>
    /// Returns true if a variant with <paramref name="variantStockUom"/> is allowed to inherit UOM
    /// conversion rows from its template item per ERPNext PR #70701 (commit 0ec35a51d8):
    /// only when the template's stock UOM matches the variant's stock UOM (or is unknown).
    /// </summary>
    public static bool CanUseTemplateUomConversion(string? templateStockUom, string variantStockUom)
    {
        if (string.IsNullOrWhiteSpace(templateStockUom))
            return true;

        return string.Equals(templateStockUom.Trim(), variantStockUom?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets the conversion factor from transactionUom to stockUom and throws if no conversion factor is defined
    /// when transactionUom differs from stockUom (ERPNext get_conversion_factor(..., throw_if_missing=True), commit 7754616e80).
    /// </summary>
    public async Task<decimal> GetRequiredConversionFactorAsync(
        Guid? itemId, string transactionUom, string stockUom, Guid? variantOfItemId = null, string? templateStockUom = null,
        string? itemName = null)
    {
        var factor = await TryFindConversionFactorAsync(itemId, transactionUom, stockUom, variantOfItemId, templateStockUom);
        if (!factor.HasValue || factor.Value <= 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.UomNotConfiguredForItem)
                .WithData("uom", transactionUom)
                .WithData("stockUom", stockUom)
                .WithData("itemId", itemId?.ToString() ?? string.Empty)
                .WithData("item", itemName ?? itemId?.ToString() ?? string.Empty);
        }

        return factor.Value;
    }

    private async Task<decimal?> TryFindConversionFactorAsync(
        Guid? itemId, string transactionUom, string stockUom, Guid? variantOfItemId = null, string? templateStockUom = null)
    {
        if (string.IsNullOrWhiteSpace(transactionUom)
            || string.Equals(transactionUom, stockUom, StringComparison.OrdinalIgnoreCase))
            return 1m;

        var query = await _repository.GetQueryableAsync();

        // Priority 1: item-specific conversion
        if (itemId.HasValue)
        {
            var itemConversion = query
                .FirstOrDefault(c => c.ItemId == itemId.Value
                    && c.FromUom == transactionUom && c.ToUom == stockUom);

            if (itemConversion != null)
                return itemConversion.ConversionFactor;

            // Check reverse direction
            var reverseItemConversion = query
                .FirstOrDefault(c => c.ItemId == itemId.Value
                    && c.FromUom == stockUom && c.ToUom == transactionUom);

            if (reverseItemConversion != null)
                return 1m / reverseItemConversion.ConversionFactor;
        }

        // Priority 1b: variant template conversion (per PR #57553 & PR #70701:
        // skip template conversions when the variant has a different stock UOM than its template)
        if (variantOfItemId.HasValue)
        {
            var resolvedTemplateStockUom = templateStockUom;
            if (string.IsNullOrWhiteSpace(resolvedTemplateStockUom) && LazyServiceProvider != null)
            {
                var itemRepo = LazyServiceProvider.LazyGetService<IRepository<Item, Guid>>();
                if (itemRepo != null)
                {
                    var templateItem = await itemRepo.FindAsync(variantOfItemId.Value);
                    resolvedTemplateStockUom = templateItem?.Uom;
                }
            }

            if (CanUseTemplateUomConversion(resolvedTemplateStockUom, stockUom))
            {
                var templateConversion = query
                    .FirstOrDefault(c => c.ItemId == variantOfItemId.Value
                        && c.FromUom == transactionUom && c.ToUom == stockUom);

                if (templateConversion != null)
                    return templateConversion.ConversionFactor;

                var reverseTemplateConversion = query
                    .FirstOrDefault(c => c.ItemId == variantOfItemId.Value
                        && c.FromUom == stockUom && c.ToUom == transactionUom);

                if (reverseTemplateConversion != null)
                    return 1m / reverseTemplateConversion.ConversionFactor;
            }
        }

        // Priority 2: global conversion (ItemId = null, strictly positive per PR #62336)
        var globalConversion = query
            .FirstOrDefault(c => c.ItemId == null
                && c.FromUom == transactionUom && c.ToUom == stockUom && c.ConversionFactor > 0);

        if (globalConversion != null)
            return globalConversion.ConversionFactor;

        // Check reverse global
        var reverseGlobal = query
            .FirstOrDefault(c => c.ItemId == null
                && c.FromUom == stockUom && c.ToUom == transactionUom && c.ConversionFactor > 0);

        if (reverseGlobal != null && reverseGlobal.ConversionFactor > 0)
            return Math.Round(1m / reverseGlobal.ConversionFactor, 9);

        // Priority 3: Intermediate conversion via shared source UOM (per PR #58305 & PR #62336 positive guard)
        // e.g. Kg -> mg (1,000,000) and Kg -> g (1,000) => g -> mg = 1,000,000 / 1,000 = 1,000
        var sharedSource = (
            from first in query.Where(c => c.ItemId == null && c.ToUom == stockUom && c.ConversionFactor > 0)
            join second in query.Where(c => c.ItemId == null && c.ToUom == transactionUom && c.ConversionFactor > 0)
                on first.FromUom equals second.FromUom
            select Math.Round(first.ConversionFactor / second.ConversionFactor, 9)
        ).FirstOrDefault();

        if (sharedSource > 0)
            return sharedSource;

        // Priority 4: Intermediate conversion via shared target UOM (per PR #58305 & PR #62336 positive guard)
        // e.g. 3 Kg Bag -> Kg (3) and 25 Kg Bag -> Kg (25) => 3 Kg Bag -> 25 Kg Bag = 3 / 25 = 0.12
        var sharedTarget = (
            from first in query.Where(c => c.ItemId == null && c.FromUom == transactionUom && c.ConversionFactor > 0)
            join second in query.Where(c => c.ItemId == null && c.FromUom == stockUom && c.ConversionFactor > 0)
                on first.ToUom equals second.ToUom
            select Math.Round(first.ConversionFactor / second.ConversionFactor, 9)
        ).FirstOrDefault();

        if (sharedTarget > 0)
            return sharedTarget;

        return null;
    }

    /// <summary>
    /// Converts a quantity from transaction UOM to stock UOM.
    /// </summary>
    public async Task<decimal> ConvertToStockQtyAsync(
        Guid? itemId, string transactionUom, string stockUom, decimal transactionQty)
    {
        var factor = await GetConversionFactorAsync(itemId, transactionUom, stockUom);
        return transactionQty * factor;
    }

    /// <summary>
    /// Converts stock quantity to purchase UOM quantity.
    /// Per ERPNext PR #57873 / commit ee8eb18daf:
    /// When ConsiderMinimumOrderQty is active and standard nearest rounding dips below
    /// min_order_qty, takes the grid-ceiling to ensure stock equivalent meets minimum order qty.
    /// </summary>
    public static decimal CalculatePurchaseUomQty(
        decimal plannedStockQty,
        decimal conversionFactor,
        decimal minOrderQty = 0m,
        bool considerMinOrderQty = false,
        int precision = 4)
    {
        if (conversionFactor <= 0) return plannedStockQty;

        var qty = Math.Round(plannedStockQty / conversionFactor, precision);
        if (considerMinOrderQty && minOrderQty > 0 && (qty * conversionFactor) < minOrderQty && minOrderQty <= plannedStockQty)
        {
            var factor = (decimal)Math.Pow(10, precision);
            qty = Math.Ceiling((minOrderQty / conversionFactor) * factor) / factor;
        }

        return qty;
    }

    /// <summary>
    /// Calculates the purchase order quantity from required stock quantity and minimum order quantity,
    /// rounding up to a whole number when the UOM requires whole numbers and checking whole-pack coverage
    /// at stock_qty precision so real shortages on large quantities are not treated as float noise
    /// (ERPNext commit d172ca0198 / PR #64310).
    /// </summary>
    public static decimal CalculateWholePackPurchaseOrderQty(
        decimal requiredStockQty,
        decimal minOrderQty,
        decimal conversionFactor,
        bool mustBeWholeNumber,
        int stockQtyPrecision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var stockQty = Math.Max(requiredStockQty, minOrderQty);
        var qty = stockQty / factor;
        if (mustBeWholeNumber)
        {
            qty = Math.Ceiling(qty);
            if (Math.Round((qty - 1m) * factor - stockQty, stockQtyPrecision, MidpointRounding.AwayFromZero) >= 0m)
            {
                qty -= 1m;
            }
        }

        return qty;
    }

    /// <summary>
    /// Validates whether the given transaction UOMs are permitted for the items.
    /// Per ERPNext PR #59754 (commit 8ba7a8ee34):
    /// When AllowUomWithConversionRateDefinedInItem is enabled, any UOM different from the stock UOM
    /// must have an explicit conversion rate defined in the item (or its variant template) with conversion_factor > 0.
    /// </summary>
    public async Task ValidateItemUomsAsync(
        IEnumerable<(Item item, string? uom)> rows,
        bool isRestrictionEnabled)
    {
        if (!isRestrictionEnabled) return;

        var rowsToValidate = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.uom) && !string.Equals(r.uom, r.item.Uom, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (!rowsToValidate.Any()) return;

        var itemIds = rowsToValidate.Select(r => r.item.Id)
            .Concat(rowsToValidate.Where(r => r.item.VariantOfId.HasValue).Select(r => r.item.VariantOfId!.Value))
            .Distinct()
            .ToList();

        var query = await _repository.GetQueryableAsync();
        var conversions = query
            .Where(c => c.ItemId.HasValue && itemIds.Contains(c.ItemId.Value) && c.ConversionFactor > 0)
            .ToList();

        foreach (var (item, uom) in rowsToValidate)
        {
            var allowedForThisItem = conversions.Any(c =>
                (c.ItemId == item.Id || (item.VariantOfId.HasValue && c.ItemId == item.VariantOfId.Value))
                && ((string.Equals(c.FromUom, uom, StringComparison.OrdinalIgnoreCase) && string.Equals(c.ToUom, item.Uom, StringComparison.OrdinalIgnoreCase))
                    || (string.Equals(c.FromUom, item.Uom, StringComparison.OrdinalIgnoreCase) && string.Equals(c.ToUom, uom, StringComparison.OrdinalIgnoreCase))));

            if (!allowedForThisItem)
            {
                throw new BusinessException(MyERPDomainErrorCodes.UomNotConfiguredForItem)
                    .WithData("uom", uom ?? string.Empty)
                    .WithData("item", item.ItemCode ?? string.Empty);
            }
        }
    }

    /// <summary>
    /// Prepares duplicated Item fields while preserving all copied UOM conversion rows per ERPNext PR #66395
    /// (<c>item.js: Duplicate</c>): clears <c>ItemName</c> when it matched <c>ItemCode</c>, clears
    /// <c>Description</c> when it matched <c>ItemCode</c>, and keeps all copied <c>(Uom, ConversionFactor)</c>
    /// entries intact without re-triggering <c>stock_uom</c> wipe.
    /// </summary>
    public static (string? ItemName, string? Description, IReadOnlyList<(string Uom, decimal ConversionFactor)> PreservedUoms)
        PrepareDuplicatedItemFieldsKeepingUoms(
            string sourceItemCode,
            string? sourceItemName,
            string? sourceDescription,
            IEnumerable<(string Uom, decimal ConversionFactor)>? sourceUoms)
    {
        var newName = string.Equals(sourceItemName, sourceItemCode, StringComparison.Ordinal)
            ? null
            : sourceItemName;
        var newDescription = string.Equals(sourceDescription, sourceItemCode, StringComparison.Ordinal)
            ? null
            : sourceDescription;
        var preserved = sourceUoms?.ToList() ?? new List<(string Uom, decimal ConversionFactor)>();

        return (newName, newDescription, preserved);
    }

    /// <summary>
    /// Resolves a transaction row's UOM conversion factor without silently defaulting missing
    /// non-stock UOM conversions to <c>1</c> per ERPNext PR #71763 (<c>transaction.js</c>):
    /// defaults to <c>1</c> only when <paramref name="rowUom"/> is unset or matches <paramref name="stockUom"/>;
    /// otherwise returns <c>0</c> when no conversion factor was found so pricing/qty cannot silently use <c>1</c>.
    /// </summary>
    public static decimal ResolveRowConversionFactorWithoutImplicitOne(
        string? rowUom,
        string? stockUom,
        decimal? lookupConversionFactor)
    {
        if (lookupConversionFactor.HasValue && lookupConversionFactor.Value > 0m)
        {
            return lookupConversionFactor.Value;
        }

        if (string.IsNullOrWhiteSpace(rowUom)
            || string.Equals(rowUom.Trim(), stockUom?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        return 0m;
    }

    /// <summary>
    /// Guards async UOM conversion factor lookups against stale responses after the user changed
    /// the row's item or UOM per ERPNext PR #71763 (commit <c>9fb89e5d38</c>).
    /// </summary>
    public static bool ShouldApplyAsyncUomConversionResponse(
        string? requestedItemCode,
        string? requestedUom,
        string? currentItemCode,
        string? currentUom)
    {
        return string.Equals(requestedItemCode?.Trim(), currentItemCode?.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(requestedUom?.Trim(), currentUom?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Corrected standard UOM conversion factors per ERPNext PR #72802 (<c>uom_conversion_data.json</c>):
    /// <c>Joule -&gt; Kilojoule = 0.001</c> (was 0.0011) and <c>Meter -&gt; Ells (UK) = 0.874890639</c>
    /// (was corrupt string <c>"0.006993s"</c>).
    /// </summary>
    public static decimal? GetStandardSeedConversionFactor(string? fromUom, string? toUom)
    {
        if (string.IsNullOrWhiteSpace(fromUom) || string.IsNullOrWhiteSpace(toUom))
        {
            return null;
        }

        var from = fromUom.Trim();
        var to = toUom.Trim();
        if (string.Equals(from, "Joule", StringComparison.OrdinalIgnoreCase)
            && string.Equals(to, "Kilojoule", StringComparison.OrdinalIgnoreCase))
        {
            return 0.001m;
        }

        if (string.Equals(from, "Meter", StringComparison.OrdinalIgnoreCase)
            && string.Equals(to, "Ells (UK)", StringComparison.OrdinalIgnoreCase))
        {
            return 0.874890639m;
        }

        return null;
    }

    /// <summary>
    /// Resets <paramref name="conversionFactor"/> to <c>1</c> when the row's transaction UOM matches
    /// <paramref name="stockUom"/> (or is blank) BEFORE computing the stock-UOM unit rate
    /// (<c>rate / effectiveFactor</c>) per ERPNext PR #67458 (<c>stock_controller.py: validate</c>).
    /// Prevents a stale conversion factor from a prior UOM from dividing <c>stock_uom_rate</c> incorrectly.
    /// </summary>
    public static (decimal EffectiveConversionFactor, decimal StockUomRate) CalculateStockUomRateWithFactorReset(
        string? uom,
        string? stockUom,
        decimal conversionFactor,
        decimal rate,
        int precision = 4)
    {
        var isStockUom = string.IsNullOrWhiteSpace(uom)
            || (!string.IsNullOrWhiteSpace(stockUom)
                && string.Equals(uom.Trim(), stockUom.Trim(), StringComparison.OrdinalIgnoreCase));

        var effectiveFactor = isStockUom
            ? 1m
            : (conversionFactor > 0m ? conversionFactor : 1m);

        var stockUomRate = Math.Round(rate / effectiveFactor, precision, MidpointRounding.AwayFromZero);
        return (effectiveFactor, stockUomRate);
    }

    /// <summary>
    /// Validates that a stock item has a defined conversion factor for <paramref name="uom"/> when
    /// <paramref name="throwIfMissing"/> is enabled per ERPNext PR #62336 (<c>get_item_details.py: get_conversion_factor</c>),
    /// throwing when a stock item's transaction UOM differs from <paramref name="stockUom"/> and no factor was found.
    /// </summary>
    public static decimal ResolveConversionFactorOrThrow(
        string itemCode,
        string uom,
        string stockUom,
        decimal? resolvedFactor,
        bool isStockItem,
        bool throwIfMissing = true)
    {
        if (string.Equals(uom?.Trim(), stockUom?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        if (resolvedFactor.HasValue && resolvedFactor.Value > 0m)
        {
            return resolvedFactor.Value;
        }

        if (throwIfMissing && isStockItem)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("itemCode", itemCode ?? string.Empty)
                .WithData("uom", uom ?? string.Empty)
                .WithData("detail", $"UOM {uom} has no conversion factor in Item {itemCode}.");
        }

        return 1m;
    }
}
