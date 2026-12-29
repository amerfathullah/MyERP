using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Settings;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Guids;
using Volo.Abp.Settings;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Orchestrates the full posting pipeline when a transaction document is submitted:
/// 1. Validates accounting period is not closed
/// 2. GL Entry creation (via AccountingRuleEngine)
/// 3. Payment Ledger Entry creation (for outstanding tracking)
/// 4. JournalEntry persistence
/// 
/// This is the single entry point for document posting — AppServices call this,
/// never the individual sub-services directly.
/// </summary>
public class DocumentPostingOrchestrator : DomainService
{
    private readonly AccountingRuleEngine _ruleEngine;
    private readonly PaymentLedgerService _pleService;
    private readonly BudgetValidationService _budgetValidationService;
    private readonly AccountingDimensionService _dimensionService;
    private readonly CompanySettingsCache _companySettingsCache;
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<PaymentLedgerEntry, Guid> _pleRepository;
    private readonly IRepository<AccountingPeriod, Guid> _periodRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<StockLedgerEntry, Guid> _sleRepository;
    private readonly IRepository<StockEntry, Guid> _stockEntryRepository;
    private readonly WarehouseAccountService _warehouseAccountService;
    private readonly IGuidGenerator? _guidGenerator;

#pragma warning disable CS8618
    protected DocumentPostingOrchestrator() { }
#pragma warning restore CS8618

    public DocumentPostingOrchestrator(
        AccountingRuleEngine ruleEngine,
        PaymentLedgerService pleService,
        BudgetValidationService budgetValidationService,
        AccountingDimensionService dimensionService,
        CompanySettingsCache companySettingsCache,
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<PaymentLedgerEntry, Guid> pleRepository,
        IRepository<AccountingPeriod, Guid> periodRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<StockLedgerEntry, Guid> sleRepository,
        IRepository<StockEntry, Guid> stockEntryRepository,
        WarehouseAccountService warehouseAccountService,
        IGuidGenerator? guidGenerator = null)
    {
        _ruleEngine = ruleEngine;
        _pleService = pleService;
        _budgetValidationService = budgetValidationService;
        _dimensionService = dimensionService;
        _companySettingsCache = companySettingsCache;
        _journalRepository = journalRepository;
        _pleRepository = pleRepository;
        _periodRepository = periodRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _sleRepository = sleRepository;
        _stockEntryRepository = stockEntryRepository;
        _warehouseAccountService = warehouseAccountService;
        _companyRepository = companyRepository;
        _guidGenerator = guidGenerator;
    }

    private Guid CreateGuid() => _guidGenerator?.Create() ?? (LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid());

    /// <summary>
    /// Post a Sales Invoice: creates GL entries + PLE (DR outstanding).
    /// Supports multi-currency: amountInAccountCurrency is in transaction currency.
    /// When <paramref name="loyaltyRedemption"/> is provided, appends DR Loyalty Expense / CR Receivable
    /// lines to the invoice journal and posts a matching credit PLE entry against the invoice so
    /// receivable GL and PLE outstanding match <c>GrandTotal - LoyaltyRedemptionAmount</c>
    /// (per ERPNext SalesInvoiceGLComposer.make_loyalty_point_redemption_gle).
    /// </summary>
    public async Task<JournalEntry> PostSalesInvoiceAsync(
        IAccountableDocument invoice,
        Guid receivableAccountId,
        DateTime? dueDate = null,
        string accountCurrency = "MYR",
        decimal exchangeRate = 1m,
        IReadOnlyList<DeferredCarveOutLine>? deferredCarveOuts = null,
        LoyaltyRedemptionGlSpec? loyaltyRedemption = null)
    {
        await ValidatePostingPeriodAsync(invoice.CompanyId, invoice.PostingDate, invoice.DocumentType);

        // Step 1: Create GL entries via rule engine (deferred rows credit their deferred account)
        JournalEntry journal;
        var hasLoyaltyRedemption = loyaltyRedemption != null && loyaltyRedemption.AmountInTransactionCurrency > 0m;
        if (hasLoyaltyRedemption)
        {
            journal = await _ruleEngine.BuildDocumentJournalAsync(
                invoice, warehouseStockAccountOverride: null, warehouseStockSplit: null, deferredCarveOuts, receivableAccountId);

            var fx = exchangeRate > 0m ? exchangeRate : 1m;
            var isMultiCurrency = fx != 1m;
            var loyaltyTxnAmount = loyaltyRedemption!.AmountInTransactionCurrency;
            var loyaltyBaseAmount = isMultiCurrency
                ? Math.Round(loyaltyTxnAmount * fx, 4, MidpointRounding.AwayFromZero)
                : loyaltyTxnAmount;

            journal.AddLineWithDimensions(
                loyaltyRedemption.ExpenseAccountId,
                loyaltyBaseAmount,
                isDebit: true,
                costCenterId: loyaltyRedemption.CostCenterId ?? invoice.CostCenterId,
                projectId: null,
                financeBook: invoice.FinanceBook);
            if (isMultiCurrency)
            {
                journal.Lines[^1].AccountCurrency = accountCurrency;
                journal.Lines[^1].AmountInAccountCurrency = loyaltyTxnAmount;
                journal.Lines[^1].ExchangeRate = fx;
            }

            journal.AddLineWithDimensions(
                receivableAccountId,
                loyaltyBaseAmount,
                isDebit: false,
                costCenterId: invoice.CostCenterId,
                projectId: null,
                financeBook: invoice.FinanceBook);
            if (invoice.CustomerId.HasValue)
            {
                journal.Lines[^1].PartyType = "Customer";
                journal.Lines[^1].PartyId = invoice.CustomerId;
            }
            if (isMultiCurrency)
            {
                journal.Lines[^1].AccountCurrency = accountCurrency;
                journal.Lines[^1].AmountInAccountCurrency = loyaltyTxnAmount;
                journal.Lines[^1].ExchangeRate = fx;
            }

            journal.Validate();
            journal.Post();
        }
        else
        {
            journal = await _ruleEngine.PostDocumentAsync(
                invoice, warehouseStockAccountOverride: null, warehouseStockSplit: null, deferredCarveOuts, receivableAccountId);
        }

        // Step 2: Validate mandatory accounting dimensions on GL lines
        await _dimensionService.ValidateMandatoryDimensionsAsync(invoice.CompanyId, journal.Lines);

        await _journalRepository.InsertAsync(journal);

        // Step 3: Create PLE entry — DR (increases outstanding for customer)
        if (invoice.CustomerId.HasValue)
        {
            var baseAmount = Math.Round(invoice.GrandTotal * exchangeRate, 2);
            await _pleService.CreateEntryAsync(
                companyId: invoice.CompanyId,
                postingDate: invoice.PostingDate,
                accountId: receivableAccountId,
                partyType: "Customer",
                partyId: invoice.CustomerId.Value,
                voucherType: "SalesInvoice",
                voucherId: invoice.Id,
                againstVoucherType: invoice.AgainstVoucherType ?? "SalesInvoice",
                againstVoucherId: invoice.AgainstVoucherId ?? invoice.Id,
                amount: baseAmount,
                amountInAccountCurrency: invoice.GrandTotal,
                accountCurrency: accountCurrency,
                dueDate: dueDate);

            // Credit PLE for loyalty redemption so real-time PLE outstanding matches invoice.OutstandingAmount
            if (hasLoyaltyRedemption)
            {
                var loyaltyTxnAmount = loyaltyRedemption!.AmountInTransactionCurrency;
                var loyaltyBaseAmount = Math.Round(loyaltyTxnAmount * exchangeRate, 2, MidpointRounding.AwayFromZero);
                await _pleService.CreateEntryAsync(
                    companyId: invoice.CompanyId,
                    postingDate: invoice.PostingDate,
                    accountId: receivableAccountId,
                    partyType: "Customer",
                    partyId: invoice.CustomerId.Value,
                    voucherType: "SalesInvoice",
                    voucherId: invoice.Id,
                    againstVoucherType: "SalesInvoice",
                    againstVoucherId: invoice.Id,
                    amount: -loyaltyBaseAmount,
                    amountInAccountCurrency: -loyaltyTxnAmount,
                    accountCurrency: accountCurrency,
                    dueDate: dueDate);
            }
        }

        return journal;
    }

    /// <summary>
    /// Post a Purchase Invoice: creates GL entries + PLE (CR outstanding).
    /// Supports multi-currency: amountInAccountCurrency is in transaction currency.
    /// </summary>
    /// <param name="warehouseStockSplit">
    /// For an update_stock invoice: how much of the debit leg is inventory rather than expense, per
    /// stock account. The expense leg keeps whatever is left over (service items).
    /// </param>
    public async Task<JournalEntry> PostPurchaseInvoiceAsync(
        IAccountableDocument invoice,
        Guid payableAccountId,
        DateTime? dueDate = null,
        string accountCurrency = "MYR",
        decimal exchangeRate = 1m,
        IReadOnlyList<WarehouseStockSplitLine>? warehouseStockSplit = null,
        IReadOnlyList<DeferredCarveOutLine>? deferredCarveOuts = null)
    {
        await ValidatePostingPeriodAsync(invoice.CompanyId, invoice.PostingDate, invoice.DocumentType);

        var journal = await _ruleEngine.PostDocumentAsync(
            invoice, warehouseStockAccountOverride: null, warehouseStockSplit, deferredCarveOuts, payableAccountId);

        // Validate mandatory accounting dimensions on GL lines
        await _dimensionService.ValidateMandatoryDimensionsAsync(invoice.CompanyId, journal.Lines);

        await _journalRepository.InsertAsync(journal);

        if (invoice.SupplierId.HasValue)
        {
            var baseAmount = Math.Round(-invoice.GrandTotal * exchangeRate, 2);
            await _pleService.CreateEntryAsync(
                companyId: invoice.CompanyId,
                postingDate: invoice.PostingDate,
                accountId: payableAccountId,
                partyType: "Supplier",
                partyId: invoice.SupplierId.Value,
                voucherType: "PurchaseInvoice",
                voucherId: invoice.Id,
                againstVoucherType: invoice.AgainstVoucherType ?? "PurchaseInvoice",
                againstVoucherId: invoice.AgainstVoucherId ?? invoice.Id,
                amount: baseAmount, // CR = negative in PLE
                amountInAccountCurrency: -invoice.GrandTotal,
                accountCurrency: accountCurrency,
                dueDate: dueDate);
        }

        return journal;
    }

    /// <summary>
    /// Post a Payment Entry: creates GL entries + PLE to reduce outstanding on allocated invoices.
    /// Supports multi-currency: allocatedAmount is in transaction currency,
    /// base amounts are converted using the payment's exchange rate.
    /// </summary>
    /// <remarks>
    /// Builds the main JE directly from paidFromAccountId/paidToAccountId — deliberately does
    /// NOT go through AccountingRuleEngine.PostDocumentAsync (unlike SI/PI/DN/PR, which always
    /// post the same two accounts and fit that generic AccountSource/AmountSource config model).
    /// A Payment Entry's two GL legs are picked PER-TRANSACTION by the user (which bank account,
    /// which party account) and flip direction between Receive and Pay — the seeded "PaymentEntry"
    /// AccountingRule rows (DR FixedAccount / CR CustomerReceivable, both unconditional) can only
    /// ever express one direction. Confirmed empirically (EfCorePaymentEntryGlDirectionTests) that
    /// routing a Pay-type Payment Entry through the generic engine posted DR a hardcoded bank
    /// account / CR the company's default Receivable — never touching Payable or the payment's
    /// own PaidFrom/PaidTo accounts at all. The correct, direction-agnostic rule is simply
    /// DR PaidToAccountId / CR PaidFromAccountId: for Receive (PaidFrom=Receivable, PaidTo=Bank)
    /// that's DR Bank / CR Receivable; for Pay (PaidFrom=Bank, PaidTo=Payable) that's DR Payable /
    /// CR Bank — matching the seeded rule's own "for received payments" comment, which was only
    /// ever correct for the one direction it was written for.
    /// </remarks>
    public async Task<JournalEntry> PostPaymentEntryAsync(
        IAccountableDocument payment,
        Guid partyAccountId,
        string partyType,
        Guid partyId,
        string accountCurrency,
        decimal exchangeRate,
        PaymentAllocation[] allocations,
        Guid paidFromAccountId,
        Guid paidToAccountId)
    {
        await ValidatePostingPeriodAsync(payment.CompanyId, payment.PostingDate, payment.DocumentType);

        var postingDay = payment.PostingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var fiscalYear = await _fiscalYearRepository.FindAsync(fy =>
            fy.CompanyId == payment.CompanyId &&
            !fy.IsClosed &&
            fy.StartDate < nextDay &&
            fy.EndDate >= postingDay);
        if (fiscalYear == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("date", payment.PostingDate);
        }

        var journal = new JournalEntry(CreateGuid(), payment.CompanyId, fiscalYear.Id, payment.PostingDate)
        {
            ReferenceType = payment.DocumentType,
            ReferenceId = payment.Id,
        };

        var isMultiCurrency = exchangeRate != 1m;
        var amountInTransactionCurrency = payment.GrandTotal;
        var amountInCompanyCurrency = isMultiCurrency
            ? Math.Round(amountInTransactionCurrency * exchangeRate, 4)
            : amountInTransactionCurrency;

        void AddLeg(Guid accountId, bool isDebit, decimal companyAmount, decimal transactionAmount)
        {
            journal.AddLineWithDimensions(accountId, companyAmount, isDebit,
                payment.CostCenterId, null, payment.FinanceBook);
            if (isMultiCurrency)
                journal.Lines[^1].SetAccountCurrencyAmount(accountCurrency, transactionAmount, exchangeRate);
        }

        // Per ERPNext add_party_gl_entries: the party leg names its party and is split per settled
        // voucher, with whatever is unallocated on a row of its own.
        void AddPartyLeg(bool isDebit)
        {
            var hasParty = partyId != Guid.Empty && !string.IsNullOrEmpty(partyType);
            var settled = allocations.Where(a => a.AllocatedAmount > 0m).ToList();
            if (settled.Sum(a => a.AllocatedAmount) > amountInTransactionCurrency)
                settled.Clear();

            var remainingTransaction = amountInTransactionCurrency;
            var remainingCompany = amountInCompanyCurrency;
            foreach (var allocation in settled)
            {
                var takesRest = allocation.AllocatedAmount == remainingTransaction;
                var companyAmount = takesRest
                    ? remainingCompany
                    : Math.Round(allocation.AllocatedAmount * exchangeRate, 4);
                AddLeg(partyAccountId, isDebit, companyAmount, allocation.AllocatedAmount);
                journal.Lines[^1].AgainstVoucherType = allocation.VoucherType;
                journal.Lines[^1].AgainstVoucherId = allocation.VoucherId;
                TagParty();

                remainingTransaction -= allocation.AllocatedAmount;
                remainingCompany -= companyAmount;
            }

            if (remainingTransaction > 0m)
            {
                AddLeg(partyAccountId, isDebit, remainingCompany, remainingTransaction);
                TagParty();
            }

            void TagParty()
            {
                if (!hasParty) return;
                journal.Lines[^1].PartyType = partyType;
                journal.Lines[^1].PartyId = partyId;
            }
        }

        if (paidToAccountId == partyAccountId)
            AddPartyLeg(isDebit: true);
        else
            AddLeg(paidToAccountId, true, amountInCompanyCurrency, amountInTransactionCurrency);

        if (paidFromAccountId == partyAccountId)
            AddPartyLeg(isDebit: false);
        else
            AddLeg(paidFromAccountId, false, amountInCompanyCurrency, amountInTransactionCurrency);

        journal.Validate();
        journal.Post();

        // Validate mandatory accounting dimensions on GL lines
        await _dimensionService.ValidateMandatoryDimensionsAsync(payment.CompanyId, journal.Lines);

        await _journalRepository.InsertAsync(journal);

        // Create PLE entries for each allocation — reduces outstanding on the target invoice
        var partySign = partyType == "Customer" ? -1m : 1m; // Receive = CR customer, Pay = DR supplier
        var totalAllocated = 0m;
        foreach (var alloc in allocations)
        {
            totalAllocated += alloc.AllocatedAmount;
            var amountInAccCurrency = partySign * alloc.AllocatedAmount;
            var baseAmount = Math.Round(amountInAccCurrency * exchangeRate, 2);

            await _pleService.CreateEntryAsync(
                companyId: payment.CompanyId,
                postingDate: payment.PostingDate,
                accountId: partyAccountId,
                partyType: partyType,
                partyId: partyId,
                voucherType: "PaymentEntry",
                voucherId: payment.Id,
                againstVoucherType: alloc.VoucherType,
                againstVoucherId: alloc.VoucherId,
                amount: baseAmount,
                amountInAccountCurrency: amountInAccCurrency,
                accountCurrency: accountCurrency);
        }

        // Unallocated / advance portion posts a self-referencing PLE (AgainstVoucher = self)
        // matching AddPartyLeg's unallocated GL line and PaymentLedgerRepostService so
        // PaymentReconciliationEngine.GetUnreconciledPaymentsAsync sees unallocated advances.
        var unallocatedAmount = amountInTransactionCurrency - totalAllocated;
        if (!string.IsNullOrWhiteSpace(partyType) && partyId != Guid.Empty && unallocatedAmount > 0.005m)
        {
            var amountInAccCurrency = partySign * unallocatedAmount;
            var baseAmount = Math.Round(amountInAccCurrency * exchangeRate, 2);

            await _pleService.CreateEntryAsync(
                companyId: payment.CompanyId,
                postingDate: payment.PostingDate,
                accountId: partyAccountId,
                partyType: partyType,
                partyId: partyId,
                voucherType: "PaymentEntry",
                voucherId: payment.Id,
                againstVoucherType: "PaymentEntry",
                againstVoucherId: payment.Id,
                amount: baseAmount,
                amountInAccountCurrency: amountInAccCurrency,
                accountCurrency: accountCurrency);
        }

        // Exchange gain/loss JE for multi-currency payments
        // Per ERPNext: when payment rate ≠ invoice rate, book the difference
        if (exchangeRate != 1m && allocations.Length > 0)
        {
            // Get source exchange rate from the allocation context
            // Gain/loss = allocatedAmount × (paymentRate - invoiceRate)
            // This is calculated at the AppService level and stored on PaymentEntry.ExchangeGainLoss
            // The JE for gain/loss would DR/CR Exchange Gain/Loss account
            // (actual JE creation deferred to AppService where invoice rate is available)
        }

        return journal;
    }

    /// <summary>
    /// Posts a Delivery Note through its accounting rules: DR Cost of Goods Sold / CR the stock account of
    /// each warehouse the goods left, the other way round for a return. Per ERPNext BaseStockGLComposer
    /// the cost and its split over accounts are the stock ledger's own value differences.
    /// </summary>
    /// <remarks>Returns null when the goods cost nothing: there is no entry to make.</remarks>
    public async Task<JournalEntry?> PostDeliveryNoteAsync(DeliveryNote note)
    {
        const string voucherType = "DeliveryNote";
        await ValidatePostingPeriodAsync(note.CompanyId, note.PostingDate, voucherType);

        var stock = await GetStockChangeByAccountAsync(note.CompanyId, voucherType, [note.Id]);
        note.StockCostTotal = -stock.Values.Sum();

        var journal = await _ruleEngine.BuildDocumentJournalAsync(
            note,
            await _warehouseAccountService.ResolveStockAccountAsync(note.WarehouseId, note.CompanyId),
            stock.Select(s => new WarehouseStockSplitLine(s.Key, Math.Abs(s.Value))).ToList());
        if (journal.Lines.Count == 0) return null;

        journal.Validate();
        journal.Post();
        await _dimensionService.ValidateMandatoryDimensionsAsync(note.CompanyId, journal.Lines);
        await _journalRepository.InsertAsync(journal);
        return journal;
    }

    /// <summary>
    /// Posts what a sales voucher did to the stock ledger: CR the stock account of each warehouse the
    /// goods left / DR Cost of Goods Sold, or the other way round when they came back. Per ERPNext
    /// BaseStockGLComposer the amounts are the ledger's own value differences, so the stock accounts
    /// cannot drift from the ledger.
    /// </summary>
    /// <remarks>
    /// Sums every ledger entry of the voucher, so call it only while the voucher has no cost entry
    /// standing: on submit, or after its entries were reversed. After a cancellation that leaves the part
    /// the ledger did not undo, which happens when a return is cancelled and its goods go out at an
    /// average that has moved since. Returns null when there is nothing to post or perpetual inventory
    /// is off.
    /// </remarks>
    /// <param name="ledgerVoucherIds">
    /// The vouchers that moved the goods, when that was not the document itself: a POS shift's
    /// consolidated invoice books the cost of the sales merged into it.
    /// </param>
    public async Task<JournalEntry?> PostCostOfSalesFromLedgerAsync(
        IAccountableDocument document, string? documentNumber = null, Guid? projectId = null,
        IReadOnlyCollection<Guid>? ledgerVoucherIds = null)
    {
        var company = await _companyRepository.GetAsync(document.CompanyId);
        var (costAccountId, lines) = await ResolveCostOfSalesAsync(
            company, document.DocumentType, ledgerVoucherIds ?? [document.Id]);
        if (lines.Count == 0) return null;

        await ValidatePostingPeriodAsync(document.CompanyId, document.PostingDate, document.DocumentType);

        var postingDay = document.PostingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var fiscalYear = await _fiscalYearRepository.FindAsync(fy =>
            fy.CompanyId == document.CompanyId &&
            !fy.IsClosed &&
            fy.StartDate < nextDay &&
            fy.EndDate >= postingDay)
            ?? throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("date", document.PostingDate);

        var journal = new JournalEntry(CreateGuid(), document.CompanyId, fiscalYear.Id, document.PostingDate, company.TenantId)
        {
            ReferenceType = document.DocumentType,
            ReferenceId = document.Id,
            ReferenceNumber = documentNumber,
        };

        var costCenterId = document.CostCenterId ?? company.DefaultCostCenterId;
        void AddLine(Guid accountId, decimal debit, string description)
        {
            if (debit == 0m) return;
            journal.AddLineWithDimensions(accountId, Math.Abs(debit), isDebit: debit > 0m,
                costCenterId, projectId, document.FinanceBook, description);
        }

        AddLine(costAccountId, -lines.Sum(l => l.Value), "Cost of goods sold");
        foreach (var (accountId, value) in lines)
            AddLine(accountId, value, "Stock moved by sale");

        if (document.CostCenterId.HasValue)
        {
            await _ruleEngine.ApplyCostCenterAllocationAsync(
                journal, document.CostCenterId.Value, document.PostingDate, company.CurrencyCode);
        }

        await _dimensionService.ValidateMandatoryDimensionsAsync(document.CompanyId, journal.Lines);
        journal.Validate();
        journal.Post();
        await _journalRepository.InsertAsync(journal);
        return journal;
    }

    /// <summary>
    /// Throws when the accounts needed to book these vouchers' cost of sales are missing, for callers that
    /// want to know before they write anything.
    /// </summary>
    public async Task ValidateCostOfSalesAccountsAsync(
        Guid companyId, string voucherType, IReadOnlyCollection<Guid> voucherIds) =>
        await ResolveCostOfSalesAsync(await _companyRepository.GetAsync(companyId), voucherType, voucherIds);

    /// <summary>
    /// What the vouchers changed in each stock account according to the ledger, and the account the other
    /// side goes to. No lines when there is nothing to post or perpetual inventory is off.
    /// </summary>
    private async Task<(Guid CostAccountId, List<KeyValuePair<Guid, decimal>> Lines)> ResolveCostOfSalesAsync(
        Company company, string voucherType, IReadOnlyCollection<Guid> voucherIds)
    {
        if (!company.EnablePerpetualInventory) return (Guid.Empty, []);

        var stock = await GetStockChangeByAccountAsync(company.Id, voucherType, voucherIds);
        var lines = stock.Where(s => s.Value != 0m).ToList();
        if (lines.Count == 0) return (Guid.Empty, lines);

        var costAccountId = company.DefaultExpenseAccountId
            ?? throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("reason", "No expense account configured. Set Default Expense Account in Company settings.");
        return (costAccountId, lines);
    }

    /// <summary>What the vouchers changed in each stock account, summed from their ledger entries.</summary>
    private async Task<Dictionary<Guid, decimal>> GetStockChangeByAccountAsync(
        Guid companyId, string voucherType, IReadOnlyCollection<Guid> voucherIds)
    {
        var ids = voucherIds.ToList();
        var entries = await _sleRepository.GetListAsync(s =>
            s.VoucherType == voucherType && s.VoucherId != null && ids.Contains(s.VoucherId.Value) && !s.IsCancelled);

        var stock = new Dictionary<Guid, decimal>();
        foreach (var warehouse in entries.GroupBy(s => s.WarehouseId))
        {
            var value = warehouse.Sum(s => s.StockValueDifference);
            if (value == 0m) continue;
            var accountId = await _warehouseAccountService.ResolveStockAccountAsync(warehouse.Key, companyId);
            stock[accountId] = stock.GetValueOrDefault(accountId) + value;
        }

        return stock;
    }

    /// <summary>
    /// Post a Purchase Receipt (perpetual inventory): creates GL entries for stock received.
    /// DR: Stock In Hand, CR: Stock Received But Not Billed
    /// </summary>
    public async Task<JournalEntry> PostPurchaseReceiptAsync(IAccountableDocument purchaseReceipt)
    {
        await ValidatePostingPeriodAsync(purchaseReceipt.CompanyId, purchaseReceipt.PostingDate, purchaseReceipt.DocumentType);

        var journal = await BuildAndPostPurchaseReceiptJournalAsync(purchaseReceipt, stockAccountId: null, warehouseStockSplit: null);
        await _dimensionService.ValidateMandatoryDimensionsAsync(purchaseReceipt.CompanyId, journal.Lines);
        await _journalRepository.InsertAsync(journal);
        return journal;
    }

    /// <summary>
    /// Post a Purchase Receipt with warehouse-specific GL accounts.
    /// DR: warehouse-specific stock account, CR: SRBNB account (resolved by WarehouseAccountService).
    /// Per ERPNext BaseStockGLComposer: uses WarehouseAccount for DR Stock, company for CR SRBNB.
    /// </summary>
    /// <param name="warehouseStockSplit">
    /// Optional per-account breakdown of the stock that actually moved, for a receipt whose lines
    /// went to more than one warehouse (putaway allocation). Ignored unless it resolves to two or
    /// more distinct stock accounts, so single-warehouse receipts are unaffected.
    /// </param>
    public async Task<JournalEntry> PostPurchaseReceiptAsync(
        IAccountableDocument purchaseReceipt,
        Guid stockAccountId,
        Guid? srbnbAccountId = null,
        IReadOnlyList<WarehouseStockSplitLine>? warehouseStockSplit = null)
    {
        await ValidatePostingPeriodAsync(purchaseReceipt.CompanyId, purchaseReceipt.PostingDate, purchaseReceipt.DocumentType);

        var journal = await BuildAndPostPurchaseReceiptJournalAsync(purchaseReceipt, stockAccountId, warehouseStockSplit);
        await _dimensionService.ValidateMandatoryDimensionsAsync(purchaseReceipt.CompanyId, journal.Lines);
        await _journalRepository.InsertAsync(journal);
        return journal;
    }

    private async Task<JournalEntry> BuildAndPostPurchaseReceiptJournalAsync(
        IAccountableDocument purchaseReceipt,
        Guid? stockAccountId,
        IReadOnlyList<WarehouseStockSplitLine>? warehouseStockSplit)
    {
        if (purchaseReceipt is PurchaseReceipt pr && await IsBookStockExpenseGlEntriesEnabledAsync())
        {
            var lcvItems = pr.Items.Where(i => i.LandedCostVoucherAmount != 0m).ToList();
            if (lcvItems.Count > 0)
            {
                var stockExpenseGl = ResolveStockExpenseGlService();
                if (stockExpenseGl != null)
                {
                    var draftJournal = await _ruleEngine.BuildDocumentJournalAsync(
                        purchaseReceipt, stockAccountId, warehouseStockSplit);
                    var company = await _companyRepository.GetAsync(purchaseReceipt.CompanyId);
                    foreach (var item in lcvItems)
                    {
                        await stockExpenseGl.AppendExpensesAddedToStockPairAsync(
                            draftJournal, company, item.ItemId, item.LandedCostVoucherAmount,
                            purchaseReceipt.CostCenterId, projectId: null);
                    }
                    draftJournal.Validate();
                    draftJournal.Post();
                    return draftJournal;
                }
            }
        }

        return stockAccountId.HasValue
            ? await _ruleEngine.PostDocumentAsync(purchaseReceipt, stockAccountId, warehouseStockSplit)
            : await _ruleEngine.PostDocumentAsync(purchaseReceipt);
    }

    private async Task<bool> IsBookStockExpenseGlEntriesEnabledAsync()
    {
        var accountsSettingsRepo = LazyServiceProvider?.LazyGetService<IRepository<AccountsSettings, Guid>>();
        if (accountsSettingsRepo != null)
        {
            var query = await accountsSettingsRepo.GetQueryableAsync();
            var settings = query?.FirstOrDefault();
            if (settings != null && settings.BookStockExpenseGlEntries)
            {
                return true;
            }
        }

        var settingProvider = LazyServiceProvider?.LazyGetService<ISettingProvider>();
        if (settingProvider != null)
        {
            var settingVal = await settingProvider.GetOrNullAsync(MyERPSettings.Accounts.BookStockExpenseGlEntries);
            if (string.Equals(settingVal, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private StockExpenseGlService? ResolveStockExpenseGlService()
    {
        var svc = LazyServiceProvider?.LazyGetService<StockExpenseGlService>();
        if (svc != null) return svc;

        var itemRepo = LazyServiceProvider?.LazyGetService<IRepository<Item, Guid>>();
        return itemRepo != null ? new StockExpenseGlService(_companyRepository, itemRepo) : null;
    }

    /// <summary>
    /// Post a Stock Entry (perpetual inventory): creates GL entries for stock movement, built
    /// directly from the StockLedgerEntry rows StockPostingService already created for this entry
    /// (so GL always matches what actually moved — no separate rate recomputation).
    /// </summary>
    /// <remarks>
    /// Deliberately bypasses AccountingRuleEngine (unlike SI/PI/DN/PR, which always post the same
    /// two accounts and fit that generic config model) — confirmed via DefaultDataSeeder and
    /// CompanyAppService.SeedCompanyDefaultsAsync that ZERO "StockEntry" AccountingRule rows are
    /// ever seeded anywhere in this codebase, and there is no AppService or Angular screen to add
    /// them, so the generic path was completely unreachable for every Stock Entry purpose,
    /// forever, in every company (76th migration session finding). Stock Entry GL genuinely needs
    /// per-purpose treatment the generic engine can't express (it fires every matching rule
    /// unconditionally, with no purpose/condition field) — same shape of mismatch the 75th
    /// session's Payment Entry fix addressed, just with more distinct shapes here.
    ///
    /// Every StockEntryType has an explicit case (see each group's remarks below) — the `default:`
    /// branch is unreachable today but kept as a guard against a future enum value being added
    /// without a matching GL treatment, throwing a clear, explicit error rather than guessing.
    /// </remarks>
    public async Task<JournalEntry> PostStockEntryAsync(StockEntry stockEntry)
    {
        await ValidatePostingPeriodAsync(stockEntry.CompanyId, stockEntry.PostingDate, ((IAccountableDocument)stockEntry).DocumentType);

        var postingDay = stockEntry.PostingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var fiscalYear = await _fiscalYearRepository.FindAsync(fy =>
            fy.CompanyId == stockEntry.CompanyId &&
            !fy.IsClosed &&
            fy.StartDate < nextDay &&
            fy.EndDate >= postingDay);
        if (fiscalYear == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("date", stockEntry.PostingDate);
        }

        var company = await _companyRepository.GetAsync(stockEntry.CompanyId);

        var sles = await _sleRepository.GetListAsync(s =>
            s.VoucherType == "StockEntry" && s.VoucherId == stockEntry.Id);

        var journal = new JournalEntry(CreateGuid(), stockEntry.CompanyId, fiscalYear.Id, stockEntry.PostingDate)
        {
            ReferenceType = ((IAccountableDocument)stockEntry).DocumentType,
            ReferenceId = stockEntry.Id,
        };

        if (sles.Count > 0)
        {
            switch (stockEntry.EntryType)
            {
                case StockEntryType.MaterialIssue:
                    await BuildIssueOrReceiptLinesAsync(journal, company, sles, isIssue: true);
                    break;

                case StockEntryType.MaterialReceipt:
                case StockEntryType.ReceiveAtWarehouse:
                case StockEntryType.Adjustment:
                    // Adjustment: the form hides source warehouse and only shows target
                    // (stock-entry-form.component.ts showSourceWarehouse/showTargetWarehouse), so
                    // every item is a target-only stock-in — identical shape to Material Receipt.
                    await BuildIssueOrReceiptLinesAsync(journal, company, sles, isIssue: false);
                    break;

                case StockEntryType.MaterialConsumptionForManufacture:
                    // Structurally identical to Material Issue (source-only SLEs, single "other
                    // side" account) but the RM hasn't left the company for good — it's been
                    // reclassified into work-in-process ahead of the Manufacture entry that
                    // completes the FG, so the offsetting debit is DefaultWipAccountId (an ASSET),
                    // never DefaultExpenseAccountId. See ManufacturingAppService.RecordProductionAsync
                    // and CreateManufactureStockEntryAsync's GetPriorMaterialConsumptionValueAsync
                    // calls for the other half of this: folding this value back into the FG's cost
                    // once it's produced. See the Manufacture case below for the matching WIP-clearing
                    // credit on the other end of this entry.
                    await BuildMaterialConsumptionLinesAsync(journal, company, sles);
                    break;

                case StockEntryType.Manufacture:
                    // Split out from the shared stock-to-stock group below: when this WO has any
                    // posted MaterialConsumptionForManufacture entry (the case above), this entry's
                    // FG item was priced including that pre-consumed RM's value (see
                    // ManufacturingAppService.GetPriorMaterialConsumptionValueAsync), but the RM
                    // itself isn't re-issued here — only freshly-issued RM appears in this entry's own
                    // SLEs. That leaves BuildStockToStockLinesAsync's per-SLE debit/credit exactly
                    // short by the pre-consumed value, and its generic residual plug used to route
                    // that shortfall to Stock Adjustment — silently leaving DefaultWipAccountId's
                    // earlier debit uncleared forever (WIP balance only ever grows). Now routed to
                    // DefaultWipAccountId instead, clearing the WIP asset back down as the FG it
                    // funded actually completes.
                    await BuildManufactureLinesAsync(journal, company, sles, stockEntry.WorkOrderId);
                    break;

                case StockEntryType.MaterialTransfer:
                case StockEntryType.MaterialTransferForManufacture:
                case StockEntryType.SendToWarehouse:
                case StockEntryType.SendToSubcontractor:
                case StockEntryType.SubcontractingDelivery:
                case StockEntryType.SubcontractingReturn:
                case StockEntryType.Disassemble:
                case StockEntryType.Repack:
                    // Per StockEntryManager.ValidateWarehousesAsync's own "isTransfer" bucket:
                    // MaterialTransferForManufacture, SendToWarehouse, and (as of this session)
                    // SendToSubcontractor all require both a source and target warehouse on every
                    // item exactly like MaterialTransfer — structurally and economically the same
                    // "no P&L impact" stock-to-stock movement, just to a WIP, transit, or supplier
                    // warehouse instead of an arbitrary one. SendToSubcontractor's target
                    // (SubcontractingOrder.SupplierWarehouseId) is a plain Warehouse row like any
                    // other — WarehouseAccountService's 5-level resolution chain (direct mapping ->
                    // warehouse's own DefaultAccountId -> parent chain -> company default) doesn't
                    // care that it happens to represent supplier-held stock, so no bespoke
                    // "supplier-owned-inventory" account plumbing was needed, contrary to what the
                    // 76th session assumed without reading CreateRmTransferStockEntryAsync.
                    //
                    // Repack: per StockPostingService, each item row posts an SLE off its OWN
                    // SourceWarehouseId/TargetWarehouseId independently (same mechanism Manufacture
                    // and Disassemble already use), so it produces the identical
                    // negative-SLE-for-RM-out / positive-SLE-for-FG-in shape — no separate handling
                    // needed. Single-FG Repack balances exactly by construction
                    // (StockEntryManager.CalculateRepackFgRate prices the FG at
                    // total_outgoing_cost/fg_qty); multi-FG Repack requires each FG's rate to be set
                    // manually (ValidateRepackItems), so it can leave a genuine residual — same as
                    // Disassemble, already plugged to Stock Adjustment below.
                    // SubcontractingDelivery/SubcontractingReturn: per the form's own
                    // showSourceWarehouse/showTargetWarehouse rules (stock-entry-form.component.ts)
                    // both types carry a source AND target warehouse per item — Delivery moves
                    // company stock into the supplier's warehouse, Return moves it back — so they're
                    // the identical stock-to-stock, no-P&L-impact shape as SendToSubcontractor
                    // already handled here (see that case's comment on why the supplier warehouse
                    // needs no bespoke account plumbing).
                    await BuildStockToStockLinesAsync(journal, company, sles);
                    break;

                default:
                    throw new BusinessException(MyERPDomainErrorCodes.StockEntryGlPurposeNotSupported)
                        .WithData("documentType", ((IAccountableDocument)stockEntry).DocumentType)
                        .WithData("purpose", stockEntry.EntryType.ToString());
            }

            // Per ERPNext PR #57190 & PR #57519 (stock_entry/services/gl_composer.py: book_expenses_added_to_stock = True):
            // append balanced Expenses Added To Stock pair per item with non-zero net stock value difference.
            if (await IsBookStockExpenseGlEntriesEnabledAsync())
            {
                var stockExpenseGl = ResolveStockExpenseGlService();
                if (stockExpenseGl != null)
                {
                    foreach (var group in sles.GroupBy(s => s.ItemId))
                    {
                        var netStockValueDiff = group.Sum(s => s.LedgerValue);
                        if (netStockValueDiff != 0m)
                        {
                            await stockExpenseGl.AppendExpensesAddedToStockPairAsync(
                                journal, company, group.Key, netStockValueDiff,
                                stockEntry.CostCenterId,
                                stockEntry.ProjectId);
                        }
                    }
                }
            }
        }

        await _dimensionService.ValidateMandatoryDimensionsAsync(stockEntry.CompanyId, journal.Lines);

        if (journal.Lines.Count > 0)
        {
            journal.Validate();
            journal.Post();
            await _journalRepository.InsertAsync(journal);
        }

        return journal;
    }

    /// <summary>Material Issue: DR Expense (total), CR Stock(warehouse) per SLE. Material
    /// Receipt/ReceiveAtWarehouse: DR Stock(warehouse) per SLE, CR Stock Adjustment (total).</summary>
    private async Task BuildIssueOrReceiptLinesAsync(
        JournalEntry journal, Company company, List<StockLedgerEntry> sles, bool isIssue)
    {
        var otherAccountId = isIssue ? company.DefaultExpenseAccountId : company.DefaultStockAdjustmentAccountId;
        var reason = isIssue
            ? "No expense account configured. Set Default Expense Account in Company settings."
            : "No stock adjustment account configured. Set Default Stock Adjustment Account in Company settings.";
        await BuildSingleSidedStockLinesAsync(journal, company, sles, isStockOut: isIssue, otherAccountId, reason);
    }

    /// <summary>Material Consumption For Manufacture: DR WIP (total), CR Stock(warehouse) per SLE —
    /// same source-only stock-out mechanics as Material Issue, but the RM hasn't left the company
    /// for good. It's been reclassified into work-in-process ahead of the Manufacture entry that
    /// completes the FG, so the offsetting debit is an ASSET account, never Expense.</summary>
    private async Task BuildMaterialConsumptionLinesAsync(
        JournalEntry journal, Company company, List<StockLedgerEntry> sles)
    {
        await BuildSingleSidedStockLinesAsync(journal, company, sles, isStockOut: true, company.DefaultWipAccountId,
            "No WIP account configured. Set Default WIP Account in Company settings.");
    }

    /// <summary>Shared "one other account, N per-warehouse stock lines" shape used by both the
    /// Issue/Receipt builder and the Material Consumption builder above.</summary>
    private async Task BuildSingleSidedStockLinesAsync(
        JournalEntry journal, Company company, List<StockLedgerEntry> sles,
        bool isStockOut, Guid? otherAccountId, string missingAccountReason)
    {
        var total = sles.Sum(s => Math.Abs(s.LedgerValue));
        if (total <= 0) return;

        if (!otherAccountId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("reason", missingAccountReason);
        }
        journal.AddLine(otherAccountId.Value, total, isDebit: isStockOut);

        foreach (var sle in sles)
        {
            var stockAccountId = await _warehouseAccountService.ResolveStockAccountAsync(sle.WarehouseId, company.Id);
            journal.AddLine(stockAccountId, Math.Abs(sle.LedgerValue), isDebit: !isStockOut);
        }
    }

    /// <summary>Transfer/Manufacture/Disassemble: per SLE, DR the resolved stock account for
    /// stock-in (positive StockValue), CR for stock-out (negative). Manufacture and Transfer
    /// balance exactly by construction (the caller derives FG/target value from the same RM/source
    /// cost); Disassemble's FG-out (priced at current balance) and RM-in (priced at a stored or
    /// current rate) can genuinely differ, so any residual is plugged to the Stock Adjustment
    /// account rather than left to fail JournalEntry.Validate()'s zero-tolerance balance check.</summary>
    private async Task BuildStockToStockLinesAsync(JournalEntry journal, Company company, List<StockLedgerEntry> sles)
    {
        var (debitTotal, creditTotal) = await AddStockAccountLinesAsync(journal, company, sles);
        var difference = debitTotal - creditTotal;
        if (difference == 0) return;

        if (!company.DefaultStockAdjustmentAccountId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("reason", "No stock adjustment account configured. Set Default Stock Adjustment Account in Company settings.");
        }
        // debit-heavy (difference > 0) needs a credit to balance, and vice versa.
        journal.AddLine(company.DefaultStockAdjustmentAccountId.Value, Math.Abs(difference), isDebit: difference < 0);
    }

    /// <summary>Manufacture: same per-SLE stock account lines as <see cref="BuildStockToStockLinesAsync"/>,
    /// but when this entry's Work Order has a posted MaterialConsumptionForManufacture entry, the
    /// residual isn't a genuine imbalance — it's exactly the pre-consumed RM value that
    /// <see cref="BuildMaterialConsumptionLinesAsync"/> already debited to WIP earlier (folded into
    /// this entry's FG cost by ManufacturingAppService.GetPriorMaterialConsumptionValueAsync, but
    /// never re-issued as an SLE here). Clear that WIP debit instead of plugging to Stock Adjustment.
    /// Falls back to the ordinary Stock Adjustment plug for a WO with no such prior entry (or no
    /// WO at all), where any residual is a genuine valuation gap same as Disassemble/multi-FG Repack.</summary>
    private async Task BuildManufactureLinesAsync(
        JournalEntry journal, Company company, List<StockLedgerEntry> sles, Guid? workOrderId)
    {
        var (debitTotal, creditTotal) = await AddStockAccountLinesAsync(journal, company, sles);
        var difference = debitTotal - creditTotal;
        if (difference == 0) return;

        var clearsWip = false;
        if (workOrderId.HasValue)
        {
            clearsWip = await _stockEntryRepository.AnyAsync(se =>
                se.WorkOrderId == workOrderId.Value
                && se.EntryType == StockEntryType.MaterialConsumptionForManufacture
                && se.Status == DocumentStatus.Posted);
        }

        if (clearsWip)
        {
            if (!company.DefaultWipAccountId.HasValue)
            {
                throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                    .WithData("reason", "No WIP account configured. Set Default WIP Account in Company settings.");
            }
            journal.AddLine(company.DefaultWipAccountId.Value, Math.Abs(difference), isDebit: difference < 0);
            return;
        }

        if (!company.DefaultStockAdjustmentAccountId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("reason", "No stock adjustment account configured. Set Default Stock Adjustment Account in Company settings.");
        }
        journal.AddLine(company.DefaultStockAdjustmentAccountId.Value, Math.Abs(difference), isDebit: difference < 0);
    }

    /// <summary>Per SLE, adds a line to the resolved stock account: DR for stock-in (positive
    /// StockValue), CR for stock-out (negative). Returns the debit/credit totals so the caller can
    /// plug any residual to whichever "other side" account fits its purpose.</summary>
    private async Task<(decimal DebitTotal, decimal CreditTotal)> AddStockAccountLinesAsync(
        JournalEntry journal, Company company, List<StockLedgerEntry> sles)
    {
        decimal debitTotal = 0, creditTotal = 0;
        foreach (var sle in sles)
        {
            var value = sle.LedgerValue;
            if (value == 0) continue;
            var stockAccountId = await _warehouseAccountService.ResolveStockAccountAsync(sle.WarehouseId, company.Id);
            var isDebit = value > 0;
            journal.AddLine(stockAccountId, Math.Abs(value), isDebit: isDebit);
            if (isDebit) debitTotal += value; else creditTotal += -value;
        }
        return (debitTotal, creditTotal);
    }

    /// <summary>
    /// Posts a Subcontracting Receipt or its return. Per ERPNext subcontracting_receipt
    /// gl_composer.py, for each row:
    /// DR finished good stock with the ledger value, CR service expense with the supplier's charge
    /// (which the Purchase Invoice debits), CR expense with the rest; then CR supplier warehouse
    /// stock / DR expense with the raw materials used. A return carries negative values and so
    /// posts the mirror image. Returns null when nothing has value or perpetual inventory is off.
    /// </summary>
    public async Task<JournalEntry?> PostSubcontractingReceiptAsync(
        MyERP.Purchasing.Entities.SubcontractingReceipt receipt,
        IReadOnlyList<MyERP.Purchasing.DomainServices.SubcontractingReceiptGlRow> rows)
    {
        await ValidatePostingPeriodAsync(receipt.CompanyId, receipt.PostingDate, receipt.DocumentType);

        var company = await _companyRepository.GetAsync(receipt.CompanyId);
        if (!company.EnablePerpetualInventory) return null;

        var totals = new Dictionary<(Guid AccountId, Guid? CostCenterId, Guid? ProjectId), decimal>();
        void Add(Guid accountId, Guid? costCenterId, Guid? projectId, decimal debit)
        {
            var key = (accountId, costCenterId, projectId);
            totals[key] = totals.GetValueOrDefault(key) + debit;
        }

        foreach (var row in rows)
        {
            if (row.StockValueDifference == 0m && row.ServiceCost == 0m && row.Amount == 0m && row.Consumed.Count == 0)
                continue;

            var expenseAccountId = row.ExpenseAccountId ?? company.DefaultExpenseAccountId
                ?? throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                    .WithData("reason", "No expense account configured. Set Default Expense Account in Company settings.");
            var costCenterId = row.CostCenterId ?? company.DefaultCostCenterId;

            if (row.StockValueDifference != 0m)
            {
                Add(await _warehouseAccountService.ResolveStockAccountAsync(row.WarehouseId, company.Id, row.ItemId),
                    null, null, row.StockValueDifference);
                Add(expenseAccountId, costCenterId, row.ProjectId, row.ServiceCost - row.StockValueDifference);
                Add(row.ServiceExpenseAccountId ?? expenseAccountId, costCenterId, row.ProjectId, -row.ServiceCost);

                // Receipt amount the ledger did not take into stock. Without an adjustment account it
                // stays in the expense account.
                var divisionalLoss = row.Amount - row.StockValueDifference;
                if (divisionalLoss != 0m && company.DefaultStockAdjustmentAccountId.HasValue)
                {
                    Add(company.DefaultStockAdjustmentAccountId.Value, costCenterId, row.ProjectId, divisionalLoss);
                    Add(expenseAccountId, costCenterId, row.ProjectId, -divisionalLoss);
                }
            }

            foreach (var rm in row.Consumed)
            {
                Add(await _warehouseAccountService.ResolveStockAccountAsync(rm.WarehouseId, company.Id, rm.ItemId),
                    null, null, -rm.Amount);
                Add(rm.ExpenseAccountId ?? expenseAccountId, rm.CostCenterId ?? costCenterId, row.ProjectId, rm.Amount);
            }
        }

        var lines = totals.Where(t => t.Value != 0m).ToList();
        if (lines.Count == 0) return null;

        var postingDay = receipt.PostingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var fiscalYear = await _fiscalYearRepository.FindAsync(fy =>
            fy.CompanyId == receipt.CompanyId &&
            !fy.IsClosed &&
            fy.StartDate < nextDay &&
            fy.EndDate >= postingDay)
            ?? throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("date", receipt.PostingDate);

        var journal = new JournalEntry(CreateGuid(), receipt.CompanyId, fiscalYear.Id, receipt.PostingDate, receipt.TenantId)
        {
            ReferenceType = receipt.DocumentType,
            ReferenceId = receipt.Id,
        };
        foreach (var (key, debit) in lines.OrderByDescending(l => l.Value))
        {
            journal.AddLineWithDimensions(
                key.AccountId, Math.Abs(debit), isDebit: debit > 0m, key.CostCenterId, key.ProjectId);
        }

        await _dimensionService.ValidateMandatoryDimensionsAsync(receipt.CompanyId, journal.Lines);
        journal.Validate();
        journal.Post();
        await _journalRepository.InsertAsync(journal);
        return journal;
    }

    /// <summary>
    /// Records what an internal transfer leg is worth in its bank account's own currency. The two banks of a
    /// transfer can differ in currency, so the payment's single currency cannot describe both legs.
    /// </summary>
    public async Task TagAccountCurrencyAsync(Guid companyId, JournalEntryLine line, decimal amountInAccountCurrency)
    {
        var accountRepository = LazyServiceProvider?.LazyGetService<IRepository<Account, Guid>>();
        if (accountRepository == null || amountInAccountCurrency <= 0m)
            return;

        var account = await accountRepository.FindAsync(line.AccountId);
        var company = await _companyRepository.FindAsync(companyId);
        if (string.IsNullOrWhiteSpace(account?.Currency)
            || string.Equals(account.Currency, company?.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        line.SetAccountCurrencyAmount(
            account.Currency, amountInAccountCurrency, Math.Round(line.Amount / amountInAccountCurrency, 9));
    }

    /// <summary>
    /// Reverses the posted GL Journal Entry linked to a cancelled document, if one exists, by
    /// posting a new contra entry — same posting date, every line's debit/credit flipped, full
    /// party/dimension fidelity preserved (see JournalEntry.AddReversalLine). Per the
    /// accounts-controller cancel protocol: the original entry is never touched — both it and the
    /// reversal stay Status=Posted, netting to zero within the period while remaining individually
    /// visible for audit. No-op if the document never posted GL (no matching entry found). Relies on
    /// the caller's own document-status guard (e.g. entity.Cancel() throwing on an already-cancelled
    /// document) to prevent this being invoked twice for the same voucher — it does not itself
    /// detect an existing reversal, matching ReversePleForDocumentAsync's existing behavior below.
    /// </summary>
    public async Task ReverseGlForDocumentAsync(string voucherType, Guid voucherId)
    {
        var query = await GetJournalQueryWithLinesAsync();
        // Excludes ExchangeGainOrLoss and PaymentTax: a Payment Entry can have its main GL JE plus
        // one or more per-reference exchange gain/loss JEs AND a separate tax JE, all sharing the
        // same (ReferenceType, ReferenceId) — those are reversed separately via
        // ReverseExchangeGainLossJournalEntriesAsync / ReversePaymentTaxJournalEntriesAsync, since an
        // unreconcile/cancel of one shouldn't touch the others.
        // Reverses ALL remaining posted JEs for this document (e.g. main invoice JE + write-off JE +
        // common-party reconciliation JE + expenses-added-to-stock JE), skipping any already reversed.
        var linked = query.Where(j =>
            j.ReferenceType == voucherType && j.ReferenceId == voucherId
            && j.Status == DocumentStatus.Posted).ToList();

        var alreadyReversedIds = linked
            .Where(j => j.ReversalOfId.HasValue)
            .Select(j => j.ReversalOfId!.Value)
            .ToHashSet();

        var originals = linked.Where(j =>
            j.VoucherType != JournalEntryVoucherType.Reversal
            && j.VoucherType != JournalEntryVoucherType.ExchangeGainOrLoss
            && j.VoucherType != JournalEntryVoucherType.PaymentTax
            && !alreadyReversedIds.Contains(j.Id)).ToList();

        foreach (var original in originals)
        {
            await ReverseJournalEntryAsync(original);
        }
    }

    /// <summary>
    /// Reverses every posted exchange gain/loss Journal Entry linked to a document — e.g. the
    /// per-reference FX JEs a multi-currency Payment Entry posts alongside its main GL, or an invoice
    /// settled via reconciliation. Matches directly on ReferenceType/ReferenceId OR on lines with
    /// matching AgainstVoucherType/AgainstVoucherId. Reverses ALL matches. No-op if none are posted.
    /// </summary>
    public virtual async Task ReverseExchangeGainLossJournalEntriesAsync(string voucherType, Guid voucherId)
    {
        var query = await GetJournalQueryWithLinesAsync();
        var entries = query.Where(j =>
            j.Status == DocumentStatus.Posted
            && j.VoucherType == JournalEntryVoucherType.ExchangeGainOrLoss
            && ((j.ReferenceType == voucherType && j.ReferenceId == voucherId)
                || j.Lines.Any(l => l.AgainstVoucherType == voucherType && l.AgainstVoucherId == voucherId))).ToList();

        foreach (var entry in entries)
            await ReverseJournalEntryAsync(entry);
    }

    /// <summary>
    /// Reverses every posted Payment Entry tax Journal Entry linked to a document — see
    /// PaymentEntryAppService.PostAsync's "Payment Entry Tax GL Posting" block, which builds this
    /// as a separate JE from the payment's main GL. Only one is ever posted per Payment Entry today,
    /// but reverses ALL matches for the same reason <see cref="ReverseExchangeGainLossJournalEntriesAsync"/>
    /// does — no-op if none are posted.
    /// </summary>
    public async Task ReversePaymentTaxJournalEntriesAsync(string voucherType, Guid voucherId)
    {
        var query = await GetJournalQueryWithLinesAsync();
        var entries = query.Where(j =>
            j.ReferenceType == voucherType && j.ReferenceId == voucherId
            && j.Status == DocumentStatus.Posted
            && j.VoucherType == JournalEntryVoucherType.PaymentTax).ToList();

        foreach (var entry in entries)
            await ReverseJournalEntryAsync(entry);
    }

    private async Task<IQueryable<JournalEntry>> GetJournalQueryWithLinesAsync()
    {
        try
        {
            var withDetails = await _journalRepository.WithDetailsAsync(j => j.Lines);
            if (withDetails != null) return withDetails;
        }
        catch
        {
            // Fallback if WithDetailsAsync is not configured or unsupported in mock/provider
        }

        return await _journalRepository.GetQueryableAsync();
    }

    /// <summary>
    /// Same contra-entry reversal as <see cref="ReverseGlForDocumentAsync"/>, but looked up by
    /// the Journal Entry's own Id rather than a (ReferenceType, ReferenceId) pair — for callers
    /// like Asset depreciation JEs that never set those reference fields (each period's JE is
    /// linked back via DepreciationScheduleEntry.JournalEntryId instead), so there's nothing
    /// for the ReferenceType-based lookup to find. No-op if the JE isn't Posted (already
    /// reversed, or never existed).
    /// </summary>
    public async Task ReverseGlForJournalEntryAsync(Guid journalEntryId)
    {
        var query = await GetJournalQueryWithLinesAsync();
        var original = query.FirstOrDefault(j => j.Id == journalEntryId);
        if (original == null)
        {
            var fallbackQuery = await _journalRepository.GetQueryableAsync();
            original = fallbackQuery.FirstOrDefault(j => j.Id == journalEntryId);
        }
        if (original == null)
        {
            original = await _journalRepository.FindAsync(journalEntryId);
        }

        if (original == null || original.Status != DocumentStatus.Posted
            || original.VoucherType == JournalEntryVoucherType.Reversal)
        {
            return;
        }

        var alreadyReversed = query.Any(j =>
            j.ReversalOfId == original.Id && j.Status == DocumentStatus.Posted);
        if (alreadyReversed)
        {
            return;
        }

        await ReverseJournalEntryAsync(original);
    }

    private async Task ReverseJournalEntryAsync(JournalEntry original)
    {
        var reversal = new JournalEntry(
            CreateGuid(), original.CompanyId, original.FiscalYearId, original.PostingDate, original.TenantId)
        {
            ReferenceType = original.ReferenceType,
            ReferenceId = original.ReferenceId,
            ReferenceNumber = original.ReferenceNumber,
            VoucherType = JournalEntryVoucherType.Reversal,
            ReversalOfId = original.Id,
            IsMultiCurrency = original.IsMultiCurrency,
        };

        foreach (var line in original.Lines)
            reversal.AddReversalLine(line);

        reversal.Post();
        await _journalRepository.InsertAsync(reversal);
    }

    /// <summary>
    /// Reverse all PLE entries for a cancelled document by creating reversal entries.
    /// </summary>
    public async Task ReversePleForDocumentAsync(string voucherType, Guid voucherId)
    {
        var query = await _pleRepository.GetQueryableAsync();
        var entries = query
            .Where(e => e.VoucherType == voucherType && e.VoucherId == voucherId && !e.IsReversal)
            .ToList();

        foreach (var entry in entries)
        {
            await _pleService.CreateReversalAsync(entry);
        }
    }

    /// <summary>
    /// Validates actual GL expense against budget (Level 3 enforcement).
    /// Call this when posting expense GL entries (SI/PI/JE with debit to expense accounts).
    /// </summary>
    public async Task ValidateBudgetOnPostingAsync(
        Guid companyId, DateTime postingDate,
        IEnumerable<BudgetCheckItem> expenseItems, Guid? tenantId)
    {
        // Resolve fiscal year for the posting date (date-only bounds so timestamped FY-end postings still validate budget)
        var postingDay = postingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
        var fiscalYear = fyQuery
            .Where(fy => fy.CompanyId == companyId
                && fy.StartDate < nextDay
                && fy.EndDate >= postingDay)
            .OrderBy(fy => fy.IsClosed)
            .ThenByDescending(fy => fy.StartDate)
            .FirstOrDefault();

        if (fiscalYear == null) return; // No FY = no budget to check

        await _budgetValidationService.ValidateForActualExpenseAsync(
            companyId, fiscalYear.Id, postingDate, expenseItems, tenantId);
    }

    /// <summary>
    /// Validates that the posting date does not fall in a closed accounting period
    /// or before the company's accounts frozen date.
    /// Per ERPNext: accounting period closure is per-document-type, not blanket.
    /// Users with the period's exempted role can bypass.
    /// Public so cancel paths can also validate before reversing.
    /// </summary>
    public async Task ValidatePostingPeriodAsync(Guid companyId, DateTime postingDate, string documentType, IEnumerable<string>? currentUserRoles = null)
    {
        // Check accounts frozen date — uses cached company settings (5-min TTL)
        // to avoid hitting the database on every single posting operation.
        // Date-only comparison prevents timestamped postings on the frozen cutoff day from bypassing the lock.
        var postingDay = postingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var cachedSettings = await _companySettingsCache.GetAsync(companyId);
        if (cachedSettings.AccountsFrozenTillDate.HasValue && postingDay <= cachedSettings.AccountsFrozenTillDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountingPeriodClosed)
                .WithData("frozenTill", cachedSettings.AccountsFrozenTillDate.Value.ToString("yyyy-MM-dd"))
                .WithData("postingDate", postingDate.ToString("yyyy-MM-dd"));
        }

        // Check fiscal year exists and is open for the posting date
        var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
        var fiscalYear = fyQuery
            .Where(fy => fy.CompanyId == companyId
                && fy.StartDate < nextDay
                && fy.EndDate >= postingDay)
            .OrderBy(fy => fy.IsClosed)
            .ThenByDescending(fy => fy.StartDate)
            .FirstOrDefault();

        if (fiscalYear == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", postingDate.ToString("yyyy-MM-dd"))
                .WithData("companyId", companyId);
        }

        if (fiscalYear.IsClosed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", postingDate.ToString("yyyy-MM-dd"))
                .WithData("fiscalYear", fiscalYear.Name);
        }

        // Check accounting period closure — per document type (date-only bounds prevent timestamped end-day bypass)
        var periodsQuery = await _periodRepository.GetQueryableAsync();
        var closedPeriod = periodsQuery
            .Where(p => !p.IsDisabled
                && p.IsClosed
                && p.StartDate < nextDay
                && p.EndDate >= postingDay
                && p.CompanyId == companyId)
            .FirstOrDefault();

        if (closedPeriod != null && closedPeriod.IsClosedForDocumentType(documentType))
        {
            // Exempted role bypass: if user has the exempted role, allow through
            if (!string.IsNullOrWhiteSpace(closedPeriod.ExemptedRole)
                && currentUserRoles != null
                && currentUserRoles.Contains(closedPeriod.ExemptedRole, StringComparer.OrdinalIgnoreCase))
            {
                return; // bypass — user has the exempted role
            }

            throw new BusinessException(MyERPDomainErrorCodes.AccountingPeriodClosed)
                .WithData("period", closedPeriod.PeriodName)
                .WithData("postingDate", postingDate.ToString("yyyy-MM-dd"));
        }
    }

    /// <summary>
    /// Computes reversal posting date, period/freeze validation date, and cancellation flag
    /// for GL and Payment Ledger reversal entries per ERPNext PR #69694
    /// (<c>general_ledger.py: make_reverse_gl_entries</c>):
    /// when Immutable Ledger is enabled, reversals book on <paramref name="explicitPostingDate"/> or
    /// <paramref name="cancellationDate"/> (with <c>IsCancelled = false</c>) and validate against that same date.
    /// </summary>
    public static (DateTime ReversalPostingDate, DateTime ValidationDate, bool MarkCancelled) ResolveReversalDates(
        bool immutableLedgerEnabled,
        DateTime originalPostingDate,
        DateTime? explicitPostingDate,
        DateTime cancellationDate)
    {
        if (immutableLedgerEnabled)
        {
            var effective = (explicitPostingDate ?? cancellationDate).Date;
            return (effective, effective, false);
        }

        var date = (explicitPostingDate ?? originalPostingDate).Date;
        return (date, date, true);
    }

    /// <summary>
    /// Enforces both document read permission and target ledger (<c>GL Entry</c> / <c>Stock Ledger Entry</c>)
    /// read permission before generating a ledger preview per ERPNext PR #62679 (<c>stock_controller.py</c>).
    /// </summary>
    public static void ValidateLedgerPreviewAccess(
        string ledgerType,
        bool hasDocumentReadPermission,
        bool hasLedgerReadPermission)
    {
        if (!hasDocumentReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not permitted to read the source document for ledger preview.");
        }

        if (!hasLedgerReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("ledgerType", ledgerType)
                .WithData("detail", $"Not permitted to read {ledgerType} for ledger preview.");
        }
    }

    /// <summary>
    /// Determines whether the Accounting/Stock Ledger preview button should be displayed on a draft
    /// document per ERPNext PR #62679 (<c>ledger_preview.js</c>).
    /// </summary>
    public static bool ShouldShowLedgerPreviewButton(bool isNewDocument, bool isDraft, bool canReadLedger)
        => !isNewDocument && isDraft && canReadLedger;

    /// <summary>
    /// Applies field-level data masking to ledger preview rows per ERPNext PR #62796
    /// (<c>ledger_preview.py: mask_dict_results</c>), replacing values for any field in
    /// <paramref name="maskedFieldNames"/> with <c>"********"</c>.
    /// </summary>
    public static List<Dictionary<string, object?>> MaskLedgerPreviewEntries(
        IEnumerable<IDictionary<string, object?>>? entries,
        IReadOnlySet<string>? maskedFieldNames)
    {
        var result = new List<Dictionary<string, object?>>();
        if (entries == null)
        {
            return result;
        }

        var hasMasks = maskedFieldNames != null && maskedFieldNames.Count > 0;
        foreach (var row in entries)
        {
            var copy = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in row)
            {
                copy[key] = hasMasks && maskedFieldNames!.Contains(key) ? "********" : value;
            }
            result.Add(copy);
        }

        return result;
    }

    /// <summary>
    /// Determines whether cancelling a large Journal Entry should enqueue a background job per ERPNext PR #60619
    /// (<c>journal_entry.py: cancel</c>): queues only when <c>lineCount &gt; 100</c> AND the doctype's own
    /// <paramref name="metaQueueInBackground"/> flag is NOT already set, preventing nested double-queueing.
    /// </summary>
    public static bool ShouldQueueJournalEntryCancelInBackground(int lineCount, bool metaQueueInBackground)
        => lineCount > 100 && !metaQueueInBackground;
}

/// <summary>Payment allocation against a specific invoice.</summary>
public class PaymentAllocation
{
    public string VoucherType { get; set; } = null!;
    public Guid VoucherId { get; set; }
    public decimal AllocatedAmount { get; set; }
}

/// <summary>
/// Loyalty redemption GL/PLE posting spec for a Sales Invoice:
/// DR ExpenseAccountId / CR ReceivableAccountId for AmountInTransactionCurrency.
/// </summary>
public sealed record LoyaltyRedemptionGlSpec(
    Guid ExpenseAccountId,
    decimal AmountInTransactionCurrency,
    Guid? CostCenterId = null);
