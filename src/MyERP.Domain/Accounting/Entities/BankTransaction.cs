using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// Represents a bank transaction imported from a bank statement.
/// Used for matching against Payment Entries for reconciliation.
/// Migrated from ERPNext banking module (bank_transaction doctype).
/// </summary>
public class BankTransaction : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }
    public Guid BankAccountId { get; set; }

    /// <summary>Transaction date from the bank statement.</summary>
    public DateTime TransactionDate { get; set; }

    /// <summary>Description/narration from bank statement.</summary>
    public string Description { get; set; } = null!;

    /// <summary>Amount (positive = credit/deposit, negative = debit/withdrawal).</summary>
    public decimal Amount { get; set; }

    /// <summary>Bank reference number.</summary>
    public string? ReferenceNumber { get; set; }

    /// <summary>Whether this transaction has been reconciled with a payment entry.</summary>
    public bool IsReconciled { get; set; }

    /// <summary>Linked Payment Entry ID (set when reconciled against a Payment Entry).</summary>
    public Guid? PaymentEntryId { get; set; }

    /// <summary>Linked Journal Entry ID (set when reconciled against a bank-touching JE —
    /// e.g. a manually-booked bank fee/interest entry — instead of a Payment Entry).
    /// Per ERPNext bank_reconciliation_tool.py: JEs are a valid match target, not just PEs.</summary>
    public Guid? JournalEntryId { get; set; }

    /// <summary>Matched document reference (e.g., invoice number).</summary>
    public string? MatchedDocumentRef { get; set; }

    /// <summary>Date when reconciliation was performed.</summary>
    public DateTime? ReconciledAt { get; set; }

    /// <summary>Transaction currency (must match bank account's GL account currency).</summary>
    public string CurrencyCode { get; set; } = "MYR";

    /// <summary>Deposit amount (money in). Only one of Deposit/Withdrawal should be non-zero.</summary>
    public decimal Deposit { get; set; }

    /// <summary>Withdrawal amount (money out).</summary>
    public decimal Withdrawal { get; set; }

    /// <summary>Fee included within the deposit/withdrawal amount.</summary>
    public decimal IncludedFee { get; set; }

    /// <summary>Fee excluded from the deposit/withdrawal (transformed to IncludedFee on save).</summary>
    public decimal ExcludedFee { get; set; }

    /// <summary>Whether rule evaluation has been performed on this transaction.</summary>
    public bool IsRuleEvaluated { get; set; }

    /// <summary>The matched Bank Transaction Rule ID (set during rule evaluation).</summary>
    public Guid? MatchedTransactionRuleId { get; set; }

    protected BankTransaction() { }

    public BankTransaction(Guid id, Guid companyId, Guid bankAccountId,
        DateTime transactionDate, string description, decimal amount, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        BankAccountId = bankAccountId;
        TransactionDate = transactionDate;
        Description = description;
        Amount = amount;
        TenantId = tenantId;
    }

    public void Reconcile(Guid paymentEntryId, string? matchedDocRef)
    {
        IsReconciled = true;
        PaymentEntryId = paymentEntryId;
        JournalEntryId = null;
        MatchedDocumentRef = matchedDocRef;
        ReconciledAt = DateTime.UtcNow;
    }

    /// <summary>Reconciles against a Journal Entry instead of a Payment Entry — e.g. a manually
    /// booked bank fee/interest JE with no corresponding Payment Entry.</summary>
    public void ReconcileWithJournalEntry(Guid journalEntryId, string? matchedDocRef)
    {
        IsReconciled = true;
        JournalEntryId = journalEntryId;
        PaymentEntryId = null;
        MatchedDocumentRef = matchedDocRef;
        ReconciledAt = DateTime.UtcNow;
    }

    public void Unreconcile()
    {
        IsReconciled = false;
        PaymentEntryId = null;
        JournalEntryId = null;
        MatchedDocumentRef = null;
        ReconciledAt = null;
    }

    /// <summary>
    /// Transforms excluded fees into included fees by adjusting the transaction amount.
    /// Per ERPNext: handle_excluded_fee() runs in before_validate.
    /// Deposit: fee subtracted from deposit. Withdrawal: fee added to withdrawal.
    /// After transform, only IncludedFee is non-zero.
    /// </summary>
    public void NormalizeFees()
    {
        if (ExcludedFee <= 0) return;

        // Cannot have both deposit and withdrawal when fee applies
        if (Deposit > 0 && Withdrawal > 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.BidirectionalFeeTransaction);
        }

        // Fee cannot exceed deposit
        if (Deposit > 0 && (Deposit - ExcludedFee) < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ExcludedFeeExceedsDeposit)
                .WithData("fee", ExcludedFee)
                .WithData("deposit", Deposit);
        }

        if (Deposit > 0)
            Deposit -= ExcludedFee;
        else
            Withdrawal += ExcludedFee;

        IncludedFee += ExcludedFee;
        ExcludedFee = 0;
    }

    /// <summary>
    /// Validates included fee does not exceed withdrawal amount.
    /// Per ERPNext: included_fee is only meaningful for withdrawals.
    /// </summary>
    public void ValidateIncludedFee()
    {
        if (IncludedFee > 0 && Withdrawal > 0 && IncludedFee > Withdrawal)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.IncludedFeeExceedsWithdrawal)
                .WithData("fee", IncludedFee)
                .WithData("withdrawal", Withdrawal);
        }
    }

    /// <summary>
    /// Validates transaction currency matches bank account GL currency.
    /// Must be called with the resolved bank account currency.
    /// </summary>
    public void ValidateCurrency(string bankAccountCurrency)
    {
        if (!string.IsNullOrEmpty(CurrencyCode) && !string.IsNullOrEmpty(bankAccountCurrency)
            && CurrencyCode != bankAccountCurrency)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.BankTransactionCurrencyMismatch)
                .WithData("transactionCurrency", CurrencyCode)
                .WithData("bankAccountCurrency", bankAccountCurrency);
        }
    }

    /// <summary>
    /// Validates that a payment voucher linked to a Bank Transaction is not over-allocated
    /// (ERPNext PR #71366: <c>BankTransaction.validate_payment_entries</c>), throwing with both
    /// the voucher reference and the formatted over-allocated amount.
    /// </summary>
    public static void ValidateVoucherNotOverAllocated(
        string voucherRef,
        decimal allocableAmount,
        string? currencyCode = null)
    {
        if (allocableAmount >= 0m)
            return;

        var overAmount = Math.Abs(allocableAmount);
        var formattedAmount = string.IsNullOrWhiteSpace(currencyCode)
            ? overAmount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
            : $"{currencyCode.Trim()} {overAmount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}";

        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.OverAllocation)
            .WithData("voucher", voucherRef)
            .WithData("overAllocatedAmount", overAmount)
            .WithData("detail", $"Voucher {voucherRef} is over-allocated by {formattedAmount}");
    }

    /// <summary>
    /// Validates inputs and computes balanced foreign-currency Journal Entry amounts &amp; effective
    /// exchange rate for a Bank Reconciliation Journal Entry per ERPNext PR #71199 and PR #71099
    /// (<c>bank_reconciliation_tool.py: create_journal_entry_bts</c>):
    /// - Requires <paramref name="secondAccountId"/>.
    /// - When <paramref name="secondAccountCurrency"/> differs from <paramref name="companyDefaultCurrency"/>,
    ///   requires a positive exchange rate (throwing an actionable Currency Exchange message when live
    ///   rates are disabled).
    /// - Rounds credit/debit in account currency to <paramref name="precision"/> and derives
    ///   <c>EffectiveExchangeRate = (deposit + withdrawal) / (credit + debit)</c> so the Journal Entry
    ///   recalculates back to the exact bank transaction company-currency amount without rounding drift.
    /// </summary>
    public static (decimal EffectiveExchangeRate, decimal CreditInAccountCurrency, decimal DebitInAccountCurrency)
        ResolveForeignCurrencyBankJournalAmounts(
            Guid? secondAccountId,
            string? secondAccountCurrency,
            string? companyDefaultCurrency,
            decimal depositInCompanyCurrency,
            decimal withdrawalInCompanyCurrency,
            decimal? exchangeRate,
            bool liveCurrencyExchangeDisabled,
            DateTime postingDate,
            int precision = 2)
    {
        if (!secondAccountId.HasValue || secondAccountId.Value == Guid.Empty)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please select an Account");
        }

        if (string.IsNullOrWhiteSpace(secondAccountCurrency)
            || string.IsNullOrWhiteSpace(companyDefaultCurrency)
            || string.Equals(secondAccountCurrency.Trim(), companyDefaultCurrency.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (1m, depositInCompanyCurrency, withdrawalInCompanyCurrency);
        }

        if (!exchangeRate.HasValue || exchangeRate.Value <= 0m)
        {
            var detail = liveCurrencyExchangeDisabled
                ? $"No exchange rate found for {secondAccountCurrency.Trim()} to {companyDefaultCurrency.Trim()} on {postingDate:yyyy-MM-dd}. Create a Currency Exchange record, or enable live rates in Currency Exchange Settings."
                : $"No exchange rate found for {secondAccountCurrency.Trim()} to {companyDefaultCurrency.Trim()} on {postingDate:yyyy-MM-dd}.";

            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("fromCurrency", secondAccountCurrency.Trim())
                .WithData("toCurrency", companyDefaultCurrency.Trim())
                .WithData("detail", detail);
        }

        var rate = exchangeRate.Value;
        var credit = Math.Round(depositInCompanyCurrency / rate, precision, MidpointRounding.AwayFromZero);
        var debit = Math.Round(withdrawalInCompanyCurrency / rate, precision, MidpointRounding.AwayFromZero);
        var effectiveRate = (credit + debit) != 0m
            ? (depositInCompanyCurrency + withdrawalInCompanyCurrency) / (credit + debit)
            : rate;

        return (effectiveRate, credit, debit);
    }

    /// <summary>
    /// Removes every allocated voucher from a Bank Transaction during unreconciliation by iterating
    /// over a snapshot of <paramref name="allocatedVouchers"/> per ERPNext PR #71196
    /// (<c>BankTransaction.remove_payment_entries</c>), preventing skipped entries when
    /// <paramref name="removeSingle"/> mutates the underlying collection.
    /// </summary>
    public static int RemoveAllAllocatedVouchers<TVoucher>(
        IList<TVoucher>? allocatedVouchers,
        Action<TVoucher> removeSingle)
    {
        if (allocatedVouchers == null || allocatedVouchers.Count == 0)
        {
            return 0;
        }

        var snapshot = allocatedVouchers.ToList();
        var removedCount = 0;
        foreach (var entry in snapshot)
        {
            removeSingle(entry);
            removedCount++;
        }

        return removedCount;
    }

    /// <summary>
    /// Resolves Bank Transaction lifecycle status on validate/submit/cancel/amend per ERPNext PR #62497
    /// (<c>bank_transaction.py: set_status</c>): resets draft/amended documents (<c>docStatus == 0</c>)
    /// back to <c>Pending</c> instead of retaining stale <c>Cancelled</c> status from the amended source.
    /// </summary>
    public static string ResolveLifecycleStatus(int docStatus, decimal unallocatedAmount)
    {
        if (docStatus <= 0)
        {
            return "Pending";
        }

        if (docStatus == 2)
        {
            return "Cancelled";
        }

        return unallocatedAmount > 0m ? "Unreconciled" : "Reconciled";
    }
}
