using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory;

/// <summary>
/// Manages Price Lists and Item Prices.
/// Provides item rate resolution for transaction line items.
/// </summary>
[Authorize(MyERPPermissions.Items.Default)]
public class PricingAppService : ApplicationService, IPricingAppService
{
    private readonly IRepository<PriceList, Guid> _priceListRepository;
    private readonly IRepository<ItemPrice, Guid> _itemPriceRepository;

    public PricingAppService(
        IRepository<PriceList, Guid> priceListRepository,
        IRepository<ItemPrice, Guid> itemPriceRepository)
    {
        _priceListRepository = priceListRepository;
        _itemPriceRepository = itemPriceRepository;
    }

    // === Price List CRUD ===

    public async Task<List<PriceListDto>> GetPriceListsAsync()
    {
        var lists = await _priceListRepository.GetListAsync();
        return lists.Where(p => p.IsActive)
            .OrderBy(p => p.Name)
            .Select(ObjectMapper.Map<PriceList, PriceListDto>)
            .ToList();
    }

    [Authorize(MyERPPermissions.Items.Create)]
    public async Task<PriceListDto> CreatePriceListAsync(CreateUpdatePriceListDto input)
    {
        var priceList = new PriceList(
            GuidGenerator.Create(), input.Name, input.CurrencyCode,
            input.IsSelling, input.IsBuying, CurrentTenant.Id)
        {
            IsDefault = input.IsDefault,
            CompanyId = input.CompanyId,
        };
        await _priceListRepository.InsertAsync(priceList);
        return ObjectMapper.Map<PriceList, PriceListDto>(priceList);
    }

    [Authorize(MyERPPermissions.Items.Edit)]
    public async Task<PriceListDto> UpdatePriceListAsync(Guid id, CreateUpdatePriceListDto input)
    {
        var priceList = await _priceListRepository.GetAsync(id);
        priceList.SetName(input.Name);
        priceList.CurrencyCode = input.CurrencyCode;
        priceList.IsSelling = input.IsSelling;
        priceList.IsBuying = input.IsBuying;
        priceList.IsDefault = input.IsDefault;
        priceList.CompanyId = input.CompanyId;
        await _priceListRepository.UpdateAsync(priceList);
        return ObjectMapper.Map<PriceList, PriceListDto>(priceList);
    }

    // === Item Price CRUD ===

    public async Task<PagedResultDto<ItemPriceDto>> GetItemPricesAsync(GetItemPriceListDto input)
    {
        var query = await _itemPriceRepository.GetQueryableAsync();

        if (input.ItemId.HasValue)
            query = query.Where(p => p.ItemId == input.ItemId.Value);
        if (input.PriceListId.HasValue)
            query = query.Where(p => p.PriceListId == input.PriceListId.Value);
        if (input.CustomerId.HasValue)
            query = query.Where(p => p.CustomerId == input.CustomerId.Value);
        if (input.SupplierId.HasValue)
            query = query.Where(p => p.SupplierId == input.SupplierId.Value);

        var totalCount = query.Count();
        var items = query.OrderByDescending(p => p.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<ItemPriceDto>(
            totalCount, items.Select(ObjectMapper.Map<ItemPrice, ItemPriceDto>).ToList());
    }

    [Authorize(MyERPPermissions.Items.Create)]
    public async Task<ItemPriceDto> CreateItemPriceAsync(CreateUpdateItemPriceDto input)
    {
        var price = new ItemPrice(
            GuidGenerator.Create(), input.ItemId, input.PriceListId,
            input.PriceListRate, input.Uom, input.CurrencyCode, CurrentTenant.Id)
        {
            MinQty = input.MinQty,
            ValidFrom = input.ValidFrom,
            ValidUpto = input.ValidUpto,
            CustomerId = input.CustomerId,
            SupplierId = input.SupplierId,
            BatchNo = input.BatchNo,
        };
        await _itemPriceRepository.InsertAsync(price);
        return ObjectMapper.Map<ItemPrice, ItemPriceDto>(price);
    }

    [Authorize(MyERPPermissions.Items.Edit)]
    public async Task<ItemPriceDto> UpdateItemPriceAsync(Guid id, CreateUpdateItemPriceDto input)
    {
        var price = await _itemPriceRepository.GetAsync(id);
        price.PriceListRate = input.PriceListRate;
        price.Uom = input.Uom;
        price.MinQty = input.MinQty;
        price.ValidFrom = input.ValidFrom;
        price.ValidUpto = input.ValidUpto;
        price.CustomerId = input.CustomerId;
        price.SupplierId = input.SupplierId;
        price.BatchNo = input.BatchNo;
        await _itemPriceRepository.UpdateAsync(price);
        return ObjectMapper.Map<ItemPrice, ItemPriceDto>(price);
    }

    [Authorize(MyERPPermissions.Items.Delete)]
    public async Task DeleteItemPriceAsync(Guid id)
    {
        await _itemPriceRepository.DeleteAsync(id);
    }

    // === Price Resolution ===

    /// <summary>
    /// Resolves the best item price for the given context.
    /// Priority: batch-specific > party-specific > min-qty > generic (per ERPNext lookup order).
    /// </summary>
    public async Task<ItemRateResultDto> GetItemRateAsync(GetItemRateRequestDto input)
    {
        // Per ERPNext PR #58926 / commit fd492100b0: ignore disabled price lists
        var priceList = await _priceListRepository.FindAsync(input.PriceListId);
        if (priceList == null || !priceList.IsActive)
            return new ItemRateResultDto { Rate = 0, Source = "None" };

        var query = await _itemPriceRepository.GetQueryableAsync();
        var date = input.TransactionDate ?? MalaysiaTime.Now;

        // Base filter: item + price list
        var candidates = query
            .Where(p => p.ItemId == input.ItemId && p.PriceListId == input.PriceListId)
            .ToList()
            .Where(p => p.IsValidOnDate(date))
            .Where(p => p.MinQty <= input.Qty)
            .ToList();

        // Priority 1: batch-specific
        if (!string.IsNullOrEmpty(input.BatchNo))
        {
            var batchPrice = candidates.FirstOrDefault(p => p.BatchNo == input.BatchNo);
            if (batchPrice != null)
                return new ItemRateResultDto { Rate = batchPrice.PriceListRate, ItemPriceId = batchPrice.Id, Source = "Batch", MatchedUom = batchPrice.Uom };
        }

        // Per ERPNext PR #67397: when row UOM is specified, prefer a party's own price in row UOM,
        // then a party's own price in stock UOM (before a general price in row UOM).
        if (!string.IsNullOrWhiteSpace(input.Uom))
        {
            var stockUom = !string.IsNullOrWhiteSpace(input.StockUom) ? input.StockUom : input.Uom;
            var factor = input.ConversionFactor > 0m ? input.ConversionFactor : 1m;
            var isBuying = input.SupplierId.HasValue && !input.CustomerId.HasValue;
            var partyId = isBuying ? input.SupplierId : input.CustomerId;

            var uomCandidates = candidates
                .Where(p => string.IsNullOrEmpty(p.BatchNo))
                .Select(p => new DomainServices.ItemPriceCandidate(
                    p.PriceListRate, p.Uom, PackingUnit: 0m, p.CustomerId, p.SupplierId, p.ValidFrom))
                .ToList();

            var resolved = DomainServices.ItemDetailsResolverService.ResolvePriceListRateWithPartyStockUomPriority(
                uomCandidates,
                input.Uom,
                stockUom,
                input.Qty,
                factor,
                partyId,
                isBuying);

            if (resolved.PriceListRate.HasValue)
            {
                var matchedEntity = candidates.FirstOrDefault(p =>
                    p.PriceListRate == resolved.PriceListRate.Value
                    && string.Equals(p.Uom, resolved.MatchedUom, StringComparison.OrdinalIgnoreCase)
                    && (resolved.IsPartyPrice
                        ? (isBuying ? p.SupplierId == partyId : p.CustomerId == partyId)
                        : (p.CustomerId == null && p.SupplierId == null)));

                return new ItemRateResultDto
                {
                    Rate = resolved.PriceListRate.Value,
                    ItemPriceId = matchedEntity?.Id,
                    Source = resolved.IsPartyPrice ? (isBuying ? "Supplier" : "Customer") : "PriceList",
                    MatchedUom = resolved.MatchedUom
                };
            }
        }

        // Priority 2: party-specific (customer or supplier)
        if (input.CustomerId.HasValue)
        {
            var customerPrice = candidates
                .Where(p => p.CustomerId == input.CustomerId.Value)
                .OrderByDescending(p => p.MinQty)
                .FirstOrDefault();
            if (customerPrice != null)
                return new ItemRateResultDto { Rate = customerPrice.PriceListRate, ItemPriceId = customerPrice.Id, Source = "Customer", MatchedUom = customerPrice.Uom };
        }
        if (input.SupplierId.HasValue)
        {
            var supplierPrice = candidates
                .Where(p => p.SupplierId == input.SupplierId.Value)
                .OrderByDescending(p => p.MinQty)
                .FirstOrDefault();
            if (supplierPrice != null)
                return new ItemRateResultDto { Rate = supplierPrice.PriceListRate, ItemPriceId = supplierPrice.Id, Source = "Supplier", MatchedUom = supplierPrice.Uom };
        }

        // Priority 3: generic price (no party, no batch) — highest min_qty that applies
        var genericPrice = candidates
            .Where(p => p.CustomerId == null && p.SupplierId == null && string.IsNullOrEmpty(p.BatchNo))
            .OrderByDescending(p => p.MinQty)
            .FirstOrDefault();

        if (genericPrice != null)
            return new ItemRateResultDto { Rate = genericPrice.PriceListRate, ItemPriceId = genericPrice.Id, Source = "PriceList", MatchedUom = genericPrice.Uom };

        return new ItemRateResultDto { Rate = 0, Source = "None" };
    }
}
