using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Dunning Manager — enforces level sequencing, interest calculation, and auto-resolution.
/// 
/// Per ERPNext dunning.py:
/// - Level sequencing: must have Level N before Level N+1 (determined by counting existing submitted dunnings)
/// - Interest formula: rate / 100 / 365 × overdue_days × outstanding (per invoice)
/// - Fee: flat amount per dunning level (from Dunning Type configuration)
/// - Auto-resolve: when ALL linked invoices are fully paid, dunning auto-resolves
/// 
/// Per DO-NOT: "Skip dunning level sequencing (must have Level N before Level N+1)"
/// </summary>
public class DunningManager : DomainService
{
    private readonly IRepository<Dunning, Guid> _dunningRepository;

    public DunningManager(IRepository<Dunning, Guid> dunningRepository)
    {
        _dunningRepository = dunningRepository;
    }

    /// <summary>
    /// Determines the correct dunning level for a new dunning based on existing submitted dunnings for the customer.
    /// Per ERPNext set_dunning_level: count of existing submitted dunnings for the customer + 1.
    /// </summary>
    public async Task<int> DetermineDunningLevelAsync(Guid customerId, Guid companyId, Guid? tenantId)
    {
        var query = await _dunningRepository.GetQueryableAsync();
        var existingCount = query
            .Count(d => d.CustomerId == customerId
                     && d.CompanyId == companyId
                     && d.Status == DocumentStatus.Submitted);

        return existingCount + 1;
    }

    /// <summary>
    /// Validates that level sequencing is respected.
    /// Level N requires at least (N-1) submitted dunnings for the customer to exist.
    /// Level 1 is always allowed.
    /// </summary>
    public async Task ValidateLevelSequencingAsync(Guid customerId, Guid companyId, int proposedLevel, Guid? tenantId)
    {
        if (proposedLevel <= 1) return;

        var query = await _dunningRepository.GetQueryableAsync();
        var existingSubmittedCount = query
            .Count(d => d.CustomerId == customerId
                     && d.CompanyId == companyId
                     && d.Status == DocumentStatus.Submitted);

        if (existingSubmittedCount < proposedLevel - 1)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", $"Dunning Level {proposedLevel} requires Level {proposedLevel - 1} to exist first")
                .WithData("currentMaxLevel", existingSubmittedCount)
                .WithData("proposedLevel", proposedLevel);
        }
    }

    /// <summary>
    /// Calculates interest amount for a set of overdue invoices.
    /// Per ERPNext: interest = rate / 100 / 365 × overdue_days × outstanding_amount (per invoice).
    /// </summary>
    public static decimal CalculateInterest(
        decimal interestRatePerAnnum,
        IReadOnlyList<(decimal outstanding, int overdueDays)> overdueInvoices)
    {
        if (interestRatePerAnnum <= 0 || !overdueInvoices.Any())
            return 0;

        var dailyRate = interestRatePerAnnum / 100m / 365m;
        return overdueInvoices.Sum(inv => dailyRate * inv.overdueDays * inv.outstanding);
    }

    /// <summary>
    /// Returns the latest paid dunning posting date per (SalesInvoiceId, PaymentScheduleId) so subsequent
    /// dunnings charge interest only for days elapsed after the last paid dunning (ERPNext PR #71704 / commit 9327070cec).
    /// </summary>
    public async Task<Dictionary<(Guid SalesInvoiceId, Guid? PaymentScheduleId), DateTime>> GetPaidDunningDatesAsync(
        IEnumerable<Guid> salesInvoiceIds,
        Guid companyId,
        Guid? excludeDunningId = null)
    {
        var invoiceIdSet = salesInvoiceIds.Distinct().ToHashSet();
        var result = new Dictionary<(Guid SalesInvoiceId, Guid? PaymentScheduleId), DateTime>();
        if (invoiceIdSet.Count == 0)
            return result;

        var detailsQuery = await _dunningRepository.WithDetailsAsync(d => d.OverduePayments);
        var query = detailsQuery != null && detailsQuery.Any()
            ? detailsQuery
            : await _dunningRepository.GetQueryableAsync();

        var earlierDunnings = query
            .Where(d => d.CompanyId == companyId
                     && (d.Status == DocumentStatus.Submitted || d.Status == DocumentStatus.Posted)
                     && d.InterestAmount > 0
                     && (!excludeDunningId.HasValue || d.Id != excludeDunningId.Value))
            .OrderByDescending(d => d.PostingDate)
            .ThenByDescending(d => d.CreationTime)
            .ToList();

        foreach (var dunning in earlierDunnings)
        {
            if (Math.Round(dunning.PaidDunningAmount, 2) < Math.Round(dunning.DunningAmount, 2))
                continue;

            foreach (var row in dunning.OverduePayments)
            {
                if (!invoiceIdSet.Contains(row.SalesInvoiceId))
                    continue;

                var key = (row.SalesInvoiceId, row.PaymentScheduleId);
                if (!result.ContainsKey(key))
                {
                    result[key] = dunning.PostingDate;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Computes chargeable interest days from the later of due date or the last paid dunning posting date
    /// (ERPNext PR #71704 / commit 9327070cec).
    /// </summary>
    public static int CalculateInterestDays(DateTime postingDate, int defaultOverdueDays, DateTime? lastPaidDunningDate)
    {
        if (!lastPaidDunningDate.HasValue)
            return Math.Max(0, defaultOverdueDays);

        return Math.Max(0, (postingDate.Date - lastPaidDunningDate.Value.Date).Days);
    }

    /// <summary>
    /// Checks if all linked invoices are fully paid (outstanding = 0).
    /// If so, the dunning should be auto-resolved.
    /// Per ERPNext update_linked_dunnings: multi-invoice resolution check.
    /// </summary>
    public static bool ShouldAutoResolve(Dunning dunning)
    {
        if (dunning.Status != DocumentStatus.Submitted) return false;
        return dunning.OverduePayments.All(p => p.OutstandingAmount <= 0);
    }

    /// <summary>
    /// Evaluates whether a submitted Dunning should resolve based on live invoice and
    /// payment-schedule outstanding balances (settling unallocated invoice-level payments
    /// oldest-due-first) per ERPNext PR #71703 (<c>update_linked_dunnings</c> via
    /// <c>get_unpaid_overdue_payments</c>).
    /// </summary>
    public static bool ShouldAutoResolveFromLiveInvoices(
        Dunning dunning,
        IReadOnlyDictionary<Guid, SalesInvoice> invoices,
        IReadOnlyDictionary<Guid, IReadOnlyList<PaymentScheduleEntry>> schedulesByInvoice,
        string defaultPartyAccountCurrency,
        IReadOnlyDictionary<Guid, string?>? accountCurrencies = null)
    {
        if (dunning.Status != DocumentStatus.Submitted)
            return false;

        foreach (var row in dunning.OverduePayments)
        {
            if (!invoices.TryGetValue(row.SalesInvoiceId, out var si))
                continue;
            if (si.Status == DocumentStatus.Draft || si.Status == DocumentStatus.Cancelled)
                continue;

            var partyAccountCurrency = (accountCurrencies != null
                    && si.DebitToAccountId != Guid.Empty
                    && accountCurrencies.TryGetValue(si.DebitToAccountId, out var accCurr)
                    && !string.IsNullOrWhiteSpace(accCurr))
                ? accCurr!
                : defaultPartyAccountCurrency;

            var invSchedules = schedulesByInvoice.TryGetValue(si.Id, out var list)
                ? list
                : Array.Empty<PaymentScheduleEntry>();

            var currentOutstanding = GetCurrentOverdueOutstanding(
                row, si, invSchedules, partyAccountCurrency, inAccountCurrency: false);
            if (currentOutstanding > 0m)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Computes per-schedule remaining outstanding after deducting unallocated invoice-level payments
    /// oldest-due-first, optionally converted into the receivable account currency.
    /// Per ERPNext commits 7ca8bc3290 &amp; 8a09633536, and PR #64509 / commit 6838a4c395 (inAccountCurrency deducts unallocated payments in account currency).
    /// </summary>
    public static Dictionary<Guid, decimal> GetPaymentScheduleOutstanding(
        SalesInvoice invoice,
        IReadOnlyList<PaymentScheduleEntry> schedules,
        string partyAccountCurrency,
        bool inAccountCurrency = false)
    {
        if (schedules.Count == 0)
            return new Dictionary<Guid, decimal>();

        var isCrossCurrencyAccount = !string.IsNullOrWhiteSpace(partyAccountCurrency)
            && !string.Equals(invoice.CurrencyCode, partyAccountCurrency, StringComparison.OrdinalIgnoreCase);
        var rate = (inAccountCurrency && isCrossCurrencyAccount && invoice.ExchangeRate > 0)
            ? invoice.ExchangeRate
            : 1m;

        // When inAccountCurrency is requested for a cross-currency account, convert each schedule to account currency first (PR #64509 / commit 6838a4c395)
        var result = schedules.ToDictionary(
            s => s.Id,
            s => inAccountCurrency && isCrossCurrencyAccount ? Math.Round(s.Outstanding * rate, 2) : s.Outstanding);

        var invoiceOutstanding = inAccountCurrency && isCrossCurrencyAccount
            ? Math.Round(invoice.OutstandingAmount * rate, 2)
            : invoice.OutstandingAmount;

        var unallocated = Math.Max(0m, result.Values.Sum() - invoiceOutstanding);
        if (unallocated > 0m)
        {
            foreach (var row in schedules.OrderBy(s => s.DueDate.Date).ThenBy(s => s.CreationTime))
            {
                var paid = Math.Min(result[row.Id], unallocated);
                unallocated -= paid;
                result[row.Id] -= paid;
            }
        }

        return result;
    }

    /// <summary>
    /// Computes the live unpaid outstanding for a single Dunning overdue payment row,
    /// in transaction currency or receivable-account currency (ERPNext commits 7ca8bc3290 &amp; 8a09633536).
    /// </summary>
    public static decimal GetCurrentOverdueOutstanding(
        DunningOverduePayment overduePayment,
        SalesInvoice invoice,
        IReadOnlyList<PaymentScheduleEntry> invoiceSchedules,
        string partyAccountCurrency,
        bool inAccountCurrency = false)
    {
        if (invoice.OutstandingAmount <= 0m)
            return 0m;

        var isCrossCurrencyAccount = !string.IsNullOrWhiteSpace(partyAccountCurrency)
            && !string.Equals(invoice.CurrencyCode, partyAccountCurrency, StringComparison.OrdinalIgnoreCase);
        var rate = invoice.ExchangeRate > 0 ? invoice.ExchangeRate : 1m;

        var outstanding = overduePayment.OutstandingAmount;
        if (inAccountCurrency && isCrossCurrencyAccount)
        {
            outstanding = Math.Round(outstanding * rate, 2);
        }

        if (overduePayment.PaymentScheduleId.HasValue)
        {
            var scheduleMap = GetPaymentScheduleOutstanding(invoice, invoiceSchedules, partyAccountCurrency, inAccountCurrency);
            var schedOutstanding = scheduleMap.GetValueOrDefault(overduePayment.PaymentScheduleId.Value, 0m);
            outstanding = Math.Min(outstanding, schedOutstanding);
        }

        if (outstanding <= 0m)
            return 0m;

        var liveInvoiceOutstanding = (inAccountCurrency && isCrossCurrencyAccount)
            ? Math.Round(invoice.OutstandingAmount * rate, 2)
            : invoice.OutstandingAmount;

        outstanding = Math.Min(outstanding, liveInvoiceOutstanding);
        return Math.Max(0m, outstanding);
    }

    private static readonly string[] DisallowedTemplateTokens =
    {
        "__class__",
        "__mro__",
        "__subclasses__",
        "__globals__",
        "__builtins__",
        "__import__",
        "frappe."
    };

    /// <summary>
    /// Validates that a Dunning Letter template body/closing does not reference unsafe sandbox-escape
    /// attributes or global runtime objects per ERPNext PR #69917 (<c>dunning_letter_text.py: render_letter_text</c>).
    /// </summary>
    public static void ValidateDunningLetterTemplateSafe(string? templateText)
    {
        if (string.IsNullOrWhiteSpace(templateText))
            return;

        foreach (var token in DisallowedTemplateTokens)
        {
            if (templateText.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("token", token)
                    .WithData("detail", $"Unsafe template expression '{token}' is not permitted in Dunning Letter Text.");
            }
        }
    }
}
