using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Uow;

namespace MyERP.Accounting.BackgroundJobs;

/// <summary>
/// Background job that auto-fetches exchange rates for stale currency pairs.
/// Per ERPNext: scheduled daily (or weekly/monthly depending on Accounts Settings).
/// 
/// Algorithm:
/// 1. Get all stale currency pairs (last rate > maxStaleDays old)
/// 2. For each pair, call CurrencyExchangeService.GetExchangeRateAsync
///    (which internally fetches from external API if no local rate exists)
/// 3. Store the fetched rates for future use
/// 
/// Per ERPNext hooks.py:
/// - Daily: auto_create_exchange_rate_revaluation_daily
/// - Weekly: auto_create_exchange_rate_revaluation_weekly  
/// - Monthly: auto_create_exchange_rate_revaluation_monthly
/// 
/// This job handles the rate FETCHING part. Revaluation is separate.
/// </summary>
public class ExchangeRateAutoFetchJob : AsyncBackgroundJob<ExchangeRateAutoFetchJobArgs>, ITransientDependency
{
    private readonly CurrencyExchangeService _exchangeService;
    private readonly ILogger<ExchangeRateAutoFetchJob> _logger;
    private readonly IRepository<CurrencyExchangeSettings, Guid>? _settingsRepository;

    public ExchangeRateAutoFetchJob(
        CurrencyExchangeService exchangeService,
        ILogger<ExchangeRateAutoFetchJob> logger,
        IRepository<CurrencyExchangeSettings, Guid>? settingsRepository = null)
    {
        _exchangeService = exchangeService;
        _logger = logger;
        _settingsRepository = settingsRepository;
    }

    [UnitOfWork(isTransactional: false)] // No transaction held open while calling the rate API
    public override async Task ExecuteAsync(ExchangeRateAutoFetchJobArgs args)
    {
        _logger.LogInformation(
            "ExchangeRateAutoFetchJob: Fetching stale exchange rates for company {CompanyId}, maxStaleDays={MaxStaleDays}",
            args.CompanyId, args.MaxStaleDays);

        if (_settingsRepository != null && await _settingsRepository.AnyAsync(s => s.Disabled))
        {
            _logger.LogInformation("ExchangeRateAutoFetchJob: The exchange rate service is disabled in Currency Exchange Settings.");
            return;
        }

        var asOfDate = (args.AsOfDate ?? MalaysiaTime.Now).Date;
        var stalePairs = await _exchangeService.GetStalePairsAsync(args.MaxStaleDays, asOfDate);

        if (stalePairs.Count == 0)
        {
            _logger.LogInformation("ExchangeRateAutoFetchJob: No stale currency pairs found.");
            return;
        }

        int fetchedCount = 0;
        int failedCount = 0;

        foreach (var pair in stalePairs)
        {
            try
            {
                // Bypass stale stored rates and fetch fresh rate from external API for asOfDate
                var rate = await _exchangeService.RefreshExchangeRateAsync(
                    pair.FromCurrency, pair.ToCurrency, asOfDate, args.TenantId);

                if (rate.HasValue && rate.Value > 0)
                {
                    fetchedCount++;
                    _logger.LogDebug(
                        "ExchangeRateAutoFetchJob: Fetched {From}/{To} = {Rate}",
                        pair.FromCurrency, pair.ToCurrency, rate.Value);
                }
            }
            catch (Exception ex)
            {
                failedCount++;
                _logger.LogWarning(ex,
                    "ExchangeRateAutoFetchJob: Failed to fetch rate for {From}/{To}",
                    pair.FromCurrency, pair.ToCurrency);
            }
        }

        _logger.LogInformation(
            "ExchangeRateAutoFetchJob: Completed. Fetched={Fetched}, Failed={Failed}, Total={Total}",
            fetchedCount, failedCount, stalePairs.Count);
    }
}

public class ExchangeRateAutoFetchJobArgs : IMultiTenant
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }

    /// <summary>
    /// Maximum days since last rate update before considering it stale.
    /// Default 1 (daily updates). Per ERPNext: controlled by allow_stale + stale_days setting.
    /// </summary>
    public int MaxStaleDays { get; set; } = 1;
    public DateTime? AsOfDate { get; set; }
}
