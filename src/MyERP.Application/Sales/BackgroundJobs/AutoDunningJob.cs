using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Core;
using Microsoft.Extensions.Logging;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;

namespace MyERP.Sales.BackgroundJobs;

/// <summary>
/// Background job that auto-generates dunning notices for overdue Sales Invoices.
/// Per ERPNext: dunning is created when invoice is overdue beyond configured grace days.
/// 
/// Logic:
/// 1. Find all Posted SI with OutstandingAmount > 0 and DueDate < today
/// 2. Group by customer
/// 3. For each customer: determine dunning level (1 + count of existing submitted dunnings)
/// 4. Per DO-NOT: dunning level sequencing must be enforced (Level N before N+1)
/// 5. Create Dunning with overdue payment lines
/// 6. Skip invoices that already have an active (Draft/Submitted) dunning
/// </summary>
public class AutoDunningJob : AsyncBackgroundJob<AutoDunningJobArgs>, ITransientDependency
{
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<Dunning, Guid> _dunningRepository;
    private readonly IGuidGenerator _guidGenerator;
    private readonly ILogger<AutoDunningJob> _logger;

    public AutoDunningJob(
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IRepository<Dunning, Guid> dunningRepository,
        IGuidGenerator guidGenerator,
        ILogger<AutoDunningJob> logger)
    {
        _invoiceRepository = invoiceRepository;
        _dunningRepository = dunningRepository;
        _guidGenerator = guidGenerator;
        _logger = logger;
    }

    public override async Task ExecuteAsync(AutoDunningJobArgs args)
    {
        _logger.LogInformation("AutoDunningJob: Starting for company {CompanyId}", args.CompanyId);

        var today = args.AsOfDate.Date;

        // Find overdue posted invoices with outstanding > 0
        var siQuery = await _invoiceRepository.GetQueryableAsync();
        var overdueInvoices = siQuery
            .Where(si => si.CompanyId == args.CompanyId
                && si.Status == Core.DocumentStatus.Posted
                && !si.IsReturn
                && (si.GrandTotal - si.AmountPaid - si.WriteOffAmount - si.TotalAdvance) > 0
                && si.DueDate.HasValue
                && si.DueDate.Value < today)
            .ToList();

        if (!overdueInvoices.Any())
        {
            _logger.LogInformation("AutoDunningJob: No overdue invoices for company {CompanyId}", args.CompanyId);
            return;
        }

        // Load company dunnings with OverduePayments once (fallback to GetQueryableAsync for unstubbed unit-test mocks)
        var dunningDetailsQuery = await _dunningRepository.WithDetailsAsync(d => d.OverduePayments);
        var dunningQuery = dunningDetailsQuery != null && dunningDetailsQuery.Any()
            ? dunningDetailsQuery
            : await _dunningRepository.GetQueryableAsync();
        var companyDunnings = dunningQuery
            .Where(d => d.CompanyId == args.CompanyId)
            .ToList();

        // Get existing active dunnings to avoid duplicates
        var activeDunningInvoiceIds = companyDunnings
            .Where(d => d.Status == DocumentStatus.Draft || d.Status == DocumentStatus.Submitted)
            .SelectMany(d => d.OverduePayments.Select(p => p.SalesInvoiceId))
            .Distinct()
            .ToHashSet();

        // Filter out invoices already under active dunning
        var eligibleInvoices = overdueInvoices
            .Where(si => !activeDunningInvoiceIds.Contains(si.Id))
            .ToList();

        if (!eligibleInvoices.Any())
        {
            _logger.LogInformation("AutoDunningJob: All overdue invoices already have dunnings");
            return;
        }

        // Per ERPNext PR #71704: track last paid dunning posting date per invoice so overdue days start after it
        // (Dunning.Resolve() transitions Status to DocumentStatus.Posted).
        var paidDunningDateByInvoice = companyDunnings
            .Where(d => d.Status is DocumentStatus.Submitted or DocumentStatus.Posted or DocumentStatus.Completed
                && d.DunningAmount > 0m
                && d.UnpaidDunningAmount <= 0m)
            .SelectMany(d => d.OverduePayments.Select(p => new { p.SalesInvoiceId, d.PostingDate }))
            .GroupBy(x => x.SalesInvoiceId)
            .ToDictionary(g => g.Key, g => g.Max(x => x.PostingDate));

        // Group by customer
        var byCustomer = eligibleInvoices.GroupBy(si => si.CustomerId);
        var created = 0;

        foreach (var group in byCustomer)
        {
            try
            {
            var customerId = group.Key;

            // Determine dunning level: highest existing submitted/resolved dunning level for this customer + 1
            var existingLevel = companyDunnings
                .Where(d => d.CustomerId == customerId
                    && d.Status is DocumentStatus.Submitted or DocumentStatus.Posted or DocumentStatus.Completed)
                .Select(d => d.DunningLevel)
                .OrderByDescending(l => l)
                .FirstOrDefault();

            var nextLevel = existingLevel + 1;

            // Create dunning
            var dunning = new Dunning(
                _guidGenerator.Create(),
                args.CompanyId,
                customerId,
                today,
                nextLevel,
                args.TenantId);

            var totalBaseOutstanding = 0m;
            foreach (var invoice in group)
            {
                var defaultOverdueDays = Math.Max(0, (int)(today - invoice.DueDate!.Value.Date).TotalDays);
                paidDunningDateByInvoice.TryGetValue(invoice.Id, out var lastPaidDate);
                var overdueDays = DunningManager.CalculateInterestDays(
                    today,
                    defaultOverdueDays,
                    lastPaidDate == default ? null : lastPaidDate);
                var baseOutstanding = invoice.OutstandingAmount * (invoice.ExchangeRate > 0 ? invoice.ExchangeRate : 1m);
                totalBaseOutstanding += baseOutstanding;
                dunning.AddOverduePayment(invoice.Id, baseOutstanding, invoice.DueDate.Value, overdueDays);
            }

            // Calculate fee and interest based on level
            dunning.DunningFee = nextLevel * args.FeePerLevel;
            dunning.InterestAmount = totalBaseOutstanding * args.InterestRatePerLevel * nextLevel / 100m;

            await _dunningRepository.InsertAsync(dunning);
            created++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AutoDunningJob: Failed to create dunning for customer {CustomerId}, skipping", group.Key);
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
    public DateTime AsOfDate { get; set; } = DateTime.UtcNow;

    /// <summary>Fee per dunning level (e.g., RM 50 per level).</summary>
    public decimal FeePerLevel { get; set; } = 50m;

    /// <summary>Interest rate % per level (e.g., 1.5% per level applied to outstanding).</summary>
    public decimal InterestRatePerLevel { get; set; } = 1.5m;
}
