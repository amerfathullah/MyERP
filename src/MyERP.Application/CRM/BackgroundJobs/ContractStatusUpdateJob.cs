using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.CRM.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;

namespace MyERP.CRM.BackgroundJobs;

/// <summary>
/// Updates contract lifecycle status for expired, non-auto-renewing contracts.
/// ERPNext equivalent: crm/doctype/contract/contract.py update_status_for_contracts (daily scheduler).
/// </summary>
/// <remarks>
/// Deliberately excludes IsAutoRenewal contracts — ContractExpiryJob (also enqueued nightly, for
/// the same company) owns those: it renews them instead of deactivating. Both jobs previously
/// queried the exact same "expired, still Active" contract set with no execution-order guarantee
/// between them (IBackgroundJobManager doesn't order across job types), so an auto-renewal
/// contract could be incorrectly deactivated by this job if it happened to run first — found while
/// investigating why ContractRenewalService.ProcessRenewalsAsync (a third, unused implementation
/// of the same renew-or-deactivate logic) had no callers.
/// </remarks>
public class ContractStatusUpdateJob : AsyncBackgroundJob<ContractStatusUpdateJobArgs>, ITransientDependency
{
    private readonly IRepository<Contract, Guid> _repository;
    private readonly ILogger<ContractStatusUpdateJob> _logger;

    public ContractStatusUpdateJob(IRepository<Contract, Guid> repository, ILogger<ContractStatusUpdateJob> logger)
    {
        _repository = repository;
        _logger = logger;
    }

    public override async Task ExecuteAsync(ContractStatusUpdateJobArgs args)
    {
        var asOfDate = (args.AsOfDate ?? MalaysiaTime.Now).Date;

        var query = await _repository.GetQueryableAsync();
        var expiredContracts = query
            .Where(c => c.CompanyId == args.CompanyId &&
                        c.Status == ContractStatus.Active &&
                        !c.IsAutoRenewal &&
                        c.EndDate.HasValue &&
                        c.EndDate.Value < asOfDate)
            .ToList();

        var updatedCount = 0;
        foreach (var contract in expiredContracts)
        {
            contract.MarkInactive(failedRenewal: false);
            await _repository.UpdateAsync(contract);
            updatedCount++;
        }

        // Per ERPNext PR #59893 (commit ecc2b9d5d3): activate signed contracts whose start date has now arrived
        var pendingActivation = query
            .Where(c => c.CompanyId == args.CompanyId &&
                        c.Status == ContractStatus.InactiveByExpiry &&
                        c.SigningDate.HasValue &&
                        c.StartDate <= asOfDate &&
                        (!c.EndDate.HasValue || c.EndDate.Value >= asOfDate))
            .ToList();

        var activatedCount = 0;
        foreach (var contract in pendingActivation)
        {
            contract.UpdateContractStatus(asOfDate);
            await _repository.UpdateAsync(contract);
            activatedCount++;
        }

        // Per ERPNext PR #59893 (commit 83768f6963): lapse fulfilment in daily job once deadline passes unfulfilled.
        // Load FulfilmentChecklist so RecalculateFulfilmentStatus evaluates actual checklist completion
        // rather than treating an unloaded collection as empty/unfulfilled.
        var detailsQuery = await _repository.WithDetailsAsync(c => c.FulfilmentChecklist);
        var fulfilmentQuery = detailsQuery != null && detailsQuery.Any()
            ? detailsQuery
            : query;
        var unfulfilledPastDeadline = fulfilmentQuery
            .Where(c => c.CompanyId == args.CompanyId &&
                        c.RequiresFulfilment &&
                        c.FulfilmentDeadline.HasValue &&
                        c.FulfilmentDeadline.Value < asOfDate &&
                        c.FulfilmentStatus != ContractFulfilmentStatus.Fulfilled &&
                        c.FulfilmentStatus != ContractFulfilmentStatus.Lapsed &&
                        c.Status != ContractStatus.Cancelled &&
                        c.Status != ContractStatus.Unsigned)
            .ToList();

        var lapsedCount = 0;
        foreach (var contract in unfulfilledPastDeadline)
        {
            var previousStatus = contract.FulfilmentStatus;
            contract.RecalculateFulfilmentStatus(asOfDate);
            if (contract.FulfilmentStatus != previousStatus)
            {
                await _repository.UpdateAsync(contract);
                if (contract.FulfilmentStatus == ContractFulfilmentStatus.Lapsed)
                {
                    lapsedCount++;
                }
            }
        }

        _logger.LogInformation("ContractStatusUpdateJob for company {CompanyId} as of {Date}: deactivated {ExpiredCount}, activated {ActivatedCount}, lapsed fulfilment {LapsedCount}",
            args.CompanyId, asOfDate, updatedCount, activatedCount, lapsedCount);
    }
}

public class ContractStatusUpdateJobArgs
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime? AsOfDate { get; set; }
}
