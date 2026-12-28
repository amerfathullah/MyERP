using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Dtos;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory;

[Authorize(MyERPPermissions.LandedCostVouchers.Default)]
public class LandedCostVoucherAppService : ApplicationService, ILandedCostVoucherAppService
{
    private readonly IRepository<LandedCostVoucher, Guid> _repository;
    private readonly IRepository<SerialNo, Guid> _serialNoRepository;
    private readonly IRepository<PurchaseReceipt, Guid> _purchaseReceiptRepository;
    private readonly IRepository<PurchaseInvoice, Guid> _purchaseInvoiceRepository;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly StockValuationService _valuationService;
    private readonly BinService _binService;
    private readonly WarehouseAccountService _warehouseAccountService;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public LandedCostVoucherAppService(
        IRepository<LandedCostVoucher, Guid> repository,
        IRepository<SerialNo, Guid> serialNoRepository,
        IRepository<PurchaseReceipt, Guid> purchaseReceiptRepository,
        IRepository<PurchaseInvoice, Guid> purchaseInvoiceRepository,
        IRepository<JournalEntry, Guid> journalEntryRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        StockValuationService valuationService,
        BinService binService,
        WarehouseAccountService warehouseAccountService,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _serialNoRepository = serialNoRepository;
        _purchaseReceiptRepository = purchaseReceiptRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _journalEntryRepository = journalEntryRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _valuationService = valuationService;
        _binService = binService;
        _warehouseAccountService = warehouseAccountService;
        _numberGenerator = numberGenerator;
    }

    /// <summary>
    /// Resolves the real Warehouse for a landed-cost item's source receipt.
    /// LandedCostItem.ReceiptId is the source document's ID (a PurchaseReceipt or PurchaseInvoice),
    /// NOT a warehouse ID — both document types carry a single header-level WarehouseId.
    /// </summary>
    private async Task<Guid?> ResolveWarehouseIdAsync(string receiptType, Guid receiptId, Guid? itemId = null)
    {
        if (receiptType == "PurchaseReceipt")
        {
            var pr = await _purchaseReceiptRepository.FindAsync(receiptId);
            if (pr == null) return null;
            if (itemId.HasValue)
            {
                var itemWh = pr.Items.FirstOrDefault(i => i.ItemId == itemId.Value && i.WarehouseId.HasValue)?.WarehouseId;
                if (itemWh.HasValue) return itemWh.Value;
            }
            return pr.WarehouseId;
        }
        if (receiptType == "PurchaseInvoice")
        {
            var pi = await _purchaseInvoiceRepository.FindAsync(receiptId);
            if (pi == null) return null;
            if (itemId.HasValue)
            {
                var itemWh = pi.Items.FirstOrDefault(i => i.ItemId == itemId.Value && i.WarehouseId.HasValue)?.WarehouseId;
                if (itemWh.HasValue) return itemWh.Value;
            }
            return pi.WarehouseId;
        }
        if (receiptType == "StockEntry")
        {
            var stockEntryRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
            var seQuery = await stockEntryRepo.WithDetailsAsync(se => se.Items);
            var se = seQuery.FirstOrDefault(s => s.Id == receiptId);
            if (se != null)
            {
                if (itemId.HasValue)
                {
                    var item = se.Items.FirstOrDefault(i => i.ItemId == itemId.Value && i.TargetWarehouseId.HasValue);
                    if (item != null) return item.TargetWarehouseId;
                }
                return se.Items.FirstOrDefault(i => i.TargetWarehouseId.HasValue)?.TargetWarehouseId;
            }
        }
        if (string.Equals(receiptType, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase))
        {
            var scrRepo = LazyServiceProvider?.LazyGetService<IRepository<SubcontractingReceipt, Guid>>();
            if (scrRepo != null)
            {
                var scr = await scrRepo.FindAsync(receiptId);
                if (scr != null)
                {
                    if (itemId.HasValue)
                    {
                        var itemWh = scr.Items.FirstOrDefault(i => i.ItemId == itemId.Value && i.WarehouseId.HasValue)?.WarehouseId;
                        if (itemWh.HasValue) return itemWh.Value;
                    }
                    return scr.WarehouseId;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Guards a receipt reference before it's allowed onto a Landed Cost Voucher: must belong to
    /// the same company as the voucher and be submitted. Purchase Invoices additionally require
    /// UpdateStock (gotcha #280); Stock Entries are restricted to Manufacture and Repack per
    /// ERPNext PR #62315 (commit 96d3101955), matching GetReceiptItemsAsync.
    /// </summary>
    private async Task<HashSet<Guid>> ValidateReceiptForLandedCostAsync(string receiptType, Guid receiptId, Guid companyId)
    {
        if (string.Equals(receiptType, "PurchaseReceipt", StringComparison.OrdinalIgnoreCase))
        {
            var pr = await _purchaseReceiptRepository.GetAsync(receiptId);
            if (pr.CompanyId != companyId)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Purchase Receipt '{pr.ReceiptNumber}' belongs to a different company.");
            if (pr.Status != Core.DocumentStatus.Submitted)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Purchase Receipt '{pr.ReceiptNumber}' must be submitted.");
            return pr.Items.Select(i => i.ItemId).ToHashSet();
        }
        else if (string.Equals(receiptType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var pi = await _purchaseInvoiceRepository.GetAsync(receiptId);
            if (pi.CompanyId != companyId)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Purchase Invoice '{pi.InvoiceNumber}' belongs to a different company.");
            if (pi.Status != Core.DocumentStatus.Submitted && pi.Status != Core.DocumentStatus.Posted)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Purchase Invoice '{pi.InvoiceNumber}' must be submitted.");
            if (!pi.UpdateStock)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Purchase Invoice '{pi.InvoiceNumber}' does not have Update Stock enabled. Landed Cost Voucher can only apply to Purchase Invoices with Update Stock.");
            return pi.Items.Select(i => i.ItemId).ToHashSet();
        }
        else if (string.Equals(receiptType, "StockEntry", StringComparison.OrdinalIgnoreCase))
        {
            var stockEntryRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
            var se = await stockEntryRepo.GetAsync(receiptId);
            if (se.CompanyId != companyId)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Stock Entry '{se.EntryNumber}' belongs to a different company.");
            if (se.Status != Core.DocumentStatus.Submitted && se.Status != Core.DocumentStatus.Posted)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Stock Entry '{se.EntryNumber}' must be submitted.");
            // Per ERPNext PR #62315 (commit 96d3101955): Landed Cost Voucher can only be made against Manufacture or Repack
            if (se.EntryType != StockEntryType.Manufacture &&
                se.EntryType != StockEntryType.Repack)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Landed Cost Voucher can only be made against a Manufacture or Repack Stock Entry. Stock Entry '{se.EntryNumber}' is a {se.EntryType}.");
            return se.Items.Select(i => i.ItemId).ToHashSet();
        }
        else if (string.Equals(receiptType, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase))
        {
            var scrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingReceipt, Guid>>();
            var scr = await scrRepo.GetAsync(receiptId);
            if (scr.CompanyId != companyId)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Subcontracting Receipt '{scr.ReceiptNumber}' belongs to a different company.");
            if (scr.Status != SubcontractingReceiptStatus.Submitted)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Subcontracting Receipt '{scr.ReceiptNumber}' must be submitted.");
            if (scr.IsReturn)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Subcontracting Receipt '{scr.ReceiptNumber}' is a return and cannot receive landed costs.");
            return LandedCostVoucher.FilterEligibleSubcontractingReceiptItems(scr.Items)
                .Select(i => i.ItemId)
                .ToHashSet();
        }
        else
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Unsupported receipt type: {receiptType}");
        }
    }

    public async Task<PagedResultDto<LandedCostVoucherDto>> GetListAsync(GetLandedCostVoucherListDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(l => l.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(l => (l.VoucherNumber ?? "").Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderByDescending(l => l.PostingDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<LandedCostVoucherDto>(totalCount, items.Select(x => ObjectMapper.Map<LandedCostVoucher, LandedCostVoucherDto>(x)).ToList());
    }

    public async Task<LandedCostVoucherDto> GetAsync(Guid id)
    {
        var lcv = (await _repository.WithDetailsAsync()).First(l => l.Id == id);
        return ObjectMapper.Map<LandedCostVoucher, LandedCostVoucherDto>(lcv);
    }

    [Authorize(MyERPPermissions.LandedCostVouchers.Create)]
    public async Task<LandedCostVoucherDto> CreateAsync(CreateLandedCostVoucherDto input)
    {
        if (input.Items == null || !input.Items.Any())
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.LandedCostHasNoItems);
        if (input.Charges == null || !input.Charges.Any())
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.LandedCostHasNoCharges);

        // Validate all items are active
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        await itemValidation.ValidateItemsForTransactionAsync(input.Items.Select(i => i.ItemId).ToArray());

        var lcv = new LandedCostVoucher(GuidGenerator.Create(), input.CompanyId,
            input.PostingDate, CurrentTenant.Id)
        {
            VoucherNumber = await _numberGenerator.GenerateAsync("LCV", input.CompanyId),
            DistributionMethod = input.DistributionMethod,
            Notes = input.Notes,
        };

        // Re-validate each referenced receipt server-side (company match + submitted status),
        // instead of trusting that the caller went through GetReceiptItemsAsync first — that
        // method applies these same checks, but CreateAsync is a public endpoint in its own
        // right and nothing stops a direct call with an arbitrary ReceiptId from a different
        // company or a Draft/Cancelled document. Per ERPNext validate_receipt_documents.
        var receiptItemIds = new Dictionary<(string Type, Guid Id), HashSet<Guid>>();
        foreach (var item in input.Items)
        {
            var key = (item.ReceiptType, item.ReceiptId);
            if (!receiptItemIds.ContainsKey(key))
                receiptItemIds[key] = await ValidateReceiptForLandedCostAsync(item.ReceiptType, item.ReceiptId, input.CompanyId);

            // ERPNext validate_line_items: the item must actually be a row of the referenced document.
            if (!receiptItemIds[key].Contains(item.ItemId))
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Item {item.ItemId} does not exist in the referenced {item.ReceiptType}.");
        }

        foreach (var item in input.Items)
        {
            lcv.AddItem(item.ReceiptId, item.ReceiptType, item.ItemId,
                item.Quantity, item.Amount, item.Description, item.ApplicableCharges);
        }

        // Validate all charge expense accounts belong to the voucher's company (per ERPNext validate_expense_accounts)
        // and are not Receivable/Payable party accounts (ERPNext PR #66608)
        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var expenseAccountIds = input.Charges.Select(c => c.ExpenseAccountId).Distinct().ToList();
        var accountQuery = await accountRepo.GetQueryableAsync();
        var accounts = accountQuery.Where(a => expenseAccountIds.Contains(a.Id)).ToList();
        var accountById = accounts.ToDictionary(a => a.Id);
        foreach (var account in accounts)
        {
            if (account.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("accountCompany", account.CompanyId)
                    .WithData("voucherCompany", input.CompanyId);
            }
            if (account.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                    .WithData("accountCode", account.AccountCode)
                    .WithData("accountName", account.AccountName);
            }
        }
        for (int i = 0; i < input.Charges.Length; i++)
        {
            if (accountById.TryGetValue(input.Charges[i].ExpenseAccountId, out var chargeAccount))
            {
                TransactionValidationService.ValidateAccountIsNotPartyAccount(
                    i + 1,
                    chargeAccount.AccountName,
                    chargeAccount.AccountSubType,
                    "Expense");

                // Per ERPNext landed_cost_voucher.py:242 (validate_charge_account_types):
                // Stock accounts cannot be used as landed cost charge expense accounts.
                if (chargeAccount.AccountSubType == AccountSubType.Stock)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("accountCode", chargeAccount.AccountCode)
                        .WithData("accountName", chargeAccount.AccountName)
                        .WithData("detail", $"Row #{i + 1}: Stock account '{chargeAccount.AccountName}' cannot be used for landed cost charges.");
                }
            }
        }

        // Validate all charge cost centers belong to company
        var costCenterIds = input.Charges.Where(c => c.CostCenterId.HasValue).Select(c => c.CostCenterId!.Value).Distinct().ToList();
        if (costCenterIds.Count > 0)
        {
            var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenter, Guid>>();
            var ccQuery = await ccRepo.GetQueryableAsync();
            var costCenters = ccQuery.Where(c => costCenterIds.Contains(c.Id)).ToList();
            foreach (var cc in costCenters)
            {
                if (cc.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("costCenterCompany", cc.CompanyId)
                        .WithData("voucherCompany", input.CompanyId);
                }
                if (cc.IsGroup)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("costCenter", cc.Name)
                        .WithData("detail", $"Cost Center {cc.Name} is a group cost center and cannot be used on a Landed Cost Voucher.");
                }
            }
        }

        // Validate all charge projects belong to company
        var projectIds = input.Charges.Where(c => c.ProjectId.HasValue).Select(c => c.ProjectId!.Value).Distinct().ToList();
        if (projectIds.Count > 0)
        {
            var projectRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Projects.Entities.Project, Guid>>();
            var projectQuery = await projectRepo.GetQueryableAsync();
            var projects = projectQuery.Where(p => projectIds.Contains(p.Id)).ToList();
            foreach (var project in projects)
            {
                if (project.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("projectCompany", project.CompanyId)
                        .WithData("voucherCompany", input.CompanyId);
                }
            }
        }

        foreach (var charge in input.Charges)
            lcv.AddCharge(charge.Description, charge.ExpenseAccountId, charge.Amount,
                charge.CostCenterId, charge.ProjectId);

        if (lcv.DistributionMethod != LandedCostDistributionMethod.Manual)
        {
            lcv.DistributeCharges();
        }

        await _repository.InsertAsync(lcv);
        return ObjectMapper.Map<LandedCostVoucher, LandedCostVoucherDto>(lcv);
    }

    [Authorize(MyERPPermissions.LandedCostVouchers.Submit)]
    public async Task<LandedCostVoucherDto> SubmitAsync(Guid id)
    {
        var lcv = (await _repository.WithDetailsAsync()).First(l => l.Id == id);

        // Validate posting period is not frozen/closed before creating SLE entries
        var postingOrchestrator = LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        await postingOrchestrator.ValidatePostingPeriodAsync(lcv.CompanyId, lcv.PostingDate, "LandedCostVoucher");

        // Identify fixed-asset items and validate linked Assets BEFORE mutating lcv.Status
        // (ERPNext landed_cost_voucher.py: validate_asset_qty_and_status + update_draft_assets, commit 46aa39853d).
        var fixedAssetItemIds = await ResolveFixedAssetItemIdsAsync(lcv.Items.Select(i => i.ItemId).Distinct().ToList());
        await ValidateAssetsForLandedCostAsync(lcv, fixedAssetItemIds);

        lcv.Submit();

        // Resolve the real Warehouse for each item's receipt once (ReceiptId is a document ID, not a
        // warehouse ID — see ResolveWarehouseIdAsync). Cached per (ReceiptType, ReceiptId, ItemId) tuple.
        var warehouseCache = new Dictionary<(string, Guid, Guid), Guid?>();
        async Task<Guid?> GetWarehouseAsync(string receiptType, Guid receiptId, Guid itemId)
        {
            var key = (receiptType, receiptId, itemId);
            if (!warehouseCache.TryGetValue(key, out var wid))
            {
                wid = await ResolveWarehouseIdAsync(receiptType, receiptId, itemId);
                warehouseCache[key] = wid;
            }
            return wid;
        }

        // Update stock valuation for non-asset stock items: create zero-qty value-adjustment SLE + update Bin
        foreach (var item in lcv.Items)
        {
            if (item.ApplicableCharges <= 0 || fixedAssetItemIds.Contains(item.ItemId)) continue;

            var warehouseId = await GetWarehouseAsync(item.ReceiptType, item.ReceiptId, item.ItemId);
            if (!warehouseId.HasValue) continue;

            // Create a rate-adjustment SLE: qty=0, valueDelta=ApplicableCharges
            await _valuationService.CreateLedgerEntryAsync(
                lcv.CompanyId,
                item.ItemId,
                warehouseId.Value,
                lcv.PostingDate,
                quantityChange: 0, // Zero qty — pure valuation adjustment
                incomingRate: item.ApplicableCharges, // The additional cost amount
                voucherType: "LandedCostVoucher",
                voucherId: lcv.Id,
                tenantId: lcv.TenantId);

            // Update Bin stock value (no qty change, only value change)
            await _binService.ApplyStockMovementAsync(
                item.ItemId, warehouseId.Value,
                0, item.ApplicableCharges, lcv.TenantId);
        }

        // Update serial number valuation rates for non-asset items (prefer serials linked to the receipt)
        foreach (var item in lcv.Items.Where(i => i.ApplicableCharges > 0 && !fixedAssetItemIds.Contains(i.ItemId)))
        {
            var warehouseId = await GetWarehouseAsync(item.ReceiptType, item.ReceiptId, item.ItemId);
            if (!warehouseId.HasValue) continue;

            var serials = await ResolveSerialsForLandedCostItemAsync(item.ItemId, warehouseId.Value, item.ReceiptId);
            if (serials.Count > 0)
            {
                // Distribute landed cost equally across serial numbers for this receipt item
                var perSerialCharge = item.ApplicableCharges / serials.Count;
                foreach (var serial in serials)
                {
                    serial.PurchaseRate += perSerialCharge;
                    await _serialNoRepository.UpdateAsync(serial);
                }
            }
        }

        // Post GL: DR each affected warehouse's Stock account (for stock items) + DR Fixed Asset/CWIP account
        // (for fixed-asset items), CR each Charge's own ExpenseAccountId (its own Amount).
        var chargeWarehouseTotals = new Dictionary<Guid, decimal>();
        var fixedAssetChargesByItem = new List<(LandedCostItem Item, decimal Amount)>();
        foreach (var item in lcv.Items.Where(i => i.ApplicableCharges > 0))
        {
            if (fixedAssetItemIds.Contains(item.ItemId))
            {
                fixedAssetChargesByItem.Add((item, item.ApplicableCharges));
                continue;
            }

            var warehouseId = await GetWarehouseAsync(item.ReceiptType, item.ReceiptId, item.ItemId);
            if (!warehouseId.HasValue) continue;
            chargeWarehouseTotals[warehouseId.Value] = chargeWarehouseTotals.GetValueOrDefault(warehouseId.Value) + item.ApplicableCharges;
        }

        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var company = await companyRepo.FindAsync(lcv.CompanyId);
        var isPerpetualInventory = company?.EnablePerpetualInventory ?? true;

        if (isPerpetualInventory && (chargeWarehouseTotals.Count > 0 || fixedAssetChargesByItem.Count > 0) && lcv.Charges.Any())
        {
            var postingDate = lcv.PostingDate.Date;
            var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
            var fiscalYear = fyQuery
                .Where(fy => fy.CompanyId == lcv.CompanyId && !fy.IsClosed)
                .ToList()
                .FirstOrDefault(fy => fy.StartDate.Date <= postingDate && fy.EndDate.Date >= postingDate);
            if (fiscalYear == null)
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                    .WithData("postingDate", lcv.PostingDate.ToString("yyyy-MM-dd"));

            var jeNumber = await _numberGenerator.GenerateAsync("JE", lcv.CompanyId);
            var je = new JournalEntry(GuidGenerator.Create(), lcv.CompanyId, fiscalYear.Id, lcv.PostingDate, lcv.TenantId)
            {
                EntryNumber = jeNumber,
                ReferenceType = "LandedCostVoucher",
                ReferenceId = lcv.Id,
                Narration = $"Landed cost allocation ({lcv.VoucherNumber})",
            };

            foreach (var (warehouseId, amount) in chargeWarehouseTotals)
            {
                var stockAccountId = await _warehouseAccountService.ResolveStockAccountAsync(warehouseId, lcv.CompanyId);
                je.AddLine(stockAccountId, amount, isDebit: true, description: "Landed cost — stock valuation increase");
            }

            foreach (var (assetLcvItem, amount) in fixedAssetChargesByItem)
            {
                var assetDebitAccountId = await ResolveFixedAssetDebitAccountAsync(
                    lcv.CompanyId, assetLcvItem, company?.DefaultInventoryAccountId);
                if (assetDebitAccountId.HasValue)
                {
                    je.AddLine(assetDebitAccountId.Value, amount, isDebit: true, description: "Landed cost — fixed asset valuation increase");
                }
            }

            foreach (var charge in lcv.Charges)
            {
                je.AddLineWithDimensions(charge.ExpenseAccountId, charge.Amount, isDebit: false,
                    costCenterId: charge.CostCenterId, projectId: charge.ProjectId, description: charge.Description);
            }

            if (je.TotalDebit > 0m)
            {
                je.Validate();
                je.Post();
                await _journalEntryRepository.InsertAsync(je);
            }
        }

        // Update PurchaseReceiptItem.LandedCostVoucherAmount for each item
        // Per ERPNext PR #57475: tracks LCV allocation per receipt item for purchase expense GL deduction
        var prItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Purchasing.Entities.PurchaseReceiptItem, Guid>>();
        foreach (var lcvItem in lcv.Items.Where(i => i.ApplicableCharges > 0 && i.ReceiptType == "PurchaseReceipt"))
        {
            // Find PR items matching this LCV item's receipt + item
            var prItems = (await prItemRepo.GetQueryableAsync())
                .Where(pri => pri.PurchaseReceiptId == lcvItem.ReceiptId && pri.ItemId == lcvItem.ItemId)
                .ToList();

            if (prItems.Count > 0)
            {
                // Distribute applicable charges equally across matching PR items
                var perItemCharge = lcvItem.ApplicableCharges / prItems.Count;
                foreach (var prItem in prItems)
                {
                    prItem.LandedCostVoucherAmount += perItemCharge;
                    await prItemRepo.UpdateAsync(prItem);
                }
            }
        }

        var piItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Purchasing.Entities.PurchaseInvoiceItem, Guid>>();
        foreach (var lcvItem in lcv.Items.Where(i => i.ApplicableCharges > 0 && i.ReceiptType == "PurchaseInvoice"))
        {
            var piItems = (await piItemRepo.GetQueryableAsync())
                .Where(pii => pii.PurchaseInvoiceId == lcvItem.ReceiptId && pii.ItemId == lcvItem.ItemId)
                .ToList();

            if (piItems.Count > 0)
            {
                var perItemCharge = lcvItem.ApplicableCharges / piItems.Count;
                foreach (var piItem in piItems)
                {
                    piItem.LandedCostVoucherAmount += perItemCharge;
                    await piItemRepo.UpdateAsync(piItem);
                }
            }
        }

        // Update linked draft Assets with the new landed-cost-inclusive purchase amount
        // (ERPNext landed_cost_voucher.py: update_draft_assets, commit 46aa39853d).
        await UpdateDraftAssetsForReceiptsAsync(lcv, fixedAssetItemIds);

        await _repository.UpdateAsync(lcv);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "LandedCostVoucher", lcv.Id, "Submitted",
            lcv.CompanyId, lcv.VoucherNumber, "Draft", "Submitted",
            CurrentUser.Id, tenantId: lcv.TenantId));

        return ObjectMapper.Map<LandedCostVoucher, LandedCostVoucherDto>(lcv);
    }

    [Authorize(MyERPPermissions.LandedCostVouchers.Cancel)]
    public async Task<LandedCostVoucherDto> CancelAsync(Guid id)
    {
        var lcv = (await _repository.WithDetailsAsync()).First(l => l.Id == id);

        // Validate posting period is not frozen/closed before reversing SLE/GL
        var postingOrchestrator = LazyServiceProvider.LazyGetService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        if (postingOrchestrator != null)
        {
            await postingOrchestrator.ValidatePostingPeriodAsync(lcv.CompanyId, lcv.PostingDate, "LandedCostVoucher");
        }

        lcv.Cancel();

        var fixedAssetItemIds = await ResolveFixedAssetItemIdsAsync(lcv.Items.Select(i => i.ItemId).Distinct().ToList());

        // Reverse the stock valuation adjustments for non-asset items (same warehouse resolution as SubmitAsync)
        foreach (var item in lcv.Items)
        {
            if (item.ApplicableCharges <= 0 || fixedAssetItemIds.Contains(item.ItemId)) continue;

            var warehouseId = await ResolveWarehouseIdAsync(item.ReceiptType, item.ReceiptId, item.ItemId);
            if (!warehouseId.HasValue) continue;

            await _valuationService.CreateLedgerEntryAsync(
                lcv.CompanyId, item.ItemId, warehouseId.Value,
                lcv.PostingDate,
                quantityChange: 0,
                incomingRate: -item.ApplicableCharges, // Negative = reversal
                voucherType: "LandedCostVoucher",
                voucherId: lcv.Id,
                tenantId: lcv.TenantId);

            await _binService.ApplyStockMovementAsync(
                item.ItemId, warehouseId.Value,
                0, -item.ApplicableCharges, lcv.TenantId);
        }

        // Reverse the GL entry posted on Submit at the original LCV posting date (not UtcNow)
        var jeWithDetails = await _journalEntryRepository.WithDetailsAsync(j => j.Lines);
        var sourceJe = jeWithDetails?.FirstOrDefault(j =>
            j.ReferenceType == "LandedCostVoucher" && j.ReferenceId == lcv.Id && !j.ReversalOfId.HasValue);
        if (sourceJe == null)
        {
            var jeQuery = await _journalEntryRepository.GetQueryableAsync();
            sourceJe = jeQuery.FirstOrDefault(j =>
                j.ReferenceType == "LandedCostVoucher" && j.ReferenceId == lcv.Id && !j.ReversalOfId.HasValue);
        }
        if (sourceJe != null && sourceJe.Lines.Any())
        {
            var reversalNumber = await _numberGenerator.GenerateAsync("JE", lcv.CompanyId);
            var reversal = new JournalEntry(GuidGenerator.Create(), sourceJe.CompanyId, sourceJe.FiscalYearId, lcv.PostingDate, sourceJe.TenantId)
            {
                EntryNumber = reversalNumber,
                VoucherType = Accounting.JournalEntryVoucherType.Reversal,
                ReversalOfId = sourceJe.Id,
                ReferenceType = "LandedCostVoucher",
                ReferenceId = lcv.Id,
                Narration = $"Reversal of landed cost allocation ({lcv.VoucherNumber})",
            };
            foreach (var line in sourceJe.Lines)
            {
                reversal.AddLineWithDimensions(
                    line.AccountId,
                    line.Amount,
                    !line.IsDebit,
                    costCenterId: line.CostCenterId,
                    projectId: line.ProjectId,
                    description: line.Description != null ? $"Reversal: {line.Description}" : "Reversal entry");
            }
            reversal.Validate();
            reversal.Post();
            await _journalEntryRepository.InsertAsync(reversal);
        }

        // Reverse PurchaseReceiptItem.LandedCostVoucherAmount per PR #57475
        var prItemRepo2 = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Purchasing.Entities.PurchaseReceiptItem, Guid>>();
        foreach (var lcvItem in lcv.Items.Where(i => i.ApplicableCharges > 0 && i.ReceiptType == "PurchaseReceipt"))
        {
            var prItems = (await prItemRepo2.GetQueryableAsync())
                .Where(pri => pri.PurchaseReceiptId == lcvItem.ReceiptId && pri.ItemId == lcvItem.ItemId)
                .ToList();

            if (prItems.Count > 0)
            {
                var perItemCharge = lcvItem.ApplicableCharges / prItems.Count;
                foreach (var prItem in prItems)
                {
                    prItem.LandedCostVoucherAmount = Math.Max(0, prItem.LandedCostVoucherAmount - perItemCharge);
                    await prItemRepo2.UpdateAsync(prItem);
                }
            }
        }

        var piItemRepo2 = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Purchasing.Entities.PurchaseInvoiceItem, Guid>>();
        foreach (var lcvItem in lcv.Items.Where(i => i.ApplicableCharges > 0 && i.ReceiptType == "PurchaseInvoice"))
        {
            var piItems = (await piItemRepo2.GetQueryableAsync())
                .Where(pii => pii.PurchaseInvoiceId == lcvItem.ReceiptId && pii.ItemId == lcvItem.ItemId)
                .ToList();

            if (piItems.Count > 0)
            {
                var perItemCharge = lcvItem.ApplicableCharges / piItems.Count;
                foreach (var piItem in piItems)
                {
                    piItem.LandedCostVoucherAmount = Math.Max(0, piItem.LandedCostVoucherAmount - perItemCharge);
                    await piItemRepo2.UpdateAsync(piItem);
                }
            }
        }

        // Reset linked draft Assets back to their pre-LCV purchase amount (ERPNext commit 46aa39853d)
        await UpdateDraftAssetsForReceiptsAsync(lcv, fixedAssetItemIds);

        // Reverse serial number valuation rate increments applied during SubmitAsync (non-asset items)
        foreach (var lcvItem in lcv.Items.Where(i => i.ApplicableCharges > 0 && !fixedAssetItemIds.Contains(i.ItemId)))
        {
            var warehouseId = await ResolveWarehouseIdAsync(lcvItem.ReceiptType, lcvItem.ReceiptId, lcvItem.ItemId);
            if (!warehouseId.HasValue) continue;

            var serials = await ResolveSerialsForLandedCostItemAsync(lcvItem.ItemId, warehouseId.Value, lcvItem.ReceiptId);
            if (serials.Count > 0)
            {
                var perSerialCharge = lcvItem.ApplicableCharges / serials.Count;
                foreach (var serial in serials)
                {
                    serial.PurchaseRate = Math.Max(0m, serial.PurchaseRate - perSerialCharge);
                    await _serialNoRepository.UpdateAsync(serial);
                }
            }
        }

        await _repository.UpdateAsync(lcv);

        var activityRepo2 = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo2.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "LandedCostVoucher", lcv.Id, "Cancelled",
            lcv.CompanyId, lcv.VoucherNumber, "Submitted", "Cancelled",
            CurrentUser.Id, tenantId: lcv.TenantId));

        return ObjectMapper.Map<LandedCostVoucher, LandedCostVoucherDto>(lcv);
    }

    /// <summary>
    /// Fetches eligible items from submitted Purchase Receipts, Purchase Invoices (with update_stock),
    /// or Stock Entries (Material Receipt) for Landed Cost Voucher allocation (Gotcha #5996).
    /// </summary>
    public async Task<List<LandedCostItemDto>> GetReceiptItemsAsync(GetLandedCostReceiptItemsInput input)
    {
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));
        if (input.ReceiptIds == null || input.ReceiptIds.Count == 0)
        {
            return new List<LandedCostItemDto>();
        }

        var result = new List<LandedCostItemDto>();

        if (string.Equals(input.ReceiptType, "PurchaseReceipt", StringComparison.OrdinalIgnoreCase))
        {
            var prQuery = await _purchaseReceiptRepository.WithDetailsAsync(pr => pr.Items);
            var receipts = prQuery
                .Where(pr => pr.CompanyId == input.CompanyId && input.ReceiptIds.Contains(pr.Id))
                .OrderBy(pr => pr.CreationTime)
                .ToList();

            foreach (var receipt in receipts)
            {
                if (receipt.Status != Core.DocumentStatus.Submitted)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Purchase Receipt '{receipt.ReceiptNumber}' must be submitted.");
                }

                // Deterministic item ordering matching receipt row sequence (PR #48372 / commit 32a45cf635)
                foreach (var item in receipt.Items.OrderBy(i => i.CreationTime))
                {
                    result.Add(new LandedCostItemDto
                    {
                        Id = Guid.NewGuid(),
                        ReceiptId = receipt.Id,
                        ReceiptType = "PurchaseReceipt",
                        ItemId = item.ItemId,
                        Description = item.Description,
                        Quantity = item.Quantity,
                        Amount = Math.Round(item.Quantity * item.UnitPrice * receipt.ExchangeRate, 2),
                        ApplicableCharges = 0m
                    });
                }
            }
        }
        else if (string.Equals(input.ReceiptType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var piQuery = await _purchaseInvoiceRepository.WithDetailsAsync(pi => pi.Items);
            var invoices = piQuery
                .Where(pi => pi.CompanyId == input.CompanyId && input.ReceiptIds.Contains(pi.Id))
                .OrderBy(pi => pi.CreationTime)
                .ToList();

            foreach (var invoice in invoices)
            {
                if (invoice.Status != Core.DocumentStatus.Submitted && invoice.Status != Core.DocumentStatus.Posted)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Purchase Invoice '{invoice.InvoiceNumber}' must be submitted.");
                }

                if (!invoice.UpdateStock)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Purchase Invoice '{invoice.InvoiceNumber}' must have Update Stock enabled for Landed Cost Voucher.");
                }

                // PR #59274 / commit 102842253b: Landed Cost Voucher uses net purchase values (discounted)
                var netForDiscount = invoice.Items.Sum(i => i.LineTotal);
                decimal discountRatio = 0m;
                if (invoice.AdditionalDiscountPercentage > 0)
                {
                    discountRatio = invoice.AdditionalDiscountPercentage / 100m;
                }
                else if (invoice.DiscountAmount > 0 && netForDiscount > 0)
                {
                    discountRatio = invoice.DiscountAmount / netForDiscount;
                }

                // Deterministic item ordering matching invoice row sequence (PR #48372 / commit 32a45cf635)
                foreach (var item in invoice.Items.OrderBy(i => i.CreationTime))
                {
                    var discountedRate = item.UnitPrice * (1m - discountRatio);
                    var amount = Math.Round(item.Quantity * discountedRate * invoice.ExchangeRate, 2);

                    result.Add(new LandedCostItemDto
                    {
                        Id = Guid.NewGuid(),
                        ReceiptId = invoice.Id,
                        ReceiptType = "PurchaseInvoice",
                        ItemId = item.ItemId,
                        Description = item.Description,
                        Quantity = item.Quantity,
                        Amount = amount,
                        ApplicableCharges = 0m
                    });
                }
            }
        }
        else if (string.Equals(input.ReceiptType, "StockEntry", StringComparison.OrdinalIgnoreCase))
        {
            var stockEntryRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
            var seQuery = await stockEntryRepo.WithDetailsAsync(se => se.Items);
            var stockEntries = seQuery
                .Where(se => se.CompanyId == input.CompanyId && input.ReceiptIds.Contains(se.Id))
                .OrderBy(se => se.CreationTime)
                .ToList();

            foreach (var se in stockEntries)
            {
                if (se.Status != Core.DocumentStatus.Submitted && se.Status != Core.DocumentStatus.Posted)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Stock Entry '{se.EntryNumber}' must be submitted.");
                }

                // Per ERPNext PR #62315 (commit 96d3101955): Landed Cost Voucher can only be made against Manufacture or Repack
                if (se.EntryType != StockEntryType.Manufacture &&
                    se.EntryType != StockEntryType.Repack)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Landed Cost Voucher can only be made against a Manufacture or Repack Stock Entry. Stock Entry '{se.EntryNumber}' is a {se.EntryType}.");
                }

                // Only finished/target goods rows receive landed cost (never consumed raw materials).
                // Deterministic item ordering matching stock entry row sequence (PR #48372 / commit 32a45cf635).
                var fgRows = se.Items.Where(i => i.TargetWarehouseId.HasValue).OrderBy(i => i.CreationTime).ToList();
                foreach (var item in (fgRows.Count > 0 ? fgRows : se.Items.OrderBy(i => i.CreationTime).ToList()))
                {
                    result.Add(new LandedCostItemDto
                    {
                        Id = Guid.NewGuid(),
                        ReceiptId = se.Id,
                        ReceiptType = "StockEntry",
                        ItemId = item.ItemId,
                        Description = item.ItemId.ToString(),
                        Quantity = item.Quantity,
                        Amount = (item.ValuationRate ?? 0m) * item.Quantity,
                        ApplicableCharges = 0m
                    });
                }
            }
        }
        else if (string.Equals(input.ReceiptType, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase))
        {
            var scrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingReceipt, Guid>>();
            var scrQuery = await scrRepo.WithDetailsAsync(s => s.Items);
            var receipts = scrQuery
                .Where(s => s.CompanyId == input.CompanyId && input.ReceiptIds.Contains(s.Id))
                .OrderBy(s => s.CreationTime)
                .ToList();

            foreach (var receipt in receipts)
            {
                if (receipt.Status != SubcontractingReceiptStatus.Submitted)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Subcontracting Receipt '{receipt.ReceiptNumber}' must be submitted.");
                }

                // Per ERPNext PR #67399 / commit 42258d5660: spread landed cost across Finished Good rows only
                var eligibleRows = LandedCostVoucher.FilterEligibleSubcontractingReceiptItems(receipt.Items);
                foreach (var item in eligibleRows)
                {
                    result.Add(new LandedCostItemDto
                    {
                        Id = Guid.NewGuid(),
                        ReceiptId = receipt.Id,
                        ReceiptType = "SubcontractingReceipt",
                        ItemId = item.ItemId,
                        Description = item.ItemName,
                        Quantity = item.Qty,
                        Amount = Math.Round(item.Amount * receipt.ExchangeRate, 2),
                        ApplicableCharges = 0m
                    });
                }
            }
        }
        else
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Unsupported receipt type: {input.ReceiptType}");
        }

        return result;
    }

    /// <summary>
    /// Lists submitted receipts eligible for Landed Cost allocation without requiring separate
    /// Purchase Invoice read permissions, so Stock Managers can pick update-stock Purchase Invoices
    /// and Manufacture/Repack Stock Entries alongside Purchase Receipts (ERPNext commit c2f26f6f6c).
    /// </summary>
    public async Task<List<LandedCostReceiptLookupDto>> GetEligibleReceiptsAsync(GetEligibleLandedCostReceiptsInput input)
    {
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));

        if (string.Equals(input.ReceiptType, "PurchaseReceipt", StringComparison.OrdinalIgnoreCase))
        {
            var prQuery = await _purchaseReceiptRepository.GetQueryableAsync();
            return prQuery
                .Where(pr => pr.CompanyId == input.CompanyId && pr.Status == Core.DocumentStatus.Submitted && !pr.IsReturn)
                .OrderByDescending(pr => pr.PostingDate)
                .Select(pr => new LandedCostReceiptLookupDto
                {
                    Id = pr.Id,
                    ReceiptType = "PurchaseReceipt",
                    DocumentNumber = pr.ReceiptNumber ?? string.Empty,
                    PostingDate = pr.PostingDate
                })
                .ToList();
        }

        if (string.Equals(input.ReceiptType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var piQuery = await _purchaseInvoiceRepository.GetQueryableAsync();
            return piQuery
                .Where(pi => pi.CompanyId == input.CompanyId
                    && (pi.Status == Core.DocumentStatus.Submitted || pi.Status == Core.DocumentStatus.Posted)
                    && pi.UpdateStock
                    && !pi.IsReturn)
                .OrderByDescending(pi => pi.IssueDate)
                .Select(pi => new LandedCostReceiptLookupDto
                {
                    Id = pi.Id,
                    ReceiptType = "PurchaseInvoice",
                    DocumentNumber = pi.InvoiceNumber ?? string.Empty,
                    PostingDate = pi.IssueDate
                })
                .ToList();
        }

        if (string.Equals(input.ReceiptType, "StockEntry", StringComparison.OrdinalIgnoreCase))
        {
            var stockEntryRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
            var seQuery = await stockEntryRepo.GetQueryableAsync();
            return seQuery
                .Where(se => se.CompanyId == input.CompanyId
                    && (se.Status == Core.DocumentStatus.Submitted || se.Status == Core.DocumentStatus.Posted)
                    && (se.EntryType == StockEntryType.Manufacture || se.EntryType == StockEntryType.Repack))
                .OrderByDescending(se => se.PostingDate)
                .Select(se => new LandedCostReceiptLookupDto
                {
                    Id = se.Id,
                    ReceiptType = "StockEntry",
                    DocumentNumber = se.EntryNumber ?? string.Empty,
                    PostingDate = se.PostingDate
                })
                .ToList();
        }

        if (string.Equals(input.ReceiptType, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase))
        {
            var scrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingReceipt, Guid>>();
            var scrQuery = await scrRepo.GetQueryableAsync();
            return scrQuery
                .Where(s => s.CompanyId == input.CompanyId
                    && s.Status == SubcontractingReceiptStatus.Submitted
                    && !s.IsReturn)
                .OrderByDescending(s => s.PostingDate)
                .Select(s => new LandedCostReceiptLookupDto
                {
                    Id = s.Id,
                    ReceiptType = "SubcontractingReceipt",
                    DocumentNumber = s.ReceiptNumber ?? string.Empty,
                    PostingDate = s.PostingDate
                })
                .ToList();
        }

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("detail", $"Unsupported receipt type: {input.ReceiptType}");
    }

    /// <summary>
    /// Distributes total charges proportionally across item rows based on amount, quantity, or manual distribution (Gotcha #5996).
    /// </summary>
    public Task<LandedCostDistributionResultDto> CalculateDistributionAsync(CalculateLandedCostDistributionDto input)
    {
        var totalCharges = input.TotalCharges > 0 
            ? input.TotalCharges 
            : input.Charges.Sum(c => c.Amount);

        if (input.Items == null || input.Items.Count == 0 || totalCharges <= 0)
        {
            return Task.FromResult(new LandedCostDistributionResultDto
            {
                TotalCharges = totalCharges,
                TotalDistributedAmount = 0m,
                DistributedItems = input.Items?.ToList() ?? new List<LandedCostItemDto>()
            });
        }

        var items = input.Items.ToList();

        if (input.DistributionMethod == LandedCostDistributionMethod.Manual)
        {
            var totalSign = totalCharges < 0 ? -1m : 1m;
            for (var idx = 0; idx < items.Count; idx++)
            {
                if (items[idx].ApplicableCharges != 0m && items[idx].ApplicableCharges * totalSign < 0)
                {
                    var signLabel = totalSign < 0 ? "negative" : "positive";
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Row #{idx + 1}: Applicable Charges must be {signLabel} ({items[idx].ApplicableCharges:N2}).");
                }
            }

            var sumManual = items.Sum(i => i.ApplicableCharges);
            return Task.FromResult(new LandedCostDistributionResultDto
            {
                TotalCharges = totalCharges,
                TotalDistributedAmount = sumManual,
                DistributedItems = items
            });
        }

        if (input.DistributionMethod == LandedCostDistributionMethod.BasedOnQuantity)
        {
            var totalQty = Math.Round(items.Sum(i => i.Quantity), 4);
            if (totalQty == 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Total Quantity of all items is zero. Set 'Distribute Charges Based On' to Amount.");
            }

            foreach (var item in items)
            {
                item.ApplicableCharges = Math.Round((item.Quantity / totalQty) * totalCharges, 2);
            }

            var diff = Math.Round(totalCharges - items.Sum(i => i.ApplicableCharges), 2);
            var basisSign = totalQty < 0 ? -1m : 1m;
            var rowsToAdjust = items.Where(i => i.Quantity * basisSign > 0).ToList();
            if (diff != 0m && rowsToAdjust.Count > 0)
            {
                var step = 0.01m * (diff < 0 ? -1m : 1m);
                var steps = (int)Math.Round(Math.Abs(diff) * 100m);
                for (var i = 0; i < steps; i++)
                {
                    var row = rowsToAdjust[(rowsToAdjust.Count - 1) - (i % rowsToAdjust.Count)];
                    row.ApplicableCharges = Math.Round(row.ApplicableCharges + step, 2);
                }
            }
        }
        else // BasedOnAmount (default)
        {
            var totalAmount = Math.Round(items.Sum(i => i.Amount), 2);
            if (totalAmount == 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Total Amount of all items is zero. Set 'Distribute Charges Based On' to Qty.");
            }

            foreach (var item in items)
            {
                item.ApplicableCharges = Math.Round((item.Amount / totalAmount) * totalCharges, 2);
            }

            var diff = Math.Round(totalCharges - items.Sum(i => i.ApplicableCharges), 2);
            var basisSign = totalAmount < 0 ? -1m : 1m;
            var rowsToAdjust = items.Where(i => i.Amount * basisSign > 0).ToList();
            if (diff != 0m && rowsToAdjust.Count > 0)
            {
                var step = 0.01m * (diff < 0 ? -1m : 1m);
                var steps = (int)Math.Round(Math.Abs(diff) * 100m);
                for (var i = 0; i < steps; i++)
                {
                    var row = rowsToAdjust[(rowsToAdjust.Count - 1) - (i % rowsToAdjust.Count)];
                    row.ApplicableCharges = Math.Round(row.ApplicableCharges + step, 2);
                }
            }
        }

        var totalAllocated = items.Sum(i => i.ApplicableCharges);

        return Task.FromResult(new LandedCostDistributionResultDto
        {
            TotalCharges = totalCharges,
            TotalDistributedAmount = totalAllocated,
            DistributedItems = items
        });
    }

    private async Task<HashSet<Guid>> ResolveFixedAssetItemIdsAsync(List<Guid> itemIds)
    {
        var fixedAssets = new HashSet<Guid>();
        if (itemIds.Count == 0 || LazyServiceProvider == null)
            return fixedAssets;

        var itemRepo = LazyServiceProvider.LazyGetService<IRepository<Item, Guid>>();
        if (itemRepo == null)
            return fixedAssets;

        var query = await itemRepo.GetQueryableAsync();
        var ids = query
            .Where(i => itemIds.Contains(i.Id) && i.ItemType == ItemType.FixedAsset)
            .Select(i => i.Id)
            .ToList();

        foreach (var id in ids)
        {
            fixedAssets.Add(id);
        }

        return fixedAssets;
    }

    /// <summary>
    /// Validates linked Asset quantity and status for fixed-asset items on a Landed Cost Voucher
    /// per ERPNext landed_cost_voucher.py: validate_asset_qty_and_status.
    /// </summary>
    private async Task ValidateAssetsForLandedCostAsync(LandedCostVoucher lcv, HashSet<Guid> fixedAssetItemIds)
    {
        if (fixedAssetItemIds.Count == 0 || LazyServiceProvider == null)
            return;

        var assetRepo = LazyServiceProvider.LazyGetService<IRepository<Asset, Guid>>();
        if (assetRepo == null)
            return;

        var assetQuery = await assetRepo.GetQueryableAsync();

        foreach (var item in lcv.Items.Where(i => fixedAssetItemIds.Contains(i.ItemId)))
        {
            var isPurchaseInvoice = string.Equals(item.ReceiptType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase);
            var isPurchaseReceipt = string.Equals(item.ReceiptType, "PurchaseReceipt", StringComparison.OrdinalIgnoreCase);
            if (!isPurchaseReceipt && !isPurchaseInvoice)
                continue;

            var linkedAssets = assetQuery
                .Where(a => a.CompanyId == lcv.CompanyId
                    && a.ItemId == item.ItemId
                    && a.Status != AssetStatus.Cancelled
                    && (isPurchaseInvoice
                        ? a.PurchaseInvoiceId == item.ReceiptId
                        : a.PurchaseReceiptId == item.ReceiptId))
                .ToList();

            var totalAssetQty = linkedAssets.Sum(a => a.AssetQuantity);
            if (linkedAssets.Count == 0 || totalAssetQty < item.Quantity)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("itemId", item.ItemId)
                    .WithData("detail", $"For fixed-asset item {item.ItemId}, only {totalAssetQty} assets are linked to {item.ReceiptType} {item.ReceiptId}; {item.Quantity - totalAssetQty} more required.");
            }

            if (linkedAssets.Any(a => a.Status != AssetStatus.Draft && a.Status != AssetStatus.WorkInProgress))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("itemId", item.ItemId)
                    .WithData("detail", $"{item.ReceiptType} {item.ReceiptId} has submitted Assets for item {item.ItemId}. Remove the item from the Landed Cost Voucher to continue.");
            }
        }
    }

    /// <summary>
    /// Recalculates PurchaseAmount and ValueAfterDepreciation on linked Draft/WIP Assets from the
    /// receipt item's current landed-cost-inclusive valuation rate. Called on both Submit and Cancel
    /// so cancellation resets draft asset amounts back to pre-LCV values (ERPNext PR #71733 / commit 46aa39853d).
    /// </summary>
    private async Task UpdateDraftAssetsForReceiptsAsync(LandedCostVoucher lcv, HashSet<Guid> fixedAssetItemIds)
    {
        if (fixedAssetItemIds.Count == 0 || LazyServiceProvider == null)
            return;

        var assetRepo = LazyServiceProvider.LazyGetService<IRepository<Asset, Guid>>();
        if (assetRepo == null)
            return;

        var handled = new HashSet<(string ReceiptType, Guid ReceiptId, Guid ItemId)>();
        foreach (var lcvItem in lcv.Items.Where(i => fixedAssetItemIds.Contains(i.ItemId)))
        {
            var isPurchaseInvoice = string.Equals(lcvItem.ReceiptType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase);
            var isPurchaseReceipt = string.Equals(lcvItem.ReceiptType, "PurchaseReceipt", StringComparison.OrdinalIgnoreCase);
            if (!isPurchaseReceipt && !isPurchaseInvoice)
                continue;

            var key = (isPurchaseInvoice ? "PurchaseInvoice" : "PurchaseReceipt", lcvItem.ReceiptId, lcvItem.ItemId);
            if (!handled.Add(key))
                continue;

            var rowRates = new List<(Guid RowId, decimal UnitValuation)>();
            if (isPurchaseReceipt)
            {
                var pr = await _purchaseReceiptRepository.FindAsync(lcvItem.ReceiptId, includeDetails: true);
                if (pr == null) continue;
                var prItemRepo = LazyServiceProvider.LazyGetService<IRepository<PurchaseReceiptItem, Guid>>();
                var prItems = prItemRepo != null
                    ? (await prItemRepo.GetQueryableAsync())
                        .Where(pri => pri.PurchaseReceiptId == pr.Id && pri.ItemId == lcvItem.ItemId)
                        .ToList()
                    : pr.Items.Where(pri => pri.ItemId == lcvItem.ItemId).ToList();

                foreach (var pri in prItems)
                {
                    if (pri.Quantity <= 0m) continue;
                    var baseAmount = Math.Round(pri.Quantity * pri.UnitPrice * pr.ExchangeRate, 2, MidpointRounding.AwayFromZero);
                    rowRates.Add((pri.Id, (baseAmount + pri.LandedCostVoucherAmount) / pri.Quantity));
                }
            }
            else
            {
                var pi = await _purchaseInvoiceRepository.FindAsync(lcvItem.ReceiptId, includeDetails: true);
                if (pi == null) continue;
                var piItemRepo = LazyServiceProvider.LazyGetService<IRepository<PurchaseInvoiceItem, Guid>>();
                var allPiItems = piItemRepo != null
                    ? (await piItemRepo.GetQueryableAsync())
                        .Where(pii => pii.PurchaseInvoiceId == pi.Id)
                        .ToList()
                    : pi.Items.ToList();

                var netForDiscount = allPiItems.Sum(i => i.LineTotal);
                var discountRatio = pi.AdditionalDiscountPercentage > 0m
                    ? pi.AdditionalDiscountPercentage / 100m
                    : (pi.DiscountAmount > 0m && netForDiscount > 0m ? pi.DiscountAmount / netForDiscount : 0m);

                foreach (var pii in allPiItems.Where(i => i.ItemId == lcvItem.ItemId))
                {
                    if (pii.Quantity <= 0m) continue;
                    var baseAmount = Math.Round(pii.Quantity * pii.UnitPrice * (1m - discountRatio) * pi.ExchangeRate, 2, MidpointRounding.AwayFromZero);
                    rowRates.Add((pii.Id, (baseAmount + pii.LandedCostVoucherAmount) / pii.Quantity));
                }
            }

            if (rowRates.Count == 0)
                continue;

            var withDetails = await assetRepo.WithDetailsAsync(a => a.DepreciationDetails);
            var draftAssets = withDetails
                .Where(a => a.CompanyId == lcv.CompanyId
                    && a.ItemId == lcvItem.ItemId
                    && (a.Status == AssetStatus.Draft || a.Status == AssetStatus.WorkInProgress)
                    && (isPurchaseInvoice
                        ? a.PurchaseInvoiceId == lcvItem.ReceiptId
                        : a.PurchaseReceiptId == lcvItem.ReceiptId))
                .ToList();

            if (draftAssets.Count == 0)
            {
                var plainQuery = await assetRepo.GetQueryableAsync();
                draftAssets = plainQuery
                    .Where(a => a.CompanyId == lcv.CompanyId
                        && a.ItemId == lcvItem.ItemId
                        && (a.Status == AssetStatus.Draft || a.Status == AssetStatus.WorkInProgress)
                        && (isPurchaseInvoice
                            ? a.PurchaseInvoiceId == lcvItem.ReceiptId
                            : a.PurchaseReceiptId == lcvItem.ReceiptId))
                    .ToList();
            }

            foreach (var asset in draftAssets)
            {
                var linkedRowId = isPurchaseInvoice ? asset.PurchaseInvoiceItemId : asset.PurchaseReceiptItemId;
                var matchedRow = linkedRowId.HasValue
                    ? rowRates.FirstOrDefault(r => r.RowId == linkedRowId.Value)
                    : rowRates[0];
                if (matchedRow.RowId == Guid.Empty)
                    matchedRow = rowRates[0];

                var newAmount = Math.Round(matchedRow.UnitValuation * asset.AssetQuantity, 2, MidpointRounding.AwayFromZero);
                asset.PurchaseAmount = newAmount;
                asset.ValueAfterDepreciation = Math.Max(0m, newAmount - asset.OpeningAccumulatedDepreciation);
                foreach (var detail in asset.DepreciationDetails)
                {
                    detail.NetPurchaseAmount = newAmount;
                    detail.ValueAfterDepreciation = Math.Max(0m, newAmount - detail.OpeningAccumulatedDepreciation);
                }

                await assetRepo.UpdateAsync(asset);
            }
        }
    }

    private async Task<Guid?> ResolveFixedAssetDebitAccountAsync(
        Guid companyId, LandedCostItem item, Guid? fallbackAccountId)
    {
        if (LazyServiceProvider == null)
            return fallbackAccountId;

        var assetRepo = LazyServiceProvider.LazyGetService<IRepository<Asset, Guid>>();
        var catRepo = LazyServiceProvider.LazyGetService<IRepository<AssetCategory, Guid>>();
        if (assetRepo != null && catRepo != null)
        {
            var isPurchaseInvoice = string.Equals(item.ReceiptType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase);
            var assetQuery = await assetRepo.GetQueryableAsync();
            var linkedAsset = assetQuery.FirstOrDefault(a =>
                a.CompanyId == companyId
                && a.ItemId == item.ItemId
                && a.Status != AssetStatus.Cancelled
                && (isPurchaseInvoice ? a.PurchaseInvoiceId == item.ReceiptId : a.PurchaseReceiptId == item.ReceiptId));

            if (linkedAsset?.AssetCategoryId is Guid categoryId)
            {
                var catWithDetails = await catRepo.WithDetailsAsync(c => c.Accounts);
                var category = catWithDetails.FirstOrDefault(c => c.Id == categoryId)
                    ?? await catRepo.FindAsync(categoryId);
                if (category != null)
                {
                    var companyAcct = category.Accounts.FirstOrDefault(a => a.CompanyId == companyId);
                    if (category.EnableCwipAccounting && companyAcct?.CapitalWorkInProgressAccountId is Guid cwipId)
                        return cwipId;
                    if (companyAcct?.FixedAssetAccountId is Guid faId)
                        return faId;
                    if (category.AssetAccountId is Guid legacyFaId)
                        return legacyFaId;
                }
            }
        }

        return fallbackAccountId;
    }

    private async Task<List<SerialNo>> ResolveSerialsForLandedCostItemAsync(
        Guid itemId, Guid warehouseId, Guid receiptId)
    {
        var serialQuery = await _serialNoRepository.GetQueryableAsync();
        var allForItem = serialQuery
            .Where(s => s.ItemId == itemId && s.WarehouseId == warehouseId)
            .ToList();

        var receiptLinked = allForItem.Where(s => s.PurchaseDocumentId == receiptId).ToList();
        return receiptLinked.Count > 0 ? receiptLinked : allForItem;
    }
}

