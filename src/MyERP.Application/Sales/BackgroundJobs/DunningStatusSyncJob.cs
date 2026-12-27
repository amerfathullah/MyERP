using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales.BackgroundJobs;

/// <summary>
/// Background job that syncs payment status on submitted Dunning notices.
/// Catches what no payment event reports, such as credit notes, journals and reconciliations.
/// Per ERPNext: dunning.update_dunning_status (daily scheduler).
/// </summary>
public class DunningStatusSyncJob : AsyncBackgroundJob<DunningStatusSyncJobArgs>, ITransientDependency
{
    private readonly IRepository<Dunning, Guid> _dunningRepository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly IRepository<PaymentScheduleEntry, Guid>? _paymentScheduleRepository;
    private readonly ILogger<DunningStatusSyncJob> _logger;

    public DunningStatusSyncJob(
        IRepository<Dunning, Guid> dunningRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        ILogger<DunningStatusSyncJob> logger,
        IRepository<PaymentScheduleEntry, Guid>? paymentScheduleRepository = null)
    {
        _dunningRepository = dunningRepository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _logger = logger;
        _paymentScheduleRepository = paymentScheduleRepository;
    }

    public override async Task ExecuteAsync(DunningStatusSyncJobArgs args)
    {
        _logger.LogInformation("DunningStatusSyncJob: Checking submitted dunning notices for company {CompanyId}",
            args.CompanyId);

        var detailsQuery = await _dunningRepository.WithDetailsAsync(d => d.OverduePayments);
        var query = detailsQuery != null && detailsQuery.Any()
            ? detailsQuery
            : await _dunningRepository.GetQueryableAsync();
        var companyDunnings = query
            .Where(d => d.CompanyId == args.CompanyId
                && (d.Status == DocumentStatus.Submitted || d.Status == DocumentStatus.Posted))
            .ToList();

        // Never resolve a notice whose overdue payments are empty/unloaded, unless it carries charges.
        var unresolved = companyDunnings
            .Where(d => d.Status == DocumentStatus.Submitted && (d.OverduePayments.Any() || d.DunningAmount > 0))
            .ToList();
        if (unresolved.Count == 0)
            return;

        var customerIds = unresolved.Select(d => d.CustomerId).ToHashSet();
        var candidates = companyDunnings.Where(d => customerIds.Contains(d.CustomerId)).ToList();
        var invoiceIds = candidates
            .SelectMany(d => d.OverduePayments)
            .Select(p => p.SalesInvoiceId)
            .Distinct()
            .ToList();
        var invoices = (await _salesInvoiceRepository.GetQueryableAsync())
            .Where(i => invoiceIds.Contains(i.Id))
            .ToDictionary(i => i.Id);
        var schedules = _paymentScheduleRepository == null
            ? new Dictionary<Guid, IReadOnlyList<PaymentScheduleEntry>>()
            : (await _paymentScheduleRepository.GetQueryableAsync())
                .Where(s => s.ParentType == "SalesInvoice" && invoiceIds.Contains(s.ParentId))
                .ToList()
                .GroupBy(s => s.ParentId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<PaymentScheduleEntry>)g.ToList());

        var changed = DunningManager.RefreshResolutions(
            unresolved,
            candidates,
            d => DunningManager.HasUnpaidOverduePayments(d, invoices, schedules),
            _ => false);
        foreach (var dunning in changed)
            await _dunningRepository.UpdateAsync(dunning);

        _logger.LogInformation("DunningStatusSyncJob: Resolved {Count} of {Total} dunning notices for company {CompanyId}",
            changed.Count, unresolved.Count, args.CompanyId);
    }
}

public class DunningStatusSyncJobArgs
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
}
