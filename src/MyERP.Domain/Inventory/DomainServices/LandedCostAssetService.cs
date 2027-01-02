using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>Landed cost on fixed assets: they never enter stock, so the charge goes to the linked asset.</summary>
public class LandedCostAssetService : DomainService
{
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Asset, Guid> _assetRepository;
    private readonly IRepository<AssetCategory, Guid> _categoryRepository;
    private readonly IRepository<PurchaseReceipt, Guid> _receiptRepository;
    private readonly IRepository<PurchaseReceiptItem, Guid> _receiptItemRepository;
    private readonly IRepository<PurchaseInvoice, Guid> _invoiceRepository;
    private readonly IRepository<PurchaseInvoiceItem, Guid> _invoiceItemRepository;

    public LandedCostAssetService(
        IRepository<Item, Guid> itemRepository,
        IRepository<Asset, Guid> assetRepository,
        IRepository<AssetCategory, Guid> categoryRepository,
        IRepository<PurchaseReceipt, Guid> receiptRepository,
        IRepository<PurchaseReceiptItem, Guid> receiptItemRepository,
        IRepository<PurchaseInvoice, Guid> invoiceRepository,
        IRepository<PurchaseInvoiceItem, Guid> invoiceItemRepository)
    {
        _itemRepository = itemRepository;
        _assetRepository = assetRepository;
        _categoryRepository = categoryRepository;
        _receiptRepository = receiptRepository;
        _receiptItemRepository = receiptItemRepository;
        _invoiceRepository = invoiceRepository;
        _invoiceItemRepository = invoiceItemRepository;
    }

    public async Task<HashSet<Guid>> GetFixedAssetItemIdsAsync(LandedCostVoucher lcv)
    {
        var itemIds = lcv.Items.Select(i => i.ItemId).Distinct().ToList();
        return (await _itemRepository.GetListAsync(i => itemIds.Contains(i.Id) && i.ItemType == ItemType.FixedAsset))
            .Select(i => i.Id).ToHashSet();
    }

    /// <summary>
    /// Validates linked Asset quantity and status for fixed-asset items on a Landed Cost Voucher
    /// per ERPNext landed_cost_voucher.py: validate_asset_qty_and_status.
    /// </summary>
    public async Task ValidateAsync(LandedCostVoucher lcv)
    {
        var fixedAssetItemIds = await GetFixedAssetItemIdsAsync(lcv);
        if (fixedAssetItemIds.Count == 0)
            return;

        var assetQuery = await _assetRepository.GetQueryableAsync();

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
    public async Task UpdateDraftAssetsAsync(LandedCostVoucher lcv)
    {
        var fixedAssetItemIds = await GetFixedAssetItemIdsAsync(lcv);
        if (fixedAssetItemIds.Count == 0)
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
                var pr = await _receiptRepository.FindAsync(lcvItem.ReceiptId, includeDetails: true);
                if (pr == null) continue;
                var prItems = (await _receiptItemRepository.GetQueryableAsync())
                    .Where(pri => pri.PurchaseReceiptId == pr.Id && pri.ItemId == lcvItem.ItemId)
                    .ToList();

                foreach (var pri in prItems)
                {
                    if (pri.Quantity <= 0m) continue;
                    var baseAmount = Math.Round(pri.Quantity * pri.UnitPrice * pr.ExchangeRate, 2, MidpointRounding.AwayFromZero);
                    rowRates.Add((pri.Id, (baseAmount + pri.LandedCostVoucherAmount) / pri.Quantity));
                }
            }
            else
            {
                var pi = await _invoiceRepository.FindAsync(lcvItem.ReceiptId, includeDetails: true);
                if (pi == null) continue;
                var allPiItems = (await _invoiceItemRepository.GetQueryableAsync())
                    .Where(pii => pii.PurchaseInvoiceId == pi.Id)
                    .ToList();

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

            var withDetails = await _assetRepository.WithDetailsAsync(a => a.DepreciationDetails);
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
                var plainQuery = await _assetRepository.GetQueryableAsync();
                draftAssets = plainQuery
                    .Where(a => a.CompanyId == lcv.CompanyId
                        && a.ItemId == lcvItem.ItemId
                        && (a.Status == AssetStatus.Draft || a.Status == AssetStatus.WorkInProgress)
                        && (isPurchaseInvoice
                            ? a.PurchaseInvoiceId == lcvItem.ReceiptId
                            : a.PurchaseReceiptId == lcvItem.ReceiptId))
                    .ToList();
            }

            // Per ERPNext PR #71734: allocate each purchase row's landed-cost-inclusive amount across
            // all its draft assets via running-total rounding so their sum equals the row total exactly.
            var assetsByRow = draftAssets
                .GroupBy(asset =>
                {
                    var linkedRowId = isPurchaseInvoice ? asset.PurchaseInvoiceItemId : asset.PurchaseReceiptItemId;
                    var matchedRow = linkedRowId.HasValue
                        ? rowRates.FirstOrDefault(r => r.RowId == linkedRowId.Value)
                        : rowRates[0];
                    return matchedRow.RowId == Guid.Empty ? rowRates[0] : matchedRow;
                });

            foreach (var rowGroup in assetsByRow)
            {
                var orderedAssets = rowGroup
                    .OrderBy(a => a.CreationTime)
                    .ThenBy(a => a.Id)
                    .ToList();
                var allocatedAmounts = MyERP.Assets.DomainServices.AssetLifecycleManager.AllocateAssetPurchaseAmounts(
                    rowGroup.Key.UnitValuation,
                    orderedAssets.Select(a => (decimal)a.AssetQuantity).ToList());

                for (var i = 0; i < orderedAssets.Count; i++)
                {
                    var asset = orderedAssets[i];
                    var newAmount = allocatedAmounts[i];
                    asset.PurchaseAmount = newAmount;
                    asset.ValueAfterDepreciation = Math.Max(0m, newAmount - asset.OpeningAccumulatedDepreciation);
                    foreach (var detail in asset.DepreciationDetails)
                    {
                        detail.NetPurchaseAmount = newAmount;
                        detail.ValueAfterDepreciation = Math.Max(0m, newAmount - detail.OpeningAccumulatedDepreciation);
                    }

                    await _assetRepository.UpdateAsync(asset);
                }
            }
        }
    }

    /// <summary>Capital work in progress or fixed asset account of the linked asset's category.</summary>
    public async Task<Guid?> ResolveDebitAccountAsync(
        Guid companyId, LandedCostItem item, Guid? fallbackAccountId)
    {
        var isPurchaseInvoice = string.Equals(item.ReceiptType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase);
        var assetQuery = await _assetRepository.GetQueryableAsync();
        var linkedAsset = assetQuery.FirstOrDefault(a =>
            a.CompanyId == companyId
            && a.ItemId == item.ItemId
            && a.Status != AssetStatus.Cancelled
            && (isPurchaseInvoice ? a.PurchaseInvoiceId == item.ReceiptId : a.PurchaseReceiptId == item.ReceiptId));

        if (linkedAsset?.AssetCategoryId is Guid categoryId)
        {
            var catWithDetails = await _categoryRepository.WithDetailsAsync(c => c.Accounts);
            var category = catWithDetails.FirstOrDefault(c => c.Id == categoryId)
                ?? await _categoryRepository.FindAsync(categoryId);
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

        return fallbackAccountId;
    }
}
