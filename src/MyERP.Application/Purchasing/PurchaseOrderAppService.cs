using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using Microsoft.Extensions.Logging;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Projects.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Purchasing.DomainServices;
using MyERP.Shared;
using MyERP.Workflow.DomainServices;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Purchasing;

[Authorize(MyERPPermissions.PurchaseOrders.Default)]
public class PurchaseOrderAppService : ApplicationService, IPurchaseOrderAppService
{
    private readonly IRepository<PurchaseOrder, Guid> _repository;
    private readonly IRepository<MaterialRequest, Guid> _materialRequestRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Supplier, Guid> _supplierRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<DocumentActivityLog, Guid> _activityLogRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly BinService _binService;
    private readonly BudgetValidationService _budgetValidation;
    private readonly ApprovalWorkflowManager _approvalManager;
    private readonly TransactionValidationService _transactionValidation;
    private readonly ItemTransactionValidationService _itemValidation;
    private readonly PricingRuleApplicationService _pricingRuleService;
    private readonly PurchaseOrderManager _purchaseOrderManager;
    private readonly ChildItemUpdateService _childItemUpdateService;
    private readonly ItemDefaultsResolutionService _itemDefaultsResolution;

    public PurchaseOrderAppService(
        IRepository<PurchaseOrder, Guid> repository,
        IRepository<MaterialRequest, Guid> materialRequestRepository,
        IRepository<Item, Guid> itemRepository,
        IRepository<Supplier, Guid> supplierRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<DocumentActivityLog, Guid> activityLogRepository,
        IDocumentNumberGenerator numberGenerator,
        BinService binService,
        BudgetValidationService budgetValidation,
        ApprovalWorkflowManager approvalManager,
        TransactionValidationService transactionValidation,
        ItemTransactionValidationService itemValidation,
        PricingRuleApplicationService pricingRuleService,
        PurchaseOrderManager purchaseOrderManager,
        ChildItemUpdateService childItemUpdateService,
        ItemDefaultsResolutionService itemDefaultsResolution)
    {
        _repository = repository;
        _materialRequestRepository = materialRequestRepository;
        _itemRepository = itemRepository;
        _supplierRepository = supplierRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _activityLogRepository = activityLogRepository;
        _numberGenerator = numberGenerator;
        _binService = binService;
        _budgetValidation = budgetValidation;
        _approvalManager = approvalManager;
        _transactionValidation = transactionValidation;
        _itemValidation = itemValidation;
        _pricingRuleService = pricingRuleService;
        _purchaseOrderManager = purchaseOrderManager;
        _childItemUpdateService = childItemUpdateService;
        _itemDefaultsResolution = itemDefaultsResolution;
    }

    public async Task<PurchaseOrderDto> GetAsync(Guid id)
    {
        var po = await _repository.GetAsync(id);
        var dto = ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
        dto.SupplierName = await ResolveSupplierNameAsync(po.SupplierId);

        var supplier = await _supplierRepository.FindAsync(po.SupplierId);
        dto.IsInternalSupplier = supplier?.RepresentsCompanyId.HasValue ?? false;

        var (canViewCounterpart, canCreateCounterpart) = await Core.InterCompanyPermissionHelper.GetCounterpartPermissionsAsync(
            AuthorizationService,
            MyERPPermissions.SalesOrders.Default,
            MyERPPermissions.SalesOrders.Create);

        var hasLinkedSo = false;
        if (po.InterCompanySalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
            var linkedSo = await soRepo.FindAsync(po.InterCompanySalesOrderId.Value);
            if (linkedSo != null && linkedSo.Status != Core.DocumentStatus.Cancelled)
            {
                hasLinkedSo = true;
                if (canViewCounterpart)
                {
                    dto.InterCompanySalesOrderNumber = linkedSo.OrderNumber;
                    var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.Company, Guid>>();
                    var company = await companyRepo.FindAsync(linkedSo.CompanyId);
                    dto.InterCompanyCompanyName = company?.Name;
                }
                else
                {
                    dto.InterCompanySalesOrderId = null;
                }
            }
            else
            {
                dto.InterCompanySalesOrderId = null;
            }
        }

        var isSubmittedActive = po.Status != Core.DocumentStatus.Draft
            && po.Status != Core.DocumentStatus.Cancelled
            && po.Status != Core.DocumentStatus.Closed;
        dto.CanCreateInterCompanySalesOrder = canCreateCounterpart
            && isSubmittedActive
            && dto.IsInternalSupplier
            && !hasLinkedSo
            && po.Items.Any(i => !i.IsClosed);

        return dto;
    }

    /// <summary>
    /// Creates an inter-company Sales Order in the supplier's represented company
    /// from a submitted Purchase Order (ERPNext PR #66964).
    /// </summary>
    [Authorize(MyERPPermissions.SalesOrders.Create)]
    public async Task<Sales.SalesOrderDto> CreateInterCompanySalesOrderAsync(Guid id)
    {
        var po = await _repository.GetAsync(id);
        if (po.Status == Core.DocumentStatus.Draft || po.Status == Core.DocumentStatus.Cancelled || po.Status == Core.DocumentStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion)
                .WithData("documentType", "PurchaseOrder");
        }

        var supplier = await _supplierRepository.GetAsync(po.SupplierId);
        if (!supplier.RepresentsCompanyId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InterCompanyPartyMismatch)
                .WithData("supplier", supplier.Name);
        }

        var interCompanyService = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.InterCompanyTransactionService>();
        var soId = await interCompanyService.CreateSalesOrderFromPurchaseOrderAsync(
            po,
            async (type, companyId) => await _numberGenerator.GenerateAsync(type, companyId),
            po.TenantId);

        if (!soId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Inter-company Sales Order already exists or no matching internal customer found.");
        }

        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        var createdSo = await soRepo.GetAsync(soId.Value);
        return ObjectMapper.Map<MyERP.Sales.Entities.SalesOrder, Sales.SalesOrderDto>(createdSo);
    }

    public async Task<PagedResultDto<PurchaseOrderDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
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
            var filter = input.Filter; query = query.Where(x => x.OrderNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<Core.DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            query = query.Where(x => x.OrderDate >= fromDate);
        }

        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            query = query.Where(x => x.OrderDate < toDateExclusive);
        }

        var count = query.Count();
        var sorted = SortingHelper.ApplySorting(query, input.Sorting,
            q => q.OrderByDescending(x => x.OrderDate),
            ("orderNumber", x => x.OrderNumber),
            ("orderDate", x => x.OrderDate),
            ("grandTotal", x => x.GrandTotal),
            ("status", x => x.Status));
        var list = sorted
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var dtos = list.Select(x => ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(x)).ToList();

        // Batch-resolve supplier names
        var supplierIds = list.Select(x => x.SupplierId).Distinct().ToList();
        var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.Supplier, Guid>>();
        var suppQuery = await supplierRepo.GetQueryableAsync();
        var supplierNames = suppQuery.Where(s => supplierIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name }).ToList()
            .ToDictionary(s => s.Id, s => s.Name);
        foreach (var dto in dtos)
            dto.SupplierName = supplierNames.GetValueOrDefault(dto.SupplierId);

        return new PagedResultDto<PurchaseOrderDto>(count, dtos);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<PurchaseOrderDto> CreateAsync(CreatePurchaseOrderDto input)
    {
        // Input validation
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));
        Check.NotDefaultOrNull<Guid>(input.SupplierId, nameof(input.SupplierId));
        if (input.Items == null || input.Items.Count == 0)
            throw new Volo.Abp.BusinessException("MyERP:01007")
                .WithData("documentType", "Purchase Order");

        // Validate posting date is not in future
        _transactionValidation.ValidatePostingDate(input.OrderDate);

        // Validate all items are active
        var itemIds = input.Items.Select(i => i.ItemId).ToList();
        await _itemValidation.ValidateItemsForTransactionAsync(itemIds);
        await _itemValidation.ValidateItemUomsForTransactionAsync(input.CompanyId, input.Items.Select(i => (i.ItemId, (string?)i.Uom)));

        if (input.CostCenterId.HasValue)
        {
            var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenter, Guid>>();
            var cc = await ccRepo.FindAsync(input.CostCenterId.Value);
            if (cc != null && cc.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("costCenterCompany", cc.CompanyId)
                    .WithData("purchaseOrderCompany", input.CompanyId);
            }
            if (cc?.IsGroup == true)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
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
                    .WithData("purchaseOrderCompany", input.CompanyId);
            }
        }

        var warehouseIds = input.Items
            .Where(i => i.WarehouseId.HasValue)
            .Select(i => i.WarehouseId!.Value)
            .Distinct()
            .ToList();
        if (warehouseIds.Count > 0)
        {
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
            var warehouses = await whRepo.GetListAsync(w => warehouseIds.Contains(w.Id));
            var mismatch = warehouses.FirstOrDefault(w => w.CompanyId != input.CompanyId);
            if (mismatch != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("warehouseCompany", mismatch.CompanyId)
                    .WithData("purchaseOrderCompany", input.CompanyId);
            }
            // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
            var groupWarehouse = warehouses.FirstOrDefault(w => w.IsGroup);
            if (groupWarehouse != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group warehouse '{groupWarehouse.Name}' cannot be used in stock transactions.");
            }
        }

        var expenseAcctIds = input.Items
            .Where(i => i.ExpenseAccountId.HasValue)
            .Select(i => i.ExpenseAccountId!.Value)
            .Distinct()
            .ToList();
        if (expenseAcctIds.Count > 0)
        {
            var acctRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
            var accounts = await acctRepo.GetListAsync(a => expenseAcctIds.Contains(a.Id));
            var mismatch = accounts.FirstOrDefault(a => a.CompanyId != input.CompanyId);
            if (mismatch != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("accountCompany", mismatch.CompanyId)
                    .WithData("purchaseOrderCompany", input.CompanyId);
            }
            var groupAccount = accounts.FirstOrDefault(a => a.IsGroup);
            if (groupAccount != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                    .WithData("accountCode", groupAccount.AccountCode)
                    .WithData("accountName", groupAccount.AccountName);
            }
        }

        await ValidateBlanketOrdersAsync(
            input.CompanyId,
            input.SupplierId,
            input.OrderDate,
            input.Items.Select(i => (i.ItemId, i.BlanketOrderId)));

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "PurchaseOrder", input.CompanyId,
            itemIds: itemIds,
            supplierIds: new[] { input.SupplierId },
            warehouseIds: warehouseIds.Count > 0 ? warehouseIds : null,
            accountIds: expenseAcctIds.Count > 0 ? expenseAcctIds : null);

        var supplierForStatus = await _supplierRepository.GetAsync(input.SupplierId);
        await LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>()
            .ValidatePartyForTransactionAsync("Supplier", isDisabled: !supplierForStatus.IsActive, isFrozen: supplierForStatus.IsFrozen, supplierForStatus.Name, input.CompanyId);

        var orderNumber = await _numberGenerator.GenerateAsync("PurchaseOrder", input.CompanyId);
        var po = new PurchaseOrder(GuidGenerator.Create(), input.CompanyId, input.SupplierId, orderNumber, input.OrderDate);
        if (!string.IsNullOrWhiteSpace(input.CurrencyCode))
            po.CurrencyCode = input.CurrencyCode.Trim().ToUpperInvariant();
        if (input.ExchangeRate.HasValue && input.ExchangeRate.Value > 0m)
            po.ExchangeRate = input.ExchangeRate.Value;
        po.ExpectedDeliveryDate = input.ExpectedDeliveryDate;
        po.ProjectId = input.ProjectId;
        if (!input.CostCenterId.HasValue && input.ProjectId.HasValue)
        {
            var projectRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Projects.Entities.Project, Guid>>();
            var project = await projectRepo.FindAsync(input.ProjectId.Value);
            po.CostCenterId = project?.CostCenterId ?? input.CostCenterId;
        }
        else
        {
            po.CostCenterId = input.CostCenterId;
        }

        var termsResolution = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.TermsResolutionService>();
        var (buyingTermsId, buyingTerms) = await termsResolution.ResolveBuyingTermsAsync(
            po.Status, po.CompanyId, input.TermsAndConditionsId, input.Terms);
        po.TermsAndConditionsId = buyingTermsId;
        po.Terms = buyingTerms;
        po.Notes = input.Notes;
        po.Remarks = input.Remarks;

        // Per ERPNext: Price List defaults from the supplier's own default when not given explicitly, if active (commit fd492100b0).
        po.PriceListId = input.PriceListId;
        if (!po.PriceListId.HasValue)
        {
            var supplier = await _supplierRepository.FindAsync(input.SupplierId);
            if (supplier?.DefaultPriceListId.HasValue == true)
            {
                var plRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PriceList, Guid>>();
                var pl = await plRepo.FindAsync(supplier.DefaultPriceListId.Value);
                if (pl != null && pl.IsActive)
                {
                    po.PriceListId = pl.Id;
                }
            }
        }

        await _transactionValidation.ValidatePriceListAsync(po.PriceListId);

        po.Remarks = input.Remarks;
        po.CustomerId = input.CustomerId;
        po.ShippingAddressId = input.ShippingAddressId;

        // Auto-fill billing address from supplier master
        var partyDefaults = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyDefaultsService>();
        var billingAddress = await partyDefaults.GetPrimaryAddressAsync("Supplier", input.SupplierId);
        if (billingAddress != null) po.BillingAddressId = billingAddress.Id;

        // Auto-fill shipping address from supplier if not already set and not drop-ship
        // Per ERPNext PR #59415 (commit 56e9e6f8ed): keep customer shipping address on drop ship purchase order
        if (!po.ShippingAddressId.HasValue && !input.Items.Any(i => i.DeliveredBySupplier))
        {
            var shippingAddress = await partyDefaults.GetShippingAddressAsync("Supplier", input.SupplierId);
            if (shippingAddress != null) po.ShippingAddressId = shippingAddress.Id;
        }

        foreach (var item in input.Items)
        {
            po.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom, item.WarehouseId, item.ExpenseAccountId, item.ProjectId);
            po.Items[^1].DeliveredBySupplier = item.DeliveredBySupplier;
            if (item.BlanketOrderId.HasValue)
                po.Items[^1].BlanketOrderId = item.BlanketOrderId;
            if (item.MaterialRequestItemId.HasValue)
                po.Items[^1].MaterialRequestItemId = item.MaterialRequestItemId;
            if (item.SupplierQuotationItemId.HasValue)
                po.Items[^1].SupplierQuotationItemId = item.SupplierQuotationItemId;
            if (item.SalesOrderItemId.HasValue)
            {
                po.Items[^1].SalesOrderItemId = item.SalesOrderItemId;
                po.Items[^1].SalesOrderId = item.SalesOrderId;
            }
        }

        // Resolve UOM conversion factors for stock qty calculation
        var uomService = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.UomConversionService>();
        var itemRepo2 = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        foreach (var poItem in po.Items)
        {
            var itemEntity = await itemRepo2.FindAsync(poItem.ItemId);
            if (itemEntity != null)
            {
                poItem.StockUom = itemEntity.Uom;
                if (!string.Equals(poItem.Uom, itemEntity.Uom, StringComparison.OrdinalIgnoreCase))
                {
                    poItem.ConversionFactor = await uomService.GetConversionFactorAsync(
                        poItem.ItemId, poItem.Uom, itemEntity.Uom);
                }
            }
        }

        // Apply pricing rules for buying (auto-discount based on configured rules)
        var pricingContexts = po.Items.Select(i => new PricingRuleContext
        {
            ItemId = i.ItemId,
            ItemName = i.Description,
            Qty = i.Quantity,
            Rate = i.UnitPrice,
        }).ToList();

        await _pricingRuleService.ApplyToItemsAsync(
            pricingContexts, po.OrderDate, "Buying",
            po.SupplierId, po.CompanyId);

        for (int idx = 0; idx < po.Items.Count; idx++)
        {
            var ctx = pricingContexts[idx];
            if (ctx.DiscountedRate > 0 && ctx.DiscountedRate != ctx.Rate)
            {
                po.Items[idx].UnitPrice = ctx.DiscountedRate;
            }
        }

        // Auto-fill per-item expected delivery dates from Item.LeadTimeDays
        var poManager = LazyServiceProvider.LazyGetRequiredService<PurchaseOrderManager>();
        await poManager.AutoFillExpectedDeliveryDatesAsync(po);

        var allowMultiple = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.AllowMultipleItems);
        _purchaseOrderManager.ValidateDuplicateItems(po, allowMultiple);

        await _repository.InsertAsync(po, autoSave: true);
        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Submit)]
    public async Task<PurchaseOrderDto> SubmitAsync(Guid id)
    {
        var po = await _repository.GetAsync(id);

        var allowMultiple = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.AllowMultipleItems);
        _purchaseOrderManager.ValidateDuplicateItems(po, allowMultiple);

        // Authorization control: high-value transaction approval check
        // Per ERPNext: Authorization Rules check based on GrandTotal/Discount
        var authControl = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.AuthorizationControlService>();
        var userRoles = (CurrentUser.Roles ?? Array.Empty<string>()).ToArray();
        await authControl.ValidateApprovingAuthorityAsync(
            "PurchaseOrder", po.CompanyId,
            CurrentUser.Id ?? Guid.Empty, userRoles, po.GrandTotal);

        // Supplier hold + scorecard enforcement (domain service)
        await _purchaseOrderManager.ValidateSupplierEligibilityAsync(po.SupplierId);

        // Minimum order quantity validation (tolerating conversion dust)
        await _purchaseOrderManager.ValidateMinOrderQtyAsync(po);

        // Check approval workflow — block submit if approval is pending
        var isFullyApproved = await _approvalManager.IsFullyApprovedAsync("PurchaseOrder", po.Id);
        if (!isFullyApproved)
        {
            var needsApproval = await _approvalManager.InitiateApprovalAsync(
                "PurchaseOrder", po.Id, CurrentUser.Id ?? Guid.Empty,
                po.GrandTotal, po.CompanyId, po.TenantId);

            if (needsApproval)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ApprovalPending)
                    .WithData("documentType", "Purchase Order")
                    .WithData("documentId", po.Id);
            }
        }

        // Budget validation (Level 2: PO enforcement)
        var orderDay = po.OrderDate.Date;
        var orderNextDay = orderDay == DateTime.MaxValue.Date ? DateTime.MaxValue : orderDay.AddDays(1);
        var fiscalYear = (await _fiscalYearRepository.GetQueryableAsync())
            .Where(fy => fy.CompanyId == po.CompanyId
                         && fy.StartDate < orderNextDay
                         && fy.EndDate >= orderDay)
            .OrderBy(fy => fy.IsClosed)
            .ThenByDescending(fy => fy.StartDate)
            .FirstOrDefault();

        if (fiscalYear != null)
        {
            var budgetItems = new List<BudgetCheckItem>();
            var conversionRate = po.ExchangeRate > 0 ? po.ExchangeRate : 1m;
            foreach (var poItem in po.Items)
            {
                // Falls back to Item Default -> Item Group hierarchy when the item has no expense account of its own
                var expenseAccountId = await _itemDefaultsResolution.ResolveExpenseAccountAsync(poItem.ItemId, po.CompanyId);
                if (!expenseAccountId.HasValue) continue;

                // Per ERPNext PR #59161 (commit 5dec6d6464): convert foreign currency PO amount to company currency
                budgetItems.Add(new BudgetCheckItem(
                    expenseAccountId.Value,
                    poItem.Quantity * poItem.UnitPrice * conversionRate,
                    po.CostCenterId,
                    poItem.ProjectId ?? po.ProjectId));
            }

            if (budgetItems.Any())
            {
                await _budgetValidation.ValidateForPurchaseOrderAsync(
                    po.CompanyId, fiscalYear.Id, po.OrderDate, budgetItems, po.TenantId);
            }
        }

        // Minimum order quantity validation (domain service)
        await _purchaseOrderManager.ValidateMinimumOrderQtyAsync(po);

        await _transactionValidation.ValidatePriceListAsync(po.PriceListId);

        po.Submit();

        // Update Bin.OrderedQty for each item in stock UOM (increases projected qty)
        foreach (var item in po.Items)
        {
            if (item.WarehouseId.HasValue)
            {
                await _binService.UpdateOrderedQtyAsync(
                    item.ItemId, item.WarehouseId.Value, item.StockQty, po.TenantId);
            }
        }

        // Update linked Material Request OrderedQuantity (domain service)
        await _purchaseOrderManager.UpdateMaterialRequestOrderedQtyAsync(po);

        // Update linked Supplier Quotation OrderedQty (ERPNext PR #58572)
        var sqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SupplierQuotation, Guid>>();
        await _purchaseOrderManager.UpdateSupplierQuotationOrderedQtyAsync(po, sqRepo, reverse: false);

        // Update linked Sales Order item OrderedQty (PO created from a Sales Order)
        var soRepoForOrdered = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        await _purchaseOrderManager.UpdateSalesOrderOrderedQtyAsync(po, soRepoForOrdered, reverse: false);

        // Deduct ordered qty from any linked Blanket Order allocations
        await ConsumeBlanketOrdersAsync(po);

        // Auto-insert item prices (per ERPNext: auto_insert_price_list_rate_if_missing)
        try
        {
            var priceAutoInsert = LazyServiceProvider
                .LazyGetRequiredService<Inventory.DomainServices.ItemPriceAutoInsertService>();

            {
                // Use default buying price list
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
                        PartyId = po.SupplierId,
                        IsSelling = false,
                        TransactionDate = po.OrderDate,
                        CurrencyCode = po.CurrencyCode,
                        TenantId = po.TenantId,
                        Items = po.Items.Select(i => new Inventory.DomainServices.AutoInsertPriceItem
                        {
                            ItemId = i.ItemId, Rate = i.UnitPrice, Uom = i.Uom,
                        }).ToArray(),
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Item price auto-insert failed for PO {PoId}", po.Id);
        }

        await _repository.UpdateAsync(po, autoSave: true);

        // Inter-company: auto-create Sales Order in target company when supplier represents another company
        if (!po.InterCompanySalesOrderId.HasValue)
        {
            try
            {
                var interCompanyService = LazyServiceProvider
                    .LazyGetRequiredService<Core.DomainServices.InterCompanyTransactionService>();
                await interCompanyService.CreateSalesOrderFromPurchaseOrderAsync(
                    po,
                    async (type, companyId) => await _numberGenerator.GenerateAsync(type, companyId),
                    po.TenantId);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Inter-company SO creation failed for PO {PoId}", po.Id);
            }
        }

        // Auto-create Subcontracting Order for subcontracted POs
        // Per ERPNext PO.on_submit: auto_create_subcontracting_order creates SCO with RM from BOM
        if (po.IsSubcontracted)
        {
            try
            {
                var scoService = LazyServiceProvider.LazyGetRequiredService<SubcontractingAppService>();
                var scoDto = new CreateSubcontractingOrderDto
                {
                    CompanyId = po.CompanyId,
                    SupplierId = po.SupplierId,
                    PurchaseOrderId = po.Id,
                    OrderDate = po.OrderDate,
                    Items = po.Items.Select(i => new CreateScoItemDto
                    {
                        ItemId = i.ItemId,
                        ItemName = i.Description ?? "—",
                        Qty = i.Quantity,
                        Rate = i.UnitPrice,
                        WarehouseId = i.WarehouseId,
                        ProjectId = i.ProjectId,
                    }).ToList(),
                };
                var sco = await scoService.CreateOrderAsync(scoDto);
                Logger.LogInformation("Auto-created SCO {ScoId} from subcontracted PO {PoNumber}", sco.Id, po.OrderNumber);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Auto-create SCO failed for PO {PoId} — create manually", po.Id);
            }
        }

        // Audit trail
        await _activityLogRepository.InsertAsync(new DocumentActivityLog(
            GuidGenerator.Create(), "PurchaseOrder", po.Id, "Submitted",
            po.CompanyId, po.OrderNumber, "Draft", "ToDeliverAndBill",
            CurrentUser.Id, tenantId: po.TenantId));

        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Submit)]
    public async Task<BulkOperationResultDto> BulkSubmitAsync(List<Guid> ids)
    {
        var results = new BulkOperationResultDto();
        foreach (var id in ids)
        {
            try
            {
                await SubmitAsync(id);
                results.Succeeded++;
            }
            catch (Exception ex)
            {
                results.Failed++;
                results.Errors.Add(new BulkOperationError { Id = id, Message = ex.Message });
            }
        }
        return results;
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Cancel)]
    public async Task<PurchaseOrderDto> CancelAsync(Guid id)
    {
        var po = await _repository.GetAsync(id);

        // Guard: cannot cancel with submitted dependents (domain service). scoRepository is an
        // optional param on ValidateCanCancelAsync — it defaulted to null here, silently skipping
        // the "submitted Subcontracting Order blocks cancel" check the method already implements.
        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseReceipt, Guid>>();
        var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
        var scoRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.SubcontractingOrder, Guid>>();
        await _purchaseOrderManager.ValidateCanCancelAsync(po, prRepo, piRepo, scoRepo);

        po.Cancel();

        // Reverse Bin.OrderedQty (in stock UOM)
        foreach (var item in po.Items)
        {
            if (item.WarehouseId.HasValue)
            {
                await _binService.UpdateOrderedQtyAsync(
                    item.ItemId, item.WarehouseId.Value, -item.StockQty, po.TenantId);
            }
        }

        // Reverse MR OrderedQuantity (domain service)
        await _purchaseOrderManager.UpdateMaterialRequestOrderedQtyAsync(po, reverse: true);

        // Reverse linked Supplier Quotation OrderedQty (ERPNext PR #58572)
        var sqRepoCancel = LazyServiceProvider.LazyGetRequiredService<IRepository<SupplierQuotation, Guid>>();
        await _purchaseOrderManager.UpdateSupplierQuotationOrderedQtyAsync(po, sqRepoCancel, reverse: true);

        // Reverse linked Sales Order item OrderedQty
        var soRepoCancelOrdered = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        await _purchaseOrderManager.UpdateSalesOrderOrderedQtyAsync(po, soRepoCancelOrdered, reverse: true);

        // Release consumed Blanket Order allocations (reverse of submit)
        await ReleaseBlanketOrdersAsync(po);

        // Synchronize zeroed drop-ship delivered quantities to linked Sales Orders (Gotcha #500)
        await UpdateLinkedSalesOrderDeliveryStatusAsync(po);

        await _repository.UpdateAsync(po, autoSave: true);

        // Audit trail
        await _activityLogRepository.InsertAsync(new DocumentActivityLog(
            GuidGenerator.Create(), "PurchaseOrder", po.Id, "Cancelled",
            po.CompanyId, po.OrderNumber, "ToDeliverAndBill", "Cancelled",
            CurrentUser.Id, tenantId: po.TenantId));

        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<PurchaseOrderDto> CloseAsync(Guid id)
    {
        var po = await _repository.GetAsync(id);
        po.Close();

        // Release pending ordered qty from Bin in stock UOM (short-close)
        foreach (var item in po.Items)
        {
            if (item.WarehouseId.HasValue && item.PendingReceiptQty > 0)
            {
                var pendingStockQty = item.PendingReceiptQty * item.ConversionFactor;
                await _binService.UpdateOrderedQtyAsync(
                    item.ItemId, item.WarehouseId.Value, -pendingStockQty, po.TenantId);
            }
        }

        // Reverse MR OrderedQuantity for unreceived items (domain service)
        await _purchaseOrderManager.UpdateMaterialRequestOrderedQtyAsync(po, reverse: true);

        // Release Blanket Order allocation for unreceived quantities (short-close)
        await ReleaseBlanketOrdersOnCloseAsync(po);

        // Per ERPNext PR #67365: closing a PO closes linked open Subcontracting Orders
        // (and releases their pending RM reservations + SREs).
        var scoRepo = LazyServiceProvider?.LazyGetService<IRepository<SubcontractingOrder, Guid>>();
        if (scoRepo != null)
        {
            var openScos = await scoRepo.GetListAsync(
                s => s.PurchaseOrderId == po.Id
                    && (s.Status == SubcontractingOrderStatus.Open || s.Status == SubcontractingOrderStatus.PartiallyReceived),
                includeDetails: true);

            var sreManager = LazyServiceProvider?.LazyGetService<StockReservationManager>();
            foreach (var sco in openScos)
            {
                sco.Close();
                // Close() raises the event whose handler releases the pending RM reservation in Bin.
                if (sreManager != null)
                {
                    await sreManager.CancelReservationsForVoucherAsync(sco.Id);
                }

                await scoRepo.UpdateAsync(sco);
            }
        }

        await _repository.UpdateAsync(po, autoSave: true);
        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<PurchaseOrderDto> ReopenAsync(Guid id)
    {
        var po = await _repository.GetAsync(id);
        po.Reopen();

        // Re-reserve ordered qty on reopen in stock UOM
        foreach (var item in po.Items)
        {
            if (item.WarehouseId.HasValue && item.PendingReceiptQty > 0)
            {
                var pendingStockQty = item.PendingReceiptQty * item.ConversionFactor;
                await _binService.UpdateOrderedQtyAsync(
                    item.ItemId, item.WarehouseId.Value, pendingStockQty, po.TenantId);
            }
        }

        // Re-record Blanket Order allocation for pending receipt quantities
        await ConsumeBlanketOrdersOnReopenAsync(po);

        // Per ERPNext PR #67365: reopening a PO intentionally leaves linked Subcontracting Orders closed,
        // since a user may have closed them on purpose.

        await _repository.UpdateAsync(po, autoSave: true);
        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<PurchaseOrderDto> CloseItemAsync(Guid id, Guid itemId)
    {
        var po = await _repository.GetAsync(id);
        var item = po.Items.FirstOrDefault(i => i.Id == itemId);
        if (item == null)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ItemNotFound);

        // Per ERPNext PR #67362: refuse to close a PO row that is still on an open Subcontracting Order
        var scoRepo = LazyServiceProvider?.LazyGetService<IRepository<SubcontractingOrder, Guid>>();
        if (scoRepo != null)
        {
            var openScos = await scoRepo.GetListAsync(
                s => s.PurchaseOrderId == po.Id
                    && s.Status != SubcontractingOrderStatus.Draft
                    && s.Status != SubcontractingOrderStatus.Closed
                    && s.Status != SubcontractingOrderStatus.Completed
                    && s.Status != SubcontractingOrderStatus.Cancelled,
                includeDetails: true);

            var blockingSco = openScos.FirstOrDefault(s =>
                s.Items.Any(si => si.ItemId == item.ItemId && si.ReceivedQty < si.Qty));
            if (blockingSco != null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents)
                    .WithData("documentType", "PurchaseOrderItem")
                    .WithData("dependent", "SubcontractingOrder")
                    .WithData("subcontractingOrder", blockingSco.OrderNumber)
                    .WithData("detail", $"Item '{item.Description}' is on open Subcontracting Order {blockingSco.OrderNumber}. Close it before closing the row.");
            }
        }

        var pendingQty = item.PendingReceiptQty;
        po.CloseItem(itemId);

        // Release pending ordered qty from Bin in stock UOM
        if (pendingQty > 0 && item.WarehouseId.HasValue)
        {
            var pendingStockQty = pendingQty * item.ConversionFactor;
            await _binService.UpdateOrderedQtyAsync(
                item.ItemId, item.WarehouseId.Value, -pendingStockQty, po.TenantId);
        }

        // Release Blanket Order allocation for closed item
        if (item.BlanketOrderId.HasValue && pendingQty > 0)
        {
            var pendingStockQty = pendingQty * item.ConversionFactor;
            var boRepo = LazyServiceProvider?.LazyGetService<IRepository<BlanketOrder, Guid>>();
            if (boRepo != null)
            {
                var bo = await boRepo.FindAsync(item.BlanketOrderId.Value);
                if (bo != null)
                {
                    var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                    boItem?.UnrecordOrder(pendingStockQty);
                    await boRepo.UpdateAsync(bo);
                }
            }
        }

        await _repository.UpdateAsync(po, autoSave: true);
        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<PurchaseOrderDto> ReopenItemAsync(Guid id, Guid itemId)
    {
        var po = await _repository.GetAsync(id);
        var item = po.Items.FirstOrDefault(i => i.Id == itemId);
        if (item == null)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ItemNotFound);

        po.ReopenItem(itemId);

        // Re-reserve ordered qty on reopen in stock UOM
        if (item.PendingReceiptQty > 0 && item.WarehouseId.HasValue)
        {
            var pendingStockQty = item.PendingReceiptQty * item.ConversionFactor;
            await _binService.UpdateOrderedQtyAsync(
                item.ItemId, item.WarehouseId.Value, pendingStockQty, po.TenantId);
        }

        // Re-record Blanket Order allocation for reopened item
        if (item.BlanketOrderId.HasValue && item.PendingReceiptQty > 0)
        {
            var pendingStockQty = item.PendingReceiptQty * item.ConversionFactor;
            var allowancePct = await SettingProvider.GetAsync(
                MyERP.Settings.MyERPSettings.Buying.BlanketOrderAllowance, 0m);
            var boRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
            var bo = await boRepo.FindAsync(item.BlanketOrderId.Value);
            if (bo != null)
            {
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.RecordOrder(pendingStockQty, allowancePct);
                await boRepo.UpdateAsync(bo);
            }
        }

        await _repository.UpdateAsync(po, autoSave: true);
        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    /// <summary>
    /// Amend a cancelled Purchase Order — creates a new draft copy with amendment link.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<PurchaseOrderDto> AmendAsync(Guid id)
    {
        var original = await _repository.GetAsync(id);
        var amendService = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.DocumentAmendmentService>();

        amendService.ValidateCanAmend(original.Status);
        var newNumber = amendService.GenerateAmendedNumber(original.OrderNumber, original.AmendmentIndex + 1);

        var amended = new PurchaseOrder(
            GuidGenerator.Create(), original.CompanyId, original.SupplierId, newNumber, MalaysiaTime.Today, original.TenantId);

        amended.AmendedFromId = original.Id;
        amended.AmendmentIndex = original.AmendmentIndex + 1;
        amended.ExpectedDeliveryDate = original.ExpectedDeliveryDate;
        amended.CurrencyCode = original.CurrencyCode;
        amended.ExchangeRate = original.ExchangeRate;
        amended.PriceListId = original.PriceListId;
        amended.CostCenterId = original.CostCenterId;
        amended.ProjectId = original.ProjectId;
        amended.BillingAddressId = original.BillingAddressId;
        amended.ShippingAddressId = original.ShippingAddressId;
        amended.CustomerId = original.CustomerId;
        amended.IncotermId = original.IncotermId;
        amended.IsSubcontracted = original.IsSubcontracted;
        amended.SupplierQuotationId = original.SupplierQuotationId;
        amended.AdditionalDiscountPercentage = original.AdditionalDiscountPercentage;
        amended.DiscountAmount = original.DiscountAmount;
        amended.ApplyDiscountOn = original.ApplyDiscountOn;
        amended.Terms = original.Terms;
        amended.TermsAndConditionsId = original.TermsAndConditionsId;
        amended.Notes = original.Notes;
        amended.Remarks = original.Remarks;

        foreach (var item in original.Items)
        {
            amended.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom, item.WarehouseId, item.ExpenseAccountId);
            var added = amended.Items[^1];
            added.StockUom = item.StockUom;
            added.ConversionFactor = item.ConversionFactor;
            added.MaterialRequestItemId = item.MaterialRequestItemId;
            added.SupplierQuotationItemId = item.SupplierQuotationItemId;
            added.ProjectId = item.ProjectId;
            added.SalesOrderId = item.SalesOrderId;
            added.SalesOrderItemId = item.SalesOrderItemId;
            added.ExpectedDeliveryDate = item.ExpectedDeliveryDate;
            added.DeliveredBySupplier = item.DeliveredBySupplier;
            if (item.BlanketOrderId.HasValue)
                added.BlanketOrderId = item.BlanketOrderId;
        }

        await _repository.InsertAsync(amended, autoSave: true);
        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(amended);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<PurchaseOrderDto> UpdateAsync(Guid id, CreatePurchaseOrderDto input)
    {
        var order = await _repository.GetAsync(id);
        if (order.Status != Core.DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft purchase orders can be edited");

        if (input.CompanyId != Guid.Empty && input.CompanyId != order.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("entityCompany", order.CompanyId)
                .WithData("inputCompany", input.CompanyId);
        }

        if (input.CostCenterId.HasValue)
        {
            var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenter, Guid>>();
            var cc = await ccRepo.FindAsync(input.CostCenterId.Value);
            if (cc != null && cc.CompanyId != order.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("costCenterCompany", cc.CompanyId)
                    .WithData("purchaseOrderCompany", order.CompanyId);
            }
            if (cc?.IsGroup == true)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
            }
        }

        if (input.ProjectId.HasValue)
        {
            var projRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
            var proj = await projRepo.FindAsync(input.ProjectId.Value);
            if (proj != null && proj.CompanyId != order.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("projectCompany", proj.CompanyId)
                    .WithData("purchaseOrderCompany", order.CompanyId);
            }
        }

        var updateWarehouseIds = input.Items
            .Where(i => i.WarehouseId.HasValue)
            .Select(i => i.WarehouseId!.Value)
            .Distinct()
            .ToList();
        if (updateWarehouseIds.Count > 0)
        {
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
            var warehouses = await whRepo.GetListAsync(w => updateWarehouseIds.Contains(w.Id));
            var mismatch = warehouses.FirstOrDefault(w => w.CompanyId != order.CompanyId);
            if (mismatch != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("warehouseCompany", mismatch.CompanyId)
                    .WithData("purchaseOrderCompany", order.CompanyId);
            }
            // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
            var groupWarehouse = warehouses.FirstOrDefault(w => w.IsGroup);
            if (groupWarehouse != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group warehouse '{groupWarehouse.Name}' cannot be used in stock transactions.");
            }
        }

        var updateExpenseAcctIds = input.Items
            .Where(i => i.ExpenseAccountId.HasValue)
            .Select(i => i.ExpenseAccountId!.Value)
            .Distinct()
            .ToList();
        if (updateExpenseAcctIds.Count > 0)
        {
            var acctRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
            var accounts = await acctRepo.GetListAsync(a => updateExpenseAcctIds.Contains(a.Id));
            var mismatch = accounts.FirstOrDefault(a => a.CompanyId != order.CompanyId);
            if (mismatch != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("accountCompany", mismatch.CompanyId)
                    .WithData("purchaseOrderCompany", order.CompanyId);
            }
            var groupAccount = accounts.FirstOrDefault(a => a.IsGroup);
            if (groupAccount != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                    .WithData("accountCode", groupAccount.AccountCode)
                    .WithData("accountName", groupAccount.AccountName);
            }
        }

        await ValidateBlanketOrdersAsync(
            order.CompanyId,
            input.SupplierId,
            input.OrderDate,
            input.Items.Select(i => (i.ItemId, i.BlanketOrderId)));

        var updateItemIds = input.Items.Select(i => i.ItemId).ToList();
        await _itemValidation.ValidateItemsForTransactionAsync(updateItemIds);
        await _itemValidation.ValidateItemUomsForTransactionAsync(order.CompanyId, input.Items.Select(i => (i.ItemId, (string?)i.Uom)));
        var updateCompanyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await updateCompanyRestriction.ValidateTransactionCompanyAsync(
            "PurchaseOrder", order.CompanyId,
            itemIds: updateItemIds,
            supplierIds: new[] { input.SupplierId },
            warehouseIds: updateWarehouseIds.Count > 0 ? updateWarehouseIds : null,
            accountIds: updateExpenseAcctIds.Count > 0 ? updateExpenseAcctIds : null);

        order.CostCenterId = input.CostCenterId;
        order.ProjectId = input.ProjectId;
        if (!string.IsNullOrWhiteSpace(input.CurrencyCode))
            order.CurrencyCode = input.CurrencyCode.Trim().ToUpperInvariant();
        if (input.ExchangeRate.HasValue && input.ExchangeRate.Value > 0m)
            order.ExchangeRate = input.ExchangeRate.Value;

        var supplierChanged = order.SupplierId != input.SupplierId;
        order.OrderDate = input.OrderDate;
        order.ExpectedDeliveryDate = input.ExpectedDeliveryDate;
        order.SupplierId = input.SupplierId;
        order.PriceListId = input.PriceListId;
        var updateTermsResolution = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.TermsResolutionService>();
        var effectiveTermsInput = MyERP.Core.DomainServices.TermsResolutionService.ClearStaleTerms(
            order.TermsAndConditionsId, order.Terms, input.TermsAndConditionsId, input.Terms);
        var (updBuyingTermsId, updBuyingTerms) = await updateTermsResolution.ResolveBuyingTermsAsync(
            order.Status, order.CompanyId, input.TermsAndConditionsId, effectiveTermsInput);
        order.TermsAndConditionsId = updBuyingTermsId;
        order.Terms = updBuyingTerms;
        order.Notes = input.Notes;
        order.Remarks = input.Remarks;
        order.CustomerId = input.CustomerId;
        order.ShippingAddressId = input.ShippingAddressId;

        // Per ERPNext commit a5cc569789: refresh supplier billing address (and non-dropship shipping address) when supplier changes
        if (supplierChanged)
        {
            var partyDefaults = LazyServiceProvider.LazyGetService<Core.DomainServices.PartyDefaultsService>();
            if (partyDefaults != null)
            {
                var billingAddress = await partyDefaults.GetPrimaryAddressAsync("Supplier", input.SupplierId);
                order.BillingAddressId = billingAddress?.Id;
                if (!order.ShippingAddressId.HasValue && !order.CustomerId.HasValue)
                {
                    var shippingAddress = await partyDefaults.GetShippingAddressAsync("Supplier", input.SupplierId);
                    order.ShippingAddressId = shippingAddress?.Id;
                }
            }
        }

        await _transactionValidation.ValidatePriceListAsync(order.PriceListId);

        order.ClearItems();
        foreach (var item in input.Items)
        {
            order.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom, item.WarehouseId, item.ExpenseAccountId, item.ProjectId);
            order.Items[^1].DeliveredBySupplier = item.DeliveredBySupplier;
            if (item.BlanketOrderId.HasValue)
                order.Items[^1].BlanketOrderId = item.BlanketOrderId;
            if (item.MaterialRequestItemId.HasValue)
                order.Items[^1].MaterialRequestItemId = item.MaterialRequestItemId;
            if (item.SupplierQuotationItemId.HasValue)
                order.Items[^1].SupplierQuotationItemId = item.SupplierQuotationItemId;
            if (item.SalesOrderItemId.HasValue)
            {
                order.Items[^1].SalesOrderItemId = item.SalesOrderItemId;
                order.Items[^1].SalesOrderId = item.SalesOrderId;
            }
        }

        var allowMultipleUpdate = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.AllowMultipleItems);
        _purchaseOrderManager.ValidateDuplicateItems(order, allowMultipleUpdate);

        await _repository.UpdateAsync(order, autoSave: true);
        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(order);
    }

    private async Task<bool> IsAllowEditStockUomQtyForPurchaseAsync()
    {
        var settingProvider = LazyServiceProvider?.LazyGetService<Volo.Abp.Settings.ISettingProvider>();
        return settingProvider != null
            && await settingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Stock.AllowToEditStockUomQtyForPurchase);
    }

    /// <summary>
    /// Update items on a submitted Purchase Order without cancel/amend cycle.
    /// Per ERPNext update_child_qty_rate: modifies qty/rate on active orders with guards.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<UpdateOrderItemsResultDto> UpdateItemsAsync(Guid id, UpdateOrderItemsDto input)
    {
        var po = await _repository.GetAsync(id);

        // Per ERPNext PR #59832: reject Draft, Cancelled, Closed, and OnHold orders
        _childItemUpdateService.ValidateOrderStatusForItemUpdate(po.Status, "Purchase Order", po.OrderNumber);

        // Per ERPNext PR #69227: reject any item row IDs that do not belong to this order
        var itemsToUpdate = input.Items ?? new List<UpdateOrderItemDto>();
        var requestedRowIds = itemsToUpdate
            .Select(i => i.ItemId)
            .Concat(input.RemovedItemIds ?? Enumerable.Empty<Guid>());
        _childItemUpdateService.ValidateRowsBelongToParent(po.Items.Select(i => i.Id), requestedRowIds, "Purchase Order", po.OrderNumber);

        // Guard: cannot update items once a Subcontracting Order exists for this PO — per
        // ERPNext can_update_items(), even a DRAFT SCO blocks this (stricter than the cancel
        // guard above, which only blocks on submitted SCOs). Only a Cancelled SCO clears the way.
        var scoRepoForUpdate = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.SubcontractingOrder, Guid>>();
        var scoUpdateQuery = await scoRepoForUpdate.GetQueryableAsync();
        var hasActiveSco = scoUpdateQuery.Any(sco =>
            sco.PurchaseOrderId == po.Id && sco.Status != SubcontractingOrderStatus.Cancelled);
        if (hasActiveSco)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot update items — a Subcontracting Order already exists for this Purchase Order. Cancel it first.");

        var previousGrandTotal = po.GrandTotal;
        var warnings = new List<string>();
        var updatedCount = 0;
        var removedItemIds = input.RemovedItemIds ?? new List<Guid>();
        var mrDeltas = new List<(Guid MaterialRequestItemId, decimal OldQuantity, decimal NewQuantity, decimal OldConversionFactor, decimal NewConversionFactor)>();
        var soDeltas = new List<(Guid SalesOrderItemId, decimal DeltaStockQty)>();
        var sqDeltas = new List<(Guid? SupplierQuotationItemId, Guid ItemId, decimal DeltaStockQty)>();

        // ERPNext PR #66992: resolve active inter-company Sales Order referencing this PO
        string? linkedIcSalesOrderNumber = null;
        HashSet<Guid>? linkedIcSoItemIds = null;
        HashSet<string>? linkedIcSoItemCodes = null;
        if (removedItemIds.Count > 0 && po.InterCompanySalesOrderId.HasValue)
        {
            var soQueryIc = await LazyServiceProvider
                .LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>()
                .WithDetailsAsync(s => s.Items);
            var linkedIcSo = soQueryIc.FirstOrDefault(s =>
                s.Id == po.InterCompanySalesOrderId.Value && s.Status != Core.DocumentStatus.Cancelled);
            if (linkedIcSo != null && linkedIcSo.Items.Any())
            {
                linkedIcSalesOrderNumber = linkedIcSo.OrderNumber;
                linkedIcSoItemIds = linkedIcSo.Items.Select(i => i.ItemId).ToHashSet();
                var itemQueryIc = await _itemRepository.GetQueryableAsync();
                linkedIcSoItemCodes = itemQueryIc
                    .Where(i => linkedIcSoItemIds.Contains(i.Id))
                    .Select(i => i.ItemCode)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        // ERPNext commit a4819db4f9: check if any deleted PO row has non-cancelled receipts (including fully returned rows where ReceivedQty is 0)
        var receiptedPoRowIds = new HashSet<Guid>();
        if (removedItemIds.Count > 0)
        {
            var prRepoForDelete = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.PurchaseReceipt, Guid>>();
            if (prRepoForDelete != null)
            {
                var prQuery = await prRepoForDelete.WithDetailsAsync(r => r.Items);
                if (prQuery == null)
                {
                    prQuery = await prRepoForDelete.GetQueryableAsync();
                }

                if (prQuery != null)
                {
                    var removedSet = removedItemIds.ToHashSet();
                    var linkedReceiptItemIds = prQuery
                        .Where(r => r.Status != Core.DocumentStatus.Cancelled
                            && r.Items.Any(ri => ri.PurchaseOrderItemId.HasValue && removedSet.Contains(ri.PurchaseOrderItemId.Value)))
                        .SelectMany(r => r.Items)
                        .Where(ri => ri.PurchaseOrderItemId.HasValue && removedSet.Contains(ri.PurchaseOrderItemId.Value))
                        .Select(ri => ri.PurchaseOrderItemId!.Value)
                        .ToList();
                    receiptedPoRowIds = linkedReceiptItemIds.ToHashSet();
                }
            }
        }

        foreach (var removeId in removedItemIds)
        {
            var poItemToRemove = po.Items.FirstOrDefault(i => i.Id == removeId);
            if (poItemToRemove == null)
            {
                warnings.Add($"Item row {removeId} not found on this order — skipped.");
                continue;
            }

            string? linkedSoNumberForRow = null;
            if (linkedIcSalesOrderNumber != null && linkedIcSoItemIds != null)
            {
                var matchesById = linkedIcSoItemIds.Contains(poItemToRemove.ItemId);
                var matchesByCode = false;
                if (!matchesById && linkedIcSoItemCodes != null && linkedIcSoItemCodes.Count > 0)
                {
                    var poItemCode = (await _itemRepository.FindAsync(poItemToRemove.ItemId))?.ItemCode;
                    matchesByCode = !string.IsNullOrWhiteSpace(poItemCode) && linkedIcSoItemCodes.Contains(poItemCode);
                }
                if (matchesById || matchesByCode)
                {
                    linkedSoNumberForRow = linkedIcSalesOrderNumber;
                }
            }

            var hasReturnedReceipt = receiptedPoRowIds.Contains(poItemToRemove.Id);
            _childItemUpdateService.ValidatePurchaseOrderItemDeletion(poItemToRemove, linkedSoNumberForRow, hasReturnedReceipt);

            if (poItemToRemove.WarehouseId.HasValue)
            {
                await _binService.UpdateOrderedQtyAsync(
                    poItemToRemove.ItemId, poItemToRemove.WarehouseId.Value, -poItemToRemove.StockQty, po.TenantId);
            }

            // Per ERPNext PR #61618: release Blanket Order allocation when an open row is deleted via Update Items
            if (poItemToRemove.BlanketOrderId.HasValue && !poItemToRemove.IsClosed)
            {
                var boRepoForRemove = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
                var bo = await boRepoForRemove.FindAsync(poItemToRemove.BlanketOrderId.Value);
                var boItem = bo?.Items.FirstOrDefault(i => i.ItemId == poItemToRemove.ItemId);
                if (boItem != null)
                {
                    boItem.UnrecordOrder(poItemToRemove.StockQty);
                    await boRepoForRemove.UpdateAsync(bo!);
                }
            }

            if (poItemToRemove.MaterialRequestItemId.HasValue)
            {
                mrDeltas.Add((poItemToRemove.MaterialRequestItemId.Value, poItemToRemove.Quantity, 0m,
                    poItemToRemove.ConversionFactor, poItemToRemove.ConversionFactor));
            }
            if (poItemToRemove.SalesOrderItemId.HasValue)
            {
                soDeltas.Add((poItemToRemove.SalesOrderItemId.Value, -poItemToRemove.StockQty));
            }
            if (poItemToRemove.SupplierQuotationItemId.HasValue || po.SupplierQuotationId.HasValue)
            {
                sqDeltas.Add((poItemToRemove.SupplierQuotationItemId, poItemToRemove.ItemId, -poItemToRemove.StockQty));
            }

            po.RemoveItem(removeId);
        }

        foreach (var update in itemsToUpdate)
        {
            var poItem = po.Items.FirstOrDefault(i => i.Id == update.ItemId);
            if (poItem == null)
            {
                warnings.Add($"Item {update.ItemId} not found on this order — skipped.");
                continue;
            }

            _childItemUpdateService.ValidatePurchaseOrderItemUpdate(poItem, update.Quantity, update.UnitPrice);

            // Per ERPNext PR #59832 & PR #73141: block UOM/factor changes after receipt unless
            // StockSettings.AllowToEditStockUomQtyForPurchase allows editing conversion factor with UOM unchanged.
            var allowEditStockQty = await IsAllowEditStockUomQtyForPurchaseAsync();
            _childItemUpdateService.ValidateUomUnchangedAfterFulfilment(
                poItem.Description,
                poItem.ReceivedQty,
                poItem.Uom,
                update.Uom,
                poItem.ConversionFactor,
                update.ConversionFactor,
                allowEditStockQty: allowEditStockQty,
                newQty: update.Quantity);

            var newConversionFactor = update.ConversionFactor.HasValue && update.ConversionFactor.Value > 0
                ? update.ConversionFactor.Value
                : poItem.ConversionFactor;

            // Guard: cannot reduce qty below already received in transaction or stock UOM (ERPNext PR #58603 & #73141)
            var newStockQty = update.Quantity * newConversionFactor;
            var receivedStockQty = poItem.ReceivedQty * poItem.ConversionFactor;
            if (newStockQty < receivedStockQty || update.Quantity < poItem.ReceivedQty)
                throw new BusinessException("MyERP:04019")
                    .WithData("itemId", poItem.ItemId)
                    .WithData("receivedQty", poItem.ReceivedQty)
                    .WithData("requestedQty", update.Quantity)
                    .WithData("detail", "Cannot set quantity less than received quantity");

            // Guard: cannot reduce rate below billed amount per unit
            if (poItem.BilledQty > 0 && update.UnitPrice < poItem.UnitPrice)
            {
                var minRate = poItem.BilledQty > 0 ? (poItem.BilledQty * poItem.UnitPrice) / poItem.BilledQty : 0;
                if (update.UnitPrice < minRate && update.UnitPrice != 0)
                    throw new BusinessException("MyERP:04020")
                        .WithData("itemId", poItem.ItemId)
                        .WithData("billedRate", minRate)
                        .WithData("requestedRate", update.UnitPrice);
            }

            // Track old qty & conversion factor for Bin and upstream fulfillment adjustments
            var oldQuantity = poItem.Quantity;
            var oldConversionFactor = poItem.ConversionFactor;
            var oldStockQty = poItem.StockQty;

            // Update fields
            poItem.Quantity = update.Quantity;
            if (!string.IsNullOrWhiteSpace(update.Uom))
                poItem.Uom = update.Uom;
            poItem.ConversionFactor = newConversionFactor;
            poItem.UnitPrice = update.UnitPrice;
            if (update.WarehouseId.HasValue)
                poItem.WarehouseId = update.WarehouseId;

            // Adjust Bin.OrderedQty for qty changes (delta in stock UOM)
            var qtyDelta = poItem.StockQty - oldStockQty;
            if (qtyDelta != 0 && poItem.WarehouseId.HasValue)
            {
                await _binService.UpdateOrderedQtyAsync(
                    poItem.ItemId, poItem.WarehouseId.Value, qtyDelta, po.TenantId);
            }

            if (poItem.MaterialRequestItemId.HasValue && (qtyDelta != 0 || update.Quantity != oldQuantity))
            {
                mrDeltas.Add((poItem.MaterialRequestItemId.Value, oldQuantity, update.Quantity, oldConversionFactor, newConversionFactor));
            }
            if (qtyDelta != 0 && poItem.SalesOrderItemId.HasValue)
            {
                soDeltas.Add((poItem.SalesOrderItemId.Value, qtyDelta));
            }
            if (qtyDelta != 0 && (poItem.SupplierQuotationItemId.HasValue || po.SupplierQuotationId.HasValue))
            {
                sqDeltas.Add((poItem.SupplierQuotationItemId, poItem.ItemId, qtyDelta));
            }

            // Adjust the linked Blanket Order's allocation for the same delta (validates allowance on increase)
            if (qtyDelta != 0 && poItem.BlanketOrderId.HasValue)
            {
                var boRepoForUpdate = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
                var bo = await boRepoForUpdate.FindAsync(poItem.BlanketOrderId.Value);
                var boItem = bo?.Items.FirstOrDefault(i => i.ItemId == poItem.ItemId);
                if (boItem != null)
                {
                    if (qtyDelta > 0)
                    {
                        var updateAllowancePct = await SettingProvider.GetAsync(
                            MyERP.Settings.MyERPSettings.Buying.BlanketOrderAllowance, 0m);
                        boItem.RecordOrder(qtyDelta, updateAllowancePct);
                    }
                    else
                    {
                        boItem.UnrecordOrder(-qtyDelta);
                    }
                    await boRepoForUpdate.UpdateAsync(bo!);
                }
            }

            updatedCount++;
        }

        // Per ERPNext PR #61904 / commit 67ebd725eb: validate Party Specific Item rules after updating items
        var companyRestrictionForUpdate = LazyServiceProvider?.LazyGetService<Core.DomainServices.CompanyRestrictionValidationService>();
        if (companyRestrictionForUpdate != null && po.Items.Count > 0)
        {
            await companyRestrictionForUpdate.ValidateTransactionCompanyAsync(
                "PurchaseOrder", po.CompanyId,
                itemIds: po.Items.Select(i => i.ItemId).Distinct().ToList(),
                supplierIds: new[] { po.SupplierId });
        }

        po.RecalculateTotals();
        po.UpdateFulfillmentStatus();

        await _purchaseOrderManager.AdjustMaterialRequestOrderedQtyAsync(mrDeltas);
        if (soDeltas.Count > 0)
        {
            var soRepoForUpdate = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
            if (soRepoForUpdate != null)
                await _purchaseOrderManager.AdjustSalesOrderOrderedQtyAsync(soDeltas, soRepoForUpdate);
        }
        if (sqDeltas.Count > 0)
        {
            var sqRepoForUpdate = LazyServiceProvider?.LazyGetService<IRepository<SupplierQuotation, Guid>>();
            if (sqRepoForUpdate != null)
                await _purchaseOrderManager.AdjustSupplierQuotationOrderedQtyAsync(po.SupplierQuotationId, sqDeltas, sqRepoForUpdate);
        }

        await _repository.UpdateAsync(po, autoSave: true);

        // Audit trail
        await _activityLogRepository.InsertAsync(new DocumentActivityLog(
            GuidGenerator.Create(), "PurchaseOrder", po.Id, "ItemsUpdated",
            po.CompanyId, po.OrderNumber, po.Status.ToString(), po.Status.ToString(),
            CurrentUser.Id, $"Updated {updatedCount} items, removed {removedItemIds.Count}. Grand total: {previousGrandTotal} → {po.GrandTotal}",
            tenantId: po.TenantId));

        return new UpdateOrderItemsResultDto
        {
            ItemsUpdated = updatedCount,
            NewGrandTotal = po.GrandTotal,
            PreviousGrandTotal = previousGrandTotal,
            Warnings = warnings,
        };
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var order = await _repository.GetAsync(id);
        if (order.Status != Core.DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft purchase orders can be deleted");
        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Validates Buying Blanket Orders referenced by PO items (existence, company scope,
    /// status, validity window, Buying type, Supplier match, and open item membership).
    /// </summary>
    private async Task ValidateBlanketOrdersAsync(
        Guid companyId,
        Guid supplierId,
        DateTime orderDate,
        IEnumerable<(Guid ItemId, Guid? BlanketOrderId)> items)
    {
        var itemList = items.Where(i => i.BlanketOrderId.HasValue).ToList();
        if (itemList.Count == 0)
            return;

        var boIds = itemList.Select(i => i.BlanketOrderId!.Value).Distinct().ToList();
        var boRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
        var blanketOrders = await boRepo.GetListAsync(b => boIds.Contains(b.Id));
        var boMap = blanketOrders.ToDictionary(b => b.Id);

        foreach (var boId in boIds)
        {
            if (!boMap.TryGetValue(boId, out var bo))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Blanket Order {boId} was not found.");
            }

            if (bo.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("blanketOrderCompany", bo.CompanyId)
                    .WithData("purchaseOrderCompany", companyId);
            }

            bo.ValidateOrderItems(
                orderDate,
                "Buying",
                supplierId,
                itemList.Where(i => i.BlanketOrderId == bo.Id).Select(i => i.ItemId));
        }
    }

    /// <summary>
    /// Deducts PO item qty from its linked Blanket Order's allocation (per line, via
    /// BlanketOrderItem.RecordOrder — validated against Qty × (1 + allowance%)).
    /// Allowance comes from MyERP.Buying.BlanketOrderAllowance, mirroring the Selling-side
    /// enforcement already wired into SalesOrderAppService.
    /// </summary>
    private async Task ConsumeBlanketOrdersAsync(PurchaseOrder po)
    {
        var linkedItems = po.Items.Where(i => i.BlanketOrderId.HasValue).ToList();
        if (linkedItems.Count == 0) return;

        var allowancePct = await SettingProvider.GetAsync(
            MyERP.Settings.MyERPSettings.Buying.BlanketOrderAllowance, 0m);
        var boRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();

        foreach (var group in linkedItems.GroupBy(i => i.BlanketOrderId!.Value))
        {
            var bo = await boRepository.FindAsync(group.Key);
            if (bo == null) continue;
            bo.ValidateOrderItems(po.OrderDate, "Buying", po.SupplierId, group.Select(i => i.ItemId));
            foreach (var item in group)
            {
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.RecordOrder(item.StockQty, allowancePct);
            }
            await boRepository.UpdateAsync(bo);
        }
    }

    /// <summary>Reverses ConsumeBlanketOrdersAsync's deduction (called from CancelAsync).</summary>
    private async Task ReleaseBlanketOrdersAsync(PurchaseOrder po)
    {
        var linkedItems = po.Items.Where(i => i.BlanketOrderId.HasValue).ToList();
        if (linkedItems.Count == 0) return;

        var boRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();

        foreach (var group in linkedItems.GroupBy(i => i.BlanketOrderId!.Value))
        {
            var bo = await boRepository.FindAsync(group.Key);
            if (bo == null) continue;
            foreach (var item in group)
            {
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.UnrecordOrder(item.StockQty);
            }
            await boRepository.UpdateAsync(bo);
        }
    }

    /// <summary>Releases Blanket Order allocation for unreceived quantities when a PO is short-closed.</summary>
    private async Task ReleaseBlanketOrdersOnCloseAsync(PurchaseOrder po)
    {
        var linkedItems = po.Items.Where(i => i.BlanketOrderId.HasValue && i.PendingReceiptQty > 0).ToList();
        if (linkedItems.Count == 0) return;

        var boRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
        foreach (var group in linkedItems.GroupBy(i => i.BlanketOrderId!.Value))
        {
            var bo = await boRepository.FindAsync(group.Key);
            if (bo == null) continue;
            foreach (var item in group)
            {
                var pendingStockQty = item.PendingReceiptQty * item.ConversionFactor;
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.UnrecordOrder(pendingStockQty);
            }
            await boRepository.UpdateAsync(bo);
        }
    }

    /// <summary>Re-records Blanket Order allocation for pending receipt quantities when a PO is reopened.</summary>
    private async Task ConsumeBlanketOrdersOnReopenAsync(PurchaseOrder po)
    {
        var linkedItems = po.Items.Where(i => i.BlanketOrderId.HasValue && i.PendingReceiptQty > 0).ToList();
        if (linkedItems.Count == 0) return;

        var allowancePct = await SettingProvider.GetAsync(
            MyERP.Settings.MyERPSettings.Buying.BlanketOrderAllowance, 0m);
        var boRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
        foreach (var group in linkedItems.GroupBy(i => i.BlanketOrderId!.Value))
        {
            var bo = await boRepository.FindAsync(group.Key);
            if (bo == null) continue;
            foreach (var item in group)
            {
                var pendingStockQty = item.PendingReceiptQty * item.ConversionFactor;
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.RecordOrder(pendingStockQty, allowancePct);
            }
            await boRepository.UpdateAsync(bo);
        }
    }

    private async Task<string?> ResolveSupplierNameAsync(Guid supplierId)
    {
        var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.Supplier, Guid>>();
        var supplier = await supplierRepo.FindAsync(supplierId);
        return supplier?.Name;
    }

    /// <summary>
    /// Get payment entries linked to this purchase order (advance payments to supplier).
    /// </summary>
    public async Task<List<OrderPaymentDto>> GetOrderPaymentsAsync(Guid id)
    {
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var payments = peQuery
            .Where(pe => pe.AgainstOrderId == id && pe.AgainstOrderType == "PurchaseOrder")
            .OrderByDescending(pe => pe.PostingDate)
            .Select(pe => new OrderPaymentDto
            {
                PaymentEntryId = pe.Id,
                PaymentNumber = pe.PaymentNumber ?? pe.Id.ToShortCode(),
                PostingDate = pe.PostingDate,
                PaidAmount = pe.PaidAmount,
                PaymentType = pe.PaymentType.ToString(),
                ReferenceNumber = pe.ReferenceNumber,
                Status = pe.Status.ToString()
            }).ToList();
        return payments;
    }

    /// <summary>
    /// Get receipt entries linked to this purchase order (for receipt tracking).
    /// </summary>
    public async Task<List<OrderReceiptDto>> GetOrderReceiptsAsync(Guid id)
    {
        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var prQuery = await prRepo.GetQueryableAsync();
        var receipts = prQuery
            .Where(pr => pr.PurchaseOrderId == id)
            .OrderByDescending(pr => pr.PostingDate)
            .Select(pr => new OrderReceiptDto
            {
                PurchaseReceiptId = pr.Id,
                ReceiptNumber = pr.ReceiptNumber,
                PostingDate = pr.PostingDate,
                Status = pr.Status.ToString(),
                ItemCount = pr.Items.Count
            }).ToList();
        return receipts;
    }

    /// <summary>
    /// Marks drop-ship PO items as delivered without a Purchase Receipt.
    /// Per ERPNext PO.update_dropship_received_qty: directly updates received_qty on PO items
    /// and cascades delivery status to the linked Sales Order.
    /// Only valid for items that are delivered_by_supplier on the source SO.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<PurchaseOrderDto> UpdateDropShipDeliveredQtyAsync(Guid id, UpdateDropShipDeliveredQtyDto input)
    {
        var po = await _repository.GetAsync(id);
        if (po.Status == DocumentStatus.Draft || po.Status == DocumentStatus.Cancelled || po.Status == DocumentStatus.Closed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "PurchaseOrder")
                .WithData("status", po.Status.ToString());

        if (!input.Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        foreach (var deliveryItem in input.Items)
        {
            var poItem = po.Items.FirstOrDefault(i => i.Id == deliveryItem.PurchaseOrderItemId);
            if (poItem == null)
                throw new BusinessException(MyERPDomainErrorCodes.PurchaseOrderItemNotFoundForDelivery)
                    .WithData("itemId", deliveryItem.PurchaseOrderItemId);

            // Per ERPNext PR #61595: prevent drop-ship deliveries against closed Purchase Order items
            if (poItem.IsClosed)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Item '{poItem.Description}' is closed. Reopen the row before updating its delivered quantity.");

            // Per ERPNext PR #62094 (commit 217d288f5a): only drop-ship items can have delivered qty updated
            if (!poItem.DeliveredBySupplier)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Item '{poItem.Description}' is not a drop ship item. Only drop ship items can have Delivered Qty updated.");

            // Validate: negative qty change cannot exceed current received_qty
            if (deliveryItem.QtyChange < 0 && Math.Abs(deliveryItem.QtyChange) > poItem.ReceivedQty)
                throw new BusinessException(MyERPDomainErrorCodes.DropShipQtyReductionExceeded)
                    .WithData("itemCode", poItem.Description)
                    .WithData("maxReduction", poItem.ReceivedQty);

            // Validate: positive qty change cannot exceed remaining (qty - received_qty)
            if (deliveryItem.QtyChange > 0 && poItem.ReceivedQty + deliveryItem.QtyChange > poItem.Quantity)
                throw new BusinessException(MyERPDomainErrorCodes.DropShipQtyIncreaseExceeded)
                    .WithData("itemCode", poItem.Description)
                    .WithData("maxIncrease", poItem.Quantity - poItem.ReceivedQty);

            poItem.ReceivedQty += deliveryItem.QtyChange;
        }

        // Recalculate PO fulfillment status
        po.UpdateFulfillmentStatus();
        await _repository.UpdateAsync(po, autoSave: true);

        // Cascade delivery status to linked Sales Order(s)
        await UpdateLinkedSalesOrderDeliveryStatusAsync(po);

        // Activity log
        await _activityLogRepository.InsertAsync(new DocumentActivityLog(
            Guid.NewGuid(), "PurchaseOrder", po.Id,
            "DropShipDelivered", po.CompanyId,
            po.OrderNumber, po.Status.ToString(), po.Status.ToString(),
            CurrentUser.Id ?? Guid.Empty,
            $"Drop-ship delivery qty updated for {input.Items.Count} item(s)",
            po.TenantId));

        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    /// <summary>
    /// After updating drop-ship received qty on PO, cascades the delivery status
    /// to linked Sales Orders (per ERPNext DropShipService.update_delivered_qty_in_sales_order).
    /// Matches via explicit PurchaseOrderItem.SalesOrderItemId / SalesOrderId FKs first so only
    /// the linked Sales Order rows are updated; falls back to legacy note matching only for
    /// older POs without FK links.
    /// </summary>
    private async Task UpdateLinkedSalesOrderDeliveryStatusAsync(PurchaseOrder po)
    {
        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
        var soQuery = await soRepo.WithDetailsAsync(so => so.Items);
        if (soQuery == null || !soQuery.Any())
        {
            soQuery = await soRepo.GetQueryableAsync();
        }

        var linkedSoIds = po.Items
            .Where(pi => pi.SalesOrderId.HasValue)
            .Select(pi => pi.SalesOrderId!.Value)
            .Distinct()
            .ToList();
        var linkedSoItemIds = po.Items
            .Where(pi => pi.SalesOrderItemId.HasValue)
            .Select(pi => pi.SalesOrderItemId!.Value)
            .Distinct()
            .ToList();

        List<Sales.Entities.SalesOrder> candidateSOs;
        if (linkedSoIds.Count > 0 || linkedSoItemIds.Count > 0)
        {
            candidateSOs = soQuery
                .Where(so => so.CompanyId == po.CompanyId
                    && so.Status != DocumentStatus.Draft
                    && so.Status != DocumentStatus.Cancelled
                    && (linkedSoIds.Contains(so.Id)
                        || so.Items.Any(i => linkedSoItemIds.Contains(i.Id))))
                .ToList();
        }
        else if (po.Notes != null && po.Notes.Contains("Drop-ship order for SO"))
        {
            candidateSOs = soQuery
                .Where(so => so.CompanyId == po.CompanyId
                    && so.Status != DocumentStatus.Draft
                    && so.Status != DocumentStatus.Cancelled)
                .ToList();
        }
        else
        {
            return;
        }

        var modifiedSOs = ApplyDropShipDeliveryToSalesOrders(po, candidateSOs);
        foreach (var so in modifiedSOs)
        {
            await soRepo.UpdateAsync(so);
        }
    }

    /// <summary>
    /// Applies drop-ship received quantities from <paramref name="po"/> onto the linked
    /// <paramref name="candidateSalesOrders"/> using explicit SalesOrderItemId/SalesOrderId FKs
    /// when present (preventing cross-order clobbering), with legacy supplier+item fallback only
    /// when no FK links exist on the PO.
    /// </summary>
    public static List<Sales.Entities.SalesOrder> ApplyDropShipDeliveryToSalesOrders(
        PurchaseOrder po,
        IEnumerable<Sales.Entities.SalesOrder> candidateSalesOrders)
    {
        var updated = new List<Sales.Entities.SalesOrder>();
        var fkLinkedPoItems = po.Items
            .Where(pi => pi.SalesOrderItemId.HasValue || pi.SalesOrderId.HasValue)
            .ToList();

        if (fkLinkedPoItems.Count > 0)
        {
            foreach (var so in candidateSalesOrders)
            {
                if (so.Status == DocumentStatus.Draft || so.Status == DocumentStatus.Cancelled)
                    continue;

                var soChanged = false;
                foreach (var soItem in so.Items)
                {
                    var matchingPoItems = fkLinkedPoItems
                        .Where(pi =>
                            (pi.SalesOrderItemId.HasValue && pi.SalesOrderItemId.Value == soItem.Id)
                            || (!pi.SalesOrderItemId.HasValue && pi.SalesOrderId == so.Id && soItem.DeliveredBySupplier && pi.ItemId == soItem.ItemId))
                        .ToList();

                    if (matchingPoItems.Count == 0)
                        continue;

                    var totalDelivered = matchingPoItems.Sum(pi =>
                        Purchasing.DomainServices.PurchaseOrderManager.CalculateDropShipDeliveredQty(
                            pi.ReceivedQty,
                            pi.ConversionFactor,
                            soItem.ConversionFactor));

                    soItem.DeliveredQty = totalDelivered;
                    soChanged = true;
                }

                if (soChanged)
                {
                    so.UpdateFulfillmentStatus();
                    updated.Add(so);
                }
            }

            return updated;
        }

        // Legacy fallback for older POs created before SalesOrderId/SalesOrderItemId FKs were populated
        if (po.Notes == null || !po.Notes.Contains("Drop-ship order for SO"))
            return updated;

        foreach (var so in candidateSalesOrders)
        {
            if (so.Status == DocumentStatus.Draft || so.Status == DocumentStatus.Cancelled)
                continue;

            var hasDropShipItems = so.Items.Any(i => i.DeliveredBySupplier && i.SupplierId == po.SupplierId);
            if (!hasDropShipItems) continue;

            foreach (var soItem in so.Items.Where(i => i.DeliveredBySupplier && i.SupplierId == po.SupplierId))
            {
                var matchingPoItem = po.Items.FirstOrDefault(pi => pi.ItemId == soItem.ItemId);
                if (matchingPoItem != null)
                {
                    soItem.DeliveredQty = Purchasing.DomainServices.PurchaseOrderManager.CalculateDropShipDeliveredQty(
                        matchingPoItem.ReceivedQty,
                        matchingPoItem.ConversionFactor,
                        soItem.ConversionFactor);
                }
            }
            so.UpdateFulfillmentStatus();
            updated.Add(so);
        }

        return updated;
    }

    /// <summary>
    /// Records supplier confirmation/acknowledgment of a purchase order.
    /// Per ERPNext: suppliers confirm receipt, provide their reference number and promised delivery date.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<PurchaseOrderDto> RecordSupplierConfirmationAsync(Guid id, RecordSupplierConfirmationDto input)
    {
        var po = await _repository.GetAsync(id);
        po.RecordSupplierConfirmation(
            input.ConfirmationNumber,
            input.ConfirmationDate ?? MalaysiaTime.Now,
            input.PromisedDeliveryDate);
        await _repository.UpdateAsync(po);

        // Activity log
        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Domain.Repositories.IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            Guid.NewGuid(), "PurchaseOrder", id,
            "SupplierConfirmed", po.CompanyId,
            po.OrderNumber, po.Status.ToString(), po.Status.ToString(),
            CurrentUser.Id ?? Guid.Empty,
            $"Supplier confirmed: {input.ConfirmationNumber ?? "N/A"}, Promised: {input.PromisedDeliveryDate?.ToString("yyyy-MM-dd") ?? "N/A"}",
            po.TenantId));

        return ObjectMapper.Map<PurchaseOrder, PurchaseOrderDto>(po);
    }

    /// <summary>
    /// Gets pending Material Request items (Purchase type) that haven't been fully ordered.
    /// Used by PO form "Get Items from Material Request" button.
    /// Per ERPNext PR #58855 / buying/utils.py: MR must be Submitted (docstatus=1), not stopped/closed, with per_ordered < 99.99%.
    /// If supplierId is provided, filters items by default supplier (ERPNext get_material_requests_based_on_supplier).
    /// </summary>
    public async Task<List<PendingMaterialRequestItemDto>> GetPendingMaterialRequestItemsAsync(
        Guid? companyId = null, Guid? supplierId = null)
    {
        var mrQuery = await _materialRequestRepository.WithDetailsAsync(mr => mr.Items);

        var query = mrQuery.Where(mr =>
            mr.RequestType == Purchasing.MaterialRequestType.Purchase &&
            mr.Status == Core.DocumentStatus.Submitted);

        if (companyId.HasValue)
            query = query.Where(mr => mr.CompanyId == companyId.Value);

        var requests = query.ToList()
            .Where(mr => mr.PerOrdered < 100m)
            .ToList();

        List<Guid>? supplierItemIds = null;
        if (supplierId.HasValue)
        {
            var itemDefaultRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.ItemDefault, Guid>>();
            var defaultQuery = await itemDefaultRepo.GetQueryableAsync();
            var q = defaultQuery.Where(d => d.DefaultSupplierId == supplierId.Value);
            if (companyId.HasValue)
                q = q.Where(d => d.CompanyId == companyId.Value);

            supplierItemIds = q.Select(d => d.ItemId).Distinct().ToList();
        }

        // Batch-resolve item names
        var allItemIds = requests.SelectMany(mr => mr.Items).Select(i => i.ItemId).Distinct().ToList();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Domain.Repositories.IRepository<Inventory.Entities.Item, Guid>>();
        var itemQuery = await itemRepo.GetQueryableAsync();
        var itemNames = itemQuery
            .Where(i => allItemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.ItemCode, i.ItemName })
            .ToList()
            .ToDictionary(i => i.Id, i => $"{i.ItemCode} - {i.ItemName}");

        var result = new List<PendingMaterialRequestItemDto>();
        foreach (var mr in requests)
        {
            foreach (var item in mr.Items)
            {
                if (supplierItemIds != null && !supplierItemIds.Contains(item.ItemId))
                    continue;

                var pendingQty = item.Quantity - item.OrderedQuantity;
                if (pendingQty > 0)
                {
                    result.Add(new PendingMaterialRequestItemDto
                    {
                        MaterialRequestId = mr.Id,
                        MaterialRequestNumber = mr.RequestNumber,
                        RequestDate = mr.RequestDate,
                        RequiredByDate = mr.RequiredByDate,
                        MaterialRequestItemId = item.Id,
                        ItemId = item.ItemId,
                        ItemName = itemNames.GetValueOrDefault(item.ItemId) ?? item.ItemName,
                        PendingQty = pendingQty,
                        Uom = item.Uom,
                        WarehouseId = item.WarehouseId,
                    });
                }
            }
        }

        return result.OrderBy(r => r.RequestDate).ThenBy(r => r.ItemName).ToList();
    }

    /// <summary>
    /// Returns POs grouped by fulfillment stage for a Kanban-style tracking board.
    /// Per ERPNext: procurement managers use this daily to track order pipeline.
    /// </summary>
    public async Task<PurchaseOrderTrackingBoardDto> GetTrackingBoardAsync(Guid companyId)
    {
        var queryable = await _repository.GetQueryableAsync();
        var orders = queryable
            .Where(po => po.CompanyId == companyId
                && po.Status != DocumentStatus.Draft
                && po.Status != DocumentStatus.Cancelled)
            .OrderByDescending(po => po.OrderDate)
            .Take(200)
            .ToList();

        var supplierIds = orders.Select(o => o.SupplierId).Distinct().ToList();
        var supplierQuery = await _supplierRepository.GetQueryableAsync();
        var supplierNames = supplierQuery
            .Where(s => supplierIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name })
            .ToDictionary(s => s.Id, s => s.Name);

        var today = MalaysiaTime.Today;
        var cards = orders.Select(po =>
        {
            var perReceived = po.Items.Count > 0
                ? po.Items.Min(i => i.Quantity > 0 ? Math.Min(100, i.ReceivedQty / i.Quantity * 100) : 100)
                : 0m;
            var perBilled = po.Items.Count > 0
                ? po.Items.Min(i => i.Quantity > 0 ? Math.Min(100, i.BilledQty / i.Quantity * 100) : 100)
                : 0m;

            var stage = perReceived >= 99.99m && perBilled >= 99.99m ? "Completed"
                : perReceived >= 99.99m ? "FullyReceived"
                : perReceived > 0 ? "PartiallyReceived"
                : "Ordered";

            var effectiveDate = po.ExpectedDeliveryDate ?? po.OrderDate.AddDays(14);
            var isOverdue = stage != "Completed" && stage != "FullyReceived" && effectiveDate < today;
            var daysOverdue = isOverdue ? (int)(today - effectiveDate).TotalDays : 0;

            return new TrackingBoardCardDto
            {
                OrderId = po.Id,
                OrderNumber = po.OrderNumber,
                SupplierName = supplierNames.GetValueOrDefault(po.SupplierId, "—"),
                OrderDate = po.OrderDate,
                ExpectedDate = po.ExpectedDeliveryDate,
                GrandTotal = po.GrandTotal,
                PerReceived = Math.Round(perReceived, 1),
                PerBilled = Math.Round(perBilled, 1),
                Stage = stage,
                IsOverdue = isOverdue,
                DaysOverdue = daysOverdue,
                ItemCount = po.Items.Count
            };
        }).ToList();

        return new PurchaseOrderTrackingBoardDto
        {
            Ordered = cards.Where(c => c.Stage == "Ordered").ToList(),
            PartiallyReceived = cards.Where(c => c.Stage == "PartiallyReceived").ToList(),
            FullyReceived = cards.Where(c => c.Stage == "FullyReceived").ToList(),
            Completed = cards.Where(c => c.Stage == "Completed").ToList(),
            TotalOrders = cards.Count,
            OverdueCount = cards.Count(c => c.IsOverdue),
            TotalValue = orders.Sum(po => po.GrandTotal * (po.ExchangeRate > 0 ? po.ExchangeRate : 1m))
        };
    }
}

