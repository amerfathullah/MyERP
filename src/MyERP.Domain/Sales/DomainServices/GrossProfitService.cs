using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.DomainServices;
using MyERP.Sales.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Calculates gross profit metrics for sales documents.
/// Per ERPNext: valuation_rate = weighted average cost at time of billing/delivery.
/// Gross Profit = Selling Rate - Valuation Rate (per item × qty).
/// </summary>
public class GrossProfitService : DomainService
{
    private readonly StockValuationService _valuationService;

    public GrossProfitService(StockValuationService valuationService)
    {
        _valuationService = valuationService;
    }

    /// <summary>
    /// Populates ValuationRate on each invoice item from current stock valuation.
    /// Called during SI creation or submit to capture cost at point of sale.
    /// </summary>
    public async Task PopulateValuationRatesAsync(SalesInvoice invoice, Guid warehouseId)
    {
        foreach (var item in invoice.Items)
        {
            var balance = await _valuationService.GetCurrentBalanceAsync(
                item.ItemId, warehouseId);

            item.ValuationRate = balance.ValuationRate;
        }
    }

    /// <summary>
    /// Calculates aggregate gross profit metrics for an invoice.
    /// Supports drop-ship unit buying rates per ERPNext PR #58226 (commit d40679cffe)
    /// and PR #59885 (commit 9f03f19f65) with SalesOrderItemId fallback to ItemId.
    /// </summary>
    public GrossProfitResult CalculateForInvoice(
        SalesInvoice invoice,
        IReadOnlyDictionary<Guid, decimal>? dropShipUnitBuyingRates = null)
    {
        var exchangeRate = invoice.ExchangeRate > 0 ? invoice.ExchangeRate : 1m;

        var itemDetails = invoice.Items.Select(i =>
        {
            var costRate = i.ValuationRate;
            if (dropShipUnitBuyingRates != null)
            {
                if (i.SalesOrderItemId.HasValue && dropShipUnitBuyingRates.TryGetValue(i.SalesOrderItemId.Value, out var soRate) && soRate > 0)
                {
                    costRate = soRate;
                }
                else if (dropShipUnitBuyingRates.TryGetValue(i.ItemId, out var itemRate) && itemRate > 0)
                {
                    costRate = itemRate;
                }
            }

            // Per ERPNext PR #63122 (commit fe8b401332 / 766d130f6c): resolve gross profit in company base currency
            var baseUnitPrice = Math.Round(i.UnitPrice * exchangeRate, 4);
            var revenue = Math.Round(i.Quantity * baseUnitPrice, 2);
            var cost = Math.Round(i.Quantity * costRate, 2);
            var profit = revenue - cost;
            var profitPercent = revenue > 0 ? (profit / revenue) * 100m : 0m;

            return new GrossProfitItemDetail
            {
                ItemId = i.ItemId,
                Description = i.Description,
                Quantity = i.Quantity,
                SellingRate = baseUnitPrice,
                ValuationRate = costRate,
                DeliveryNoteItemId = i.DeliveryNoteItemId,
                SalesOrderItemId = i.SalesOrderItemId,
                GrossProfit = profit,
                GrossProfitPercentage = Math.Round(profitPercent, 2)
            };
        }).ToList();

        var totalRevenue = itemDetails.Sum(i => i.Quantity * i.SellingRate);
        var totalCost = itemDetails.Sum(i => i.Quantity * i.ValuationRate);
        var grossProfit = totalRevenue - totalCost;
        var grossProfitPercent = totalRevenue > 0 ? (grossProfit / totalRevenue) * 100m : 0m;

        return new GrossProfitResult
        {
            TotalRevenue = totalRevenue,
            TotalCost = totalCost,
            GrossProfit = grossProfit,
            GrossProfitPercentage = Math.Round(grossProfitPercent, 2),
            ItemDetails = itemDetails
        };
    }

    /// <summary>
    /// Calculates the effective incoming rate from delivery note items for a sales order item.
    /// Per ERPNext PR #59885 (commit 3aa0af6844): guards against division by zero when
    /// deliveries have been fully returned (sum of stock qty is 0), falling back to valuation rate.
    /// </summary>
    public decimal CalculateDeliveryIncomingRate(
        IEnumerable<DeliveryNoteItem> deliveryItems,
        decimal fallbackValuationRate)
    {
        var items = deliveryItems.ToList();
        var totalStockQty = items.Sum(d => d.StockQty);
        if (totalStockQty <= 0)
        {
            return fallbackValuationRate;
        }

        var totalIncomingValue = items.Sum(d => d.StockQty * (d.ValuationRate > 0 ? d.ValuationRate : fallbackValuationRate));
        return Math.Round(totalIncomingValue / totalStockQty, 4);
    }

    /// <summary>
    /// Calculates row gross profit in company currency for a Sales Order or Quotation item,
    /// comparing the company-currency rate per stock UOM against the item's stock-UOM valuation rate.
    /// Per ERPNext PR #67427 (commits b09add1b59, 5a4920da50, 418ab200e8): divides by conversion factor
    /// for non-stock UOM rows and still computes gross profit when valuation rate is zero.
    /// </summary>
    public static decimal CalculateRowGrossProfit(
        decimal rate,
        decimal exchangeRate,
        decimal conversionFactor,
        decimal valuationRate,
        decimal stockQty,
        int precision = 2)
    {
        var effectiveExchangeRate = exchangeRate > 0m ? exchangeRate : 1m;
        var effectiveConversionFactor = conversionFactor > 0m ? conversionFactor : 1m;
        var ratePerStockUom = (rate * effectiveExchangeRate) / effectiveConversionFactor;
        return Math.Round((ratePerStockUom - valuationRate) * stockQty, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Resolves buying and base amounts for a Gross Profit report row per ERPNext PR #66641
    /// (<c>gross_profit.py</c>):
    /// - When <paramref name="groupedByInvoice"/> is true and <paramref name="rowIndent"/> is <c>0</c>
    ///   (invoice header row), directly applies the pre-aggregated invoice totals and skips per-item
    ///   valuation lookup.
    /// - For rate-adjustment debit notes (<paramref name="isDebitNote"/> = true), returns <c>0</c>
    ///   buying amount with no valuation lookup.
    /// - Otherwise invokes <paramref name="lookupItemBuyingAmount"/> and rounds to <paramref name="currencyPrecision"/>.
    /// </summary>
    public static (decimal BuyingAmount, decimal BaseAmount, bool LookupInvoked) ResolveGroupedGrossProfitRowAmounts(
        bool groupedByInvoice,
        int rowIndent,
        bool isDebitNote,
        decimal rowBaseAmount,
        decimal aggregatedInvoiceBuyingAmount,
        decimal aggregatedInvoiceBaseAmount,
        Func<decimal> lookupItemBuyingAmount,
        int currencyPrecision = 2)
    {
        if (groupedByInvoice && rowIndent == 0)
        {
            return (aggregatedInvoiceBuyingAmount, aggregatedInvoiceBaseAmount, false);
        }

        if (isDebitNote)
        {
            return (0m, rowBaseAmount, false);
        }

        var buyingAmount = Math.Round(lookupItemBuyingAmount(), currencyPrecision, MidpointRounding.AwayFromZero);
        return (buyingAmount, rowBaseAmount, true);
    }

    /// <summary>
    /// Computes the buying amount of a Sales Invoice bundle row delivered by Delivery Notes linked
    /// through the Sales Order (ERPNext PR #65284: <c>GrossProfitGenerator.get_buying_amount_from_so_delivered_bundles</c>).
    /// Sums delivered stock qty and packed-item cost across matching deliveries; if net delivered qty
    /// cancels to 0 (e.g. full return), falls back to positive-qty deliveries to derive the unit bundle rate.
    /// </summary>
    public static decimal CalculateBuyingAmountFromSoDeliveredBundles(
        decimal billedStockQty,
        IReadOnlyList<SoDeliveredBundleRow>? deliveries,
        int currencyPrecision = 2)
    {
        if (billedStockQty == 0m || deliveries == null || deliveries.Count == 0)
            return 0m;

        var activeDeliveries = deliveries;
        var deliveredQty = activeDeliveries.Sum(d => d.DeliveredStockQty);
        if (deliveredQty == 0m)
        {
            activeDeliveries = deliveries.Where(d => d.DeliveredStockQty > 0m).ToList();
            deliveredQty = activeDeliveries.Sum(d => d.DeliveredStockQty);
        }

        if (deliveredQty == 0m)
            return 0m;

        var totalDeliveredCost = activeDeliveries.Sum(d => d.DeliveredBundleCost);
        var unitRate = totalDeliveredCost / deliveredQty;
        return Math.Round(unitRate * billedStockQty, currencyPrecision, MidpointRounding.AwayFromZero);
    }
}

public sealed record SoDeliveredBundleRow(decimal DeliveredStockQty, decimal DeliveredBundleCost);

public class GrossProfitResult
{
    public decimal TotalRevenue { get; set; }
    public decimal TotalCost { get; set; }
    public decimal GrossProfit { get; set; }
    public decimal GrossProfitPercentage { get; set; }
    public List<GrossProfitItemDetail> ItemDetails { get; set; } = new();
}

public class GrossProfitItemDetail
{
    public Guid ItemId { get; set; }
    public string Description { get; set; } = null!;
    public decimal Quantity { get; set; }
    public decimal SellingRate { get; set; }
    public decimal ValuationRate { get; set; }
    public Guid? DeliveryNoteItemId { get; set; }
    public Guid? SalesOrderItemId { get; set; }
    public decimal GrossProfit { get; set; }
    public decimal GrossProfitPercentage { get; set; }
}
