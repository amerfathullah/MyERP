using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Closes and reopens a POS shift (ERPNext pos_closing_entry.py + pos_invoice_merge_log.py).
///
/// Sales of a "POS Invoice" profile have no ledger entries until the shift closes: they are merged into
/// consolidated Sales Invoices, which post revenue and cost of sales. Sales already posted when they were rung up ("Sales Invoice"
/// profiles) are never merged, because that would book their revenue twice. Either way, the cash collected
/// is booked here, per payment mode, and the POS Opening Entry is closed.
/// </summary>
public class PosShiftClosingService : DomainService
{
    private const string ClosingVoucher = "PosClosingEntry";
    private const string InvoiceVoucher = "SalesInvoice";

    private readonly IRepository<PosClosingEntry, Guid> _closingRepository;
    private readonly IRepository<PosOpeningEntry, Guid> _openingRepository;
    private readonly IRepository<PosProfile, Guid> _profileRepository;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<ModeOfPayment, Guid> _modeOfPaymentRepository;
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<SerialAndBatchBundle, Guid> _bundleRepository;
    private readonly IRepository<StockLedgerEntry, Guid> _stockLedgerRepository;
    private readonly PosConsolidationService _consolidationService;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;
    private readonly PaymentLedgerService _paymentLedgerService;
    private readonly BinService _binService;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public PosShiftClosingService(
        IRepository<PosClosingEntry, Guid> closingRepository,
        IRepository<PosOpeningEntry, Guid> openingRepository,
        IRepository<PosProfile, Guid> profileRepository,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IRepository<ModeOfPayment, Guid> modeOfPaymentRepository,
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<SerialAndBatchBundle, Guid> bundleRepository,
        IRepository<StockLedgerEntry, Guid> stockLedgerRepository,
        PosConsolidationService consolidationService,
        DocumentPostingOrchestrator postingOrchestrator,
        PaymentLedgerService paymentLedgerService,
        BinService binService,
        IDocumentNumberGenerator numberGenerator)
    {
        _closingRepository = closingRepository;
        _openingRepository = openingRepository;
        _profileRepository = profileRepository;
        _invoiceRepository = invoiceRepository;
        _modeOfPaymentRepository = modeOfPaymentRepository;
        _journalRepository = journalRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _companyRepository = companyRepository;
        _bundleRepository = bundleRepository;
        _stockLedgerRepository = stockLedgerRepository;
        _consolidationService = consolidationService;
        _postingOrchestrator = postingOrchestrator;
        _paymentLedgerService = paymentLedgerService;
        _binService = binService;
        _numberGenerator = numberGenerator;
    }

    /// <summary>
    /// Posted POS sales of a shift that no closing has settled yet. The single definition of
    /// "this shift's invoices" for the closing form, expected amounts, the completeness check and
    /// the opening-entry cancel guard.
    /// </summary>
    public static IQueryable<SalesInvoice> FilterSessionInvoices(
        IQueryable<SalesInvoice> invoices,
        IQueryable<PosClosingEntry> closings,
        PosOpeningEntry opening)
    {
        var companyId = opening.CompanyId;
        var profileId = opening.PosProfileId;
        var openingDate = opening.OpeningDate;

        return invoices.Where(si => si.CompanyId == companyId
            && si.IsPos
            && !si.IsConsolidated
            && (profileId == Guid.Empty || si.PosProfileId == profileId)
            && si.IssueDate >= openingDate
            && si.Status == DocumentStatus.Posted
            && si.ConsolidatedSalesInvoiceId == null
            && !closings.Any(c => c.Status == PosClosingStatus.Submitted
                && c.Invoices.Any(i => i.PosInvoiceId == si.Id)));
    }

    /// <summary>
    /// Checks that must pass before a shift may be closed. These are the cashier's to fix, so they
    /// throw instead of putting the entry in Failed.
    /// </summary>
    public async Task ValidateCanCloseAsync(PosClosingEntry entry)
    {
        var opening = await GetOpeningAsync(entry);
        if (opening.Status != PosOpeningStatus.Open)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PosClosingOpeningNotOpen)
                .WithData("status", opening.Status.ToString());
        }

        if (opening.PosProfileId != Guid.Empty && entry.PosProfileId != Guid.Empty
            && opening.PosProfileId != entry.PosProfileId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "POS Closing Entry POS Profile must match the selected POS Opening Entry.");
        }

        if (opening.UserId != Guid.Empty && entry.UserId != Guid.Empty
            && opening.UserId != entry.UserId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "POS Closing Entry cashier must match the selected POS Opening Entry's cashier.");
        }

        // Consolidated by an earlier version that left the shift open: only the opening needs closing.
        if (entry.ConsolidatedSalesInvoiceId.HasValue)
            return;

        var ids = entry.Invoices.Select(i => i.PosInvoiceId).ToList();
        var invoices = (await _invoiceRepository.GetQueryableAsync())
            .Where(i => ids.Contains(i.Id))
            .ToDictionary(i => i.Id);

        ValidateInvoices(entry, invoices);

        var session = FilterSessionInvoices(
                await _invoiceRepository.GetQueryableAsync(),
                await _closingRepository.GetQueryableAsync(),
                opening)
            .Select(i => i.InvoiceNumber)
            .ToList();
        PosClosingEntry.ValidateSessionInvoicesIncluded(
            invoices.Values.Select(i => i.InvoiceNumber).ToHashSet(), session);
    }

    /// <summary>
    /// Per ERPNext <c>validate_duplicate_pos_invoices</c> / <c>validate_pos_invoices</c>: reports every bad row at once.
    /// </summary>
    private static void ValidateInvoices(PosClosingEntry entry, IReadOnlyDictionary<Guid, SalesInvoice> invoices)
    {
        var errors = new List<string>();
        var seen = new HashSet<Guid>();
        var row = 0;
        foreach (var line in entry.Invoices)
        {
            row++;
            if (!seen.Add(line.PosInvoiceId))
                errors.Add($"Row #{row}: {line.InvoiceNumber} is added more than once");
            else if (!invoices.TryGetValue(line.PosInvoiceId, out var invoice) || invoice.CompanyId != entry.CompanyId)
                errors.Add($"Row #{row}: {line.InvoiceNumber} does not exist");
            else if (invoice.ConsolidatedSalesInvoiceId.HasValue)
                errors.Add($"Row #{row}: {line.InvoiceNumber} is already consolidated");
            else if (!invoice.IsPos || invoice.IsConsolidated)
                errors.Add($"Row #{row}: {line.InvoiceNumber} is not a POS sale");
            else if (invoice.Status != DocumentStatus.Posted)
                errors.Add($"Row #{row}: {line.InvoiceNumber} is not submitted");
            else if (invoice.PosProfileId != entry.PosProfileId && entry.PosProfileId != Guid.Empty)
                errors.Add($"Row #{row}: {line.InvoiceNumber} belongs to another POS Profile");
        }

        if (errors.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PosClosingInvalidInvoices)
                .WithData("detail", string.Join("; ", errors));
        }
    }

    /// <summary>
    /// Submits (or retries) the entry: merges unposted sales, books the collected cash and closes the shift.
    /// Must run in its own transaction so a failure leaves nothing behind.
    /// </summary>
    public async Task CloseShiftAsync(PosClosingEntry entry)
    {
        await ValidateCanCloseAsync(entry);

        if (entry.Status == PosClosingStatus.Draft)
            entry.Submit();
        else if (entry.Status == PosClosingStatus.Failed)
            entry.Retry();

        var opening = await GetOpeningAsync(entry);
        if (!entry.ConsolidatedSalesInvoiceId.HasValue)
        {
            await _postingOrchestrator.ValidatePostingPeriodAsync(entry.CompanyId, entry.PostingDate, ClosingVoucher);

            var ids = entry.Invoices.Select(i => i.PosInvoiceId).ToList();
            var sources = (await _invoiceRepository.GetQueryableAsync()).Where(i => ids.Contains(i.Id)).ToList();
            var alreadyPosted = await GetInvoicesWithLedgerAsync(ids);
            var company = await _companyRepository.GetAsync(entry.CompanyId);

            // Resolved before anything is written: a missing account is the usual reason a close fails.
            var tenders = await ResolveTendersAsync(entry, opening, sources);
            await _postingOrchestrator.ValidateCostOfSalesAccountsAsync(
                entry.CompanyId, InvoiceVoucher, ids.Where(id => !alreadyPosted.Contains(id)).ToList());

            var settlements = new List<Settlement>();
            foreach (var invoice in sources.Where(i => alreadyPosted.Contains(i.Id)))
            {
                settlements.Add(new Settlement(
                    invoice, ResolveReceivableAccount(invoice, company), await GetUnbookedPaymentAsync(invoice), new[] { invoice.Id }));
            }

            settlements.AddRange(await ConsolidateAsync(
                entry, sources.Where(i => !alreadyPosted.Contains(i.Id)).ToList(), company));

            await BookCollectedPaymentsAsync(entry, settlements.Where(s => s.Amount != 0m).ToList(), tenders);

            entry.NetTotal = sources.Sum(i => i.NetTotal);
            entry.TotalTaxes = sources.Sum(i => i.TaxAmount);
        }

        opening.Close(entry.Id);
        await _openingRepository.UpdateAsync(opening);
        await _closingRepository.UpdateAsync(entry, autoSave: true);
    }

    /// <summary>
    /// Cancels a closing: reverses what it posted, detaches the source sales and reopens the shift.
    /// </summary>
    public async Task ReopenShiftAsync(PosClosingEntry entry)
    {
        var opening = await _openingRepository.FindAsync(entry.PosOpeningEntryId);

        // A Failed entry posted nothing and its own shift is still open, so there is nothing to protect.
        if (entry.Status != PosClosingStatus.Failed)
        {
            var hasOtherOpenSession = (await _openingRepository.GetQueryableAsync()).Any(o =>
                o.PosProfileId == entry.PosProfileId
                && o.Status == PosOpeningStatus.Open
                && o.Id != entry.PosOpeningEntryId);
            if (hasOtherOpenSession)
            {
                throw new BusinessException(MyERPDomainErrorCodes.PosClosingCancelBlockedByOpenSession)
                    .WithData("posProfileId", entry.PosProfileId);
            }
        }

        var sourceIds = entry.Invoices.Select(i => i.PosInvoiceId).ToHashSet();
        var sources = (await _invoiceRepository.GetQueryableAsync()).Where(i => sourceIds.Contains(i.Id)).ToList();
        var consolidatedIds = sources
            .Where(i => i.ConsolidatedSalesInvoiceId.HasValue)
            .Select(i => i.ConsolidatedSalesInvoiceId!.Value)
            .ToHashSet();
        if (entry.ConsolidatedSalesInvoiceId.HasValue)
            consolidatedIds.Add(entry.ConsolidatedSalesInvoiceId.Value);

        foreach (var consolidatedId in consolidatedIds)
        {
            await UnconsolidateAsync(consolidatedId, sources, sourceIds, entry.TenantId);
        }

        await _postingOrchestrator.ReversePleForDocumentAsync(ClosingVoucher, entry.Id);
        await _postingOrchestrator.ReverseGlForDocumentAsync(ClosingVoucher, entry.Id);

        entry.ConsolidatedSalesInvoiceId = null;
        entry.Cancel();
        await _closingRepository.UpdateAsync(entry);

        if (opening is { Status: PosOpeningStatus.Closed } && opening.PosClosingEntryId == entry.Id)
        {
            opening.Reopen();
            await _openingRepository.UpdateAsync(opening);
        }
    }

    /// <summary>
    /// Shift takings per payment mode in company currency, change already deducted. Tenders whose mode is
    /// unknown (older sales recorded none) count towards the first opening mode.
    /// </summary>
    public static IReadOnlyList<(Guid ModeOfPaymentId, string ModeName, decimal BaseAmount)> SumTakingsByMode(
        IEnumerable<SalesInvoice> invoices,
        IEnumerable<SalesInvoicePayment> payments,
        IReadOnlyList<PosOpeningPayment> openingModes)
    {
        var paymentsByInvoice = payments.ToLookup(p => p.SalesInvoiceId);
        var totals = new List<(Guid ModeOfPaymentId, string ModeName, decimal BaseAmount)>();
        foreach (var invoice in invoices)
        {
            var rate = invoice.ExchangeRate > 0 ? invoice.ExchangeRate : 1m;
            foreach (var tender in GetNetTenders(invoice, paymentsByInvoice[invoice.Id], openingModes))
            {
                var index = totals.FindIndex(t => t.ModeOfPaymentId == tender.ModeOfPaymentId);
                if (index < 0)
                    totals.Add((tender.ModeOfPaymentId, tender.ModeName, tender.Amount * rate));
                else
                    totals[index] = totals[index] with { BaseAmount = totals[index].BaseAmount + tender.Amount * rate };
            }
        }

        return totals;
    }

    /// <summary>One invoice's tenders net of change, summing to its <c>AmountPaid</c>.</summary>
    private static List<Tender> GetNetTenders(
        SalesInvoice invoice,
        IEnumerable<SalesInvoicePayment> payments,
        IReadOnlyList<PosOpeningPayment> openingModes)
    {
        var fallback = openingModes.FirstOrDefault();
        var rows = payments.OrderBy(p => p.Idx).Select(p =>
        {
            var openingMode = openingModes.FirstOrDefault(m =>
                    string.Equals(m.ModeName, p.ModeName, StringComparison.OrdinalIgnoreCase))
                ?? fallback;
            return new PosPaymentRow
            {
                InvoiceId = invoice.Id,
                ModeOfPaymentId = p.ModeOfPaymentId ?? openingMode?.ModeOfPaymentId ?? Guid.Empty,
                ModeName = p.ModeOfPaymentId.HasValue ? p.ModeName : openingMode?.ModeName ?? p.ModeName,
                Type = p.Type,
                Amount = p.Amount,
            };
        }).ToList();

        var netByMode = AggregatePaymentsWithChangeDeduction(rows, new[] { (invoice.Id, invoice.ChangeAmount, (Guid?)null) });
        var tenders = netByMode
            .Where(m => m.Value != 0m)
            .Select(m => new Tender(m.Key, rows.First(r => r.ModeOfPaymentId == m.Key).ModeName, m.Value))
            .ToList();

        // Whatever the rows do not explain (no rows at all, or a payment edited later) goes to the first mode.
        var unexplained = invoice.AmountPaid - tenders.Sum(t => t.Amount);
        if (unexplained != 0m)
        {
            var modeId = fallback?.ModeOfPaymentId ?? Guid.Empty;
            var index = tenders.FindIndex(t => t.ModeOfPaymentId == modeId);
            if (index < 0)
                tenders.Add(new Tender(modeId, fallback?.ModeName ?? string.Empty, unexplained));
            else
                tenders[index] = tenders[index] with { Amount = tenders[index].Amount + unexplained };
        }

        return tenders;
    }

    private async Task<PosOpeningEntry> GetOpeningAsync(PosClosingEntry entry) =>
        await _openingRepository.FindAsync(entry.PosOpeningEntryId)
        ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
            .WithData("detail", "The POS Opening Entry of this closing no longer exists.");

    /// <summary>Invoices whose own GL is posted and not reversed.</summary>
    private async Task<HashSet<Guid>> GetInvoicesWithLedgerAsync(List<Guid> invoiceIds)
    {
        var journals = (await _journalRepository.GetQueryableAsync())
            .Where(j => j.ReferenceType == InvoiceVoucher
                && j.ReferenceId != null
                && invoiceIds.Contains(j.ReferenceId.Value)
                && j.Status == DocumentStatus.Posted)
            .Select(j => new { j.Id, j.ReferenceId, j.VoucherType, j.ReversalOfId })
            .ToList();
        var reversed = journals.Where(j => j.ReversalOfId.HasValue).Select(j => j.ReversalOfId!.Value).ToHashSet();
        return journals
            .Where(j => j.VoucherType != JournalEntryVoucherType.Reversal && !reversed.Contains(j.Id))
            .Select(j => j.ReferenceId!.Value)
            .ToHashSet();
    }

    /// <summary>
    /// Counter payment not in the payment ledger yet: what the invoice says is paid, less what the
    /// ledger already settled (e.g. a Payment Entry raised against it).
    /// </summary>
    private async Task<decimal> GetUnbookedPaymentAsync(SalesInvoice invoice)
    {
        var outstanding = await _paymentLedgerService.GetOutstandingAsync(InvoiceVoucher, invoice.Id);
        var settled = invoice.GrandTotal - outstanding;
        if (invoice.IsReturn && invoice.AmountPaid < 0m)
        {
            return Math.Clamp(invoice.AmountPaid - settled, Math.Min(outstanding, 0m), 0m);
        }
        return Math.Clamp(invoice.AmountPaid - settled, 0m, Math.Max(outstanding, 0m));
    }

    private static Guid ResolveReceivableAccount(SalesInvoice invoice, Company company) =>
        invoice.DebitToAccountId != Guid.Empty
            ? invoice.DebitToAccountId
            : company.DefaultReceivableAccountId
                ?? throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                    .WithData("reason", "No receivable account configured. Set Default Receivable Account in Company settings.");

    private async Task<List<Settlement>> ConsolidateAsync(PosClosingEntry entry, List<SalesInvoice> sources, Company company)
    {
        var settlements = new List<Settlement>();
        var profile = await _profileRepository.FindAsync(entry.PosProfileId);
        var sourceById = sources.ToDictionary(i => i.Id);

        var plan = await _consolidationService.ConsolidateAsync(sourceById.Keys.ToList(), entry.CompanyId, entry.PostingDate);
        foreach (var merged in plan)
        {
            var consolidated = new SalesInvoice(
                GuidGenerator.Create(), merged.CompanyId, merged.CustomerId,
                await _numberGenerator.GenerateAsync(InvoiceVoucher, entry.CompanyId),
                merged.PostingDate, entry.TenantId)
            {
                CurrencyCode = merged.CurrencyCode,
                ExchangeRate = merged.ExchangeRate,
                DueDate = merged.PostingDate,
                IsPos = true,
                IsConsolidated = true,
                PosProfileId = entry.PosProfileId,
                CostCenterId = merged.CostCenterId,
                ProjectId = merged.ProjectId ?? profile?.ProjectId,
                IsReturn = merged.IsReturn,
                ReturnAgainstId = await ResolveConsolidatedReturnAgainstAsync(merged),
                IsSubmitToLhdn = !merged.IsReportedToLhdn,
            };
            consolidated.DebitToAccountId = ResolveReceivableAccount(consolidated, company);

            foreach (var item in merged.Items)
                consolidated.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom);

            consolidated.AmountPaid = merged.AmountPaid;
            consolidated.LoyaltyPointsRedeemed = merged.LoyaltyPointsRedeemed;
            consolidated.LoyaltyRedemptionAmount = merged.LoyaltyRedemptionAmount;
            consolidated.LoyaltyProgramId = merged.LoyaltyProgramId;
            consolidated.Submit();
            consolidated.Post();
            await _invoiceRepository.InsertAsync(consolidated, autoSave: true);

            LoyaltyRedemptionGlSpec? loyaltyRedemption = null;
            if (!consolidated.IsReturn && consolidated.LoyaltyRedemptionAmount > 0m)
            {
                Guid? expenseAccountId = null;
                Guid? costCenterId = null;
                if (consolidated.LoyaltyProgramId.HasValue && LazyServiceProvider != null)
                {
                    var programRepo = LazyServiceProvider.LazyGetService<IRepository<LoyaltyProgram, Guid>>();
                    if (programRepo != null)
                    {
                        var program = await programRepo.FindAsync(consolidated.LoyaltyProgramId.Value);
                        expenseAccountId = program?.ExpenseAccountId;
                        costCenterId = program?.CostCenterId;
                    }
                }
                expenseAccountId ??= company.DefaultExpenseAccountId;
                if (expenseAccountId.HasValue && expenseAccountId.Value != Guid.Empty)
                {
                    loyaltyRedemption = new LoyaltyRedemptionGlSpec(
                        expenseAccountId.Value,
                        consolidated.LoyaltyRedemptionAmount,
                        consolidated.CostCenterId ?? costCenterId);
                }
            }

            await _postingOrchestrator.PostSalesInvoiceAsync(
                consolidated,
                consolidated.DebitToAccountId,
                dueDate: consolidated.DueDate,
                accountCurrency: consolidated.CurrencyCode,
                exchangeRate: consolidated.ExchangeRate,
                loyaltyRedemption: loyaltyRedemption);

            // The goods left when each sale was rung up, so the stock ledger has them under the sales.
            await _postingOrchestrator.PostCostOfSalesFromLedgerAsync(
                consolidated, consolidated.InvoiceNumber, consolidated.ProjectId, merged.SourceInvoiceIds);

            foreach (var sourceId in merged.SourceInvoiceIds)
            {
                var source = sourceById[sourceId];
                source.ConsolidatedSalesInvoiceId = consolidated.Id;
                await _invoiceRepository.UpdateAsync(source);
            }

            await MoveBundlesAsync(merged.SourceInvoiceIds, consolidated.Id);

            entry.ConsolidatedSalesInvoiceId ??= consolidated.Id;
            settlements.Add(new Settlement(
                consolidated, consolidated.DebitToAccountId, consolidated.AmountPaid, merged.SourceInvoiceIds));
        }

        // Flush so the payment ledger sees the new invoices' outstanding.
        await _closingRepository.UpdateAsync(entry, autoSave: true);
        return settlements;
    }

    /// <summary>A consolidated credit note reverses the consolidated invoice its original sale was merged into.</summary>
    private async Task<Guid?> ResolveConsolidatedReturnAgainstAsync(ConsolidationResult merged)
    {
        if (!merged.IsReturn || !merged.ReturnAgainstId.HasValue)
            return null;

        var original = await _invoiceRepository.FindAsync(merged.ReturnAgainstId.Value);
        return original?.ConsolidatedSalesInvoiceId ?? merged.ReturnAgainstId;
    }

    /// <summary>Serial and batch bundles follow the sale into the consolidated invoice (PR #64756).</summary>
    private async Task MoveBundlesAsync(List<Guid> sourceIds, Guid consolidatedId)
    {
        var bundles = (await _bundleRepository.GetQueryableAsync())
            .Where(b => (b.VoucherType == InvoiceVoucher || b.VoucherType == "POS Invoice") && sourceIds.Contains(b.VoucherId))
            .ToList();
        foreach (var bundle in bundles)
        {
            bundle.VoucherType = InvoiceVoucher;
            bundle.VoucherId = consolidatedId;
            await _bundleRepository.UpdateAsync(bundle);
        }
    }

    /// <summary>
    /// Works out, per source invoice, how its payment splits over payment modes and which account each
    /// mode debits (POS Profile payment method first, then the Mode of Payment default).
    /// </summary>
    private async Task<TenderPlan> ResolveTendersAsync(
        PosClosingEntry entry, PosOpeningEntry opening, List<SalesInvoice> sources)
    {
        var sourceIds = sources.Select(i => i.Id).ToList();
        var payments = (await _invoiceRepository.GetQueryableAsync())
            .Where(i => sourceIds.Contains(i.Id))
            .SelectMany(i => i.Payments)
            .ToLookup(p => p.SalesInvoiceId);

        var tendersByInvoice = sources
            .Where(i => i.AmountPaid != 0m)
            .ToDictionary(i => i.Id, i => GetNetTenders(i, payments[i.Id], opening.Payments));

        var profile = (await _profileRepository.WithDetailsAsync(p => p.PaymentMethods))
            .FirstOrDefault(p => p.Id == entry.PosProfileId);
        var accounts = new Dictionary<Guid, Guid>();
        foreach (var tender in tendersByInvoice.Values.SelectMany(t => t))
        {
            if (accounts.ContainsKey(tender.ModeOfPaymentId))
                continue;

            var accountId = profile?.PaymentMethods.FirstOrDefault(m => m.ModeOfPaymentId == tender.ModeOfPaymentId)?.AccountId;
            if (accountId is null || accountId == Guid.Empty)
                accountId = (await _modeOfPaymentRepository.FindAsync(tender.ModeOfPaymentId))?.DefaultAccountId;

            accounts[tender.ModeOfPaymentId] = accountId
                ?? throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                    .WithData("reason", $"Mode of Payment '{tender.ModeName}' has no account configured for this company.");
        }

        return new TenderPlan(tendersByInvoice, accounts);
    }

    /// <summary>
    /// One journal entry for the shift's takings: DR each payment mode's account, CR receivable per
    /// customer, with a payment ledger row settling each invoice.
    /// </summary>
    private async Task BookCollectedPaymentsAsync(PosClosingEntry entry, List<Settlement> settlements, TenderPlan plan)
    {
        if (settlements.Count == 0)
            return;

        var postingDay = entry.PostingDate.Date;
        var nextDay = postingDay.AddDays(1);
        var fiscalYear = (await _fiscalYearRepository.GetQueryableAsync()).FirstOrDefault(fy =>
                fy.CompanyId == entry.CompanyId
                && !fy.IsClosed
                && fy.StartDate < nextDay
                && fy.EndDate >= postingDay)
            ?? throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", postingDay.ToString("yyyy-MM-dd"))
                .WithData("companyId", entry.CompanyId);

        var journal = new JournalEntry(GuidGenerator.Create(), entry.CompanyId, fiscalYear.Id, entry.PostingDate, entry.TenantId)
        {
            ReferenceType = ClosingVoucher,
            ReferenceId = entry.Id,
        };

        var debits = new Dictionary<Guid, decimal>();
        foreach (var settlement in settlements)
        {
            var invoice = settlement.Invoice;
            var baseAmount = Math.Round(settlement.Amount * invoice.ExchangeRate, 2, MidpointRounding.AwayFromZero);
            if (baseAmount == 0m)
                continue;

            var isRefund = baseAmount < 0m;
            AllocateToAccounts(settlement, baseAmount, plan, debits);
            journal.AddLineWithParty(
                settlement.ReceivableAccountId, Math.Abs(baseAmount), isDebit: isRefund, invoice.CustomerId, "Customer", null,
                isRefund ? $"POS Refund - {invoice.InvoiceNumber}" : $"POS Payment - {invoice.InvoiceNumber}");

            await _paymentLedgerService.ReconcileAsync(
                entry.CompanyId, entry.PostingDate, settlement.ReceivableAccountId,
                "Customer", invoice.CustomerId,
                ClosingVoucher, entry.Id,
                InvoiceVoucher, invoice.Id,
                baseAmount, settlement.Amount, invoice.CurrencyCode, entry.TenantId);
        }

        foreach (var (accountId, amount) in debits)
        {
            // Change can exceed one mode's takings only if tenders were edited; keep the journal valid either way.
            if (amount != 0m)
                journal.AddLine(accountId, Math.Abs(amount), isDebit: amount > 0m, "POS Payment");
        }

        if (journal.Lines.Count == 0)
            return;

        journal.Validate();
        journal.Post();
        await _journalRepository.InsertAsync(journal);
    }

    /// <summary>
    /// Spreads a settlement over its tenders' accounts in proportion to what each mode collected; the last
    /// tender absorbs rounding so debits always equal the receivable credit.
    /// </summary>
    private static void AllocateToAccounts(
        Settlement settlement, decimal baseAmount, TenderPlan plan, Dictionary<Guid, decimal> debits)
    {
        var tenders = settlement.SourceInvoiceIds
            .Where(plan.TendersByInvoice.ContainsKey)
            .SelectMany(id => plan.TendersByInvoice[id])
            .GroupBy(t => plan.AccountByMode[t.ModeOfPaymentId])
            .Select(g => (AccountId: g.Key, Amount: g.Sum(t => t.Amount)))
            .ToList();
        var total = tenders.Sum(t => t.Amount);
        if (tenders.Count == 0 || total == 0m)
            return;

        var remaining = baseAmount;
        for (var i = 0; i < tenders.Count; i++)
        {
            var share = i == tenders.Count - 1
                ? remaining
                : Math.Round(baseAmount * tenders[i].Amount / total, 2, MidpointRounding.AwayFromZero);
            debits[tenders[i].AccountId] = debits.GetValueOrDefault(tenders[i].AccountId) + share;
            remaining -= share;
        }
    }

    private async Task UnconsolidateAsync(
        Guid consolidatedId, List<SalesInvoice> sources, IReadOnlySet<Guid> sourceIds, Guid? tenantId)
    {
        var consolidated = await _invoiceRepository.FindAsync(consolidatedId);
        var linked = sources.Where(i => i.ConsolidatedSalesInvoiceId == consolidatedId).ToList();

        // IsPos tells our merge apart from an LHDN consolidated e-Invoice, which uses the same link and is
        // not ours to cancel (PR #71414: only cancel what this closing created).
        var isOurs = consolidated is { IsPos: true }
            && PosConsolidationService.IsConsolidatedInvoiceMadeByMergeLog(
                consolidated.IsConsolidated, linked.Select(i => i.Id), sourceIds);
        if (!isOurs)
            return;

        if (consolidated!.EInvoiceStatus is EInvoiceStatus.Valid or EInvoiceStatus.Pending)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotCancelInvoiceWithValidEInvoice)
                .WithData("invoiceNumber", consolidated.InvoiceNumber);
        }

        if (consolidated.Status != DocumentStatus.Cancelled)
        {
            consolidated.Cancel();
            await _invoiceRepository.UpdateAsync(consolidated);
            await _postingOrchestrator.ReversePleForDocumentAsync(InvoiceVoucher, consolidatedId);
            await _postingOrchestrator.ReverseGlForDocumentAsync(InvoiceVoucher, consolidatedId);
            await CancelStockLedgerAsync(consolidatedId, tenantId);
        }

        var bundles = (await _bundleRepository.GetQueryableAsync())
            .Where(b => (b.VoucherType == InvoiceVoucher || b.VoucherType == "POS Invoice") && b.VoucherId == consolidatedId)
            .ToList();
        foreach (var bundle in bundles)
        {
            var source = linked.FirstOrDefault(si => si.Items.Any(i => i.ItemId == bundle.ItemId)) ?? linked[0];
            bundle.VoucherType = InvoiceVoucher;
            bundle.VoucherId = source.Id;
            bundle.IsCancelled = false;
            await _bundleRepository.UpdateAsync(bundle);
        }

        foreach (var source in linked)
        {
            source.ConsolidatedSalesInvoiceId = null;
            await _invoiceRepository.UpdateAsync(source);
        }
    }

    private async Task CancelStockLedgerAsync(Guid invoiceId, Guid? tenantId)
    {
        var entries = (await _stockLedgerRepository.GetQueryableAsync())
            .Where(s => s.VoucherType == InvoiceVoucher && s.VoucherId == invoiceId && !s.IsCancelled)
            .ToList();
        foreach (var entry in entries)
        {
            entry.IsCancelled = true;
            await _stockLedgerRepository.UpdateAsync(entry);
            await _binService.ApplyStockMovementAsync(
                entry.ItemId, entry.WarehouseId, -entry.QuantityChange, -entry.StockValue, tenantId);
        }
    }

    /// <summary>
    /// Resolves which payment row change was returned from.
    /// Priority per ERPNext PR #59514 (commit 83904a65a1):
    /// 1. Cash row on the change account
    /// 2. Any row on the change account
    /// 3. Any Cash row
    /// This prevents change deduction from bleeding into other payment modes or multiple cash accounts.
    /// </summary>
    public static PosPaymentRow? GetChangePaymentRow(IEnumerable<PosPaymentRow> rows, Guid? changeAccountId)
    {
        var rowList = rows.ToList();
        var changeAccountRows = changeAccountId.HasValue
            ? rowList.Where(r => r.AccountId == changeAccountId.Value).ToList()
            : new List<PosPaymentRow>();

        return changeAccountRows.FirstOrDefault(r => string.Equals(r.Type, "Cash", StringComparison.OrdinalIgnoreCase))
            ?? changeAccountRows.FirstOrDefault()
            ?? rowList.FirstOrDefault(r => string.Equals(r.Type, "Cash", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Deducts change amount from exactly one payment row per invoice and aggregates by payment mode.
    /// Per ERPNext PR #59514 (commit 83904a65a1).
    /// </summary>
    public static Dictionary<Guid, decimal> AggregatePaymentsWithChangeDeduction(
        IEnumerable<PosPaymentRow> allPaymentRows,
        IEnumerable<(Guid InvoiceId, decimal ChangeAmount, Guid? ChangeAccountId)> invoiceChanges)
    {
        var rowsByInvoice = allPaymentRows
            .GroupBy(r => r.InvoiceId)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var (invoiceId, changeAmount, changeAccountId) in invoiceChanges)
        {
            if (changeAmount <= 0) continue;
            if (!rowsByInvoice.TryGetValue(invoiceId, out var rows) || rows.Count == 0) continue;

            var targetRow = GetChangePaymentRow(rows, changeAccountId);
            if (targetRow != null)
            {
                targetRow.Amount -= changeAmount;
            }
        }

        var amountByMode = new Dictionary<Guid, decimal>();
        foreach (var row in rowsByInvoice.Values.SelectMany(rows => rows))
        {
            amountByMode[row.ModeOfPaymentId] = amountByMode.GetValueOrDefault(row.ModeOfPaymentId) + row.Amount;
        }

        return amountByMode;
    }

    private sealed record Tender(Guid ModeOfPaymentId, string ModeName, decimal Amount);

    private sealed record TenderPlan(
        IReadOnlyDictionary<Guid, List<Tender>> TendersByInvoice,
        IReadOnlyDictionary<Guid, Guid> AccountByMode);

    /// <summary>A posted invoice and the counter payment still to be booked against it (invoice currency).</summary>
    private sealed record Settlement(
        SalesInvoice Invoice, Guid ReceivableAccountId, decimal Amount, IReadOnlyList<Guid> SourceInvoiceIds);
}

/// <summary>An individual payment row for POS shift reconciliation (ERPNext PR #59514).</summary>
public class PosPaymentRow
{
    public Guid InvoiceId { get; set; }
    public Guid ModeOfPaymentId { get; set; }
    public string ModeName { get; set; } = null!;
    public Guid? AccountId { get; set; }
    public string Type { get; set; } = "Cash"; // "Cash", "Bank", etc.
    public decimal Amount { get; set; }
}
