using System;
using System.Threading.Tasks;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using Microsoft.Extensions.Logging;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales.BackgroundJobs;

/// <summary>
/// Nightly job that drafts one dunning notice per customer and currency for overdue payments that sit on no
/// draft or unresolved notice yet. Charges, accounts and letter come from the company's default Dunning Type;
/// without one the notices carry no charges.
/// </summary>
public class AutoDunningJob : AsyncBackgroundJob<AutoDunningJobArgs>, ITransientDependency
{
    private readonly DunningDraftService _draftService;
    private readonly IRepository<Dunning, Guid> _dunningRepository;
    private readonly ILogger<AutoDunningJob> _logger;

    public AutoDunningJob(
        DunningDraftService draftService,
        IRepository<Dunning, Guid> dunningRepository,
        ILogger<AutoDunningJob> logger)
    {
        _draftService = draftService;
        _dunningRepository = dunningRepository;
        _logger = logger;
    }

    public override async Task ExecuteAsync(AutoDunningJobArgs args)
    {
        var groups = await _draftService.GroupOverduePaymentsAsync(
            args.CompanyId, args.AsOfDate, skipOpenNotices: true);
        var created = 0;
        foreach (var rows in groups)
        {
            try
            {
                await _dunningRepository.InsertAsync(await _draftService.BuildAsync(
                    args.CompanyId, args.AsOfDate, rows, args.TenantId));
                created++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AutoDunningJob: Failed to create dunning for customer {CustomerId}, skipping",
                    rows[0].CustomerId);
            }
        }

        _logger.LogInformation(
            "AutoDunningJob: Created {Count} dunning notices for company {CompanyId}",
            created, args.CompanyId);
    }
}

public class AutoDunningJobArgs
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime AsOfDate { get; set; } = MalaysiaTime.Now;
}
