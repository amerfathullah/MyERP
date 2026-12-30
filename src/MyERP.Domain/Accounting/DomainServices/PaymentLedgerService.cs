using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Domain service for Payment Ledger Entry management.
/// PLE is the authoritative source for outstanding amounts on invoices.
/// </summary>
public class PaymentLedgerService : DomainService
{
    private readonly IRepository<PaymentLedgerEntry, Guid> _pleRepository;
    private readonly IRepository<Account, Guid>? _accountRepository;

    public PaymentLedgerService(
        IRepository<PaymentLedgerEntry, Guid> pleRepository,
        IRepository<Account, Guid>? accountRepository = null)
    {
        _pleRepository = pleRepository;
        _accountRepository = accountRepository;
    }

    private Guid CreateGuid() => LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();

    /// <summary>
    /// Create a PLE entry (e.g., when an invoice is submitted).
    /// </summary>
    public async Task<PaymentLedgerEntry> CreateEntryAsync(
        Guid companyId, DateTime postingDate,
        Guid accountId, string partyType, Guid partyId,
        string voucherType, Guid voucherId,
        string againstVoucherType, Guid againstVoucherId,
        decimal amount, decimal amountInAccountCurrency,
        string accountCurrency, DateTime? dueDate = null,
        Guid? tenantId = null)
    {
        var ple = new PaymentLedgerEntry(
            CreateGuid(), companyId, postingDate,
            accountId, partyType, partyId,
            voucherType, voucherId,
            againstVoucherType, againstVoucherId,
            amount, amountInAccountCurrency,
            accountCurrency, tenantId)
        {
            DueDate = dueDate,
        };

        await _pleRepository.InsertAsync(ple);
        return ple;
    }

    /// <summary>
    /// Get outstanding amount for a specific voucher.
    /// Outstanding = SUM(AmountInAccountCurrency) WHERE against_voucher matches AND delinked = false.
    /// </summary>
    public Task<decimal> GetOutstandingAsync(string voucherType, Guid voucherId)
    {
        return GetOutstandingAsync(voucherType, voucherId, accountId: null);
    }

    /// <summary>
    /// Get outstanding amount for a specific voucher, optionally scoped to a single party account
    /// per ERPNext PR #71448.
    /// </summary>
    public async Task<decimal> GetOutstandingAsync(string voucherType, Guid voucherId, Guid? accountId)
    {
        var query = await _pleRepository.GetQueryableAsync();
        query = query.Where(p => p.AgainstVoucherType == voucherType
            && p.AgainstVoucherId == voucherId
            && !p.Delinked);

        if (accountId.HasValue)
        {
            query = query.Where(p => p.AccountId == accountId.Value);
        }

        return query.Sum(p => p.AmountInAccountCurrency);
    }

    /// <summary>
    /// Computes both <c>OutstandingAmount</c> and <c>TotalAmount</c> for a Journal Entry party reference
    /// from Payment Ledger Entries, optionally scoped by <paramref name="partyAccountId"/>
    /// per ERPNext PR #71448 (<c>payment_entry.py: get_outstanding_on_journal_entry</c> and
    /// <c>get_reference_details</c>) so multi-account Journal Entries for the same party report
    /// the selected party account's outstanding and total instead of summing all party accounts.
    /// </summary>
    public async Task<(decimal OutstandingAmount, decimal TotalAmount)> GetJournalEntryOutstandingAsync(
        Guid journalEntryId,
        string partyType,
        Guid partyId,
        Guid? partyAccountId = null)
    {
        var query = await _pleRepository.GetQueryableAsync();
        var outstandingQuery = query.Where(p =>
            p.AgainstVoucherType == "JournalEntry"
            && p.AgainstVoucherId == journalEntryId
            && p.PartyType == partyType
            && p.PartyId == partyId
            && !p.Delinked);

        var totalQuery = query.Where(p =>
            p.VoucherType == "JournalEntry"
            && p.VoucherId == journalEntryId
            && p.AgainstVoucherType == "JournalEntry"
            && p.AgainstVoucherId == journalEntryId
            && p.PartyType == partyType
            && p.PartyId == partyId
            && !p.Delinked);

        if (partyAccountId.HasValue)
        {
            outstandingQuery = outstandingQuery.Where(p => p.AccountId == partyAccountId.Value);
            totalQuery = totalQuery.Where(p => p.AccountId == partyAccountId.Value);
        }

        var outstandingAmount = outstandingQuery.Sum(p => p.AmountInAccountCurrency);
        var totalAmount = totalQuery.Sum(p => p.AmountInAccountCurrency);

        return (outstandingAmount, totalAmount);
    }

    /// <summary>
    /// Get all outstanding invoices for a party (for payment allocation).
    /// Returns only those with non-zero outstanding.
    /// Per ERPNext PR #59515 (commit 88dbf5e0e7): evaluates each party account on its own so
    /// vouchers spanning multiple receivable/payable accounts are not netted to zero and dropped.
    /// </summary>
    public async Task<List<OutstandingVoucher>> GetOutstandingVouchersAsync(string partyType, Guid partyId, Guid? accountId = null)
    {
        var query = await _pleRepository.GetQueryableAsync();

        query = query.Where(p => p.PartyType == partyType && p.PartyId == partyId && !p.Delinked);
        if (accountId.HasValue)
        {
            query = query.Where(p => p.AccountId == accountId.Value);
        }

        var grouped = query
            .GroupBy(p => new { p.AccountId, p.AgainstVoucherType, p.AgainstVoucherId })
            .Select(g => new OutstandingVoucher
            {
                AccountId = g.Key.AccountId,
                VoucherType = g.Key.AgainstVoucherType,
                VoucherId = g.Key.AgainstVoucherId,
                Outstanding = g.Sum(p => p.AmountInAccountCurrency),
            })
            .Where(v => v.Outstanding != 0)
            .ToList();

        return grouped;
    }

    /// <summary>
    /// Gets total overdue outstanding amount for a customer/supplier past their due date in company currency.
    /// Per ERPNext PR #57786 (commit b5a3815a64): reads from Payment Ledger rather than GL tags,
    /// so post-submit reconciled payments and advances are properly accounted for.
    /// </summary>
    public async Task<decimal> GetOverdueAmountAsync(string partyType, Guid partyId, Guid companyId, DateTime asOfDate)
    {
        var query = await _pleRepository.GetQueryableAsync();
        var overdueVouchers = query
            .Where(p => p.PartyType == partyType
                && p.PartyId == partyId
                && p.CompanyId == companyId
                && !p.Delinked)
            .GroupBy(p => new { p.AgainstVoucherType, p.AgainstVoucherId, p.DueDate })
            .Select(g => new
            {
                g.Key.DueDate,
                Outstanding = g.Sum(p => p.Amount)
            })
            .Where(v => v.Outstanding > 0 && v.DueDate.HasValue && v.DueDate.Value.Date < asOfDate.Date)
            .ToList();

        return overdueVouchers.Sum(v => v.Outstanding);
    }

    /// <summary>
    /// Create a reversal PLE (for cancellation).
    /// </summary>
    public async Task<PaymentLedgerEntry> CreateReversalAsync(PaymentLedgerEntry original, Guid? tenantId = null)
    {
        var reversal = new PaymentLedgerEntry(
            CreateGuid(), original.CompanyId, MalaysiaTime.Now,
            original.AccountId, original.PartyType, original.PartyId,
            original.VoucherType, original.VoucherId,
            original.AgainstVoucherType, original.AgainstVoucherId,
            -original.Amount, -original.AmountInAccountCurrency,
            original.AccountCurrency, tenantId)
        {
            DueDate = original.DueDate,
            IsReversal = true,
        };

        await _pleRepository.InsertAsync(reversal);
        return reversal;
    }

    /// <summary>
    /// Reconcile a payment against an invoice.
    /// Creates a new PLE entry that points from the payment voucher to the target invoice voucher,
    /// reducing outstanding on the invoice, and splits/shrinks any unallocated self-referencing PLE
    /// on the payment voucher so party PLE balances are never double-counted (ERPNext accounts/utils.py).
    /// 
    /// Validates stale outstanding at execution time (not just allocation UI time).
    /// </summary>
    public async Task<PaymentLedgerEntry> ReconcileAsync(
        Guid companyId,
        DateTime postingDate,
        Guid accountId,
        string partyType,
        Guid partyId,
        string paymentVoucherType,
        Guid paymentVoucherId,
        string invoiceVoucherType,
        Guid invoiceVoucherId,
        decimal allocatedAmount,
        decimal allocatedAmountInAccountCurrency,
        string accountCurrency,
        Guid? tenantId = null)
    {
        // Real-time outstanding validation at reconcile time (prevents over-allocation)
        var currentOutstanding = await GetOutstandingAsync(
            invoiceVoucherType,
            invoiceVoucherId,
            accountId != Guid.Empty ? accountId : null);
        if (Math.Abs(allocatedAmountInAccountCurrency) > Math.Abs(currentOutstanding) + 0.01m)
        {
            throw new Volo.Abp.BusinessException("MyERP:02009")
                .WithData("outstanding", currentOutstanding)
                .WithData("allocatedAmount", allocatedAmountInAccountCurrency);
        }

        // Validate and shrink/delink any active self-referencing unallocated PLE on the payment voucher
        // so reconciling never double-counts party PLE balance or leaves stale unallocated amounts.
        var pleQuery = await _pleRepository.GetQueryableAsync();
        var selfPlesQuery = pleQuery.Where(p =>
            p.VoucherType == paymentVoucherType
            && p.VoucherId == paymentVoucherId
            && p.AgainstVoucherType == paymentVoucherType
            && p.AgainstVoucherId == paymentVoucherId
            && !p.Delinked
            && !p.IsReversal);
        if (accountId != Guid.Empty)
        {
            selfPlesQuery = selfPlesQuery.Where(p => p.AccountId == accountId);
        }

        var selfPles = selfPlesQuery.ToList();
        if (selfPles.Count > 0)
        {
            var availableAcc = selfPles.Sum(p => p.AmountInAccountCurrency);
            var availableBase = selfPles.Sum(p => p.Amount);
            if (Math.Abs(allocatedAmountInAccountCurrency) > Math.Abs(availableAcc) + 0.01m)
            {
                throw new Volo.Abp.BusinessException("MyERP:02009")
                    .WithData("unallocated", Math.Abs(availableAcc))
                    .WithData("allocatedAmount", allocatedAmountInAccountCurrency);
            }

            foreach (var sp in selfPles)
            {
                sp.Delinked = true;
            }
            await _pleRepository.UpdateManyAsync(selfPles);

            var selfSign = availableAcc < 0m ? -1m : 1m;
            var remainingAcc = availableAcc - (selfSign * Math.Abs(allocatedAmountInAccountCurrency));
            var remainingBase = availableBase - (selfSign * Math.Abs(allocatedAmount));

            if (Math.Abs(remainingAcc) > 0.005m)
            {
                var template = selfPles[0];
                var remainderPle = new PaymentLedgerEntry(
                    CreateGuid(),
                    template.CompanyId,
                    template.PostingDate,
                    template.AccountId,
                    template.PartyType,
                    template.PartyId,
                    paymentVoucherType,
                    paymentVoucherId,
                    paymentVoucherType,
                    paymentVoucherId,
                    remainingBase,
                    remainingAcc,
                    template.AccountCurrency,
                    tenantId ?? template.TenantId)
                {
                    DueDate = template.DueDate,
                    CostCenterId = template.CostCenterId,
                };
                await _pleRepository.InsertAsync(remainderPle);
            }
        }

        // Per ERPNext commit 7623dae273: determine Receivable vs Payable direction from the selected
        // party Account rather than party_type (e.g. Employee on Receivable vs Payable account).
        // Negative allocatedAmount represents a refund settling a credit/debit note (opposite PLE sign).
        var sign = await ResolveReconciliationSignAsync(accountId, partyType, currentOutstanding);
        var effectiveSign = allocatedAmount < 0m ? -sign : sign;

        var ple = new PaymentLedgerEntry(
            CreateGuid(), companyId, postingDate,
            accountId, partyType, partyId,
            paymentVoucherType, paymentVoucherId,
            invoiceVoucherType, invoiceVoucherId,
            effectiveSign * Math.Abs(allocatedAmount),
            effectiveSign * Math.Abs(allocatedAmountInAccountCurrency),
            accountCurrency, tenantId);

        await _pleRepository.InsertAsync(ple);
        return ple;
    }

    private async Task<decimal> ResolveReconciliationSignAsync(Guid accountId, string partyType, decimal currentOutstanding)
    {
        var accountRepo = _accountRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Account, Guid>>();
        if (accountRepo != null && accountId != Guid.Empty)
        {
            var account = await accountRepo.FindAsync(accountId);
            if (account != null)
            {
                if (account.AccountSubType == AccountSubType.AccountsPayable) return 1m;
                if (account.AccountSubType == AccountSubType.AccountsReceivable) return -1m;
                if (account.AccountType == AccountType.Liability) return 1m;
                if (account.AccountType == AccountType.Asset) return -1m;
            }
        }

        if (currentOutstanding != 0m)
            return currentOutstanding > 0m ? -1m : 1m;

        return string.Equals(partyType, "Customer", StringComparison.OrdinalIgnoreCase) ? -1m : 1m;
    }

    /// <summary>
    /// Unreconcile (delink) a payment from an invoice.
    /// Sets Delinked=true on all PLE entries matching the payment→invoice relationship.
    /// This causes outstanding to be recalculated excluding delinked entries.
    /// </summary>
    public async Task UnreconcileAsync(
        string paymentVoucherType,
        Guid paymentVoucherId,
        string invoiceVoucherType,
        Guid invoiceVoucherId)
    {
        if (string.Equals(paymentVoucherType, invoiceVoucherType, StringComparison.OrdinalIgnoreCase)
            && paymentVoucherId == invoiceVoucherId)
        {
            return;
        }

        var query = await _pleRepository.GetQueryableAsync();
        var entries = query
            .Where(p => p.VoucherType == paymentVoucherType
                && p.VoucherId == paymentVoucherId
                && p.AgainstVoucherType == invoiceVoucherType
                && p.AgainstVoucherId == invoiceVoucherId
                && !p.Delinked)
            .ToList();

        foreach (var entry in entries)
        {
            entry.Delinked = true;
        }

        if (entries.Count > 0)
        {
            await _pleRepository.UpdateManyAsync(entries);

            // Restore self-referencing unallocated PLE so party balance stays invariant
            // and the unlinked payment/credit note becomes available for re-reconciliation.
            var restoredGroups = entries
                .Where(e => !e.IsReversal)
                .GroupBy(e => new
                {
                    e.CompanyId,
                    e.AccountId,
                    e.PartyType,
                    e.PartyId,
                    e.AccountCurrency,
                    e.CostCenterId,
                    e.TenantId,
                });

            foreach (var group in restoredGroups)
            {
                var sumBase = group.Sum(e => e.Amount);
                var sumAcc = group.Sum(e => e.AmountInAccountCurrency);
                if (Math.Abs(sumAcc) <= 0.005m)
                {
                    continue;
                }

                var first = group.First();
                var restoredSelfPle = new PaymentLedgerEntry(
                    CreateGuid(),
                    group.Key.CompanyId,
                    first.PostingDate,
                    group.Key.AccountId,
                    group.Key.PartyType,
                    group.Key.PartyId,
                    paymentVoucherType,
                    paymentVoucherId,
                    paymentVoucherType,
                    paymentVoucherId,
                    sumBase,
                    sumAcc,
                    group.Key.AccountCurrency,
                    group.Key.TenantId)
                {
                    CostCenterId = group.Key.CostCenterId,
                };
                await _pleRepository.InsertAsync(restoredSelfPle);
            }
        }
    }

    /// <summary>
    /// Determines whether the Payment Ledger view/preview button should be shown for a voucher
    /// per ERPNext PR #68176 (<c>payment_entry.js</c>, <c>journal_entry.js</c>, <c>sales_invoice.js</c>,
    /// <c>purchase_invoice.js</c>, <c>invoice_discounting.js</c>):
    /// - Payment Entry: only when a party is set (internal transfers have no party and hit no PLE).
    /// - Journal Entry: only when at least one row uses a Receivable or Payable account.
    /// - Sales Invoice, Purchase Invoice, Invoice Discounting: always shown.
    /// </summary>
    public static bool ShouldShowPaymentLedgerForVoucher(
        string? voucherType,
        bool hasParty,
        bool hasReceivableOrPayableAccount)
    {
        if (string.IsNullOrWhiteSpace(voucherType))
            return false;

        var normalized = voucherType.Replace(" ", string.Empty).Trim();
        if (string.Equals(normalized, "PaymentEntry", StringComparison.OrdinalIgnoreCase))
            return hasParty;
        if (string.Equals(normalized, "JournalEntry", StringComparison.OrdinalIgnoreCase))
            return hasReceivableOrPayableAccount;

        return string.Equals(normalized, "SalesInvoice", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "InvoiceDiscounting", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns Payment Ledger Entries for a voucher ordered by creation time, excluding delinked
    /// entries unless <paramref name="showCancelledEntries"/> is true.
    /// Per ERPNext PR #68176 (<c>ledger_preview.py: get_pl_entries_for_preview</c> &amp; <c>payment_ledger.py</c>).
    /// </summary>
    public async Task<List<PaymentLedgerEntry>> GetVoucherPaymentLedgerEntriesAsync(
        string voucherType,
        Guid voucherId,
        bool showCancelledEntries = false)
    {
        var query = await _pleRepository.GetQueryableAsync();
        query = query.Where(p => p.VoucherType == voucherType && p.VoucherId == voucherId);
        if (!showCancelledEntries)
        {
            query = query.Where(p => !p.Delinked);
        }

        return query.OrderBy(p => p.CreationTime).ToList();
    }

    /// <summary>
    /// Resolves the voucher filter list for outstanding reference document lookup per ERPNext PR #70520
    /// (<c>payment_entry.py: _get_outstanding_reference_documents</c>): when explicit
    /// <paramref name="voucherType"/> and <paramref name="voucherNo"/> are supplied, wraps them as a
    /// single-item voucher filter overriding any broader list.
    /// </summary>
    public static IReadOnlyList<OutstandingVoucherKey>? ResolveOutstandingVoucherFilter(
        string? voucherType,
        string? voucherNo,
        IReadOnlyList<OutstandingVoucherKey>? existingVouchers = null)
    {
        if (!string.IsNullOrWhiteSpace(voucherType) && !string.IsNullOrWhiteSpace(voucherNo))
        {
            return new[] { new OutstandingVoucherKey(voucherType.Trim(), voucherNo.Trim()) };
        }

        return existingVouchers is { Count: > 0 } ? existingVouchers : null;
    }

    /// <summary>
    /// Filters negative outstanding invoices (credit/debit notes) by optional <paramref name="voucherType"/>
    /// and <paramref name="voucherNo"/> per ERPNext PR #70520
    /// (<c>payment_entry.py: get_negative_outstanding_invoices</c>):
    /// returns empty for non-Customer/Supplier party types or when <paramref name="voucherType"/> does not
    /// match the party's invoice type, and restricts results to the exact <paramref name="voucherNo"/> when supplied.
    /// </summary>
    public static List<NegativeOutstandingInvoiceRow> FilterNegativeOutstandingInvoicesByVoucher(
        string? partyType,
        IEnumerable<NegativeOutstandingInvoiceRow>? candidates,
        string? voucherType = null,
        string? voucherNo = null)
    {
        var expectedInvoiceType = string.Equals(partyType, "Customer", StringComparison.OrdinalIgnoreCase)
            ? "Sales Invoice"
            : string.Equals(partyType, "Supplier", StringComparison.OrdinalIgnoreCase)
                ? "Purchase Invoice"
                : null;

        if (expectedInvoiceType == null || candidates == null)
        {
            return new List<NegativeOutstandingInvoiceRow>();
        }

        var hasVoucherFilter = !string.IsNullOrWhiteSpace(voucherType) && !string.IsNullOrWhiteSpace(voucherNo);
        if (hasVoucherFilter
            && !string.Equals(voucherType!.Trim(), expectedInvoiceType, StringComparison.OrdinalIgnoreCase))
        {
            return new List<NegativeOutstandingInvoiceRow>();
        }

        return candidates
            .Where(row =>
                string.Equals(row.VoucherType, expectedInvoiceType, StringComparison.OrdinalIgnoreCase)
                && (!hasVoucherFilter || string.Equals(row.VoucherNo, voucherNo!.Trim(), StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>
    /// Computes the company-currency Payment Ledger Entry amount from a GL entry's debit and credit
    /// by rounding <paramref name="debit"/> and <paramref name="credit"/> individually to
    /// <paramref name="currencyPrecision"/> before subtracting, matching GL Entry rounding
    /// per ERPNext PR #71518 (<c>accounts/utils.py: get_payment_ledger_entries</c>).
    /// For Receivable accounts: <c>roundedDebit - roundedCredit</c>; for Payable accounts:
    /// <c>roundedCredit - roundedDebit</c>; negated when <paramref name="isCancel"/> is true.
    /// </summary>
    public static decimal CalculatePaymentLedgerAmountFromGl(
        decimal debit,
        decimal credit,
        bool isPayable,
        bool isCancel = false,
        int currencyPrecision = 2)
    {
        var roundedDebit = Math.Round(debit, currencyPrecision, MidpointRounding.AwayFromZero);
        var roundedCredit = Math.Round(credit, currencyPrecision, MidpointRounding.AwayFromZero);

        var amount = isPayable
            ? roundedCredit - roundedDebit
            : roundedDebit - roundedCredit;

        return isCancel ? -amount : amount;
    }
}

public readonly record struct OutstandingVoucherKey(string VoucherType, string VoucherNo);

public readonly record struct NegativeOutstandingInvoiceRow(string VoucherType, string VoucherNo, decimal OutstandingAmount);

/// <summary>Summary of outstanding amount for a voucher.</summary>
public class OutstandingVoucher
{
    public Guid? AccountId { get; set; }
    public string VoucherType { get; set; } = null!;
    public Guid VoucherId { get; set; }
    public decimal Outstanding { get; set; }
}
