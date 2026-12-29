using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// GL Repost Service — rebuilds GL (and, for party-facing documents, PLE) entries when a document's
/// underlying data changes retroactively (stock valuation repost, backdated entry, manual account
/// correction). ERPNext equivalent: accounts/doctype/repost_accounting_ledger/repost_accounting_ledger.py
///
/// Every repost reverses the existing entries via contra-entry (this codebase's established
/// never-delete convention — see <see cref="DocumentPostingOrchestrator.ReverseGlForDocumentAsync"/>)
/// then rebuilds fresh from the document's current field values, and always persists the rebuilt
/// Journal Entry. An earlier version of this file deleted the old <c>JournalEntry</c> rows outright
/// and never inserted the replacement — every repost silently left the voucher with zero GL rows.
/// That was found and fixed in this pass; if you're reading this while investigating a "GL missing
/// after repost" report predating this comment, that bug is the likely cause.
///
/// Allowed voucher types for GL repost: Sales Invoice, Purchase Invoice, Purchase Receipt,
/// Delivery Note, Stock Entry. Payment Entry was removed from the allowed set in the same pass —
/// see the field's doc comment for why. Journal Entry stays listed for API/UI backward compatibility
/// but is a structural no-op: a JE's lines already ARE its ledger, so callers that resolve the
/// document (<c>GlRepostAppService.ResolveDocumentAsync</c>) get null for it and this service is
/// never actually invoked for that type.
/// </summary>
public class GlRepostService : DomainService
{
    private readonly AccountingRuleEngine _ruleEngine;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;
    private readonly CommonPartyAccountingService _commonPartyService;
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<Company, Guid> _companyRepository;

    private DeferredAccountingService DeferredAccounting =>
        LazyServiceProvider.LazyGetRequiredService<DeferredAccountingService>();

    private IRepository<SalesInvoice, Guid> SalesInvoices =>
        LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();

    /// <summary>
    /// Voucher types allowed for GL repost. PaymentEntry is deliberately NOT included: its GL repost
    /// would need to also reverse+rebuild PLE across potentially multiple allocated references and
    /// re-derive its exchange-gain/loss JE (see PaymentEntryAppService.PostAsync) — a materially
    /// bigger, riskier piece of work than the SalesInvoice/PurchaseInvoice PLE handling added in this
    /// pass, deliberately scoped out rather than shipped half-correct. Silently reposting a PE's main
    /// GL while leaving its PLE stale would be worse than not supporting repost for it at all.
    /// </summary>
    public static readonly HashSet<string> AllowedVoucherTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SalesInvoice",
        "PurchaseInvoice",
        "JournalEntry",
        "PurchaseReceipt",
        "DeliveryNote",
        "StockEntry"
    };

    public GlRepostService(
        AccountingRuleEngine ruleEngine,
        DocumentPostingOrchestrator postingOrchestrator,
        CommonPartyAccountingService commonPartyService,
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<Company, Guid> companyRepository)
    {
        _ruleEngine = ruleEngine;
        _postingOrchestrator = postingOrchestrator;
        _commonPartyService = commonPartyService;
        _journalRepository = journalRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _companyRepository = companyRepository;
    }

    /// <summary>
    /// Reposts GL (and PLE, for SalesInvoice/PurchaseInvoice) for a single voucher: reverses the
    /// existing entries via contra-entry, then rebuilds fresh from the document's current field
    /// values. Returns the new Journal Entry, or null if the voucher type isn't allowed or its
    /// posting date falls in a closed fiscal year.
    /// </summary>
    public virtual async Task<JournalEntry?> RepostForVoucherAsync(
        Guid companyId,
        string voucherType,
        Guid voucherId,
        IAccountableDocument document)
    {
        if (!AllowedVoucherTypes.Contains(voucherType))
            return null;

        var postingDay = document.PostingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var fiscalYear = await _fiscalYearRepository.FindAsync(fy =>
            fy.CompanyId == companyId &&
            fy.StartDate < nextDay &&
            fy.EndDate >= postingDay);

        if (fiscalYear?.IsClosed == true)
            return null; // Per DO-NOT: cannot repost in closed FY

        switch (voucherType)
        {
            case "SalesInvoice":
                await _postingOrchestrator.ReversePleForDocumentAsync(voucherType, voucherId);
                await _postingOrchestrator.ReverseGlForDocumentAsync(voucherType, voucherId);
                var salesInvoice = (SalesInvoice)document;
                // Its original invoices carry the ledger entries, so there is nothing to rebuild.
                if (salesInvoice.IsEInvoiceOnly) return null;
                // A sale merged at shift close has its entries on the consolidated invoice. Rebuilding
                // them here as well would book its revenue and cost twice.
                var shiftInvoice = await FindShiftInvoiceAsync(salesInvoice);
                if (shiftInvoice != null)
                    return await RepostForVoucherAsync(companyId, voucherType, shiftInvoice.Id, shiftInvoice);
                // The reversal above took the cost of sales entry with it.
                if (salesInvoice.IsPos && salesInvoice.IsConsolidated)
                {
                    var soldIds = (await SalesInvoices.GetListAsync(i => i.ConsolidatedSalesInvoiceId == salesInvoice.Id))
                        .Select(i => i.Id).ToList();
                    await _postingOrchestrator.PostCostOfSalesFromLedgerAsync(
                        salesInvoice, salesInvoice.InvoiceNumber, salesInvoice.ProjectId, soldIds);
                }
                else if (salesInvoice.UpdateStock)
                {
                    await _postingOrchestrator.PostCostOfSalesFromLedgerAsync(
                        salesInvoice, salesInvoice.InvoiceNumber, salesInvoice.ProjectId);
                }
                return await RebuildSalesInvoiceGlAsync(salesInvoice);

            case "PurchaseInvoice":
                await _postingOrchestrator.ReversePleForDocumentAsync(voucherType, voucherId);
                await _postingOrchestrator.ReverseGlForDocumentAsync(voucherType, voucherId);
                return await RebuildPurchaseInvoiceGlAsync((PurchaseInvoice)document);

            case "StockEntry":
                await _postingOrchestrator.ReverseGlForDocumentAsync(voucherType, voucherId);
                return await _postingOrchestrator.PostStockEntryAsync((StockEntry)document);

            case "DeliveryNote":
                // Deliveries post nothing while perpetual inventory is off; entries from before stay.
                if (!(await _companyRepository.GetAsync(companyId)).EnablePerpetualInventory) return null;
                // Checked first: failing after the reversal would leave the delivery without entries.
                await _postingOrchestrator.ValidatePostingPeriodAsync(companyId, document.PostingDate, voucherType);
                await _postingOrchestrator.ReverseGlForDocumentAsync(voucherType, voucherId);
                return await _postingOrchestrator.PostCostOfSalesFromLedgerAsync(
                    document, ((DeliveryNote)document).DeliveryNumber);

            default: // PurchaseReceipt — company-default-account GL rebuild only,
                     // no PLE (it posts none). See class doc comment re: JournalEntry.
                await _postingOrchestrator.ReverseGlForDocumentAsync(voucherType, voucherId);
                return await RebuildGenericGlAsync(document);
        }
    }

    /// <summary>
    /// The consolidated invoice a POS sale was merged into at shift close, or null when the sale carries
    /// its own entries. An LHDN consolidated e-Invoice uses the same link but never reaches the ledger.
    /// </summary>
    private async Task<SalesInvoice?> FindShiftInvoiceAsync(SalesInvoice sale)
    {
        if (!sale.IsPos || !sale.ConsolidatedSalesInvoiceId.HasValue) return null;

        var merged = await SalesInvoices.FindAsync(sale.ConsolidatedSalesInvoiceId.Value);
        return merged is { IsPos: true, IsConsolidated: true, IsEInvoiceOnly: false, Status: DocumentStatus.Posted }
            ? merged
            : null;
    }

    /// <summary>Pure GL/PLE build from current field values, no reversal — the shape a first-time
    /// Post() needs (nothing to reverse yet). SalesInvoiceAppService.PostAsync calls this.</summary>
    public virtual async Task<JournalEntry> RebuildSalesInvoiceGlAsync(SalesInvoice invoice)
    {
        var company = await _companyRepository.GetAsync(invoice.CompanyId);
        if (invoice.DebitToAccountId == Guid.Empty)
        {
            // Converted invoices reach posting without an account. Store the one used, so payments,
            // credit notes and write-offs find it.
            var resolver = LazyServiceProvider?.LazyGetService<PartyAccountResolver>();
            invoice.DebitToAccountId = (resolver != null
                ? await resolver.ResolveReceivableAsync(company, invoice.CustomerId, invoice.CurrencyCode)
                : company.DefaultReceivableAccountId) ?? Guid.Empty;
        }
        var receivableAccountId = invoice.DebitToAccountId;

        if (receivableAccountId == Guid.Empty)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("reason", "No receivable account configured. Set Default Receivable Account in Company settings.");
        }

        if (company.DefaultExpenseAccountId.HasValue)
        {
            var expenseItems = invoice.Items
                .Select(i => new BudgetCheckItem(
                    company.DefaultExpenseAccountId.Value,
                    i.Quantity * i.UnitPrice,
                    invoice.CostCenterId,
                    invoice.ProjectId))
                .ToList();
            await _postingOrchestrator.ValidateBudgetOnPostingAsync(
                invoice.CompanyId, invoice.IssueDate, expenseItems, invoice.TenantId);
        }

        // Deferred rows credit their deferred revenue account instead of income (and a credit note
        // row reverses it only while the original row's recognition has not started).
        var deferredCarveOuts = await DeferredAccounting.ResolveRevenueCarveOutsAsync(invoice);
        var loyaltyRedemption = await ResolveLoyaltyRedemptionGlSpecAsync(invoice, company);
        // Fixed asset rows are disposals, not income.
        List<AssetDisposalGlSpec>? assetDisposals = null;
        if (SalesInvoiceAssetService.HasAssetRows(invoice))
        {
            var invoiceAssets = LazyServiceProvider?.LazyGetRequiredService<SalesInvoiceAssetService>();
            if (invoiceAssets != null)
                assetDisposals = await invoiceAssets.BuildGlSpecsAsync(invoice);
        }

        var journal = await _postingOrchestrator.PostSalesInvoiceAsync(
            invoice,
            receivableAccountId: receivableAccountId,
            dueDate: invoice.DueDate,
            accountCurrency: invoice.CurrencyCode,
            exchangeRate: invoice.ExchangeRate,
            deferredCarveOuts: deferredCarveOuts,
            loyaltyRedemption: loyaltyRedemption,
            assetDisposals: assetDisposals);

        var reconciliation = await _commonPartyService.ReconcileAsync(new CommonPartyReconciliationContext
        {
            CompanyId = invoice.CompanyId,
            TenantId = invoice.TenantId,
            PostingDate = invoice.IssueDate,
            DocumentType = "SalesInvoice",
            DocumentId = invoice.Id,
            DocumentNumber = invoice.InvoiceNumber,
            PartyType = "Customer",
            PartyId = invoice.CustomerId,
            PartyAccountId = receivableAccountId,
            OutstandingAmount = invoice.OutstandingAmount,
            CurrencyCode = invoice.CurrencyCode,
            ExchangeRate = invoice.ExchangeRate,
            CostCenterId = invoice.CostCenterId,
            ProjectId = invoice.ProjectId,
            IsReturn = invoice.IsReturn,
        });
        if (reconciliation != null)
        {
            invoice.AmountPaid += reconciliation.ReconciledAmount;
        }

        return journal;
    }

    public virtual async Task<JournalEntry> RebuildPurchaseInvoiceGlAsync(PurchaseInvoice invoice)
    {
        var company = await _companyRepository.GetAsync(invoice.CompanyId);
        if (invoice.CreditToAccountId == Guid.Empty)
        {
            var resolver = LazyServiceProvider?.LazyGetService<PartyAccountResolver>();
            invoice.CreditToAccountId = (resolver != null
                ? await resolver.ResolvePayableAsync(company, invoice.SupplierId, invoice.CurrencyCode)
                : company.DefaultPayableAccountId) ?? Guid.Empty;
        }
        var payableAccountId = invoice.CreditToAccountId;

        if (payableAccountId == Guid.Empty)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("reason", "No payable account configured. Set Default Payable Account in Company settings.");
        }

        var updateStockSplit = await ResolveStockOrSrbnbSplitAsync(invoice, company);

        if (company.DefaultExpenseAccountId.HasValue)
        {
            // Lines that go to inventory are not expense-budget spend — they buy an asset. Checking
            // them against the expense budget would reject an update_stock invoice for cost that
            // never reaches the expense account at all.
            var expenseItems = invoice.Items
                .Where(i => updateStockSplit == null || !updateStockSplit.StockItemIds.Contains(i.ItemId))
                .Select(i => new BudgetCheckItem(
                    company.DefaultExpenseAccountId.Value,
                    i.Quantity * i.UnitPrice,
                    invoice.CostCenterId,
                    invoice.ProjectId))
                .ToList();
            if (expenseItems.Count > 0)
            {
                await _postingOrchestrator.ValidateBudgetOnPostingAsync(
                    invoice.CompanyId, invoice.IssueDate, expenseItems, invoice.TenantId);
            }
        }

        var journal = await _postingOrchestrator.PostPurchaseInvoiceAsync(
            invoice,
            payableAccountId: payableAccountId,
            dueDate: invoice.DueDate,
            accountCurrency: invoice.CurrencyCode,
            exchangeRate: invoice.ExchangeRate,
            warehouseStockSplit: updateStockSplit?.Lines,
            deferredCarveOuts: DeferredAccounting.ResolveExpenseCarveOuts(invoice));

        var reconciliation = await _commonPartyService.ReconcileAsync(new CommonPartyReconciliationContext
        {
            CompanyId = invoice.CompanyId,
            TenantId = invoice.TenantId,
            PostingDate = invoice.IssueDate,
            DocumentType = "PurchaseInvoice",
            DocumentId = invoice.Id,
            DocumentNumber = invoice.InvoiceNumber,
            PartyType = "Supplier",
            PartyId = invoice.SupplierId,
            PartyAccountId = payableAccountId,
            OutstandingAmount = invoice.OutstandingAmount,
            CurrencyCode = invoice.CurrencyCode,
            ExchangeRate = invoice.ExchangeRate,
            CostCenterId = invoice.CostCenterId,
            ProjectId = invoice.ProjectId,
            IsReturn = invoice.IsReturn,
        });
        if (reconciliation != null)
        {
            invoice.AmountPaid += reconciliation.ReconciledAmount;
        }

        return journal;
    }


    /// <summary>
    /// For a Purchase Invoice that moves stock itself (update_stock, i.e. a direct purchase with no
    /// Purchase Receipt), works out how much of the debit leg is inventory rather than expense, per
    /// stock account.
    /// </summary>
    /// <remarks>
    /// The seeded PI rules debit ItemExpense for the whole net total. That is correct for a service
    /// invoice, but for update_stock the goods are sitting in a warehouse, not consumed — ERPNext's
    /// PI gl_composer debits the warehouse's inventory account for stock items and leaves only
    /// non-stock lines on expense. Without this the invoice created real StockLedgerEntry and Bin
    /// rows while GL expensed the cost immediately, so inventory value never appeared on the books
    /// and the same cost was recognised twice — once here, again as COGS when the stock was sold.
    ///
    /// Returns null for anything that is not a stock-moving invoice, leaving GL composition exactly
    /// as it was.
    /// </remarks>
    private async Task<UpdateStockSplit?> ResolveStockOrSrbnbSplitAsync(PurchaseInvoice invoice, Company company)
    {
        if (!company.EnablePerpetualInventory) return null;

        if (!invoice.UpdateStock || !invoice.WarehouseId.HasValue)
        {
            // Per ERPNext ExpenseAccountService.set_expense_account(): under perpetual inventory,
            // non-opening, non-drop-ship, non-asset stock items billed without update_stock debit
            // Stock Received But Not Billed (closing the SRBNB credit posted by Purchase Receipt)
            // rather than double-counting inventory cost as expense.
            if (invoice.IsOpening || !company.StockReceivedButNotBilledAccountId.HasValue)
                return null;

            var srbnbItemRepo = LazyServiceProvider?.LazyGetService<IRepository<Item, Guid>>();
            if (srbnbItemRepo == null) return null;

            var srbnbTotal = 0m;
            var srbnbStockItemIds = new HashSet<Guid>();
            var invoiceNetRateFactor = invoice.GetNetRateFactor();
            foreach (var item in invoice.Items)
            {
                if (item.DeliveredBySupplier || item.EnableDeferredExpense) continue;
                var itemEntity = await srbnbItemRepo.FindAsync(item.ItemId);
                if (itemEntity == null || !itemEntity.MaintainStock || itemEntity.ItemType == Inventory.ItemType.FixedAsset)
                    continue;

                srbnbStockItemIds.Add(item.ItemId);
                var rowExpense = Math.Abs(item.GetPurchaseExpenseGlAmount(invoice.ExchangeRate));
                var rowNet = invoiceNetRateFactor != 1m
                    ? Math.Round(rowExpense * invoiceNetRateFactor, 4)
                    : rowExpense;
                srbnbTotal += rowNet;
            }

            if (srbnbTotal <= 0m) return null;
            return new UpdateStockSplit(
                new List<WarehouseStockSplitLine> { new(company.StockReceivedButNotBilledAccountId.Value, srbnbTotal) },
                srbnbStockItemIds);
        }

        var itemRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var warehouseAccountService = LazyServiceProvider
            .LazyGetRequiredService<Inventory.DomainServices.WarehouseAccountService>();

        var valueByWarehouse = new Dictionary<Guid, decimal>();
        var stockItemIds = new HashSet<Guid>();
        var netRateFactor = invoice.GetNetRateFactor();
        foreach (var item in invoice.Items)
        {
            // Service items keep their expense treatment — they never reached the stock ledger.
            var itemEntity = await itemRepository.FindAsync(item.ItemId);
            if (itemEntity != null && !itemEntity.MaintainStock) continue;
            stockItemIds.Add(item.ItemId);

            // Same value the stock ledger was written with: stock qty at the per-stock-unit rate,
            // so GL and the ledger cannot drift apart.
            var netRate = item.UnitPrice * netRateFactor;
            var ratePerStockUnit = item.ConversionFactor != 0
                ? netRate / item.ConversionFactor
                : netRate;

            var rejWarehouseId = item.RejectedWarehouseId ?? invoice.RejectedWarehouseId;
            var roundedRejStockQty = Math.Round(Math.Abs(item.RejectedStockQty), 4);
            var staysInTransit = item.FromWarehouseId.HasValue && rejWarehouseId == item.FromWarehouseId;

            if (item.FromWarehouseId.HasValue)
            {
                // Per ERPNext commits 5c38112008, 1d5eb2a43d, d0942983e5:
                // Accepted and rejected warehouses together take what left transit, plus landed cost.
                var transitStockValue = Math.Round(Math.Abs(item.TotalReceivedStockQty) * ratePerStockUnit, 4);
                var rejStockValue = Math.Round(roundedRejStockQty * ratePerStockUnit, 4);
                var lcvInTxnCurrency = invoice.ExchangeRate > 0
                    ? item.LandedCostVoucherAmount / invoice.ExchangeRate
                    : item.LandedCostVoucherAmount;
                var acceptedValue = Math.Max(0m, Math.Round(transitStockValue - rejStockValue + Math.Abs(lcvInTxnCurrency), 4));
                if (acceptedValue > 0m)
                {
                    var warehouseId = item.WarehouseId ?? invoice.WarehouseId.Value;
                    valueByWarehouse.TryGetValue(warehouseId, out var prior);
                    valueByWarehouse[warehouseId] = prior + acceptedValue;
                }
            }
            else if (item.StockQty != 0)
            {
                var warehouseId = item.WarehouseId ?? invoice.WarehouseId.Value;
                valueByWarehouse.TryGetValue(warehouseId, out var prior);
                valueByWarehouse[warehouseId] = prior + (Math.Abs(item.StockQty) * ratePerStockUnit);
            }

            // Rejected warehouse (PR #59257 & #59258, #59280, commit 54df1053d0):
            // Material that nothing paid for carries no value and still books nothing.
            // Rejected material that stays in transit (rejWarehouseId == FromWarehouseId) did not move and gets no entry of its own.
            if (rejWarehouseId.HasValue && roundedRejStockQty > 0m && !staysInTransit)
            {
                var isValued = item.BillsRejectedQuantity || item.FromWarehouseId.HasValue;
                if (isValued)
                {
                    valueByWarehouse.TryGetValue(rejWarehouseId.Value, out var priorRej);
                    valueByWarehouse[rejWarehouseId.Value] = priorRej + Math.Round(roundedRejStockQty * ratePerStockUnit, 4);
                }
            }
        }

        if (valueByWarehouse.Count == 0) return null;

        var split = new List<WarehouseStockSplitLine>();
        foreach (var (warehouseId, value) in valueByWarehouse)
        {
            var accountId = await warehouseAccountService.ResolveStockAccountAsync(warehouseId, invoice.CompanyId);
            split.Add(new WarehouseStockSplitLine(accountId, value));
        }
        return new UpdateStockSplit(split, stockItemIds);
    }

    /// <summary>The inventory share of an update_stock invoice: where it posts, and which items it came from.</summary>
    private sealed record UpdateStockSplit(List<WarehouseStockSplitLine> Lines, HashSet<Guid> StockItemIds);

    /// <summary>Company-default-account GL build for voucher types with no dedicated account
    /// resolution or PLE handling (PurchaseReceipt) — same rule-engine call
    /// DocumentPostingOrchestrator's own bare (non-warehouse-specific) overloads use.</summary>
    private async Task<JournalEntry?> RebuildGenericGlAsync(IAccountableDocument document)
    {
        var journal = await _ruleEngine.BuildDocumentJournalAsync(document);
        // Goods that cost nothing leave nothing to post.
        if (journal.Lines.Count == 0) return null;

        journal.Validate();
        journal.Post();
        await _journalRepository.InsertAsync(journal);
        return journal;
    }

    /// <summary>
    /// Batch repost GL entries for multiple vouchers (used by background jobs and
    /// GlRepostAppService.RepostBatchAsync). Processes in posting-date order (oldest first) and
    /// continues on individual failures.
    /// </summary>
    public async Task<GlRepostResult> RepostBatchAsync(
        Guid companyId,
        IReadOnlyList<(string VoucherType, Guid VoucherId, IAccountableDocument Document)> vouchers)
    {
        int successCount = 0;
        int skippedCount = 0;
        int failedCount = 0;
        var errors = new List<string>();

        var ordered = vouchers.OrderBy(v => v.Document.PostingDate).ToList();

        foreach (var (voucherType, voucherId, document) in ordered)
        {
            try
            {
                var result = await RepostForVoucherAsync(companyId, voucherType, voucherId, document);
                if (result != null)
                    successCount++;
                else
                    skippedCount++;
            }
            catch (Exception ex)
            {
                failedCount++;
                errors.Add($"{voucherType}/{voucherId}: {ex.Message}");
            }
        }

        return new GlRepostResult(successCount, skippedCount, failedCount, errors);
    }

    /// <summary>Checks if a voucher type is eligible for GL repost.</summary>
    public static bool IsRepostAllowed(string voucherType)
        => AllowedVoucherTypes.Contains(voucherType);

    /// <summary>
    /// Filters voucher-wise GL entries for repost comparison by excluding cancelled entries
    /// (<c>IsCancelled == false</c>) and keeping only entries on or after <paramref name="fromPostingDate"/>
    /// per ERPNext PR #60590 (<c>accounts/utils.py: get_voucherwise_gl_entries</c>).
    /// </summary>
    public static IReadOnlyList<T> FilterActiveVoucherGlEntriesForRepostComparison<T>(
        IEnumerable<T>? entries,
        DateTime fromPostingDate,
        Func<T, bool> isCancelledSelector,
        Func<T, DateTime> postingDateSelector)
    {
        if (entries == null)
        {
            return Array.Empty<T>();
        }

        var cutoff = fromPostingDate.Date;
        return entries
            .Where(e => !isCancelledSelector(e) && postingDateSelector(e).Date >= cutoff)
            .ToList();
    }

    private async Task<LoyaltyRedemptionGlSpec?> ResolveLoyaltyRedemptionGlSpecAsync(
        SalesInvoice invoice,
        Company company)
    {
        if (invoice.IsReturn || invoice.LoyaltyRedemptionAmount <= 0m)
            return null;

        Guid? expenseAccountId = null;
        Guid? costCenterId = null;

        if (invoice.LoyaltyProgramId.HasValue && LazyServiceProvider != null)
        {
            var programRepo = LazyServiceProvider.LazyGetService<IRepository<LoyaltyProgram, Guid>>();
            if (programRepo != null)
            {
                var program = await programRepo.FindAsync(invoice.LoyaltyProgramId.Value);
                if (program != null)
                {
                    expenseAccountId = program.ExpenseAccountId;
                    costCenterId = program.CostCenterId;
                }
            }
        }

        expenseAccountId ??= company.DefaultExpenseAccountId;
        if (!expenseAccountId.HasValue || expenseAccountId.Value == Guid.Empty)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("reason", "No loyalty expense account configured. Set Expense Account on the Loyalty Program or Default Expense Account in Company settings.");
        }

        return new LoyaltyRedemptionGlSpec(
            expenseAccountId.Value,
            invoice.LoyaltyRedemptionAmount,
            invoice.CostCenterId ?? costCenterId);
    }
}

/// <summary>
/// Result of a batch GL repost operation.
/// </summary>
public record GlRepostResult(int SuccessCount, int SkippedCount, int FailedCount, List<string> Errors)
{
    public int TotalProcessed => SuccessCount + SkippedCount + FailedCount;
    public bool HasErrors => FailedCount > 0;
}
