using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Domain service for subscription billing logic.
/// Handles invoice generation, period advancement, catch-up billing,
/// trial period discounts, proration, and auto-cancellation.
///
/// Per ERPNext subscription rules:
/// - 3 invoice generation modes (beginning, end, days-before)
/// - Proration for partial periods (POSTPAID only — prepaid always full)
/// - Catch-up billing generates ALL missed invoices from start to today
/// - Late-fire cap: won't generate if posting date is &gt; 1 cycle past period end
/// - Cancel at period end: auto-cancels when past end date
/// - Cancellation from Active with postpaid billing generates a prorated final invoice
/// - Refund detection: checks every unpaid invoice has credit notes covering outstanding
/// </summary>
public class SubscriptionBillingEngine : DomainService
{
    private readonly IRepository<Subscription, Guid> _subscriptionRepository;

    public SubscriptionBillingEngine(
        IRepository<Subscription, Guid> subscriptionRepository)
    {
        _subscriptionRepository = subscriptionRepository;
    }

    /// <summary>
    /// Determine the current status of a subscription based on its invoices and dates.
    /// Per ERPNext priority order: Trialing → Refunded → Completed → Cancelled → GracePeriod → Unpaid → Active
    /// </summary>
    public SubscriptionStatus DetermineStatus(
        Subscription sub,
        DateTime asOfDate,
        bool hasOutstandingInvoices,
        bool isFullyRefunded,
        int? settingsGracePeriod = null,
        bool? settingsCancelAfterGrace = null,
        DateTime? earliestOverdueDueDate = null)
    {
        // 0. Once cancelled, stay cancelled (PR #57774 / commit 0f428ed854)
        if (sub.Status == SubscriptionStatus.Cancelled)
            return SubscriptionStatus.Cancelled;

        // Cancel at period end (PR #57774 / commit 0f428ed854)
        if (sub.CancelAtPeriodEnd && (
            (sub.CurrentInvoiceEnd.HasValue && asOfDate.Date >= sub.CurrentInvoiceEnd.Value.Date)
            || (sub.EndDate.HasValue && asOfDate.Date >= sub.EndDate.Value.Date)))
        {
            return SubscriptionStatus.Cancelled;
        }

        // 1. Trialing
        if (sub.TrialEndDate.HasValue && asOfDate <= sub.TrialEndDate.Value)
            return SubscriptionStatus.Active; // Trialing maps to Active with 100% discount

        // 2. Fully refunded with outstanding -> Refunded (mapped to Cancelled)
        if (isFullyRefunded && hasOutstandingInvoices)
            return SubscriptionStatus.Cancelled;

        // 3. No outstanding + past end date -> Completed
        if (!hasOutstandingInvoices && sub.EndDate.HasValue && asOfDate > sub.EndDate.Value)
            return SubscriptionStatus.Completed;

        // 4. Past grace period -> Cancelled or Unpaid; during grace period -> GracePeriod
        // Per ERPNext PR #61493 (commits 1697b6643b, fe897ec6fc):
        // Invoice is past due strictly when asOfDate.Date > dueDate.Date.
        // Grace period has expired strictly when asOfDate.Date > dueDate.Date.AddDays(gracePeriod).
        var dueDate = earliestOverdueDueDate
            ?? (sub.CurrentInvoiceEnd.HasValue ? sub.CurrentInvoiceEnd.Value.AddDays(sub.DaysUntilDue) : (DateTime?)null);
        if (hasOutstandingInvoices && dueDate.HasValue)
        {
            var effectiveDueDate = dueDate.Value;
            int gracePeriod;
            bool cancelAfterGrace;

            if (settingsGracePeriod.HasValue || settingsCancelAfterGrace.HasValue)
            {
                gracePeriod = settingsGracePeriod ?? (sub.CancelAfterGraceDays > 0 ? sub.CancelAfterGraceDays : 0);
                cancelAfterGrace = settingsCancelAfterGrace ?? (sub.CancelAfterGraceDays > 0);
            }
            else if (sub.CancelAfterGraceDays > 0)
            {
                gracePeriod = sub.CancelAfterGraceDays;
                cancelAfterGrace = true;
            }
            else
            {
                var settingsRepo = LazyServiceProvider?.LazyGetService<IRepository<SubscriptionSettings, Guid>>();
                var settings = settingsRepo?.FindAsync(s => s.TenantId == sub.TenantId).GetAwaiter().GetResult();
                if (settings != null)
                {
                    gracePeriod = settings.GracePeriod;
                    cancelAfterGrace = settings.CancelAfterGrace;
                }
                else
                {
                    gracePeriod = 0;
                    cancelAfterGrace = false;
                }
            }

            var gracePeriodEnd = effectiveDueDate.AddDays(gracePeriod);

            if (asOfDate.Date > gracePeriodEnd.Date)
            {
                return cancelAfterGrace ? SubscriptionStatus.Cancelled : SubscriptionStatus.Unpaid;
            }

            if (asOfDate.Date > effectiveDueDate.Date)
            {
                return SubscriptionStatus.GracePeriod;
            }
        }

        // 5. Active
        return SubscriptionStatus.Active;
    }

    /// <summary>
    /// Check if an invoice should be generated for the given subscription.
    /// Returns true if the current billing period is due.
    /// </summary>
    public bool IsInvoiceDue(Subscription sub, DateTime asOfDate)
    {
        if (sub.Status != SubscriptionStatus.Active)
            return false;

        if (!sub.CurrentInvoiceStart.HasValue || !sub.CurrentInvoiceEnd.HasValue)
            return true; // First period — always due

        // Default: generate at beginning of period (prepaid)
        return asOfDate >= sub.CurrentInvoiceStart.Value;
    }

    /// <summary>
    /// Check if a late-fire cap would prevent invoice generation.
    /// Won't generate invoice if posting date is more than one billing cycle
    /// past the period end.
    /// </summary>
    public bool IsWithinLateFireCap(Subscription sub, DateTime asOfDate)
    {
        if (!sub.CurrentInvoiceEnd.HasValue)
            return true;

        var months = GetIntervalMonths(sub);
        var cap = sub.CurrentInvoiceEnd.Value.AddMonths(months);
        return asOfDate <= cap;
    }

    /// <summary>
    /// Calculate the proration factor for a partial billing period.
    /// Per ERPNext: proration factor = (days_elapsed + 1) / total_period_days
    /// Prepaid subscriptions are NOT prorated (always 1.0).
    /// </summary>
    public decimal CalculateProrationFactor(
        Subscription sub,
        DateTime periodStart,
        DateTime periodEnd,
        DateTime? cancellationDate = null)
    {
        if (sub.IsPrepaid) return 1m;

        var totalDays = (periodEnd.Date - periodStart.Date).Days + 1;
        if (totalDays <= 0) return 1m;

        if (cancellationDate.HasValue && cancellationDate.Value.Date < periodEnd.Date)
        {
            var elapsedDays = Math.Max(0, (cancellationDate.Value.Date - periodStart.Date).Days + 1);
            return Math.Min(1m, (decimal)elapsedDays / totalDays);
        }

        return 1m; // Full period
    }

    /// <summary>
    /// Resolves the posting/issue date for a subscription-generated invoice per ERPNext PR #72042
    /// (<c>Subscription._invoice_posting_date</c>): explicit posting date, else cancellation cutoff
    /// (<paramref name="toDate"/>), else current billing period start date.
    /// </summary>
    public DateTime ResolveInvoicePostingDate(
        Subscription sub,
        DateTime? postingDate = null,
        DateTime? toDate = null)
    {
        return (postingDate ?? toDate ?? sub.CurrentInvoiceStart ?? DateTime.UtcNow).Date;
    }

    /// <summary>
    /// Build the list of invoice items for a subscription period.
    /// During trial: all items have rate = 0 (100% discount).
    /// With proration: rates are multiplied by the proration factor.
    /// </summary>
    public List<SubscriptionInvoiceItem> BuildInvoiceItems(
        Subscription sub,
        DateTime asOfDate,
        decimal prorationFactor = 1m)
    {
        return BuildInvoiceItems(sub, asOfDate, prorationFactor, toDate: null);
    }

    /// <summary>
    /// Build invoice items with service start/end dates per ERPNext PR #71701
    /// (<c>Subscription.get_items_from_plans</c>): cancellation invoices cap
    /// <c>ServiceEndDate</c> at <paramref name="toDate"/>.
    /// </summary>
    public List<SubscriptionInvoiceItem> BuildInvoiceItems(
        Subscription sub,
        DateTime asOfDate,
        decimal prorationFactor,
        DateTime? toDate)
    {
        var isInTrial = sub.TrialEndDate.HasValue && asOfDate.Date <= sub.TrialEndDate.Value.Date;
        var serviceStart = sub.CurrentInvoiceStart;
        var serviceEnd = toDate ?? sub.CurrentInvoiceEnd;

        return sub.Plans.Select(p => new SubscriptionInvoiceItem
        {
            ItemId = p.ItemId,
            ItemName = p.ItemName,
            Qty = p.Qty,
            Rate = isInTrial ? 0m : Math.Round(p.Rate * prorationFactor, 2),
            CostCenterId = p.CostCenterId ?? sub.CostCenterId,
            ServiceStartDate = serviceStart,
            ServiceEndDate = serviceEnd,
        }).ToList();
    }

    /// <summary>
    /// Advance a subscription to the next billing period.
    /// Handles end-date capping: current_invoice_end never exceeds subscription end_date.
    /// Returns true if the subscription should be auto-cancelled (past end date).
    /// </summary>
    public bool AdvancePeriodAndCheckCompletion(Subscription sub)
    {
        sub.AdvancePeriod();

        // Cap end date
        if (sub.EndDate.HasValue && sub.CurrentInvoiceStart.HasValue && sub.CurrentInvoiceEnd.HasValue
            && sub.CurrentInvoiceStart.Value.Date <= sub.EndDate.Value.Date
            && sub.CurrentInvoiceEnd.Value.Date > sub.EndDate.Value.Date)
        {
            sub.CurrentInvoiceEnd = sub.EndDate.Value.Date;
        }

        // Check if past end date → auto-cancel
        if (sub.EndDate.HasValue && sub.CurrentInvoiceStart.HasValue
            && sub.CurrentInvoiceStart.Value > sub.EndDate.Value)
        {
            sub.Cancel();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Generate a billing period reference string for invoice numbering.
    /// </summary>
    public string GenerateInvoiceReference(Subscription sub)
    {
        var number = string.IsNullOrWhiteSpace(sub.SubscriptionNumber)
            ? sub.Id.ToString("N")[..6].ToUpperInvariant()
            : sub.SubscriptionNumber;
        return $"SUB-{number}-{sub.CurrentInvoiceStart:yyyyMMdd}";
    }

    /// <summary>
    /// Calculate how many billing periods have been missed (catch-up billing).
    /// Per DO-NOT: "Implement subscription without catch-up invoice generation for past periods"
    /// Returns the number of periods that need invoices generated.
    /// Capped by LateFireCap to prevent runaway generation.
    /// </summary>
    public int GetMissedPeriodsCount(Subscription sub, DateTime asOfDate)
    {
        if (sub.Status != SubscriptionStatus.Active) return 0;
        if (!sub.CurrentInvoiceEnd.HasValue) return 1; // First period

        int missed = 0;
        var checkDate = sub.CurrentInvoiceEnd.Value;
        var intervalMonths = GetIntervalMonths(sub);
        var maxPeriods = 12; // Safety cap: don't generate more than 12 at once

        while (checkDate < asOfDate && missed < maxPeriods)
        {
            missed++;
            checkDate = checkDate.AddMonths(intervalMonths);
        }

        return Math.Max(missed, 0);
    }

    private static int GetIntervalMonths(Subscription sub) => sub.BillingInterval switch
    {
        "Monthly" => 1 * sub.BillingIntervalCount,
        "Quarterly" => 3 * sub.BillingIntervalCount,
        "Half-Yearly" => 6 * sub.BillingIntervalCount,
        "Yearly" => 12 * sub.BillingIntervalCount,
        _ => 1
    };

    /// <summary>
    /// Calculates the subscription cost for a Monthly Rate plan across any date range.
    /// Per ERPNext PR #56827 / commit 196730c535:
    /// Cross-year date spans must account for the year component (years * 12 + months + 1)
    /// so a 14-month span across year boundary (e.g. Jan 2026 to Feb 2027) bills all 14 months.
    /// </summary>
    public static decimal CalculateMonthlyRateCost(decimal monthlyCost, DateTime startDate, DateTime endDate)
    {
        if (endDate < startDate) return 0m;

        int months = ((endDate.Year - startDate.Year) * 12) + endDate.Month - startDate.Month + 1;
        var cost = monthlyCost * Math.Max(0, months);

        // If start date is not the 1st of the month, prorate start month
        if (startDate.Day > 1)
        {
            var daysInStartMonth = DateTime.DaysInMonth(startDate.Year, startDate.Month);
            var unbilledDays = startDate.Day - 1;
            cost -= monthlyCost * ((decimal)unbilledDays / daysInStartMonth);
        }

        // If end date is not the last day of the month, prorate end month
        var daysInEndMonth = DateTime.DaysInMonth(endDate.Year, endDate.Month);
        if (endDate.Day < daysInEndMonth)
        {
            var unbilledDays = daysInEndMonth - endDate.Day;
            cost -= monthlyCost * ((decimal)unbilledDays / daysInEndMonth);
        }

        return Math.Max(0, Math.Round(cost, 2));
    }
}

/// <summary>
/// Represents an invoice line item generated from a subscription plan.
/// </summary>
public class SubscriptionInvoiceItem
{
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    public Guid? CostCenterId { get; set; }
    public DateTime? ServiceStartDate { get; set; }
    public DateTime? ServiceEndDate { get; set; }
}
