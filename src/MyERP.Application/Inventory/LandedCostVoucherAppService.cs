using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Dtos;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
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
    private readonly LandedCostPostingService _postingService;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public LandedCostVoucherAppService(
        IRepository<LandedCostVoucher, Guid> repository,
        IRepository<SerialNo, Guid> serialNoRepository,
        IRepository<PurchaseReceipt, Guid> purchaseReceiptRepository,
        IRepository<PurchaseInvoice, Guid> purchaseInvoiceRepository,
        LandedCostPostingService postingService,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _serialNoRepository = serialNoRepository;
        _purchaseReceiptRepository = purchaseReceiptRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _postingService = postingService;
        _numberGenerator = numberGenerator;
    }

    private static readonly string[] ReceiptTypes = ["PurchaseReceipt", "PurchaseInvoice", "StockEntry", "SubcontractingReceipt"];

    private sealed record ReceiptRow(Guid Id, Guid ItemId, Guid? WarehouseId);

    /// <summary>
    /// Guards a receipt reference before it's allowed onto a Landed Cost Voucher: must belong to
    /// the same company as the voucher and be submitted. Purchase Invoices additionally require
    /// UpdateStock (gotcha #280); Stock Entries are restricted to Manufacture and Repack per
    /// ERPNext PR #62315 (commit 96d3101955), matching GetReceiptItemsAsync. Returns the document's
    /// rows that can carry landed cost.
    /// </summary>
    private async Task<List<ReceiptRow>> ValidateReceiptForLandedCostAsync(string receiptType, Guid receiptId, Guid companyId)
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
            return pr.Items.Select(i => new ReceiptRow(i.Id, i.ItemId, i.WarehouseId ?? pr.WarehouseId)).ToList();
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
            return pi.Items.Select(i => new ReceiptRow(i.Id, i.ItemId, i.WarehouseId ?? pi.WarehouseId)).ToList();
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
            return LandedCostRowsOf(se).Select(i => new ReceiptRow(i.Id, i.ItemId, i.TargetWarehouseId)).ToList();
        }
        else if (string.Equals(receiptType, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase))
        {
            var receiptRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingReceipt, Guid>>();
            var receipt = await receiptRepo.GetAsync(receiptId);
            if (receipt.CompanyId != companyId)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Subcontracting Receipt '{receipt.ReceiptNumber}' belongs to a different company.");
            if (receipt.Status != Purchasing.SubcontractingReceiptStatus.Submitted)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Subcontracting Receipt '{receipt.ReceiptNumber}' must be submitted.");
            if (receipt.IsReturn)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Subcontracting Receipt '{receipt.ReceiptNumber}' is a return and cannot receive landed costs.");
            return LandedCostVoucher.FilterEligibleSubcontractingReceiptItems(receipt.Items)
                .Select(i => new ReceiptRow(i.Id, i.ItemId, i.WarehouseId ?? receipt.WarehouseId)).ToList();
        }
        else
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Unsupported receipt type: {receiptType}");
        }
    }

    /// <summary>
    /// Only finished/target goods rows receive landed cost, never consumed raw materials, in the
    /// entry's own row order (PR #48372 / commit 32a45cf635).
    /// </summary>
    private static List<StockEntryItem> LandedCostRowsOf(StockEntry entry)
    {
        var rows = entry.Items.OrderBy(i => i.CreationTime).ToList();
        var targets = rows.Where(i => i.TargetWarehouseId.HasValue).ToList();
        return targets.Count > 0 ? targets : rows;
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
        var lcv = await GetVoucherAsync(id);
        var dto = ObjectMapper.Map<LandedCostVoucher, LandedCostVoucherDto>(lcv);
        await FillNamesAsync(dto);
        return dto;
    }

    private async Task<LandedCostVoucher> GetVoucherAsync(Guid id) =>
        (await _repository.WithDetailsAsync()).FirstOrDefault(l => l.Id == id)
        ?? throw new Volo.Abp.Domain.Entities.EntityNotFoundException(typeof(LandedCostVoucher), id);

    /// <summary>Document, item, warehouse and account names, so a reader sees more than ids.</summary>
    private async Task FillNamesAsync(LandedCostVoucherDto dto)
    {
        await FillRowNamesAsync(dto.Items);
        foreach (var group in dto.Items.GroupBy(i => i.ReceiptType))
        {
            var numbers = await GetReceiptNumbersAsync(group.Key, group.Select(i => i.ReceiptId).Distinct().ToList());
            foreach (var row in group) row.ReceiptNumber = numbers.GetValueOrDefault(row.ReceiptId);
        }

        var accountIds = dto.Charges.Select(c => c.ExpenseAccountId).Distinct().ToList();
        var accounts = (await LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>()
            .GetListAsync(a => accountIds.Contains(a.Id))).ToDictionary(a => a.Id);
        foreach (var charge in dto.Charges)
        {
            if (accounts.TryGetValue(charge.ExpenseAccountId, out var account))
                charge.ExpenseAccountName = $"{account.AccountCode} — {account.AccountName}";
        }
    }

    private async Task FillRowNamesAsync(IReadOnlyCollection<LandedCostItemDto> rows)
    {
        var items = await GetItemsAsync(rows.Select(r => r.ItemId));
        var warehouseIds = rows.Where(r => r.WarehouseId.HasValue).Select(r => r.WarehouseId!.Value).Distinct().ToList();
        var warehouseRepo = LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
        var warehouses = warehouseRepo == null || warehouseIds.Count == 0
            ? new Dictionary<Guid, string>()
            : (await warehouseRepo.GetListAsync(w => warehouseIds.Contains(w.Id)) ?? []).ToDictionary(w => w.Id, w => w.Name);
        foreach (var row in rows)
        {
            if (items.TryGetValue(row.ItemId, out var item))
            {
                row.ItemCode = item.ItemCode;
                row.ItemName = item.ItemName;
            }

            if (row.WarehouseId.HasValue) row.WarehouseName = warehouses.GetValueOrDefault(row.WarehouseId.Value);
        }
    }

    private async Task<Dictionary<Guid, Item>> GetItemsAsync(IEnumerable<Guid> itemIds)
    {
        var ids = itemIds.Distinct().ToList();
        var repository = LazyServiceProvider?.LazyGetService<IRepository<Item, Guid>>();
        if (repository == null || ids.Count == 0) return new Dictionary<Guid, Item>();
        return (await repository.GetListAsync(i => ids.Contains(i.Id)) ?? []).ToDictionary(i => i.Id);
    }

    private async Task<Dictionary<Guid, string?>> GetReceiptNumbersAsync(string receiptType, List<Guid> ids) => receiptType switch
    {
        "PurchaseReceipt" => (await _purchaseReceiptRepository.GetQueryableAsync())
            .Where(r => ids.Contains(r.Id)).Select(r => new { r.Id, Number = (string?)r.ReceiptNumber })
            .ToList().ToDictionary(r => r.Id, r => r.Number),
        "PurchaseInvoice" => (await _purchaseInvoiceRepository.GetQueryableAsync())
            .Where(r => ids.Contains(r.Id)).Select(r => new { r.Id, Number = (string?)r.InvoiceNumber })
            .ToList().ToDictionary(r => r.Id, r => r.Number),
        "StockEntry" => (await LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>().GetQueryableAsync())
            .Where(r => ids.Contains(r.Id)).Select(r => new { r.Id, Number = r.EntryNumber })
            .ToList().ToDictionary(r => r.Id, r => r.Number),
        "SubcontractingReceipt" => (await LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingReceipt, Guid>>().GetQueryableAsync())
            .Where(r => ids.Contains(r.Id)).Select(r => new { r.Id, Number = (string?)r.ReceiptNumber })
            .ToList().ToDictionary(r => r.Id, r => r.Number),
        _ => new Dictionary<Guid, string?>(),
    };

    [Authorize(MyERPPermissions.LandedCostVouchers.Create)]
    public async Task<LandedCostVoucherDto> CreateAsync(CreateLandedCostVoucherDto input)
    {
        await ValidateRowsAsync(input);

        var lcv = new LandedCostVoucher(GuidGenerator.Create(), input.CompanyId,
            input.PostingDate, CurrentTenant.Id)
        {
            VoucherNumber = await _numberGenerator.GenerateAsync("LCV", input.CompanyId),
            DistributionMethod = input.DistributionMethod,
            Notes = input.Notes,
        };
        await FillRowsAsync(lcv, input);

        await _repository.InsertAsync(lcv);
        return ObjectMapper.Map<LandedCostVoucher, LandedCostVoucherDto>(lcv);
    }

    [Authorize(MyERPPermissions.LandedCostVouchers.Edit)]
    public async Task<LandedCostVoucherDto> UpdateAsync(Guid id, CreateLandedCostVoucherDto input)
    {
        var lcv = await GetVoucherAsync(id);
        if (lcv.Status != Core.DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (input.CompanyId != lcv.CompanyId)
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("entityCompany", lcv.CompanyId)
                .WithData("inputCompany", input.CompanyId);
        await ValidateRowsAsync(input);

        lcv.PostingDate = input.PostingDate;
        lcv.DistributionMethod = input.DistributionMethod;
        lcv.Notes = input.Notes;
        lcv.ClearRows();
        await FillRowsAsync(lcv, input);

        await _repository.UpdateAsync(lcv);
        return ObjectMapper.Map<LandedCostVoucher, LandedCostVoucherDto>(lcv);
    }

    [Authorize(MyERPPermissions.LandedCostVouchers.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var lcv = await GetVoucherAsync(id);
        if (lcv.Status != Core.DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        await _repository.DeleteAsync(lcv);
    }

    private async Task ValidateRowsAsync(CreateLandedCostVoucherDto input)
    {
        if (input.Items == null || !input.Items.Any())
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.LandedCostHasNoItems);
        if (input.Charges == null || !input.Charges.Any())
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.LandedCostHasNoCharges);

        // Validate all items are active
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        await itemValidation.ValidateItemsForTransactionAsync(input.Items.Select(i => i.ItemId).ToArray());
    }

    private async Task FillRowsAsync(LandedCostVoucher lcv, CreateLandedCostVoucherDto input)
    {
        // Re-validate each referenced receipt server-side (company match + submitted status),
        // instead of trusting that the caller went through GetReceiptItemsAsync first — that
        // method applies these same checks, but CreateAsync is a public endpoint in its own
        // right and nothing stops a direct call with an arbitrary ReceiptId from a different
        // company or a Draft/Cancelled document. Per ERPNext validate_receipt_documents.
        var receiptRows = new Dictionary<(string Type, Guid Id), List<ReceiptRow>>();
        foreach (var item in input.Items)
        {
            // Types are accepted in any casing but ledger entries carry exactly one spelling.
            item.ReceiptType = ReceiptTypes.FirstOrDefault(t => string.Equals(t, item.ReceiptType, StringComparison.OrdinalIgnoreCase))
                ?? item.ReceiptType;
            var key = (item.ReceiptType, item.ReceiptId);
            if (!receiptRows.ContainsKey(key))
                receiptRows[key] = await ValidateReceiptForLandedCostAsync(item.ReceiptType, item.ReceiptId, input.CompanyId);

            // ERPNext validate_line_items: the item must actually be a row of the referenced document.
            if (!receiptRows[key].Any(r => r.ItemId == item.ItemId && (!item.ReceiptItemId.HasValue || r.Id == item.ReceiptItemId)))
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Item {item.ItemId} does not exist in the referenced {item.ReceiptType}.");
        }

        if (input.Items.Where(i => i.ReceiptItemId.HasValue).GroupBy(i => i.ReceiptItemId).Any(g => g.Count() > 1))
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "The same receipt row is listed more than once.");

        foreach (var group in input.Items.GroupBy(i => (i.ReceiptType, i.ReceiptId, i.ItemId)))
        {
            var listed = group.Where(i => i.ReceiptItemId.HasValue).Select(i => i.ReceiptItemId!.Value).ToHashSet();
            var open = receiptRows[(group.Key.ReceiptType, group.Key.ReceiptId)]
                .Where(r => r.ItemId == group.Key.ItemId && !listed.Contains(r.Id)).ToList();
            // Rows sent without their receipt row are matched in order when the counts agree. A single
            // line standing for several receipt rows stays unlinked and is spread over them on submit.
            var unlinked = group.Count(i => !i.ReceiptItemId.HasValue);
            var next = 0;
            foreach (var item in group)
            {
                var row = item.ReceiptItemId.HasValue
                    ? receiptRows[(group.Key.ReceiptType, group.Key.ReceiptId)].First(r => r.Id == item.ReceiptItemId)
                    : unlinked == open.Count ? open[next++] : null;
                var added = lcv.AddItem(item.ReceiptId, item.ReceiptType, item.ItemId,
                    item.Quantity, item.Amount, item.Description);
                added.ReceiptItemId = row?.Id;
                added.WarehouseId = row?.WarehouseId;
                if (lcv.DistributionMethod == LandedCostDistributionMethod.Manual)
                    added.ApplicableCharges = Math.Round(item.ApplicableCharges, 2);
            }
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
        {
            var (currency, rate) = await ResolveChargeCurrencyAsync(
                accountById.GetValueOrDefault(charge.ExpenseAccountId)?.Currency, charge.ExchangeRate, input);
            lcv.AddCharge(charge.Description, charge.ExpenseAccountId, charge.Amount,
                charge.CostCenterId, charge.ProjectId, currency, rate);
        }

        lcv.DistributeCharges();
        lcv.ValidateChargesFollowTotalSign();
    }

    /// <summary>
    /// A charge is entered in its account's currency (ERPNext set_account_currency); company currency
    /// is stored as empty with a rate of 1, whatever rate was sent.
    /// </summary>
    private async Task<(string? Currency, decimal Rate)> ResolveChargeCurrencyAsync(
        string? accountCurrency, decimal? requestedRate, CreateLandedCostVoucherDto input)
    {
        if (string.IsNullOrWhiteSpace(accountCurrency)) return (null, 1m);

        var company = await LazyServiceProvider
            .LazyGetRequiredService<IRepository<MyERP.Core.Entities.Company, Guid>>().GetAsync(input.CompanyId);
        if (string.Equals(accountCurrency, company.CurrencyCode, StringComparison.OrdinalIgnoreCase)) return (null, 1m);
        if (requestedRate > 0m) return (accountCurrency, requestedRate.Value);

        var rate = await LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.CurrencyExchangeService>()
            .GetExchangeRateAsync(accountCurrency, company.CurrencyCode, input.PostingDate, throwOnMissing: true);
        return (accountCurrency, rate);
    }

    [Authorize(MyERPPermissions.LandedCostVouchers.Submit)]
    public async Task<LandedCostVoucherDto> SubmitAsync(Guid id)
    {
        var lcv = await GetVoucherAsync(id);
        var assetService = LazyServiceProvider.LazyGetRequiredService<LandedCostAssetService>();
        await assetService.ValidateAsync(lcv);

        lcv.Submit();
        await _postingService.PostAsync(lcv);
        await UpdateReceiptRowsAsync(lcv, sign: 1m);
        await assetService.UpdateDraftAssetsAsync(lcv);
        await UpdateSerialRatesAsync(lcv, sign: 1m);
        await _repository.UpdateAsync(lcv);
        await LogStatusAsync(lcv, "Submitted", "Draft");
        return ObjectMapper.Map<LandedCostVoucher, LandedCostVoucherDto>(lcv);
    }

    [Authorize(MyERPPermissions.LandedCostVouchers.Cancel)]
    public async Task<LandedCostVoucherDto> CancelAsync(Guid id)
    {
        var lcv = await GetVoucherAsync(id);
        lcv.Cancel();
        await _postingService.ReverseAsync(lcv);
        await UpdateReceiptRowsAsync(lcv, sign: -1m);
        await LazyServiceProvider.LazyGetRequiredService<LandedCostAssetService>().UpdateDraftAssetsAsync(lcv);
        await UpdateSerialRatesAsync(lcv, sign: -1m);
        await _repository.UpdateAsync(lcv);
        await LogStatusAsync(lcv, "Cancelled", "Submitted");
        return ObjectMapper.Map<LandedCostVoucher, LandedCostVoucherDto>(lcv);
    }

    private async Task LogStatusAsync(LandedCostVoucher lcv, string action, string previousStatus)
    {
        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "LandedCostVoucher", lcv.Id, action,
            lcv.CompanyId, lcv.VoucherNumber, previousStatus, action,
            CurrentUser.Id, tenantId: lcv.TenantId));
    }

    /// <summary>
    /// Keeps each receipt row's landed cost total (ERPNext PR #57475), which the purchase register and
    /// asset costing read. A voucher row that names no receipt row counts for all rows of its item, by quantity.
    /// </summary>
    private async Task UpdateReceiptRowsAsync(LandedCostVoucher lcv, decimal sign)
    {
        var receiptRows = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceiptItem, Guid>>();
        foreach (var item in lcv.Items.Where(i => i.ApplicableCharges != 0m && i.ReceiptType == "PurchaseReceipt"))
        {
            var rows = (await receiptRows.GetListAsync(r => r.PurchaseReceiptId == item.ReceiptId && r.ItemId == item.ItemId))
                .Where(r => !item.ReceiptItemId.HasValue || r.Id == item.ReceiptItemId).ToList();
            var qty = rows.Sum(r => r.Quantity);
            if (qty == 0m) continue;
            foreach (var row in rows)
            {
                row.LandedCostVoucherAmount = Math.Max(0m, row.LandedCostVoucherAmount + sign * item.ApplicableCharges * row.Quantity / qty);
                await receiptRows.UpdateAsync(row);
            }
        }

        var invoiceRows = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoiceItem, Guid>>();
        foreach (var item in lcv.Items.Where(i => i.ApplicableCharges != 0m && i.ReceiptType == "PurchaseInvoice"))
        {
            var rows = (await invoiceRows.GetListAsync(r => r.PurchaseInvoiceId == item.ReceiptId && r.ItemId == item.ItemId))
                .Where(r => !item.ReceiptItemId.HasValue || r.Id == item.ReceiptItemId).ToList();
            var qty = rows.Sum(r => r.Quantity);
            if (qty == 0m) continue;
            foreach (var row in rows)
            {
                row.LandedCostVoucherAmount = Math.Max(0m, row.LandedCostVoucherAmount + sign * item.ApplicableCharges * row.Quantity / qty);
                await invoiceRows.UpdateAsync(row);
            }
        }
    }

    /// <summary>
    /// Raises the rate of the serial numbers and batches this receipt brought in, and of no others that
    /// happen to share the warehouse.
    /// </summary>
    private async Task UpdateSerialRatesAsync(LandedCostVoucher lcv, decimal sign)
    {
        var bundleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SerialAndBatchBundle, Guid>>();
        foreach (var item in lcv.Items.Where(i => i.ApplicableCharges != 0m))
        {
            var bundles = (await bundleRepo.WithDetailsAsync(b => b.Entries))
                .Where(b => b.VoucherId == item.ReceiptId && b.VoucherType == item.ReceiptType && b.ItemId == item.ItemId
                    && !b.IsCancelled && !b.IsRejected && b.TypeOfTransaction == BundleTransactionType.Inward)
                .ToList()
                .Where(b => !item.ReceiptItemId.HasValue || !b.VoucherDetailId.HasValue || b.VoucherDetailId == item.ReceiptItemId)
                .ToList();
            var entries = bundles.SelectMany(b => b.Entries).ToList();
            var qty = entries.Sum(e => Math.Abs(e.Qty));
            var perUnit = qty > 0m ? sign * item.ApplicableCharges / qty : 0m;
            foreach (var entry in entries) entry.IncomingRate = Math.Max(0m, entry.IncomingRate + perUnit);
            foreach (var bundle in bundles)
            {
                bundle.Recalculate();
                await bundleRepo.UpdateAsync(bundle);
            }

            var numbers = entries.Where(e => !string.IsNullOrWhiteSpace(e.SerialNo)).Select(e => e.SerialNo!).ToList();
            var serials = await _serialNoRepository.GetListAsync(s => s.ItemId == item.ItemId
                && (numbers.Contains(s.SerialNumber) || s.PurchaseDocumentId == item.ReceiptId));
            if (serials.Count == 0) continue;
            var perSerial = numbers.Count > 0 ? perUnit : sign * item.ApplicableCharges / serials.Count;
            foreach (var serial in serials)
            {
                serial.PurchaseRate = Math.Max(0m, serial.PurchaseRate + perSerial);
                await _serialNoRepository.UpdateAsync(serial);
            }
        }
    }

    /// <summary>
    /// Fetches eligible items from submitted Purchase Receipts, Purchase Invoices (with update_stock),
    /// Manufacture/Repack Stock Entries or Subcontracting Receipts for Landed Cost Voucher allocation
    /// (Gotcha #5996). Services never enter stock, so they are left out.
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
                        ReceiptNumber = receipt.ReceiptNumber,
                        ReceiptItemId = item.Id,
                        WarehouseId = item.WarehouseId ?? receipt.WarehouseId,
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
                        ReceiptNumber = invoice.InvoiceNumber,
                        ReceiptItemId = item.Id,
                        WarehouseId = item.WarehouseId ?? invoice.WarehouseId,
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

                foreach (var item in LandedCostRowsOf(se))
                {
                    result.Add(new LandedCostItemDto
                    {
                        Id = Guid.NewGuid(),
                        ReceiptId = se.Id,
                        ReceiptType = "StockEntry",
                        ReceiptNumber = se.EntryNumber,
                        ReceiptItemId = item.Id,
                        WarehouseId = item.TargetWarehouseId,
                        ItemId = item.ItemId,
                        Quantity = item.Quantity,
                        Amount = (item.ValuationRate ?? 0m) * item.Quantity,
                        ApplicableCharges = 0m
                    });
                }
            }
        }
        else if (string.Equals(input.ReceiptType, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase))
        {
            var receiptRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingReceipt, Guid>>();
            var receipts = (await receiptRepo.WithDetailsAsync(r => r.Items))
                .Where(r => r.CompanyId == input.CompanyId && input.ReceiptIds.Contains(r.Id))
                .OrderBy(r => r.CreationTime)
                .ToList();
            foreach (var receipt in receipts)
            {
                if (receipt.Status != Purchasing.SubcontractingReceiptStatus.Submitted)
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Subcontracting Receipt '{receipt.ReceiptNumber}' must be submitted.");

                result.AddRange(LandedCostVoucher.FilterEligibleSubcontractingReceiptItems(receipt.Items)
                    .Select(item => new LandedCostItemDto
                    {
                        Id = Guid.NewGuid(),
                        ReceiptId = receipt.Id,
                        ReceiptType = "SubcontractingReceipt",
                        ReceiptNumber = receipt.ReceiptNumber,
                        ReceiptItemId = item.Id,
                        WarehouseId = item.WarehouseId ?? receipt.WarehouseId,
                        ItemId = item.ItemId,
                        Description = item.ItemName,
                        Quantity = item.Qty,
                        Amount = Math.Round(item.Amount, 2),
                    }));
            }
        }
        else
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Unsupported receipt type: {input.ReceiptType}");
        }

        var items = await GetItemsAsync(result.Select(r => r.ItemId));
        result.RemoveAll(r => items.TryGetValue(r.ItemId, out var item) && !item.MaintainStock && !item.IsFixedAsset);
        await FillRowNamesAsync(result);
        foreach (var row in result) row.Description ??= row.ItemName ?? row.ItemId.ToString();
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
            var receiptRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingReceipt, Guid>>();
            return (await receiptRepo.GetQueryableAsync())
                .Where(r => r.CompanyId == input.CompanyId
                    && r.Status == Purchasing.SubcontractingReceiptStatus.Submitted && !r.IsReturn)
                .OrderByDescending(r => r.PostingDate)
                .Select(r => new LandedCostReceiptLookupDto
                {
                    Id = r.Id,
                    ReceiptType = "SubcontractingReceipt",
                    DocumentNumber = r.ReceiptNumber,
                    PostingDate = r.PostingDate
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
}

