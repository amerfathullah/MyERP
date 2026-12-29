using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.BackgroundWorkers;
using Volo.Abp.Data;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Settings;
using Volo.Abp.Threading;

namespace MyERP.BackgroundWorkers;

/// <summary>
/// Queues the jobs in <see cref="NightlyJobCatalog"/> once a day for every active company, of the host and of each
/// active tenant. A job is queued only where its switch is on; a tenant can have its own value for a switch.
/// </summary>
public class NightlyProcessingWorker : AsyncPeriodicBackgroundWorkerBase
{
    public NightlyProcessingWorker(
        AbpAsyncTimer timer,
        IServiceScopeFactory serviceScopeFactory)
        : base(timer, serviceScopeFactory)
    {
        // Run every 24 hours (86,400,000 ms)
        Timer.Period = 24 * 60 * 60 * 1000;
    }

    protected override async Task DoWorkAsync(PeriodicBackgroundWorkerContext workerContext)
    {
        var logger = workerContext.ServiceProvider.GetRequiredService<ILogger<NightlyProcessingWorker>>();

        await EnqueueCompanyJobsAsync(workerContext.ServiceProvider);

        try
        {
            await EnqueueStatementJobsAsync(workerContext.ServiceProvider);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "NightlyProcessingWorker: Failed to enqueue customer statement emails.");
        }
    }

    public static async Task EnqueueCompanyJobsAsync(IServiceProvider serviceProvider)
    {
        var logger = serviceProvider.GetRequiredService<ILogger<NightlyProcessingWorker>>();
        var currentTenant = serviceProvider.GetRequiredService<ICurrentTenant>();
        var tenants = await serviceProvider.GetRequiredService<ITenantStore>().GetListAsync();

        // Entering each tenant, rather than one query across all of them, also reaches those with their own database
        foreach (var tenantId in tenants.Where(t => t.IsActive).Select(t => (Guid?)t.Id).Prepend(null))
        {
            try
            {
                using (currentTenant.Change(tenantId))
                    await EnqueueForCurrentTenantAsync(serviceProvider, logger, isHost: tenantId == null);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "NightlyProcessingWorker: Failed to enqueue jobs for tenant {TenantId}. Continuing with the next tenant.", tenantId);
            }
        }
    }

    private static async Task EnqueueForCurrentTenantAsync(IServiceProvider serviceProvider, ILogger logger, bool isHost)
    {
        var jobManager = serviceProvider.GetRequiredService<IBackgroundJobManager>();
        var settingProvider = serviceProvider.GetRequiredService<ISettingProvider>();
        var companyRepository = serviceProvider.GetRequiredService<IRepository<Company, Guid>>();

        var jobs = new List<NightlyJob>();
        foreach (var job in NightlyJobCatalog.All.Where(j => isHost || j.RunsForTenants))
        {
            if (await settingProvider.IsTrueAsync(job.SettingName))
                jobs.Add(job);
        }

        var today = DateTime.UtcNow.Date;
        var queued = 0;
        var companies = await companyRepository.GetListAsync(c => c.IsActive);
        foreach (var company in companies)
        {
            try
            {
                foreach (var job in jobs.Where(j => j.IsDue(company, today)))
                {
                    await job.EnqueueAsync(jobManager, company, today);
                    queued++;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "NightlyProcessingWorker: Failed to enqueue jobs for company {CompanyId} ({CompanyName}). Continuing with next company.",
                    company.Id, company.Name);
            }
        }

        logger.LogInformation("NightlyProcessingWorker: Queued {Queued} jobs for {Count} companies.", queued, companies.Count);
    }

    /// <summary>
    /// Enqueues one statement run per company with customers that opted in, in any tenant.
    /// Per ERPNext: process_statement_of_accounts.send_auto_email.
    /// </summary>
    public static async Task EnqueueStatementJobsAsync(IServiceProvider serviceProvider)
    {
        var customerRepository = serviceProvider.GetRequiredService<IRepository<Customer, Guid>>();
        var dataFilter = serviceProvider.GetRequiredService<IDataFilter>();
        var jobManager = serviceProvider.GetRequiredService<IBackgroundJobManager>();

        using (dataFilter.Disable<IMultiTenant>())
        {
            var customers = await customerRepository.GetListAsync(c => c.IsActive && c.StatementFrequency != null);
            foreach (var company in customers.Select(c => new { c.CompanyId, c.TenantId }).Distinct())
            {
                await jobManager.EnqueueAsync(new Sales.BackgroundJobs.StatementAutoEmailJobArgs
                {
                    CompanyId = company.CompanyId,
                    TenantId = company.TenantId,
                    AsOfDate = DateTime.UtcNow.Date,
                });
            }
        }
    }
}
