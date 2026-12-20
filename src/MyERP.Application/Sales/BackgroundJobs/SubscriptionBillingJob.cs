using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using Microsoft.Extensions.Logging;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;

namespace MyERP.Sales.BackgroundJobs;

/// <summary>
/// Background job that processes subscription billing for a company.
/// Generates invoices for active subscriptions whose current period has ended.
/// Equivalent to ERPNext's process_all_subscriptions scheduled task.
///
/// Per ERPNext subscription rules:
/// - Checks late-fire cap (won't generate if &gt; 1 billing cycle past period end)
/// - Generates Sales Invoice with proper trial period discount (100%)
/// - Advances billing period after invoice creation
/// - Auto-cancels subscriptions past their end date
/// - Per-subscription error isolation (one failure doesn't block others)
/// </summary>
public class SubscriptionBillingJob : AsyncBackgroundJob<SubscriptionBillingJobArgs>, ITransientDependency
{
    private readonly IRepository<Subscription, Guid> _subscriptionRepository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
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
    {
        _subscriptionRepository = subscriptionRepository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _billingEngine = billingEngine;
        _glRepostService = glRepostService;
        _guidGenerator = guidGenerator;
        _logger = logger;
    }

    public override async Task ExecuteAsync(SubscriptionBillingJobArgs args)
    {
        _logger.LogInformation("Starting subscription billing for company {CompanyId}", args.CompanyId);

        var asOfDate = args.AsOfDate.Date;

        // Load Plans child collection (GetListAsync defaults to includeDetails: false, leaving Plans empty in EF Core).
        var detailsQuery = await _subscriptionRepository.WithDetailsAsync(s => s.Plans);
        var subQuery = detailsQuery != null && detailsQuery.Any()
            ? detailsQuery
            : await _subscriptionRepository.GetQueryableAsync();
        var subs = subQuery
            .Where(s => s.CompanyId == args.CompanyId
                     && s.Status == SubscriptionStatus.Active)
            .ToList();

        var invoicesGenerated = 0;
        var cancelled = 0;
        var errors = 0;

        foreach (var sub in subs)
        {
            try
            {
                // Auto-cancel past end date or when CancelAtPeriodEnd has reached period/end boundary (ERPNext PR #57774)
                if ((sub.EndDate.HasValue && asOfDate > sub.EndDate.Value.Date)
                    || (sub.CancelAtPeriodEnd && (
                        (sub.CurrentInvoiceEnd.HasValue && asOfDate >= sub.CurrentInvoiceEnd.Value.Date)
                        || (sub.EndDate.HasValue && asOfDate >= sub.EndDate.Value.Date))))
                {
                    sub.Cancel(asOfDate);
                    await _subscriptionRepository.UpdateAsync(sub);
                    cancelled++;
                    continue;
                }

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

                    // Check late-fire cap (skip if too far past period end)
                    if (!_billingEngine.IsWithinLateFireCap(sub, asOfDate))
                    {
                        _logger.LogWarning("Subscription {SubId} past late-fire cap, skipping", sub.Id);
                        break;
                    }

                    // Build invoice items (handles trial period 100% discount)
                    var items = _billingEngine.BuildInvoiceItems(sub, asOfDate);
                    if (!items.Any()) break;

                    // Create Sales Invoice
                    var invoiceRef = _billingEngine.GenerateInvoiceReference(sub);
                    var invoice = new SalesInvoice(
                        _guidGenerator.Create(), sub.CompanyId, sub.PartyId, invoiceRef,
                        sub.CurrentInvoiceStart ?? asOfDate, args.TenantId);
                    invoice.Notes = $"Subscription {sub.SubscriptionNumber} — " +
                        $"{sub.CurrentInvoiceStart:dd/MM/yyyy} to {sub.CurrentInvoiceEnd:dd/MM/yyyy}";
                    invoice.DueDate = asOfDate.AddDays(sub.DaysUntilDue > 0 ? sub.DaysUntilDue : 30);
                    invoice.CostCenterId = sub.CostCenterId;

                    foreach (var item in items)
                        invoice.AddItem(item.ItemId, item.ItemName ?? "Subscription Item",
                            item.Qty, item.Rate, 0m);

                    invoice.Submit();
                    await _salesInvoiceRepository.InsertAsync(invoice, autoSave: true);

                    invoice.Post();
                    await _glRepostService.RebuildSalesInvoiceGlAsync(invoice);
                    await _salesInvoiceRepository.UpdateAsync(invoice, autoSave: true);

                    invoicesGenerated++;

                    // Advance period and check completion
                    if (_billingEngine.AdvancePeriodAndCheckCompletion(sub))
                    {
                        cancelled++;
                        break; // Subscription completed, stop generating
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
}

public class SubscriptionBillingJobArgs
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime AsOfDate { get; set; } = DateTime.UtcNow;
}
