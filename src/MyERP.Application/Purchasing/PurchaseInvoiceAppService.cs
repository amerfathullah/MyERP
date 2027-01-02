using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Projects.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Purchasing.DomainServices;
using MyERP.Sales;
using MyERP.Shared;
using MyERP.Tax.DomainServices;
using MyERP.Tax.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Purchasing;

[Authorize(MyERPPermissions.PurchaseInvoices.Default)]
public class PurchaseInvoiceAppService : ApplicationService, IPurchaseInvoiceAppService
{
    private readonly IRepository<PurchaseInvoice, Guid> _repository;
    private readonly IRepository<PurchaseOrder, Guid> _purchaseOrderRepository;
    private readonly IRepository<Supplier, Guid> _supplierRepository;
    private readonly IRepository<TransactionTaxRow, Guid> _taxRowRepository;
    private readonly IRepository<PaymentScheduleEntry, Guid> _paymentScheduleRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;
    private readonly TaxesAndTotalsService _taxService;
    private readonly Inventory.DomainServices.StockValuationService _valuationService;
    private readonly Inventory.DomainServices.BinService _binService;
    private readonly DocumentActivityLogService _activityLog;
    private readonly ItemTransactionValidationService _itemValidation;
    private readonly TaxWithholdingService _taxWithholdingService;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<Item, Guid> _itemRepository;

    public PurchaseInvoiceAppService(
        IRepository<PurchaseInvoice, Guid> repository,
        IRepository<PurchaseOrder, Guid> purchaseOrderRepository,
        IRepository<Supplier, Guid> supplierRepository,
        IRepository<TransactionTaxRow, Guid> taxRowRepository,
        IRepository<PaymentScheduleEntry, Guid> paymentScheduleRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<Item, Guid> itemRepository,
        IDocumentNumberGenerator numberGenerator,
        DocumentPostingOrchestrator postingOrchestrator,
        TaxesAndTotalsService taxService,
        Inventory.DomainServices.StockValuationService valuationService,
        Inventory.DomainServices.BinService binService,
        DocumentActivityLogService activityLog,
        ItemTransactionValidationService itemValidation,
        TaxWithholdingService taxWithholdingService)
    {
        _repository = repository;
        _purchaseOrderRepository = purchaseOrderRepository;
        _supplierRepository = supplierRepository;
        _taxRowRepository = taxRowRepository;
        _paymentScheduleRepository = paymentScheduleRepository;
        _companyRepository = companyRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _itemRepository = itemRepository;
        _numberGenerator = numberGenerator;
        _postingOrchestrator = postingOrchestrator;
        _taxService = taxService;
        _valuationService = valuationService;
        _binService = binService;
        _activityLog = activityLog;
        _itemValidation = itemValidation;
        _taxWithholdingService = taxWithholdingService;
    }

    public async Task<PurchaseInvoiceDto> GetAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);
        var dto = ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);

        var supplier = await _supplierRepository.FindAsync(invoice.SupplierId);
        if (supplier != null)
        {
            dto.SupplierName ??= supplier.Name;
            dto.IsInternalSupplier = supplier.RepresentsCompanyId.HasValue;
        }

        await PopulateInterCompanyStateAsync(dto, invoice);
        await PopulateLhdnErrorReasonAsync(dto, invoice);

        return dto;
    }

    private async Task PopulateLhdnErrorReasonAsync(PurchaseInvoiceDto dto, PurchaseInvoice invoice)
    {
        if (invoice.EInvoiceStatus == MyERP.Sales.EInvoiceStatus.NotSubmitted && !invoice.LhdnSubmissionId.HasValue)
            return;

        var subRepo = LazyServiceProvider?.LazyGetService<IRepository<EInvoice.Entities.EInvoiceSubmission, Guid>>();
        if (subRepo == null) return;

        EInvoice.Entities.EInvoiceSubmission? submission = null;
        if (invoice.LhdnSubmissionId.HasValue)
        {
            submission = await subRepo.FindAsync(invoice.LhdnSubmissionId.Value);
        }
        if (submission == null)
        {
            submission = (await subRepo.GetQueryableAsync())
                .Where(s => s.SourceDocumentType == "PurchaseInvoice" && s.SourceDocumentId == invoice.Id)
                .OrderByDescending(s => s.CreationTime)
                .FirstOrDefault();
        }

        if (!string.IsNullOrWhiteSpace(submission?.Reason))
        {
            dto.LhdnErrorReason = submission.Reason;
        }
    }

    private string[]? GetCurrentUserRolesOrNull()
    {
        return LazyServiceProvider?.LazyGetService<Volo.Abp.Users.ICurrentUser>()?.Roles;
    }

    private async Task ValidateCancelPostingPeriodAsync(PurchaseInvoice invoice)
    {
        if (_postingOrchestrator is null)
            return;

        await _postingOrchestrator.ValidatePostingPeriodAsync(invoice.CompanyId, invoice.IssueDate, "PurchaseInvoice", GetCurrentUserRolesOrNull());
    }

    private async Task PopulateInterCompanyStateAsync(PurchaseInvoiceDto dto, PurchaseInvoice invoice)
    {
        var (canViewCounterpart, canCreateCounterpart) = await Core.InterCompanyPermissionHelper.GetCounterpartPermissionsAsync(
            AuthorizationService,
            MyERPPermissions.SalesInvoices.Default,
            MyERPPermissions.SalesInvoices.Create);

        var interCompanyService = LazyServiceProvider.LazyGetService<Core.DomainServices.InterCompanyTransactionService>();
        if (interCompanyService == null)
        {
            dto.CanCreateInterCompanySalesInvoice = canCreateCounterpart
                && invoice.Status == Core.DocumentStatus.Posted
                && !invoice.IsReturn
                && dto.IsInternalSupplier
                && !invoice.InterCompanyInvoiceId.HasValue;
            if (!canViewCounterpart)
            {
                dto.InterCompanyInvoiceId = null;
                dto.InterCompanyInvoiceNumber = null;
                dto.InterCompanyCompanyName = null;
            }
            return;
        }

        var (isMadeFromCounterpart, invoicedByItem, latestLinkedSi) =
            await interCompanyService.AnalyzePurchaseInvoiceInterCompanyStateAsync(invoice);

        if (latestLinkedSi != null && canViewCounterpart)
        {
            dto.InterCompanyInvoiceId = latestLinkedSi.Id;
            dto.InterCompanyInvoiceNumber = latestLinkedSi.InvoiceNumber;
            var company = await _companyRepository.FindAsync(latestLinkedSi.CompanyId);
            dto.InterCompanyCompanyName = company?.Name;
        }
        else
        {
            dto.InterCompanyInvoiceId = null;
            dto.InterCompanyInvoiceNumber = null;
            dto.InterCompanyCompanyName = null;
        }

        var hasPendingQty = invoice.Items.Any(i =>
        {
            var cf = i.ConversionFactor > 0 ? i.ConversionFactor : 1m;
            return Math.Round((i.StockQty - invoicedByItem.GetValueOrDefault(i.Id)) / cf, 4) > 0m;
        });

        dto.CanCreateInterCompanySalesInvoice = canCreateCounterpart
            && invoice.Status == Core.DocumentStatus.Posted
            && !invoice.IsReturn
            && dto.IsInternalSupplier
            && !isMadeFromCounterpart
            && hasPendingQty;
    }

    /// <summary>
    /// Creates an inter-company Sales Invoice in the supplier's represented company
    /// from a posted, non-return Purchase Invoice. Mirrors ERPNext make_inter_company_invoice.
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<Sales.SalesInvoiceDto> CreateInterCompanySalesInvoiceAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);
        if (invoice.Status != Core.DocumentStatus.Posted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion)
                .WithData("documentType", "PurchaseInvoice");
        }
        if (invoice.IsReturn)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot create an inter-company Sales Invoice from a return invoice.");
        }

        var supplier = await _supplierRepository.GetAsync(invoice.SupplierId);
        if (!supplier.RepresentsCompanyId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InterCompanyPartyMismatch)
                .WithData("supplier", supplier.Name);
        }

        var interCompanyService = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.InterCompanyTransactionService>();
        var siId = await interCompanyService.CreateSalesInvoiceFromPurchaseInvoiceAsync(
            invoice.Id, supplier.RepresentsCompanyId.Value, invoice.TenantId);

        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
        var createdSi = await siRepo.GetAsync(siId);
        return ObjectMapper.Map<Sales.Entities.SalesInvoice, Sales.SalesInvoiceDto>(createdSi);
    }

    public async Task<List<PaymentScheduleDto>> GetPaymentScheduleAsync(Guid invoiceId)
    {
        var query = await _paymentScheduleRepository.GetQueryableAsync();
        return query
            .Where(e => e.ParentId == invoiceId && e.ParentType == "PurchaseInvoice")
            .OrderBy(e => e.DueDate)
            .Select(ObjectMapper.Map<Accounting.Entities.PaymentScheduleEntry, Sales.PaymentScheduleDto>).ToList();
    }

    /// <summary>
    /// Returns tax withholding (TDS/WHT) entries for a purchase invoice.
    /// Per Malaysia Section 107A: withholding tax on payments to non-resident suppliers.
    /// Per ERPNext: PI detail shows withholding entries for audit + compliance.
    /// </summary>
    public async Task<List<TaxWithholdingEntryDto>> GetTaxWithholdingEntriesAsync(Guid invoiceId)
    {
        var tweRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<Tax.Entities.TaxWithholdingEntry, Guid>>();
        var query = await tweRepo.GetQueryableAsync();
        return query
            .Where(e => e.VoucherId == invoiceId && e.VoucherType == "PurchaseInvoice")
            .OrderByDescending(e => e.PostingDate)
            .Select(e => new TaxWithholdingEntryDto
            {
                Id = e.Id,
                TaxCategory = e.TaxCategory,
                WithholdingRate = e.WithholdingRate,
                TaxableAmount = e.TaxableAmount,
                WithheldAmount = e.WithheldAmount,
                PostingDate = e.PostingDate,
                HasLDC = e.HasLDC,
                LdcRate = e.LdcRate,
                CertificateNumber = e.CertificateNumber,
                Status = e.Status.ToString()
            }).ToList();
    }

    /// <summary>
    /// Real-time duplicate supplier invoice check (advisory, non-blocking).
    /// Called on keyup as user types supplier invoice number — warns before submit.
    /// Per ERPNext: FY-scoped uniqueness per (supplier, company, invoice_number).
    /// </summary>
    public async Task<DuplicateInvoiceCheckResultDto> CheckDuplicateSupplierInvoiceAsync(
        Guid supplierId, Guid companyId, string supplierInvoiceNumber, Guid? excludeId = null)
    {
        if (string.IsNullOrWhiteSpace(supplierInvoiceNumber))
            return new DuplicateInvoiceCheckResultDto { IsDuplicate = false };

        var query = await _repository.GetQueryableAsync();
        var duplicate = query
            .Where(pi =>
                pi.SupplierId == supplierId
                && pi.CompanyId == companyId
                && pi.SupplierInvoiceNumber == supplierInvoiceNumber
                && pi.Status != Core.DocumentStatus.Cancelled
                && (!excludeId.HasValue || pi.Id != excludeId.Value))
            .Select(pi => new { pi.Id, pi.InvoiceNumber, pi.IssueDate, pi.GrandTotal })
            .FirstOrDefault();

        if (duplicate == null)
            return new DuplicateInvoiceCheckResultDto { IsDuplicate = false };

        return new DuplicateInvoiceCheckResultDto
        {
            IsDuplicate = true,
            ExistingInvoiceId = duplicate.Id,
            ExistingInvoiceNumber = duplicate.InvoiceNumber,
            ExistingInvoiceDate = duplicate.IssueDate,
            ExistingInvoiceAmount = duplicate.GrandTotal,
        };
    }

    public async Task<List<ThreeWayMatchingItemDto>> GetThreeWayMatchingAsync(Guid invoiceId)
    {
        var pi = await _repository.GetAsync(invoiceId);
        var result = new List<ThreeWayMatchingItemDto>();

        // Collect all linked PO item IDs to batch-query PO + PR data
        var poItemIds = pi.Items
            .Where(i => i.PurchaseOrderItemId.HasValue)
            .Select(i => i.PurchaseOrderItemId!.Value)
            .Distinct()
            .ToList();

        // Batch-resolve PO items (ordered qty + rate)
        Dictionary<Guid, (decimal OrderedQty, decimal Rate)> poItemData = new();
        if (poItemIds.Count > 0)
        {
            var poQuery = await _purchaseOrderRepository.GetQueryableAsync();
            var poItems = poQuery
                .SelectMany(po => po.Items)
                .Where(i => poItemIds.Contains(i.Id))
                .Select(i => new { i.Id, i.Quantity, i.UnitPrice })
                .ToList();
            poItemData = poItems.ToDictionary(i => i.Id, i => (i.Quantity, i.UnitPrice));
        }

        // Batch-resolve PR items (received qty) via LazyServiceProvider
        var prItemIds = pi.Items
            .Where(i => i.PurchaseReceiptItemId.HasValue)
            .Select(i => i.PurchaseReceiptItemId!.Value)
            .Distinct()
            .ToList();

        Dictionary<Guid, decimal> prReceivedQty = new();
        if (prItemIds.Count > 0)
        {
            var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var prQuery = await prRepo.GetQueryableAsync();
            var prItems = prQuery
                .SelectMany(pr => pr.Items)
                .Where(i => prItemIds.Contains(i.Id))
                .Select(i => new { i.Id, i.Quantity })
                .ToList();
            prReceivedQty = prItems.ToDictionary(i => i.Id, i => i.Quantity);
        }

        foreach (var item in pi.Items)
        {
            var dto = new ThreeWayMatchingItemDto
            {
                PiItemId = item.Id,
                ItemDescription = item.Description,
                BilledQty = item.Quantity,
                BilledRate = item.UnitPrice,
            };

            if (item.PurchaseOrderItemId.HasValue && poItemData.TryGetValue(item.PurchaseOrderItemId.Value, out var poData))
            {
                dto.OrderedQty = poData.OrderedQty;
                dto.OrderedRate = poData.Rate;
                dto.RateVariance = poData.Rate - item.UnitPrice;
                dto.HasRateDiscrepancy = Math.Abs(dto.RateVariance.Value) > 0.01m;
            }

            if (item.PurchaseReceiptItemId.HasValue && prReceivedQty.TryGetValue(item.PurchaseReceiptItemId.Value, out var receivedQty))
            {
                dto.ReceivedQty = receivedQty;
                dto.QtyVariance = receivedQty - item.Quantity;
                dto.HasQtyDiscrepancy = Math.Abs(dto.QtyVariance.Value) > 0.01m;
            }

            // Determine match level
            if (item.PurchaseOrderItemId.HasValue && item.PurchaseReceiptItemId.HasValue)
                dto.MatchLevel = "3-Way";
            else if (item.PurchaseOrderItemId.HasValue)
                dto.MatchLevel = "2-Way";
            else
                dto.MatchLevel = "Direct";

            result.Add(dto);
        }

        return result;
    }

    public async Task<PagedResultDto<PurchaseInvoiceDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid)
                .WithData("detail", "From Date cannot be greater than To Date.");
        }

        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter; query = query.Where(x => x.InvoiceNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<Core.DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            query = query.Where(x => x.IssueDate >= fromDate);
        }

        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            query = query.Where(x => x.IssueDate < toDateExclusive);
        }

        var totalCount = query.Count();
        var sorted = SortingHelper.ApplySorting(query, input.Sorting,
            q => q.OrderByDescending(x => x.IssueDate),
            ("invoiceNumber", x => x.InvoiceNumber),
            ("issueDate", x => x.IssueDate),
            ("grandTotal", x => x.GrandTotal),
            ("status", x => x.Status));
        var invoices = sorted
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var dtos = invoices.Select(x => ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(x)).ToList();

        // Batch-resolve supplier names (avoid N+1)
        var supplierIds = invoices.Select(i => i.SupplierId).Distinct().ToList();
        if (supplierIds.Count > 0)
        {
            var supplierQuery = await _supplierRepository.GetQueryableAsync();
            var supplierNames = supplierQuery
                .Where(s => supplierIds.Contains(s.Id))
                .Select(s => new { s.Id, s.Name })
                .ToDictionary(s => s.Id, s => s.Name);

            foreach (var dto in dtos)
            {
                if (supplierNames.TryGetValue(dto.SupplierId, out var name))
                    dto.SupplierName = name;
            }
        }

        // Calculate overdue indicators per invoice
        var today = MalaysiaTime.Today;
        foreach (var dto in dtos)
        {
            if (dto.DueDate.HasValue && dto.OutstandingAmount > 0.01m
                && dto.Status == "Posted" && !dto.IsReturn
                && dto.DueDate.Value.Date < today)
            {
                dto.DaysOverdue = (int)(today - dto.DueDate.Value.Date).TotalDays;
                dto.IsOverdue = true;
            }
        }

        // Calculate 3-way matching status + ready-for-payment per invoice
        foreach (var (invoice, dto) in invoices.Zip(dtos))
        {
            var matchStatus = DetermineMatchingStatus(invoice);
            dto.MatchingStatus = matchStatus;
            dto.IsReadyForPayment = dto.Status == "Posted"
                && dto.OutstandingAmount > 0.01m
                && !dto.IsReturn
                && !invoice.IsBlocked
                && matchStatus is "FullyMatched" or "DirectPurchase";
        }

        return new PagedResultDto<PurchaseInvoiceDto>(totalCount, dtos);
    }

    /// <summary>
    /// Determines 3-way matching status: FullyMatched (PO+PR+PI all linked), PartiallyMatched (PO linked but not all PR),
    /// Unmatched (PO linked but no PR), DirectPurchase (no PO reference).
    /// </summary>
    private static string DetermineMatchingStatus(PurchaseInvoice invoice)
    {
        if (invoice.Items == null || invoice.Items.Count == 0) return "DirectPurchase";

        var hasAnyPoLink = invoice.Items.Any(i => i.PurchaseOrderItemId.HasValue);
        if (!hasAnyPoLink) return "DirectPurchase";

        var hasAnyPrLink = invoice.Items.Any(i => i.PurchaseReceiptItemId.HasValue);
        if (!hasAnyPrLink) return "Unmatched";

        var allHavePrLink = invoice.Items.All(i =>
            !i.PurchaseOrderItemId.HasValue || i.PurchaseReceiptItemId.HasValue);

        return allHavePrLink ? "FullyMatched" : "PartiallyMatched";
    }

    /// <summary>
    /// Returns aggregate KPI summary: total payable, overdue, monthly spend.
    /// </summary>
    public async Task<PurchaseInvoiceListSummaryDto> GetListSummaryAsync(Guid? companyId)
    {
        var queryable = await _repository.GetQueryableAsync();
        var posted = queryable.Where(i => i.Status == Core.DocumentStatus.Posted && !i.IsReturn);

        if (companyId.HasValue)
            posted = posted.Where(i => i.CompanyId == companyId.Value);

        var today = MalaysiaTime.Today;
        var monthStart = new DateTime(today.Year, today.Month, 1);

        var postedRows = posted
            .Select(i => new
            {
                i.GrandTotal,
                i.IssueDate,
                i.DueDate,
                i.ExchangeRate,
                Outstanding = i.GrandTotal - i.AmountPaid - i.WriteOffAmount - i.TotalAdvance,
            })
            .ToList();

        var totalPayable = postedRows
            .Where(i => i.Outstanding > 0)
            .Sum(i => i.Outstanding * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));

        var overdueInvoices = postedRows
            .Where(i => i.DueDate != null && i.DueDate < today && i.Outstanding > 0.01m)
            .ToList();
        var overdueCount = overdueInvoices.Count;
        var overdueAmount = overdueInvoices
            .Sum(i => i.Outstanding * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));

        var monthlyInvoices = postedRows.Where(i => i.IssueDate >= monthStart).ToList();
        var monthlySpend = monthlyInvoices.Sum(i => i.GrandTotal * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));
        var monthlyCount = monthlyInvoices.Count;

        var postedCount = postedRows.Count;

        return new PurchaseInvoiceListSummaryDto
        {
            TotalPayable = Math.Max(0, totalPayable),
            OverdueCount = overdueCount,
            OverdueAmount = Math.Max(0, overdueAmount),
            MonthlySpend = monthlySpend,
            MonthlyInvoiceCount = monthlyCount,
            PostedInvoiceCount = postedCount,
        };
    }

    [Authorize(MyERPPermissions.PurchaseInvoices.Create)]
    public async Task<PurchaseInvoiceDto> CreateAsync(CreatePurchaseInvoiceDto input)
    {
        // Input validation
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));
        Check.NotDefaultOrNull<Guid>(input.SupplierId, nameof(input.SupplierId));
        if (input.Items == null || input.Items.Count == 0)
            throw new Volo.Abp.BusinessException("MyERP:01007")
                .WithData("documentType", "Purchase Invoice");

        // Validate all items are active
        var piItemIds = input.Items.Select(i => i.ItemId).ToArray();
        await _itemValidation.ValidateItemsForTransactionAsync(piItemIds);
        await _itemValidation.ValidateItemUomsForTransactionAsync(input.CompanyId, input.Items.Select(i => (i.ItemId, (string?)i.Uom)));

        if (input.CostCenterId.HasValue)
        {
            var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenter, Guid>>();
            var cc = await ccRepo.FindAsync(input.CostCenterId.Value);
            if (cc != null && cc.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("costCenterCompany", cc.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }
            if (cc?.IsGroup == true)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("costCenter", cc.Name)
                    .WithData("detail", $"Cost Center {cc.Name} is a group cost center and cannot be used on a Purchase Invoice.");
            }
        }

        if (input.ProjectId.HasValue)
        {
            var projRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
            var proj = await projRepo.FindAsync(input.ProjectId.Value);
            if (proj != null && proj.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("projectCompany", proj.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }
        }

        var allWarehouseIds = input.Items
            .SelectMany(i => new[] { i.WarehouseId, i.RejectedWarehouseId, i.FromWarehouseId })
            .Where(w => w.HasValue)
            .Select(w => w!.Value)
            .ToList();
        if (input.WarehouseId.HasValue)
        {
            allWarehouseIds.Add(input.WarehouseId.Value);
        }
        if (input.RejectedWarehouseId.HasValue)
        {
            allWarehouseIds.Add(input.RejectedWarehouseId.Value);
        }
        allWarehouseIds = allWarehouseIds.Distinct().ToList();

        if (allWarehouseIds.Count > 0)
        {
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
            var warehouses = await whRepo.GetListAsync(w => allWarehouseIds.Contains(w.Id));
            var mismatch = warehouses.FirstOrDefault(w => w.CompanyId != input.CompanyId);
            if (mismatch != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("warehouseCompany", mismatch.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }
            // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
            var groupWarehouse = warehouses.FirstOrDefault(w => w.IsGroup);
            if (groupWarehouse != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group warehouse '{groupWarehouse.Name}' cannot be used in stock transactions.");
            }
        }

        var deferredAcctIds = input.Items
            .Where(i => i.EnableDeferredExpense && i.DeferredExpenseAccountId.HasValue)
            .Select(i => i.DeferredExpenseAccountId!.Value)
            .Distinct()
            .ToList();
        if (deferredAcctIds.Count > 0)
        {
            var acctRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
            var accounts = await acctRepo.GetListAsync(a => deferredAcctIds.Contains(a.Id));
            var mismatch = accounts.FirstOrDefault(a => a.CompanyId != input.CompanyId);
            if (mismatch != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("accountCompany", mismatch.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }
            var groupDeferred = accounts.FirstOrDefault(a => a.IsGroup);
            if (groupDeferred != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                    .WithData("accountCode", groupDeferred.AccountCode)
                    .WithData("accountName", groupDeferred.AccountName);
            }
        }

        var linkedPoItemIds = input.Items
            .Where(i => i.PurchaseOrderItemId.HasValue)
            .Select(i => i.PurchaseOrderItemId!.Value)
            .Distinct()
            .ToList();
        if (linkedPoItemIds.Count > 0)
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var poQuery = await poRepo.GetQueryableAsync();
            var crossCompanyPo = poQuery
                .Where(po => po.Items.Any(i => linkedPoItemIds.Contains(i.Id)) && po.CompanyId != input.CompanyId)
                .FirstOrDefault();
            if (crossCompanyPo != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("purchaseOrderCompany", crossCompanyPo.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }

            // ERPNext check_purchase_order_on_hold_or_close (exclude_if_field=purchase_receipt):
            // a closed PO cannot be billed directly; receipt-linked rows and returns are exempt.
            var directPoItemIds = input.Items
                .Where(i => i.PurchaseOrderItemId.HasValue && !i.PurchaseReceiptItemId.HasValue)
                .Select(i => i.PurchaseOrderItemId!.Value)
                .ToList();
            if (!input.IsReturn && directPoItemIds.Count > 0)
            {
                var closedPo = poQuery
                    .Where(po => po.Items.Any(i => directPoItemIds.Contains(i.Id)) && po.Status == Core.DocumentStatus.Closed)
                    .FirstOrDefault();
                if (closedPo != null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.LinkedPurchaseOrderClosed)
                        .WithData("purchaseOrderNumber", closedPo.OrderNumber);
                }
            }
        }

        var linkedPrItemIds = input.Items
            .Where(i => i.PurchaseReceiptItemId.HasValue)
            .Select(i => i.PurchaseReceiptItemId!.Value)
            .Distinct()
            .ToList();
        if (linkedPrItemIds.Count > 0)
        {
            var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var prQuery = await prRepo.GetQueryableAsync();
            var crossCompanyPr = prQuery
                .Where(pr => pr.Items.Any(i => linkedPrItemIds.Contains(i.Id)) && pr.CompanyId != input.CompanyId)
                .FirstOrDefault();
            if (crossCompanyPr != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("purchaseReceiptCompany", crossCompanyPr.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }

            if (!input.IsReturn)
            {
                var closedPr = prQuery
                    .Where(pr => pr.Items.Any(i => linkedPrItemIds.Contains(i.Id)) && pr.Status == Core.DocumentStatus.Closed)
                    .FirstOrDefault();
                if (closedPr != null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("purchaseReceiptNumber", closedPr.ReceiptNumber)
                        .WithData("detail", $"Purchase Receipt {closedPr.ReceiptNumber} is closed and cannot be invoiced.");
                }
            }
        }

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "PurchaseInvoice", input.CompanyId,
            itemIds: piItemIds,
            supplierIds: new[] { input.SupplierId },
            warehouseIds: allWarehouseIds.Count > 0 ? allWarehouseIds : null,
            accountIds: deferredAcctIds.Count > 0 ? deferredAcctIds : null);

        var supplierForStatus = await _supplierRepository.GetAsync(input.SupplierId);
        await LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>()
            .ValidatePartyForTransactionAsync("Supplier", isDisabled: !supplierForStatus.IsActive, isFrozen: supplierForStatus.IsFrozen, supplierForStatus.Name, input.CompanyId);

        var invoiceNumber = await _numberGenerator.GenerateAsync("PurchaseInvoice", input.CompanyId);

        var invoice = new PurchaseInvoice(
            GuidGenerator.Create(),
            input.CompanyId,
            input.SupplierId,
            invoiceNumber,
            input.IssueDate,
            CurrentTenant.Id);

        invoice.DueDate = input.DueDate;
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }
        invoice.FromDate = input.FromDate;
        invoice.ToDate = input.ToDate;
        invoice.CurrencyCode = input.CurrencyCode;

        // Per ERPNext: Price List defaults from the supplier's own default when not given explicitly, if active (commit fd492100b0).
        invoice.PriceListId = input.PriceListId;
        if (!invoice.PriceListId.HasValue)
        {
            var supplier = await _supplierRepository.FindAsync(input.SupplierId);
            if (supplier?.DefaultPriceListId.HasValue == true)
            {
                var plRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PriceList, Guid>>();
                var pl = await plRepo.FindAsync(supplier.DefaultPriceListId.Value);
                if (pl != null && pl.IsActive)
                {
                    invoice.PriceListId = pl.Id;
                }
            }
        }

        invoice.SupplierInvoiceNumber = input.SupplierInvoiceNumber;

        // Sync supplier TIN with Supplier master
        if (!string.IsNullOrWhiteSpace(input.SupplierTin))
        {
            invoice.SupplierTin = input.SupplierTin;
            if (string.IsNullOrWhiteSpace(supplierForStatus.Tin))
            {
                supplierForStatus.Tin = input.SupplierTin;
                await _supplierRepository.UpdateAsync(supplierForStatus);
            }
        }
        else if (!string.IsNullOrWhiteSpace(supplierForStatus.Tin))
        {
            invoice.SupplierTin = supplierForStatus.Tin;
        }

        var company = await _companyRepository.FindAsync(input.CompanyId);
        invoice.BuyerTin = company?.TaxId;

        invoice.Notes = input.Notes;
        invoice.IsOpening = input.IsOpening;
        invoice.IsReturn = input.IsReturn;
        invoice.IsDebitNote = input.IsDebitNote;
        invoice.IsReturnRefund = input.IsReturnRefund;
        invoice.IsSubcontracted = input.IsSubcontracted;
        invoice.UpdateBilledAmountInPurchaseOrder = input.UpdateBilledAmountInPurchaseOrder;
        invoice.ReturnAgainstId = input.ReturnAgainstId;
        invoice.OriginalInvoiceNumber = input.OriginalInvoiceNumber;
        invoice.OriginalInvoiceUuid = input.OriginalInvoiceUuid;
        invoice.IsSubmitToLhdn = input.IsSubmitToLhdn;
        if (invoice.IsReturn)
        {
            // Per ERPNext PR #59612 / commit 8260d62362: Keep original invoice's advances out of the return.
            invoice.TotalAdvance = 0;
        }

        Guid? returnAgainstPriceListId = null;
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            var originalInvoice = await _repository.FindAsync(invoice.ReturnAgainstId.Value);
            // Per ERPNext PR #59860 / commit bdab118b3a: require returned voucher's party to match before allowing its price list
            if (originalInvoice != null && originalInvoice.SupplierId == invoice.SupplierId)
            {
                returnAgainstPriceListId = originalInvoice.PriceListId;
            }
        }

        var transactionValidation = LazyServiceProvider.LazyGetRequiredService<TransactionValidationService>();
        await transactionValidation.ValidatePriceListAsync(invoice.PriceListId, invoice.IsReturn, returnAgainstPriceListId);
        invoice.EInvoiceDocType = input.EInvoiceDocType;
        invoice.IsSubmitToLhdn = input.IsSubmitToLhdn;

        invoice.ValidateDebitNote();

        if (!invoice.EInvoiceDocType.HasValue)
        {
            invoice.EInvoiceDocType = invoice.IsDebitNote
                ? EInvoiceDocumentType.SelfBilledDebitNote
                : (invoice.IsReturn && invoice.IsReturnRefund)
                    ? EInvoiceDocumentType.SelfBilledRefundNote
                    : invoice.IsReturn
                        ? EInvoiceDocumentType.SelfBilledCreditNote
                        : EInvoiceDocumentType.SelfBilledInvoice;
        }

        invoice.ValidateEInvoiceDocumentType();

        invoice.UpdateStock = input.UpdateStock;
        // Skip stock update for items already received via Purchase Receipt to prevent double receipt (mirror PR #60230)
        if (input.Items.Any(i => i.PurchaseReceiptItemId.HasValue))
        {
            invoice.UpdateStock = false;
        }
        invoice.WarehouseId = input.WarehouseId;
        invoice.RejectedWarehouseId = input.RejectedWarehouseId;
        invoice.ProjectId = input.ProjectId;
        if (!input.CostCenterId.HasValue && input.ProjectId.HasValue)
        {
            var projectRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Projects.Entities.Project, Guid>>();
            var project = await projectRepo.FindAsync(input.ProjectId.Value);
            invoice.CostCenterId = project?.CostCenterId ?? input.CostCenterId;
        }
        else
        {
            invoice.CostCenterId = input.CostCenterId;
        }

        // Duplicate supplier invoice detection (early — block before DB insert)
        if (!invoice.IsReturn && !string.IsNullOrWhiteSpace(input.SupplierInvoiceNumber))
        {
            var piMgr = LazyServiceProvider
                .LazyGetRequiredService<MyERP.Purchasing.DomainServices.PurchaseInvoiceManager>();
            await piMgr.ValidateNoDuplicateSupplierInvoiceAsync(
                input.SupplierId, input.CompanyId, input.SupplierInvoiceNumber);
        }

        // Set party account (credit_to):
        // Returns & Debit Notes: inherit from original invoice (ensures account match validation works)
        // Normal: supplier's own payable account, else company default
        var companyForAcct = await _companyRepository.GetAsync(input.CompanyId);
        if ((input.IsReturn || input.IsDebitNote) && input.ReturnAgainstId.HasValue)
        {
            var originalInvoice = await _repository.GetAsync(input.ReturnAgainstId.Value);

            // Validate supplier and company match original document (ERPNext PR #48588 / commit e073075834)
            if (originalInvoice.SupplierId != input.SupplierId || originalInvoice.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ReturnPartyMismatch)
                    .WithData("documentType", input.IsDebitNote ? "Debit Note" : "Purchase Invoice")
                    .WithData("returnSupplier", input.SupplierId)
                    .WithData("originalSupplier", originalInvoice.SupplierId);
            }

            invoice.CreditToAccountId = originalInvoice.CreditToAccountId;
        }
        else
        {
            invoice.CreditToAccountId = await LazyServiceProvider.LazyGetRequiredService<PartyAccountResolver>()
                .ResolvePayableAsync(companyForAcct, input.SupplierId, invoice.CurrencyCode) ?? Guid.Empty;
        }

        // Auto-resolve exchange rate for multi-currency invoices (mirrors SalesInvoiceAppService)
        if (!string.IsNullOrEmpty(input.CurrencyCode) && input.CurrencyCode != companyForAcct.CurrencyCode)
        {
            var exchangeService = LazyServiceProvider.LazyGetRequiredService<CurrencyExchangeService>();
            invoice.ExchangeRate = await exchangeService.GetExchangeRateAsync(
                input.CurrencyCode, companyForAcct.CurrencyCode, input.IssueDate);

            var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<AccountsSettings, Guid>>();
            var settings = (await settingsRepo.GetQueryableAsync()).FirstOrDefault();
            if (settings != null && !settings.AllowStaleExchangeRates)
            {
                var (isStale, rateDate, daysSinceRate) = await exchangeService.CheckStaleRateAsync(
                    input.CurrencyCode, companyForAcct.CurrencyCode, settings.StaleDays);
                if (isStale)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.StaleExchangeRate)
                        .WithData("fromCurrency", input.CurrencyCode)
                        .WithData("toCurrency", companyForAcct.CurrencyCode)
                        .WithData("daysSinceRate", daysSinceRate == int.MaxValue ? "no rate on record" : daysSinceRate.ToString())
                        .WithData("rateDate", rateDate?.ToString("yyyy-MM-dd") ?? "never");
                }
            }
        }

        invoice.UseTransactionDateExchangeRate = input.UseTransactionDateExchangeRate;

        // Opening invoices & returns: clear payment terms (gotcha #380)
        if (invoice.IsOpening || invoice.IsReturn)
        {
            invoice.PaymentTermsTemplateId = null;
        }

        // Payment terms resolution: explicit → supplier default → null (skip for opening & returns)
        if (!invoice.IsOpening && !invoice.IsReturn && input.PaymentTermsTemplateId.HasValue)
        {
            invoice.PaymentTermsTemplateId = input.PaymentTermsTemplateId;
        }
        else if (!invoice.IsOpening && !invoice.IsReturn)
        {
            var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>();
            var supplier = await supplierRepo.FindAsync(input.SupplierId);
            if (supplier?.DefaultPaymentTermsTemplateId.HasValue == true)
            {
                invoice.PaymentTermsTemplateId = supplier.DefaultPaymentTermsTemplateId;
            }
        }

        invoice.Notes = input.Notes;
        var termsResolution = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.TermsResolutionService>();
        var (buyingTermsId, buyingTerms) = await termsResolution.ResolveBuyingTermsAsync(
            invoice.Status, invoice.CompanyId, input.TermsAndConditionsId, input.Terms);
        invoice.TermsAndConditionsId = buyingTermsId;
        invoice.Terms = buyingTerms;

        // Auto-fill billing address from supplier
        var partyDefaults = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyDefaultsService>();
        var billingAddr = await partyDefaults.GetPrimaryAddressAsync("Supplier", input.SupplierId);
        if (billingAddr != null) invoice.BillingAddressId = billingAddr.Id;

        // Per gotcha #1238 / #1508: PI issue date cannot be before linked PO date
        var poItemIds = input.Items
            .Where(i => i.PurchaseOrderItemId.HasValue)
            .Select(i => i.PurchaseOrderItemId!.Value)
            .Distinct()
            .ToList();

        if (poItemIds.Count > 0)
        {
            var poQuery = await _purchaseOrderRepository.GetQueryableAsync();
            var linkedPos = poQuery
                .Where(po => po.Items.Any(item => poItemIds.Contains(item.Id)))
                .Select(po => new { po.OrderNumber, po.OrderDate })
                .ToList();

            foreach (var po in linkedPos)
            {
                if (input.IssueDate.Date < po.OrderDate.Date)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Issue Date cannot be before Purchase Order {po.OrderNumber} date ({po.OrderDate:yyyy-MM-dd}).");
                }
            }
        }

        PurchaseInvoice? returnAgainstPi = null;
        if ((invoice.IsReturn || invoice.IsDebitNote) && invoice.ReturnAgainstId.HasValue)
        {
            returnAgainstPi = await _repository.FindAsync(invoice.ReturnAgainstId.Value);
        }

        foreach (var item in input.Items)
        {
            // Row tax arrives as a magnitude; a return gives tax back.
            var rowTax = invoice.IsReturn ? -Math.Abs(item.TaxAmount) : item.TaxAmount;
            invoice.AddItem(
                item.ItemId, item.Description, item.Quantity, item.UnitPrice, rowTax, item.Uom,
                item.WarehouseId, item.ReceivedQty, item.RejectedQty, item.RejectedWarehouseId);
            var added = invoice.Items.Last();
            added.FromWarehouseId = item.FromWarehouseId;
            added.PurchaseOrderItemId = item.PurchaseOrderItemId;
            added.PurchaseReceiptItemId = item.PurchaseReceiptItemId;
            added.MaterialRequestItemId = item.MaterialRequestItemId;
            added.SalesInvoiceItemId = item.SalesInvoiceItemId;
            added.DeliveredBySupplier = item.DeliveredBySupplier;
            added.BatchId = item.BatchId;
            added.SerialAndBatchBundleId = item.SerialAndBatchBundleId;
            added.ClassificationCode = EInvoice.LhdnClassificationCodes.NormalizeAndValidate(item.ClassificationCode);
            if (item.ConversionFactor.HasValue && item.ConversionFactor.Value > 0)
            {
                added.ConversionFactor = item.ConversionFactor.Value;
            }

            if (returnAgainstPi != null)
            {
                var origItem = invoice.IsReturn
                    ? DomainServices.PurchaseInvoiceReceiptManager.ResolveReturnedInvoiceRow(
                        returnAgainstPi, item.ItemId, item.PurchaseInvoiceItemId, item.PurchaseReceiptItemId)
                    : null;
                added.PurchaseInvoiceItemId = origItem?.Id;
                origItem ??= returnAgainstPi.Items.FirstOrDefault(oi => oi.ItemId == item.ItemId);
                if (origItem != null)
                {
                    if (!added.PurchaseOrderItemId.HasValue)
                        added.PurchaseOrderItemId = origItem.PurchaseOrderItemId;
                    if (!added.PurchaseReceiptItemId.HasValue)
                        added.PurchaseReceiptItemId = origItem.PurchaseReceiptItemId;
                    if (!added.MaterialRequestItemId.HasValue)
                        added.MaterialRequestItemId = origItem.MaterialRequestItemId;
                    if (!added.SalesInvoiceItemId.HasValue)
                        added.SalesInvoiceItemId = origItem.SalesInvoiceItemId;
                    if (!item.ConversionFactor.HasValue && origItem.ConversionFactor > 0)
                        added.ConversionFactor = origItem.ConversionFactor;
                    added.ClassificationCode ??= origItem.ClassificationCode;
                    added.TaxCategoryId ??= origItem.TaxCategoryId;
                }
            }

            if (item.EnableDeferredExpense)
            {
                added.EnableDeferredExpense = true;
                added.DeferredExpenseAccountId = item.DeferredExpenseAccountId;
                added.ServiceStartDate = item.ServiceStartDate;
                added.ServiceEndDate = item.ServiceEndDate;
                added.ServiceStopDate = item.ServiceStopDate;
            }
        }

        // Per ERPNext PR #68338 (commit 3496853eae): clear stale ReceivedQty/RejectedQty when UpdateStock is off
        invoice.ResetReceiptQty();

        if (!invoice.IsReturn)
            invoice.SetDocumentDiscount(input.AdditionalDiscountPercentage, input.DiscountAmount, input.ApplyDiscountOn);
        else if (returnAgainstPi != null)
            invoice.InheritDocumentDiscount(returnAgainstPi);

        await PopulateMissingItemClassificationCodesAsync(invoice);

        // Resolve UOM conversion factors for direct PI creation (when UpdateStock=true, stock needs StockQty)
        var uomSvc = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.UomConversionService>();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        foreach (var piItem in invoice.Items)
        {
            var itemEntity = await itemRepo.FindAsync(piItem.ItemId);
            if (itemEntity != null)
            {
                piItem.StockUom = itemEntity.Uom ?? "Unit";
                piItem.TaxCategoryId ??= itemEntity.TaxCategoryId;
                if (!string.IsNullOrEmpty(piItem.Uom) && piItem.Uom != piItem.StockUom)
                {
                    piItem.ConversionFactor = await uomSvc.GetConversionFactorAsync(
                        piItem.ItemId, piItem.Uom, piItem.StockUom);
                }
            }
        }

        var allowMultiple = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.AllowMultipleItems);
        var piManagerCreate = LazyServiceProvider.LazyGetRequiredService<MyERP.Purchasing.DomainServices.PurchaseInvoiceManager>();
        piManagerCreate.ValidateDuplicateItems(invoice, allowMultiple);

        await ValidateSerialAndBatchBundlesAsync(invoice);

        await _repository.InsertAsync(invoice, autoSave: true);

        // Auto-generate payment schedule from Payment Terms Template or resolve DueDate (ERPNext PR #49232 / commit 77478303fe)
        var termsTemplateId = input.PaymentTermsTemplateId;
        if (!termsTemplateId.HasValue && !invoice.DueDate.HasValue)
        {
            var supplier = await _supplierRepository.FindAsync(invoice.SupplierId);
            termsTemplateId = supplier?.DefaultPaymentTermsTemplateId;
        }

        if (termsTemplateId.HasValue && !input.DueDate.HasValue && !invoice.IsOpening)
        {
            var templateRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Accounting.Entities.PaymentTermsTemplate, Guid>>();
            var template = await templateRepo.FindAsync(termsTemplateId.Value);
            if (template != null)
            {
                var schedule = template.GenerateSchedule(invoice.IssueDate, invoice.GrandTotal);

                var scheduleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Accounting.Entities.PaymentScheduleEntry, Guid>>();
                foreach (var entry in schedule)
                {
                    var basePaymentAmount = Math.Round(entry.PaymentAmount * invoice.ExchangeRate, 2);
                    await scheduleRepo.InsertAsync(new MyERP.Accounting.Entities.PaymentScheduleEntry(
                        GuidGenerator.Create(), "PurchaseInvoice", invoice.Id,
                        entry.DueDate, entry.InvoicePortion, entry.PaymentAmount)
                    {
                        BasePaymentAmount = basePaymentAmount,
                    });
                }

                // Set due date to the last scheduled due date
                if (schedule.Any())
                {
                    invoice.DueDate = schedule.Max(s => s.DueDate);
                    await _repository.UpdateAsync(invoice);
                }
            }
        }

        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);
    }

    [Authorize(MyERPPermissions.PurchaseInvoices.Edit)]
    public async Task<PurchaseInvoiceDto> UpdateAsync(Guid id, CreatePurchaseInvoiceDto input)
    {
        var invoice = await _repository.GetAsync(id);
        if (invoice.Status != Core.DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft purchase invoices can be edited");

        var updateItemIds = input.Items.Select(i => i.ItemId).ToArray();
        var updateWarehouseIds = input.Items
            .SelectMany(i => new[] { i.WarehouseId, i.RejectedWarehouseId, i.FromWarehouseId })
            .Where(w => w.HasValue)
            .Select(w => w!.Value)
            .ToList();
        if (input.WarehouseId.HasValue) updateWarehouseIds.Add(input.WarehouseId.Value);
        if (input.RejectedWarehouseId.HasValue) updateWarehouseIds.Add(input.RejectedWarehouseId.Value);
        updateWarehouseIds = updateWarehouseIds.Distinct().ToList();

        if (updateWarehouseIds.Count > 0)
        {
            var whRepo = LazyServiceProvider.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var warehouses = await whRepo.GetListAsync(w => updateWarehouseIds.Contains(w.Id));
                if (warehouses != null)
                {
                    var mismatch = warehouses.FirstOrDefault(w => w.CompanyId != invoice.CompanyId);
                    if (mismatch != null)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("warehouseCompany", mismatch.CompanyId)
                            .WithData("invoiceCompany", invoice.CompanyId);
                    }
                    // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
                    var groupWarehouse = warehouses.FirstOrDefault(w => w.IsGroup);
                    if (groupWarehouse != null)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Group warehouse '{groupWarehouse.Name}' cannot be used in stock transactions.");
                    }
                }
            }
        }

        var updateCompanyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await updateCompanyRestriction.ValidateTransactionCompanyAsync(
            "PurchaseInvoice", invoice.CompanyId, updateItemIds,
            supplierIds: new[] { invoice.SupplierId },
            warehouseIds: updateWarehouseIds.Count > 0 ? updateWarehouseIds : null);

        var updateDeferredAcctIds = input.Items
            .Where(i => i.EnableDeferredExpense && i.DeferredExpenseAccountId.HasValue)
            .Select(i => i.DeferredExpenseAccountId!.Value)
            .Distinct()
            .ToList();
        if (updateDeferredAcctIds.Count > 0)
        {
            var acctRepo = LazyServiceProvider.LazyGetService<IRepository<Account, Guid>>();
            if (acctRepo != null)
            {
                var accounts = await acctRepo.GetListAsync(a => updateDeferredAcctIds.Contains(a.Id));
                var mismatch = accounts?.FirstOrDefault(a => a.CompanyId != invoice.CompanyId);
                if (mismatch != null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("accountCompany", mismatch.CompanyId)
                        .WithData("invoiceCompany", invoice.CompanyId);
                }
                var groupDeferred = accounts?.FirstOrDefault(a => a.IsGroup);
                if (groupDeferred != null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                        .WithData("accountCode", groupDeferred.AccountCode)
                        .WithData("accountName", groupDeferred.AccountName);
                }
            }
        }

        invoice.IssueDate = input.IssueDate;
        invoice.DueDate = input.DueDate;
        invoice.PriceListId = input.PriceListId;
        invoice.SupplierInvoiceNumber = input.SupplierInvoiceNumber;

        if (!string.IsNullOrWhiteSpace(input.SupplierTin))
        {
            invoice.SupplierTin = input.SupplierTin;
            var supplier = await _supplierRepository.FindAsync(invoice.SupplierId);
            if (supplier != null && string.IsNullOrWhiteSpace(supplier.Tin))
            {
                supplier.Tin = input.SupplierTin;
                await _supplierRepository.UpdateAsync(supplier);
            }
        }
        else
        {
            var supplier = await _supplierRepository.FindAsync(invoice.SupplierId);
            if (supplier != null && !string.IsNullOrWhiteSpace(supplier.Tin))
            {
                invoice.SupplierTin = supplier.Tin;
            }
        }

        var updateCompany = await _companyRepository.FindAsync(invoice.CompanyId);
        invoice.BuyerTin = updateCompany?.TaxId;

        invoice.Notes = input.Notes;
        if (!string.IsNullOrWhiteSpace(input.CurrencyCode))
            invoice.CurrencyCode = input.CurrencyCode;
        if (input.ExchangeRate > 0)
            invoice.ExchangeRate = input.ExchangeRate;
        invoice.UseTransactionDateExchangeRate = input.UseTransactionDateExchangeRate;

        if (invoice.UseTransactionDateExchangeRate && invoice.Items.Any(i => i.PurchaseOrderItemId.HasValue && !i.PurchaseReceiptItemId.HasValue))
        {
            if (updateCompany != null && !string.Equals(invoice.CurrencyCode, updateCompany.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                var exchangeService = LazyServiceProvider.LazyGetService<Accounting.DomainServices.CurrencyExchangeService>();
                if (exchangeService != null)
                {
                    invoice.ExchangeRate = await exchangeService.GetExchangeRateAsync(invoice.CurrencyCode, updateCompany.CurrencyCode, invoice.IssueDate);
                }
            }
        }

        invoice.IsSubcontracted = input.IsSubcontracted;
        invoice.IsReturn = input.IsReturn;
        invoice.IsDebitNote = input.IsDebitNote;
        invoice.IsReturnRefund = input.IsReturnRefund;
        invoice.UpdateBilledAmountInPurchaseOrder = input.UpdateBilledAmountInPurchaseOrder;
        invoice.ReturnAgainstId = input.ReturnAgainstId;
        invoice.OriginalInvoiceNumber = input.OriginalInvoiceNumber;
        invoice.OriginalInvoiceUuid = input.OriginalInvoiceUuid;
        invoice.EInvoiceDocType = input.EInvoiceDocType;
        invoice.IsSubmitToLhdn = input.IsSubmitToLhdn;

        Guid? updateReturnAgainstPriceListId = null;
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            var originalInvoice = await _repository.FindAsync(invoice.ReturnAgainstId.Value);
            // Per ERPNext PR #59860 / commit bdab118b3a: require returned voucher's party to match before allowing its price list
            if (originalInvoice != null && originalInvoice.SupplierId == invoice.SupplierId)
            {
                updateReturnAgainstPriceListId = originalInvoice.PriceListId;
            }
        }

        var updateValidation = LazyServiceProvider.LazyGetRequiredService<TransactionValidationService>();
        await updateValidation.ValidatePriceListAsync(invoice.PriceListId, invoice.IsReturn, updateReturnAgainstPriceListId);

        invoice.ValidateDebitNote();

        if (!invoice.EInvoiceDocType.HasValue)
        {
            invoice.EInvoiceDocType = invoice.IsDebitNote
                ? EInvoiceDocumentType.SelfBilledDebitNote
                : (invoice.IsReturn && invoice.IsReturnRefund)
                    ? EInvoiceDocumentType.SelfBilledRefundNote
                    : invoice.IsReturn
                        ? EInvoiceDocumentType.SelfBilledCreditNote
                        : EInvoiceDocumentType.SelfBilledInvoice;
        }

        invoice.ValidateEInvoiceDocumentType();

        // Auto-resolve DueDate from Payment Terms Template or supplier default if not explicitly provided (ERPNext PR #49232 / commit 77478303fe)
        if (!invoice.DueDate.HasValue && !invoice.IsOpening)
        {
            var termsTemplateId = input.PaymentTermsTemplateId;
            if (!termsTemplateId.HasValue)
            {
                var supplier = await _supplierRepository.FindAsync(invoice.SupplierId);
                termsTemplateId = supplier?.DefaultPaymentTermsTemplateId;
            }

            if (termsTemplateId.HasValue)
            {
                var templateRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Accounting.Entities.PaymentTermsTemplate, Guid>>();
                var template = await templateRepo.FindAsync(termsTemplateId.Value);
                if (template != null)
                {
                    var schedule = template.GenerateSchedule(invoice.IssueDate, invoice.GrandTotal);
                    if (schedule.Any())
                    {
                        invoice.DueDate = schedule.Max(s => s.DueDate);
                    }
                }
            }
        }

        var updateTermsResolution = LazyServiceProvider.LazyGetService<MyERP.Core.DomainServices.TermsResolutionService>();
        if (updateTermsResolution != null)
        {
            var effectiveTermsInput = MyERP.Core.DomainServices.TermsResolutionService.ClearStaleTerms(
                invoice.TermsAndConditionsId, invoice.Terms, input.TermsAndConditionsId, input.Terms);
            var (updBuyingTermsId, updBuyingTerms) = await updateTermsResolution.ResolveBuyingTermsAsync(
                invoice.Status, invoice.CompanyId, input.TermsAndConditionsId, effectiveTermsInput);
            invoice.TermsAndConditionsId = updBuyingTermsId;
            invoice.Terms = updBuyingTerms;
        }
        else if (input.TermsAndConditionsId.HasValue || !string.IsNullOrWhiteSpace(input.Terms))
        {
            invoice.TermsAndConditionsId = input.TermsAndConditionsId;
            invoice.Terms = input.Terms;
        }

        invoice.UpdateStock = input.UpdateStock;
        if (input.Items.Any(i => i.PurchaseReceiptItemId.HasValue))
        {
            invoice.UpdateStock = false;
        }

        var previousHeaderWarehouseId = invoice.WarehouseId;
        var previousHeaderRejectedWarehouseId = invoice.RejectedWarehouseId;
        invoice.WarehouseId = input.WarehouseId;
        invoice.RejectedWarehouseId = input.RejectedWarehouseId;

        // Per ERPNext commits 233b253cd2 / b57075e952: propagate changed header warehouse to rows unless a row changed its own warehouse
        var propagateHeaderWarehouseToRows = input.WarehouseId.HasValue
            && input.WarehouseId != previousHeaderWarehouseId
            && input.Items.All(i => !i.WarehouseId.HasValue || i.WarehouseId == previousHeaderWarehouseId);
        var propagateHeaderRejectedWarehouseToRows = input.RejectedWarehouseId.HasValue
            && input.RejectedWarehouseId != previousHeaderRejectedWarehouseId
            && input.Items.All(i => !i.RejectedWarehouseId.HasValue || i.RejectedWarehouseId == previousHeaderRejectedWarehouseId);

        var updateReturnAgainstPi = invoice.IsReturn && invoice.ReturnAgainstId.HasValue
            ? await _repository.FindAsync(invoice.ReturnAgainstId.Value)
            : null;

        invoice.ClearItems();
        foreach (var item in input.Items)
        {
            var effectiveRowWarehouseId = propagateHeaderWarehouseToRows
                ? input.WarehouseId
                : (item.WarehouseId ?? input.WarehouseId);
            var effectiveRowRejectedWarehouseId = propagateHeaderRejectedWarehouseToRows
                ? input.RejectedWarehouseId
                : (item.RejectedWarehouseId ?? input.RejectedWarehouseId);

            // Row tax arrives as a magnitude; a return gives tax back.
            var rowTax = invoice.IsReturn ? -Math.Abs(item.TaxAmount) : item.TaxAmount;
            invoice.AddItem(
                item.ItemId, item.Description, item.Quantity, item.UnitPrice, rowTax, item.Uom,
                effectiveRowWarehouseId, item.ReceivedQty, item.RejectedQty, effectiveRowRejectedWarehouseId);
            var added = invoice.Items.Last();
            added.FromWarehouseId = item.FromWarehouseId;
            added.PurchaseOrderItemId = item.PurchaseOrderItemId;
            added.PurchaseReceiptItemId = item.PurchaseReceiptItemId;
            if (updateReturnAgainstPi != null)
                added.PurchaseInvoiceItemId = DomainServices.PurchaseInvoiceReceiptManager.ResolveReturnedInvoiceRow(
                    updateReturnAgainstPi, item.ItemId, item.PurchaseInvoiceItemId, item.PurchaseReceiptItemId)?.Id;
            added.MaterialRequestItemId = item.MaterialRequestItemId;
            added.SalesInvoiceItemId = item.SalesInvoiceItemId;
            added.DeliveredBySupplier = item.DeliveredBySupplier;
            added.BatchId = item.BatchId;
            added.SerialAndBatchBundleId = item.SerialAndBatchBundleId;
            added.ClassificationCode = EInvoice.LhdnClassificationCodes.NormalizeAndValidate(item.ClassificationCode);

            if (item.EnableDeferredExpense)
            {
                added.EnableDeferredExpense = true;
                added.DeferredExpenseAccountId = item.DeferredExpenseAccountId;
                added.ServiceStartDate = item.ServiceStartDate;
                added.ServiceEndDate = item.ServiceEndDate;
                added.ServiceStopDate = item.ServiceStopDate;
            }
        }

        // Per ERPNext PR #68338 (commit 3496853eae): clear stale ReceivedQty/RejectedQty when UpdateStock is turned off
        invoice.ResetReceiptQty();

        if (!invoice.IsReturn)
        {
            invoice.SetDocumentDiscount(input.AdditionalDiscountPercentage, input.DiscountAmount, input.ApplyDiscountOn);
        }
        else if (updateReturnAgainstPi != null)
        {
            invoice.InheritDocumentDiscount(updateReturnAgainstPi);
        }

        await PopulateMissingItemClassificationCodesAsync(invoice);

        var allowMultipleUpdate = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.AllowMultipleItems);
        var piManagerUpdate = LazyServiceProvider.LazyGetRequiredService<MyERP.Purchasing.DomainServices.PurchaseInvoiceManager>();
        piManagerUpdate.ValidateDuplicateItems(invoice, allowMultipleUpdate);

        await ValidateSerialAndBatchBundlesAsync(invoice);

        await _repository.UpdateAsync(invoice, autoSave: true);
        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);
    }

    private async Task ValidateSerialAndBatchBundlesAsync(PurchaseInvoice invoice)
    {
        var sabbValidator = LazyServiceProvider?.LazyGetService<Inventory.DomainServices.SerialBatchBundleValidationService>();
        if (sabbValidator == null)
        {
            return;
        }

        await sabbValidator.ValidateBundleCompanyAsync(
            invoice.CompanyId,
            invoice.Items.Select(i => i.SerialAndBatchBundleId),
            expectedVoucherType: "PurchaseInvoice",
            expectedVoucherId: invoice.Id);
    }

    [Authorize(MyERPPermissions.PurchaseInvoices.Submit)]
    public async Task<PurchaseInvoiceDto> SubmitAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);

        await ValidateSerialAndBatchBundlesAsync(invoice);

        // Authorization control: high-value transaction approval check
        var authControl = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.AuthorizationControlService>();
        var userRoles = (CurrentUser.Roles ?? Array.Empty<string>()).ToArray();
        await authControl.ValidateApprovingAuthorityAsync(
            "PurchaseInvoice", invoice.CompanyId,
            CurrentUser.Id ?? Guid.Empty, userRoles, invoice.GrandTotal);

        // Buying controller validations via domain manager
        var piManager = LazyServiceProvider
            .LazyGetRequiredService<MyERP.Purchasing.DomainServices.PurchaseInvoiceManager>();

        var allowMultipleSubmit = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.AllowMultipleItems);
        piManager.ValidateDuplicateItems(invoice, allowMultipleSubmit);

        // Duplicate supplier invoice detection (FY-scoped per ERPNext)
        if (!invoice.IsReturn)
        {
            await piManager.ValidateNoDuplicateSupplierInvoiceAsync(
                invoice.SupplierId, invoice.CompanyId, invoice.SupplierInvoiceNumber, invoice.Id);
        }

        // Linked PO status validation (allows returns against closed PO, blocks cancelled; blocks closed items)
        await piManager.ValidatePurchaseOrderStatusAsync(invoice);

        // Linked PR status validation (blocks submitting against closed PR items)
        await piManager.ValidateLinkedPurchaseReceiptsAsync(invoice);

        // Temporal ordering: PI date must not precede linked PO dates
        await piManager.ValidatePostingDateWithPOAsync(invoice);

        // Asset return blocking (submitted assets on original doc)
        var assetRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<MyERP.Assets.Entities.Asset, Guid>>();
        await piManager.ValidateAssetReturnAsync(invoice, assetRepo);

        // Return (Debit Note) validation — delegates to domain service (single source of truth)
        if (invoice.IsReturn)
        {
            await piManager.ValidateReturnAsync(invoice);
            // Block zero-qty items on stock-affecting returns (corrupts FIFO queue)
            MyERP.Purchasing.DomainServices.PurchaseInvoiceManager.ValidateReturnWithStockNoZeroQty(invoice);
        }

        // Supplier hold check — block PI if supplier is on hold for Invoices or All (skip for returns)
        if (!invoice.IsReturn)
        {
            var supplier = await _supplierRepository.GetAsync(invoice.SupplierId);
            if (supplier.HoldType == SupplierHoldType.All || supplier.HoldType == SupplierHoldType.Invoices)
            {
                throw new Volo.Abp.BusinessException("MyERP:04004")
                    .WithData("supplierName", supplier.Name)
                    .WithData("holdType", supplier.HoldType.ToString());
            }
        }

        // Determine whether rejected material is billed on this invoice (PR #59258 / commit 16b1be814c)
        var setValuationForRejected = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.SetValuationRateForRejectedMaterials);
        var billForRejectedQty = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.BillForRejectedQty);
        var submitSupplier = await _supplierRepository.FindAsync(invoice.SupplierId);
        var isInternalTransfer = submitSupplier?.RepresentsCompanyId == invoice.CompanyId || invoice.Items.Any(i => i.FromWarehouseId.HasValue);
        if (submitSupplier?.RepresentsCompanyId == invoice.CompanyId)
        {
            var transferCompany = await _companyRepository.FindAsync(invoice.CompanyId);
            var hasProductBundle = false;
            var bundleRepo = LazyServiceProvider.LazyGetService<IRepository<Sales.Entities.ProductBundle, Guid>>();
            if (bundleRepo != null && invoice.Items.Count > 0)
            {
                var itemIds = invoice.Items.Select(i => i.ItemId).Distinct().ToList();
                var bundleQuery = await bundleRepo.GetQueryableAsync();
                if (bundleQuery != null)
                {
                    hasProductBundle = bundleQuery.Any(b => itemIds.Contains(b.ItemId) && b.IsActive && !b.IsDisabled);
                }
            }
            Core.DomainServices.InterCompanyTransactionService.ValidateInternalTransferGuards(
                invoice.CurrencyCode,
                transferCompany?.CurrencyCode,
                hasProductBundle);
        }
        var billsRejectedQuantity = invoice.UpdateStock && !isInternalTransfer && setValuationForRejected && billForRejectedQty;
        invoice.BillsRejectedQuantity = billsRejectedQuantity;
        foreach (var item in invoice.Items)
        {
            item.BillsRejectedQuantity = billsRejectedQuantity;
        }

        // Server-side tax recalculation (delegated to domain service)
        // Per ERPNext PR #58483 (commit e08a166281): skip tax addition for opening invoices
        // as outstanding amount is entered inclusive of tax.
        if (!invoice.IsOpening)
        {
            PurchaseInvoice? returnAgainstForTax = null;
            if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
            {
                returnAgainstForTax = await _repository.FindAsync(invoice.ReturnAgainstId.Value, includeDetails: true);
                if (returnAgainstForTax != null)
                {
                    var taxQuery = await _taxRowRepository.GetQueryableAsync();
                    var returnTaxRows = taxQuery
                        .Where(t => t.ParentType == "PurchaseInvoice" && t.ParentId == invoice.Id)
                        .OrderBy(t => t.RowIndex)
                        .ToList();
                    var origTaxRows = taxQuery
                        .Where(t => t.ParentType == "PurchaseInvoice" && t.ParentId == returnAgainstForTax.Id)
                        .OrderBy(t => t.RowIndex)
                        .ToList();

                    if (returnTaxRows.Count > 0 && origTaxRows.Count > 0)
                    {
                        var returnValItems = invoice.Items.Select(ret =>
                        {
                            var origRow = returnAgainstForTax.Items.FirstOrDefault(o => o.ItemId == ret.ItemId);
                            return new ReturnValuationChargeItem
                            {
                                OriginalDetailId = origRow?.Id,
                                Qty = ret.Quantity,
                                RejectedQty = ret.RejectedQty,
                                ConversionFactor = ret.ConversionFactor,
                                ReturnQtyFromRejectedWarehouse = ret.Quantity == 0m && ret.RejectedQty != 0m,
                            };
                        }).ToList();

                        var origValItems = returnAgainstForTax.Items.Select(o =>
                        {
                            var factor = o.ConversionFactor > 0 ? o.ConversionFactor : 1m;
                            return new OriginalValuationChargeItem
                            {
                                DetailId = o.Id,
                                Qty = o.Quantity,
                                StockQty = o.StockQty > 0 ? o.StockQty : o.Quantity * factor,
                                ValuedStockQty = o.Quantity * factor + (billsRejectedQuantity ? o.RejectedQty * factor : 0m),
                                RejectedStockQty = o.RejectedQty * factor,
                                BaseNetAmount = o.LineTotal * (returnAgainstForTax.ExchangeRate > 0 ? returnAgainstForTax.ExchangeRate : 1m),
                            };
                        }).ToList();

                        TaxesAndTotalsService.CalculateReturnedActualValuationCharges(
                            returnTaxRows,
                            returnValItems,
                            origTaxRows,
                            origValItems,
                            invoice.ExchangeRate,
                            billsRejectedQuantity);

                        foreach (var scaledRow in TaxesAndTotalsService.GetActualValuationCharges(returnTaxRows))
                        {
                            await _taxRowRepository.UpdateAsync(scaledRow);
                        }
                    }
                }
            }

            var taxRecalcService = LazyServiceProvider.LazyGetRequiredService<TransactionTaxRecalculationService>();
            // Fill in whichever of percentage / amount is missing (ERPNext PR #47806)
            if (!invoice.IsReturn && (invoice.AdditionalDiscountPercentage != 0) != (invoice.DiscountAmount != 0))
                invoice.SetDocumentDiscount(invoice.AdditionalDiscountPercentage, invoice.DiscountAmount, invoice.ApplyDiscountOn);

            var totals = await taxRecalcService.RecalculateAsync(new TaxRecalculationInput
            {
                DocumentType = "PurchaseInvoice",
                DocumentId = invoice.Id,
                Items = invoice.Items.Select(i =>
                {
                    var origRow = returnAgainstForTax?.Items.FirstOrDefault(o => o.ItemId == i.ItemId);
                    var canChargeRejected = !isInternalTransfer && setValuationForRejected
                        && (returnAgainstForTax == null || (origRow != null && origRow.Quantity == 0m && origRow.TaxAmount != 0m));
                    return new TaxItemInput
                    {
                        ItemId = i.ItemId,
                        Quantity = i.BilledQuantity,
                        UnitPrice = i.UnitPrice,
                        TaxAmount = i.TaxAmount,
                        ConversionFactor = i.ConversionFactor,
                        RejectedQty = i.RejectedQty,
                        BillsRejectedQuantity = i.BillsRejectedQuantity,
                        AllowChargeOnRejectedQty = canChargeRejected,
                    };
                }).ToList(),
                ExchangeRate = invoice.ExchangeRate,
                DiscountAmount = invoice.DiscountAmount,
                IsDiscountOnGrandTotal = !Tax.DocumentDiscount.IsOnNetTotal(invoice.ApplyDiscountOn),
            });
            invoice.NetTotal = totals.NetTotal;
            invoice.BaseNetTotal = totals.BaseNetTotal;
            invoice.TaxAmount = totals.TaxAmount;
            invoice.GrandTotal = totals.GrandTotal;
            invoice.BaseTaxAmount = totals.BaseTaxAmount;
            invoice.BaseGrandTotal = totals.BaseGrandTotal;
        }

        // Validate payment schedule integrity before submit
        var scheduleValidator = LazyServiceProvider.LazyGetRequiredService<PaymentScheduleValidationService>();
        var scheduleQuery = await _paymentScheduleRepository.GetQueryableAsync();
        var scheduleEntries = scheduleQuery
            .Where(e => e.ParentType == "PurchaseInvoice" && e.ParentId == invoice.Id)
            .ToList();
        if (scheduleEntries.Count > 0)
        {
            var scheduleInputs = scheduleEntries.Select(e => new PaymentScheduleInput
            {
                DueDate = e.DueDate,
                InvoicePortion = e.InvoicePortion,
                PaymentAmount = e.PaymentAmount,
            }).ToList();
            var validation = scheduleValidator.Validate(scheduleInputs, invoice.GrandTotal, invoice.IssueDate);
            if (!validation.IsValid)
            {
                throw new BusinessException("MyERP:02004")
                    .WithData("errors", string.Join("; ", validation.Errors));
            }
        }

        // Tax Withholding — apply TDS if supplier has a tax withholding category
        if (!invoice.IsReturn)
        {
            var supplier = invoice.SupplierId != Guid.Empty
                ? await _supplierRepository.FindAsync(invoice.SupplierId)
                : null;
            if (!string.IsNullOrWhiteSpace(supplier?.TaxWithholdingCategory))
            {
                // Resolve fiscal year for cumulative threshold (date-only match so timestamped FY-end invoices aren't missed)
                var issueDay = invoice.IssueDate.Date;
                var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
                var fy = fyQuery
                    .Where(f => f.CompanyId == invoice.CompanyId)
                    .ToList()
                    .FirstOrDefault(f => f.StartDate.Date <= issueDay && f.EndDate.Date >= issueDay);

                if (fy != null)
                {
                    // Resolve the real category master by name — supplier.TaxWithholdingCategory
                    // is a free-text label matched against TaxWithholdingCategory.CategoryName.
                    var categoryRepo = LazyServiceProvider
                        .LazyGetRequiredService<IRepository<Tax.Entities.TaxWithholdingCategory, Guid>>();
                    var categoryWithDetails = await categoryRepo.WithDetailsAsync();
                    var category = categoryWithDetails
                        .FirstOrDefault(c => c.CategoryName == supplier.TaxWithholdingCategory)
                        ?? (await categoryRepo.GetQueryableAsync())
                            .FirstOrDefault(c => c.CategoryName == supplier.TaxWithholdingCategory);
                    if (category == null)
                        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.TaxWithholdingCategoryNotFound)
                            .WithData("category", supplier.TaxWithholdingCategory!);

                    var applicableRate = category.GetApplicableRate(invoice.IssueDate);

                    var cumulative = await _taxWithholdingService.GetCumulativeInvoicedAsync(
                        invoice.SupplierId, fy.StartDate, fy.EndDate);
                    var previouslyDeducted = await _taxWithholdingService.GetPreviouslyDeductedAsync(
                        invoice.SupplierId, fy.StartDate, fy.EndDate);
                    var historicalExists = await _taxWithholdingService.HasHistoricalWithholdingAsync(
                        invoice.SupplierId, supplier.TaxWithholdingCategory, fy.StartDate, fy.EndDate);

                    var singleThreshold = category.DisableTransactionThreshold ? 0m : (applicableRate.SingleThreshold ?? 0m);
                    var cumulativeThreshold = category.DisableCumulativeThreshold ? 0m : (applicableRate.CumulativeThreshold ?? 0m);

                    var ldc = await _taxWithholdingService.GetLdcDetailsAsync(
                        invoice.CompanyId, invoice.SupplierId, category.Id, invoice.IssueDate);

                    var result = _taxWithholdingService.CalculateWithholding(
                        currentInvoiceNetTotal: invoice.NetTotal,
                        cumulativeInvoicedInFY: cumulative,
                        standardRate: applicableRate.Rate,
                        singleThreshold: singleThreshold,
                        cumulativeThreshold: cumulativeThreshold,
                        taxOnExcessAmount: category.TaxOnExcessAmount,
                        previouslyDeductedTDS: previouslyDeducted,
                        ldc: ldc);

                    // "Once deducted, always deducted" — force threshold crossed on this invoice when historical exists.
                    // Because cumulativeInvoicedInFY is 0 (taxing this invoice only), previouslyDeductedTDS must also be 0
                    // so prior invoices' withheld tax does not wipe out TDS on the current invoice.
                    if (!result.ThresholdCrossed && historicalExists)
                    {
                        result = _taxWithholdingService.CalculateWithholding(
                            currentInvoiceNetTotal: invoice.NetTotal,
                            cumulativeInvoicedInFY: 0m,
                            standardRate: applicableRate.Rate,
                            singleThreshold: 0m,
                            cumulativeThreshold: 0m,
                            taxOnExcessAmount: false,
                            previouslyDeductedTDS: 0m,
                            ldc: ldc);
                    }

                    if (result.ThresholdCrossed && result.WithheldAmount > 0)
                    {
                        if (category.RoundOffTaxAmount)
                            result.WithheldAmount = Math.Round(result.WithheldAmount, 0);

                        // Real per-company withholding payable account, not a fallback.
                        var taxAccountId = category.GetCompanyAccount(invoice.CompanyId);
                        await _taxWithholdingService.CreateEntryAsync(
                            invoice.CompanyId, invoice.SupplierId,
                            "PurchaseInvoice", invoice.Id, taxAccountId,
                            result, invoice.IssueDate, supplier.TaxWithholdingCategory,
                            invoice.TenantId);
                    }
                }
            }
        }

        // Mandatory PO/PR linkage (Buying Settings: "Is PO/PR required for Purchase Invoice?")
        // The Buying Settings switch enforces; the supplier flags exempt (ERPNext po_required/pr_required).
        var requirementSupplier = await _supplierRepository.FindAsync(invoice.SupplierId);
        var poRequired = !(requirementSupplier?.AllowPurchaseInvoiceWithoutPurchaseOrder ?? false)
            && await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.PoRequired);
        var prRequired = !(requirementSupplier?.AllowPurchaseInvoiceWithoutPurchaseReceipt ?? false)
            && await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.PrRequired);
        MyERP.Purchasing.DomainServices.PurchaseInvoiceManager.ValidatePoRequired(invoice, poRequired);

        if (prRequired && !invoice.IsReturn)
        {
            var invoiceItemIds = invoice.Items.Select(i => i.ItemId).Distinct().ToList();
            var stockItemIds = (await _itemRepository.GetListAsync(i => invoiceItemIds.Contains(i.Id) && i.MaintainStock))
                .Select(i => i.Id).ToHashSet();
            MyERP.Purchasing.DomainServices.PurchaseInvoiceManager.ValidatePrRequiredLinkage(
                invoice, prRequired, itemId => stockItemIds.Contains(itemId));
        }

        // 3-Way Matching: block billing more than received (PO↔PR↔PI fraud prevention)
        if (!invoice.IsReturn)
        {
            var poItemIds = invoice.Items
                .Where(i => i.PurchaseOrderItemId.HasValue)
                .Select(i => i.PurchaseOrderItemId!.Value)
                .Distinct()
                .ToList();

            var receivedQtyMap = new Dictionary<Guid, decimal>();
            var alreadyBilledQtyMap = new Dictionary<Guid, decimal>();

            if (poItemIds.Count > 0)
            {
                // Count ONLY Submitted Purchase Receipts (never Draft or Cancelled PRs)
                var prItemRepo = LazyServiceProvider
                    .LazyGetRequiredService<IRepository<PurchaseReceiptItem, Guid>>();
                var prRepo = LazyServiceProvider
                    .LazyGetService<IRepository<PurchaseReceipt, Guid>>();
                var prItemQueryable = await prItemRepo.GetQueryableAsync();

                if (prRepo != null)
                {
                    var prQueryable = await prRepo.GetQueryableAsync();
                    receivedQtyMap = (from pri in prItemQueryable
                                      join pr in prQueryable on pri.PurchaseReceiptId equals pr.Id
                                      where pr.Status == Core.DocumentStatus.Submitted
                                            && pri.PurchaseOrderItemId.HasValue
                                            && poItemIds.Contains(pri.PurchaseOrderItemId.Value)
                                      group pri by pri.PurchaseOrderItemId!.Value into g
                                      select new { PoItemId = g.Key, Qty = g.Sum(x => x.Quantity) })
                        .ToDictionary(x => x.PoItemId, x => x.Qty);
                }
                else
                {
                    receivedQtyMap = prItemQueryable
                        .Where(pri => pri.PurchaseOrderItemId.HasValue && poItemIds.Contains(pri.PurchaseOrderItemId.Value))
                        .GroupBy(pri => pri.PurchaseOrderItemId!.Value)
                        .ToDictionary(g => g.Key, g => g.Sum(pri => pri.Quantity));
                }

                // Subtract quantities already billed by other non-cancelled, non-draft, non-return PIs
                var piQueryable = await _repository.GetQueryableAsync();
                var priorPis = piQueryable
                    .Where(pi => pi.Id != invoice.Id
                        && !pi.IsReturn
                        && pi.Status != Core.DocumentStatus.Draft
                        && pi.Status != Core.DocumentStatus.Cancelled
                        && pi.Items.Any(i => i.PurchaseOrderItemId.HasValue && poItemIds.Contains(i.PurchaseOrderItemId.Value)))
                    .ToList();

                foreach (var priorPi in priorPis)
                {
                    foreach (var priorItem in priorPi.Items)
                    {
                        if (priorItem.PurchaseOrderItemId.HasValue && poItemIds.Contains(priorItem.PurchaseOrderItemId.Value))
                        {
                            alreadyBilledQtyMap[priorItem.PurchaseOrderItemId.Value] =
                                alreadyBilledQtyMap.GetValueOrDefault(priorItem.PurchaseOrderItemId.Value, 0m) + priorItem.Quantity;
                        }
                    }
                }
            }

            Func<Guid, decimal> getReceivedQty = (poItemId) =>
                receivedQtyMap.TryGetValue(poItemId, out var qty) ? qty : 0m;
            Func<Guid, decimal> getAlreadyBilledQty = (poItemId) =>
                alreadyBilledQtyMap.TryGetValue(poItemId, out var qty) ? qty : 0m;

            MyERP.Purchasing.DomainServices.PurchaseInvoiceManager.ValidateThreeWayMatching(
                invoice, getReceivedQty, prRequired, getAlreadyBilledQty);
        }

        // Maintain same rate throughout the purchase cycle (Buying Settings)
        if (!invoice.IsReturn && await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.MaintainSameRate))
        {
            var rateCheckPoItemIds = invoice.Items
                .Where(i => i.PurchaseOrderItemId.HasValue)
                .Select(i => i.PurchaseOrderItemId!.Value)
                .Distinct()
                .ToList();

            if (rateCheckPoItemIds.Any())
            {
                var rateCheckOrders = (await _purchaseOrderRepository.GetQueryableAsync())
                    .Where(po => po.Items.Any(poi => rateCheckPoItemIds.Contains(poi.Id)))
                    .ToList();
                var poItemRates = rateCheckOrders.SelectMany(po => po.Items)
                    .Where(poi => rateCheckPoItemIds.Contains(poi.Id))
                    .ToDictionary(poi => poi.Id, poi => poi.UnitPrice);

                var rateAction = await SettingProvider.GetOrNullAsync(MyERP.Settings.MyERPSettings.Buying.MaintainSameRateAction) ?? "Stop";
                var overrideRole = await SettingProvider.GetOrNullAsync(MyERP.Settings.MyERPSettings.Buying.RoleToOverrideStopAction);
                var canOverride = !string.IsNullOrEmpty(overrideRole)
                    && (CurrentUser.Roles ?? Array.Empty<string>()).Contains(overrideRole);

                var rateLines = invoice.Items
                    .Where(i => i.PurchaseOrderItemId.HasValue && poItemRates.ContainsKey(i.PurchaseOrderItemId.Value))
                    .Select(i => (i.Description, i.UnitPrice, poItemRates[i.PurchaseOrderItemId!.Value], "Purchase Order"));

                var transactionValidation = LazyServiceProvider
                    .LazyGetRequiredService<MyERP.Core.DomainServices.TransactionValidationService>();
                transactionValidation.ValidateMaintainSameRate(rateLines, rateAction, canOverride);
            }
        }

        Guid? postReturnAgainstPriceListId = null;
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            var originalInvoice = await _repository.FindAsync(invoice.ReturnAgainstId.Value);
            // Per ERPNext PR #59860 / commit bdab118b3a: require returned voucher's party to match before allowing its price list
            if (originalInvoice != null && originalInvoice.SupplierId == invoice.SupplierId)
            {
                postReturnAgainstPriceListId = originalInvoice.PriceListId;
            }
        }
        var postValidation = LazyServiceProvider
            .LazyGetRequiredService<MyERP.Core.DomainServices.TransactionValidationService>();
        await postValidation.ValidatePriceListAsync(invoice.PriceListId, invoice.IsReturn, postReturnAgainstPriceListId);

        // Validate exchange rate parity with linked Purchase Receipts (upstream PR #58177)
        var prRepoForFx = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var setLandedCostOnPiRate = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.SetLandedCostBasedOnPurchaseInvoiceRate);
        await piManager.ValidateExchangeRateWithPurchaseReceiptAsync(
            invoice, prRepoForFx, isPerpetualInventory: true, setLandedCostBasedOnPiRate: setLandedCostOnPiRate);

        // Inter-company rate & qty validation (ERPNext PR #47780 / #66916)
        if (invoice.InterCompanyInvoiceId.HasValue)
        {
            var interCompanyService = LazyServiceProvider
                .LazyGetRequiredService<MyERP.Core.DomainServices.InterCompanyTransactionService>();
            await interCompanyService.ValidateInterCompanyRatesAsync(
                invoice.CompanyId,
                linkedSalesInvoiceId: invoice.InterCompanyInvoiceId,
                linkedPurchaseInvoiceId: null,
                invoice.Items.Select(i => (i.ItemId, i.UnitPrice, (string?)i.Description)),
                CurrentUser.Roles);

            var companyForAllowance = await _companyRepository.FindAsync(invoice.CompanyId);
            await interCompanyService.ValidateInternalPurchaseInvoiceQtyAsync(
                invoice,
                companyForAllowance?.OverDeliveryReceiptAllowance ?? 0m);
        }

        // Batch validation — block expired/disabled batches on stock-out / update_stock
        // Per ERPNext PR #65127 (commits 260f861238, 5fd78f5a90, b3c2658f7f):
        // Invoices check batches only when UpdateStock is enabled.
        if (invoice.IsBatchCheckNeeded)
        {
            var batchRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.Batch, Guid>>();
            if (batchRepo != null)
            {
                foreach (var item in invoice.Items)
                {
                    if (item.BatchId.HasValue)
                    {
                        var batch = await batchRepo.FindAsync(item.BatchId.Value);
                        if (batch != null)
                        {
                            Inventory.DomainServices.SerialBatchBundleValidationService.ValidateBatchUsable(
                                batch.BatchNo, batch.ExpiryDate, batch.IsDisabled,
                                invoice.IssueDate, "Purchase Invoice", invoice.UpdateStock, isConsolidated: false);
                        }
                    }
                }
            }
        }

        // Refuse more stock than the Putaway Rule of a receiving warehouse has space for
        await LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.PutawayService>()
            .ValidatePutawayCapacityAsync(invoice.CompanyId, MyERP.Inventory.DomainServices.PutawayMovementBuilder.For(invoice));

        invoice.Submit();

        // Inter-Company: create corresponding SI in source company if supplier represents another company.
        // Mirrors SalesInvoiceAppService.SubmitAsync's PI auto-creation — that direction was wired,
        // this one (PI submit -> auto-create SI) was not, even though the domain service method
        // to do it (CreateSalesInvoiceFromPurchaseInvoiceAsync) already existed and was never called.
        if (!invoice.IsReturn && !invoice.InterCompanyInvoiceId.HasValue)
        {
            var icSupplier = await _supplierRepository.GetAsync(invoice.SupplierId);
            if (icSupplier.RepresentsCompanyId.HasValue && icSupplier.RepresentsCompanyId.Value != invoice.CompanyId)
            {
                var interCompanyService = LazyServiceProvider
                    .LazyGetRequiredService<MyERP.Core.DomainServices.InterCompanyTransactionService>();
                await interCompanyService.CreateSalesInvoiceFromPurchaseInvoiceAsync(
                    invoice.Id, icSupplier.RepresentsCompanyId.Value, invoice.TenantId);
            }
        }

        // Debit Note: reduce original invoice outstanding (with concurrency retry)
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            var returnAmount = Math.Abs(invoice.GrandTotal);
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    var original = await _repository.GetAsync(invoice.ReturnAgainstId.Value);
                    original.AmountPaid += returnAmount;
                    await _repository.UpdateAsync(original, autoSave: true);
                    break;
                }
                catch (Volo.Abp.Data.AbpDbConcurrencyException) when (attempt < 3)
                {
                    Logger.LogWarning("Concurrency conflict on PI debit note AmountPaid (attempt {Attempt})", attempt);
                    await Task.Delay(attempt * 10);
                }
            }
        }

        // Update Stock: create SLE entries for direct purchase (without PR)
        // Per DO-NOT: opening invoices with update_stock=true are blocked (accounting-only)
        if (invoice.IsOpening && invoice.UpdateStock)
        {
            throw new Volo.Abp.BusinessException("MyERP:01006")
                .WithData("documentType", "Purchase Invoice")
                .WithData("invoiceNumber", invoice.InvoiceNumber);
        }

        // Mirror ERPNext PR #60230 / commit 637fadfee9: disable update stock for purchase invoice linked to PR
        if (invoice.UpdateStock && invoice.Items.Any(i => i.PurchaseReceiptItemId.HasValue))
        {
            invoice.UpdateStock = false;
        }

        if (invoice.UpdateStock && invoice.WarehouseId.HasValue)
        {
            var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();

            if (!invoice.IsReturn)
            {
                var qiEnforcement = LazyServiceProvider.LazyGetService<Inventory.DomainServices.QualityInspectionEnforcementService>();
                if (qiEnforcement != null)
                {
                    var stockItemIds = new List<Guid>();
                    foreach (var line in invoice.Items)
                    {
                        var itemEntity = await itemRepo.FindAsync(line.ItemId);
                        if (itemEntity == null || itemEntity.MaintainStock)
                            stockItemIds.Add(line.ItemId);
                    }
                    if (stockItemIds.Count > 0)
                    {
                        await qiEnforcement.ValidateForPurchaseInvoiceAsync(
                            invoice.Id, stockItemIds.Distinct().ToArray(), invoice.TenantId);
                    }
                }
            }
            PurchaseInvoice? originalPi = null;
            List<PurchaseInvoice> priorSubmittedReturns = new();
            if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
            {
                originalPi = await _repository.FindAsync(invoice.ReturnAgainstId.Value);
                var piQuery = await _repository.GetQueryableAsync();
                if (piQuery != null)
                {
                    priorSubmittedReturns = piQuery
                        .Where(p => p.IsReturn
                            && p.ReturnAgainstId == invoice.ReturnAgainstId.Value
                            && p.Id != invoice.Id
                            && (p.Status == Core.DocumentStatus.Submitted || p.Status == Core.DocumentStatus.Posted))
                        .ToList();
                }
            }

            foreach (var item in invoice.Items)
            {
                // Skip non-stock items
                var itemEntity = await itemRepo.FindAsync(item.ItemId);
                if (itemEntity != null && !itemEntity.MaintainStock)
                    continue;

                var originalItem = originalPi?.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                var ratePerStockUnit = originalItem != null
                    ? (originalItem.ConversionFactor != 0 ? originalItem.UnitPrice / originalItem.ConversionFactor : originalItem.UnitPrice)
                    : (item.ConversionFactor != 0 ? item.UnitPrice / item.ConversionFactor : item.UnitPrice);
                ratePerStockUnit *= (originalItem != null ? originalPi! : invoice).GetNetRateFactor();

                if (invoice.IsReturn)
                {
                    // Return accepted stock: stock out of accepted warehouse (negative SLE, negative Bin)
                    if (item.Quantity < 0)
                    {
                        var returnStockQty = Math.Abs(item.StockQty);
                        var returnWarehouseId = originalItem?.WarehouseId ?? item.WarehouseId ?? invoice.WarehouseId.Value;

                        await _valuationService.CreateLedgerEntryAsync(
                            invoice.CompanyId, item.ItemId, returnWarehouseId,
                            invoice.IssueDate, -returnStockQty, ratePerStockUnit,
                            voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                            tenantId: invoice.TenantId);

                        await _binService.ApplyStockMovementAsync(
                            item.ItemId, returnWarehouseId,
                            -returnStockQty, -(returnStockQty * ratePerStockUnit), invoice.TenantId);
                    }

                    var fromWarehouseId = item.FromWarehouseId ?? originalItem?.FromWarehouseId;
                    var rejectedWarehouseIdForReturn = item.RejectedWarehouseId ?? originalItem?.RejectedWarehouseId ?? invoice.RejectedWarehouseId;
                    var staysInTransit = fromWarehouseId.HasValue && rejectedWarehouseIdForReturn == fromWarehouseId;

                    // Return rejected stock (PR #59280 / #66996): stock out when rounded rejected stock qty > 0 and rejected left transit
                    if (!staysInTransit && item.RejectedQty < 0)
                    {
                        var rejectedWarehouseId = rejectedWarehouseIdForReturn;
                        var returnRejectedStockQty = Math.Round(Math.Abs(item.RejectedStockQty), 4);
                        if (rejectedWarehouseId.HasValue && returnRejectedStockQty > 0m)
                        {
                            var isValued = item.BillsRejectedQuantity || item.FromWarehouseId.HasValue
                                || (originalItem != null && (originalItem.BillsRejectedQuantity || originalItem.FromWarehouseId.HasValue));
                            var rejectedRate = isValued ? ratePerStockUnit : 0.0m;

                            await _valuationService.CreateLedgerEntryAsync(
                                invoice.CompanyId, item.ItemId, rejectedWarehouseId.Value,
                                invoice.IssueDate, -returnRejectedStockQty, rejectedRate,
                                voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                                tenantId: invoice.TenantId, voucherDetailNo: item.Id);

                            await _binService.ApplyStockMovementAsync(
                                item.ItemId, rejectedWarehouseId.Value,
                                -returnRejectedStockQty, -(returnRejectedStockQty * rejectedRate), invoice.TenantId);
                        }
                    }

                    // Internal transfer return (PR #59260 / #59280 / #66692 / #68435 / #68373):
                    // puts accepted (and rejected when left transit) qty back into in-transit warehouse, capped at what original took out.
                    if (fromWarehouseId.HasValue)
                    {
                        var repostedReturnTransitQty = await ResolveRepostedTransitQtyAsync(
                            invoice.Id, item.ItemId, fromWarehouseId.Value, outward: false, voucherDetailNo: item.Id);
                        var returnedToSourceQty = repostedReturnTransitQty
                            ?? (staysInTransit ? Math.Abs(item.StockQty) : Math.Abs(item.TotalReceivedStockQty));
                        if (!repostedReturnTransitQty.HasValue && originalItem != null && invoice.ReturnAgainstId.HasValue)
                        {
                            var originalFallback = staysInTransit
                                ? Math.Abs(originalItem.StockQty)
                                : Math.Abs(originalItem.TotalReceivedStockQty);
                            var originalTakenFromTransit = await ResolvePostedTransitQtyAsync(
                                invoice.ReturnAgainstId.Value, item.ItemId, fromWarehouseId.Value,
                                outward: true, fallbackQty: originalFallback, voucherDetailNo: originalItem.Id);

                            decimal alreadyReturnedToTransit = 0m;
                            foreach (var priorRet in priorSubmittedReturns)
                            {
                                var priorRetFallback = priorRet.Items
                                    .Where(ri => ri.ItemId == item.ItemId && (ri.FromWarehouseId ?? originalItem.FromWarehouseId) == fromWarehouseId)
                                    .Sum(ri => staysInTransit ? Math.Abs(ri.StockQty) : Math.Abs(ri.TotalReceivedStockQty));
                                if (priorRetFallback > 0m)
                                {
                                    alreadyReturnedToTransit += await ResolvePostedTransitQtyAsync(
                                        priorRet.Id, item.ItemId, fromWarehouseId.Value,
                                        outward: false, fallbackQty: priorRetFallback);
                                }
                            }

                            var qtyLeftToReturn = Math.Max(0m, Math.Round(originalTakenFromTransit - alreadyReturnedToTransit, 4));
                            if (qtyLeftToReturn > 0m)
                            {
                                returnedToSourceQty = Math.Min(returnedToSourceQty, qtyLeftToReturn);
                            }
                        }

                        if (returnedToSourceQty > 0)
                        {
                            await _valuationService.CreateLedgerEntryAsync(
                                invoice.CompanyId, item.ItemId, fromWarehouseId.Value,
                                invoice.IssueDate, returnedToSourceQty, ratePerStockUnit,
                                voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                                tenantId: invoice.TenantId, voucherDetailNo: item.Id);

                            await _binService.ApplyStockMovementAsync(
                                item.ItemId, fromWarehouseId.Value,
                                returnedToSourceQty, returnedToSourceQty * ratePerStockUnit, invoice.TenantId);
                        }
                    }
                }
                else
                {
                    // Use StockQty for SLE (respects UOM conversion)
                    var stockQty = item.StockQty;
                    var rejectedWarehouseId = item.RejectedWarehouseId ?? invoice.RejectedWarehouseId;
                    var staysInTransit = item.FromWarehouseId.HasValue && rejectedWarehouseId == item.FromWarehouseId;

                    // Source warehouse for internal transfer (in-transit warehouse, PR #66692 / #68435 / #68373)
                    if (item.FromWarehouseId.HasValue)
                    {
                        var repostedSourceQty = await ResolveRepostedTransitQtyAsync(
                            invoice.Id, item.ItemId, item.FromWarehouseId.Value, outward: true, voucherDetailNo: item.Id);
                        var sourceStockQty = repostedSourceQty ?? (staysInTransit ? stockQty : item.TotalReceivedStockQty);
                        if (sourceStockQty > 0)
                        {
                            await _valuationService.CreateLedgerEntryAsync(
                                invoice.CompanyId, item.ItemId, item.FromWarehouseId.Value,
                                invoice.IssueDate, -sourceStockQty, ratePerStockUnit,
                                voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                                tenantId: invoice.TenantId, voucherDetailNo: item.Id);

                            await _binService.ApplyStockMovementAsync(
                                item.ItemId, item.FromWarehouseId.Value,
                                -sourceStockQty, -(sourceStockQty * ratePerStockUnit), invoice.TenantId);
                        }
                    }

                    // Accepted stock movement into target warehouse
                    if (stockQty > 0)
                    {
                        // Item-level warehouse override (putaway allocation) wins over the invoice's own.
                        var targetWarehouseId = item.WarehouseId ?? invoice.WarehouseId.Value;

                        await _valuationService.CreateLedgerEntryAsync(
                            invoice.CompanyId, item.ItemId, targetWarehouseId,
                            invoice.IssueDate, stockQty, ratePerStockUnit,
                            voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                            tenantId: invoice.TenantId, voucherDetailNo: item.Id);

                        await _binService.ApplyStockMovementAsync(
                            item.ItemId, targetWarehouseId,
                            stockQty, stockQty * ratePerStockUnit, invoice.TenantId);
                    }

                    // Rejected stock entry (PR #59257 & #59258 / #66996: skip when rounded to 0 or rejected stays in transit)
                    var rejectedStockQty = item.RejectedQty > 0 ? Math.Round(item.RejectedStockQty, 4) : 0m;
                    if (!staysInTransit && rejectedWarehouseId.HasValue && rejectedStockQty > 0m)
                    {
                        // Valued only if billed on this invoice, or if internal transfer from in-transit warehouse
                        var isValued = billsRejectedQuantity || item.FromWarehouseId.HasValue;
                        var rejectedRate = isValued ? ratePerStockUnit : 0.0m;

                        await _valuationService.CreateLedgerEntryAsync(
                            invoice.CompanyId, item.ItemId, rejectedWarehouseId.Value,
                            invoice.IssueDate, rejectedStockQty, rejectedRate,
                            voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                            tenantId: invoice.TenantId);

                        await _binService.ApplyStockMovementAsync(
                            item.ItemId, rejectedWarehouseId.Value,
                            rejectedStockQty, rejectedStockQty * rejectedRate, invoice.TenantId);
                    }
                }
            }
        }

        // Update linked Purchase Order BilledQty + fulfillment status
        // Per ERPNext PR #61336 / purchase_invoice.py:
        // - Normal bills increase PO BilledQty (with over-billing tolerance check).
        // - Purchase Returns (IsReturn = true) reduce PO BilledQty only when UpdateBilledAmountInPurchaseOrder is true.
        // - Positive additional-charge Self-Billed Debit Notes (IsDebitNote = true, IsReturn = false) add payable value
        //   without returning billed quantities, so they must never subtract from PO BilledQty.
        var isPositiveAdditionalChargeDebitNote = invoice.IsDebitNote && !invoice.IsReturn;
        var isReturnNote = invoice.IsReturn;
        if (!isPositiveAdditionalChargeDebitNote && (!isReturnNote || invoice.UpdateBilledAmountInPurchaseOrder))
        {
            var poItemIds = invoice.Items
                .Where(i => i.PurchaseOrderItemId.HasValue)
                .Select(i => i.PurchaseOrderItemId!.Value)
                .Distinct()
                .ToList();

            if (poItemIds.Any())
            {
                var orderQuery = await _purchaseOrderRepository.GetQueryableAsync();
                var affectedOrders = orderQuery
                    .Where(po => po.Items.Any(poi => poItemIds.Contains(poi.Id)))
                    .ToList();

                // Over-billing tolerance: only check for normal (non-return) invoices
                if (!isReturnNote)
                {
                    var billingCompany = await _companyRepository.GetAsync(invoice.CompanyId);
                    var billingAllowancePct = billingCompany.OverBillingAllowance;

                    foreach (var po in affectedOrders)
                    {
                        var poItemGroups = invoice.Items
                            .Where(i => i.PurchaseOrderItemId.HasValue)
                            .GroupBy(i => i.PurchaseOrderItemId!.Value);

                        foreach (var group in poItemGroups)
                        {
                            var poItem = po.Items.FirstOrDefault(i => i.Id == group.Key);
                            if (poItem == null) continue;

                            // Sum stock qty across all rows for this PO item before dividing by PO conversion factor (ERPNext PR #61336 / commit b97eb00c19)
                            var totalAttemptedStockQty = group.Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));
                            var attemptedInPoUom = poItem.ConversionFactor > 0
                                ? Math.Round(totalAttemptedStockQty / poItem.ConversionFactor, 4)
                                : totalAttemptedStockQty;

                            var maxAllowedTotal = poItem.Quantity * (1m + billingAllowancePct / 100m);
                            if (poItem.BilledQty + attemptedInPoUom > maxAllowedTotal)
                            {
                                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.OverBilling)
                                    .WithData("item", poItem.Description ?? poItem.ItemId.ToString())
                                    .WithData("ordered", poItem.Quantity)
                                    .WithData("billed", poItem.BilledQty)
                                    .WithData("attempted", attemptedInPoUom);
                            }
                        }
                    }
                }

                // Update BilledQty
                foreach (var po in affectedOrders)
                {
                    var poItemGroups = invoice.Items
                        .Where(i => i.PurchaseOrderItemId.HasValue)
                        .GroupBy(i => i.PurchaseOrderItemId!.Value);

                    foreach (var group in poItemGroups)
                    {
                        var poItem = po.Items.FirstOrDefault(i => i.Id == group.Key);
                        if (poItem != null)
                        {
                            var totalStockQty = group.Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));
                            var qtyInPoUom = poItem.ConversionFactor > 0
                                ? Math.Round(totalStockQty / poItem.ConversionFactor, 4)
                                : totalStockQty;

                            if (isReturnNote)
                            {
                                // Order-touching return reduces billed qty
                                poItem.BilledQty = Math.Max(0, Math.Round(poItem.BilledQty - Math.Abs(qtyInPoUom), 4));
                            }
                            else
                            {
                                poItem.BilledQty = Math.Round(poItem.BilledQty + qtyInPoUom, 4);
                            }
                        }
                    }
                    po.UpdateFulfillmentStatus();
                    await _purchaseOrderRepository.UpdateAsync(po, autoSave: true);
                }
            }
        }

        // PR Over-billing validation: track which PR items have been billed
        // Per ERPNext PR #47572 / commit 8d9888b1b6: include rejected qty when BillForRejectedQty is enabled
        var prItemIds = invoice.Items
            .Where(i => i.PurchaseReceiptItemId.HasValue)
            .Select(i => i.PurchaseReceiptItemId!.Value)
            .Distinct()
            .ToList();

        // Per ERPNext commit 00a2402839: debit notes made from a Purchase Return are ALWAYS capped by the
        // return row regardless of UpdateBilledAmountInPurchaseReceipt, so validate PR over-billing for
        // normal invoices AND for return invoices referencing Purchase Return rows.
        if (prItemIds.Any() && !isPositiveAdditionalChargeDebitNote)
        {
            var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var prQuery = await prRepo.GetQueryableAsync();
            var affectedPrs = prQuery
                .Where(pr => pr.Items.Any(pri => prItemIds.Contains(pri.Id)))
                .ToList();

            var billingCompany = await _companyRepository.GetAsync(invoice.CompanyId);
            var billingAllowancePct = billingCompany.OverBillingAllowance;

            foreach (var pr in affectedPrs)
            {
                var prItemGroups = invoice.Items
                    .Where(i => i.PurchaseReceiptItemId.HasValue)
                    .GroupBy(i => i.PurchaseReceiptItemId!.Value);

                foreach (var group in prItemGroups)
                {
                    var prItem = pr.Items.FirstOrDefault(i => i.Id == group.Key);
                    if (prItem == null) continue;

                    var isPurchaseReturnRow = pr.IsReturn || prItem.Quantity < 0m;
                    if (isReturnNote && !isPurchaseReturnRow)
                    {
                        continue;
                    }

                    var prFactor = prItem.ConversionFactor > 0 ? prItem.ConversionFactor : 1m;
                    // Sum stock qty across all rows for this PR item before dividing by PR conversion factor (ERPNext PR #61336 / commit b97eb00c19)
                    var totalAttemptedStockQty = isPurchaseReturnRow
                        ? group.Sum(i => Math.Abs(i.Quantity) * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m))
                        : group.Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));
                    var attemptedInPrUom = Math.Round(totalAttemptedStockQty / prFactor, 4);

                    var rawBaseQty = billForRejectedQty ? prItem.Quantity + prItem.RejectedQty : prItem.Quantity;
                    var baseQty = isPurchaseReturnRow ? Math.Abs(rawBaseQty) : rawBaseQty;
                    var currentBilledQty = isPurchaseReturnRow ? Math.Abs(prItem.BilledQty) : prItem.BilledQty;
                    var maxAllowedTotal = baseQty * (1m + billingAllowancePct / 100m);
                    if (currentBilledQty + attemptedInPrUom > maxAllowedTotal)
                    {
                        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.OverBilling)
                            .WithData("item", prItem.Description ?? prItem.ItemId.ToString())
                            .WithData("ordered", baseQty)
                            .WithData("billed", currentBilledQty)
                            .WithData("attempted", attemptedInPrUom);
                    }

                    if (isPurchaseReturnRow)
                    {
                        continue;
                    }

                    // Per ERPNext commit f4ffc57b51: PR/PI amount overbilling validation
                    var baseAmount = baseQty * prItem.UnitPrice;
                    var attemptedAmount = (prItem.BilledQty * prItem.UnitPrice) + prItem.AmountDifferenceWithPurchaseInvoice + group.Sum(i => i.Quantity * i.UnitPrice);
                    if (baseAmount > 0 && attemptedAmount > baseAmount)
                    {
                        var pctOverBilled = ((attemptedAmount / baseAmount) * 100m) - 100m;
                        if (pctOverBilled > billingAllowancePct)
                        {
                            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.OverBilling)
                                .WithData("item", prItem.Description ?? prItem.ItemId.ToString())
                                .WithData("orderedAmount", baseAmount)
                                .WithData("attemptedAmount", attemptedAmount)
                                .WithData("overBillingPct", Math.Round(pctOverBilled - billingAllowancePct, 2));
                        }
                    }
                }
            }
        }

        // PR BilledQty update: track which PR items have been billed
        // Per ERPNext: update_billed_amount_in_pr FIFO billing status
        var piMgr = LazyServiceProvider.LazyGetRequiredService<PurchaseInvoiceManager>();
        await piMgr.UpdateLinkedPurchaseReceiptBillingAsync(invoice);

        // Update stock fulfillment tracking for linked PO and Material Request when UpdateStock=true (ERPNext PR #60208)
        if (invoice.UpdateStock)
        {
            await UpdateStockFulfillmentWithRetryAsync(invoice, isReversal: invoice.IsReturn);

            if (!invoice.IsReturn)
            {
                var ppReservationManager = LazyServiceProvider
                    .LazyGetService<Inventory.DomainServices.StockReservationManager>();
                if (ppReservationManager != null)
                {
                    await ppReservationManager.ReserveReceivedStockForProductionPlansAsync(
                        "PurchaseInvoice",
                        invoice.Id,
                        invoice.CompanyId,
                        invoice.TenantId,
                        invoice.Items
                            .Where(i => (i.WarehouseId ?? invoice.WarehouseId).HasValue)
                            .Select(i => (i.ItemId, (i.WarehouseId ?? invoice.WarehouseId)!.Value, i.StockQty, i.MaterialRequestItemId)));
                }
            }
        }

        await _repository.UpdateAsync(invoice, autoSave: true);

        // Audit trail
        await _activityLog.LogSubmittedAsync("PurchaseInvoice", invoice.Id, invoice.CompanyId,
            invoice.InvoiceNumber, invoice.TenantId);

        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);
    }

    [Authorize(MyERPPermissions.PurchaseInvoices.Submit)]
    public async Task<PurchaseInvoiceDto> PostAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);
        invoice.Post();

        var glService = LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.GlRepostService>();
        var postedJournal = await glService.RebuildPurchaseInvoiceGlAsync(invoice);

        // Per ERPNext PR #71736 & PR #73103: prevent returning expense already capitalized by Asset Repairs
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            await ValidateDebitNoteAgainstCapitalizedAssetRepairsAsync(invoice, postedJournal);
        }

        // Auto-insert item prices (per ERPNext: auto_insert_price_list_rate_if_missing)
        try
        {
            var priceAutoInsert = LazyServiceProvider
                .LazyGetRequiredService<Inventory.DomainServices.ItemPriceAutoInsertService>();

            {
                var priceListRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.PriceList, Guid>>();
                var plQuery = await priceListRepo.GetQueryableAsync();
                var defaultPl = plQuery.FirstOrDefault(p => p.IsBuying && p.IsDefault && p.IsActive);
                var priceListId = defaultPl?.Id ?? Guid.Empty;
                if (priceListId != Guid.Empty)
                {
                    await priceAutoInsert.AutoInsertFromTransactionAsync(new Inventory.DomainServices.AutoInsertPriceContext
                    {
                        IsEnabled = true,
                        PriceListId = priceListId,
                        PartyId = invoice.SupplierId,
                        IsSelling = false,
                        TransactionDate = invoice.IssueDate,
                        CurrencyCode = invoice.CurrencyCode,
                        TenantId = invoice.TenantId,
                        Items = invoice.Items.Select(i => new Inventory.DomainServices.AutoInsertPriceItem
                        {
                            ItemId = i.ItemId, Rate = i.UnitPrice, Uom = i.Uom,
                        }).ToArray(),
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Item price auto-insert failed for PI {PiId}", invoice.Id);
        }

        await _repository.UpdateAsync(invoice, autoSave: true);

        // Audit trail
        await _activityLog.LogPostedAsync("PurchaseInvoice", invoice.Id, invoice.CompanyId,
            invoice.InvoiceNumber, invoice.TenantId);

        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);
    }

    /// <summary>
    /// Validates that a posted Purchase Invoice Debit Note (Return) does not return expense already
    /// capitalized by submitted Asset Repairs against the original Purchase Invoice.
    /// Per ERPNext PR #71736 &amp; PR #73103 (<c>validate_debit_note_against_repair_cost</c>):
    /// only completed Asset Repairs with <c>CapitalizeRepairCost = true</c> restrict debit notes.
    /// </summary>
    [Volo.Abp.RemoteService(false)]
    public async Task ValidateDebitNoteAgainstCapitalizedAssetRepairsAsync(
        PurchaseInvoice debitNote,
        JournalEntry? debitNoteJournal)
    {
        if (!debitNote.IsReturn || !debitNote.ReturnAgainstId.HasValue || debitNoteJournal == null)
            return;

        var repairRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Assets.Entities.AssetRepair, Guid>>();
        var journalRepo = LazyServiceProvider?.LazyGetService<IRepository<JournalEntry, Guid>>();
        if (repairRepo == null || journalRepo == null)
            return;

        var creditedAccountIds = debitNoteJournal.Lines
            .Where(l => !l.IsDebit)
            .Select(l => l.AccountId)
            .Distinct()
            .ToList();
        if (creditedAccountIds.Count == 0)
            return;

        var repairDetails = await repairRepo.WithDetailsAsync(r => r.Invoices);
        var capitalizedRepairs = (repairDetails ?? Enumerable.Empty<MyERP.Assets.Entities.AssetRepair>())
            .Where(r => r.Status == MyERP.Assets.AssetRepairStatus.Completed && r.CapitalizeRepairCost)
            .ToList();
        if (capitalizedRepairs.Count == 0)
        {
            var repairQuery = await repairRepo.GetQueryableAsync();
            if (repairQuery != null)
            {
                capitalizedRepairs = repairQuery
                    .Where(r => r.Status == MyERP.Assets.AssetRepairStatus.Completed && r.CapitalizeRepairCost)
                    .ToList();
            }
        }

        if (capitalizedRepairs.Count == 0)
            return;

        var originalId = debitNote.ReturnAgainstId.Value;
        var allocatedByAccount = new Dictionary<Guid, decimal>();
        foreach (var accountId in creditedAccountIds)
        {
            var allocated = capitalizedRepairs
                .SelectMany(r => r.Invoices)
                .Where(i => i.PurchaseInvoiceId == originalId && i.ExpenseAccountId == accountId)
                .Sum(i => i.RepairCost);
            if (allocated > 0m)
            {
                allocatedByAccount[accountId] = allocated;
            }
        }

        if (allocatedByAccount.Count == 0)
            return;

        var piQuery = await _repository.GetQueryableAsync();
        var otherDebitNoteIds = piQuery != null
            ? piQuery
                .Where(p => p.IsReturn
                    && p.ReturnAgainstId == originalId
                    && p.Id != debitNote.Id
                    && (p.Status == Core.DocumentStatus.Submitted || p.Status == Core.DocumentStatus.Posted))
                .Select(p => p.Id)
                .ToList()
            : new List<Guid>();

        var originalPi = await _repository.FindAsync(originalId);
        var originalPiNumber = originalPi?.InvoiceNumber ?? originalId.ToString();

        var voucherIds = new HashSet<Guid>(otherDebitNoteIds) { originalId };
        var jeQuery = await journalRepo.GetQueryableAsync();
        var postedJournals = jeQuery != null
            ? jeQuery
                .Where(je => je.ReferenceType == "PurchaseInvoice"
                    && je.ReferenceId.HasValue
                    && voucherIds.Contains(je.ReferenceId.Value)
                    && je.Id != debitNoteJournal.Id
                    && je.Status == Core.DocumentStatus.Posted)
                .ToList()
            : new List<JournalEntry>();

        foreach (var (accountId, allocatedAmount) in allocatedByAccount)
        {
            var originalExpense = postedJournals
                .Where(je => je.ReferenceId == originalId)
                .SelectMany(je => je.Lines)
                .Where(l => l.AccountId == accountId)
                .Sum(l => l.IsDebit ? l.Amount : -l.Amount);

            var otherDebitNotesExpense = postedJournals
                .Where(je => je.ReferenceId.HasValue && je.ReferenceId.Value != originalId)
                .SelectMany(je => je.Lines)
                .Where(l => l.AccountId == accountId)
                .Sum(l => l.IsDebit ? l.Amount : -l.Amount);

            var netAmount = originalExpense + otherDebitNotesExpense;
            var returnableAmount = netAmount - allocatedAmount;
            var returnedAmount = -debitNoteJournal.Lines
                .Where(l => l.AccountId == accountId)
                .Sum(l => l.IsDebit ? l.Amount : -l.Amount);

            if (Math.Round(returnedAmount - returnableAmount, 2, MidpointRounding.AwayFromZero) <= 0m)
                continue;

            var previouslyReturned = originalExpense - netAmount;
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("title", "Debit Note Exceeds Unallocated Repair Expense")
                .WithData("detail",
                    $"Only {Math.Max(returnableAmount, 0m):N2} can be returned against Purchase Invoice {originalPiNumber} for account {accountId}, " +
                    $"as {previouslyReturned:N2} has already been returned by Debit Notes and Asset Repairs have capitalized {allocatedAmount:N2}.");
        }
    }

    [Authorize(MyERPPermissions.PurchaseInvoices.Cancel)]
    public async Task<PurchaseInvoiceDto> CancelAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);

        // Guard: cannot cancel invoices with payments applied
        if (invoice.AmountPaid > 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CannotCancelWithPayments)
                .WithData("documentType", "Purchase Invoice")
                .WithData("amountPaid", invoice.AmountPaid);
        }

        // Guard: cannot cancel while LHDN holds the self-billed e-Invoice (Valid or Pending) — same
        // reasoning as SalesInvoiceAppService.CancelAsync.
        if (invoice.EInvoiceStatus is MyERP.Sales.EInvoiceStatus.Valid or MyERP.Sales.EInvoiceStatus.Pending)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CannotCancelInvoiceWithValidEInvoice)
                .WithData("invoiceNumber", invoice.InvoiceNumber);
        }

        // Guard: cannot cancel if a submitted Landed Cost Voucher references this Purchase Invoice
        var lcvRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.LandedCostVoucher, Guid>>();
        if (lcvRepo != null)
        {
            var lcvQuery = await lcvRepo.WithDetailsAsync(v => v.Items);
            var hasSubmittedLcv = lcvQuery.Any(v =>
                v.Status == Core.DocumentStatus.Submitted
                && v.Items.Any(i => i.ReceiptType == "PurchaseInvoice" && i.ReceiptId == invoice.Id));
            if (hasSubmittedLcv)
            {
                throw new Volo.Abp.BusinessException("MyERP:01010")
                    .WithData("documentType", "Purchase Invoice")
                    .WithData("dependent", "Landed Cost Voucher");
            }
        }

        // Guard: cannot cancel while goods received against this invoice are in stock
        await LazyServiceProvider.LazyGetRequiredService<DomainServices.PurchaseInvoiceReceiptManager>()
            .EnsureInvoiceHasNoReceiptsAsync(invoice);

        // ERPNext PR #66916: cancelling an internal return PI restores its qty to the returned PI,
        // so guard against pushing net billed qty past the linked inter-company Sales Invoice.
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            var supplier = await _supplierRepository.FindAsync(invoice.SupplierId);
            if (supplier?.RepresentsCompanyId.HasValue == true)
            {
                var interCompanyService = LazyServiceProvider
                    .LazyGetRequiredService<MyERP.Core.DomainServices.InterCompanyTransactionService>();
                var companyForAllowance = await _companyRepository.FindAsync(invoice.CompanyId);
                await interCompanyService.ValidateInternalPurchaseInvoiceQtyAsync(
                    invoice,
                    companyForAllowance?.OverDeliveryReceiptAllowance ?? 0m,
                    excludePurchaseInvoiceId: invoice.Id);
            }
        }

        // Validate posting period & stock frozen/repost guards before cancelling and reversing GL/SLE
        // (mirrors ERPNext on_cancel: make_gl_entries_on_cancel + update_stock_ledger after before_cancel guards)
        await ValidateCancelPostingPeriodAsync(invoice);

        if (invoice.UpdateStock)
        {
            var companyForFreeze = await _companyRepository.FindAsync(invoice.CompanyId);
            if (companyForFreeze != null)
            {
                var effectiveFrozenDate = companyForFreeze.StockFrozenUpto
                    ?? (companyForFreeze.StockFrozenUptoDays > 0
                        ? MalaysiaTime.Today.AddDays(-companyForFreeze.StockFrozenUptoDays)
                        : (DateTime?)null);
                if (effectiveFrozenDate.HasValue && invoice.IssueDate.Date <= effectiveFrozenDate.Value.Date)
                {
                    var roles = GetCurrentUserRolesOrNull();
                    var bypassFrozen = !string.IsNullOrWhiteSpace(companyForFreeze.StockAuthRole)
                        && roles != null
                        && roles.Contains(companyForFreeze.StockAuthRole, StringComparer.OrdinalIgnoreCase);
                    if (!bypassFrozen)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.StockFrozenPeriod)
                            .WithData("frozenUpto", effectiveFrozenDate.Value.ToString("yyyy-MM-dd"))
                            .WithData("postingDate", invoice.IssueDate.ToString("yyyy-MM-dd"));
                    }
                }
            }

            var repostGuard = LazyServiceProvider.LazyGetService<Inventory.DomainServices.StockRepostGuardService>();
            if (repostGuard != null)
            {
                await repostGuard.ValidateCanCancelVoucherAsync("PurchaseInvoice", invoice.Id);
            }
        }

        invoice.Cancel();

        // Reverse Debit Note reduction on original invoice outstanding
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            var returnAmount = Math.Abs(invoice.GrandTotal);
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    var original = await _repository.FindAsync(invoice.ReturnAgainstId.Value);
                    if (original != null)
                    {
                        original.AmountPaid = Math.Max(0, original.AmountPaid - returnAmount);
                        await _repository.UpdateAsync(original, autoSave: true);
                    }
                    break;
                }
                catch (Volo.Abp.Data.AbpDbConcurrencyException) when (attempt < 3)
                {
                    Logger.LogWarning("Concurrency conflict reversing PI debit note AmountPaid (attempt {Attempt})", attempt);
                    await Task.Delay(attempt * 10);
                }
            }
        }

        // Auto-cancel linked system-generated Debit Note Journal Entries (gotcha #3909)
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.JournalEntry, Guid>>();
        var linkedJes = await jeRepo.GetListAsync(j =>
            j.ReferenceType == "PurchaseInvoice"
            && j.ReferenceId == invoice.Id
            && j.VoucherType == Accounting.JournalEntryVoucherType.DebitNote
            && j.Status == Core.DocumentStatus.Posted);

        foreach (var je in linkedJes)
        {
            await _postingOrchestrator.ReversePleForDocumentAsync("JournalEntry", je.Id);
            await _postingOrchestrator.ReverseGlForJournalEntryAsync(je.Id);
            je.Cancel();
            await jeRepo.UpdateAsync(je, autoSave: true);
        }

        // Reverse PLE entries
        await _postingOrchestrator.ReversePleForDocumentAsync("PurchaseInvoice", invoice.Id);
        await _postingOrchestrator.ReverseGlForDocumentAsync("PurchaseInvoice", invoice.Id);
        await _postingOrchestrator.ReverseExchangeGainLossJournalEntriesAsync("PurchaseInvoice", invoice.Id);
        // Recognition already booked for this invoice's deferred rows goes with it (in ERPNext those
        // are GL entries of the invoice itself and are cancelled by the same reversal).
        await LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.DeferredAccountingService>()
            .ReverseRecognitionAsync(Accounting.DomainServices.DeferredAccountingService.ExpenseReferenceType, invoice.Id);

        // Reverse stock if UpdateStock was used (in stock UOM)
        if (invoice.UpdateStock && invoice.WarehouseId.HasValue)
        {
            if (!invoice.IsReturn)
            {
                var cancelReservationManager = LazyServiceProvider
                    .LazyGetService<Inventory.DomainServices.StockReservationManager>();
                if (cancelReservationManager != null)
                {
                    await cancelReservationManager.CancelReservationsFromVoucherAsync("PurchaseInvoice", invoice.Id);
                }
            }

            var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
            PurchaseInvoice? originalPi = null;
            if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
            {
                originalPi = await _repository.FindAsync(invoice.ReturnAgainstId.Value);
            }

            foreach (var item in invoice.Items)
            {
                var itemEntity = await itemRepo.FindAsync(item.ItemId);
                if (itemEntity != null && !itemEntity.MaintainStock)
                    continue;

                var originalItem = originalPi?.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                var ratePerStockUnit = originalItem != null
                    ? (originalItem.ConversionFactor != 0 ? originalItem.UnitPrice / originalItem.ConversionFactor : originalItem.UnitPrice)
                    : (item.ConversionFactor != 0 ? item.UnitPrice / item.ConversionFactor : item.UnitPrice);
                ratePerStockUnit *= (originalItem != null ? originalPi! : invoice).GetNetRateFactor();

                if (invoice.IsReturn)
                {
                    // Reverse accepted return: restore stock to return warehouse
                    if (item.Quantity < 0)
                    {
                        var returnStockQty = Math.Abs(item.StockQty);
                        var returnWarehouseId = originalItem?.WarehouseId ?? item.WarehouseId ?? invoice.WarehouseId.Value;

                        await _valuationService.CreateLedgerEntryAsync(
                            invoice.CompanyId, item.ItemId, returnWarehouseId,
                            invoice.IssueDate, returnStockQty, ratePerStockUnit,
                            voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                            tenantId: invoice.TenantId);

                        await _binService.ApplyStockMovementAsync(
                            item.ItemId, returnWarehouseId,
                            returnStockQty, returnStockQty * ratePerStockUnit, invoice.TenantId);
                    }

                    var fromWarehouseId = item.FromWarehouseId ?? originalItem?.FromWarehouseId;
                    var rejectedWarehouseIdForReturnCancel = item.RejectedWarehouseId ?? originalItem?.RejectedWarehouseId ?? invoice.RejectedWarehouseId;
                    var staysInTransit = fromWarehouseId.HasValue && rejectedWarehouseIdForReturnCancel == fromWarehouseId;

                    // Reverse rejected return: restore stock to rejected warehouse (PR #66996: skip if rounded to 0 or stayed in transit)
                    if (!staysInTransit && item.RejectedQty < 0)
                    {
                        var rejectedWarehouseId = rejectedWarehouseIdForReturnCancel;
                        var returnRejectedStockQty = Math.Round(Math.Abs(item.RejectedStockQty), 4);
                        if (rejectedWarehouseId.HasValue && returnRejectedStockQty > 0m)
                        {
                            var isValued = item.BillsRejectedQuantity || item.FromWarehouseId.HasValue
                                || (originalItem != null && (originalItem.BillsRejectedQuantity || originalItem.FromWarehouseId.HasValue));
                            var rejectedRate = isValued ? ratePerStockUnit : 0.0m;

                            await _valuationService.CreateLedgerEntryAsync(
                                invoice.CompanyId, item.ItemId, rejectedWarehouseId.Value,
                                invoice.IssueDate, returnRejectedStockQty, rejectedRate,
                                voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                                tenantId: invoice.TenantId);

                            await _binService.ApplyStockMovementAsync(
                                item.ItemId, rejectedWarehouseId.Value,
                                returnRejectedStockQty, returnRejectedStockQty * rejectedRate, invoice.TenantId);
                        }
                    }

                    // Reverse internal transfer return: deduct actual posted transit SLE qty (PR #66692 / #68435 / #68373)
                    if (fromWarehouseId.HasValue)
                    {
                        var returnFallback = staysInTransit ? Math.Abs(item.StockQty) : Math.Abs(item.TotalReceivedStockQty);
                        var returnedToSourceQty = await ResolvePostedTransitQtyAsync(
                            invoice.Id, item.ItemId, fromWarehouseId.Value, outward: false, fallbackQty: returnFallback, voucherDetailNo: item.Id);

                        if (returnedToSourceQty > 0)
                        {
                            await _valuationService.CreateLedgerEntryAsync(
                                invoice.CompanyId, item.ItemId, fromWarehouseId.Value,
                                invoice.IssueDate, -returnedToSourceQty, ratePerStockUnit,
                                voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                                tenantId: invoice.TenantId);

                            await _binService.ApplyStockMovementAsync(
                                item.ItemId, fromWarehouseId.Value,
                                -returnedToSourceQty, -(returnedToSourceQty * ratePerStockUnit), invoice.TenantId);
                        }
                    }
                }
                else
                {
                    var stockQty = item.StockQty;
                    var rejectedWarehouseId = item.RejectedWarehouseId ?? invoice.RejectedWarehouseId;
                    var staysInTransit = item.FromWarehouseId.HasValue && rejectedWarehouseId == item.FromWarehouseId;

                    // Reverse internal transfer source using actual posted transit SLE qty (PR #66692 / #68435 / #68373)
                    if (item.FromWarehouseId.HasValue)
                    {
                        var sourceStockQty = await ResolvePostedTransitQtyAsync(
                            invoice.Id, item.ItemId, item.FromWarehouseId.Value, outward: true,
                            fallbackQty: staysInTransit ? stockQty : item.TotalReceivedStockQty, voucherDetailNo: item.Id);
                        if (sourceStockQty > 0)
                        {
                            await _valuationService.CreateLedgerEntryAsync(
                                invoice.CompanyId, item.ItemId, item.FromWarehouseId.Value,
                                invoice.IssueDate, sourceStockQty, ratePerStockUnit,
                                voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                                tenantId: invoice.TenantId);

                            await _binService.ApplyStockMovementAsync(
                                item.ItemId, item.FromWarehouseId.Value,
                                sourceStockQty, sourceStockQty * ratePerStockUnit, invoice.TenantId);
                        }
                    }

                    // Reverse out of accepted warehouse
                    if (stockQty > 0)
                    {
                        var cancelWarehouseId = item.WarehouseId ?? invoice.WarehouseId.Value;

                        await _valuationService.CreateLedgerEntryAsync(
                            invoice.CompanyId, item.ItemId, cancelWarehouseId,
                            invoice.IssueDate, -stockQty, ratePerStockUnit, // Negative = stock out (reversal)
                            voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                            tenantId: invoice.TenantId);

                        await _binService.ApplyStockMovementAsync(
                            item.ItemId, cancelWarehouseId,
                            -stockQty, -(stockQty * ratePerStockUnit), invoice.TenantId);
                    }

                    // Reverse out of rejected warehouse (PR #59257 & #59258 / #66996: skip when stayed in transit)
                    var rejectedStockQty = item.RejectedQty > 0 ? Math.Round(item.RejectedStockQty, 4) : 0m;
                    if (!staysInTransit && rejectedWarehouseId.HasValue && rejectedStockQty > 0m)
                    {
                        var isValued = item.BillsRejectedQuantity || item.FromWarehouseId.HasValue;
                        var rejectedRate = isValued ? ratePerStockUnit : 0.0m;

                        await _valuationService.CreateLedgerEntryAsync(
                            invoice.CompanyId, item.ItemId, rejectedWarehouseId.Value,
                            invoice.IssueDate, -rejectedStockQty, rejectedRate,
                            voucherType: "PurchaseInvoice", voucherId: invoice.Id,
                            tenantId: invoice.TenantId);

                        await _binService.ApplyStockMovementAsync(
                            item.ItemId, rejectedWarehouseId.Value,
                            -rejectedStockQty, -(rejectedStockQty * rejectedRate), invoice.TenantId);
                    }
                }
            }
        }

        // Reverse linked Purchase Order BilledQty
        var isPositiveAdditionalChargeDebitNote = invoice.IsDebitNote && !invoice.IsReturn;
        var isReturnNote = invoice.IsReturn;
        if (!isPositiveAdditionalChargeDebitNote && (!isReturnNote || invoice.UpdateBilledAmountInPurchaseOrder))
        {
            var poItemIds = invoice.Items
                .Where(i => i.PurchaseOrderItemId.HasValue)
                .Select(i => i.PurchaseOrderItemId!.Value)
                .Distinct()
                .ToList();

            if (poItemIds.Any())
            {
                var orderQuery = await _purchaseOrderRepository.GetQueryableAsync();
                var affectedOrders = orderQuery
                    .Where(po => po.Items.Any(poi => poItemIds.Contains(poi.Id)))
                    .ToList();

                foreach (var po in affectedOrders)
                {
                    var poItemGroups = invoice.Items
                        .Where(i => i.PurchaseOrderItemId.HasValue)
                        .GroupBy(i => i.PurchaseOrderItemId!.Value);

                    foreach (var group in poItemGroups)
                    {
                        var poItem = po.Items.FirstOrDefault(i => i.Id == group.Key);
                        if (poItem != null)
                        {
                            var totalStockQty = group.Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));
                            var qtyInPoUom = poItem.ConversionFactor > 0
                                ? Math.Round(totalStockQty / poItem.ConversionFactor, 4)
                                : totalStockQty;

                            if (isReturnNote)
                            {
                                // Reversal of return restores billed quantity
                                poItem.BilledQty = Math.Round(poItem.BilledQty + Math.Abs(qtyInPoUom), 4);
                            }
                            else
                            {
                                poItem.BilledQty = Math.Max(0, Math.Round(poItem.BilledQty - qtyInPoUom, 4));
                            }
                        }
                    }
                    po.UpdateFulfillmentStatus();
                    await _purchaseOrderRepository.UpdateAsync(po, autoSave: true);
                }
            }
        }

        // Reverse PR BilledQty (domain service)
        var piMgrCancel = LazyServiceProvider.LazyGetRequiredService<PurchaseInvoiceManager>();
        await piMgrCancel.UpdateLinkedPurchaseReceiptBillingAsync(invoice, reverse: true);

        // Cancel linked TaxWithholdingEntry rows so cancelled PIs do not inflate FY cumulative TDS or LDC utilization
        await _taxWithholdingService.CancelEntriesForVoucherAsync("PurchaseInvoice", invoice.Id);

        // Reverse stock fulfillment tracking for linked PO and Material Request when UpdateStock=true (ERPNext PR #60208)
        if (invoice.UpdateStock)
        {
            await UpdateStockFulfillmentWithRetryAsync(invoice, isReversal: !invoice.IsReturn);
        }

        await _repository.UpdateAsync(invoice, autoSave: true);

        // Audit trail
        await _activityLog.LogCancelledAsync("PurchaseInvoice", invoice.Id, invoice.CompanyId,
            invoice.InvoiceNumber, "Posted", invoice.TenantId);

        // Inter-company cancellation cascade & unlink (ERPNext PR #71902):
        // cancelling this PI also cancels an unpaid Submitted/Posted linked SI (reversing PLE, GL, FX JEs,
        // and stock if UpdateStock) and clears stale back-references on already-cancelled counterparts.
        if (invoice.InterCompanyInvoiceId.HasValue)
        {
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            var linkedSi = await siRepo.FindAsync(invoice.InterCompanyInvoiceId.Value);
            if (linkedSi != null)
            {
                var unlinkPlan = Core.DomainServices.InterCompanyTransactionService.ResolveInterCompanyUnlinkOnCancel(
                    invoice.Id,
                    invoice.InterCompanyInvoiceId,
                    linkedSi.InterCompanyPurchaseInvoiceId,
                    hasCancelledCounterpartPointingToThis: linkedSi.Status == Core.DocumentStatus.Cancelled
                        && linkedSi.InterCompanyPurchaseInvoiceId == invoice.Id);

                if (linkedSi.Status is Core.DocumentStatus.Submitted or Core.DocumentStatus.Posted && linkedSi.AmountPaid <= 0)
                {
                    var prevStatus = linkedSi.Status;
                    linkedSi.Cancel();
                    if (prevStatus == Core.DocumentStatus.Posted)
                    {
                        await _postingOrchestrator.ReversePleForDocumentAsync("SalesInvoice", linkedSi.Id);
                        await _postingOrchestrator.ReverseGlForDocumentAsync("SalesInvoice", linkedSi.Id);
                        await _postingOrchestrator.ReverseExchangeGainLossJournalEntriesAsync("SalesInvoice", linkedSi.Id);
                        await LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.DeferredAccountingService>()
                            .ReverseRecognitionAsync(Accounting.DomainServices.DeferredAccountingService.RevenueReferenceType, linkedSi.Id);
                    }
                    if (linkedSi.UpdateStock)
                    {
                        var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>();
                        var linkedSles = await sleRepo.GetListAsync(s => s.VoucherType == "SalesInvoice" && s.VoucherId == linkedSi.Id && !s.IsCancelled);
                        foreach (var sle in linkedSles)
                        {
                            var revRate = sle.QuantityChange != 0m ? Math.Abs(sle.StockValueDifference / sle.QuantityChange) : sle.ValuationRate;
                            var revSle = await _valuationService.CreateLedgerEntryAsync(
                                linkedSi.CompanyId, sle.ItemId, sle.WarehouseId, linkedSi.IssueDate,
                                -sle.QuantityChange, revRate, voucherType: "SalesInvoice", voucherId: linkedSi.Id, tenantId: linkedSi.TenantId);
                            await _binService.ApplyStockMovementAsync(
                                sle.ItemId, sle.WarehouseId, -sle.QuantityChange, revSle.StockValueDifference, linkedSi.TenantId);
                        }
                    }
                    await siRepo.UpdateAsync(linkedSi, autoSave: true);
                    await _activityLog.LogCancelledAsync("SalesInvoice", linkedSi.Id, linkedSi.CompanyId,
                        linkedSi.InvoiceNumber, prevStatus.ToString(), linkedSi.TenantId);
                }
                else if (unlinkPlan.ClearReferenceOnCancelledCounterparts)
                {
                    linkedSi.InterCompanyPurchaseInvoiceId = null;
                    await siRepo.UpdateAsync(linkedSi, autoSave: true);
                }
            }
        }

        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);
    }

    /// <summary>
    /// Write off the outstanding amount on a posted purchase invoice.
    /// Used for small differences (e.g., supplier won't collect RM 0.50 rounding).
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseInvoices.Submit)]
    public async Task<PurchaseInvoiceDto> WriteOffAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);

        if (invoice.Status != Core.DocumentStatus.Posted)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (invoice.OutstandingAmount <= 0)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvoiceAlreadySettled);

        // ERPNext books a write-off as Dr Payable (party) / Cr Write Off Account. Without the GL
        // entry the PLE is cleared but the Accounts Payable ledger keeps the balance forever.
        var writeOffAmount = invoice.OutstandingAmount;
        var company = await _companyRepository.GetAsync(invoice.CompanyId);
        var writeOffAccountId = invoice.WriteOffAccountId ?? company.DefaultExpenseAccountId;
        if (!writeOffAccountId.HasValue)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please enter a Write Off Account (or set a default expense account on the Company).");

        var fyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<FiscalYear, Guid>>();
        var fyQuery = await fyRepo.GetQueryableAsync();
        var today = MalaysiaTime.Now;
        var todayDate = today.Date;
        var fy = fyQuery
            .Where(f => f.CompanyId == invoice.CompanyId && !f.IsClosed)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= todayDate && f.EndDate.Date >= todayDate);
        if (fy == null)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "No open fiscal year covers today's date; cannot post the write-off.");

        invoice.ValidateWriteOffAmount(invoice.WriteOffAmount + writeOffAmount);

        var je = new JournalEntry(GuidGenerator.Create(), invoice.CompanyId, fy.Id, today, invoice.TenantId)
        {
            ReferenceType = "PurchaseInvoice",
            ReferenceId = invoice.Id,
            Narration = $"Write-off: {invoice.InvoiceNumber}",
        };
        var numGen = LazyServiceProvider?.LazyGetService<Core.DomainServices.IDocumentNumberGenerator>();
        if (numGen != null)
        {
            try
            {
                je.EntryNumber = await numGen.GenerateAsync("JournalEntry", invoice.CompanyId, today);
            }
            catch (Volo.Abp.BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
            {
                try
                {
                    je.EntryNumber = await numGen.GenerateAsync("JE", invoice.CompanyId, today);
                }
                catch (Volo.Abp.BusinessException innerEx) when (innerEx.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
                {
                    je.EntryNumber = $"JE-WO-{today:yyyyMMdd}-{GuidGenerator.Create().ToShortCode()}";
                }
            }
        }
        je.AddLineWithParty(invoice.CreditToAccountId, writeOffAmount, true,
            invoice.SupplierId, "Supplier", null, $"Write-off: {invoice.InvoiceNumber}");
        je.AddLine(writeOffAccountId.Value, writeOffAmount, false, $"Write-off: {invoice.InvoiceNumber}");
        je.Validate();
        je.Post();
        await LazyServiceProvider!.LazyGetRequiredService<IRepository<JournalEntry, Guid>>().InsertAsync(je);

        invoice.SetWriteOff(invoice.WriteOffAmount + writeOffAmount, writeOffAccountId, invoice.WriteOffCostCenterId);
        await _postingOrchestrator.ReversePleForDocumentAsync("PurchaseInvoice", invoice.Id);
        await _repository.UpdateAsync(invoice, autoSave: true);
        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);
    }

    /// <summary>
    /// Blocks this invoice from payment, independent of any Supplier-level hold.
    /// Per purchase-invoice skill: release_date (if set) must be a future date.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseInvoices.Edit)]
    public async Task<PurchaseInvoiceDto> BlockAsync(Guid id, string? holdComment, DateTime? releaseDate)
    {
        var invoice = await _repository.GetAsync(id);
        invoice.SetHold(true, holdComment, releaseDate);
        await _repository.UpdateAsync(invoice, autoSave: true);
        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);
    }

    /// <summary>Unblocks this invoice, clearing OnHold/HoldComment/ReleaseDate.</summary>
    [Authorize(MyERPPermissions.PurchaseInvoices.Edit)]
    public async Task<PurchaseInvoiceDto> UnblockAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);
        invoice.SetHold(false, null, null);
        await _repository.UpdateAsync(invoice, autoSave: true);
        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(invoice);
    }

    /// <summary>
    /// Amend a cancelled Purchase Invoice — creates a new draft copy with amendment link.
    /// Per DO-NOT: only Cancelled documents can be amended.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseInvoices.Create)]
    public async Task<PurchaseInvoiceDto> AmendAsync(Guid id)
    {
        var original = await _repository.GetAsync(id);
        var amendService = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.DocumentAmendmentService>();

        amendService.ValidateCanAmend(original.Status);
        var newNumber = amendService.GenerateAmendedNumber(original.InvoiceNumber, original.AmendmentIndex + 1);

        var amended = new PurchaseInvoice(
            GuidGenerator.Create(),
            original.CompanyId,
            original.SupplierId,
            newNumber,
            MalaysiaTime.Today,
            original.TenantId);

        amended.AmendedFromId = original.Id;
        amended.AmendmentIndex = original.AmendmentIndex + 1;
        amended.BranchId = original.BranchId;
        amended.CreditToAccountId = original.CreditToAccountId;
        amended.CurrencyCode = original.CurrencyCode;
        amended.ExchangeRate = original.ExchangeRate;
        amended.PriceListId = original.PriceListId;
        amended.CostCenterId = original.CostCenterId;
        amended.ProjectId = original.ProjectId;
        amended.BillingAddressId = original.BillingAddressId;
        amended.SupplierInvoiceNumber = original.SupplierInvoiceNumber;
        amended.PaymentTermsTemplateId = original.PaymentTermsTemplateId;
        amended.TermsAndConditionsId = original.TermsAndConditionsId;
        amended.Terms = original.Terms;
        amended.Notes = original.Notes;
        amended.UpdateStock = original.UpdateStock;
        amended.WarehouseId = original.WarehouseId;
        amended.RejectedWarehouseId = original.RejectedWarehouseId;
        amended.IsSubcontracted = original.IsSubcontracted;
        amended.IsReturn = original.IsReturn;
        amended.IsDebitNote = original.IsDebitNote;
        amended.IsReturnRefund = original.IsReturnRefund;
        amended.ReturnAgainstId = original.ReturnAgainstId;
        amended.UpdateBilledAmountInPurchaseOrder = original.UpdateBilledAmountInPurchaseOrder;
        amended.IsSubmitToLhdn = original.IsSubmitToLhdn;
        amended.SupplierTin = original.SupplierTin;
        amended.BuyerTin = original.BuyerTin;
        amended.EInvoiceDocType = original.EInvoiceDocType;
        amended.OriginalInvoiceNumber = original.OriginalInvoiceNumber;
        amended.OriginalInvoiceUuid = original.OriginalInvoiceUuid;
        amended.AdditionalDiscountPercentage = original.AdditionalDiscountPercentage;
        amended.DiscountAmount = original.DiscountAmount;
        amended.ApplyDiscountOn = original.ApplyDiscountOn;

        foreach (var item in original.Items)
        {
            amended.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom, item.WarehouseId, materialRequestItemId: item.MaterialRequestItemId);
            var added = amended.Items[^1];
            added.StockUom = item.StockUom;
            added.ConversionFactor = item.ConversionFactor;
            added.PurchaseOrderItemId = item.PurchaseOrderItemId;
            added.PurchaseReceiptItemId = item.PurchaseReceiptItemId;
            added.PurchaseInvoiceItemId = item.PurchaseInvoiceItemId;
            added.SalesInvoiceItemId = item.SalesInvoiceItemId;
            added.TaxCategoryId = item.TaxCategoryId;
            added.ClassificationCode = item.ClassificationCode;
            if (item.EnableDeferredExpense)
            {
                added.EnableDeferredExpense = true;
                added.DeferredExpenseAccountId = item.DeferredExpenseAccountId;
                added.ServiceStartDate = item.ServiceStartDate;
                added.ServiceEndDate = item.ServiceEndDate;
                added.ServiceStopDate = item.ServiceStopDate;
            }
        }

        await _repository.InsertAsync(amended, autoSave: true);
        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(amended);
    }

    [Authorize(MyERPPermissions.PurchaseInvoices.Create)]
    public async Task<PurchaseInvoiceDto> CreateDebitNoteAsync(Guid purchaseInvoiceId)
    {
        var original = await _repository.GetAsync(purchaseInvoiceId);
        if (original.Status != Core.DocumentStatus.Posted && original.Status != Core.DocumentStatus.Submitted)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot create debit note against draft or cancelled invoice");
        }

        var newNumber = await _numberGenerator.GenerateAsync("PurchaseInvoice", original.CompanyId);
        var debitNote = new PurchaseInvoice(
            GuidGenerator.Create(),
            original.CompanyId,
            original.SupplierId,
            newNumber,
            MalaysiaTime.Today,
            original.TenantId);

        debitNote.IsDebitNote = true;
        debitNote.ReturnAgainstId = original.Id;
        debitNote.CreditToAccountId = original.CreditToAccountId;
        debitNote.CurrencyCode = original.CurrencyCode;
        debitNote.ExchangeRate = original.ExchangeRate;
        debitNote.PriceListId = original.PriceListId;
        debitNote.CostCenterId = original.CostCenterId;
        debitNote.ProjectId = original.ProjectId;
        debitNote.SupplierTin = original.SupplierTin;
        debitNote.BuyerTin = original.BuyerTin;
        debitNote.IsSubmitToLhdn = original.IsSubmitToLhdn;
        debitNote.UpdateStock = false;
        debitNote.UpdateBilledAmountInPurchaseOrder = false;
        debitNote.EInvoiceDocType = EInvoiceDocumentType.SelfBilledDebitNote;

        foreach (var item in original.Items)
        {
            debitNote.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom);
            var added = debitNote.Items.Last();
            added.PurchaseOrderItemId = item.PurchaseOrderItemId;
            added.PurchaseReceiptItemId = item.PurchaseReceiptItemId;
            added.MaterialRequestItemId = item.MaterialRequestItemId;
            added.SalesInvoiceItemId = item.SalesInvoiceItemId;
            added.StockUom = item.StockUom;
            added.ConversionFactor = item.ConversionFactor;
            added.TaxCategoryId = item.TaxCategoryId;
            added.ClassificationCode = item.ClassificationCode;
        }

        await _repository.InsertAsync(debitNote, autoSave: true);
        return ObjectMapper.Map<PurchaseInvoice, PurchaseInvoiceDto>(debitNote);
    }

    [Authorize(MyERPPermissions.PurchaseInvoices.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);
        if (invoice.Status != Core.DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft invoices can be deleted");
        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Returns unbilled Purchase Receipt items for a supplier.
    /// Per ERPNext PI form "Get Items From Purchase Receipt": fetches PR items
    /// where billed_qty &lt; qty (partially or fully unbilled).
    /// Most common PI creation workflow: bill against verified goods receipts.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseInvoices.Create)]
    public async Task<List<UnbilledReceiptItemDto>> GetUnbilledReceiptItemsAsync(
        Guid supplierId, Guid? companyId = null)
    {
        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var prQuery = await prRepo.GetQueryableAsync();

        var query = prQuery.Where(pr =>
            pr.SupplierId == supplierId &&
            (pr.Status == Core.DocumentStatus.Posted || pr.Status == Core.DocumentStatus.Submitted) &&
            !pr.IsReturn);

        if (companyId.HasValue)
            query = query.Where(pr => pr.CompanyId == companyId.Value);

        var receipts = query.ToList();
        var receiptIds = receipts.Select(r => r.Id).ToHashSet();

        // Per ERPNext commits d82d54cf42 & e460e60a30: load submitted return receipts against these PRs
        var returnReceipts = receiptIds.Count > 0
            ? prQuery.Where(r => r.IsReturn
                && r.ReturnAgainstId.HasValue
                && receiptIds.Contains(r.ReturnAgainstId.Value)
                && (r.Status == Core.DocumentStatus.Posted || r.Status == Core.DocumentStatus.Submitted))
                .ToList()
            : new List<PurchaseReceipt>();

        // Per Buying Settings "Bill for Rejected Quantity in Purchase Invoice": when enabled,
        // rejected qty is billable too (e.g. supplier charges for rejected goods returned to them).
        var billForRejectedQty = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.BillForRejectedQty);

        var result = new List<UnbilledReceiptItemDto>();
        foreach (var pr in receipts)
        {
            var prReturns = returnReceipts.Where(r => r.ReturnAgainstId == pr.Id).ToList();
            foreach (var item in pr.Items)
            {
                // Closed, or received against an invoice that already bills it
                if (item.IsClosed || item.PurchaseInvoiceItemId.HasValue) continue;
                var origFactor = item.ConversionFactor > 0 ? item.ConversionFactor : 1m;
                var returnedInOrigUom = prReturns
                    .SelectMany(r => r.Items)
                    .Where(ri => ri.ItemId == item.ItemId
                        && (!ri.PurchaseOrderItemId.HasValue || !item.PurchaseOrderItemId.HasValue || ri.PurchaseOrderItemId == item.PurchaseOrderItemId)
                        && (billForRejectedQty || !ri.ReturnQtyFromRejectedWarehouse))
                    .Sum(ri => Math.Abs(ri.Quantity) * ((ri.ConversionFactor > 0 ? ri.ConversionFactor : 1m) / origFactor));

                var billableQty = billForRejectedQty ? item.Quantity + item.RejectedQty : item.Quantity;
                var unbilledQty = Math.Max(0, Math.Round(billableQty - returnedInOrigUom - item.BilledQty, 4));
                if (unbilledQty > 0)
                {
                    result.Add(new UnbilledReceiptItemDto
                    {
                        PurchaseReceiptId = pr.Id,
                        ReceiptNumber = pr.ReceiptNumber,
                        ReceiptDate = pr.PostingDate,
                        ItemId = item.ItemId,
                        ItemName = item.Description,
                        Quantity = unbilledQty,
                        Rate = item.UnitPrice,
                        Uom = item.Uom,
                        PurchaseReceiptItemId = item.Id,
                        PurchaseOrderItemId = item.PurchaseOrderItemId,
                    });
                }
            }
        }

        return result.OrderBy(r => r.ReceiptDate).ThenBy(r => r.ItemName).ToList();
    }

    /// <summary>
    /// Returns unbilled Purchase Order items for a supplier.
    /// Per ERPNext PI form "Get Items From Purchase Order": fetches PO items
    /// where billed_qty &lt; qty (partially or fully unbilled).
    /// Used for direct billing from orders (service purchases without PR).
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseInvoices.Create)]
    public async Task<List<UnbilledPurchaseOrderItemDto>> GetUnbilledPurchaseOrderItemsAsync(
        Guid supplierId, Guid? companyId = null)
    {
        var poQuery = await _purchaseOrderRepository.GetQueryableAsync();

        var query = poQuery.Where(po =>
            po.SupplierId == supplierId &&
            po.Status != Core.DocumentStatus.Draft &&
            po.Status != Core.DocumentStatus.Cancelled &&
            po.Status != Core.DocumentStatus.Closed);

        if (companyId.HasValue)
            query = query.Where(po => po.CompanyId == companyId.Value);

        // Per ERPNext PR #59010 / commit 5dfd21cce6: list billable purchase orders oldest first
        var orders = query.OrderBy(po => po.OrderDate).ThenBy(po => po.CreationTime).ToList();

        var result = new List<UnbilledPurchaseOrderItemDto>();
        foreach (var po in orders)
        {
            // Per ERPNext PR #58966 / PR #58816: exclude fully billed orders
            if (po.PerBilled >= 100m && po.Items.All(i => i.PendingBillingQty <= 0)) continue;

            foreach (var item in po.Items)
            {
                var unbilledQty = item.PendingBillingQty;
                if (unbilledQty > 0)
                {
                    result.Add(new UnbilledPurchaseOrderItemDto
                    {
                        PurchaseOrderId = po.Id,
                        OrderNumber = po.OrderNumber,
                        OrderDate = po.OrderDate,
                        ItemId = item.ItemId,
                        ItemName = item.Description,
                        Quantity = unbilledQty,
                        Rate = item.UnitPrice,
                        Uom = item.Uom,
                        PurchaseOrderItemId = item.Id,
                    });
                }
            }
        }

        return result.OrderBy(r => r.OrderDate).ThenBy(r => r.ItemName).ToList();
    }

    /// <summary>
    /// Gets unbilled items from submitted Purchase Receipts for a supplier.
    /// Per ERPNext PI form: "Get Items from Purchase Receipt" button populates items
    /// from received goods that haven't been billed yet.
    /// Formula: pending = qty - billed_qty (per PurchaseReceiptItem.PendingBillingQty)
    /// Enables: 3-way matching (PO→PR→PI) and bill-on-receipt workflows.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseInvoices.Create)]
    public async Task<List<UnbilledPurchaseReceiptItemDto>> GetUnbilledPurchaseReceiptItemsAsync(
        Guid supplierId, Guid? companyId = null)
    {
        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var prQuery = (await prRepo.WithDetailsAsync()).AsQueryable();

        var query = prQuery.Where(pr =>
            pr.SupplierId == supplierId &&
            !pr.IsReturn &&
            pr.Status != Core.DocumentStatus.Draft &&
            pr.Status != Core.DocumentStatus.Cancelled);

        if (companyId.HasValue)
            query = query.Where(pr => pr.CompanyId == companyId.Value);

        // Per ERPNext PR #59010 / commit 5dfd21cce6: list billable purchase receipts oldest first
        var receipts = query.OrderBy(pr => pr.PostingDate).ThenBy(pr => pr.CreationTime).ToList();
        var receiptIds = receipts.Select(r => r.Id).ToHashSet();

        // Per ERPNext commits d82d54cf42 & e460e60a30: load submitted return receipts against these PRs
        var returnReceipts = receiptIds.Count > 0
            ? prQuery.Where(r => r.IsReturn
                && r.ReturnAgainstId.HasValue
                && receiptIds.Contains(r.ReturnAgainstId.Value)
                && r.Status != Core.DocumentStatus.Draft
                && r.Status != Core.DocumentStatus.Cancelled)
                .ToList()
            : new List<PurchaseReceipt>();

        var billForRejectedQty = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.BillForRejectedQty);

        var result = new List<UnbilledPurchaseReceiptItemDto>();
        foreach (var pr in receipts)
        {
            // Per ERPNext PR #58966 / commit 5f216c5d55: exclude fully billed receipts
            if (pr.PerBilled >= 100m) continue;
            var prReturns = returnReceipts.Where(r => r.ReturnAgainstId == pr.Id).ToList();
            foreach (var item in pr.Items)
            {
                // Closed, or received against an invoice that already bills it
                if (item.IsClosed || item.PurchaseInvoiceItemId.HasValue) continue;
                var origFactor = item.ConversionFactor > 0 ? item.ConversionFactor : 1m;
                var returnedInOrigUom = prReturns
                    .SelectMany(r => r.Items)
                    .Where(ri => ri.ItemId == item.ItemId
                        && (!ri.PurchaseOrderItemId.HasValue || !item.PurchaseOrderItemId.HasValue || ri.PurchaseOrderItemId == item.PurchaseOrderItemId)
                        && (billForRejectedQty || !ri.ReturnQtyFromRejectedWarehouse))
                    .Sum(ri => Math.Abs(ri.Quantity) * ((ri.ConversionFactor > 0 ? ri.ConversionFactor : 1m) / origFactor));

                var billableQty = billForRejectedQty ? item.Quantity + item.RejectedQty : item.Quantity;
                var unbilledQty = Math.Max(0, Math.Round(billableQty - returnedInOrigUom - item.BilledQty, 4));
                if (unbilledQty > 0)
                {
                    result.Add(new UnbilledPurchaseReceiptItemDto
                    {
                        PurchaseReceiptId = pr.Id,
                        ReceiptNumber = pr.ReceiptNumber,
                        ReceiptDate = pr.PostingDate,
                        ItemId = item.ItemId,
                        ItemName = item.Description,
                        Quantity = unbilledQty,
                        Rate = item.UnitPrice,
                        Uom = item.Uom,
                        PurchaseReceiptItemId = item.Id,
                        PurchaseOrderItemId = item.PurchaseOrderItemId,
                        WarehouseId = item.WarehouseId ?? pr.WarehouseId,
                    });
                }
            }
        }

        return result.OrderBy(r => r.ReceiptDate).ThenBy(r => r.ItemName).ToList();
    }

    /// <summary>
    /// Get payment entries that have been made against this invoice.
    /// </summary>
    public async Task<List<InvoicePaymentDto>> GetPaymentsAsync(Guid id)
    {
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var payments = peQuery
            .Where(pe => pe.AgainstInvoiceId == id
                         || pe.References.Any(r => r.ReferenceType == "PurchaseInvoice" && r.ReferenceId == id))
            .OrderByDescending(pe => pe.PostingDate)
            .Select(pe => new InvoicePaymentDto
            {
                Id = pe.Id,
                PaymentNumber = pe.PaymentNumber ?? pe.Id.ToShortCode(),
                PostingDate = pe.PostingDate,
                Amount = pe.PaidAmount,
                Status = pe.Status.ToString()
            }).ToList();
        return payments;
    }

    /// <summary>
    /// Updates PO ReceivedQty and Material Request ReceivedQuantity when Purchase Invoice has UpdateStock=true.
    /// Supports combining receipt quantities on mixed receipts per ERPNext PR #60208 / commit ba48a9d0ad.
    /// </summary>
    private async Task UpdateStockFulfillmentWithRetryAsync(PurchaseInvoice invoice, bool isReversal)
    {
        if (!invoice.UpdateStock) return;

        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var mrManager = LazyServiceProvider.LazyGetRequiredService<MyERP.Purchasing.DomainServices.MaterialRequestManager>();

        var poItemIds = invoice.Items
            .Where(i => i.PurchaseOrderItemId.HasValue)
            .Select(i => i.PurchaseOrderItemId!.Value)
            .Distinct()
            .ToList();

        List<PurchaseOrder> affectedOrders = new();
        if (poItemIds.Count > 0)
        {
            var orderQuery = await poRepo.GetQueryableAsync();
            affectedOrders = orderQuery
                .Where(po => po.Items.Any(poi => poItemIds.Contains(poi.Id)))
                .ToList();
        }

        var prItemIds = invoice.Items
            .Where(i => i.PurchaseReceiptItemId.HasValue)
            .Select(i => i.PurchaseReceiptItemId!.Value)
            .Distinct()
            .ToList();

        List<PurchaseReceipt> affectedReceipts = new();
        if (prItemIds.Count > 0)
        {
            var prQuery = await prRepo.GetQueryableAsync();
            affectedReceipts = prQuery
                .Where(pr => pr.Items.Any(pri => prItemIds.Contains(pri.Id)))
                .ToList();
        }

        // 1. Update PO ReceivedQty (stock-updating invoice acts as receipt against PO)
        if (affectedOrders.Count > 0)
        {
            foreach (var po in affectedOrders)
            {
                var poItemGroups = invoice.Items
                    .Where(i => i.PurchaseOrderItemId.HasValue)
                    .GroupBy(i => i.PurchaseOrderItemId!.Value);

                foreach (var group in poItemGroups)
                {
                    var poItem = po.Items.FirstOrDefault(i => i.Id == group.Key);
                    if (poItem == null) continue;

                    var totalStockQty = group.Sum(i => Math.Abs(i.Quantity) * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));
                    var qtyInPoUom = poItem.ConversionFactor > 0
                        ? Math.Round(totalStockQty / poItem.ConversionFactor, 4)
                        : totalStockQty;

                    if (isReversal)
                    {
                        poItem.ReceivedQty = Math.Max(0, Math.Round(poItem.ReceivedQty - qtyInPoUom, 4));
                    }
                    else
                    {
                        poItem.ReceivedQty = Math.Round(poItem.ReceivedQty + qtyInPoUom, 4);
                        var receiptDate = MalaysiaTime.Today;
                        poItem.FirstReceiptDate ??= receiptDate;
                        poItem.LastReceiptDate = receiptDate;
                    }
                }
                po.UpdateFulfillmentStatus();
                await poRepo.UpdateAsync(po, autoSave: true);
            }
        }

        // 2. Update Material Request ReceivedQuantity
        var mrLines = new List<(Guid MaterialRequestItemId, decimal Quantity)>();
        foreach (var item in invoice.Items)
        {
            var mrItemId = item.MaterialRequestItemId;
            if (!mrItemId.HasValue && item.PurchaseOrderItemId.HasValue)
            {
                var poItem = affectedOrders.SelectMany(p => p.Items).FirstOrDefault(i => i.Id == item.PurchaseOrderItemId.Value);
                if (poItem?.MaterialRequestItemId != null)
                {
                    mrItemId = poItem.MaterialRequestItemId;
                    item.MaterialRequestItemId = mrItemId;
                }
            }
            if (!mrItemId.HasValue && item.PurchaseReceiptItemId.HasValue)
            {
                var prItem = affectedReceipts.SelectMany(r => r.Items).FirstOrDefault(i => i.Id == item.PurchaseReceiptItemId.Value);
                if (prItem?.MaterialRequestItemId != null)
                {
                    mrItemId = prItem.MaterialRequestItemId;
                    item.MaterialRequestItemId = mrItemId;
                }
            }

            if (mrItemId.HasValue)
            {
                var stockQty = Math.Abs(item.StockQty);
                if (stockQty > 0)
                {
                    mrLines.Add((mrItemId.Value, stockQty));
                }
            }
        }

        if (mrLines.Count > 0)
        {
            await mrManager.UpdateReceiptFulfillmentForItemsAsync(mrLines, reverse: isReversal);
        }
    }

    private async Task PopulateMissingItemClassificationCodesAsync(PurchaseInvoice invoice)
    {
        var missingIds = invoice.Items
            .Where(i => (string.IsNullOrWhiteSpace(i.ClassificationCode) || !i.TaxCategoryId.HasValue) && i.ItemId != Guid.Empty)
            .Select(i => i.ItemId)
            .Distinct()
            .ToList();
        if (missingIds.Count == 0)
            return;

        var itemRepo = _itemRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Item, Guid>>();
        if (itemRepo == null)
            return;

        var masterItems = await itemRepo.GetListAsync(i => missingIds.Contains(i.Id));
        if (masterItems == null)
            return;
        var itemMap = masterItems.ToDictionary(i => i.Id);
        foreach (var piItem in invoice.Items)
        {
            if (itemMap.TryGetValue(piItem.ItemId, out var masterItem))
            {
                if (string.IsNullOrWhiteSpace(piItem.ClassificationCode) && !string.IsNullOrWhiteSpace(masterItem.LhdnClassificationCode))
                {
                    piItem.ClassificationCode = masterItem.LhdnClassificationCode;
                }
                piItem.TaxCategoryId ??= masterItem.TaxCategoryId;
            }
        }
    }

    private async Task<decimal> ResolvePostedTransitQtyAsync(
        Guid invoiceId, Guid itemId, Guid warehouseId, bool outward, decimal fallbackQty,
        bool cancelled = false, Guid? voucherDetailNo = null)
    {
        var found = await TryResolveTransitSleQtyAsync(invoiceId, itemId, warehouseId, outward, cancelled, voucherDetailNo);
        return found ?? fallbackQty;
    }

    private Task<decimal?> ResolveRepostedTransitQtyAsync(
        Guid invoiceId, Guid itemId, Guid warehouseId, bool outward, Guid? voucherDetailNo = null)
    {
        return TryResolveTransitSleQtyAsync(invoiceId, itemId, warehouseId, outward, cancelled: true, voucherDetailNo);
    }

    private async Task<decimal?> TryResolveTransitSleQtyAsync(
        Guid invoiceId, Guid itemId, Guid warehouseId, bool outward, bool cancelled, Guid? voucherDetailNo)
    {
        var sleRepo = LazyServiceProvider?.LazyGetService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>();
        if (sleRepo == null) return null;

        try
        {
            var query = await sleRepo.GetQueryableAsync();
            if (query == null) return null;

            var baseMatches = query
                .Where(s => s.VoucherType == "PurchaseInvoice"
                    && s.VoucherId == invoiceId
                    && s.ItemId == itemId
                    && s.WarehouseId == warehouseId
                    && s.IsCancelled == cancelled
                    && (outward ? s.QuantityChange < 0m : s.QuantityChange > 0m))
                .OrderBy(s => s.CreationTime)
                .Select(s => new { s.VoucherDetailNo, s.QuantityChange })
                .ToList();

            if (voucherDetailNo.HasValue)
            {
                var detailMatch = baseMatches.FirstOrDefault(m => m.VoucherDetailNo == voucherDetailNo.Value);
                if (detailMatch != null)
                {
                    return Math.Abs(detailMatch.QuantityChange);
                }
            }

            if (baseMatches.Count > 0)
            {
                return Math.Abs(baseMatches[0].QuantityChange);
            }
        }
        catch
        {
            // Unit tests where StockLedgerEntry queryable is not configured
        }

        return null;
    }
}
