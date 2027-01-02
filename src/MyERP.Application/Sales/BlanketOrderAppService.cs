using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

[Authorize(MyERPPermissions.SalesOrders.Default)]
public class BlanketOrderAppService : ApplicationService, IBlanketOrderAppService
{
    private readonly IRepository<BlanketOrder, Guid> _repository;

    public BlanketOrderAppService(IRepository<BlanketOrder, Guid> repository) => _repository = repository;

    public async Task<PagedResultDto<BlanketOrderDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter;
            query = query.Where(x => x.OrderNumber.Contains(filter)
                || (x.PartyName != null && x.PartyName.Contains(filter)));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(x => x.FromDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.FromDate < input.ToDate.Value.Date.AddDays(1));

        var totalCount = query.Count();
        var items = query.OrderByDescending(b => b.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<BlanketOrderDto>(totalCount, items.Select(x => ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(x)).ToList());
    }

    /// <summary>
    /// Returns active submitted Blanket Orders strictly scoped to the requested party
    /// (or the Customer converted from a Lead/Prospect). Per ERPNext queries.get_blanket_orders
    /// (commits a5a5cbbb05, 09fd286163): when no party is resolved, returns an empty list
    /// rather than offering another party's Blanket Orders.
    /// </summary>
    public async Task<List<BlanketOrderDto>> GetActiveForPartyAsync(GetActiveBlanketOrdersInput input)
    {
        if (input.CompanyId == Guid.Empty)
            return new List<BlanketOrderDto>();

        var orderType = string.IsNullOrWhiteSpace(input.OrderType) ? "Selling" : input.OrderType;
        Guid? effectivePartyId = input.PartyId.HasValue && input.PartyId.Value != Guid.Empty
            ? input.PartyId.Value
            : null;

        if (!effectivePartyId.HasValue && string.Equals(orderType, "Selling", StringComparison.OrdinalIgnoreCase))
        {
            var boRateService = LazyServiceProvider?.LazyGetService<BlanketOrderRateService>();
            if (boRateService != null)
            {
                effectivePartyId = await boRateService.ResolveCustomerIdAsync(
                    customerId: null, input.LeadId, input.ProspectId, input.CompanyId);
            }
        }

        if (!effectivePartyId.HasValue)
            return new List<BlanketOrderDto>();

        var txDate = (input.TransactionDate ?? MalaysiaTime.Now).Date;
        var query = (await _repository.WithDetailsAsync()).AsQueryable()
            .Where(bo => bo.CompanyId == input.CompanyId
                && bo.Status == DocumentStatus.Submitted
                && bo.OrderType == orderType
                && bo.PartyId == effectivePartyId.Value
                && bo.FromDate.Date <= txDate
                && bo.ToDate.Date >= txDate);

        if (!string.IsNullOrWhiteSpace(input.Currency))
        {
            var currency = input.Currency.Trim().ToUpperInvariant();
            query = query.Where(bo => bo.Currency == currency);
        }

        // Per ERPNext PR #67986 (queries.get_blanket_orders): filter by typed text against OrderNumber
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filterLower = input.Filter.Trim().ToLowerInvariant();
            query = query.Where(bo => bo.OrderNumber != null
                && bo.OrderNumber.ToLower().Contains(filterLower));
        }

        var candidates = query.OrderByDescending(b => b.CreationTime).ToList();
        if (input.ItemId.HasValue && input.ItemId.Value != Guid.Empty)
        {
            var itemId = input.ItemId.Value;
            candidates = candidates
                .Where(bo => bo.Items.Any(i => i.ItemId == itemId && !i.IsClosed && i.RemainingQty > 0))
                .ToList();
        }

        // Per ERPNext PR #67986: apply limit_start / limit_page_length pagination when requested
        IEnumerable<BlanketOrder> paged = candidates;
        if (input.SkipCount > 0)
        {
            paged = paged.Skip(input.SkipCount);
        }
        if (input.MaxResultCount.HasValue && input.MaxResultCount.Value > 0)
        {
            paged = paged.Take(input.MaxResultCount.Value);
        }

        return paged.Select(x => ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(x)).ToList();
    }

    private async Task<BlanketOrder> GetWithDetailsOrThrowAsync(Guid id)
    {
        var bo = (await _repository.WithDetailsAsync()).FirstOrDefault(b => b.Id == id);
        if (bo == null)
        {
            throw new Volo.Abp.Domain.Entities.EntityNotFoundException(typeof(BlanketOrder), id);
        }

        return bo;
    }

    public async Task<BlanketOrderDto> GetAsync(Guid id)
    {
        var bo = await GetWithDetailsOrThrowAsync(id);
        return ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(bo);
    }

    [Authorize(MyERPPermissions.SalesOrders.Create)]
    public async Task<BlanketOrderDto> CreateAsync(CreateBlanketOrderDto input)
    {
        if (!string.Equals(input.OrderType, "Selling", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(input.OrderType, "Buying", StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Invalid Blanket Order type '{input.OrderType}'. Must be 'Selling' or 'Buying'.");
        }

        if (input.Items == null || !input.Items.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems)
                .WithData("documentType", "BlanketOrder");
        }

        // ERPNext validate_dates: rejected at save, not only at submit.
        if (input.FromDate.Date > input.ToDate.Date)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "From Date cannot be greater than To Date.");

        // Validate all items are active
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        var itemIds = input.Items.Select(i => i.ItemId).ToArray();
        await itemValidation.ValidateItemsForTransactionAsync(itemIds);

        // Company-restriction check: every other Selling/Purchasing document wires this in.
        // PartyId is a Customer for a Selling agreement, a Supplier for a Buying one.
        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "BlanketOrder", input.CompanyId, itemIds: itemIds,
            customerIds: string.Equals(input.OrderType, "Selling", StringComparison.OrdinalIgnoreCase) ? new[] { input.PartyId } : null,
            supplierIds: string.Equals(input.OrderType, "Selling", StringComparison.OrdinalIgnoreCase) ? null : new[] { input.PartyId });

        var companyCurrency = "MYR";
        if (LazyServiceProvider != null)
        {
            var companyRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Core.Entities.Company, Guid>>();
            var company = companyRepo != null ? await companyRepo.FindAsync(input.CompanyId) : null;
            if (!string.IsNullOrWhiteSpace(company?.CurrencyCode))
                companyCurrency = company.CurrencyCode;
        }

        var currency = string.IsNullOrWhiteSpace(input.Currency)
            ? companyCurrency
            : input.Currency.Trim().ToUpperInvariant();
        var exchangeRate = input.ExchangeRate;
        if (string.Equals(currency, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            if (exchangeRate <= 0)
                exchangeRate = 1m;
        }
        else if (exchangeRate <= 0)
        {
            var exchangeService = LazyServiceProvider?.LazyGetService<MyERP.Accounting.DomainServices.CurrencyExchangeService>();
            exchangeRate = exchangeService != null
                ? await exchangeService.GetExchangeRateAsync(currency, companyCurrency, input.FromDate)
                : 1m;
            if (exchangeRate <= 0)
                exchangeRate = 1m;
        }

        var resolvedPartyName = await ResolvePartyNameAsync(input.OrderType, input.PartyId, input.PartyName);
        var (itemInfoMap, partyItemCodeMap) = await ResolveItemMetadataAsync(input.OrderType, input.PartyId, itemIds);

        var bo = new BlanketOrder(GuidGenerator.Create(), input.CompanyId,
            await GenerateOrderNumberAsync(input.CompanyId), input.OrderType,
            input.PartyId, input.FromDate, input.ToDate, CurrentTenant.Id)
        {
            PartyName = resolvedPartyName,
            Currency = currency,
            ExchangeRate = exchangeRate
        };
        // Per ERPNext PR #70563 (fix/blanket-order-rates-from-price-list):
        // rows sent without a rate take it from the active price list.
        var fallbackPriceMap = await ResolveFallbackPricesAsync(
            input.CompanyId, input.OrderType, input.PartyId, currency, input.FromDate, input.Items);

        foreach (var item in input.Items)
        {
            var effectiveRate = item.Rate > 0m
                ? item.Rate
                : (fallbackPriceMap != null && fallbackPriceMap.TryGetValue(item.ItemId, out var plRate) ? plRate : item.Rate);
            itemInfoMap.TryGetValue(item.ItemId, out var info);
            partyItemCodeMap.TryGetValue(item.ItemId, out var partyCode);
            var effectiveItemName = !string.IsNullOrWhiteSpace(item.ItemName) ? item.ItemName : info.ItemName;
            var effectiveStockUom = !string.IsNullOrWhiteSpace(item.StockUom) ? item.StockUom : info.StockUom;
            bo.AddItem(item.ItemId, item.Qty, effectiveRate, effectiveItemName, partyItemCode: partyCode, stockUom: effectiveStockUom);
        }
        await _repository.InsertAsync(bo);
        return ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(bo);
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<BlanketOrderDto> UpdateAsync(Guid id, UpdateBlanketOrderDto input)
    {
        var bo = await GetWithDetailsOrThrowAsync(id);
        if (bo.Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (!string.Equals(input.OrderType, "Selling", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(input.OrderType, "Buying", StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Invalid Blanket Order type '{input.OrderType}'. Must be 'Selling' or 'Buying'.");
        }

        if (input.Items == null || !input.Items.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems)
                .WithData("documentType", "BlanketOrder");
        }

        if (input.FromDate.Date > input.ToDate.Date)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "From Date cannot be greater than To Date.");

        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        var itemIds = input.Items.Select(i => i.ItemId).ToArray();
        await itemValidation.ValidateItemsForTransactionAsync(itemIds);

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "BlanketOrder", bo.CompanyId, itemIds: itemIds,
            customerIds: string.Equals(input.OrderType, "Selling", StringComparison.OrdinalIgnoreCase) ? new[] { input.PartyId } : null,
            supplierIds: string.Equals(input.OrderType, "Selling", StringComparison.OrdinalIgnoreCase) ? null : new[] { input.PartyId });

        var (currency, exchangeRate) = await ResolveCurrencyAndRateAsync(bo.CompanyId, input.Currency, input.ExchangeRate, input.FromDate);
        var resolvedPartyName = await ResolvePartyNameAsync(input.OrderType, input.PartyId, input.PartyName);
        var (itemInfoMap, partyItemCodeMap) = await ResolveItemMetadataAsync(input.OrderType, input.PartyId, itemIds);
        var fallbackPriceMap = await ResolveFallbackPricesAsync(
            bo.CompanyId, input.OrderType, input.PartyId, currency, input.FromDate, input.Items);

        bo.UpdateDetails(input.OrderType, input.PartyId, resolvedPartyName, input.FromDate, input.ToDate, currency, exchangeRate);
        bo.ReplaceItems(input.Items.Select(item =>
        {
            var effectiveRate = item.Rate > 0m
                ? item.Rate
                : (fallbackPriceMap != null && fallbackPriceMap.TryGetValue(item.ItemId, out var plRate) ? plRate : item.Rate);
            itemInfoMap.TryGetValue(item.ItemId, out var info);
            partyItemCodeMap.TryGetValue(item.ItemId, out var partyCode);
            var effectiveItemName = !string.IsNullOrWhiteSpace(item.ItemName) ? item.ItemName : info.ItemName;
            var effectiveStockUom = !string.IsNullOrWhiteSpace(item.StockUom) ? item.StockUom : info.StockUom;
            return (item.ItemId, item.Qty, effectiveRate, effectiveItemName, partyCode, effectiveStockUom);
        }));

        await _repository.UpdateAsync(bo, autoSave: true);
        return ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(bo);
    }

    [Authorize(MyERPPermissions.SalesOrders.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var bo = await _repository.GetAsync(id);
        if (bo.Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        await _repository.DeleteAsync(bo, autoSave: true);
    }

    [Authorize(MyERPPermissions.SalesOrders.Submit)]
    public async Task<BlanketOrderDto> SubmitAsync(Guid id)
    {
        var bo = await GetWithDetailsOrThrowAsync(id);
        bo.Submit();
        await _repository.UpdateAsync(bo);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "BlanketOrder", bo.Id, "Submitted",
            bo.CompanyId, bo.OrderNumber, "Draft", "Submitted",
            CurrentUser.Id, tenantId: bo.TenantId));

        return ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(bo);
    }

    [Authorize(MyERPPermissions.SalesOrders.Cancel)]
    public async Task<BlanketOrderDto> CancelAsync(Guid id)
    {
        var bo = await _repository.GetAsync(id);

        // Per ERPNext blanket_order.py: cannot cancel Blanket Order while active Sales/Purchase Orders reference it
        var soRepo = LazyServiceProvider.LazyGetService<IRepository<SalesOrder, Guid>>();
        if (soRepo != null)
        {
            var soQuery = await soRepo.WithDetailsAsync(o => o.Items);
            var hasActiveSo = soQuery.Any(so =>
                so.Status != DocumentStatus.Draft
                && so.Status != DocumentStatus.Cancelled
                && so.Items.Any(i => i.BlanketOrderId == bo.Id));
            if (hasActiveSo)
            {
                throw new Volo.Abp.BusinessException("MyERP:01010")
                    .WithData("documentType", "Blanket Order")
                    .WithData("dependent", "Sales Order");
            }
        }

        var poRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Purchasing.Entities.PurchaseOrder, Guid>>();
        if (poRepo != null)
        {
            var poQuery = await poRepo.WithDetailsAsync(o => o.Items);
            var hasActivePo = poQuery.Any(po =>
                po.Status != DocumentStatus.Draft
                && po.Status != DocumentStatus.Cancelled
                && po.Items.Any(i => i.BlanketOrderId == bo.Id));
            if (hasActivePo)
            {
                throw new Volo.Abp.BusinessException("MyERP:01010")
                    .WithData("documentType", "Blanket Order")
                    .WithData("dependent", "Purchase Order");
            }
        }

        var previousStatus = bo.Status.ToString();
        bo.Cancel();
        await _repository.UpdateAsync(bo);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "BlanketOrder", bo.Id, "Cancelled",
            bo.CompanyId, bo.OrderNumber, previousStatus, "Cancelled",
            CurrentUser.Id, tenantId: bo.TenantId));

        return ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(bo);
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<BlanketOrderDto> CloseAsync(Guid id)
    {
        var bo = await _repository.GetAsync(id);
        bo.Close();
        await _repository.UpdateAsync(bo);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "BlanketOrder", bo.Id, "Closed",
            bo.CompanyId, bo.OrderNumber, "Submitted", "Closed",
            CurrentUser.Id, tenantId: bo.TenantId));

        return ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(bo);
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<BlanketOrderDto> ReopenAsync(Guid id)
    {
        var bo = await _repository.GetAsync(id);
        bo.Reopen();
        await _repository.UpdateAsync(bo);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "BlanketOrder", bo.Id, "Reopened",
            bo.CompanyId, bo.OrderNumber, "Closed", "Submitted",
            CurrentUser.Id, tenantId: bo.TenantId));

        return ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(bo);
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<BlanketOrderDto> CloseItemAsync(Guid id, Guid itemId)
    {
        var bo = await GetWithDetailsOrThrowAsync(id);
        bo.CloseItem(itemId);
        await _repository.UpdateAsync(bo);
        return ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(bo);
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<BlanketOrderDto> ReopenItemAsync(Guid id, Guid itemId)
    {
        var bo = await GetWithDetailsOrThrowAsync(id);
        bo.ReopenItem(itemId);
        await _repository.UpdateAsync(bo);
        return ObjectMapper.Map<BlanketOrder, BlanketOrderDto>(bo);
    }

    [Authorize(MyERPPermissions.SalesOrders.Create)]
    public async Task<CreatedBlanketChildOrderDto> CreateSalesOrderAsync(Guid id, DateTime? orderDate = null)
    {
        var bo = await GetWithDetailsOrThrowAsync(id);
        var effectiveDate = (orderDate ?? MalaysiaTime.Now).Date;
        bo.ValidateCanBeOrdered(effectiveDate, expectedOrderType: "Selling", partyId: bo.PartyId, currency: bo.Currency);

        var openItems = bo.Items.Where(i => !i.IsClosed && i.RemainingQty > 0m).ToList();
        if (openItems.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"No open items with remaining quantity on Blanket Order {bo.OrderNumber}.");
        }

        var soNumber = await GenerateChildOrderNumberAsync("SalesOrder", "SO-BO", bo.CompanyId);
        var so = new SalesOrder(GuidGenerator.Create(), bo.CompanyId, bo.PartyId, soNumber, effectiveDate, CurrentTenant.Id)
        {
            CurrencyCode = bo.Currency,
            ExchangeRate = bo.ExchangeRate > 0m ? bo.ExchangeRate : 1m,
            Notes = $"Created from Blanket Order {bo.OrderNumber}",
        };

        foreach (var boItem in openItems)
        {
            so.AddItem(
                boItem.ItemId,
                boItem.ItemName ?? "Blanket Order Item",
                boItem.RemainingQty,
                boItem.Rate,
                0m,
                uom: !string.IsNullOrWhiteSpace(boItem.StockUom) ? boItem.StockUom : "Unit");
            so.Items[^1].BlanketOrderId = bo.Id;
        }

        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        await soRepo.InsertAsync(so, autoSave: true);

        var activityRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        if (activityRepo != null)
        {
            await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "BlanketOrder", bo.Id, "SalesOrderCreated",
                bo.CompanyId, bo.OrderNumber, bo.Status.ToString(), bo.Status.ToString(),
                CurrentUser.Id, $"Created Sales Order {so.OrderNumber} from Blanket Order {bo.OrderNumber}", bo.TenantId));
        }

        return new CreatedBlanketChildOrderDto
        {
            OrderId = so.Id,
            OrderNumber = so.OrderNumber,
            OrderType = "SalesOrder",
            ItemCount = so.Items.Count,
            GrandTotal = so.GrandTotal,
        };
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<CreatedBlanketChildOrderDto> CreatePurchaseOrderAsync(Guid id, DateTime? orderDate = null)
    {
        var bo = await GetWithDetailsOrThrowAsync(id);
        var effectiveDate = (orderDate ?? MalaysiaTime.Now).Date;
        bo.ValidateCanBeOrdered(effectiveDate, expectedOrderType: "Buying", partyId: bo.PartyId, currency: bo.Currency);

        var openItems = bo.Items.Where(i => !i.IsClosed && i.RemainingQty > 0m).ToList();
        if (openItems.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"No open items with remaining quantity on Blanket Order {bo.OrderNumber}.");
        }

        var poNumber = await GenerateChildOrderNumberAsync("PurchaseOrder", "PO-BO", bo.CompanyId);
        var po = new MyERP.Purchasing.Entities.PurchaseOrder(GuidGenerator.Create(), bo.CompanyId, bo.PartyId, poNumber, effectiveDate, CurrentTenant.Id)
        {
            CurrencyCode = bo.Currency,
            ExchangeRate = bo.ExchangeRate > 0m ? bo.ExchangeRate : 1m,
            Notes = $"Created from Blanket Order {bo.OrderNumber}",
        };

        foreach (var boItem in openItems)
        {
            var added = po.AddItem(
                boItem.ItemId,
                boItem.ItemName ?? "Blanket Order Item",
                boItem.RemainingQty,
                boItem.Rate,
                0m,
                uom: !string.IsNullOrWhiteSpace(boItem.StockUom) ? boItem.StockUom : "Unit");
            added.BlanketOrderId = bo.Id;
        }

        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Purchasing.Entities.PurchaseOrder, Guid>>();
        await poRepo.InsertAsync(po, autoSave: true);

        var activityRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        if (activityRepo != null)
        {
            await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "BlanketOrder", bo.Id, "PurchaseOrderCreated",
                bo.CompanyId, bo.OrderNumber, bo.Status.ToString(), bo.Status.ToString(),
                CurrentUser.Id, $"Created Purchase Order {po.OrderNumber} from Blanket Order {bo.OrderNumber}", bo.TenantId));
        }

        return new CreatedBlanketChildOrderDto
        {
            OrderId = po.Id,
            OrderNumber = po.OrderNumber,
            OrderType = "PurchaseOrder",
            ItemCount = po.Items.Count,
            GrandTotal = po.GrandTotal,
        };
    }

    public async Task<List<BlanketOrderLinkedOrderDto>> GetLinkedOrdersAsync(Guid id)
    {
        var bo = await _repository.GetAsync(id);
        if (string.Equals(bo.OrderType, "Buying", StringComparison.OrdinalIgnoreCase))
        {
            var poRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Purchasing.Entities.PurchaseOrder, Guid>>();
            if (poRepo == null) return new List<BlanketOrderLinkedOrderDto>();
            var pos = (await poRepo.WithDetailsAsync(o => o.Items))
                .Where(o => o.Items.Any(i => i.BlanketOrderId == id))
                .OrderByDescending(o => o.OrderDate)
                .ThenByDescending(o => o.CreationTime)
                .ToList();

            return pos.Select(o => new BlanketOrderLinkedOrderDto
            {
                Id = o.Id,
                OrderNumber = o.OrderNumber,
                OrderType = "PurchaseOrder",
                OrderDate = o.OrderDate,
                GrandTotal = o.GrandTotal,
                Status = (int)o.Status,
                BlanketQty = o.Items.Where(i => i.BlanketOrderId == id).Sum(i => i.Quantity),
            }).ToList();
        }
        else
        {
            var soRepo = LazyServiceProvider?.LazyGetService<IRepository<SalesOrder, Guid>>();
            if (soRepo == null) return new List<BlanketOrderLinkedOrderDto>();
            var sos = (await soRepo.WithDetailsAsync(o => o.Items))
                .Where(o => o.Items.Any(i => i.BlanketOrderId == id))
                .OrderByDescending(o => o.OrderDate)
                .ThenByDescending(o => o.CreationTime)
                .ToList();

            return sos.Select(o => new BlanketOrderLinkedOrderDto
            {
                Id = o.Id,
                OrderNumber = o.OrderNumber,
                OrderType = "SalesOrder",
                OrderDate = o.OrderDate,
                GrandTotal = o.GrandTotal,
                Status = (int)o.Status,
                BlanketQty = o.Items.Where(i => i.BlanketOrderId == id).Sum(i => i.Quantity),
            }).ToList();
        }
    }

    private async Task<(string Currency, decimal ExchangeRate)> ResolveCurrencyAndRateAsync(
        Guid companyId, string? requestedCurrency, decimal requestedRate, DateTime effectiveDate)
    {
        var companyCurrency = "MYR";
        if (LazyServiceProvider != null)
        {
            var companyRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Core.Entities.Company, Guid>>();
            var company = companyRepo != null ? await companyRepo.FindAsync(companyId) : null;
            if (!string.IsNullOrWhiteSpace(company?.CurrencyCode))
                companyCurrency = company.CurrencyCode;
        }

        var currency = string.IsNullOrWhiteSpace(requestedCurrency)
            ? companyCurrency
            : requestedCurrency.Trim().ToUpperInvariant();
        var exchangeRate = requestedRate;
        if (string.Equals(currency, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            if (exchangeRate <= 0) exchangeRate = 1m;
        }
        else if (exchangeRate <= 0)
        {
            var exchangeService = LazyServiceProvider?.LazyGetService<MyERP.Accounting.DomainServices.CurrencyExchangeService>();
            exchangeRate = exchangeService != null
                ? await exchangeService.GetExchangeRateAsync(currency, companyCurrency, effectiveDate)
                : 1m;
            if (exchangeRate <= 0) exchangeRate = 1m;
        }

        return (currency, exchangeRate);
    }

    private async Task<string?> ResolvePartyNameAsync(string orderType, Guid partyId, string? providedName)
    {
        if (!string.IsNullOrWhiteSpace(providedName) || LazyServiceProvider == null)
            return providedName;

        if (string.Equals(orderType, "Selling", StringComparison.OrdinalIgnoreCase))
        {
            var customerRepo = LazyServiceProvider.LazyGetService<IRepository<Customer, Guid>>();
            var customer = customerRepo != null ? await customerRepo.FindAsync(partyId) : null;
            return customer?.Name;
        }
        else
        {
            var supplierRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>();
            var supplier = supplierRepo != null ? await supplierRepo.FindAsync(partyId) : null;
            return supplier?.Name;
        }
    }

    private async Task<(Dictionary<Guid, (string? ItemName, string? StockUom)> ItemInfo, Dictionary<Guid, string?> PartyItemCodes)>
        ResolveItemMetadataAsync(string orderType, Guid partyId, Guid[] itemIds)
    {
        var itemInfo = new Dictionary<Guid, (string? ItemName, string? StockUom)>();
        var partyItemCodes = new Dictionary<Guid, string?>();
        if (LazyServiceProvider == null || itemIds.Length == 0)
            return (itemInfo, partyItemCodes);

        var distinctIds = itemIds.Distinct().ToHashSet();

        var itemRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        if (itemRepo != null)
        {
            var q = await itemRepo.GetQueryableAsync();
            if (q != null)
            {
                foreach (var it in q.Where(i => distinctIds.Contains(i.Id)).ToList())
                {
                    itemInfo[it.Id] = (it.ItemName, it.Uom);
                }
            }
        }

        // Per ERPNext blanket_order.py: auto-populate party_item_code from ItemCustomerDetail / ItemSupplier
        if (string.Equals(orderType, "Selling", StringComparison.OrdinalIgnoreCase))
        {
            var custDetailRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Inventory.Entities.ItemCustomerDetail, Guid>>();
            if (custDetailRepo != null)
            {
                var q = await custDetailRepo.GetQueryableAsync();
                if (q != null)
                {
                    foreach (var d in q.Where(x => x.CustomerId == partyId && distinctIds.Contains(x.ItemId)).ToList())
                    {
                        if (!string.IsNullOrWhiteSpace(d.RefCode))
                            partyItemCodes[d.ItemId] = d.RefCode;
                    }
                }
            }
        }
        else
        {
            var supDetailRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Inventory.Entities.ItemSupplier, Guid>>();
            if (supDetailRepo != null)
            {
                var q = await supDetailRepo.GetQueryableAsync();
                if (q != null)
                {
                    foreach (var d in q.Where(x => x.SupplierId == partyId && distinctIds.Contains(x.ItemId)).ToList())
                    {
                        if (!string.IsNullOrWhiteSpace(d.SupplierPartNo))
                            partyItemCodes[d.ItemId] = d.SupplierPartNo;
                    }
                }
            }
        }

        return (itemInfo, partyItemCodes);
    }

    private async Task<Dictionary<Guid, decimal>?> ResolveFallbackPricesAsync(
        Guid companyId,
        string orderType,
        Guid partyId,
        string currency,
        DateTime fromDate,
        CreateBlanketOrderItemDto[] items)
    {
        if (!items.Any(i => i.Rate <= 0m) || LazyServiceProvider == null)
            return null;

        var itemPriceRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Inventory.Entities.ItemPrice, Guid>>();
        var priceListRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Inventory.Entities.PriceList, Guid>>();
        if (itemPriceRepo == null || priceListRepo == null)
            return null;

        var isSelling = string.Equals(orderType, "Selling", StringComparison.OrdinalIgnoreCase);
        var plQuery = await priceListRepo.GetQueryableAsync();
        var validPriceListIds = plQuery
            .Where(pl => pl.IsActive
                && (isSelling ? pl.IsSelling : pl.IsBuying)
                && pl.CurrencyCode == currency
                && (!pl.CompanyId.HasValue || pl.CompanyId.Value == companyId))
            .Select(pl => pl.Id)
            .ToHashSet();

        if (validPriceListIds.Count == 0)
            return null;

        var missingItemIds = items.Where(i => i.Rate <= 0m).Select(i => i.ItemId).Distinct().ToHashSet();
        var effectiveDate = fromDate.Date;
        var ipQuery = await itemPriceRepo.GetQueryableAsync();
        var candidatePrices = ipQuery
            .Where(ip => missingItemIds.Contains(ip.ItemId)
                && validPriceListIds.Contains(ip.PriceListId)
                && ip.CurrencyCode == currency
                && (!ip.ValidFrom.HasValue || ip.ValidFrom.Value.Date <= effectiveDate)
                && (!ip.ValidUpto.HasValue || ip.ValidUpto.Value.Date >= effectiveDate))
            .ToList();

        var fallbackPriceMap = new Dictionary<Guid, decimal>();
        foreach (var group in candidatePrices.GroupBy(ip => ip.ItemId))
        {
            var partyMatch = group.FirstOrDefault(ip =>
                isSelling ? ip.CustomerId == partyId : ip.SupplierId == partyId);
            var genericMatch = group.FirstOrDefault(ip => !ip.CustomerId.HasValue && !ip.SupplierId.HasValue);
            var chosen = partyMatch ?? genericMatch;
            if (chosen != null && chosen.PriceListRate > 0m)
            {
                fallbackPriceMap[group.Key] = chosen.PriceListRate;
            }
        }
        return fallbackPriceMap;
    }

    private async Task<string> GenerateChildOrderNumberAsync(string documentType, string fallbackPrefix, Guid companyId)
    {
        try
        {
            var generator = LazyServiceProvider?.LazyGetService<IDocumentNumberGenerator>();
            if (generator != null)
                return await generator.GenerateAsync(documentType, companyId);
        }
        catch (BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
        {
            // Fall through when no document series is configured
        }
        return $"{fallbackPrefix}-{MalaysiaTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
    }

    /// <summary>
    /// Uses the company's "BlanketOrder" number series when one is configured. No such series is
    /// seeded, so fall back to a timestamp number with a random suffix (the bare timestamp collided
    /// for two orders created within the same second).
    /// </summary>
    private async Task<string> GenerateOrderNumberAsync(Guid companyId)
    {
        try
        {
            return await LazyServiceProvider.LazyGetRequiredService<IDocumentNumberGenerator>()
                .GenerateAsync("BlanketOrder", companyId);
        }
        catch (BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
        {
            return $"BO-{MalaysiaTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
        }
    }
}
