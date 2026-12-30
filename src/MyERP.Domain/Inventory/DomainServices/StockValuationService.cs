using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Inventory.Entities;
using MyERP.Settings;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Settings;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Calculates stock valuation rates using the item's configured method (FIFO, LIFO, Moving Average).
/// Dispatches to the appropriate algorithm based on Item.ValuationMethod.
///
/// ERPNext equivalent: stock/valuation.py + stock_ledger.py
/// </summary>
public class StockValuationService : DomainService
{
    private readonly IRepository<StockLedgerEntry, Guid> _ledgerRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly ISettingProvider _settingProvider;
    private readonly IRepository<Batch, Guid>? _batchRepository;
    private readonly IRepository<SerialAndBatchBundle, Guid>? _bundleRepository;
    private readonly IRepository<SerialNo, Guid>? _serialNoRepository;

    public StockValuationService(
        IRepository<StockLedgerEntry, Guid> ledgerRepository,
        IRepository<Item, Guid> itemRepository,
        ISettingProvider settingProvider)
        : this(ledgerRepository, itemRepository, settingProvider, null, null, null)
    {
    }

    public StockValuationService(
        IRepository<StockLedgerEntry, Guid> ledgerRepository,
        IRepository<Item, Guid> itemRepository,
        ISettingProvider settingProvider,
        IRepository<Batch, Guid>? batchRepository = null,
        IRepository<SerialAndBatchBundle, Guid>? bundleRepository = null,
        IRepository<SerialNo, Guid>? serialNoRepository = null)
    {
        _ledgerRepository = ledgerRepository;
        _itemRepository = itemRepository;
        _settingProvider = settingProvider;
        _batchRepository = batchRepository;
        _bundleRepository = bundleRepository;
        _serialNoRepository = serialNoRepository;
    }

    /// <summary>
    /// Creates a stock ledger entry with proper valuation rate calculated based on item's valuation method.
    /// Validates negative stock constraint before allowing stock-out.
    /// </summary>
    public async Task<StockLedgerEntry> CreateLedgerEntryAsync(
        Guid companyId,
        Guid itemId,
        Guid warehouseId,
        DateTime postingDate,
        decimal quantityChange,
        decimal incomingRate,
        string? voucherType = null,
        Guid? voucherId = null,
        Guid? tenantId = null,
        Guid? batchId = null,
        bool? isAdjustmentEntry = null,
        Guid? serialAndBatchBundleId = null,
        Guid? projectId = null,
        Guid? voucherDetailNo = null,
        Guid? dependantSleVoucherDetailNo = null,
        bool allowZeroValuationRate = false)
    {
        var item = await _itemRepository.GetAsync(itemId);
        var previousSle = await GetPreviousSleAsync(itemId, warehouseId, postingDate);

        var isLandedCostAdjustment = voucherType == "LandedCostVoucher" && quantityChange == 0m;
        var isAdjustment = isAdjustmentEntry ?? ((voucherType == "StockReconciliation" || voucherType == "LandedCostVoucher") && quantityChange == 0);

        decimal valuationRate;
        decimal newBalanceQty;
        decimal newBalanceValue;
        string? stockQueue = null;

        if (isLandedCostAdjustment)
        {
            // Pure value adjustment (positive on LCV submit, negative on LCV cancel) without moving qty.
            // IncomingRate carries the value delta so future backdated reposts replay the exact adjustment.
            var valueDelta = incomingRate;
            var prevQty = previousSle?.BalanceQuantity ?? 0m;
            var prevValue = previousSle?.BalanceValue ?? 0m;
            newBalanceQty = prevQty;

            if (item.ValuationMethod == ValuationMethod.FIFO || item.ValuationMethod == ValuationMethod.LIFO)
            {
                var queue = FifoValuation.Deserialize(previousSle?.StockQueue, item.ValuationMethod == ValuationMethod.LIFO);
                if (prevQty > 0m)
                {
                    queue.AdjustValue(valueDelta);
                    newBalanceValue = Math.Max(0m, Math.Round(queue.TotalValue, 2, MidpointRounding.AwayFromZero));
                    valuationRate = Math.Round(newBalanceValue / prevQty, 4, MidpointRounding.AwayFromZero);
                }
                else
                {
                    newBalanceValue = 0m;
                    valuationRate = previousSle?.ValuationRate ?? 0m;
                }
                stockQueue = queue.Serialize();
            }
            else if (item.ValuationMethod == ValuationMethod.StandardCost)
            {
                valuationRate = item.StandardBuyingPrice ?? previousSle?.ValuationRate ?? 0m;
                newBalanceValue = prevQty > 0m ? Math.Max(0m, Math.Round(prevQty * valuationRate, 2, MidpointRounding.AwayFromZero)) : 0m;
            }
            else
            {
                if (prevQty > 0m)
                {
                    newBalanceValue = Math.Max(0m, Math.Round(prevValue + valueDelta, 2, MidpointRounding.AwayFromZero));
                    valuationRate = Math.Round(newBalanceValue / prevQty, 4, MidpointRounding.AwayFromZero);
                }
                else
                {
                    newBalanceValue = 0m;
                    valuationRate = previousSle?.ValuationRate ?? 0m;
                }
            }
        }
        else if (voucherType == "StockReconciliation")
        {
            if (isAdjustment)
            {
                // Per ERPNext PR #59269: adjustment entries (rate revaluation / write-off)
                // must preserve existing stock queue / balance qty rather than resetting to 0.
                var prevQty = previousSle?.BalanceQuantity ?? 0;
                if (prevQty > 0)
                {
                    var allowExplicitZero = allowZeroValuationRate && incomingRate == 0m;
                    valuationRate = (incomingRate > 0 || allowExplicitZero) ? incomingRate : (previousSle?.ValuationRate ?? 0);
                    newBalanceQty = prevQty;
                    newBalanceValue = Math.Max(0, newBalanceQty * valuationRate);
                    if (item.ValuationMethod == ValuationMethod.FIFO || item.ValuationMethod == ValuationMethod.LIFO)
                    {
                        var queue = FifoValuation.Deserialize(previousSle?.StockQueue, item.ValuationMethod == ValuationMethod.LIFO);
                        if (incomingRate > 0 || allowExplicitZero)
                        {
                            queue.RestateRate(incomingRate);
                        }
                        stockQueue = queue.Serialize();
                        newBalanceValue = queue.TotalValue;
                        valuationRate = queue.ValuationRate;
                    }
                }
                else
                {
                    // Stranded value write-off at zero balance qty
                    valuationRate = previousSle?.ValuationRate ?? 0;
                    newBalanceQty = 0;
                    newBalanceValue = 0;
                    if (item.ValuationMethod == ValuationMethod.FIFO || item.ValuationMethod == ValuationMethod.LIFO)
                    {
                        stockQueue = new FifoValuation(isLifo: item.ValuationMethod == ValuationMethod.LIFO).Serialize();
                    }
                }
            }
            else
            {
                // Per ERPNext stock_ledger.py lines 1016-1024 / PR #58800:
                // Stock Reconciliation directly sets valuation rate and resets balance / queue.
                // An explicit zero rate is a valid revaluation (not fallback to existing rate).
                valuationRate = incomingRate;
                newBalanceQty = (previousSle?.BalanceQuantity ?? 0) + quantityChange;
                newBalanceValue = Math.Max(0, newBalanceQty * valuationRate);
                if (item.ValuationMethod == ValuationMethod.FIFO || item.ValuationMethod == ValuationMethod.LIFO)
                {
                    var queue = new FifoValuation(isLifo: item.ValuationMethod == ValuationMethod.LIFO);
                    if (newBalanceQty > 0)
                    {
                        queue.AddStock(newBalanceQty, valuationRate);
                    }
                    stockQueue = queue.Serialize();
                }
            }
        }
        else
        {
            switch (item.ValuationMethod)
            {
                case ValuationMethod.FIFO:
                case ValuationMethod.LIFO:
                    (valuationRate, newBalanceQty, newBalanceValue, stockQueue) =
                        CalculateFifoLifo(previousSle, quantityChange, incomingRate, item.ValuationMethod == ValuationMethod.LIFO);
                    break;

                case ValuationMethod.StandardCost:
                    (valuationRate, newBalanceQty, newBalanceValue) =
                        CalculateStandardCost(previousSle, quantityChange, item.StandardBuyingPrice ?? 0);
                    break;

                case ValuationMethod.WeightedAverage:
                default:
                    (valuationRate, newBalanceQty, newBalanceValue) =
                        CalculateMovingAverage(previousSle, quantityChange, incomingRate);
                    break;
            }
        }

        // Per ERPNext stock_ledger.py get_valuation_rate & commits bc7701bad1, 838c54142c:
        // When stock-out is against a bundle or batch with batchwise valuation, use the specific valuation rate
        // EXCEPT for Standard Cost items, which always use their fixed standard rate.
        if (quantityChange < 0 && incomingRate <= 0 && item.ValuationMethod != ValuationMethod.StandardCost)
        {
            if (serialAndBatchBundleId.HasValue)
            {
                var bundleRate = await GetValuationRateAsync(
                    itemId, warehouseId,
                    serialAndBatchBundleId: serialAndBatchBundleId.Value,
                    asOfDate: postingDate,
                    excludeVoucherId: voucherId);
                if (bundleRate > 0)
                {
                    valuationRate = bundleRate;
                    if (item.ValuationMethod == ValuationMethod.WeightedAverage)
                    {
                        newBalanceQty = (previousSle?.BalanceQuantity ?? 0) + quantityChange;
                        newBalanceValue = Math.Max(0, newBalanceQty * valuationRate);
                    }
                }
            }
            else if (batchId.HasValue)
            {
                var batchRate = await GetValuationRateAsync(itemId, warehouseId, batchId, asOfDate: postingDate, excludeVoucherId: voucherId);
                if (batchRate > 0)
                {
                    valuationRate = batchRate;
                    if (item.ValuationMethod == ValuationMethod.WeightedAverage)
                    {
                        newBalanceQty = (previousSle?.BalanceQuantity ?? 0) + quantityChange;
                        newBalanceValue = Math.Max(0, newBalanceQty * valuationRate);
                    }
                }
            }
        }

        // Negative stock validation (ERPNext PR #71555): block any stock-out whose precision-rounded
        // balance falls below zero (no 0.0001 tolerance that lets a 1-unit shortfall slip through),
        // unless the item explicitly allows negative stock or the global Stock Settings toggle does.
        if (quantityChange < 0 && IsNegativeWithPrecision(newBalanceQty)
            && !item.AllowNegativeStock
            && !await _settingProvider.IsTrueAsync(MyERPSettings.Stock.AllowNegativeStock))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                .WithData("itemId", itemId)
                .WithData("warehouseId", warehouseId)
                .WithData("requested", Math.Abs(quantityChange))
                .WithData("available", previousSle?.BalanceQuantity ?? 0);
        }

        // ERPNext PR #58899: clear stock value for zero-quantity balances
        if (Math.Round(newBalanceQty, 4) == 0m)
        {
            newBalanceQty = 0m;
            newBalanceValue = 0m;
        }

        var stockValueDiff = Math.Round(newBalanceValue - (previousSle?.BalanceValue ?? 0), 2);
        var entry = new StockLedgerEntry(
            GuidGenerator.Create(),
            companyId,
            itemId,
            warehouseId,
            postingDate,
            quantityChange,
            Math.Round(valuationRate, 4),
            Math.Round(newBalanceQty, 4),
            Math.Round(newBalanceValue, 2),
            tenantId)
        {
            VoucherType = voucherType,
            VoucherId = voucherId,
            VoucherDetailNo = voucherDetailNo,
            DependantSleVoucherDetailNo = dependantSleVoucherDetailNo,
            StockQueue = stockQueue,
            BatchId = batchId,
            SerialAndBatchBundleId = serialAndBatchBundleId,
            ProjectId = projectId,
            IsAdjustmentEntry = isAdjustment,
            ViaLandedCostVoucher = isLandedCostAdjustment,
            StockValue = isLandedCostAdjustment ? stockValueDiff : quantityChange * Math.Round(valuationRate, 4),
            StockValueDifference = stockValueDiff,
            IncomingRate = quantityChange > 0 || isLandedCostAdjustment ? incomingRate : 0m,
            OutgoingRate = quantityChange < 0 ? valuationRate : 0m,
        };

        // Saved at once: the previous-entry lookup and the revaluation below read the database, so an
        // unsaved row would be invisible to the next row of the same item and warehouse.
        await _ledgerRepository.InsertAsync(entry, autoSave: true);

        // Backdated entry detection: if there are future entries, revalue them
        // This ensures all downstream valuations are recalculated (mandatory per ERPNext rules)
        var query = await _ledgerRepository.GetQueryableAsync();
        var hasFutureEntries = query.Any(e =>
            e.ItemId == itemId && e.WarehouseId == warehouseId
            && e.PostingDate > postingDate && e.Id != entry.Id);

        if (hasFutureEntries)
        {
            await RevaluateFromDateAsync(itemId, warehouseId, postingDate);
        }

        return entry;
    }

    /// <summary>
    /// Gets the current stock balance for an item in a specific warehouse.
    /// </summary>
    public async Task<StockBalance> GetCurrentBalanceAsync(Guid itemId, Guid warehouseId)
    {
        var query = await _ledgerRepository.GetQueryableAsync();
        var lastEntry = query
            .Where(e => e.ItemId == itemId && e.WarehouseId == warehouseId && !e.IsCancelled)
            .OrderByDescending(e => e.PostingDate)
            .ThenByDescending(e => e.CreationTime)
            .FirstOrDefault();

        if (lastEntry == null)
            return new StockBalance(0, 0);

        return new StockBalance(lastEntry.BalanceQuantity, lastEntry.BalanceValue);
    }

    /// <summary>
    /// Gets the valuation rate for an item in a warehouse, optionally for a specific batch or serial/batch bundle.
    /// Per ERPNext stock_ledger.py get_valuation_rate:
    /// 1. If batch specified and uses batchwise valuation: computes batch moving average rate = sum(StockValueDifference) / sum(QuantityChange).
    /// 2. If serial_and_batch_bundle specified: computes incoming rate per unit using bundle.TotalQty (PR #58994 / commit 825d24f406).
    ///    Calculates weighted rate across bundle entries divided by total qty (not hardcoded to 1 unit).
    /// 3. Fallback: last non-cancelled SLE valuation rate for (item, warehouse).
    /// </summary>
    public async Task<decimal> GetValuationRateAsync(
        Guid itemId,
        Guid warehouseId,
        Guid? batchId = null,
        Guid? serialAndBatchBundleId = null,
        DateTime? asOfDate = null,
        Guid? excludeVoucherId = null,
        DateTime? postingDateTime = null,
        DateTime? creationTime = null)
    {
        // 0. Standard Cost valuation always takes priority over serial/batch/SLE rates
        // Per ERPNext commits fe05246e80, bc7701bad1, 838c54142c
        var item = await _itemRepository.FindAsync(itemId);
        if (item?.ValuationMethod == ValuationMethod.StandardCost)
        {
            return item.StandardBuyingPrice ?? 0m;
        }

        // 1. Batch-wise valuation
        if (batchId.HasValue)
        {
            var batchRepo = _batchRepository ?? LazyServiceProvider.LazyGetService<IRepository<Batch, Guid>>();
            if (batchRepo != null)
            {
                var batch = await batchRepo.FindAsync(batchId.Value);
                if (batch != null && batch.UseBatchwiseValuation)
                {
                    var queryable = await _ledgerRepository.GetQueryableAsync();
                    var batchEntries = queryable
                        .Where(s => s.ItemId == itemId
                            && s.WarehouseId == warehouseId
                            && s.BatchId == batchId.Value
                            && !s.IsCancelled);

                    if (postingDateTime.HasValue)
                    {
                        if (creationTime.HasValue)
                            batchEntries = batchEntries.Where(s => s.PostingDateTime < postingDateTime.Value || (s.PostingDateTime == postingDateTime.Value && s.CreationTime < creationTime.Value));
                        else
                            batchEntries = batchEntries.Where(s => s.PostingDateTime <= postingDateTime.Value);
                    }
                    else if (asOfDate.HasValue)
                    {
                        var asOfExclusive = asOfDate.Value.Date.AddDays(1);
                        batchEntries = batchEntries.Where(s => s.PostingDate < asOfExclusive);
                    }

                    if (excludeVoucherId.HasValue)
                        batchEntries = batchEntries.Where(s => s.VoucherId != excludeVoucherId.Value);

                    var list = batchEntries.ToList();
                    var totalQty = list.Sum(s => s.QuantityChange);
                    if (totalQty > 0)
                    {
                        var totalVal = list.Sum(s => s.StockValueDifference != 0 ? s.StockValueDifference : s.StockValue);
                        // Per ERPNext PR #59291: only return batch average rate if both balance qty and value > 0;
                        // otherwise drained/negative batch pools fall back to warehouse pooled rate.
                        if (totalVal > 0)
                        {
                            return Math.Round(totalVal / totalQty, 4);
                        }
                    }
                }
            }
        }

        // 2. Serial and Batch Bundle (PR #58994: rate per unit with actual_qty = -abs(bundle.total_qty))
        if (serialAndBatchBundleId.HasValue)
        {
            var bundleRepo = _bundleRepository ?? LazyServiceProvider.LazyGetService<IRepository<SerialAndBatchBundle, Guid>>();
            if (bundleRepo != null)
            {
                var bundle = await bundleRepo.FindAsync(serialAndBatchBundleId.Value);
                if (bundle != null && bundle.Entries.Any())
                {
                    var totalQty = Math.Abs(bundle.TotalQty);
                    if (totalQty > 0)
                    {
                        var serialNosNeedingRate = bundle.Entries
                            .Where(e => e.IncomingRate == 0 && !string.IsNullOrWhiteSpace(e.SerialNo))
                            .Select(e => e.SerialNo!)
                            .Distinct()
                            .ToList();

                        Dictionary<string, decimal> serialRates = new(StringComparer.OrdinalIgnoreCase);
                        if (serialNosNeedingRate.Count > 0)
                        {
                            serialRates = await GetSerialNoWiseIncomingRateAsync(
                                itemId, warehouseId, serialNosNeedingRate,
                                asOfDate: asOfDate ?? bundle.PostingDate,
                                excludeVoucherId: excludeVoucherId ?? (bundle.VoucherId != Guid.Empty ? bundle.VoucherId : null),
                                postingDateTime: postingDateTime,
                                creationTime: creationTime);
                        }

                        decimal totalAmount = 0m;
                        foreach (var entry in bundle.Entries)
                        {
                            decimal entryRate = entry.IncomingRate;
                            if (entryRate == 0 && entry.BatchId.HasValue)
                            {
                                entryRate = await GetValuationRateAsync(
                                    itemId, warehouseId, entry.BatchId.Value,
                                    asOfDate: asOfDate ?? bundle.PostingDate,
                                    excludeVoucherId: excludeVoucherId);
                            }
                            else if (entryRate == 0 && !string.IsNullOrWhiteSpace(entry.SerialNo))
                            {
                                if (serialRates.TryGetValue(entry.SerialNo, out var sRate) && sRate > 0)
                                {
                                    entryRate = sRate;
                                }
                            }
                            totalAmount += entry.Qty * entryRate;
                        }
                        return Math.Round(Math.Abs(totalAmount / totalQty), 4);
                    }
                }
            }
        }

        // 3. Fallback: last non-cancelled SLE for (item, warehouse)
        var sleQ = await _ledgerRepository.GetQueryableAsync();
        var fallbackQuery = sleQ
            .Where(s => s.ItemId == itemId && s.WarehouseId == warehouseId && !s.IsCancelled);

        if (postingDateTime.HasValue)
        {
            if (creationTime.HasValue)
                fallbackQuery = fallbackQuery.Where(s => s.PostingDateTime < postingDateTime.Value || (s.PostingDateTime == postingDateTime.Value && s.CreationTime < creationTime.Value));
            else
                fallbackQuery = fallbackQuery.Where(s => s.PostingDateTime <= postingDateTime.Value);
        }
        else if (asOfDate.HasValue)
        {
            var asOfExclusive = asOfDate.Value.Date.AddDays(1);
            fallbackQuery = fallbackQuery.Where(s => s.PostingDate < asOfExclusive);
        }

        if (excludeVoucherId.HasValue)
            fallbackQuery = fallbackQuery.Where(s => s.VoucherId != excludeVoucherId.Value);

        var lastSle = fallbackQuery
            .OrderByDescending(s => s.PostingDateTime)
            .ThenByDescending(s => s.CreationTime)
            .FirstOrDefault();

        if (lastSle != null && lastSle.ValuationRate >= 0)
            return lastSle.ValuationRate;

        if (item?.StandardBuyingPrice is > 0m)
            return item.StandardBuyingPrice.Value;

        // Per ERPNext PR #67377 (commit 6228e47a34): convert buying ItemPrice fallback to stock UOM.
        var buyingPriceFallback = await GetBuyingPricePerStockUomAsync(itemId, item);
        if (buyingPriceFallback > 0m)
            return buyingPriceFallback;

        return 0m;
    }

    /// <summary>
    /// Converts a buying ItemPrice rate from its price UOM to the item's stock UOM
    /// per ERPNext PR #67377 (commit 6228e47a34, <c>get_buying_price_per_stock_uom</c>).
    /// </summary>
    public static decimal ConvertBuyingPriceToStockUom(decimal priceListRate, decimal conversionFactor)
    {
        if (priceListRate <= 0m) return 0m;
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        return priceListRate / factor;
    }

    private async Task<decimal> GetBuyingPricePerStockUomAsync(Guid itemId, Item? item)
    {
        if (LazyServiceProvider == null) return 0m;

        var itemPriceRepo = LazyServiceProvider.LazyGetService<IRepository<ItemPrice, Guid>>();
        var priceListRepo = LazyServiceProvider.LazyGetService<IRepository<PriceList, Guid>>();
        if (itemPriceRepo == null || priceListRepo == null) return 0m;

        var buyingPriceListIds = (await priceListRepo.GetQueryableAsync())
            .Where(pl => pl.IsBuying && pl.IsActive)
            .Select(pl => pl.Id)
            .ToHashSet();

        if (buyingPriceListIds.Count == 0) return 0m;

        var priceQuery = await itemPriceRepo.GetQueryableAsync();
        var buyingPrice = priceQuery
            .Where(p => p.ItemId == itemId && buyingPriceListIds.Contains(p.PriceListId) && p.PriceListRate > 0m)
            .OrderByDescending(p => p.CreationTime)
            .FirstOrDefault();

        if (buyingPrice == null) return 0m;

        decimal conversionFactor = 1m;
        var stockUom = item?.Uom;
        if (!string.IsNullOrWhiteSpace(buyingPrice.Uom)
            && !string.IsNullOrWhiteSpace(stockUom)
            && !string.Equals(buyingPrice.Uom, stockUom, StringComparison.OrdinalIgnoreCase))
        {
            var uomService = LazyServiceProvider.LazyGetService<UomConversionService>();
            if (uomService != null)
            {
                conversionFactor = await uomService.GetConversionFactorAsync(
                    itemId, buyingPrice.Uom, stockUom, item?.VariantOfId);
            }
        }

        return ConvertBuyingPriceToStockUom(buyingPrice.PriceListRate, conversionFactor);
    }

    /// <summary>
    /// Previews the outgoing valuation rate for a stock-out of <paramref name="qty"/> units
    /// at <paramref name="postingDate"/> without mutating the ledger.
    /// Per ERPNext stock/utils.py get_incoming_rate (negative qty) and commit 8adb2c3507:
    /// FIFO/LIFO consumes from the cost queue at the posting moment, so outgoing rate reflects
    /// the actual FIFO/LIFO layers that will be consumed rather than the latest incoming rate.
    /// </summary>
    public Task<decimal> GetOutgoingValuationRateAsync(
        Guid itemId,
        Guid warehouseId,
        decimal qty,
        DateTime? postingDate = null,
        Guid? batchId = null,
        Guid? serialAndBatchBundleId = null,
        Guid? excludeVoucherId = null)
    {
        return GetOutgoingValuationRateAsync(
            itemId, warehouseId, qty, postingDate, batchId, serialAndBatchBundleId, excludeVoucherId, useValuationRate: false);
    }

    /// <summary>
    /// Overload supporting <paramref name="useValuationRate"/> (ERPNext PR #71492: <c>_get_incoming_rate</c>):
    /// when true (external stand-alone return), values a FIFO/LIFO item at the warehouse's valuation rate
    /// rather than consuming from its queue.
    /// </summary>
    public async Task<decimal> GetOutgoingValuationRateAsync(
        Guid itemId,
        Guid warehouseId,
        decimal qty,
        DateTime? postingDate,
        Guid? batchId,
        Guid? serialAndBatchBundleId,
        Guid? excludeVoucherId,
        bool useValuationRate)
    {
        var item = await _itemRepository.FindAsync(itemId);
        if (item == null)
        {
            return 0m;
        }

        if (item.ValuationMethod == ValuationMethod.StandardCost)
        {
            return Math.Round(item.StandardBuyingPrice ?? 0m, 4);
        }

        var asOf = postingDate ?? MalaysiaTime.Now;

        if (serialAndBatchBundleId.HasValue || batchId.HasValue)
        {
            var specificRate = await GetValuationRateAsync(
                itemId,
                warehouseId,
                batchId: batchId,
                serialAndBatchBundleId: serialAndBatchBundleId,
                asOfDate: asOf,
                excludeVoucherId: excludeVoucherId,
                postingDateTime: postingDate);
            return Math.Round(specificRate, 4);
        }

        var previousSle = await GetPreviousSleAsync(itemId, warehouseId, asOf, excludeVoucherId: excludeVoucherId);
        var effectiveQty = Math.Abs(qty);

        if ((item.ValuationMethod == ValuationMethod.FIFO || item.ValuationMethod == ValuationMethod.LIFO) && !useValuationRate)
        {
            if (previousSle != null && !string.IsNullOrWhiteSpace(previousSle.StockQueue))
            {
                var queue = FifoValuation.Deserialize(previousSle.StockQueue, item.ValuationMethod == ValuationMethod.LIFO);
                if (queue.TotalQty > 0m)
                {
                    if (effectiveQty <= 0m)
                    {
                        return Math.Round(queue.ValuationRate, 4);
                    }

                    var consumed = queue.RemoveStock(effectiveQty);
                    return Math.Round(FifoValuation.GetOutgoingRate(consumed), 4);
                }
            }
        }

        if (previousSle != null)
        {
            if (previousSle.BalanceQuantity > 0m && previousSle.BalanceValue > 0m)
            {
                return Math.Round(previousSle.BalanceValue / previousSle.BalanceQuantity, 4);
            }

            if (previousSle.ValuationRate > 0m)
            {
                return Math.Round(previousSle.ValuationRate, 4);
            }
        }

        return Math.Round(item.StandardBuyingPrice ?? 0m, 4);
    }

    public const int SerialNoQueryBatchSize = 500;

    /// <summary>
    /// Gets the incoming valuation rate for a specific serial number in a warehouse.
    /// Per ERPNext PR #60771 (commit 8233482921):
    /// Returns the latest inward incoming rate for the serial number in this warehouse.
    /// </summary>
    public async Task<decimal> GetSerialNoIncomingRateAsync(
        Guid itemId,
        Guid warehouseId,
        string serialNo,
        DateTime? asOfDate = null,
        Guid? excludeVoucherId = null,
        DateTime? postingDateTime = null,
        DateTime? creationTime = null)
    {
        if (string.IsNullOrWhiteSpace(serialNo)) return 0m;
        var rates = await GetSerialNoWiseIncomingRateAsync(
            itemId, warehouseId, new[] { serialNo },
            asOfDate, excludeVoucherId, postingDateTime, creationTime);

        return rates.TryGetValue(serialNo, out var rate) ? rate : 0m;
    }

    /// <summary>
    /// Fetches serial number incoming rates with a single indexed query in batches of 500.
    /// Per ERPNext PR #60771 (commit 8233482921):
    /// Queries inward Serial and Batch Bundles for the given item and warehouse,
    /// ordered by posting date descending, creation time descending.
    /// Returns the latest inward incoming rate for each serial number.
    /// </summary>
    public async Task<Dictionary<string, decimal>> GetSerialNoWiseIncomingRateAsync(
        Guid itemId,
        Guid warehouseId,
        IEnumerable<string> serialNos,
        DateTime? asOfDate = null,
        Guid? excludeVoucherId = null,
        DateTime? postingDateTime = null,
        DateTime? creationTime = null)
    {
        var incomingRates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var serialList = serialNos.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
        if (serialList.Count == 0) return incomingRates;

        var bundleRepo = _bundleRepository ?? LazyServiceProvider.LazyGetService<IRepository<SerialAndBatchBundle, Guid>>();
        if (bundleRepo != null)
        {
            var bundleQuery = await bundleRepo.GetQueryableAsync();
            if (bundleQuery != null)
            {
                var inwardBundles = bundleQuery.Where(b =>
                    b.ItemId == itemId
                    && b.WarehouseId == warehouseId
                    && b.TypeOfTransaction == BundleTransactionType.Inward
                    && !b.IsCancelled
                    && b.Status == DocumentStatus.Submitted);

                if (excludeVoucherId.HasValue)
                {
                    inwardBundles = inwardBundles.Where(b => b.VoucherId != excludeVoucherId.Value);
                }

                if (postingDateTime.HasValue)
                {
                    if (creationTime.HasValue)
                    {
                        inwardBundles = inwardBundles.Where(b =>
                            b.PostingDate < postingDateTime.Value
                            || (b.PostingDate == postingDateTime.Value && b.CreationTime < creationTime.Value));
                    }
                    else
                    {
                        inwardBundles = inwardBundles.Where(b => b.PostingDate <= postingDateTime.Value);
                    }
                }
                else if (asOfDate.HasValue)
                {
                    var asOfExclusive = asOfDate.Value.Date.AddDays(1);
                    inwardBundles = inwardBundles.Where(b => b.PostingDate < asOfExclusive);
                }

                inwardBundles = inwardBundles
                    .OrderByDescending(b => b.PostingDate)
                    .ThenByDescending(b => b.CreationTime);

                // Batch processing matching ERPNext PR #60771
                for (int i = 0; i < serialList.Count; i += SerialNoQueryBatchSize)
                {
                    var batch = serialList.Skip(i).Take(SerialNoQueryBatchSize).ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var matchedBundles = inwardBundles
                        .Where(b => b.Entries.Any(e => e.SerialNo != null && batch.Contains(e.SerialNo) && e.Qty > 0))
                        .ToList();

                    foreach (var bundle in matchedBundles)
                    {
                        foreach (var entry in bundle.Entries)
                        {
                            if (!string.IsNullOrWhiteSpace(entry.SerialNo) && entry.Qty > 0 && batch.Contains(entry.SerialNo))
                            {
                                if (!incomingRates.ContainsKey(entry.SerialNo))
                                {
                                    incomingRates[entry.SerialNo] = entry.IncomingRate;
                                }
                            }
                        }
                    }
                }
            }
        }

        // Fallback to SerialNo.PurchaseRate for any serial numbers not found in inward bundles
        var missingSerials = serialList.Where(s => !incomingRates.ContainsKey(s)).ToList();
        if (missingSerials.Count > 0)
        {
            var serialRepo = _serialNoRepository ?? LazyServiceProvider.LazyGetService<IRepository<SerialNo, Guid>>();
            if (serialRepo != null)
            {
                var serialQuery = await serialRepo.GetQueryableAsync();
                if (serialQuery != null)
                {
                    var foundSerials = serialQuery
                        .Where(s => s.ItemId == itemId && missingSerials.Contains(s.SerialNumber))
                        .Select(s => new { s.SerialNumber, s.PurchaseRate })
                        .ToList();

                    foreach (var s in foundSerials)
                    {
                        if (s.PurchaseRate > 0 && !incomingRates.ContainsKey(s.SerialNumber))
                        {
                            incomingRates[s.SerialNumber] = s.PurchaseRate;
                        }
                    }
                }
            }
        }

        return incomingRates;
    }

    /// <summary>
    /// Recalculates valuation for all entries of an item in a warehouse from a given date.
    /// Used when backdated entries are inserted or rates need correction.
    /// </summary>
    public async Task RevaluateFromDateAsync(Guid itemId, Guid warehouseId, DateTime fromDate)
    {
        var item = await _itemRepository.GetAsync(itemId);
        var query = await _ledgerRepository.GetQueryableAsync();

        // Per ERPNext PR #58998 / commit 6cee9c330c: use stored PostingDateTime boundary so entries whose
        // stored timestamp diverges from posting_date are accurately included in the replay window.
        var entries = query
            .Where(e => e.ItemId == itemId && e.WarehouseId == warehouseId && (e.PostingDateTime >= fromDate || e.PostingDate >= fromDate) && !e.IsCancelled)
            .OrderBy(e => e.PostingDateTime)
            .ThenBy(e => e.CreationTime)
            .ToList();

        if (entries.Count == 0) return;

        // Get the SLE just before the revaluation start
        var priorEntry = query
            .Where(e => e.ItemId == itemId && e.WarehouseId == warehouseId && (e.PostingDateTime < fromDate && e.PostingDate < fromDate) && !e.IsCancelled)
            .OrderByDescending(e => e.PostingDateTime)
            .ThenByDescending(e => e.CreationTime)
            .FirstOrDefault();

        // Per ERPNext PR #62314 / commit 27303023b9:
        // Value a transfer's inward leg at what left the source warehouse on repost.
        // Update incoming_rate from the outward leg's stock_value_difference so target warehouse
        // maintains valuation equality with the source warehouse.
        var inwardTransferEntries = entries
            .Where(e => e.QuantityChange > 0 && (e.RecalculateRate || e.VoucherType == "StockEntry") && e.VoucherDetailNo.HasValue && e.VoucherId.HasValue)
            .ToList();

        if (inwardTransferEntries.Count > 0)
        {
            var voucherDetailIds = inwardTransferEntries.Select(e => e.VoucherDetailNo!.Value).Distinct().ToList();
            var voucherIds = inwardTransferEntries.Select(e => e.VoucherId!.Value).Distinct().ToList();

            var outwardSles = query
                .Where(e => e.ItemId == itemId
                         && e.QuantityChange < 0
                         && !e.IsCancelled
                         && e.VoucherDetailNo.HasValue
                         && voucherDetailIds.Contains(e.VoucherDetailNo.Value)
                         && e.VoucherId.HasValue
                         && voucherIds.Contains(e.VoucherId.Value))
                .ToList();

            var outwardValueByDetail = outwardSles
                .GroupBy(o => (o.VoucherId, o.VoucherDetailNo))
                .ToDictionary(
                    g => g.Key,
                    g => g.Sum(o => Math.Abs(o.StockValueDifference != 0 ? o.StockValueDifference : o.StockValue)));

            // A transfer row may carry its own share of the entry's additional costs, which the
            // target warehouse received on top of what left the source.
            var additionalCosts = await GetTransferAdditionalCostsAsync(outwardValueByDetail.Keys
                .Select(k => k.VoucherDetailNo!.Value).ToList());

            foreach (var inward in inwardTransferEntries)
            {
                if (outwardValueByDetail.TryGetValue((inward.VoucherId, inward.VoucherDetailNo), out var outwardVal) && outwardVal > 0)
                {
                    outwardVal += additionalCosts.GetValueOrDefault(inward.VoucherDetailNo!.Value);
                    // One row can have several inward entries (one per batch): each takes its share.
                    var inwardQty = inwardTransferEntries
                        .Where(e => e.VoucherId == inward.VoucherId && e.VoucherDetailNo == inward.VoucherDetailNo)
                        .Sum(e => e.QuantityChange);
                    var updatedRate = Math.Round(outwardVal / inwardQty, 6);
                    inward.IncomingRate = updatedRate;
                    inward.ValuationRate = updatedRate;
                }
            }
        }

        switch (item.ValuationMethod)
        {
            case ValuationMethod.FIFO:
            case ValuationMethod.LIFO:
                RevaluateFifoLifo(entries, priorEntry, item.ValuationMethod == ValuationMethod.LIFO);
                break;
            case ValuationMethod.StandardCost:
                RevaluateStandardCost(entries, priorEntry, item.StandardBuyingPrice ?? 0m);
                break;
            case ValuationMethod.WeightedAverage:
            default:
                RevaluateMovingAverage(entries, priorEntry);
                break;
        }

        // Per ERPNext PR #59768 (commit 3c866acc40): do not revive cancelled stock ledger entry during reposting.
        // Check database to ensure no entry was cancelled while revaluation was computing.
        var entryIds = entries.Select(e => e.Id).ToList();
        var cancelledIds = (await _ledgerRepository.GetQueryableAsync())
            .Where(e => entryIds.Contains(e.Id) && e.IsCancelled)
            .Select(e => e.Id)
            .ToHashSet();

        var activeEntries = entries.Where(e => !cancelledIds.Contains(e.Id) && !e.IsCancelled).ToList();
        if (activeEntries.Count > 0)
        {
            await _ledgerRepository.UpdateManyAsync(activeEntries);
        }
    }

    private async Task<Dictionary<Guid, decimal>> GetTransferAdditionalCostsAsync(List<Guid> stockEntryItemIds)
    {
        var repository = LazyServiceProvider?.LazyGetService<IRepository<StockEntryItem, Guid>>();
        if (repository == null || stockEntryItemIds.Count == 0) return new Dictionary<Guid, decimal>();

        var query = await repository.GetQueryableAsync();
        return query
            .Where(i => stockEntryItemIds.Contains(i.Id) && i.AdditionalCost != 0m)
            .Select(i => new { i.Id, i.AdditionalCost })
            .ToList()
            .ToDictionary(i => i.Id, i => i.AdditionalCost);
    }

    /// <summary>
    /// Gets the latest preceding Stock Ledger Entry for an item and warehouse.
    /// Per ERPNext PR #59370 / commit b76f793ec8: creation time only breaks ties when posting_datetime is equal.
    /// </summary>
    public async Task<StockLedgerEntry?> GetPreviousSleAsync(
        Guid itemId,
        Guid warehouseId,
        DateTime postingDate,
        DateTime? creationTime = null,
        Guid? excludeSleId = null,
        Guid? excludeVoucherId = null)
    {
        var query = await _ledgerRepository.GetQueryableAsync();
        query = query.Where(e => e.ItemId == itemId && e.WarehouseId == warehouseId && !e.IsCancelled);

        if (excludeSleId.HasValue)
        {
            query = query.Where(e => e.Id != excludeSleId.Value);
        }

        if (excludeVoucherId.HasValue)
        {
            query = query.Where(e => e.VoucherId != excludeVoucherId.Value);
        }

        if (creationTime.HasValue)
        {
            query = query.Where(e =>
                (e.PostingDateTime < postingDate || (e.PostingDateTime == postingDate && e.CreationTime < creationTime.Value))
                || (e.PostingDate < postingDate || (e.PostingDate == postingDate && e.CreationTime < creationTime.Value)));
        }
        else
        {
            query = query.Where(e => e.PostingDateTime <= postingDate || e.PostingDate <= postingDate);
        }

        return query
            .OrderByDescending(e => e.PostingDateTime)
            .ThenByDescending(e => e.CreationTime)
            .FirstOrDefault();
    }

    /// <summary>
    /// Returns the <c>CreationTime</c> of the earliest active Stock Ledger Entry posted by a voucher
    /// (or null if the voucher has not posted any SLE yet) per ERPNext PR #67471 (commit 6c8fa3a2c1:
    /// <c>StockController.first_sle_creation</c>). Used when valuing secondary items before a receipt's SLEs.
    /// </summary>
    public async Task<DateTime?> GetFirstSleCreationAsync(string voucherType, Guid voucherId)
    {
        if (string.IsNullOrWhiteSpace(voucherType) || voucherId == Guid.Empty)
            return null;

        var query = await _ledgerRepository.GetQueryableAsync();
        return query
            .Where(e => e.VoucherType == voucherType && e.VoucherId == voucherId && !e.IsCancelled)
            .OrderBy(e => e.CreationTime)
            .Select(e => (DateTime?)e.CreationTime)
            .FirstOrDefault();
    }

    /// <summary>
    /// Finds active Stock Ledger Entries belonging to secondary items of a Subcontracting Receipt finished-good row
    /// so backdated reposts revalue secondary items alongside their finished good
    /// per ERPNext PR #67471 (commit 0c809185d1: <c>update_entries_after.get_secondary_item_sles_of_receipt</c>).
    /// </summary>
    public async Task<List<StockLedgerEntry>> GetSecondaryItemSlesOfSubcontractingReceiptAsync(
        Guid receiptId,
        Guid finishedGoodRowId,
        IEnumerable<Purchasing.Entities.SubcontractingReceiptItem> receiptItems)
    {
        if (receiptId == Guid.Empty || finishedGoodRowId == Guid.Empty || receiptItems == null)
            return new List<StockLedgerEntry>();

        var secondaryRowIds = receiptItems
            .Where(i => i.ReferenceFinishedGoodRowId == finishedGoodRowId)
            .Select(i => i.Id)
            .ToHashSet();

        if (secondaryRowIds.Count == 0)
            return new List<StockLedgerEntry>();

        var query = await _ledgerRepository.GetQueryableAsync();
        return query
            .Where(e => e.VoucherType == "SubcontractingReceipt"
                && e.VoucherId == receiptId
                && e.VoucherDetailNo.HasValue
                && secondaryRowIds.Contains(e.VoucherDetailNo.Value)
                && !e.IsCancelled)
            .OrderBy(e => e.PostingDateTime)
            .ThenBy(e => e.CreationTime)
            .ToList();
    }

    private static (decimal valuationRate, decimal balanceQty, decimal balanceValue, string stockQueue)
        CalculateFifoLifo(StockLedgerEntry? previousSle, decimal quantityChange, decimal incomingRate, bool isLifo)
    {
        var queue = FifoValuation.Deserialize(previousSle?.StockQueue, isLifo);

        decimal valuationRate;
        if (quantityChange > 0)
        {
            // Stock IN: add to queue
            queue.AddStock(quantityChange, incomingRate);
            valuationRate = incomingRate;
        }
        else
        {
            // Stock OUT: consume from queue (FIFO or LIFO)
            var consumed = queue.RemoveStock(Math.Abs(quantityChange), incomingRate);
            valuationRate = FifoValuation.GetOutgoingRate(consumed);
        }

        var balanceQty = queue.TotalQty;
        var balanceValue = queue.TotalValue;
        var stockQueueJson = queue.Serialize();

        return (valuationRate, balanceQty, balanceValue, stockQueueJson);
    }

    public static (decimal valuationRate, decimal balanceQty, decimal balanceValue)
        CalculateMovingAverage(StockLedgerEntry? previousSle, decimal quantityChange, decimal incomingRate)
    {
        var existingQty = previousSle?.BalanceQuantity ?? 0;
        var existingValue = previousSle?.BalanceValue ?? 0;
        var existingRate = existingQty > 0 ? existingValue / existingQty : 0;

        decimal valuationRate;
        decimal newBalanceQty;
        decimal newBalanceValue;

        if (quantityChange > 0)
        {
            // Stock IN: weighted average
            if (existingQty <= 0)
            {
                // Reset behavior: when stock crosses from negative to positive
                valuationRate = incomingRate;
            }
            else
            {
                newBalanceValue = (existingQty * existingRate) + (quantityChange * incomingRate);
                newBalanceQty = existingQty + quantityChange;
                valuationRate = newBalanceQty > 0 ? newBalanceValue / newBalanceQty : incomingRate;
                if (Math.Round(newBalanceQty, 4) == 0m)
                {
                    newBalanceQty = 0m;
                    newBalanceValue = 0m;
                }
                valuationRate = Math.Max(0m, valuationRate);
                newBalanceValue = Math.Max(0m, newBalanceValue);
                return (valuationRate, newBalanceQty, newBalanceValue);
            }

            newBalanceQty = existingQty + quantityChange;
            newBalanceValue = newBalanceQty * valuationRate;
        }
        else
        {
            // Stock OUT: use existing average rate
            valuationRate = existingRate > 0 ? existingRate : incomingRate;
            newBalanceQty = existingQty + quantityChange; // quantityChange is negative
            newBalanceValue = newBalanceQty > 0 ? newBalanceQty * valuationRate : 0;

            // ERPNext PR #47700 / commit 1e8ed22421: recompute valuation_rate using rounded stock_value
            // to avoid discrepancy in valuation rate on outgoing transactions
            if (newBalanceQty != 0)
            {
                valuationRate = Math.Round(newBalanceValue, 2) / newBalanceQty;
            }

            // Going negative: if was positive and outgoing rate specified, use outgoing rate
            if (existingQty >= 0 && newBalanceQty < 0 && incomingRate > 0)
            {
                valuationRate = incomingRate;
            }
        }

        // ERPNext PR #58899: clear stock value for zero-quantity balances
        if (Math.Round(newBalanceQty, 4) == 0m)
        {
            newBalanceQty = 0m;
            newBalanceValue = 0m;
        }

        // ERPNext PR #59291 / commit 8793ad8264: moving average valuation rate and balance value
        // must never be negative, preventing stock value corruption from drained or overdrawn batch pools.
        valuationRate = Math.Max(0m, valuationRate);
        newBalanceValue = Math.Max(0m, newBalanceValue);

        return (valuationRate, newBalanceQty, newBalanceValue);
    }

    private static void RevaluateFifoLifo(List<StockLedgerEntry> entries, StockLedgerEntry? priorEntry, bool isLifo)
    {
        var queue = FifoValuation.Deserialize(priorEntry?.StockQueue, isLifo);
        var runningValue = priorEntry?.BalanceValue ?? 0;

        foreach (var entry in entries)
        {
            var valueBefore = runningValue;
            if ((entry.VoucherType == "LandedCostVoucher" || entry.ViaLandedCostVoucher) && entry.QuantityChange == 0m)
            {
                if (queue.TotalQty > 0m)
                {
                    queue.AdjustValue(entry.IncomingRate);
                    entry.BalanceQuantity = Math.Round(queue.TotalQty, 4);
                    entry.BalanceValue = Math.Max(0m, Math.Round(queue.TotalValue, 2, MidpointRounding.AwayFromZero));
                    entry.ValuationRate = Math.Round(entry.BalanceValue / entry.BalanceQuantity, 4, MidpointRounding.AwayFromZero);
                }
                else
                {
                    entry.BalanceQuantity = Math.Round(queue.TotalQty, 4);
                    entry.BalanceValue = 0m;
                }
                entry.StockValueDifference = Math.Round(entry.BalanceValue - valueBefore, 2, MidpointRounding.AwayFromZero);
                entry.StockValue = entry.StockValueDifference;
                runningValue = entry.BalanceValue;
                entry.StockQueue = queue.Serialize();
                continue;
            }

            if (entry.VoucherType == "StockReconciliation" && !entry.IsAdjustmentEntry)
            {
                var newQty = queue.TotalQty + entry.QuantityChange;
                queue = new FifoValuation(isLifo: isLifo);
                if (newQty > 0)
                {
                    queue.AddStock(newQty, entry.ValuationRate);
                }
                entry.StockValue = entry.QuantityChange * entry.ValuationRate;
                entry.BalanceQuantity = Math.Round(queue.TotalQty, 4);
                entry.BalanceValue = Math.Round(queue.TotalValue, 2);
                entry.StockValueDifference = Math.Round(entry.BalanceValue - valueBefore, 2);
                runningValue = entry.BalanceValue;
                entry.StockQueue = queue.Serialize();
                continue;
            }

            if (entry.IsAdjustmentEntry)
            {
                // Per ERPNext PR #59269: do not zero out backdated stock at a stock reco adjustment entry
                if (queue.TotalQty > 0)
                {
                    entry.ValuationRate = queue.ValuationRate;
                    entry.BalanceQuantity = Math.Round(queue.TotalQty, 4);
                    entry.BalanceValue = Math.Round(queue.TotalValue, 2);
                    entry.StockValue = entry.BalanceValue;
                    entry.StockValueDifference = Math.Round(entry.BalanceValue - valueBefore, 2);
                    runningValue = entry.BalanceValue;
                    entry.StockQueue = queue.Serialize();
                }
                else
                {
                    entry.BalanceQuantity = 0m;
                    entry.BalanceValue = 0m;
                    entry.StockValue = 0m;
                    entry.StockValueDifference = Math.Round(-valueBefore, 2);
                    runningValue = 0m;
                    entry.StockQueue = queue.Serialize();
                }
                continue;
            }

            if (entry.QuantityChange > 0)
            {
                entry.IncomingRate = entry.ReceivedRate;
                entry.ValuationRate = entry.IncomingRate;
                entry.StockValue = entry.QuantityChange * entry.IncomingRate;
                queue.AddStock(entry.QuantityChange, entry.IncomingRate);
            }
            else
            {
                if (ShouldClearStaleStockEntryOutgoingRate(entry.VoucherType, entry.QuantityChange))
                {
                    entry.OutgoingRate = 0m;
                }
                var consumed = queue.RemoveStock(Math.Abs(entry.QuantityChange), entry.ValuationRate);
                entry.ValuationRate = FifoValuation.GetOutgoingRate(consumed);
                entry.OutgoingRate = entry.ValuationRate;
                entry.StockValue = entry.QuantityChange * entry.ValuationRate;
            }

            entry.BalanceQuantity = Math.Round(queue.TotalQty, 4);
            entry.BalanceValue = entry.BalanceQuantity == 0m ? 0m : Math.Round(queue.TotalValue, 2);
            entry.StockValueDifference = Math.Round(entry.BalanceValue - valueBefore, 2);
            runningValue = entry.BalanceValue;
            entry.StockQueue = queue.Serialize();
        }
    }

    private static void RevaluateMovingAverage(List<StockLedgerEntry> entries, StockLedgerEntry? priorEntry)
    {
        var runningQty = priorEntry?.BalanceQuantity ?? 0;
        var runningValue = priorEntry?.BalanceValue ?? 0;
        var storedBalance = runningValue;

        foreach (var entry in entries)
        {
            var storedBalanceBefore = storedBalance;
            storedBalance = entry.BalanceValue;
            var valueBefore = runningValue;
            if ((entry.VoucherType == "LandedCostVoucher" || entry.ViaLandedCostVoucher) && entry.QuantityChange == 0m)
            {
                if (runningQty > 0m)
                {
                    runningValue = Math.Max(0m, Math.Round(runningValue + entry.IncomingRate, 2, MidpointRounding.AwayFromZero));
                    entry.ValuationRate = Math.Round(runningValue / runningQty, 4, MidpointRounding.AwayFromZero);
                    entry.BalanceQuantity = Math.Round(runningQty, 4);
                    entry.BalanceValue = Math.Round(runningValue, 2);
                }
                else
                {
                    entry.BalanceQuantity = Math.Round(runningQty, 4);
                    entry.BalanceValue = 0m;
                    runningValue = 0m;
                }
                entry.StockValueDifference = Math.Round(entry.BalanceValue - valueBefore, 2, MidpointRounding.AwayFromZero);
                entry.StockValue = entry.StockValueDifference;
                continue;
            }

            if (entry.VoucherType == "StockReconciliation" && !entry.IsAdjustmentEntry)
            {
                runningQty += entry.QuantityChange;
                runningValue = Math.Max(0, runningQty * entry.ValuationRate);
                entry.StockValue = entry.QuantityChange * entry.ValuationRate;
                entry.BalanceQuantity = Math.Round(runningQty, 4);
                entry.BalanceValue = Math.Round(runningValue, 2);
                entry.StockValueDifference = Math.Round(runningValue - valueBefore, 2);
                continue;
            }

            if (entry.IsAdjustmentEntry)
            {
                // Per ERPNext PR #59269: do not zero out backdated stock at a stock reco adjustment entry
                if (runningQty > 0)
                {
                    var avgRate = runningValue / runningQty;
                    entry.ValuationRate = Math.Round(avgRate, 4);
                    entry.BalanceQuantity = Math.Round(runningQty, 4);
                    entry.BalanceValue = Math.Round(runningValue, 2);
                    entry.StockValue = entry.BalanceValue;
                    entry.StockValueDifference = Math.Round(runningValue - valueBefore, 2);
                }
                else
                {
                    entry.BalanceQuantity = 0m;
                    entry.BalanceValue = 0m;
                    entry.StockValue = 0m;
                    entry.StockValueDifference = Math.Round(-valueBefore, 2);
                    runningValue = 0m;
                }
                continue;
            }

            if (entry.QuantityChange > 0)
            {
                // Free goods on top of existing stock moved no value and stored no rate: their
                // valuation rate is the average they diluted, not a price paid.
                var receivedRate = entry.IncomingRate == 0m && entry.StockValueDifference == 0m
                    && storedBalanceBefore > 0m && storedBalance == storedBalanceBefore
                        ? 0m
                        : entry.ReceivedRate;

                entry.IncomingRate = receivedRate;
                if (runningQty <= 0)
                {
                    // Reset behavior
                    runningQty = entry.QuantityChange;
                    runningValue = entry.QuantityChange * receivedRate;
                }
                else
                {
                    runningQty += entry.QuantityChange;
                    runningValue += entry.QuantityChange * receivedRate;
                }

                entry.ValuationRate = Math.Round(runningValue / runningQty, 4);
                entry.StockValue = entry.QuantityChange * entry.ValuationRate;
            }
            else
            {
                if (ShouldClearStaleStockEntryOutgoingRate(entry.VoucherType, entry.QuantityChange))
                {
                    entry.OutgoingRate = 0m;
                }
                var avgRate = runningQty > 0 ? runningValue / runningQty : entry.ValuationRate;
                entry.StockValue = entry.QuantityChange * avgRate;
                runningQty += entry.QuantityChange;
                runningValue = runningQty > 0 ? runningQty * avgRate : 0;
                // ERPNext PR #47700 / commit 1e8ed22421: recompute valuation_rate using rounded stock_value
                if (runningQty != 0)
                {
                    avgRate = Math.Round(runningValue, 2) / runningQty;
                }
                entry.ValuationRate = Math.Round(avgRate, 4);
                entry.OutgoingRate = entry.ValuationRate;
            }

            // ERPNext PR #58899: clear stock value for zero-quantity balances
            if (Math.Round(runningQty, 4) == 0m)
            {
                runningQty = 0m;
                runningValue = 0m;
            }

            entry.BalanceQuantity = Math.Round(runningQty, 4);
            entry.BalanceValue = Math.Max(0, Math.Round(runningValue, 2));
            entry.StockValueDifference = Math.Round(entry.BalanceValue - valueBefore, 2);
        }
    }

    private static void RevaluateStandardCost(List<StockLedgerEntry> entries, StockLedgerEntry? priorEntry, decimal standardRate)
    {
        var runningQty = priorEntry?.BalanceQuantity ?? 0m;
        var runningValue = priorEntry?.BalanceValue ?? 0m;

        foreach (var entry in entries)
        {
            var valueBefore = runningValue;
            runningQty += entry.QuantityChange;
            if (Math.Round(runningQty, 4) == 0m)
            {
                runningQty = 0m;
                runningValue = 0m;
            }
            else
            {
                runningValue = Math.Max(0m, runningQty * standardRate);
            }

            entry.ValuationRate = Math.Round(standardRate, 4);
            entry.StockValue = entry.QuantityChange * standardRate;
            entry.BalanceQuantity = Math.Round(runningQty, 4);
            entry.BalanceValue = Math.Round(runningValue, 2);
            entry.StockValueDifference = Math.Round(entry.BalanceValue - valueBefore, 2);
        }
    }

    /// <summary>
    /// Standard Cost valuation: uses fixed standard rate regardless of actual purchase price.
    /// Per ERPNext: standard rate is set on the item and all movements use that rate.
    /// Purchase Price Variance (PPV) = (actual_rate - standard_rate) × qty, posted to PPV account.
    /// </summary>
    private static (decimal valuationRate, decimal balanceQty, decimal balanceValue)
        CalculateStandardCost(StockLedgerEntry? previousSle, decimal quantityChange, decimal standardRate)
    {
        var existingQty = previousSle?.BalanceQuantity ?? 0;
        var newBalanceQty = existingQty + quantityChange;
        // Standard Cost: balance value always = qty × standard_rate
        var newBalanceValue = newBalanceQty * standardRate;
        return (standardRate, newBalanceQty, Math.Max(0, newBalanceValue));
    }

    /// <summary>
    /// Computes the incoming valuation rate for an inter-company / internal receipt SLE
    /// per ERPNext commits <c>bf98686d91</c> and <c>e535e968f5</c> (<c>stock_ledger.py</c>):
    /// keeps landed cost off both the outgoing transit leg (<paramref name="sleActualQty"/> &lt; 0)
    /// and the rejected warehouse leg (<paramref name="sleWarehouseId"/> == <paramref name="rejectedWarehouseId"/>),
    /// and spreads landed cost over the accepted stock quantity only (<paramref name="acceptedStockQty"/>).
    /// </summary>
    public static decimal CalculateInternalReceiptValuationRate(
        decimal transitOutgoingRate,
        decimal totalLandedCostAmount,
        decimal acceptedStockQty,
        decimal sleActualQty,
        Guid sleWarehouseId,
        Guid? rejectedWarehouseId = null,
        int ratePrecision = 4)
    {
        if (sleActualQty < 0m
            || (rejectedWarehouseId.HasValue && rejectedWarehouseId.Value != Guid.Empty && sleWarehouseId == rejectedWarehouseId.Value))
        {
            return Math.Round(transitOutgoingRate, ratePrecision, MidpointRounding.AwayFromZero);
        }

        var landedCostRate = acceptedStockQty > 0m && totalLandedCostAmount != 0m
            ? totalLandedCostAmount / acceptedStockQty
            : 0m;

        return Math.Round(transitOutgoingRate + landedCostRate, ratePrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Determines whether a return Serial &amp; Batch Bundle row during <c>RepostItemValuation</c>
    /// should fall back to an alternate serial/batch valuation rate per ERPNext PR #68364
    /// (<c>serial_and_batch_bundle.py</c>):
    /// falls back ONLY when <paramref name="lookedUpValuationRate"/> is <c>null</c> (missing),
    /// preserving legitimate <c>0</c>-rate valuations instead of overwriting them.
    /// </summary>
    public static bool ShouldFallbackRepostReturnValuationRate(
        bool throughRepostItemValuation,
        decimal? lookedUpValuationRate)
        => throughRepostItemValuation && !lookedUpValuationRate.HasValue;

    /// <summary>
    /// Determines whether <c>repost_gle_for_stock_vouchers</c> should repost GL entries for a stock voucher
    /// per ERPNext PR #68364 (<c>accounts/utils.py</c>):
    /// only <see cref="Core.DocumentStatus.Submitted"/> vouchers are reposted; Draft and Cancelled vouchers are skipped.
    /// </summary>
    public static bool ShouldRepostGleForStockVoucher(Core.DocumentStatus voucherStatus)
        => voucherStatus == Core.DocumentStatus.Submitted;

    /// <summary>
    /// Resolves the delivery/invoice item reference ID used to look up the incoming valuation rate
    /// of an inter-company transfer receipt or return per ERPNext PR #67438
    /// (<c>stock_ledger.py: get_incoming_rate_for_inter_company_transfer</c>):
    /// for a return receipt row, follows <paramref name="originalReceiptItemId"/> first so the return
    /// reaches the original delivery row (or packed delivery item row) and moves at its delivery rate.
    /// </summary>
    public static (Guid? DeliveryReferenceItemId, bool IsPackedItem) ResolveInterCompanyTransferDeliveryReference(
        Guid sleVoucherDetailNo,
        Guid? originalReceiptItemId,
        Func<Guid, Guid?> getDeliveryOrSalesItemReference,
        Func<Guid, Guid?>? getDeliveryPackedItemReference = null)
    {
        var detailNo = originalReceiptItemId.HasValue && originalReceiptItemId.Value != Guid.Empty
            ? originalReceiptItemId.Value
            : sleVoucherDetailNo;

        var directRef = getDeliveryOrSalesItemReference(detailNo);
        if (directRef.HasValue && directRef.Value != Guid.Empty)
        {
            return (directRef, false);
        }

        if (getDeliveryPackedItemReference != null)
        {
            var packedRef = getDeliveryPackedItemReference(detailNo);
            if (packedRef.HasValue && packedRef.Value != Guid.Empty)
            {
                return (packedRef, true);
            }
        }

        return (null, false);
    }

    /// <summary>
    /// Resolves which child tables need temporary Serial and Batch Bundles for Stock Ledger preview
    /// and whether each table should build return bundles from the original voucher
    /// per ERPNext PR #65588 and PR #65631 (<c>ledger_preview.py: make_serial_and_batch_bundles_for_preview</c>):
    /// - <c>Subcontracting Receipt</c>: <c>items</c> (return bundle if <paramref name="isReturn"/>) and
    ///   <c>supplied_items</c> (never uses sales/purchase return bundle helper).
    /// - All other stock documents: <c>items</c> and <c>packed_items</c> (both use return bundle when <paramref name="isReturn"/>).
    /// - Empty child tables are skipped.
    /// </summary>
    public static IReadOnlyList<(string TableName, bool UseReturnBundle)> ResolveStockLedgerPreviewBundleTables(
        string docType,
        bool hasItems,
        bool hasSuppliedItems,
        bool hasPackedItems,
        bool isReturn)
    {
        var tables = new List<(string TableName, bool UseReturnBundle)>();
        var isSubcontractingReceipt = string.Equals(docType, "Subcontracting Receipt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(docType, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase);

        if (hasItems)
        {
            tables.Add(("items", isReturn));
        }

        if (isSubcontractingReceipt)
        {
            if (hasSuppliedItems)
            {
                tables.Add(("supplied_items", false));
            }
        }
        else if (hasPackedItems)
        {
            tables.Add(("packed_items", isReturn));
        }

        return tables;
    }

    /// <summary>
    /// Precision-rounded negative-stock check (ERPNext PR #71555: <c>is_negative_with_precision</c>,
    /// <c>validate_reserved_stock</c>, <c>update_entries_after.validate_negative_qty</c>).
    /// Rounds <paramref name="quantity"/> to <paramref name="precision"/> decimal places and treats
    /// any rounded balance &lt; 0 as a real shortfall without a 0.0001 tolerance band.
    /// </summary>
    public static bool IsNegativeWithPrecision(decimal quantity, int precision = 4)
    {
        return Math.Round(quantity, Math.Max(0, precision), MidpointRounding.AwayFromZero) < 0m;
    }

    /// <summary>
    /// Returns true when a reposting SLE is an outgoing Stock Entry whose stored <c>OutgoingRate</c>
    /// must be cleared before revaluation so the ledger values it fresh instead of reusing a stale rate
    /// left over from an earlier repost (ERPNext PR #71345: <c>get_dynamic_incoming_outgoing_rate</c>).
    /// </summary>
    public static bool ShouldClearStaleStockEntryOutgoingRate(string? voucherType, decimal quantityChange)
    {
        if (quantityChange >= 0m || string.IsNullOrWhiteSpace(voucherType))
        {
            return false;
        }

        return string.Equals(voucherType, "StockEntry", StringComparison.OrdinalIgnoreCase)
            || string.Equals(voucherType, "Stock Entry", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Computes the qty-weighted incoming rate across packed rows of a stand-alone return's bundle component
    /// (ERPNext PR #71492: <c>sales_and_purchase_return.py:get_incoming_rate_of_return_row</c>).
    /// Returns <c>null</c> when no packed rows match or total quantity is zero.
    /// </summary>
    public static decimal? ComputeStandaloneBundleComponentIncomingRate(
        IEnumerable<(decimal Qty, decimal IncomingRate)> packedRows)
    {
        if (packedRows == null)
            return null;

        decimal totalQty = 0m;
        decimal totalAmount = 0m;
        foreach (var row in packedRows)
        {
            totalQty += row.Qty;
            totalAmount += row.Qty * row.IncomingRate;
        }

        return totalQty == 0m ? null : totalAmount / totalQty;
    }

    /// <summary>
    /// Determines whether a stand-alone return row should keep <c>IncomingRate = 0</c> instead of
    /// falling back to warehouse valuation rate per ERPNext PR #71173
    /// (<c>selling_controller.py: update_stock_ledger</c>):
    /// when a return has no <c>ReturnAgainstId</c>, <c>AllowZeroValuationRate</c> is checked, and
    /// <c>IncomingRate</c> is zero, zero valuation is intentional and must be preserved.
    /// </summary>
    public static bool ShouldPreserveZeroIncomingRateForStandaloneReturn(
        bool isReturn,
        Guid? returnAgainstId,
        bool allowZeroValuationRate,
        decimal incomingRate)
    {
        var isStandalone = isReturn && (!returnAgainstId.HasValue || returnAgainstId.Value == Guid.Empty);
        return isStandalone && allowZeroValuationRate && incomingRate == 0m;
    }

    /// <summary>
    /// Preserves <c>AllowZeroValuationRate</c> when mapping source document item rows into a return
    /// document per ERPNext PR #71173 (<c>sales_and_purchase_return.py: make_return_doc</c>).
    /// </summary>
    public static bool ResolveMappedReturnAllowZeroValuationRate(bool sourceAllowZeroValuationRate)
    {
        return sourceAllowZeroValuationRate;
    }

    /// <summary>
    /// Determines whether a selling document row's <c>IncomingRate</c> should be recomputed from
    /// stock valuation per ERPNext PR #71155 (<c>selling_controller.py: set_incoming_rate</c>):
    /// includes submitted documents (<paramref name="isSubmitted"/>) alongside new documents when not a
    /// standalone return so a Delivery Note saved before stock arrival picks up the true valuation rate on submit.
    /// </summary>
    public static bool ShouldRecalculateSellingIncomingRate(
        decimal currentIncomingRate,
        bool isNew,
        bool isSubmitted,
        bool isStandaloneReturn,
        bool isInternalTransfer,
        bool isMovingAverage,
        bool isReturn)
    {
        return currentIncomingRate == 0m
            || ((isNew || isSubmitted) && !isStandaloneReturn)
            || isInternalTransfer
            || (isMovingAverage && !isReturn);
    }

    /// <summary>
    /// Computes moving-average <c>valuation_rate</c> and <c>stock_value</c> after an outflow posted at an
    /// explicit outgoing rate (e.g. a purchase return) per ERPNext PR #67440 (<c>stock_ledger.py</c>):
    /// clamps remaining stock value at <c>0</c> (<c>max(newStockValue, 0) / newStockQty</c>) so an outflow
    /// at a set rate takes out at most the existing stock value and never produces a negative valuation rate.
    /// </summary>
    public static (decimal ValuationRate, decimal NewStockQty, decimal NewStockValue)
        CalculateMovingAverageOutflowAtSetRate(
            decimal previousStockQty,
            decimal previousStockValue,
            decimal actualQty,
            decimal outgoingRate)
    {
        var newStockQty = previousStockQty + actualQty;
        if (newStockQty <= 0m)
        {
            return (outgoingRate, newStockQty, newStockQty < 0m ? newStockQty * outgoingRate : 0m);
        }

        var rawNewStockValue = previousStockValue + (actualQty * outgoingRate);
        var clampedStockValue = Math.Max(rawNewStockValue, 0m);
        var valuationRate = clampedStockValue / newStockQty;
        return (valuationRate, newStockQty, clampedStockValue);
    }

    /// <summary>
    /// Accumulates carried stock value across Valuation Adjustment rows keeping each row's valuation rate
    /// unrounded and rounding carried value per row (or total for Standard Cost) per ERPNext PR #67698
    /// (<c>expected_valuation.py: value_adjustment_entry</c>).
    /// </summary>
    public static decimal AccumulateAdjustmentCarriedValue(
        IEnumerable<(decimal Qty, decimal UnroundedValuationRate)>? rows,
        bool isStandardCost,
        int currencyPrecision = 2)
    {
        if (rows == null)
        {
            return 0m;
        }

        var runningValue = 0m;
        var carriedValue = 0m;

        foreach (var (qty, rate) in rows)
        {
            var valueBefore = runningValue;
            runningValue += qty * rate;

            if (isStandardCost)
            {
                carriedValue = Math.Round(runningValue, currencyPrecision, MidpointRounding.AwayFromZero);
            }
            else
            {
                carriedValue = Math.Round(carriedValue + (runningValue - valueBefore), currencyPrecision, MidpointRounding.AwayFromZero);
            }
        }

        return carriedValue;
    }
}

public record StockBalance(decimal Quantity, decimal Value)
{
    public decimal ValuationRate => Quantity > 0 ? Value / Quantity : 0;
}
