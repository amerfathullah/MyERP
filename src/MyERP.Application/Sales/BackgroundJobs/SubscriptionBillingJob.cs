using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;

namespace MyERP.Sales.BackgroundJobs;

/// <summary>
/// Background job that processes subscription billing for a company.
/// Generates Sales or Purchase Invoices for active subscriptions whose current period is due,
/// and synchronizes lifecycle status (GracePeriod, Unpaid, Cancelled, Completed) from linked invoices.
/// Equivalent to ERPNext's process_all_subscriptions scheduled task.
/// </summary>
public class SubscriptionBillingJob : AsyncBackgroundJob<SubscriptionBillingJobArgs>, ITransientDependency
{
    private readonly IRepository<Subscription, Guid> _subscriptionRepository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly IRepository<PurchaseInvoice, Guid>? _purchaseInvoiceRepository;
    private readonly IRepository<Company, Guid>? _companyRepository;
    private readonly SubscriptionBillingEngine _billingEngine;
    private readonly MyERP.Accounting.DomainServices.GlRepostService _glRepostService;
    private readonly IGuidGenerator _guidGenerator;
    private readonly ILogger<SubscriptionBillingJob> _logger;

    public SubscriptionBillingJob(
        IRepository<Subscription, Guid> subscriptionRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        SubscriptionBillingEngine billingEngine,
        MyERP.Accounting.DomainServices.GlRepostService glRepostService,
        IGuidGenerator guidGenerator,
        ILogger<SubscriptionBillingJob> logger)
        : this(subscriptionRepository, salesInvoiceRepository, null, null, billingEngine, glRepostService, guidGenerator, logger)
    {
    }

    public SubscriptionBillingJob(
        IRepository<Subscription, Guid> subscriptionRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        IRepository<PurchaseInvoice, Guid>? purchaseInvoiceRepository,
        SubscriptionBillingEngine billingEngine,
        MyERP.Accounting.DomainServices.GlRepostService glRepostService,
        IGuidGenerator guidGenerator,
        ILogger<SubscriptionBillingJob> logger)
        : this(subscriptionRepository, salesInvoiceRepository, purchaseInvoiceRepository, null, billingEngine, glRepostService, guidGenerator, logger)
    {
    }

    [ActivatorUtilitiesConstructor]
    public SubscriptionBillingJob(
        IRepository<Subscription, Guid> subscriptionRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        IRepository<PurchaseInvoice, Guid>? purchaseInvoiceRepository,
        IRepository<Company, Guid>? companyRepository,
        SubscriptionBillingEngine billingEngine,
        MyERP.Accounting.DomainServices.GlRepostService glRepostService,
        IGuidGenerator guidGenerator,
        ILogger<SubscriptionBillingJob> logger)
    {
        _subscriptionRepository = subscriptionRepository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _companyRepository = companyRepository;
        _billingEngine = billingEngine;
        _glRepostService = glRepostService;
        _guidGenerator = guidGenerator;
        _logger = logger;
    }

    public override async Task ExecuteAsync(SubscriptionBillingJobArgs args)
    {
        _logger.LogInformation("Starting subscription billing for company {CompanyId}", args.CompanyId);

        var asOfDate = args.AsOfDate.Date;

        var companyCurrency = "MYR";
        if (_companyRepository != null)
        {
            var company = await _companyRepository.FindAsync(args.CompanyId);
            if (!string.IsNullOrWhiteSpace(company?.CurrencyCode))
                companyCurrency = company.CurrencyCode;
        }

        // Load Plans child collection (GetListAsync defaults to includeDetails: false, leaving Plans empty in EF Core).
        var detailsQuery = await _subscriptionRepository.WithDetailsAsync(s => s.Plans);
        var subQuery = detailsQuery != null && detailsQuery.Any()
            ? detailsQuery
            : await _subscriptionRepository.GetQueryableAsync();
        var subs = subQuery
            .Where(s => s.CompanyId == args.CompanyId
                     && (s.Status == SubscriptionStatus.Active
                         || s.Status == SubscriptionStatus.GracePeriod
                         || s.Status == SubscriptionStatus.Unpaid))
            .ToList();

        var invoicesGenerated = 0;
        var cancelled = 0;
        var errors = 0;

        foreach (var sub in subs)
        {
            try
            {
                // Auto-cancel when CancelAtPeriodEnd has reached period/end boundary (ERPNext PR #57774)
                if (sub.CancelAtPeriodEnd && (
                    (sub.CurrentInvoiceEnd.HasValue && asOfDate >= sub.CurrentInvoiceEnd.Value.Date)
                    || (sub.EndDate.HasValue && asOfDate >= sub.EndDate.Value.Date)))
                {
                    sub.Cancel(asOfDate);
                    await _subscriptionRepository.UpdateAsync(sub);
                    cancelled++;
                    continue;
                }

                // Evaluate payment/overdue/grace-period/completion status against linked invoices
                var (hasOutstanding, isFullyRefunded, earliestOverdueDueDate) = await EvaluateInvoiceStatusAsync(sub);
                var evaluatedStatus = _billingEngine.DetermineStatus(
                    sub, asOfDate, hasOutstanding, isFullyRefunded,
                    earliestOverdueDueDate: earliestOverdueDueDate);

                if (evaluatedStatus != sub.Status)
                {
                    if (evaluatedStatus == SubscriptionStatus.Cancelled)
                    {
                        sub.Cancel(asOfDate);
                        cancelled++;
                    }
                    else
                    {
                        sub.SetStatus(evaluatedStatus);
                    }
                    await _subscriptionRepository.UpdateAsync(sub);
                }

                if (sub.Status != SubscriptionStatus.Active)
                    continue;

                // Do not bill before subscription start date
                if (asOfDate < sub.StartDate.Date)
                    continue;

                // Initialize first billing period before invoicing so reference/notes have period dates
                // and AdvancePeriod() afterward moves to period 2 rather than re-initializing period 1.
                if (!sub.CurrentInvoiceStart.HasValue || !sub.CurrentInvoiceEnd.HasValue)
                    sub.AdvancePeriod();

                // Catch-up billing: generate ALL missed invoices, not just one
                // Per DO-NOT: "Implement subscription without catch-up invoice generation for past periods"
                var missedPeriods = _billingEngine.GetMissedPeriodsCount(sub, asOfDate);
                var periodsToBill = Math.Max(missedPeriods, _billingEngine.IsInvoiceDue(sub, asOfDate) ? 1 : 0);
                for (int period = 0; period < periodsToBill; period++)
                {
                    // Check if invoice is due for the current period
                    if (!_billingEngine.IsInvoiceDue(sub, asOfDate))
                        break;

                    // Check late-fire cap only when not catching up across multiple missed periods
                    if (missedPeriods <= 1 && !_billingEngine.IsWithinLateFireCap(sub, asOfDate))
                    {
                        _logger.LogWarning("Subscription {SubId} past late-fire cap, skipping", sub.Id);
                        break;
                    }

                    var billedStart = sub.CurrentInvoiceStart ?? asOfDate;
                    var billedEnd = sub.CurrentInvoiceEnd;

                    // Build invoice items (handles trial period 100% discount against billed period start)
                    var items = _billingEngine.BuildInvoiceItems(sub, billedStart);
                    if (!items.Any()) break;

                    var invoiceRef = _billingEngine.GenerateInvoiceReference(sub);
                    var dueDate = sub.DaysUntilDue > 0
                        ? billedStart.AddDays(sub.DaysUntilDue)
                        : (billedEnd ?? billedStart);
                    var notes = $"Subscription {sub.SubscriptionNumber} — " +
                                $"{billedStart:dd/MM/yyyy} to {billedEnd:dd/MM/yyyy}";

                    if (string.Equals(sub.PartyType, "Supplier", StringComparison.OrdinalIgnoreCase))
                    {
                        if (_purchaseInvoiceRepository == null)
                        {
                            _logger.LogWarning(
                                "Skipping supplier subscription {SubId}: PurchaseInvoice repository is unavailable.",
                                sub.Id);
                            break;
                        }

                        var pi = new PurchaseInvoice(
                            _guidGenerator.Create(), sub.CompanyId, sub.PartyId, invoiceRef,
                            billedStart, args.TenantId)
                        {
                            SubscriptionId = sub.Id,
                            CurrencyCode = companyCurrency,
                            FromDate = billedStart,
                            ToDate = billedEnd,
                            DueDate = dueDate,
                            CostCenterId = sub.CostCenterId,
                            Notes = notes,
                        };

                        foreach (var item in items)
                        {
                            pi.AddItem(item.ItemId, item.ItemName ?? "Subscription Item",
                                item.Qty, item.Rate, 0m);
                            var added = pi.Items.Last();
                            added.ServiceStartDate = item.ServiceStartDate;
                            added.ServiceEndDate = item.ServiceEndDate;
                        }

                        pi.Submit();
                        await _purchaseInvoiceRepository.InsertAsync(pi, autoSave: true);

                        pi.Post();
                        if (pi.GrandTotal != 0m)
                        {
                            await _glRepostService.RebuildPurchaseInvoiceGlAsync(pi);
                        }
                        await _purchaseInvoiceRepository.UpdateAsync(pi, autoSave: true);
                    }
                    else
                    {
                        var invoice = new SalesInvoice(
                            _guidGenerator.Create(), sub.CompanyId, sub.PartyId, invoiceRef,
                            billedStart, args.TenantId)
                        {
                            SubscriptionId = sub.Id,
                            CurrencyCode = companyCurrency,
                            FromDate = billedStart,
                            ToDate = billedEnd,
                            DueDate = dueDate,
                            CostCenterId = sub.CostCenterId,
                            Notes = notes,
                        };

                        foreach (var item in items)
                        {
                            invoice.AddItem(item.ItemId, item.ItemName ?? "Subscription Item",
                                item.Qty, item.Rate, 0m);
                            var added = invoice.Items.Last();
                            added.ServiceStartDate = item.ServiceStartDate;
                            added.ServiceEndDate = item.ServiceEndDate;
                        }

                        invoice.Submit();
                        await _salesInvoiceRepository.InsertAsync(invoice, autoSave: true);

                        invoice.Post();
                        if (invoice.GrandTotal != 0m)
                        {
                            await _glRepostService.RebuildSalesInvoiceGlAsync(invoice);
                        }
                        await _salesInvoiceRepository.UpdateAsync(invoice, autoSave: true);
                    }

                    invoicesGenerated++;

                    // Advance period and check completion
                    if (_billingEngine.AdvancePeriodAndCheckCompletion(sub))
                    {
                        cancelled++;
                        break; // Subscription completed/ended, stop generating
                    }
                }

                await _subscriptionRepository.UpdateAsync(sub);
            }
            catch (Exception ex)
            {
                errors++;
                _logger.LogError(ex, "Error processing subscription {SubId}", sub.Id);
            }
        }

        _logger.LogInformation(
            "Subscription billing complete for company {CompanyId}: {Invoices} invoices, {Cancelled} cancelled, {Errors} errors",
            args.CompanyId, invoicesGenerated, cancelled, errors);
    }

    private async Task<(bool HasOutstanding, bool IsFullyRefunded, DateTime? EarliestOverdueDueDate)> EvaluateInvoiceStatusAsync(Subscription sub)
    {
        if (string.Equals(sub.PartyType, "Supplier", StringComparison.OrdinalIgnoreCase))
        {
            if (_purchaseInvoiceRepository == null) return (false, false, null);
            var invoices = await _purchaseInvoiceRepository.GetListAsync(
                i => i.SubscriptionId == sub.Id && i.Status == DocumentStatus.Posted) ?? new List<PurchaseInvoice>();
            var regular = invoices.Where(i => !i.IsReturn).ToList();
            var returns = invoices.Where(i => i.IsReturn).ToList();
            var unpaid = regular.Where(i => i.OutstandingAmount > 0.01m).ToList();
            var hasOutstanding = unpaid.Any();
            var isFullyRefunded = hasOutstanding && unpaid.All(inv =>
                returns.Where(r => r.ReturnAgainstId == inv.Id).Sum(r => Math.Abs(r.GrandTotal)) >= inv.OutstandingAmount - 0.01m);
            var earliestDue = unpaid.Select(i => i.DueDate ?? i.ToDate ?? i.IssueDate).OrderBy(d => d).FirstOrDefault();
            return (hasOutstanding, isFullyRefunded, hasOutstanding ? earliestDue : null);
        }
        else
        {
            var invoices = await _salesInvoiceRepository.GetListAsync(
                i => i.SubscriptionId == sub.Id && i.Status == DocumentStatus.Posted) ?? new List<SalesInvoice>();
            var regular = invoices.Where(i => !i.IsReturn).ToList();
            var returns = invoices.Where(i => i.IsReturn).ToList();
            var unpaid = regular.Where(i => i.OutstandingAmount > 0.01m).ToList();
            var hasOutstanding = unpaid.Any();
            var isFullyRefunded = hasOutstanding && unpaid.All(inv =>
                returns.Where(r => r.ReturnAgainstId == inv.Id).Sum(r => Math.Abs(r.GrandTotal)) >= inv.OutstandingAmount - 0.01m);
            var earliestDue = unpaid.Select(i => i.DueDate ?? i.ToDate ?? i.IssueDate).OrderBy(d => d).FirstOrDefault();
            return (hasOutstanding, isFullyRefunded, hasOutstanding ? earliestDue : null);
        }
    }
}

public class SubscriptionBillingJobArgs
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime AsOfDate { get; set; } = MalaysiaTime.Now;
}
