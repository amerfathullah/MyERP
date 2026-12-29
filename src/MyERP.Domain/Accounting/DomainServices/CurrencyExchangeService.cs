using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Resolves exchange rates for multi-currency transactions.
/// Resolution chain per ERPNext:
/// 1. Direct stored rate (from → to, most recent ≤ transactionDate)
/// 2. Reverse stored rate (to → from, inverted)
/// 3. External API fetch (frankfurter.dev v2 — auto-stores result for future lookups)
/// 4. Fallback: 1.0 (same currency or API unavailable)
/// </summary>
public class CurrencyExchangeService : DomainService
{
    private readonly IRepository<CurrencyExchange, Guid> _repository;
    private readonly ICurrencyExchangeProvider _provider;
    private readonly ILogger<CurrencyExchangeService> _logger;

    public CurrencyExchangeService(
        IRepository<CurrencyExchange, Guid> repository,
        ICurrencyExchangeProvider provider,
        ILogger<CurrencyExchangeService> logger)
    {
        _repository = repository;
        _provider = provider;
        _logger = logger;
    }

    /// <summary>
    /// Get the exchange rate for a currency pair on a given date.
    /// Checks stored rates first, then fetches from external provider if not found.
    /// Successfully fetched rates are auto-stored for future use.
    /// Per ERPNext PR #61900 (commit c265f6aaac): when throwOnMissing is true, throws instead of falling back to 1.0.
    /// </summary>
    public async Task<decimal> GetExchangeRateAsync(
        string fromCurrency,
        string toCurrency,
        DateTime transactionDate,
        bool throwOnMissing = false)
    {
        if (string.Equals(fromCurrency, toCurrency, StringComparison.OrdinalIgnoreCase))
            return 1m;

        var query = await _repository.GetQueryableAsync();

        // Step 1: Direct match (from → to)
        var direct = query
            .Where(e => e.FromCurrency == fromCurrency && e.ToCurrency == toCurrency && e.Date <= transactionDate)
            .OrderByDescending(e => e.Date)
            .FirstOrDefault();

        if (direct != null)
            return direct.ExchangeRate;

        // Step 2: Reverse match (to → from), invert
        var reverse = query
            .Where(e => e.FromCurrency == toCurrency && e.ToCurrency == fromCurrency && e.Date <= transactionDate)
            .OrderByDescending(e => e.Date)
            .FirstOrDefault();

        if (reverse != null && reverse.ExchangeRate != 0)
            return 1m / reverse.ExchangeRate;

        // Step 3: Fetch from external API provider
        var fetchedRate = await _provider.FetchRateAsync(fromCurrency, toCurrency, transactionDate);
        if (fetchedRate.HasValue && fetchedRate.Value > 0)
        {
            // Auto-store for future lookups
            await SetExchangeRateAsync(fromCurrency, toCurrency, fetchedRate.Value, transactionDate,
                LazyServiceProvider?.LazyGetRequiredService<ICurrentTenant>().Id);
            _logger.LogInformation(
                "Auto-fetched exchange rate {From}→{To} = {Rate} for {Date}",
                fromCurrency, toCurrency, fetchedRate.Value, transactionDate.ToString("yyyy-MM-dd"));
            return fetchedRate.Value;
        }

        if (throwOnMissing)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ExchangeRateMissing)
                .WithData("fromCurrency", fromCurrency)
                .WithData("toCurrency", toCurrency)
                .WithData("date", transactionDate.ToString("yyyy-MM-dd"));
        }

        // Step 4: No rate found anywhere — return 1.0
        _logger.LogWarning(
            "No exchange rate found for {From}→{To} on {Date}. Using 1.0 fallback.",
            fromCurrency, toCurrency, transactionDate.ToString("yyyy-MM-dd"));
        return 1m;
    }

    /// <summary>
    /// Store a new exchange rate.
    /// </summary>
    public async Task<CurrencyExchange> SetExchangeRateAsync(string fromCurrency, string toCurrency, decimal rate, DateTime date, Guid? tenantId = null)
    {
        var entry = new CurrencyExchange(
            GuidGenerator.Create(), fromCurrency, toCurrency, rate, date, tenantId);
        await _repository.InsertAsync(entry);
        return entry;
    }

    /// <summary>
    /// Checks if the most recent stored exchange rate for a currency pair is stale.
    /// Per ERPNext Accounts Settings: allow_stale=false means stale_days must be >= 1.
    /// Returns (isStale, rateDate, daysSinceRate).
    /// </summary>
    public async Task<(bool IsStale, DateTime? RateDate, int DaysSinceRate)> CheckStaleRateAsync(
        string fromCurrency, string toCurrency, int maxStaleDays = 1)
    {
        if (string.Equals(fromCurrency, toCurrency, StringComparison.OrdinalIgnoreCase))
            return (false, null, 0);

        var query = await _repository.GetQueryableAsync();

        var latestRate = query
            .Where(e => (e.FromCurrency == fromCurrency && e.ToCurrency == toCurrency)
                || (e.FromCurrency == toCurrency && e.ToCurrency == fromCurrency))
            .OrderByDescending(e => e.Date)
            .FirstOrDefault();

        if (latestRate == null)
            return (true, null, int.MaxValue); // No rate at all = stale

        int daysSince = (DateTime.UtcNow.Date - latestRate.Date).Days;
        bool isStale = daysSince > maxStaleDays;

        return (isStale, latestRate.Date, daysSince);
    }

    /// <summary>
    /// Refreshes an exchange rate from the external provider for a specific date if no exact-date
    /// stored rate already exists, bypassing older stale stored rates (unlike <see cref="GetExchangeRateAsync"/>).
    /// </summary>
    public async Task<decimal?> RefreshExchangeRateAsync(
        string fromCurrency,
        string toCurrency,
        DateTime date,
        Guid? tenantId = null)
    {
        if (string.Equals(fromCurrency, toCurrency, StringComparison.OrdinalIgnoreCase))
            return 1m;

        var targetDate = date.Date;
        var query = await _repository.GetQueryableAsync();

        var existingDirect = query
            .Where(e => e.FromCurrency == fromCurrency && e.ToCurrency == toCurrency && e.Date >= targetDate && e.Date < targetDate.AddDays(1))
            .FirstOrDefault();
        if (existingDirect != null)
            return existingDirect.ExchangeRate;

        var existingReverse = query
            .Where(e => e.FromCurrency == toCurrency && e.ToCurrency == fromCurrency && e.Date >= targetDate && e.Date < targetDate.AddDays(1))
            .FirstOrDefault();
        if (existingReverse != null && existingReverse.ExchangeRate != 0)
            return 1m / existingReverse.ExchangeRate;

        var fetchedRate = await _provider.FetchRateAsync(fromCurrency, toCurrency, targetDate);
        if (fetchedRate.HasValue && fetchedRate.Value > 0)
        {
            await SetExchangeRateAsync(fromCurrency, toCurrency, fetchedRate.Value, targetDate, tenantId);
            _logger.LogInformation(
                "Refreshed exchange rate {From}→{To} = {Rate} for {Date}",
                fromCurrency, toCurrency, fetchedRate.Value, targetDate.ToString("yyyy-MM-dd"));
            return fetchedRate.Value;
        }

        return null;
    }

    /// <summary>
    /// Gets all currency pairs that have stale exchange rates.
    /// Useful for dashboard/notification: "These currencies need rate updates."
    /// </summary>
    public async Task<List<StaleCurrencyPairInfo>> GetStalePairsAsync(int maxStaleDays = 1, DateTime? asOfDate = null)
    {
        var query = await _repository.GetQueryableAsync();
        var today = (asOfDate ?? DateTime.UtcNow).Date;

        // Get the latest rate per unique currency pair
        var allRates = query
            .OrderByDescending(e => e.Date)
            .ToList();

        var latestByPair = allRates
            .GroupBy(e => $"{e.FromCurrency}→{e.ToCurrency}")
            .Select(g => g.First())
            .ToList();

        return latestByPair
            .Where(r => (today - r.Date.Date).Days > maxStaleDays)
            .Select(r => new StaleCurrencyPairInfo
            {
                FromCurrency = r.FromCurrency,
                ToCurrency = r.ToCurrency,
                LastRateDate = r.Date,
                LastRate = r.ExchangeRate,
                DaysSinceUpdate = (today - r.Date.Date).Days
            })
            .OrderByDescending(s => s.DaysSinceUpdate)
            .ToList();
    }

    /// <summary>
    /// Resolves the exchange rate for a Payment Journal Entry row per ERPNext PR #70446
    /// (commits <c>bc5110d8b7</c> &amp; <c>6f78861bae</c>, <c>journal_entry/mapper.py: _payment_date_rate</c>):
    /// - Same currency returns <c>1</c>.
    /// - When an explicit <paramref name="invoiceExchangeRate"/> (positive) is provided for an invoice party row,
    ///   retains the invoice's own rate.
    /// - Otherwise looks up the rate on <paramref name="paymentDate"/>; if no stored or provider rate exists on
    ///   <paramref name="paymentDate"/>, falls back to <paramref name="referenceDocumentDate"/> (e.g., Sales/Purchase Order date).
    /// </summary>
    public async Task<decimal> ResolvePaymentJournalExchangeRateAsync(
        string accountCurrency,
        string companyCurrency,
        DateTime paymentDate,
        DateTime referenceDocumentDate,
        decimal? invoiceExchangeRate = null)
    {
        if (string.IsNullOrWhiteSpace(accountCurrency)
            || string.IsNullOrWhiteSpace(companyCurrency)
            || string.Equals(accountCurrency.Trim(), companyCurrency.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        if (invoiceExchangeRate.HasValue && invoiceExchangeRate.Value > 0m)
        {
            return invoiceExchangeRate.Value;
        }

        try
        {
            return await GetExchangeRateAsync(accountCurrency, companyCurrency, paymentDate, throwOnMissing: true);
        }
        catch (Volo.Abp.BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.ExchangeRateMissing)
        {
            return await GetExchangeRateAsync(accountCurrency, companyCurrency, referenceDocumentDate, throwOnMissing: false);
        }
    }

    /// <summary>
    /// Resolves a stored exchange rate honoring buying/selling side preference and opposite-side inverse
    /// lookup per ERPNext PR #62346 (<c>setup/utils.py: get_stored_exchange_rate</c> &amp; <c>get_exchange_rate</c>):
    /// - On the same date, a record dedicated exclusively to the requested side (<c>for_buying</c> or
    ///   <c>for_selling</c>) beats a record marked for both sides.
    /// - When no direct pair exists, looks up the reversed pair with the opposite side (<c>for_buying</c>
    ///   &lt;-&gt; <c>for_selling</c>) and returns <c>1 / reverseRate</c>.
    /// </summary>
    public static decimal? ResolveStoredExchangeRate(
        IEnumerable<StoredCurrencyExchangeEntry>? entries,
        string fromCurrency,
        string toCurrency,
        DateTime transactionDate,
        string? purpose = null,
        DateTime? checkpointDate = null)
    {
        if (string.Equals(fromCurrency?.Trim(), toCurrency?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        if (entries == null)
        {
            return null;
        }

        var list = entries.ToList();
        var direct = FindDirectStoredRate(list, fromCurrency!, toCurrency!, transactionDate.Date, purpose, checkpointDate?.Date);
        if (direct.HasValue)
        {
            return direct.Value;
        }

        var reversePurpose = purpose?.Trim().ToLowerInvariant() switch
        {
            "for_buying" => "for_selling",
            "for_selling" => "for_buying",
            _ => purpose,
        };

        var reverse = FindDirectStoredRate(list, toCurrency!, fromCurrency!, transactionDate.Date, reversePurpose, checkpointDate?.Date);
        if (reverse.HasValue && reverse.Value != 0m)
        {
            return 1m / reverse.Value;
        }

        return null;
    }

    private static decimal? FindDirectStoredRate(
        IReadOnlyList<StoredCurrencyExchangeEntry> entries,
        string fromCurrency,
        string toCurrency,
        DateTime txDate,
        string? purpose,
        DateTime? checkpointDate)
    {
        var normalizedPurpose = purpose?.Trim().ToLowerInvariant();
        var filtered = entries.Where(e =>
            e.Date.Date <= txDate
            && (!checkpointDate.HasValue || e.Date.Date > checkpointDate.Value)
            && string.Equals(e.FromCurrency, fromCurrency, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.ToCurrency, toCurrency, StringComparison.OrdinalIgnoreCase));

        if (normalizedPurpose == "for_buying")
        {
            filtered = filtered
                .Where(e => e.ForBuying)
                .OrderByDescending(e => e.Date.Date)
                .ThenBy(e => e.ForSelling ? 1 : 0) // buying-only wins over both-sides on same date
                .ThenByDescending(e => e.RecordName, StringComparer.Ordinal);
        }
        else if (normalizedPurpose == "for_selling")
        {
            filtered = filtered
                .Where(e => e.ForSelling)
                .OrderByDescending(e => e.Date.Date)
                .ThenBy(e => e.ForBuying ? 1 : 0) // selling-only wins over both-sides on same date
                .ThenByDescending(e => e.RecordName, StringComparer.Ordinal);
        }
        else
        {
            filtered = filtered
                .OrderByDescending(e => e.Date.Date)
                .ThenByDescending(e => e.RecordName, StringComparer.Ordinal);
        }

        var match = filtered.FirstOrDefault();
        return match != null ? match.ExchangeRate : null;
    }
}

public sealed record StoredCurrencyExchangeEntry(
    string RecordName,
    string FromCurrency,
    string ToCurrency,
    DateTime Date,
    decimal ExchangeRate,
    bool ForBuying = true,
    bool ForSelling = true);

public class StaleCurrencyPairInfo
{
    public string FromCurrency { get; set; } = null!;
    public string ToCurrency { get; set; } = null!;
    public DateTime LastRateDate { get; set; }
    public decimal LastRate { get; set; }
    public int DaysSinceUpdate { get; set; }
}
