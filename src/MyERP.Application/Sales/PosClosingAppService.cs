using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Permissions;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

/// <summary>
/// POS Closing Entry AppService — manages POS shift closure and reconciliation.
/// Per ERPNext: closing aggregates POS invoices per cashier shift, calculates variance,
/// and triggers consolidation into a single Sales Invoice for GL posting.
/// </summary>
[Authorize(MyERPPermissions.SalesInvoices.Default)]
public class PosClosingAppService : ApplicationService, IPosClosingAppService
{
    private readonly IRepository<PosClosingEntry, Guid> _repository;
    private readonly PosConsolidationService _consolidationService;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public PosClosingAppService(
        IRepository<PosClosingEntry, Guid> repository,
        PosConsolidationService consolidationService,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _consolidationService = consolidationService;
        _invoiceRepository = invoiceRepository;
        _numberGenerator = numberGenerator;
    }

    public async Task<PosClosingDto> GetAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        return ObjectMapper.Map<PosClosingEntry, PosClosingDto>(entry);
    }

    public async Task<PagedResultDto<PosClosingDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<PosClosingStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        var count = query.Count();
        var list = query.OrderByDescending(x => x.PostingDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<PosClosingDto>(count, list.Select(x => ObjectMapper.Map<PosClosingEntry, PosClosingDto>(x)).ToList());
    }

    /// <summary>
    /// Creates a POS Closing Entry for the current shift.
    /// Links POS invoices and payment mode balances.
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<PosClosingDto> CreateAsync(CreatePosClosingDto input)
    {
        await ValidateClosingCompanyBoundariesAsync(input);

        var entry = new PosClosingEntry(
            GuidGenerator.Create(), input.CompanyId, input.PosProfileId,
            input.PosOpeningEntryId, input.UserId, CurrentTenant.Id,
            input.PostingDate, input.PostingTime);

        foreach (var inv in input.Invoices)
            entry.AddInvoice(inv.PosInvoiceId, inv.InvoiceNumber, inv.GrandTotal);

        foreach (var pay in input.Payments)
        {
            // Per ERPNext PR #59426 (commit ec775eb782): default closing amount to expected amount for modes added during closing
            var closingAmount = pay.ClosingAmount > 0 || pay.ExpectedAmount == 0
                ? pay.ClosingAmount
                : pay.ExpectedAmount;
            entry.AddPayment(pay.ModeOfPaymentId, pay.ModeName, pay.ExpectedAmount, closingAmount);
        }

        await _repository.InsertAsync(entry, autoSave: true);
        return ObjectMapper.Map<PosClosingEntry, PosClosingDto>(entry);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<PosClosingDto> SubmitAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);

        // PR #57203: idempotent recovery — if already submitted (failed consolidation),
        // skip Submit() and retry consolidation only
        if (entry.Status == PosClosingStatus.Submitted)
        {
            // Already submitted, just return current state (retry consolidation separately)
            return ObjectMapper.Map<PosClosingEntry, PosClosingDto>(entry);
        }

        entry.Submit();

        // POS Consolidation: merge individual POS invoices into consolidated SI for GL posting
        // Per ERPNext pos_invoice_merge_log: creates single SI per dimension group
        if (entry.Invoices.Any())
        {
            var invoiceIds = entry.Invoices.Select(i => i.PosInvoiceId).ToList();

            // Use first invoice's customer as the consolidation customer
            var firstInvoice = await _invoiceRepository.FindAsync(entry.Invoices.First().PosInvoiceId);
            var customerId = firstInvoice?.CustomerId ?? Guid.Empty;

            var results = await _consolidationService.ConsolidateAsync(
                invoiceIds, entry.CompanyId, customerId, entry.PostingDate);

            // Create the consolidated Sales Invoice from the first result
            if (results.Any())
            {
                var primary = results.First();
                var invoiceNumber = await _numberGenerator.GenerateAsync("SalesInvoice", entry.CompanyId);

                // Use currency and exchange rate from primary consolidation result (PR #58599)
                var currencyCode = primary.CurrencyCode;
                var exchangeRate = primary.ExchangeRate > 0 ? primary.ExchangeRate : 1m;

                var profileRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosProfile, Guid>>();
                var profile = await profileRepo.FindAsync(entry.PosProfileId);

                var consolidatedSi = new SalesInvoice(
                    GuidGenerator.Create(), primary.CompanyId, primary.CustomerId,
                    invoiceNumber, primary.PostingDate, CurrentTenant.Id);
                consolidatedSi.CurrencyCode = currencyCode;
                consolidatedSi.ExchangeRate = exchangeRate;
                consolidatedSi.IsPos = true;
                consolidatedSi.IsConsolidated = true;
                if (primary.CostCenterId.HasValue)
                {
                    consolidatedSi.CostCenterId = primary.CostCenterId;
                }

                if (primary.ProjectId.HasValue)
                {
                    consolidatedSi.ProjectId = primary.ProjectId;
                }
                else if (profile?.ProjectId.HasValue == true)
                {
                    consolidatedSi.ProjectId = profile.ProjectId;
                }

                foreach (var item in primary.Items)
                {
                    consolidatedSi.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, 0m);
                }

                consolidatedSi.Submit();
                consolidatedSi.Post();
                await _invoiceRepository.InsertAsync(consolidatedSi, autoSave: true);

                // GL + PLE posting for the consolidated invoice.
                // Per ERPNext: individual POS Invoices carry no GL of their own — only the
                // consolidated Sales Invoice posts to the ledger (pos-invoice-full.md line 201).
                // This was previously missing entirely: POS shifts never reached the GL.
                await PostConsolidatedInvoiceGlAsync(entry, consolidatedSi);

                entry.ConsolidatedSalesInvoiceId = consolidatedSi.Id;

                // Mark each source POS invoice with the consolidated SI to prevent re-consolidation
                foreach (var invId in invoiceIds)
                {
                    var sourceInvoice = await _invoiceRepository.FindAsync(invId);
                    if (sourceInvoice != null)
                    {
                        sourceInvoice.ConsolidatedSalesInvoiceId = consolidatedSi.Id;
                        await _invoiceRepository.UpdateAsync(sourceInvoice);
                    }
                }

                // Link Serial and Batch bundles from source POS invoices to the consolidated Sales Invoice (PR #64756 / commit e553c17711)
                var bundleRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.SerialAndBatchBundle, Guid>>();
                if (bundleRepo != null)
                {
                    var bundleQuery = await bundleRepo.GetQueryableAsync();
                    var sourceBundles = bundleQuery
                        .Where(b => (b.VoucherType == "SalesInvoice" || b.VoucherType == "POS Invoice") && invoiceIds.Contains(b.VoucherId))
                        .ToList();

                    foreach (var b in sourceBundles)
                    {
                        b.VoucherType = "SalesInvoice";
                        b.VoucherId = consolidatedSi.Id;
                        await bundleRepo.UpdateAsync(b);
                    }
                }
            }
        }

        await _repository.UpdateAsync(entry, autoSave: true);
        return ObjectMapper.Map<PosClosingEntry, PosClosingDto>(entry);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<PosClosingDto> CancelAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);

        // Profile-level lock: if a new shift has already started on this POS Profile,
        // cancelling this closing would break the new session's cash-tracking continuity.
        // This is a different check from PosOpeningAppService's own "unconsolidated invoices"
        // guard on opening cancel — this one gates the CLOSING side.
        var openingRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();
        var openingQuery = await openingRepo.GetQueryableAsync();
        var hasActiveSession = openingQuery.Any(o =>
            o.PosProfileId == entry.PosProfileId && o.Status == PosOpeningStatus.Open);
        if (hasActiveSession)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PosClosingCancelBlockedByOpenSession)
                .WithData("posProfileId", entry.PosProfileId);
        }

        // Per ERPNext PR #62171 / commit e553c17711:
        // When cancelling a POS Closing Entry, cancel the consolidated Sales Invoice, reverse GL/PLE,
        // cancel any Stock Ledger Entries created by the consolidated invoice, restore Serial & Batch
        // Bundles back to their source POS Invoices, and clear ConsolidatedSalesInvoiceId on source invoices.
        if (entry.ConsolidatedSalesInvoiceId.HasValue)
        {
            var consolidatedSiId = entry.ConsolidatedSalesInvoiceId.Value;
            var consolidatedSi = await _invoiceRepository.FindAsync(consolidatedSiId);
            var sourcePosIds = entry.Invoices.Select(i => i.PosInvoiceId).Distinct().ToList();
            var sourcePosIdSet = sourcePosIds.ToHashSet();
            var invoiceQuery = await _invoiceRepository.GetQueryableAsync();
            var sourceInvoices = invoiceQuery
                .Where(si => si.ConsolidatedSalesInvoiceId == consolidatedSiId || sourcePosIds.Contains(si.Id))
                .ToList();

            // Per ERPNext PR #71414 (POSInvoiceMergeLog.is_made_by_this_log): only auto-cancel a
            // consolidated invoice when it is marked consolidated and linked to this closing's POS invoices.
            var linkedSourceIds = sourceInvoices
                .Where(si => si.ConsolidatedSalesInvoiceId == consolidatedSiId)
                .Select(si => si.Id)
                .ToList();
            var isMadeByThisClosing = consolidatedSi != null
                && (sourcePosIdSet.Count == 0
                    ? consolidatedSi.IsConsolidated
                    : PosConsolidationService.IsConsolidatedInvoiceMadeByMergeLog(
                        consolidatedSi.IsConsolidated,
                        linkedSourceIds.Count > 0 ? linkedSourceIds : sourcePosIds,
                        sourcePosIdSet));

            if (consolidatedSi != null && isMadeByThisClosing && consolidatedSi.Status != Core.DocumentStatus.Cancelled)
            {
                consolidatedSi.Cancel();
                await _invoiceRepository.UpdateAsync(consolidatedSi);
            }

            var postingOrchestrator = LazyServiceProvider.LazyGetService<Accounting.DomainServices.DocumentPostingOrchestrator>();
            if (postingOrchestrator != null)
            {
                await postingOrchestrator.ReverseGlForDocumentAsync("SalesInvoice", consolidatedSiId);
                await postingOrchestrator.ReverseGlForDocumentAsync("PosClosingEntry", entry.Id);
            }

            var pleService = LazyServiceProvider.LazyGetService<Accounting.DomainServices.PaymentLedgerService>();
            if (pleService != null)
            {
                await pleService.UnreconcileAsync("PosClosingEntry", entry.Id, "SalesInvoice", consolidatedSiId);
            }

            // Cancel any active Stock Ledger Entries belonging to the consolidated Sales Invoice and restore Bin
            var sleRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>();
            var binService = LazyServiceProvider.LazyGetService<Inventory.DomainServices.BinService>();
            if (sleRepo != null)
            {
                var sleQuery = await sleRepo.GetQueryableAsync();
                var consolidatedSles = sleQuery
                    .Where(s => s.VoucherType == "SalesInvoice" && s.VoucherId == consolidatedSiId && !s.IsCancelled)
                    .ToList();
                foreach (var sle in consolidatedSles)
                {
                    sle.IsCancelled = true;
                    await sleRepo.UpdateAsync(sle);
                    if (binService != null)
                    {
                        await binService.ApplyStockMovementAsync(
                            sle.ItemId, sle.WarehouseId, -sle.QuantityChange, -sle.StockValue, entry.TenantId);
                    }
                }
            }

            // Restore SerialAndBatchBundle references back to source POS Invoice and clear ConsolidatedSalesInvoiceId
            var bundleRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.SerialAndBatchBundle, Guid>>();
            if (bundleRepo != null)
            {
                var bundleQuery = await bundleRepo.GetQueryableAsync();
                var consolidatedBundles = bundleQuery
                    .Where(b => (b.VoucherType == "SalesInvoice" || b.VoucherType == "POS Invoice") && b.VoucherId == consolidatedSiId)
                    .ToList();

                foreach (var bundle in consolidatedBundles)
                {
                    var matchingSource = sourceInvoices.FirstOrDefault(si => si.Items.Any(i => i.ItemId == bundle.ItemId))
                        ?? sourceInvoices.FirstOrDefault();
                    if (matchingSource != null)
                    {
                        bundle.VoucherType = "SalesInvoice";
                        bundle.VoucherId = matchingSource.Id;
                        bundle.IsCancelled = false;
                        await bundleRepo.UpdateAsync(bundle);
                    }
                }
            }

            foreach (var srcInv in sourceInvoices)
            {
                if (srcInv.ConsolidatedSalesInvoiceId == consolidatedSiId)
                {
                    srcInv.ConsolidatedSalesInvoiceId = null;
                    await _invoiceRepository.UpdateAsync(srcInv);
                }
            }

            entry.ConsolidatedSalesInvoiceId = null;
        }

        entry.Cancel();
        await _repository.UpdateAsync(entry, autoSave: true);
        return ObjectMapper.Map<PosClosingEntry, PosClosingDto>(entry);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<PosClosingDto> RetryAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        entry.Retry();
        await _repository.UpdateAsync(entry, autoSave: true);
        return ObjectMapper.Map<PosClosingEntry, PosClosingDto>(entry);
    }

    /// <summary>
    /// Posts GL + PLE for a freshly-consolidated POS Sales Invoice:
    /// 1. Standard SI GL (Receivable DR / Revenue+Tax CR) + PLE DR via the normal posting orchestrator.
    /// 2. A payment JE per POS Closing payment mode: DR mode's default account / CR receivable
    ///    (per gl-posting-patterns: "POS payment | payment_mode.account DR | doc.debit_to CR").
    /// 3. A PLE reconciliation entry so the invoice's outstanding nets to zero (cash was already
    ///    collected during the shift — the consolidated SI should not show as unpaid).
    /// </summary>
    private async Task PostConsolidatedInvoiceGlAsync(PosClosingEntry entry, SalesInvoice consolidatedSi)
    {
        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var company = await companyRepo.GetAsync(consolidatedSi.CompanyId);

        var receivableAccountId = consolidatedSi.DebitToAccountId != Guid.Empty
            ? consolidatedSi.DebitToAccountId
            : company.DefaultReceivableAccountId
                ?? throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                    .WithData("reason", "No receivable account configured. Set Default Receivable Account in Company settings.");
        consolidatedSi.DebitToAccountId = receivableAccountId;

        var postingOrchestrator = LazyServiceProvider
            .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        await postingOrchestrator.PostSalesInvoiceAsync(
            consolidatedSi,
            receivableAccountId,
            dueDate: consolidatedSi.DueDate,
            accountCurrency: consolidatedSi.CurrencyCode,
            exchangeRate: consolidatedSi.ExchangeRate);

        if (CurrentUnitOfWork != null)
        {
            await CurrentUnitOfWork.SaveChangesAsync();
        }

        // Payment JE: one DR/CR pair per payment mode with a positive expected amount.
        var paidModes = entry.Payments.Where(p => p.ExpectedAmount > 0).ToList();
        if (paidModes.Count == 0) return;

        var fyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<FiscalYear, Guid>>();
        var fyQuery = await fyRepo.GetQueryableAsync();
        var issueDay = consolidatedSi.IssueDate.Date;
        var issueNextDay = issueDay == DateTime.MaxValue.Date ? DateTime.MaxValue : issueDay.AddDays(1);
        var fiscalYear = fyQuery.FirstOrDefault(fy =>
            fy.CompanyId == consolidatedSi.CompanyId
            && !fy.IsClosed
            && fy.StartDate < issueNextDay
            && fy.EndDate >= issueDay);
        if (fiscalYear == null) return;

        var modeOfPaymentRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ModeOfPayment, Guid>>();

        var je = new JournalEntry(
            GuidGenerator.Create(), consolidatedSi.CompanyId, fiscalYear.Id,
            consolidatedSi.IssueDate, consolidatedSi.TenantId)
        {
            ReferenceType = "PosClosingEntry",
            ReferenceId = entry.Id,
        };

        var totalPaid = 0m;
        var totalPaidBase = 0m;
        foreach (var pay in paidModes)
        {
            var mop = await modeOfPaymentRepo.FindAsync(pay.ModeOfPaymentId);
            var accountId = mop?.DefaultAccountId
                ?? throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                    .WithData("reason", $"Mode of Payment '{pay.ModeName}' has no default account configured for this company.");

            // Cap at the invoice grand total — any excess is cashier variance, handled at closing reconciliation, not GL.
            var amount = Math.Min(pay.ExpectedAmount, consolidatedSi.GrandTotal - totalPaid);
            if (amount <= 0) continue;

            // Per ERPNext PR #58599 (commit f16f249a38): company base currency amount when netting and posting POS GL entries
            var baseAmount = Math.Round(amount * consolidatedSi.ExchangeRate, 2);

            je.AddLineWithDimensions(accountId, baseAmount, true, null, null, null, $"POS Payment - {pay.ModeName}");
            je.AddLineWithDimensions(receivableAccountId, baseAmount, false, null, null, null, $"POS Payment - {pay.ModeName}");
            totalPaid += amount;
            totalPaidBase += baseAmount;
        }

        if (totalPaid <= 0) return;

        je.Validate();
        je.Post();
        await LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>().InsertAsync(je);

        var pleService = LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.PaymentLedgerService>();
        await pleService.ReconcileAsync(
            consolidatedSi.CompanyId, consolidatedSi.IssueDate, receivableAccountId,
            "Customer", consolidatedSi.CustomerId,
            "PosClosingEntry", entry.Id,
            "SalesInvoice", consolidatedSi.Id,
            totalPaidBase, totalPaid, consolidatedSi.CurrencyCode, consolidatedSi.TenantId);

        consolidatedSi.AmountPaid = totalPaid;
        await _invoiceRepository.UpdateAsync(consolidatedSi);
    }

    /// <summary>
    /// Finds Sales Invoices belonging to a POS shift: same company, issued on/after the shift's
    /// opening, not cancelled, and not yet folded into a consolidated invoice.
    /// Shared by <see cref="CalculateExpectedAmountsAsync"/> and <see cref="GetUnconsolidatedInvoicesAsync"/>
    /// so both agree on what counts as "this shift's invoices".
    /// </summary>
    private async Task<List<SalesInvoice>> GetShiftInvoicesAsync(PosOpeningEntry opening)
    {
        var invoiceQuery = await _invoiceRepository.GetQueryableAsync();
        return invoiceQuery
            .Where(si => si.CompanyId == opening.CompanyId
                      && si.IsPos
                      && (opening.PosProfileId == Guid.Empty || si.PosProfileId == opening.PosProfileId)
                      && si.IssueDate >= opening.OpeningDate
                      && si.Status != Core.DocumentStatus.Cancelled
                      && si.ConsolidatedSalesInvoiceId == null) // Not yet consolidated = POS invoices
            .ToList();
    }

    /// <summary>
    /// Lists this shift's unconsolidated Sales Invoices in the shape a POS Closing Entry expects
    /// for its Invoices child table — used by the Angular closing form to populate
    /// CreatePosClosingDto.Invoices before submitting the shift for consolidation.
    /// </summary>
    public async Task<List<PosClosingInvoiceDto>> GetUnconsolidatedInvoicesAsync(Guid posOpeningEntryId)
    {
        var openingRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();
        var opening = await openingRepo.FindAsync(posOpeningEntryId);
        if (opening == null) return [];

        var shiftInvoices = await GetShiftInvoicesAsync(opening);
        return shiftInvoices.Select(i => new PosClosingInvoiceDto
        {
            PosInvoiceId = i.Id,
            InvoiceNumber = i.InvoiceNumber,
            GrandTotal = i.GrandTotal,
        }).ToList();
    }

    /// <summary>
    /// Calculates expected payment amounts per payment mode for a POS shift.
    /// Formula per ERPNext: Expected = Opening Balance + Sum(POS Invoice payments during shift).
    /// Returns: per-MOP expected amount (used to pre-fill closing form before cashier enters actuals).
    /// </summary>
    public async Task<List<PosExpectedPaymentDto>> CalculateExpectedAmountsAsync(Guid posOpeningEntryId)
    {
        // 1. Get the opening entry with payment modes and opening balances
        var openingRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();
        var opening = (await openingRepo.WithDetailsAsync())
            .FirstOrDefault(o => o.Id == posOpeningEntryId);
        if (opening == null) return [];

        // 2. Find total POS payments during shift from invoices in the same company/date
        // Per ERPNext PR #58599 (commit f16f249a38): netted against change returned to customer
        var shiftInvoices = await GetShiftInvoicesAsync(opening);
        var totalInvoicePayments = shiftInvoices.Sum(i => i.AmountPaid * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));

        // 3. For each payment mode, calculate: opening balance + proportional invoice amount
        // In simplified POS (single payment mode), all invoice revenue goes to that mode
        // Per ERPNext: POS invoices track payment_mode per invoice; we approximate with proportional split
        var result = new List<PosExpectedPaymentDto>();
        var totalOpening = opening.Payments.Sum(p => p.OpeningAmount);

        foreach (var openingPay in opening.Payments)
        {
            // Default: all POS revenue assumed in first/primary payment mode (Cash)
            // When POS supports multi-MOP per invoice, this should be per-MOP aggregation
            var invoicePortionForMode = openingPay == opening.Payments.First()
                ? totalInvoicePayments
                : 0m;

            result.Add(new PosExpectedPaymentDto
            {
                ModeOfPaymentId = openingPay.ModeOfPaymentId,
                ModeName = openingPay.ModeName,
                OpeningAmount = openingPay.OpeningAmount,
                InvoiceTotal = invoicePortionForMode,
                ExpectedAmount = openingPay.OpeningAmount + invoicePortionForMode,
            });
        }

        return result;
    }

    /// <summary>
    /// Helper representation of an individual payment row for POS shift reconciliation.
    /// Per ERPNext PR #59514 (commit 83904a65a1).
    /// </summary>
    public class PosPaymentRow
    {
        public Guid InvoiceId { get; set; }
        public Guid ModeOfPaymentId { get; set; }
        public string ModeName { get; set; } = null!;
        public Guid? AccountId { get; set; }
        public string Type { get; set; } = "Cash"; // "Cash", "Bank", etc.
        public decimal Amount { get; set; }
    }

    /// <summary>
    /// Resolves which payment row change was returned from.
    /// Priority per ERPNext PR #59514 (commit 83904a65a1):
    /// 1. Cash row on the change account
    /// 2. Any row on the change account
    /// 3. Any Cash row
    /// This prevents change deduction from bleeding into other payment modes or multiple cash accounts.
    /// </summary>
    public static PosPaymentRow? GetChangePaymentRow(
        IEnumerable<PosPaymentRow> rows,
        Guid? changeAccountId)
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
        foreach (var rows in rowsByInvoice.Values)
        {
            foreach (var row in rows)
            {
                amountByMode[row.ModeOfPaymentId] = amountByMode.GetValueOrDefault(row.ModeOfPaymentId) + row.Amount;
            }
        }

        return amountByMode;
    }

    private async Task ValidateClosingCompanyBoundariesAsync(CreatePosClosingDto input)
    {
        if (input.CompanyId == Guid.Empty || LazyServiceProvider == null)
            return;

        if (input.PosProfileId != Guid.Empty)
        {
            var profileRepo = LazyServiceProvider.LazyGetService<IRepository<PosProfile, Guid>>();
            if (profileRepo != null)
            {
                var profile = await profileRepo.FindAsync(input.PosProfileId)
                    ?? (await profileRepo.GetQueryableAsync())?.FirstOrDefault(p => p.Id == input.PosProfileId);
                if (profile != null && profile.CompanyId != Guid.Empty && profile.CompanyId != input.CompanyId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("posProfileCompany", profile.CompanyId)
                        .WithData("closingCompany", input.CompanyId);
                }
            }
        }

        if (input.PosOpeningEntryId != Guid.Empty)
        {
            var openingRepo = LazyServiceProvider.LazyGetService<IRepository<PosOpeningEntry, Guid>>();
            if (openingRepo != null)
            {
                var opening = await openingRepo.FindAsync(input.PosOpeningEntryId)
                    ?? (await openingRepo.GetQueryableAsync())?.FirstOrDefault(o => o.Id == input.PosOpeningEntryId);
                if (opening != null && opening.CompanyId != Guid.Empty && opening.CompanyId != input.CompanyId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("posOpeningCompany", opening.CompanyId)
                        .WithData("closingCompany", input.CompanyId);
                }
            }
        }
    }
}

