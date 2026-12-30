using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using Volo.Abp;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory;

/// <summary>
/// Resolves item details for transaction forms — auto-populates fields when user selects an item.
/// Delegates to ItemDetailsResolverService for proper 3-tier resolution:
/// ItemDefault (per company) → Item → ItemGroup hierarchy → Company defaults.
/// Per ERPNext get_item_details.py (1850 lines, 56 functions).
/// </summary>
[Authorize]
public class ItemDetailsAppService : ApplicationService, IItemDetailsAppService
{
    private readonly ItemDetailsResolverService _resolver;
    private readonly IRepository<Bin, Guid> _binRepo;

    public ItemDetailsAppService(
        ItemDetailsResolverService resolver,
        IRepository<Bin, Guid> binRepo)
    {
        _resolver = resolver;
        _binRepo = binRepo;
    }

    /// <summary>
    /// Resolves item defaults for a transaction row.
    /// Per ERPNext: get_basic_details → 45 fields resolved from Item → ItemDefault → ItemGroup → Brand → Company defaults.
    /// Per PR #57515: item.check_permission() validates caller has read access to the specific item.
    /// </summary>
    public async Task<ItemDetailsDto> GetItemDetailsAsync(GetItemDetailsInput input)
    {
        // Per PR #57515: verify item exists and user has access (company restriction check)
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var item = await itemRepo.FindAsync(input.ItemId);
        if (item == null)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ItemInactive)
                .WithData("itemCode", input.ItemId.ToString())
                .WithData("itemName", "Unknown");
        }

        // Company restriction check: if item has RestrictToCompanies and companyId is provided,
        // verify the item is allowed for this company
        if (item.RestrictToCompanies && input.CompanyId.HasValue)
        {
            var restrictionRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.CompanyRestrictionEntry, Guid>>();
            var query = await restrictionRepo.GetQueryableAsync();
            var isAllowed = query.Any(r =>
                r.ParentType == "Item" &&
                r.ParentId == input.ItemId &&
                r.CompanyId == input.CompanyId.Value);
            if (!isAllowed)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyRestrictionBlocked)
                    .WithData("masterName", item.ItemName ?? item.ItemCode);
            }
        }

        var txType = input.TransactionType == "Buying"
            ? TransactionType.Buying
            : TransactionType.Selling;

        // Per ERPNext commits ad16ee4b4b, b8c9594a17, 09fd286163: for Selling transactions
        // targeting a Lead or Prospect, resolve the Customer converted from it (never pick another party's BO).
        var boRateService = LazyServiceProvider.LazyGetService<Sales.DomainServices.BlanketOrderRateService>();
        var resolvedCustomerId = txType == TransactionType.Selling
            ? (boRateService != null
                ? await boRateService.ResolveCustomerIdAsync(input.CustomerId, input.LeadId, input.ProspectId, input.CompanyId)
                : input.CustomerId)
            : null;

        // Per ERPNext (PR #58926 / commit fd492100b0): ignore disabled price lists and party defaults
        var priceListRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PriceList, Guid>>();
        var effectivePriceListId = input.PriceListId;
        if (effectivePriceListId.HasValue)
        {
            var pl = await priceListRepo.FindAsync(effectivePriceListId.Value);
            if (pl != null && !pl.IsActive)
            {
                effectivePriceListId = null;
            }
        }

        if (!effectivePriceListId.HasValue)
        {
            if (txType == TransactionType.Selling && resolvedCustomerId.HasValue)
            {
                var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Customer, Guid>>();
                var customer = await customerRepo.FindAsync(resolvedCustomerId.Value);
                if (customer?.DefaultPriceListId.HasValue == true)
                {
                    var pl = await priceListRepo.FindAsync(customer.DefaultPriceListId.Value);
                    if (pl != null && pl.IsActive)
                    {
                        effectivePriceListId = pl.Id;
                    }
                }
            }
            else if (txType == TransactionType.Buying && input.SupplierId.HasValue)
            {
                var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.Supplier, Guid>>();
                var supplier = await supplierRepo.FindAsync(input.SupplierId.Value);
                if (supplier?.DefaultPriceListId.HasValue == true)
                {
                    var pl = await priceListRepo.FindAsync(supplier.DefaultPriceListId.Value);
                    if (pl != null && pl.IsActive)
                    {
                        effectivePriceListId = pl.Id;
                    }
                }
            }

            // Fallback to default buying or selling price list if still unset (ERPNext PR #48445 / commit 27c73cf9e9)
            if (!effectivePriceListId.HasValue)
            {
                var priceListQuery = await priceListRepo.GetQueryableAsync();
                effectivePriceListId = txType == TransactionType.Buying
                    ? priceListQuery.Where(p => p.IsBuying && p.IsDefault && p.IsActive).Select(p => (Guid?)p.Id).FirstOrDefault()
                    : priceListQuery.Where(p => p.IsSelling && p.IsDefault && p.IsActive).Select(p => (Guid?)p.Id).FirstOrDefault();
            }
        }

        Guid? fromWarehouseCompanyId = null;
        if (input.FromWarehouseId.HasValue)
        {
            var whRepo = LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var fromWh = await whRepo.FindAsync(input.FromWarehouseId.Value);
                fromWarehouseCompanyId = fromWh?.CompanyId;
            }
        }

        var permittedCompanyIds = input.IsMaterialRequest && input.IsMaterialTransfer && input.CompanyId.HasValue
            ? new System.Collections.Generic.HashSet<Guid> { input.CompanyId.Value }
            : null;

        var context = new ItemResolutionContext
        {
            ItemId = input.ItemId,
            CompanyId = input.CompanyId,
            TransactionType = txType,
            WarehouseOverride = input.WarehouseId,
            PartyId = txType == TransactionType.Buying ? input.SupplierId : resolvedCustomerId,
            PriceListId = effectivePriceListId,
            TransactionDate = input.TransactionDate,
            IsMaterialRequest = input.IsMaterialRequest,
            IsMaterialTransfer = input.IsMaterialTransfer,
            FromWarehouseId = input.FromWarehouseId,
            FromWarehouseCompanyId = fromWarehouseCompanyId,
            PermittedCompanyIds = permittedCompanyIds,
        };

        var resolved = await _resolver.ResolveAsync(context);

        var result = new ItemDetailsDto
        {
            ItemId = resolved.ItemId,
            ItemCode = resolved.ItemCode,
            ItemName = resolved.ItemName,
            Description = resolved.Description,
            Uom = resolved.Uom,
            StockUom = resolved.StockUom,
            ConversionFactor = resolved.ConversionFactor,
            IsStockItem = resolved.IsStockItem,
            HasBatchNo = resolved.HasBatchNo,
            HasSerialNo = resolved.HasSerialNo,
            ItemGroup = resolved.ItemGroup,
            Rate = resolved.Rate,
            WarehouseId = resolved.WarehouseId,
            IncomeAccountId = resolved.IncomeAccountId,
            ExpenseAccountId = resolved.ExpenseAccountId,
            ActualQty = resolved.ActualQty,
            ProjectedQty = resolved.ProjectedQty,
            ReservedQty = resolved.ReservedQty,
            AvailableQty = resolved.AvailableQty,
            CompanyTotalStock = resolved.CompanyTotalStock,
            LastPurchaseRate = resolved.LastPurchaseRate,
            MinOrderQty = resolved.MinOrderQty,
            DefaultSupplierId = resolved.DefaultSupplierId,
            DefaultDiscountPercentage = resolved.DefaultDiscountPercentage,
        };

        // Resolve valuation rate from Bin for margin display (per ERPNext: shows cost to enable GP visibility)
        if (resolved.IsStockItem)
        {
            try
            {
                Guid whId;
                if (context.IsMaterialRequest && context.IsMaterialTransfer)
                {
                    whId = context.FromWarehouseId.HasValue &&
                           BatchWarehousePermissionValidator.IsWarehouseWithinUserPermissions(
                               context.FromWarehouseId.Value,
                               context.FromWarehouseCompanyId,
                               context.PermittedWarehouseIds,
                               context.PermittedCompanyIds)
                        ? context.FromWarehouseId.Value
                        : Guid.Empty;
                }
                else
                {
                    whId = resolved.WarehouseId ?? input.WarehouseId ?? Guid.Empty;
                }
                if (whId != Guid.Empty)
                {
                    var binQuery = await _binRepo.GetQueryableAsync();
                    var bin = binQuery.FirstOrDefault(b =>
                        b.ItemId == input.ItemId && b.WarehouseId == whId && b.ActualQty > 0);
                    if (bin != null)
                        result.ValuationRate = bin.ValuationRate;
                }
            }
            catch { /* Non-blocking: valuation rate is advisory for margin display */ }
        }

        // Blanket Order rate resolution per ERPNext update_party_blanket_order
        var boPartyId = txType == TransactionType.Selling ? resolvedCustomerId : input.SupplierId;
        if (input.CompanyId.HasValue && boPartyId.HasValue && boPartyId.Value != Guid.Empty)
        {
            try
            {
                boRateService ??= LazyServiceProvider!
                    .LazyGetRequiredService<Sales.DomainServices.BlanketOrderRateService>();
                var orderType = txType == TransactionType.Selling ? "Selling" : "Buying";
                var txDate = input.TransactionDate ?? MalaysiaTime.Now;

                var boResult = await boRateService.GetRateAsync(
                    input.CompanyId.Value,
                    boPartyId.Value,
                    input.ItemId,
                    orderType,
                    txDate,
                    targetCurrency: input.CurrencyCode,
                    targetExchangeRate: input.ExchangeRate ?? 1m);

                if (boResult != null)
                {
                    result.BlanketOrderId = boResult.BlanketOrderId;
                    result.BlanketOrderNumber = boResult.BlanketOrderNumber;
                    result.BlanketOrderRate = boResult.Rate;
                    result.BlanketOrderRemainingQty = boResult.RemainingQty;
                    // BO rate takes precedence over standard rate
                    if (boResult.Rate > 0)
                        result.Rate = boResult.Rate;
                }
            }
            catch { /* Non-blocking: BO resolution failure doesn't prevent item selection */ }
        }

        return result;
    }
}

