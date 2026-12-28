using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MyERP.EInvoice;
using MyERP.EInvoice.BackgroundJobs;
using MyERP.EInvoice.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.BackgroundWorkers;
using Volo.Abp.Data;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Threading;
using Volo.Abp.Uow;

namespace MyERP.BackgroundWorkers;

/// <summary>
/// Asks LHDN every few minutes about e-Invoices it has accepted but not validated yet. LHDN pushes nothing
/// back, and until the answer arrives an invoice has no QR code and an invalid one looks fine.
/// </summary>
public class LhdnStatusPollingWorker : AsyncPeriodicBackgroundWorkerBase
{
    public LhdnStatusPollingWorker(AbpAsyncTimer timer, IServiceScopeFactory serviceScopeFactory)
        : base(timer, serviceScopeFactory)
    {
        Timer.Period = 5 * 60 * 1000;
    }

    [UnitOfWork]
    protected override async Task DoWorkAsync(PeriodicBackgroundWorkerContext workerContext)
    {
        await EnqueueSyncJobsAsync(workerContext.ServiceProvider);
    }

    /// <summary>Enqueues one status sync per company that has submissions awaiting validation, in any tenant.</summary>
    public static async Task EnqueueSyncJobsAsync(IServiceProvider serviceProvider)
    {
        var submissionRepository = serviceProvider.GetRequiredService<IRepository<EInvoiceSubmission, Guid>>();
        var dataFilter = serviceProvider.GetRequiredService<IDataFilter>();
        var jobManager = serviceProvider.GetRequiredService<IBackgroundJobManager>();

        using (dataFilter.Disable<IMultiTenant>())
        {
            var companies = (await submissionRepository.GetQueryableAsync())
                .Where(s => EInvoiceConsts.AwaitingValidationStatuses.Contains(s.Status)
                    && !string.IsNullOrEmpty(s.SubmissionUid))
                .Select(s => new { s.CompanyId, s.TenantId })
                .Distinct()
                .ToList();

            foreach (var company in companies)
            {
                await jobManager.EnqueueAsync(new LhdnPendingStatusSyncJobArgs
                {
                    CompanyId = company.CompanyId,
                    TenantId = company.TenantId,
                });
            }
        }
    }
}
