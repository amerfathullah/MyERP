using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Identity;
using Volo.Abp.Uow;

namespace MyERP.EInvoice.BackgroundJobs;

/// <summary>
/// Background job that monitors unconsolidated B2C sales invoices for the previous month
/// and dispatches urgent reminder alerts within the 7-day monthly LHDN consolidation window.
/// Per Malaysia LHDN MyInvois e-Invoice compliance: B2C consolidation must be submitted by the 7th of each month.
/// </summary>
public class LhdnConsolidationReminderJob : AsyncBackgroundJob<LhdnConsolidationReminderJobArgs>, ITransientDependency
{
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<EInvoiceConsolidation, Guid> _consolidationRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<IdentityUser, Guid> _userRepository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IEmailSender _emailSender;
    private readonly ILogger<LhdnConsolidationReminderJob> _logger;

    public LhdnConsolidationReminderJob(
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IRepository<EInvoiceConsolidation, Guid> consolidationRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<IdentityUser, Guid> userRepository,
        IRepository<Customer, Guid> customerRepository,
        IEmailSender emailSender,
        ILogger<LhdnConsolidationReminderJob> logger)
    {
        _invoiceRepository = invoiceRepository;
        _consolidationRepository = consolidationRepository;
        _companyRepository = companyRepository;
        _userRepository = userRepository;
        _customerRepository = customerRepository;
        _emailSender = emailSender;
        _logger = logger;
    }

    [UnitOfWork]
    public override async Task ExecuteAsync(LhdnConsolidationReminderJobArgs args)
    {
        var asOfDate = args.AsOfDate ?? DateTime.UtcNow.Date;

        // Only active during the first 7 days of the month (LHDN monthly consolidation window)
        if (asOfDate.Day > 7)
            return;

        var currentMonthStart = new DateTime(asOfDate.Year, asOfDate.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var prevMonthStart = currentMonthStart.AddMonths(-1);

        _logger.LogInformation("LhdnConsolidationReminderJob: Checking unconsolidated B2C invoices for company {CompanyId} for {Period}",
            args.CompanyId, prevMonthStart.ToString("MMMM yyyy"));

        var company = await _companyRepository.FindAsync(args.CompanyId);
        if (company == null || !company.EnableLhdnInvoice) return;

        var invQuery = await _invoiceRepository.GetQueryableAsync();
        var candidateInvoices = invQuery
            .Where(i => i.CompanyId == args.CompanyId &&
                        (i.Status == DocumentStatus.Submitted || i.Status == DocumentStatus.Posted) &&
                        // Exclude returns/credit notes, debit notes, and already-consolidated parent/child invoices
                        // (per LHDN consolidation rules and EInvoiceConsolidationService).
                        !i.IsReturn &&
                        !i.IsDebitNote &&
                        !i.IsConsolidated &&
                        !i.IsEInvoiceOnly &&
                        !i.ConsolidatedSalesInvoiceId.HasValue &&
                        // Already submitted individually or awaiting LHDN validation — nothing left to consolidate.
                        i.EInvoiceStatus != EInvoiceStatus.Valid &&
                        i.EInvoiceStatus != EInvoiceStatus.Pending &&
                        i.IssueDate >= prevMonthStart &&
                        i.IssueDate < currentMonthStart)
            .ToList();

        // B2C only — the same "no real buyer TIN" rule GetConsolidationCandidatesAsync and
        // ConsolidateInvoicesAsync use. A B2B invoice belongs in this job's target set as much
        // as it belongs in an anonymous consolidated submission: not at all.
        var candidateCustomerIds = candidateInvoices.Select(i => i.CustomerId).Distinct().ToList();
        var candidateCustomerTins = (await _customerRepository.GetQueryableAsync())
            .Where(c => candidateCustomerIds.Contains(c.Id))
            .ToDictionary(c => c.Id, c => c.Tin);
        var b2cInvoices = candidateInvoices
            .Where(i => !EInvoiceConsolidationService.IsRealB2BTin(i.BuyerTin)
                     && (!candidateCustomerTins.TryGetValue(i.CustomerId, out var tin) || !EInvoiceConsolidationService.IsRealB2BTin(tin)))
            .ToList();

        if (!b2cInvoices.Any())
            return;

        var consQuery = await _consolidationRepository.GetQueryableAsync();
        var companyConsolidations = consQuery
            .Where(c => c.CompanyId == args.CompanyId)
            .ToList();

        var consolidatedIds = new System.Collections.Generic.HashSet<Guid>();
        if (companyConsolidations.Count > 0)
        {
            var parentIds = companyConsolidations.Select(c => c.ConsolidatedInvoiceId).Distinct().ToList();
            var allInvQuery = await _invoiceRepository.GetQueryableAsync();
            var parents = allInvQuery
                .Where(p => parentIds.Contains(p.Id))
                .ToDictionary(p => p.Id);

            // Only treat invoices linked to an active (non-cancelled) consolidated parent as consolidated,
            // matching EInvoiceConsolidationService and GetConsolidationCandidatesAsync.
            foreach (var c in companyConsolidations)
            {
                if (!parents.TryGetValue(c.ConsolidatedInvoiceId, out var parent)
                    || (parent.Status != DocumentStatus.Cancelled
                        && parent.EInvoiceStatus != EInvoiceStatus.Cancelled))
                {
                    consolidatedIds.Add(c.OriginalInvoiceId);
                }
            }
        }

        var unconsolidated = b2cInvoices
            .Where(i => !consolidatedIds.Contains(i.Id))
            .ToList();

        if (!unconsolidated.Any())
        {
            _logger.LogInformation("LhdnConsolidationReminderJob: All B2C invoices for {Period} are consolidated.",
                prevMonthStart.ToString("MMMM yyyy"));
            return;
        }

        var totalAmount = unconsolidated.Sum(i => i.GrandTotal * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));
        var daysRemaining = 7 - asOfDate.Day;

        var usersQuery = await _userRepository.GetQueryableAsync();
        var financeUsers = usersQuery
            .Where(u => u.Email != null && u.Email.Length > 0 && u.IsActive)
            .Take(5)
            .ToList();

        var subject = $"[ACTION REQUIRED - {daysRemaining} DAYS LEFT] LHDN Monthly B2C Consolidation Reminder ({company.Name})";
        var body = $@"<h3>LHDN Monthly Consolidated e-Invoice Reminder</h3>
<p><strong>Company:</strong> {company.Name}</p>
<p><strong>Target Period:</strong> {prevMonthStart:MMMM yyyy}</p>
<p><strong>Unconsolidated B2C Invoices:</strong> {unconsolidated.Count}</p>
<p><strong>Total Unconsolidated Amount:</strong> MYR {totalAmount:N2}</p>
<p><strong>Deadline:</strong> {asOfDate.AddDays(daysRemaining):yyyy-MM-07} (<strong>{daysRemaining} day(s) remaining</strong>)</p>
<hr/>
<p><em>Under LHDN guidelines, all B2C retail transactions must be consolidated and submitted via MyInvois within 7 days from the end of each calendar month.</em></p>";

        foreach (var user in financeUsers)
        {
            try
            {
                await _emailSender.SendAsync(user.Email, subject, body, isBodyHtml: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LhdnConsolidationReminderJob: Failed to send reminder email to {Email}", user.Email);
            }
        }

        _logger.LogInformation("LhdnConsolidationReminderJob: Sent LHDN consolidation reminder for {Count} invoices (MYR {Amount:N2}) for company {CompanyId}",
            unconsolidated.Count, totalAmount, args.CompanyId);
    }
}

public class LhdnConsolidationReminderJobArgs
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime? AsOfDate { get; set; }
}
