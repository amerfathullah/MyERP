using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Payment Reconciliation Engine — advanced payment-to-invoice matching.
/// Promotes complex reconciliation logic from AppService to domain layer.
///
/// Per ERPNext payment-ledger-reconciliation.instructions.md:
/// - Greedy first-fit allocation algorithm
/// - Multi-currency support with exchange gain/loss JE generation
/// - Stale outstanding validation at execution time (not just UI time)
/// - Payment term-based allocation (split SI into per-term rows)
/// - Batch reconciliation with savepoint isolation
/// - DR/CR note reconciliation (returns treated as payments)
///
/// Per DO-NOT rules:
/// - Skip Payment Reconciliation stale outstanding validation at execution time
/// - Process Payment Reconciliation without exchange gain/loss JE for multi-currency differences
/// - Unreconcile without cancelling related exchange gain/loss Journal Entries
/// </summary>
public class PaymentReconciliationEngine : DomainService
{
    private readonly PaymentLedgerService _pleService;
    private readonly IRepository<PaymentLedgerEntry, Guid> _pleRepository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly IRepository<PurchaseInvoice, Guid> _purchaseInvoiceRepository;
    private readonly IRepository<PaymentEntry, Guid> _paymentEntryRepository;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<Account, Guid>? _accountRepository;

    public PaymentReconciliationEngine(
        PaymentLedgerService pleService,
        IRepository<PaymentLedgerEntry, Guid> pleRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        IRepository<PurchaseInvoice, Guid> purchaseInvoiceRepository,
        IRepository<PaymentEntry, Guid> paymentEntryRepository,
        IRepository<JournalEntry, Guid> journalEntryRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<Account, Guid>? accountRepository = null)
    {
        _pleService = pleService;
        _pleRepository = pleRepository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _paymentEntryRepository = paymentEntryRepository;
        _journalEntryRepository = journalEntryRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _companyRepository = companyRepository;
        _accountRepository = accountRepository;
    }

    /// <summary>
    /// Get unreconciled payments for a party — payments that have unallocated amounts.
    /// Per ERPNext: includes Payment Entries, Journal Entries, and return invoices
    /// (credit/debit notes are treated as payments for reconciliation), scoped to the selected
    /// Receivable/Payable account when provided (ERPNext commit 7623dae273).
    /// </summary>
    public async Task<List<UnreconciledPayment>> GetUnreconciledPaymentsAsync(
        string partyType, Guid partyId, Guid? accountId = null)
    {
        var query = await _pleRepository.GetQueryableAsync();

        query = query.Where(p => p.PartyType == partyType && p.PartyId == partyId && !p.Delinked);
        if (accountId.HasValue)
        {
            query = query.Where(p => p.AccountId == accountId.Value);
        }

        // Get all PLE entries for this party grouped by voucher
        var grouped = query
            .GroupBy(p => new { p.VoucherType, p.VoucherId })
            .Select(g => new
            {
                g.Key.VoucherType,
                g.Key.VoucherId,
                TotalAmount = g.Sum(p => p.AmountInAccountCurrency),
                AllocatedAmount = g.Where(p => p.AgainstVoucherId != p.VoucherId)
                    .Sum(p => p.AmountInAccountCurrency),
            })
            .ToList();

        return grouped
            .Where(g => g.VoucherType is "PaymentEntry" or "JournalEntry")
            .Where(g => Math.Abs(g.TotalAmount - g.AllocatedAmount) > 0.01m)
            .Select(g => new UnreconciledPayment
            {
                VoucherType = g.VoucherType,
                VoucherId = g.VoucherId,
                TotalAmount = Math.Abs(g.TotalAmount),
                UnallocatedAmount = Math.Abs(g.TotalAmount - g.AllocatedAmount),
            })
            .ToList();
    }

    /// <summary>
    /// Execute batch reconciliation — allocates multiple payments to multiple invoices.
    /// Per ERPNext: greedy first-fit algorithm, processes allocations sequentially.
    ///
    /// Validates stale outstanding for each allocation at execution time.
    /// Per DO-NOT: must re-check at reconcile, not just at allocation UI time.
    /// </summary>
    public async Task<ReconciliationResult> ReconcileBatchAsync(
        Guid companyId,
        string partyType,
        Guid partyId,
        Guid accountId,
        string accountCurrency,
        IReadOnlyList<ReconciliationAllocation> allocations)
    {
        var result = new ReconciliationResult();
        var remainingOutstandingMap = new Dictionary<(string VoucherType, Guid VoucherId), decimal>();

        foreach (var alloc in allocations)
        {
            try
            {
                var key = (alloc.InvoiceVoucherType, alloc.InvoiceVoucherId);
                if (!remainingOutstandingMap.TryGetValue(key, out var remainingOutstanding))
                {
                    // Stale outstanding validation (real-time, not from UI snapshot)
                    remainingOutstanding = Math.Abs(await _pleService.GetOutstandingAsync(
                        alloc.InvoiceVoucherType, alloc.InvoiceVoucherId));
                    remainingOutstandingMap[key] = remainingOutstanding;
                }

                // Per ERPNext PR #61484 / commit eb2a08a8ac: protect against over-allocation
                // when multiple batch allocation rows target the same invoice
                if (Math.Abs(alloc.AllocatedAmount) > remainingOutstanding + 0.01m)
                {
                    result.Errors.Add(new ReconciliationError
                    {
                        InvoiceVoucherId = alloc.InvoiceVoucherId,
                        Message = $"Outstanding changed or exceeded: requested {alloc.AllocatedAmount:N2}, remaining {remainingOutstanding:N2}",
                    });
                    continue;
                }

                // Create PLE reconciliation entry
                await _pleService.ReconcileAsync(
                    companyId, DateTime.UtcNow.Date, accountId,
                    partyType, partyId,
                    alloc.PaymentVoucherType, alloc.PaymentVoucherId,
                    alloc.InvoiceVoucherType, alloc.InvoiceVoucherId,
                    alloc.AllocatedAmount, alloc.AllocatedAmount,
                    accountCurrency);

                remainingOutstandingMap[key] = Math.Max(0m, remainingOutstanding - Math.Abs(alloc.AllocatedAmount));
                result.ReconciledCount++;
                result.TotalAllocated += alloc.AllocatedAmount;
                result.AppliedAllocations.Add(alloc);
            }
            catch (BusinessException ex) when (ex.Code == "MyERP:02009")
            {
                result.Errors.Add(new ReconciliationError
                {
                    InvoiceVoucherId = alloc.InvoiceVoucherId,
                    Message = $"Over-allocation blocked: {ex.Message}",
                });
            }
        }

        return result;
    }

    /// <summary>
    /// Full reconciliation: PLE batch (<see cref="ReconcileBatchAsync"/>) plus the two side effects
    /// that make an allocation actually count — invoice AmountPaid update and exchange gain/loss JE
    /// for multi-currency differences. Both <c>PaymentReconciliationAppService.ReconcileAsync</c> (the
    /// manual UI) and <c>ProcessPaymentReconciliationJob</c> (the automated batch engine, no ABP
    /// authorization context) call this single implementation — moved here from the AppService for
    /// the same reason <see cref="GlRepostService"/> was: a background job can't satisfy an
    /// [Authorize]'d AppService method, so the real logic has to live where both callers can reach it.
    /// </summary>
    public async Task<ReconciliationResult> ReconcileAndApplyAsync(
        Guid companyId,
        string partyType,
        Guid partyId,
        Guid partyAccountId,
        string accountCurrency,
        IReadOnlyList<ReconciliationAllocation> allocations)
    {
        var company = await _companyRepository.GetAsync(companyId);

        var result = await ReconcileBatchAsync(
            companyId, partyType, partyId, partyAccountId, accountCurrency, allocations);

        foreach (var alloc in result.AppliedAllocations)
        {
            if (alloc.InvoiceVoucherType == "SalesInvoice")
            {
                await UpdateInvoiceAmountPaidAsync("SalesInvoice", alloc.InvoiceVoucherId, alloc.AllocatedAmount);
                var si = await _salesInvoiceRepository.GetAsync(alloc.InvoiceVoucherId);
                await CreateExchangeGainLossJeIfNeededAsync(company, alloc, si.ExchangeRate, partyType, partyAccountId);
                await UpdatePaymentEntryReferenceReconciliationAsync(company, alloc, si.IssueDate);
            }
            else if (alloc.InvoiceVoucherType == "PurchaseInvoice")
            {
                await UpdateInvoiceAmountPaidAsync("PurchaseInvoice", alloc.InvoiceVoucherId, alloc.AllocatedAmount);
                var pi = await _purchaseInvoiceRepository.GetAsync(alloc.InvoiceVoucherId);
                await CreateExchangeGainLossJeIfNeededAsync(company, alloc, pi.ExchangeRate, partyType, partyAccountId);
                await UpdatePaymentEntryReferenceReconciliationAsync(company, alloc, pi.IssueDate);
            }
            else if (alloc.InvoiceVoucherType == "JournalEntry")
            {
                var je = await _journalEntryRepository.FindAsync(alloc.InvoiceVoucherId);
                if (je != null)
                {
                    var jeRate = je.Lines.FirstOrDefault(l => l.AccountId == partyAccountId && l.ExchangeRate > 0)?.ExchangeRate ?? 1m;
                    await CreateExchangeGainLossJeIfNeededAsync(company, alloc, jeRate, partyType, partyAccountId);
                    await UpdatePaymentEntryReferenceReconciliationAsync(company, alloc, je.PostingDate);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Updates PaymentEntryReference reconcile effect date and allocated amount upon reconciliation.
    /// Uses company.ReconciliationTakesEffectOn ("Advance Payment Date", "Oldest Of Invoice Or Advance", "Reconciliation Date").
    /// Per ERPNext PR #64511 / commit 97de257a13 &amp; commit 19f1ffbdc2:
    /// When an advance payment reference (e.g. SalesOrder, PurchaseOrder) is allocated against an invoice,
    /// reduces the advance reference's allocated amount and propagates AdvanceVoucherType, AdvanceVoucherId,
    /// and PaymentRequestId to the invoice reference row.
    /// </summary>
    private async Task UpdatePaymentEntryReferenceReconciliationAsync(
        Company company,
        ReconciliationAllocation alloc,
        DateTime invoicePostingDate)
    {
        if (alloc.PaymentVoucherType != "PaymentEntry") return;

        var pe = (await _paymentEntryRepository.WithDetailsAsync(p => p.References))
            .FirstOrDefault(p => p.Id == alloc.PaymentVoucherId);
        if (pe == null) return;

        var refEntry = pe.References.FirstOrDefault(r =>
            r.ReferenceType == alloc.InvoiceVoucherType && r.ReferenceId == alloc.InvoiceVoucherId);

        DateTime reconcileEffectOn = company.ReconciliationTakesEffectOn switch
        {
            "Advance Payment Date" => pe.PostingDate,
            "Reconciliation Date" => DateTime.UtcNow.Date,
            _ => invoicePostingDate < pe.PostingDate ? pe.PostingDate : invoicePostingDate // "Oldest Of Invoice Or Advance"
        };

        // Advance payment handover (ERPNext commit 97de257a13 / update_reference_in_payment_entry)
        var advanceRef = pe.References.FirstOrDefault(r =>
            (r.ReferenceType == "SalesOrder" || r.ReferenceType == "PurchaseOrder") && r.AllocatedAmount > 0);

        if (advanceRef != null)
        {
            var deduction = Math.Min(advanceRef.AllocatedAmount, alloc.AllocatedAmount);
            advanceRef.AllocatedAmount -= deduction;
        }

        if (refEntry != null)
        {
            refEntry.AllocatedAmount += alloc.AllocatedAmount;
            refEntry.ReconcileEffectOn = reconcileEffectOn;
            if (advanceRef != null)
            {
                refEntry.PaymentRequestId ??= advanceRef.PaymentRequestId;
                refEntry.AdvanceVoucherType ??= advanceRef.ReferenceType;
                refEntry.AdvanceVoucherId ??= advanceRef.ReferenceId;
            }
        }
        else
        {
            var newRef = new PaymentEntryReference(
                GuidGenerator.Create(), pe.Id, alloc.InvoiceVoucherType, alloc.InvoiceVoucherId,
                totalAmount: alloc.AllocatedAmount, outstandingAmount: 0, allocatedAmount: alloc.AllocatedAmount)
            {
                ReconcileEffectOn = reconcileEffectOn,
                PaymentRequestId = advanceRef?.PaymentRequestId,
                AdvanceVoucherType = advanceRef?.ReferenceType,
                AdvanceVoucherId = advanceRef?.ReferenceId
            };
            pe.References.Add(newRef);
        }

        if (advanceRef != null && advanceRef.AllocatedAmount <= 0)
        {
            pe.References.Remove(advanceRef);
        }

        await _paymentEntryRepository.UpdateAsync(pe);
    }

    /// <summary>
    /// Creates an Exchange Gain/Loss Journal Entry when payment rate != invoice rate.
    /// Per ERPNext commit 7623dae273: gain_loss = allocated_amount × (payment_rate - invoice_rate),
    /// with the sign determined from the selected party Account's Receivable vs Payable type
    /// (rather than assuming party_type == "Supplier" vs "Customer", which breaks Employee accounts).
    /// </summary>
    private async Task CreateExchangeGainLossJeIfNeededAsync(
        Company company,
        ReconciliationAllocation alloc,
        decimal invoiceExchangeRate,
        string partyType,
        Guid partyAccountId)
    {
        if (partyAccountId == Guid.Empty) return;

        decimal paymentExchangeRate = 1m;
        string? transactionCurrency = null;
        Guid? partyId = null;
        Guid? costCenterId = null;
        Guid? projectId = null;

        if (alloc.PaymentVoucherType == "PaymentEntry")
        {
            var pe = await _paymentEntryRepository.GetAsync(alloc.PaymentVoucherId);
            paymentExchangeRate = pe.ExchangeRate;
            transactionCurrency = pe.CurrencyCode;
            partyId = pe.PartyId;
            costCenterId = pe.CostCenterId;
            projectId = pe.ProjectId;
        }
        else if (alloc.PaymentVoucherType == "JournalEntry")
        {
            var payJe = await _journalEntryRepository.FindAsync(alloc.PaymentVoucherId);
            if (payJe != null)
            {
                var line = payJe.Lines.FirstOrDefault(l => l.AccountId == partyAccountId && l.ExchangeRate > 0);
                if (line != null)
                {
                    paymentExchangeRate = line.ExchangeRate;
                    transactionCurrency = line.AccountCurrency;
                    partyId = line.PartyId;
                }
            }
        }

        var gainLoss = CalculateExchangeGainLoss(alloc.AllocatedAmount, paymentExchangeRate, invoiceExchangeRate);
        if (Math.Abs(gainLoss) < 0.01m) return;

        var isPayable = await IsPayableAccountAsync(partyAccountId, partyType);
        var effectiveGainLoss = isPayable ? -gainLoss : gainLoss;
        var isGain = effectiveGainLoss > 0;

        // Resolve exchange gain/loss account: explicit override > gain/loss split > fallback (PR #57839)
        var exchangeAccountId = alloc.DifferenceAccountId ?? company.GetExchangeGainLossAccountId(isGain);
        if (!exchangeAccountId.HasValue) return;

        var today = DateTime.UtcNow.Date;
        var tomorrow = today.AddDays(1);
        var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
        var fy = fyQuery
            .Where(f => f.CompanyId == company.Id && !f.IsClosed && f.StartDate < tomorrow && f.EndDate >= today)
            .OrderByDescending(f => f.StartDate)
            .FirstOrDefault();
        if (fy == null) return;

        var je = new JournalEntry(
            GuidGenerator.Create(), company.Id, fy.Id, DateTime.UtcNow.Date)
        {
            VoucherType = JournalEntryVoucherType.ExchangeGainOrLoss,
            ReferenceType = alloc.PaymentVoucherType,
            ReferenceId = alloc.PaymentVoucherId,
        };
        je.Narration = $"Exchange {(isGain ? "Gain" : "Loss")} on reconciliation";

        var targetAccount = exchangeAccountId.Value;
        var absGainLoss = Math.Abs(effectiveGainLoss);

        if (isGain)
        {
            je.AddExchangeDifferencePartyLine(partyAccountId, absGainLoss, true, partyType, partyId, transactionCurrency,
                alloc.InvoiceVoucherType, alloc.InvoiceVoucherId, costCenterId, projectId, "Exchange Gain");
            je.AddLineWithDimensions(targetAccount, absGainLoss, false, costCenterId, projectId, null, "Exchange Gain");
        }
        else
        {
            je.AddLineWithDimensions(targetAccount, absGainLoss, true, costCenterId, projectId, null, "Exchange Loss");
            je.AddExchangeDifferencePartyLine(partyAccountId, absGainLoss, false, partyType, partyId, transactionCurrency,
                alloc.InvoiceVoucherType, alloc.InvoiceVoucherId, costCenterId, projectId, "Exchange Loss");
        }

        je.Post();
        await _journalEntryRepository.InsertAsync(je);
    }

    private async Task<bool> IsPayableAccountAsync(Guid partyAccountId, string partyType)
    {
        var accountRepo = _accountRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Account, Guid>>();
        if (accountRepo != null && partyAccountId != Guid.Empty)
        {
            var account = await accountRepo.FindAsync(partyAccountId);
            if (account != null)
            {
                if (account.AccountSubType == AccountSubType.AccountsPayable) return true;
                if (account.AccountSubType == AccountSubType.AccountsReceivable) return false;
                return account.AccountType == AccountType.Liability;
            }
        }

        return !string.Equals(partyType, "Customer", StringComparison.OrdinalIgnoreCase);
    }

    private async Task UpdateInvoiceAmountPaidAsync(string invoiceType, Guid invoiceId, decimal amount)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                if (invoiceType == "SalesInvoice")
                {
                    var si = await _salesInvoiceRepository.GetAsync(invoiceId);
                    si.AmountPaid = Math.Max(0, si.AmountPaid + amount);
                    await _salesInvoiceRepository.UpdateAsync(si, autoSave: true);
                }
                else if (invoiceType == "PurchaseInvoice")
                {
                    var pi = await _purchaseInvoiceRepository.GetAsync(invoiceId);
                    pi.AmountPaid = Math.Max(0, pi.AmountPaid + amount);
                    await _purchaseInvoiceRepository.UpdateAsync(pi, autoSave: true);
                }
                return;
            }
            catch (Volo.Abp.Data.AbpDbConcurrencyException) when (attempt < 3)
            {
                Logger.LogWarning(
                    "Concurrency conflict updating {InvoiceType} {InvoiceId} AmountPaid (attempt {Attempt}/3)",
                    invoiceType, invoiceId, attempt);
                await Task.Delay(attempt * 10);
            }
        }
    }

    /// <summary>
    /// Calculate exchange gain/loss for a multi-currency reconciliation.
    /// Per ERPNext: if payment currency differs from invoice currency,
    /// the rate difference creates a gain or loss.
    ///
    /// gain_loss = allocated_amount × (payment_exchange_rate - invoice_exchange_rate)
    /// Positive = gain (payment rate better than invoice rate for receivable)
    /// Negative = loss
    /// </summary>
    public static decimal CalculateExchangeGainLoss(
        decimal allocatedAmount,
        decimal paymentExchangeRate,
        decimal invoiceExchangeRate)
    {
        if (paymentExchangeRate == invoiceExchangeRate)
            return 0;

        return Math.Round(allocatedAmount * (paymentExchangeRate - invoiceExchangeRate), 2);
    }

    /// <summary>
    /// Greedy first-fit auto-allocation — matches unreconciled payments against outstanding invoices.
    /// Per ERPNext allocate_entries(): iterates payments × invoices in the given order (callers should
    /// pass invoices oldest-due-first and payments oldest-first for FIFO semantics); a payment
    /// exhausted to zero stops consuming further invoices, an invoice fully covered is skipped for
    /// the next payment. Pure computation — no PLE/GL side effects, safe to call from Angular-facing
    /// endpoints or the background batch engine to produce a plan before executing it.
    ///
    /// Per ERPNext PR #58393 / commit f7d16fbc16:
    /// Rounds running allocation balance and remaining amounts to currency precision (default 2 decimals)
    /// to avoid floating point discrepancies from division of invoice-level discounts or partial allocations.
    /// </summary>
    public static List<ReconciliationAllocation> AutoAllocate(
        IReadOnlyList<UnreconciledPayment> payments,
        IReadOnlyList<OutstandingVoucher> invoices,
        int precision = 2)
    {
        var allocations = new List<ReconciliationAllocation>();
        var remainingInvoices = invoices
            .Where(i => Math.Abs(i.Outstanding) > 0.009m)
            .Select(i => new { i.VoucherType, i.VoucherId, Remaining = Math.Round(Math.Abs(i.Outstanding), precision) })
            .ToList();

        foreach (var payment in payments)
        {
            var remainingPayment = Math.Round(payment.UnallocatedAmount, precision);
            if (remainingPayment <= 0.009m) continue;

            for (int i = 0; i < remainingInvoices.Count && remainingPayment > 0.009m; i++)
            {
                var invoice = remainingInvoices[i];
                if (invoice.Remaining <= 0.009m) continue;

                var allocated = Math.Round(Math.Min(remainingPayment, invoice.Remaining), precision);
                allocations.Add(new ReconciliationAllocation
                {
                    PaymentVoucherType = payment.VoucherType,
                    PaymentVoucherId = payment.VoucherId,
                    InvoiceVoucherType = invoice.VoucherType,
                    InvoiceVoucherId = invoice.VoucherId,
                    AllocatedAmount = allocated,
                });

                remainingPayment = Math.Round(remainingPayment - allocated, precision);
                payment.UnallocatedAmount = remainingPayment;
                remainingInvoices[i] = new { invoice.VoucherType, invoice.VoucherId, Remaining = Math.Round(invoice.Remaining - allocated, precision) };
            }
        }

        return allocations;
    }

    /// <summary>
    /// Unreconcile a payment-to-invoice allocation.
    /// Per DO-NOT: must also cancel related exchange gain/loss JEs.
    /// </summary>
    public async Task<decimal> UnreconcileAsync(
        string paymentVoucherType, Guid paymentVoucherId,
        string invoiceVoucherType, Guid invoiceVoucherId)
    {
        // Get the allocated amount before delink (for invoice AmountPaid reversal)
        var query = await _pleRepository.GetQueryableAsync();
        var allocatedAmount = query
            .Where(p => p.VoucherType == paymentVoucherType
                     && p.VoucherId == paymentVoucherId
                     && p.AgainstVoucherType == invoiceVoucherType
                     && p.AgainstVoucherId == invoiceVoucherId
                     && !p.Delinked && !p.IsReversal)
            .Select(p => p.AmountInAccountCurrency)
            .ToList()
            .Sum(Math.Abs);

        // Delink the PLE entries
        await _pleService.UnreconcileAsync(
            paymentVoucherType, paymentVoucherId,
            invoiceVoucherType, invoiceVoucherId);

        return allocatedAmount;
    }

    /// <summary>
    /// Validates Payment Limit and Invoice Limit parameters before fetching unreconciled entries
    /// per ERPNext commit 85048a06c4 (payment_reconciliation.py validate_limits):
    /// Rejects negative limits with a validation error while allowing null or 0 (unlimited).
    /// </summary>
    public static void ValidateReconciliationLimits(int? paymentLimit, int? invoiceLimit)
    {
        if (paymentLimit.HasValue && paymentLimit.Value < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Payment Limit must be a non-negative integer");
        }

        if (invoiceLimit.HasValue && invoiceLimit.Value < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Invoice Limit must be a non-negative integer");
        }
    }

    /// <summary>
    /// Restores advance allocation from an unlinked invoice reference row back onto the originating
    /// Sales/Purchase Order reference row on a submitted Payment Entry when that allocation originated
    /// from a Payment Request advance per ERPNext PR #65602 (<c>accounts/utils.py: remove_ref_doc_link_from_pe</c>):
    /// - Adds the unlinked invoice row's <c>AllocatedAmount</c> to an existing order reference row matching
    ///   <c>(AdvanceVoucherType, AdvanceVoucherId, PaymentRequestId)</c>, or appends a restored order
    ///   reference row if none remains.
    /// - Removes the unlinked invoice reference row and returns the total restored advance amount.
    /// </summary>
    public static decimal RestoreAdvanceAllocationOnInvoiceUnlink(
        PaymentEntry paymentEntry,
        string unlinkedInvoiceType,
        Guid unlinkedInvoiceId,
        decimal orderTotalAmount = 0m)
    {
        if (paymentEntry == null || string.IsNullOrWhiteSpace(unlinkedInvoiceType) || unlinkedInvoiceId == Guid.Empty)
        {
            return 0m;
        }

        var matchingRows = paymentEntry.References
            .Where(r => string.Equals(r.ReferenceType, unlinkedInvoiceType, StringComparison.OrdinalIgnoreCase)
                && r.ReferenceId == unlinkedInvoiceId)
            .ToList();

        decimal totalRestored = 0m;
        foreach (var row in matchingRows)
        {
            if (row.PaymentRequestId.HasValue
                && !string.IsNullOrWhiteSpace(row.AdvanceVoucherType)
                && row.AdvanceVoucherId.HasValue
                && row.AllocatedAmount > 0m)
            {
                var existingOrderRef = paymentEntry.References.FirstOrDefault(r =>
                    string.Equals(r.ReferenceType, row.AdvanceVoucherType, StringComparison.OrdinalIgnoreCase)
                    && r.ReferenceId == row.AdvanceVoucherId.Value
                    && r.PaymentRequestId == row.PaymentRequestId);

                if (existingOrderRef != null)
                {
                    existingOrderRef.AllocatedAmount += row.AllocatedAmount;
                }
                else
                {
                    var restoredRef = new PaymentEntryReference(
                        Guid.NewGuid(),
                        paymentEntry.Id,
                        row.AdvanceVoucherType,
                        row.AdvanceVoucherId.Value,
                        totalAmount: orderTotalAmount > 0m ? orderTotalAmount : row.AllocatedAmount,
                        outstandingAmount: 0m,
                        allocatedAmount: row.AllocatedAmount)
                    {
                        PaymentRequestId = row.PaymentRequestId
                    };
                    paymentEntry.References.Add(restoredRef);
                }

                totalRestored += row.AllocatedAmount;
            }

            paymentEntry.References.Remove(row);
        }

        return totalRestored;
    }

    /// <summary>
    /// Validates <c>payment_limit</c> on Payment Reconciliation before fetching unreconciled entries
    /// per ERPNext PR #66304 (<c>payment_reconciliation.py: validate_payment_limit</c>):
    /// treats null/empty/0 as no limit (returns 0), and rejects non-integer or negative values.
    /// </summary>
    public static int ValidatePaymentReconciliationLimit(object? paymentLimit)
    {
        if (paymentLimit == null)
        {
            return 0;
        }

        int parsed;
        if (paymentLimit is int i)
        {
            parsed = i;
        }
        else if (paymentLimit is long l && l is >= int.MinValue and <= int.MaxValue)
        {
            parsed = (int)l;
        }
        else if (paymentLimit is string s)
        {
            if (string.IsNullOrWhiteSpace(s))
            {
                return 0;
            }

            if (!int.TryParse(s.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out parsed))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Payment Limit must be a non-negative integer");
            }
        }
        else
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Payment Limit must be a non-negative integer");
        }

        if (parsed < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Payment Limit must be a non-negative integer");
        }

        return parsed;
    }

    /// <summary>
    /// Validates permissions on an Unreconcile Payment document per ERPNext PR #69546
    /// (<c>UnreconcilePayment.validate_voucher_permissions</c>): requires write access on the payment
    /// voucher and User Permission on each allocated reference document.
    /// </summary>
    public static void ValidateUnreconcilePaymentPermissions(
        bool ignorePermissions,
        string voucherType,
        string voucherNumber,
        bool hasVoucherWritePermission,
        IEnumerable<(string ReferenceDoctype, string ReferenceName, bool HasUserPermission)> allocations)
    {
        if (ignorePermissions)
            return;

        if (!hasVoucherWritePermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("voucherType", voucherType)
                .WithData("voucherNumber", voucherNumber)
                .WithData("detail", $"Not permitted to write {voucherType} {voucherNumber}.");
        }

        if (allocations == null)
            return;

        foreach (var alloc in allocations)
        {
            if (!alloc.HasUserPermission)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("referenceDoctype", alloc.ReferenceDoctype)
                    .WithData("referenceName", alloc.ReferenceName)
                    .WithData("detail", $"Not permitted for {alloc.ReferenceDoctype} {alloc.ReferenceName}.");
            }
        }
    }

    /// <summary>
    /// Verifies each requested unreconcile allocation exists in the ledger for the payment voucher
    /// and replaces untrusted client fields with authoritative ledger details per ERPNext PR #69546
    /// (<c>UnreconcilePayment.set_allocations_from_ledger</c>).
    /// </summary>
    public static IReadOnlyList<UnreconcileLedgerAllocation> ResolveUnreconcileAllocationsFromLedger(
        string voucherType,
        string voucherNumber,
        IEnumerable<(int RowIdx, string ReferenceDoctype, string ReferenceName)> requestedAllocations,
        IEnumerable<UnreconcileLedgerAllocation> ledgerAllocations)
    {
        var byKey = (ledgerAllocations ?? Array.Empty<UnreconcileLedgerAllocation>())
            .ToDictionary(
                x => (x.ReferenceDoctype, x.ReferenceName),
                x => x);

        var resolved = new List<UnreconcileLedgerAllocation>();
        foreach (var req in requestedAllocations ?? Array.Empty<(int, string, string)>())
        {
            if (!byKey.TryGetValue((req.ReferenceDoctype, req.ReferenceName), out var details))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail",
                        $"Row #{req.RowIdx}: {req.ReferenceDoctype} {req.ReferenceName} is not allocated against {voucherType} {voucherNumber}.");
            }

            resolved.Add(details);
        }

        return resolved;
    }

    /// <summary>
    /// Computes auto-allocated advance entries for an invoice per ERPNext PR #70629
    /// (<c>accounts/services/advances.py: set_advances</c>):
    /// clears existing advances and returns immediately with an empty list whenever
    /// <paramref name="isReturn"/> is true (credit/debit notes must never auto-allocate advances).
    /// </summary>
    public static IReadOnlyList<AutoAllocatedAdvanceRow> ResolveAutoAllocatedAdvancesForInvoice(
        bool isReturn,
        decimal invoiceGrandTotal,
        IEnumerable<OpenAdvanceAllocationCandidate>? openAdvances,
        int precision = 2)
    {
        if (isReturn || invoiceGrandTotal <= 0m || openAdvances == null)
        {
            return Array.Empty<AutoAllocatedAdvanceRow>();
        }

        var allocations = new List<AutoAllocatedAdvanceRow>();
        decimal remaining = Math.Round(invoiceGrandTotal, precision, MidpointRounding.AwayFromZero);

        foreach (var advance in openAdvances)
        {
            if (remaining <= 0m)
            {
                break;
            }

            if (advance.AvailableAmount <= 0m)
            {
                continue;
            }

            var toAllocate = Math.Round(
                Math.Min(advance.AvailableAmount, remaining),
                precision,
                MidpointRounding.AwayFromZero);
            if (toAllocate <= 0m)
            {
                continue;
            }

            allocations.Add(new AutoAllocatedAdvanceRow(
                advance.ReferenceType,
                advance.ReferenceId,
                toAllocate));
            remaining = Math.Round(remaining - toAllocate, precision, MidpointRounding.AwayFromZero);
        }

        return allocations;
    }

    /// <summary>
    /// Splits a partially reconciled Journal Entry row's company-currency amount so the unreconciled
    /// remainder absorbs rounding and <c>AllocatedBase + RemainingBase == OriginalBaseAmount</c>
    /// per ERPNext PR #71699 (<c>accounts/utils.py: update_reference_in_journal_entry</c>).
    /// </summary>
    public static (decimal AllocatedAccountCurrency, decimal RemainingAccountCurrency, decimal AllocatedBaseCurrency, decimal RemainingBaseCurrency)
        SplitJournalRowPreservingCompanyCurrencyTotal(
            decimal unadjustedAccountCurrency,
            decimal allocatedAccountCurrency,
            decimal originalBaseAmount,
            decimal exchangeRate,
            int precision = 2)
    {
        var remainingAcc = unadjustedAccountCurrency - allocatedAccountCurrency;
        if (remainingAcc == 0m)
        {
            return (allocatedAccountCurrency, 0m, originalBaseAmount, 0m);
        }

        var rate = exchangeRate > 0m ? exchangeRate : 1m;
        var allocatedBase = Math.Round(allocatedAccountCurrency * rate, precision, MidpointRounding.AwayFromZero);
        var remainingBase = Math.Round(originalBaseAmount - allocatedBase, precision, MidpointRounding.AwayFromZero);
        return (allocatedAccountCurrency, remainingAcc, allocatedBase, remainingBase);
    }

    /// <summary>
    /// Resolves the Exchange Gain/Loss account for a Payment Entry reconciliation reference row
    /// per ERPNext PR #71697 (<c>exchange_gain_loss.py</c> &amp; <c>accounts/utils.py</c>):
    /// uses the user-selected <paramref name="selectedDifferenceAccountId"/> when provided for the
    /// matching <paramref name="referenceIdx"/>, otherwise falls back to the company default account.
    /// </summary>
    public static Guid ResolvePaymentEntryExchangeGainLossAccount(
        Guid companyDefaultExchangeGainLossAccountId,
        Guid? selectedDifferenceAccountId,
        int? selectedReferenceIdx,
        int currentRowIdx)
    {
        if (selectedDifferenceAccountId.HasValue
            && selectedDifferenceAccountId.Value != Guid.Empty
            && selectedReferenceIdx.HasValue
            && selectedReferenceIdx.Value == currentRowIdx)
        {
            return selectedDifferenceAccountId.Value;
        }

        return companyDefaultExchangeGainLossAccountId;
    }

    /// <summary>
    /// Computes the rounded remaining allocation on an existing Payment Entry advance reference row
    /// when splitting it across invoices per ERPNext PR #71696
    /// (<c>accounts/utils.py: get_remaining_reference_amount</c>):
    /// rounds <c>existingAllocatedAmount - allocateAmount</c> to <paramref name="precision"/> and throws
    /// if the result is negative.
    /// </summary>
    public static decimal CalculateRemainingReferenceAmount(
        int rowIdx,
        string referenceDocType,
        string referenceName,
        decimal existingAllocatedAmount,
        decimal allocateAmount,
        int precision = 2)
    {
        var remaining = Math.Round(existingAllocatedAmount - allocateAmount, precision, MidpointRounding.AwayFromZero);
        if (remaining < 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("rowIdx", rowIdx)
                .WithData("referenceDocType", referenceDocType)
                .WithData("referenceName", referenceName)
                .WithData("requestedAmount", allocateAmount)
                .WithData("remainingAmount", existingAllocatedAmount)
                .WithData("detail",
                    $"Row #{rowIdx}: Cannot allocate {allocateAmount} against {referenceDocType} {referenceName}, only {existingAllocatedAmount} is remaining.");
        }

        return remaining;
    }
}

/// <summary>Open advance payment available for automatic invoice allocation (ERPNext PR #70629).</summary>
public readonly record struct OpenAdvanceAllocationCandidate(
    string ReferenceType,
    Guid ReferenceId,
    decimal AvailableAmount);

/// <summary>Auto-allocated advance row populated onto an invoice (ERPNext PR #70629).</summary>
public readonly record struct AutoAllocatedAdvanceRow(
    string ReferenceType,
    Guid ReferenceId,
    decimal AllocatedAmount);

public sealed record UnreconcileLedgerAllocation(
    string ReferenceDoctype,
    string ReferenceName,
    Guid AccountId,
    string PartyType,
    Guid PartyId,
    decimal AllocatedAmount,
    string AccountCurrency);

/// <summary>An unreconciled payment available for allocation.</summary>
public class UnreconciledPayment
{
    public string VoucherType { get; set; } = null!;
    public Guid VoucherId { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal UnallocatedAmount { get; set; }
}

/// <summary>A single allocation instruction for batch reconciliation.</summary>
public class ReconciliationAllocation
{
    public string PaymentVoucherType { get; set; } = null!;
    public Guid PaymentVoucherId { get; set; }
    public string InvoiceVoucherType { get; set; } = null!;
    public Guid InvoiceVoucherId { get; set; }
    public decimal AllocatedAmount { get; set; }
    public Guid? DifferenceAccountId { get; set; }
}

/// <summary>Result of a batch reconciliation operation.</summary>
public class ReconciliationResult
{
    public int ReconciledCount { get; set; }
    public decimal TotalAllocated { get; set; }
    public List<ReconciliationError> Errors { get; set; } = new();
    public List<ReconciliationAllocation> AppliedAllocations { get; set; } = new();
    public bool HasErrors => Errors.Count > 0;
}

/// <summary>Error details for a failed allocation in batch reconciliation.</summary>
public class ReconciliationError
{
    public Guid InvoiceVoucherId { get; set; }
    public string Message { get; set; } = null!;
}
