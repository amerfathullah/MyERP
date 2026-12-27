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
/// Dunning Manager — levels, interest, and resolution of dunning notices.
/// 
/// Per ERPNext dunning.py:
/// - Level: one more than the notices already sent for the same installment
/// - Interest formula: rate / 100 / 365 × overdue_days × outstanding (per invoice)
/// - Fee: flat amount per dunning level (from Dunning Type configuration)
/// - Auto-resolve: when ALL linked invoices are fully paid, dunning auto-resolves
/// </summary>
public class DunningManager : DomainService
{
    private readonly IRepository<Dunning, Guid> _dunningRepository;

    public DunningManager(IRepository<Dunning, Guid> dunningRepository)
    {
        _dunningRepository = dunningRepository;
    }

    /// <summary>
    /// Sets the levels of a notice from the notices already sent for the same payments
    /// (dunning.py: set_dunning_level). Resolved notices count, cancelled and draft ones do not.
    /// </summary>
    public async Task ApplyLevelsAsync(Dunning dunning)
    {
        if (!dunning.OverduePayments.Any())
            return;

        var invoiceIds = dunning.OverduePayments.Select(p => p.SalesInvoiceId).Distinct().ToList();
        var query = await _dunningRepository.GetQueryableAsync();
        var earlier = query
            .Where(d => d.CompanyId == dunning.CompanyId
                     && d.Id != dunning.Id
                     && (d.Status == DocumentStatus.Submitted || d.Status == DocumentStatus.Posted)
                     && d.OverduePayments.Any(p => invoiceIds.Contains(p.SalesInvoiceId)))
            .ToList();
        dunning.ApplyLevels(row => CountEarlierNotices(earlier, row.SalesInvoiceId, row.PaymentScheduleId));
    }

    /// <summary>
    /// Counts notices sent for a payment. A notice for the whole invoice also covers its installments.
    /// </summary>
    public static int CountEarlierNotices(IEnumerable<Dunning> earlier, Guid salesInvoiceId, Guid? paymentScheduleId)
        => earlier.Count(d => d.OverduePayments.Any(p => p.SalesInvoiceId == salesInvoiceId
            && (p.PaymentScheduleId == paymentScheduleId || p.PaymentScheduleId == null)));

    /// <summary>Last paid notice date of a payment, falling back to a notice for the whole invoice.</summary>
    public static DateTime? FindPaidDunningDate(
        IReadOnlyDictionary<(Guid SalesInvoiceId, Guid? PaymentScheduleId), DateTime> paidDates,
        Guid salesInvoiceId,
        Guid? paymentScheduleId)
    {
        if (paidDates.TryGetValue((salesInvoiceId, paymentScheduleId), out var date))
            return date;
        return paidDates.TryGetValue((salesInvoiceId, null), out date) ? date : null;
    }

    /// <summary>
    /// Whether any payment on the notice is still owed, going by live invoice and installment balances.
    /// </summary>
    public static bool HasUnpaidOverduePayments(
        Dunning dunning,
        IReadOnlyDictionary<Guid, SalesInvoice> invoices,
        IReadOnlyDictionary<Guid, IReadOnlyList<PaymentScheduleEntry>> schedulesByInvoice)
    {
        foreach (var row in dunning.OverduePayments)
        {
            if (!invoices.TryGetValue(row.SalesInvoiceId, out var invoice)
                || invoice.Status == DocumentStatus.Draft
                || invoice.Status == DocumentStatus.Cancelled)
                continue;

            var schedules = schedulesByInvoice.TryGetValue(invoice.Id, out var list)
                ? list
                : Array.Empty<PaymentScheduleEntry>();
            if (GetCurrentOverdueOutstanding(row, invoice, schedules, dunning.Currency) > 0m)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Finds a paid later notice that covers every payment and at least the charges of <paramref name="dunning"/>
    /// (dunning.py: get_settled_successor).
    /// </summary>
    public static Dunning? FindSettledSuccessor(
        Dunning dunning,
        IEnumerable<Dunning> customerDunnings,
        Func<Dunning, bool> hasUnpaidOverduePayments)
    {
        var later = customerDunnings
            .Where(d => d.Id != dunning.Id
                     && d.CustomerId == dunning.CustomerId
                     && d.CompanyId == dunning.CompanyId
                     && string.Equals(d.Currency, dunning.Currency, StringComparison.OrdinalIgnoreCase)
                     && (d.PostingDate.Date > dunning.PostingDate.Date
                         || (d.PostingDate.Date == dunning.PostingDate.Date && d.CreationTime > dunning.CreationTime)))
            .OrderBy(d => d.CreationTime)
            .ToList();
        if (later.Count == 0)
            return null;

        var successorId = Dunning.FindSettledSuccessorDunning(
            dunning.Id,
            dunning.PostingDate,
            dunning.DunningAmount,
            PaymentKeys(dunning),
            later.Select(d => new DunningSuccessorCandidate(
                d.Id,
                d.Id.ToString(),
                d.PostingDate,
                d.DunningAmount,
                IsSubmitted: d.Status is DocumentStatus.Submitted or DocumentStatus.Posted,
                IsSettled: Math.Round(d.UnpaidDunningAmount, 2) <= 0m && !hasUnpaidOverduePayments(d),
                PaymentKeys(d))));
        return successorId == null ? null : later.First(d => d.Id.ToString() == successorId);

        static HashSet<Guid> PaymentKeys(Dunning d)
            => d.OverduePayments.Select(p => p.PaymentScheduleId ?? p.SalesInvoiceId).ToHashSet();
    }

    /// <summary>
    /// Brings the status of <paramref name="toRefresh"/> in line with what is still owed.
    /// Notices are taken latest first, so a notice settled in this run can supersede earlier ones.
    /// </summary>
    /// <returns>Notices whose status or successor changed.</returns>
    public static List<Dunning> RefreshResolutions(
        IEnumerable<Dunning> toRefresh,
        IReadOnlyCollection<Dunning> customerDunnings,
        Func<Dunning, bool> hasUnpaidOverduePayments,
        Func<Dunning, bool> respectManualResolution)
    {
        var changed = new List<Dunning>();
        foreach (var dunning in toRefresh.OrderByDescending(d => d.PostingDate).ThenByDescending(d => d.CreationTime))
        {
            var successor = FindSettledSuccessor(dunning, customerDunnings, hasUnpaidOverduePayments);
            if (dunning.RefreshResolution(
                    hasUnpaidOverduePayments(dunning), successor?.Id, respectManualResolution(dunning)))
                changed.Add(dunning);
        }

        return changed;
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

        foreach (var (key, date) in GetPaidDunningDates(earlierDunnings))
        {
            if (invoiceIdSet.Contains(key.SalesInvoiceId))
                result[key] = date;
        }

        return result;
    }

    /// <summary>
    /// Latest notice date per payment whose charges were paid in full. Interest up to that date is collected
    /// already (dunning.py: get_paid_dunning_dates).
    /// </summary>
    public static Dictionary<(Guid SalesInvoiceId, Guid? PaymentScheduleId), DateTime> GetPaidDunningDates(
        IEnumerable<Dunning> submittedDunnings)
    {
        var result = new Dictionary<(Guid SalesInvoiceId, Guid? PaymentScheduleId), DateTime>();
        var paid = submittedDunnings
            .Where(d => d.InterestAmount > 0m
                && Math.Round(d.PaidDunningAmount, 2) >= Math.Round(d.DunningAmount, 2))
            .OrderByDescending(d => d.PostingDate)
            .ThenByDescending(d => d.CreationTime);
        foreach (var dunning in paid)
        foreach (var row in dunning.OverduePayments)
            result.TryAdd((row.SalesInvoiceId, row.PaymentScheduleId), dunning.PostingDate);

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
        return dunning.Status == DocumentStatus.Submitted
            && !HasUnpaidOverduePayments(dunning, invoices, schedulesByInvoice);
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
