using System;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Inventory.Entities;

/// <summary>
/// Price List — defines a set of item prices (e.g., "Standard Selling", "Wholesale", "VIP").
/// Each price list can be Selling, Buying, or both.
/// </summary>
public class PriceList : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    public string Name { get; private set; } = null!;
    public string CurrencyCode { get; set; } = "MYR";

    /// <summary>If true, this price list is used for selling transactions.</summary>
    public bool IsSelling { get; set; }

    /// <summary>If true, this price list is used for buying transactions.</summary>
    public bool IsBuying { get; set; }

    /// <summary>If true, this is the system default for its type (selling/buying).</summary>
    public bool IsDefault { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>Company-scoped price list (null = cross-company).</summary>
    public Guid? CompanyId { get; set; }

    protected PriceList() { }

    public PriceList(Guid id, string name, string currencyCode, bool isSelling, bool isBuying, Guid? tenantId = null)
        : base(id)
    {
        SetName(name);
        SetCurrencyCode(currencyCode);
        IsSelling = isSelling;
        IsBuying = isBuying;
        TenantId = tenantId;
    }

    public void SetName(string name)
    {
        Name = Check.NotNullOrWhiteSpace(name, nameof(name), PriceListConsts.MaxNameLength).Trim();
    }

    public void SetCurrencyCode(string currencyCode)
    {
        CurrencyCode = Check.NotNullOrWhiteSpace(currencyCode, nameof(currencyCode), 10).Trim().ToUpperInvariant();
    }

    /// <summary>
    /// Resolves the Price List currency conversion rate without silently defaulting a missing
    /// foreign-currency rate to <c>1</c> per ERPNext PR #68193
    /// (<c>get_item_details.py: get_price_list_currency_and_exchange_rate</c>):
    /// - Uses <paramref name="fetchedExchangeRate"/> when positive.
    /// - Returns <c>1</c> when <paramref name="priceListCurrency"/> matches <paramref name="companyCurrency"/>.
    /// - Falls back to <paramref name="transactionConversionRate"/> when <paramref name="priceListCurrency"/>
    ///   matches <paramref name="transactionCurrency"/>.
    /// - Otherwise leaves the rate at <c>0</c> so validation asks the user for a valid rate.
    /// </summary>
    public static decimal ResolvePriceListConversionRate(
        string? priceListCurrency,
        string? companyCurrency,
        string? transactionCurrency,
        decimal? fetchedExchangeRate,
        decimal transactionConversionRate)
    {
        if (fetchedExchangeRate.HasValue && fetchedExchangeRate.Value > 0m)
        {
            return fetchedExchangeRate.Value;
        }

        if (!string.IsNullOrWhiteSpace(priceListCurrency))
        {
            if (string.Equals(priceListCurrency.Trim(), companyCurrency?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return 1m;
            }

            if (string.Equals(priceListCurrency.Trim(), transactionCurrency?.Trim(), StringComparison.OrdinalIgnoreCase)
                && transactionConversionRate > 0m)
            {
                return transactionConversionRate;
            }
        }

        return 0m;
    }

    /// <summary>
    /// Validates that a positive Price List exchange rate is present ONLY when a price list is selected
    /// AND a price from it is actually used per ERPNext PR #68193 (<c>validate_conversion_rate</c>).
    /// </summary>
    public static void ValidatePriceListConversionRateWhenPriceUsed(
        bool hasPriceList,
        bool priceIsUsed,
        string? priceListCurrency,
        decimal plcConversionRate)
    {
        if (!hasPriceList || !priceIsUsed)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(priceListCurrency))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Price List Currency not selected.");
        }

        if (plcConversionRate <= 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("priceListCurrency", priceListCurrency)
                .WithData("detail", $"Price List Exchange Rate is required for currency {priceListCurrency}.");
        }
    }
}
