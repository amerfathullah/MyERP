using System;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// Currency Exchange — stores historical exchange rates between currency pairs.
/// Used for multi-currency transactions and exchange rate revaluation.
/// </summary>
public class CurrencyExchange : AuditedEntity<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    /// <summary>Source currency code (e.g., "USD").</summary>
    public string FromCurrency { get; set; } = null!;

    /// <summary>Target currency code (e.g., "MYR").</summary>
    public string ToCurrency { get; set; } = null!;

    /// <summary>Exchange rate (1 FromCurrency = ExchangeRate ToCurrency).</summary>
    public decimal ExchangeRate { get; set; }

    /// <summary>Date for which this rate applies.</summary>
    public DateTime Date { get; set; }

    /// <summary>Purpose: "Selling" or "Buying" or null (general).</summary>
    public string? ForBuying { get; set; }

    /// <summary>Whether this was auto-fetched from external API.</summary>
    public bool IsAutoFetched { get; set; }

    protected CurrencyExchange() { }

    public CurrencyExchange(Guid id, string fromCurrency, string toCurrency, decimal exchangeRate, DateTime date, Guid? tenantId = null)
        : base(id)
    {
        FromCurrency = string.IsNullOrWhiteSpace(fromCurrency) ? fromCurrency : fromCurrency.Trim().ToUpperInvariant();
        ToCurrency = string.IsNullOrWhiteSpace(toCurrency) ? toCurrency : toCurrency.Trim().ToUpperInvariant();
        ExchangeRate = exchangeRate;
        Date = date;
        TenantId = tenantId;
    }

    /// <summary>
    /// Validates currency pair and rate per ERPNext currency_exchange.py validate():
    /// exchange_rate > 0 and from_currency != to_currency.
    /// </summary>
    public void Validate()
    {
        var normalizedFrom = Check.NotNullOrWhiteSpace(FromCurrency, nameof(FromCurrency), 10).Trim().ToUpperInvariant();
        var normalizedTo = Check.NotNullOrWhiteSpace(ToCurrency, nameof(ToCurrency), 10).Trim().ToUpperInvariant();

        if (string.Equals(normalizedFrom, normalizedTo, StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "From Currency and To Currency cannot be same.");
        }

        if (ExchangeRate <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(ExchangeRate));
        }

        FromCurrency = normalizedFrom;
        ToCurrency = normalizedTo;
    }
}
