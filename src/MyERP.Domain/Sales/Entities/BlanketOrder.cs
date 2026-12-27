using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Sales.Entities;

/// <summary>
/// Blanket Order — framework agreement for a fixed quantity/amount with a customer/supplier.
/// Sales Orders and Purchase Orders draw from the blanket order allocation.
/// Quantity cannot exceed (qty × (1 + allowance_pct / 100)).
/// Maps to ERPNext selling/doctype/blanket_order.
/// </summary>
public class BlanketOrder : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string OrderNumber { get; set; } = null!;

    /// <summary>Selling or Buying.</summary>
    public string OrderType { get; set; } = "Selling";

    /// <summary>Customer (for Selling) or Supplier (for Buying).</summary>
    public Guid PartyId { get; set; }
    public string? PartyName { get; set; }

    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }

    /// <summary>Currency of the agreement (per ERPNext PR #58472).</summary>
    public string Currency { get; set; } = "MYR";

    /// <summary>Exchange rate: agreement currency -> base company currency.</summary>
    public decimal ExchangeRate { get; set; } = 1m;

    /// <summary>Price List currency for Blanket Order pricing (ERPNext commit 6b75a73931).</summary>
    public string? PriceListCurrency { get; set; }

    /// <summary>Price List conversion rate to company currency (ERPNext commit 6b75a73931).</summary>
    public decimal PlcConversionRate { get; set; } = 1m;

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    private readonly List<BlanketOrderItem> _items = new();
    public IReadOnlyList<BlanketOrderItem> Items => _items.AsReadOnly();

    protected BlanketOrder() { }

    public BlanketOrder(Guid id, Guid companyId, string orderNumber,
        string orderType, Guid partyId, DateTime fromDate, DateTime toDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        OrderNumber = orderNumber;
        OrderType = orderType;
        PartyId = partyId;
        FromDate = fromDate;
        ToDate = toDate;
        TenantId = tenantId;
    }

    public void AddItem(Guid itemId, decimal qty, decimal rate, string? itemName = null, string? partyItemCode = null, string? stockUom = null)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (qty <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Quantity must be greater than zero.");
        if (_items.Any(x => x.ItemId == itemId))
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("itemId", itemId)
                .WithData("detail", "Cannot add duplicate items in a Blanket Order.");

        var item = new BlanketOrderItem(Guid.NewGuid(), Id, itemId, qty, rate, itemName)
        {
            PartyItemCode = partyItemCode,
            StockUom = stockUom,
            BaseRate = Math.Round(rate * ExchangeRate, 4)
        };
        _items.Add(item);
    }

    public void UpdateDetails(
        string orderType,
        Guid partyId,
        string? partyName,
        DateTime fromDate,
        DateTime toDate,
        string currency,
        decimal exchangeRate)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (toDate.Date < fromDate.Date)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "To Date cannot be before From Date.");

        OrderType = orderType;
        PartyId = partyId;
        PartyName = partyName;
        FromDate = fromDate;
        ToDate = toDate;
        Currency = currency;
        ExchangeRate = exchangeRate > 0m ? exchangeRate : 1m;
    }

    public void ReplaceItems(
        IEnumerable<(Guid ItemId, decimal Qty, decimal Rate, string? ItemName, string? PartyItemCode, string? StockUom)> items)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        _items.Clear();
        foreach (var item in items)
        {
            AddItem(item.ItemId, item.Qty, item.Rate, item.ItemName, item.PartyItemCode, item.StockUom);
        }
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!_items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (ToDate < FromDate)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "To Date cannot be before From Date.");
        Status = DocumentStatus.Submitted;
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>
    /// Closes the blanket order (ERPNext PR #59341 / commit df4a9f8d9f).
    /// </summary>
    public void Close()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Closed;
    }

    /// <summary>
    /// Re-opens a closed blanket order (ERPNext PR #59341 / commit df4a9f8d9f).
    /// </summary>
    public void Reopen()
    {
        if (Status != DocumentStatus.Closed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (_items.Count > 0 && _items.All(x => x.IsClosed))
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot reopen Blanket Order as all items are closed.");
        Status = DocumentStatus.Submitted;
    }

    /// <summary>
    /// Closes an individual item row on the blanket order (ERPNext PR #59343 / commit 775b019c30).
    /// If all rows become closed, the blanket order itself is closed.
    /// </summary>
    public void CloseItem(Guid itemId)
    {
        var item = _items.FirstOrDefault(x => x.Id == itemId || x.ItemId == itemId);
        if (item == null)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Item not found in Blanket Order.");
        item.Close();
        if (_items.Count > 0 && _items.All(x => x.IsClosed))
        {
            Status = DocumentStatus.Closed;
        }
    }

    /// <summary>
    /// Re-opens a closed individual item row on the blanket order (ERPNext PR #59343 / commit 775b019c30).
    /// If the blanket order was closed, reopening any row reopens the blanket order.
    /// </summary>
    public void ReopenItem(Guid itemId)
    {
        var item = _items.FirstOrDefault(x => x.Id == itemId || x.ItemId == itemId);
        if (item == null)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Item not found in Blanket Order.");
        item.Reopen();
        if (Status == DocumentStatus.Closed)
        {
            Status = DocumentStatus.Submitted;
        }
    }

    /// <summary>
    /// Validates that an order can be placed against this Blanket Order per ERPNext PR #59341, #59346 &amp; #60557.
    /// Must be submitted (not closed or cancelled), within [FromDate, ToDate], and match type/party/currency when specified.
    /// </summary>
    public void ValidateCanBeOrdered(DateTime orderDate, string? expectedOrderType = null, Guid? partyId = null, string? currency = null)
    {
        if (Status == DocumentStatus.Closed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Blanket Order {OrderNumber} is closed.");
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Blanket Order {OrderNumber} is not submitted.");
        if (orderDate.Date < FromDate.Date)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Blanket Order {OrderNumber} is valid from {FromDate:yyyy-MM-dd}.");
        if (orderDate.Date > ToDate.Date)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Blanket Order {OrderNumber} expired on {ToDate:yyyy-MM-dd}.");
        if (!string.IsNullOrWhiteSpace(expectedOrderType) && !string.Equals(OrderType, expectedOrderType, StringComparison.OrdinalIgnoreCase))
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Blanket Order {OrderNumber} is of type {OrderType}, expected {expectedOrderType}.");
        if (partyId.HasValue && PartyId != partyId.Value)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Party does not match Blanket Order {OrderNumber}.");
        if (!string.IsNullOrWhiteSpace(currency) && !string.Equals(Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Currency {currency} does not match Blanket Order {OrderNumber} currency ({Currency}).");
    }

    /// <summary>
    /// Validates order-level Blanket Order eligibility (status, validity dates, order type, party, currency)
    /// and verifies each linked item belongs to an open line on this Blanket Order.
    /// </summary>
    public void ValidateOrderItems(
        DateTime orderDate,
        string expectedOrderType,
        Guid partyId,
        IEnumerable<Guid> itemIds,
        string? currency = null)
    {
        ValidateCanBeOrdered(orderDate, expectedOrderType: expectedOrderType, partyId: partyId, currency: currency);

        foreach (var itemId in itemIds.Distinct())
        {
            var boItem = _items.FirstOrDefault(x => x.ItemId == itemId);
            if (boItem == null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Item {itemId} is not part of Blanket Order {OrderNumber}.");
            }

            if (boItem.IsClosed)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                    .WithData("detail", $"Blanket Order item for item {itemId} is closed.");
            }
        }
    }

    /// <summary>
    /// Validates that the order's party matches this Blanket Order's PartyId, even when the order has no resolved party
    /// (e.g., a Quotation to a Lead or Prospect with no converted Customer, per ERPNext commits ad16ee4b4b and 09fd286163).
    /// </summary>
    public void ValidateOrderParty(Guid? orderPartyId, string? orderPartyDisplayName = null)
    {
        if (!orderPartyId.HasValue || orderPartyId.Value != PartyId)
        {
            var display = !string.IsNullOrWhiteSpace(orderPartyDisplayName)
                ? orderPartyDisplayName
                : (orderPartyId?.ToString() ?? "None");
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Selected Blanket Order {OrderNumber} does not belong to {display}.");
        }
    }

    /// <summary>
    /// Validates that each row on a Quotation, Sales Order, or Purchase Order linked to this Blanket Order
    /// contains an item that exists in this Blanket Order's item list (ERPNext commit f6cca3f59e).
    /// </summary>
    public void ValidateOrderRowItems(IReadOnlyList<(int RowNumber, Guid ItemId, string? ItemCode, Guid? BlanketOrderId)> orderRows)
    {
        if (orderRows == null || orderRows.Count == 0)
        {
            return;
        }

        var blanketItemIds = _items.Select(x => x.ItemId).ToHashSet();
        foreach (var row in orderRows)
        {
            if (row.BlanketOrderId != Id)
            {
                continue;
            }

            if (!blanketItemIds.Contains(row.ItemId))
            {
                var itemDisplay = !string.IsNullOrWhiteSpace(row.ItemCode) ? row.ItemCode : row.ItemId.ToString();
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{row.RowNumber}: Item {itemDisplay} is not in Blanket Order {OrderNumber}.");
            }
        }
    }

    /// <summary>
    /// Resolves and updates the price list conversion rate (<see cref="PlcConversionRate"/>)
    /// per ERPNext commit 6b75a73931 (blanket_order_pricing.py set_price_list):
    /// - If <paramref name="priceListCurrency"/> equals <paramref name="companyCurrency"/>, sets <see cref="PlcConversionRate"/> to 1.0.
    /// - Else if <paramref name="priceListCurrency"/> equals the Blanket Order's own <see cref="Currency"/>,
    ///   uses the Blanket Order's <see cref="ExchangeRate"/> directly.
    /// - Else if the price list currency changed, <see cref="PlcConversionRate"/> is unset/zero, or <paramref name="forceExchangeRate"/> is true,
    ///   uses <paramref name="fetchedExchangeRateToCompany"/>.
    /// </summary>
    public decimal ResolvePriceListConversionRate(
        string companyCurrency,
        string? priceListCurrency,
        bool priceListCurrencyChanged = false,
        bool forceExchangeRate = false,
        decimal? fetchedExchangeRateToCompany = null)
    {
        PriceListCurrency = priceListCurrency;

        if (!string.IsNullOrWhiteSpace(priceListCurrency) &&
            string.Equals(priceListCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            PlcConversionRate = 1.0m;
        }
        else if (!string.IsNullOrWhiteSpace(priceListCurrency) &&
                 string.Equals(priceListCurrency, Currency, StringComparison.OrdinalIgnoreCase))
        {
            PlcConversionRate = ExchangeRate;
        }
        else if (priceListCurrencyChanged || PlcConversionRate == 0m || forceExchangeRate)
        {
            PlcConversionRate = fetchedExchangeRateToCompany ?? ExchangeRate;
        }

        return PlcConversionRate;
    }

    /// <summary>
    /// Resolves a Blanket Order item row's effective rate during pricing refresh per ERPNext PR #67491
    /// (<c>blanket_order_pricing.py</c> &amp; <c>blanket_order.js</c>):
    /// keeps the user-typed rate when quantity or exchange rate changes (<paramref name="resetRate"/> == false),
    /// and resets to the fetched price list rate (or 0 if none) only when item code or currency changed
    /// (<paramref name="resetRate"/> == true) or the current rate is 0.
    /// </summary>
    public static decimal ResolveEffectiveItemRateOnPricingRefresh(
        decimal currentRate,
        decimal? fetchedPriceListRate,
        bool resetRate)
    {
        if (!resetRate && currentRate > 0m)
            return currentRate;

        return fetchedPriceListRate ?? 0m;
    }

    /// <summary>
    /// Returns the sorted distinct union of Blanket Order IDs currently referenced on order items
    /// and any Blanket Order IDs from rows removed or modified during Update Items per ERPNext PR #63178
    /// (<c>child_item_update.py / stock_controller.py: update_blanket_order</c>), so removed rows'
    /// Blanket Orders always recompute their <c>OrderedQty</c>.
    /// </summary>
    public static IReadOnlyList<Guid> CollectBlanketOrderIdsToRefresh(
        IEnumerable<Guid?>? currentItemBlanketOrderIds,
        IEnumerable<Guid?>? extraBlanketOrderIds = null)
    {
        var ids = new HashSet<Guid>();
        if (currentItemBlanketOrderIds != null)
        {
            foreach (var id in currentItemBlanketOrderIds)
            {
                if (id.HasValue && id.Value != Guid.Empty)
                {
                    ids.Add(id.Value);
                }
            }
        }

        if (extraBlanketOrderIds != null)
        {
            foreach (var id in extraBlanketOrderIds)
            {
                if (id.HasValue && id.Value != Guid.Empty)
                {
                    ids.Add(id.Value);
                }
            }
        }

        return ids.OrderBy(id => id).ToList();
    }
}

public class BlanketOrderItem : FullAuditedEntity<Guid>
{
    public Guid BlanketOrderId { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public string? PartyItemCode { get; set; }
    public string? StockUom { get; set; }
    public bool IsClosed { get; private set; }
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }

    /// <summary>Rate in company base currency = Rate * ExchangeRate (per ERPNext PR #58472).</summary>
    public decimal BaseRate { get; set; }

    /// <summary>Qty already ordered against this line.</summary>
    public decimal OrderedQty { get; set; }

    /// <summary>Remaining qty = Qty - OrderedQty.</summary>
    public decimal RemainingQty => Qty - OrderedQty;

    protected BlanketOrderItem() { }

    public BlanketOrderItem(Guid id, Guid blanketOrderId, Guid itemId,
        decimal qty, decimal rate, string? itemName) : base(id)
    {
        BlanketOrderId = blanketOrderId;
        ItemId = itemId;
        Qty = qty;
        Rate = rate;
        ItemName = itemName;
        BaseRate = rate;
    }

    public void Close()
    {
        if (OrderedQty >= Qty)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot close item as it is already fully ordered.");
        IsClosed = true;
    }

    public void Reopen()
    {
        IsClosed = false;
    }

    /// <summary>Record an order against this blanket line. Validates allowance.</summary>
    public void RecordOrder(decimal qty, decimal allowancePct = 0)
    {
        if (IsClosed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot order against a closed Blanket Order item.");

        var maxAllowed = Qty * (1 + allowancePct / 100);
        if (OrderedQty + qty > maxAllowed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Exceeds blanket order allowance. Max: {maxAllowed}, Current: {OrderedQty}, Requested: {qty}");
        OrderedQty += qty;
    }

    /// <summary>Reverse a previously recorded order (e.g. on cancel). Never goes below zero.</summary>
    public void UnrecordOrder(decimal qty)
    {
        OrderedQty = Math.Max(0, OrderedQty - qty);
    }
}
