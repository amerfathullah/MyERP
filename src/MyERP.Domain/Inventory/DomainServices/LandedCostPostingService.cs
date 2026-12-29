using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Puts a Landed Cost Voucher on the books. The charge becomes part of what the received goods cost,
/// so the receipt's ledger entries are revalued and the stock account follows the ledger entry by
/// entry: goods still on hand keep their share, goods already sold or used carry theirs to the
/// voucher that moved them out.
/// </summary>
public class LandedCostPostingService : DomainService
{
    public const string VoucherType = "LandedCostVoucher";

    private readonly IRepository<StockLedgerEntry, Guid> _ledgerRepository;
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly LandedCostAssetService _assetService;
    private readonly StockCostAdjustmentService _costAdjustmentService;
    private readonly WarehouseAccountService _warehouseAccountService;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public LandedCostPostingService(
        IRepository<StockLedgerEntry, Guid> ledgerRepository,
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<Company, Guid> companyRepository,
        LandedCostAssetService assetService,
        StockCostAdjustmentService costAdjustmentService,
        WarehouseAccountService warehouseAccountService,
        DocumentPostingOrchestrator postingOrchestrator,
        IDocumentNumberGenerator numberGenerator)
    {
        _ledgerRepository = ledgerRepository;
        _journalRepository = journalRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _companyRepository = companyRepository;
        _assetService = assetService;
        _costAdjustmentService = costAdjustmentService;
        _warehouseAccountService = warehouseAccountService;
        _postingOrchestrator = postingOrchestrator;
        _numberGenerator = numberGenerator;
    }

    public async Task PostAsync(LandedCostVoucher voucher)
    {
        await _postingOrchestrator.ValidatePostingPeriodAsync(voucher.CompanyId, voucher.PostingDate, VoucherType);

        var (adjustments, assetRows) = await BuildAdjustmentsAsync(voucher, sign: 1m);
        var changes = await _costAdjustmentService.ApplyAsync(adjustments);

        var company = await _companyRepository.GetAsync(voucher.CompanyId);
        if (!company.EnablePerpetualInventory) return;

        var received = adjustments.Select(a => a.Entry.Id).ToHashSet();
        await PostVoucherJournalAsync(voucher, company, changes.Where(c => received.Contains(c.Entry.Id)).ToList(), assetRows);
        await PostMovementJournalsAsync(voucher, company, changes.Where(c => !received.Contains(c.Entry.Id)).ToList());
    }

    public async Task ReverseAsync(LandedCostVoucher voucher)
    {
        await _postingOrchestrator.ValidatePostingPeriodAsync(voucher.CompanyId, voucher.PostingDate, VoucherType);

        // Older vouchers put the charge in a zero-quantity entry of their own instead of the receipt's
        // rate. Taking that entry out undoes it; whatever later movements took of it is passed back too.
        var legacy = await _ledgerRepository.GetListAsync(
            e => e.VoucherType == VoucherType && e.VoucherId == voucher.Id && !e.IsCancelled);
        if (legacy.Count > 0)
        {
            var undone = await _costAdjustmentService.RetireEntriesAsync(legacy);
            await _postingOrchestrator.ReverseGlForDocumentAsync(VoucherType, voucher.Id);
            var owner = await _companyRepository.GetAsync(voucher.CompanyId);
            if (owner.EnablePerpetualInventory) await PostMovementJournalsAsync(voucher, owner, undone);
            return;
        }

        var (adjustments, _) = await BuildAdjustmentsAsync(voucher, sign: -1m);
        var changes = await _costAdjustmentService.ApplyAsync(adjustments);

        await _postingOrchestrator.ReverseGlForDocumentAsync(VoucherType, voucher.Id);
        var company = await _companyRepository.GetAsync(voucher.CompanyId);
        if (!company.EnablePerpetualInventory) return;

        var received = adjustments.Select(a => a.Entry.Id).ToHashSet();
        await PostMovementJournalsAsync(voucher, company, changes.Where(c => !received.Contains(c.Entry.Id)).ToList());
    }

    /// <summary>
    /// Finds the ledger entries that brought each voucher row's goods in and splits its charge over
    /// them. Fixed assets have no ledger entry; their rows come back separately.
    /// </summary>
    private async Task<(List<StockCostAdjustment> Adjustments, List<LandedCostItem> AssetRows)> BuildAdjustmentsAsync(LandedCostVoucher voucher, decimal sign)
    {
        var receiptIds = voucher.Items.Select(i => i.ReceiptId).Distinct().ToList();
        var entries = await _ledgerRepository.GetListAsync(
            e => e.VoucherId.HasValue && receiptIds.Contains(e.VoucherId.Value) && e.QuantityChange > 0m && !e.IsCancelled);

        var assetIds = await _assetService.GetFixedAssetItemIdsAsync(voucher);

        var result = new List<StockCostAdjustment>();
        var assetRows = new List<LandedCostItem>();
        for (var index = 0; index < voucher.Items.Count; index++)
        {
            var item = voucher.Items[index];
            if (item.ApplicableCharges == 0m) continue;
            if (assetIds.Contains(item.ItemId))
            {
                assetRows.Add(item);
                continue;
            }

            var candidates = entries
                .Where(e => e.VoucherType == item.ReceiptType && e.VoucherId == item.ReceiptId && e.ItemId == item.ItemId)
                .ToList();
            if (item.ReceiptItemId.HasValue && candidates.Any(e => e.VoucherDetailNo == item.ReceiptItemId))
                candidates = candidates.Where(e => e.VoucherDetailNo == item.ReceiptItemId).ToList();
            // A receipt row can also put rejected goods into another warehouse; they carry no landed cost.
            if (item.WarehouseId.HasValue && candidates.Any(e => e.WarehouseId == item.WarehouseId))
                candidates = candidates.Where(e => e.WarehouseId == item.WarehouseId).ToList();

            var qty = candidates.Sum(e => e.QuantityChange);
            if (qty <= 0m)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{index + 1}: {item.Description ?? "the item"} has no stock movement on its receipt, so it cannot carry landed cost.");

            result.AddRange(candidates.Select(e =>
                new StockCostAdjustment(e, sign * item.ApplicableCharges * e.QuantityChange / qty)));
        }

        return (result, assetRows);
    }

    /// <summary>
    /// The voucher's own journal: credits every charge account and debits stock with what the receipt's
    /// entries actually gained. Standard Cost stock cannot gain anything, so its charge is an expense.
    /// </summary>
    private async Task PostVoucherJournalAsync(LandedCostVoucher voucher, Company company, List<StockValueChange> received, List<LandedCostItem> assetRows)
    {
        var journal = await NewJournalAsync(voucher, voucher.PostingDate, VoucherType, voucher.Id, voucher.VoucherNumber);
        foreach (var charge in voucher.Charges)
        {
            journal.AddLineWithDimensions(charge.ExpenseAccountId, charge.BaseAmount, isDebit: false,
                costCenterId: charge.CostCenterId, projectId: charge.ProjectId, description: charge.Description);
        }

        var stock = await SumByStockAccountAsync(received, company.Id);
        foreach (var row in assetRows)
        {
            var accountId = await _assetService.ResolveDebitAccountAsync(company.Id, row, company.DefaultInventoryAccountId);
            if (accountId.HasValue)
                stock[accountId.Value] = stock.GetValueOrDefault(accountId.Value) + row.ApplicableCharges;
        }

        foreach (var (accountId, amount) in stock.Where(s => s.Value != 0m))
            journal.AddLine(accountId, Math.Abs(amount), isDebit: amount > 0m, description: "Landed cost added to stock");

        var expensed = voucher.TotalCharges - stock.Values.Sum();
        if (expensed != 0m)
        {
            journal.AddLineWithDimensions(ExpenseAccount(company) ?? voucher.Charges[0].ExpenseAccountId, Math.Abs(expensed), isDebit: expensed > 0m,
                costCenterId: company.DefaultCostCenterId, description: "Landed cost not carried by stock");
        }

        await SaveAsync(journal);
    }

    /// <summary>
    /// One journal per voucher that moved the goods on, filed under that voucher so that cancelling it
    /// takes the landed cost back together with its own entries. Dated no earlier than the landed cost
    /// voucher, which keeps closed periods untouched.
    /// </summary>
    private async Task PostMovementJournalsAsync(LandedCostVoucher voucher, Company company, IReadOnlyList<StockValueChange> moved)
    {
        foreach (var group in moved
            .Where(c => c.Entry.VoucherId.HasValue && c.Entry.VoucherType != null)
            .GroupBy(c => (VoucherType: c.Entry.VoucherType!, VoucherId: c.Entry.VoucherId!.Value)))
        {
            var stock = (await SumByStockAccountAsync(group, company.Id)).Where(s => s.Value != 0m).ToList();
            if (stock.Count == 0) continue;

            var movedOn = group.Max(c => c.Entry.PostingDate).Date;
            var date = movedOn > voucher.PostingDate ? movedOn : voucher.PostingDate;
            await _postingOrchestrator.ValidatePostingPeriodAsync(company.Id, date, group.Key.VoucherType);

            var original = await FindJournalAsync(group.Key.VoucherType, group.Key.VoucherId);
            var journal = await NewJournalAsync(voucher, date, group.Key.VoucherType, group.Key.VoucherId, original?.ReferenceNumber);
            foreach (var (accountId, amount) in stock)
                journal.AddLine(accountId, Math.Abs(amount), isDebit: amount > 0m, description: "Landed cost on goods moved");

            var net = stock.Sum(s => s.Value);
            if (net != 0m)
            {
                var counterAccount = await CounterAccountAsync(group.Key.VoucherType, original, group.ToList(), company)
                    ?? voucher.Charges[0].ExpenseAccountId;
                journal.AddLineWithDimensions(counterAccount, Math.Abs(net), isDebit: net < 0m,
                    costCenterId: company.DefaultCostCenterId, description: "Landed cost on goods moved");
            }

            await SaveAsync(journal);
        }
    }

    private async Task<Dictionary<Guid, decimal>> SumByStockAccountAsync(IEnumerable<StockValueChange> changes, Guid companyId)
    {
        var totals = new Dictionary<Guid, decimal>();
        foreach (var group in changes.GroupBy(c => c.Entry.WarehouseId))
        {
            var accountId = await _warehouseAccountService.ResolveStockAccountAsync(group.Key, companyId);
            totals[accountId] = totals.GetValueOrDefault(accountId) + group.Sum(c => c.ValueChange);
        }

        return totals;
    }

    /// <summary>
    /// Deliveries and stock entries post nothing but stock against one other account, so the difference
    /// goes to the account they used. Other vouchers mix in receivables and payables: company default.
    /// Null when the company has none; the cost then stays on the charge's own expense account.
    /// </summary>
    private async Task<Guid?> CounterAccountAsync(
        string voucherType, JournalEntry? original, List<StockValueChange> changes, Company company)
    {
        if (original != null && voucherType is "DeliveryNote" or "StockEntry")
        {
            var stockAccounts = (await SumByStockAccountAsync(changes, company.Id)).Keys.ToHashSet();
            var counter = original!.Lines.Where(l => !stockAccounts.Contains(l.AccountId))
                .OrderByDescending(l => l.Amount).FirstOrDefault();
            if (counter != null) return counter.AccountId;
        }

        return ExpenseAccount(company);
    }

    private static Guid? ExpenseAccount(Company company) =>
        company.DefaultExpenseAccountId ?? company.DefaultStockAdjustmentAccountId;

    private async Task<JournalEntry?> FindJournalAsync(string voucherType, Guid voucherId)
    {
        var query = await _journalRepository.WithDetailsAsync(j => j.Lines);
        return query
            .Where(j => j.ReferenceType == voucherType && j.ReferenceId == voucherId
                && j.Status == DocumentStatus.Posted && j.ReversalOfId == null)
            .OrderBy(j => j.CreationTime)
            .FirstOrDefault();
    }

    private async Task<JournalEntry> NewJournalAsync(
        LandedCostVoucher voucher, DateTime date, string referenceType, Guid referenceId, string? referenceNumber)
    {
        var day = date.Date;
        var fiscalYear = (await _fiscalYearRepository.GetListAsync(fy => fy.CompanyId == voucher.CompanyId && !fy.IsClosed))
            .FirstOrDefault(fy => fy.StartDate.Date <= day && fy.EndDate.Date >= day)
            ?? throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", date.ToString("yyyy-MM-dd"));

        return new JournalEntry(GuidGenerator.Create(), voucher.CompanyId, fiscalYear.Id, date, voucher.TenantId)
        {
            EntryNumber = await _numberGenerator.GenerateAsync("JE", voucher.CompanyId),
            ReferenceType = referenceType,
            ReferenceId = referenceId,
            ReferenceNumber = referenceNumber,
            Narration = $"Landed cost allocation ({voucher.VoucherNumber})",
        };
    }

    private async Task SaveAsync(JournalEntry journal)
    {
        journal.Validate();
        journal.Post();
        await _journalRepository.InsertAsync(journal);
    }
}
