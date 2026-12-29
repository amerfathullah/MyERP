using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting.DomainServices;
using MyERP.Core.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Uow;

namespace MyERP.Accounting.BackgroundJobs;

/// <summary>
/// Creates the automatic Exchange Rate Revaluation of one company
/// (ERPNext auto_create_exchange_rate_revaluation_daily / _weekly / _monthly).
/// </summary>
public class ExchangeRateRevaluationJob : AsyncBackgroundJob<ExchangeRateRevaluationJobArgs>, ITransientDependency
{
    private readonly ExchangeRateRevaluationManager _manager;
    private readonly ILogger<ExchangeRateRevaluationJob> _logger;

    public ExchangeRateRevaluationJob(
        ExchangeRateRevaluationManager manager, ILogger<ExchangeRateRevaluationJob> logger)
    {
        _manager = manager;
        _logger = logger;
    }

    [UnitOfWork]
    public override async Task ExecuteAsync(ExchangeRateRevaluationJobArgs args)
    {
        var revaluation = await _manager.RunScheduledAsync(args.CompanyId, args.PostingDate);
        _logger.LogInformation(
            "Exchange rate revaluation for company {CompanyId} on {PostingDate}: {Result}",
            args.CompanyId, args.PostingDate.ToString("yyyy-MM-dd"), revaluation?.Id.ToString() ?? "nothing to revalue");
    }

    /// <summary>
    /// Whether a company's automatic revaluation runs on a day. Same days as the Frappe scheduler:
    /// weekly on Sunday, monthly on the first.
    /// </summary>
    public static bool IsDue(Company company, DateTime day)
        => company.AutoExchangeRateRevaluation && company.AutoErrFrequency switch
        {
            AutoErrFrequency.Weekly => day.DayOfWeek == DayOfWeek.Sunday,
            AutoErrFrequency.Monthly => day.Day == 1,
            _ => true,
        };
}

public class ExchangeRateRevaluationJobArgs : IMultiTenant
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime PostingDate { get; set; }
}
