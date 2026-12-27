using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Sales.Entities;

/// <summary>
/// Dunning — collections workflow for overdue invoices.
/// Level counts the notices already sent for the same installments, so it cannot skip.
/// Submitting books nothing: the payment entry credits the fee and interest to income when they are collected.
/// Uses payment_schedule.outstanding (not invoice.outstanding_amount) for multi-currency.
/// Maps to ERPNext accounts/doctype/dunning.
/// </summary>
public class Dunning : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }
    public Guid CustomerId { get; set; }
    public string? CustomerName { get; set; }

    public DateTime PostingDate { get; set; }
    public int DunningLevel { get; set; } = 1;

    /// <summary>Dunning Type this document was configured from (fee/interest/income account defaults).</summary>
    public Guid? DunningTypeId { get; set; }

    /// <summary>Total overdue amount across all linked invoices.</summary>
    public decimal TotalOutstanding { get; set; }

    /// <summary>Dunning fee charged (per dunning type configuration).</summary>
    public decimal DunningFee { get; set; }

    /// <summary>Interest on overdue amount.</summary>
    public decimal InterestAmount { get; set; }

    public decimal GrandTotal => TotalOutstanding + DunningFee + InterestAmount;

    /// <summary>Total dunning fee and interest charges (DunningFee + InterestAmount).</summary>
    public decimal DunningAmount => DunningFee + InterestAmount;

    /// <summary>Paid dunning fee and interest amount tracked from Payment Entry deductions.</summary>
    public decimal PaidDunningAmount { get; set; }

    /// <summary>Remaining uncollected dunning fee and interest amount (ERPNext PR #58227).</summary>
    public decimal UnpaidDunningAmount => Math.Max(0, DunningAmount - PaidDunningAmount);

    /// <summary>Currency of the dunning charges and invoices (defaults to company currency).</summary>
    public string Currency { get; set; } = "MYR";

    /// <summary>Exchange rate from document currency to company base currency.</summary>
    public decimal ConversionRate { get; set; } = 1m;

    /// <summary>Total dunning fee and interest in company currency (DunningAmount × ConversionRate).</summary>
    public decimal BaseDunningAmount => Math.Round(DunningAmount * ConversionRate, 2);

    /// <summary>Remaining uncollected dunning fee and interest in company currency (ERPNext commit 7ca8bc3290).</summary>
    public decimal UnpaidBaseDunningAmount => Math.Max(0, Math.Round((DunningAmount - PaidDunningAmount) * ConversionRate, 2));

    /// <summary>Income account to credit dunning fee and interest revenue.</summary>
    public Guid? IncomeAccountId { get; set; }

    /// <summary>Cost center for departmental GL reporting.</summary>
    public Guid? CostCenterId { get; set; }

    /// <summary>Yearly interest rate (%) on overdue amounts.</summary>
    public decimal RateOfInterest { get; set; }

    /// <summary>Language of the letter text picked from the Dunning Type.</summary>
    public string? Language { get; set; }

    /// <summary>Letter text above the table of overdue payments, with placeholders filled in.</summary>
    public string? BodyText { get; set; }

    /// <summary>Letter text below the table of overdue payments, with placeholders filled in.</summary>
    public string? ClosingText { get; set; }

    /// <summary>
    /// Later, paid notice that covered the same installments and at least the charges of this one.
    /// Set only while this notice is resolved without its own charges being paid.
    /// </summary>
    public Guid? SupersededById { get; private set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;
    public string? Notes { get; set; }

    /// <summary>When the dunning notice email was sent to the customer.</summary>
    public DateTime? EmailSentAt { get; private set; }

    /// <summary>Email address(es) the dunning notice was sent to.</summary>
    public string? EmailSentTo { get; private set; }

    public void MarkEmailSent(string recipientEmail)
    {
        EmailSentAt = DateTime.UtcNow;
        EmailSentTo = recipientEmail;
    }

    private readonly List<DunningOverduePayment> _overduePayments = new();
    public IReadOnlyList<DunningOverduePayment> OverduePayments => _overduePayments.AsReadOnly();

    protected Dunning() { }

    public Dunning(Guid id, Guid companyId, Guid customerId, DateTime postingDate,
        int dunningLevel, Guid? tenantId = null) : base(id)
    {
        CompanyId = companyId;
        CustomerId = customerId;
        PostingDate = postingDate;
        DunningLevel = dunningLevel;
        TenantId = tenantId;
    }

    public void AddOverduePayment(Guid salesInvoiceId, decimal outstandingAmount,
        DateTime dueDate, int overdueDays, Guid? paymentScheduleId = null)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (outstandingAmount <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Outstanding amount must be positive.");
        var payment = new DunningOverduePayment(Guid.NewGuid(), Id,
            salesInvoiceId, outstandingAmount, dueDate, overdueDays)
        {
            PaymentScheduleId = paymentScheduleId
        };
        _overduePayments.Add(payment);
        TotalOutstanding = _overduePayments.Sum(p => p.OutstandingAmount);
    }

    /// <summary>Drops every overdue payment row so a draft can be filled again.</summary>
    public void ClearOverduePayments()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        _overduePayments.Clear();
        TotalOutstanding = 0m;
        InterestAmount = 0m;
    }

    /// <summary>
    /// Charges interest per row from the later of its due date and the last paid notice, rounding each row
    /// before summing (dunning.py: validate_overdue_payments, validate_totals).
    /// </summary>
    public void ApplyInterest(decimal rateOfInterest, Func<DunningOverduePayment, DateTime?> lastPaidDunningDate)
    {
        RateOfInterest = rateOfInterest;
        var days = _overduePayments.Select(row =>
        {
            row.InterestFrom = lastPaidDunningDate(row) ?? row.DueDate;
            return Math.Max(0, (PostingDate.Date - row.InterestFrom.Value.Date).Days);
        }).ToList();

        var totals = CalculatePrecisionRoundedTotals(
            _overduePayments.Select((row, i) => (row.OutstandingAmount, days[i])),
            rateOfInterest, DunningFee, ConversionRate);
        for (var i = 0; i < _overduePayments.Count; i++)
            _overduePayments[i].InterestAmount = totals.RowInterests[i];
        InterestAmount = totals.TotalInterest;
    }

    /// <summary>
    /// Sets each row to one more than the notices already sent for it. The notice takes the highest row level.
    /// </summary>
    public void ApplyLevels(Func<DunningOverduePayment, int> earlierNotices)
    {
        if (_overduePayments.Count == 0)
            return;
        foreach (var row in _overduePayments)
            row.DunningLevel = earlierNotices(row) + 1;
        DunningLevel = _overduePayments.Max(row => row.DunningLevel);
    }

    /// <summary>
    /// Resolves the notice once the invoiced sum and its charges are paid, or a later paid notice covers it;
    /// reopens it when either is owed again (dunning.py: set_dunning_status).
    /// </summary>
    /// <param name="hasOutstandingPayments">Whether any overdue payment of this notice is still owed.</param>
    /// <param name="settledSuccessorId">Later paid notice that covers this one, if any.</param>
    /// <param name="respectManualResolution">
    /// Resolving by hand waives the charges, so only an invoice that is owed again reopens the notice.
    /// </param>
    /// <returns>True when status or successor changed.</returns>
    public bool RefreshResolution(bool hasOutstandingPayments, Guid? settledSuccessorId, bool respectManualResolution)
    {
        if (Status != DocumentStatus.Submitted && Status != DocumentStatus.Posted)
            return false;
        if (respectManualResolution && Status == DocumentStatus.Posted
            && !SupersededById.HasValue && !hasOutstandingPayments)
            return false;

        var hasUnpaidCharges = Math.Round(UnpaidDunningAmount, 2) > 0m;
        var supersededBy = hasUnpaidCharges && !hasOutstandingPayments ? settledSuccessorId : null;
        var status = hasOutstandingPayments || (hasUnpaidCharges && !supersededBy.HasValue)
            ? DocumentStatus.Submitted
            : DocumentStatus.Posted;
        if (status == Status && supersededBy == SupersededById)
            return false;

        Status = status;
        SupersededById = supersededBy;
        return true;
    }

    /// <summary>
    /// Calculates interest amount across overdue payments based on yearly rate of interest (gotcha #2713).
    /// Formula per item: outstanding × (rateOfInterest / 100 / 365) × overdueDays.
    /// </summary>
    public void CalculateInterest(decimal rateOfInterest)
    {
        if (rateOfInterest <= 0)
        {
            InterestAmount = 0;
            return;
        }

        InterestAmount = Math.Round(_overduePayments.Sum(p =>
            p.OutstandingAmount * (rateOfInterest / 100m / 365m) * p.OverdueDays), 2);
    }

    /// <summary>
    /// Updates <see cref="PostingDate"/> on a Draft Dunning document, recomputes <c>OverdueDays</c> for every
    /// overdue payment row against the new posting date, and immediately recalculates <see cref="InterestAmount"/>
    /// per ERPNext PR #65791 (<c>dunning.js: posting_date -&gt; calculate_overdue_days -&gt; calculate_interest</c>).
    /// </summary>
    public void UpdatePostingDateAndRecalculate(DateTime newPostingDate, decimal rateOfInterest)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        PostingDate = newPostingDate;
        foreach (var payment in _overduePayments)
        {
            payment.OverdueDays = Math.Max(0, (newPostingDate.Date - payment.DueDate.Date).Days);
        }

        CalculateInterest(rateOfInterest);
    }

    public void ValidateIncomeAccount()
    {
        // Per ERPNext PR #61620 (commit 308143fc67): income account is required to collect dunning fees or interest
        if (DunningAmount > 0 && (!IncomeAccountId.HasValue || IncomeAccountId.Value == Guid.Empty))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Income Account is required to collect dunning fees or interest.");
        }
    }

    public void Submit(bool validateIncomeAccount = false)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!_overduePayments.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Per ERPNext PR #61620 (commit 0850b876a3): conversion rate must be greater than zero
        if (ConversionRate <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Conversion Rate must be greater than zero.");
        }

        if (validateIncomeAccount)
        {
            ValidateIncomeAccount();
        }

        Status = DocumentStatus.Submitted;
    }

    public void Resolve()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Posted; // Resolved
    }

    public void Reopen()
    {
        if (Status != DocumentStatus.Posted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Submitted;
        SupersededById = null;
    }

    public void RecordDunningPayment(decimal amount)
    {
        PaidDunningAmount = Math.Max(0, PaidDunningAmount + amount);
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        // Per ERPNext PR #61620 (commit 58e9c6f8a8): require payment cancellation before dunning cancellation
        if (PaidDunningAmount > 0)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot cancel Dunning with paid fees or interest. Cancel the linked Payment Entry first.");
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>
    /// Computes per-row rounded interest and field-precision Dunning totals per ERPNext PR #71453
    /// (<c>Dunning.calculate_interest</c> &amp; <c>Dunning.validate_totals</c>):
    /// rounds each overdue row's interest first, sums unrounded intermediate totals for
    /// <c>BaseDunningAmount</c> and <c>GrandTotal</c>, and rounds each stored total at field precision.
    /// </summary>
    public static DunningPrecisionTotals CalculatePrecisionRoundedTotals(
        IEnumerable<(decimal Outstanding, int OverdueDays)>? overdueRows,
        decimal yearlyInterestRate,
        decimal dunningFee,
        decimal conversionRate = 1m,
        int precision = 2)
    {
        var dailyRate = yearlyInterestRate > 0m ? (yearlyInterestRate / 100m / 365m) : 0m;
        var fx = conversionRate > 0m ? conversionRate : 1m;
        var rowInterests = new List<decimal>();
        decimal rawOutstanding = 0m;
        decimal rawInterest = 0m;

        foreach (var row in overdueRows ?? Array.Empty<(decimal, int)>())
        {
            rawOutstanding += row.Outstanding;
            var interest = dailyRate > 0m
                ? Math.Round(row.Outstanding * dailyRate * Math.Max(0, row.OverdueDays), precision, MidpointRounding.AwayFromZero)
                : 0m;
            rowInterests.Add(interest);
            rawInterest += interest;
        }

        var rawDunningAmount = rawInterest + dunningFee;
        return new DunningPrecisionTotals(
            RowInterests: rowInterests,
            TotalOutstanding: Math.Round(rawOutstanding, precision, MidpointRounding.AwayFromZero),
            TotalInterest: Math.Round(rawInterest, precision, MidpointRounding.AwayFromZero),
            DunningAmount: Math.Round(rawDunningAmount, precision, MidpointRounding.AwayFromZero),
            BaseDunningAmount: Math.Round(rawDunningAmount * fx, precision, MidpointRounding.AwayFromZero),
            GrandTotal: Math.Round(rawOutstanding + rawDunningAmount, precision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Compares successor vs current Dunning amounts at field precision per ERPNext PR #71453
    /// (commit <c>01972107d3</c>), so sub-precision float differences do not hide a valid successor notice.
    /// </summary>
    public static bool IsSuccessorDunningAmountEligible(
        decimal successorDunningAmount,
        decimal currentDunningAmount,
        int precision = 2)
    {
        return Math.Round(successorDunningAmount, precision, MidpointRounding.AwayFromZero)
            >= Math.Round(currentDunningAmount, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Finds a paid/resolved later Dunning notice that covers every installment and at least the charges
    /// of this notice per ERPNext PR #62651 (<c>dunning.py: get_settled_successor</c>), preventing
    /// duplicate fee/interest collection across sequential dunning notices.
    /// </summary>
    public static string? FindSettledSuccessorDunning(
        Guid currentDunningId,
        DateTime currentPostingDate,
        decimal currentBaseDunningAmount,
        IReadOnlySet<Guid>? currentPaymentScheduleIds,
        IEnumerable<DunningSuccessorCandidate>? candidates,
        int precision = 2)
    {
        if (currentPaymentScheduleIds == null || currentPaymentScheduleIds.Count == 0 || candidates == null)
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            if (candidate.Id == currentDunningId
                || !candidate.IsSubmitted
                || !candidate.IsSettled
                || candidate.PostingDate.Date < currentPostingDate.Date
                || candidate.PaymentScheduleIds == null)
            {
                continue;
            }

            if (IsSuccessorDunningAmountEligible(candidate.BaseDunningAmount, currentBaseDunningAmount, precision)
                && candidate.PaymentScheduleIds.IsSupersetOf(currentPaymentScheduleIds))
            {
                return candidate.DunningNumber;
            }
        }

        return null;
    }

    /// <summary>
    /// Computes unpaid base dunning amount per ERPNext PR #62651 (<c>dunning.py: get_unpaid_base_dunning_amount</c>):
    /// returns <c>0</c> when a paid successor notice has already superseded this dunning notice unless
    /// <paramref name="ignoreSuccessors"/> is <c>true</c>.
    /// </summary>
    public static decimal ResolveUnpaidBaseDunningAmount(
        decimal baseDunningAmount,
        decimal paidDunningAmount,
        string? settledSuccessorDunningName,
        bool ignoreSuccessors = false,
        int precision = 2)
    {
        if (baseDunningAmount == 0m)
        {
            return 0m;
        }

        var unpaid = Math.Round(baseDunningAmount - paidDunningAmount, precision, MidpointRounding.AwayFromZero);
        if (unpaid > 0m && !ignoreSuccessors && !string.IsNullOrWhiteSpace(settledSuccessorDunningName))
        {
            return 0m;
        }

        return unpaid;
    }

    /// <summary>
    /// Blocks creating a Payment Entry against a Dunning notice that has already been settled through
    /// a later successor notice per ERPNext PR #62651 (<c>payment_entry.py: get_payment_entry</c>).
    /// </summary>
    public static void ValidateDunningNotSupersededForPayment(
        string dunningName,
        string? settledSuccessorDunningName)
    {
        if (!string.IsNullOrWhiteSpace(settledSuccessorDunningName))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("dunning", dunningName)
                .WithData("successor", settledSuccessorDunningName)
                .WithData("detail", $"Dunning {dunningName} has already been settled through Dunning {settledSuccessorDunningName}.");
        }
    }
}

public sealed record DunningSuccessorCandidate(
    Guid Id,
    string DunningNumber,
    DateTime PostingDate,
    decimal BaseDunningAmount,
    bool IsSubmitted,
    bool IsSettled,
    IReadOnlySet<Guid> PaymentScheduleIds);

public sealed record DunningPrecisionTotals(
    IReadOnlyList<decimal> RowInterests,
    decimal TotalOutstanding,
    decimal TotalInterest,
    decimal DunningAmount,
    decimal BaseDunningAmount,
    decimal GrandTotal);

public class DunningOverduePayment : FullAuditedEntity<Guid>
{
    public Guid DunningId { get; set; }
    public Guid SalesInvoiceId { get; set; }
    public Guid? PaymentScheduleId { get; set; }
    public decimal OutstandingAmount { get; set; }
    public DateTime DueDate { get; set; }
    public int OverdueDays { get; set; }

    /// <summary>Date interest starts: the due date, or the last paid notice for this payment.</summary>
    public DateTime? InterestFrom { get; set; }

    public decimal InterestAmount { get; set; }

    /// <summary>How many notices, this one included, were sent for this payment.</summary>
    public int DunningLevel { get; set; } = 1;

    protected DunningOverduePayment() { }

    public DunningOverduePayment(Guid id, Guid dunningId, Guid salesInvoiceId,
        decimal outstandingAmount, DateTime dueDate, int overdueDays) : base(id)
    {
        DunningId = dunningId;
        SalesInvoiceId = salesInvoiceId;
        OutstandingAmount = outstandingAmount;
        DueDate = dueDate;
        OverdueDays = overdueDays;
    }
}
