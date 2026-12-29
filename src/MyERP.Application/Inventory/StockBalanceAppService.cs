using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;
using MyERP.Settings;

namespace MyERP.Inventory;

[Authorize(MyERPPermissions.Items.Default)]
public class StockBalanceAppService : ApplicationService, IStockBalanceAppService
{
    private readonly IRepository<Bin, Guid> _binRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Warehouse, Guid> _warehouseRepository;
    private readonly IRepository<StockLedgerEntry, Guid> _sleRepository;
    private readonly IRepository<Batch, Guid> _batchRepository;
    private readonly DomainServices.BinService _binService;
    private readonly IRepository<ProductBundle, Guid>? _productBundleRepository;

    public StockBalanceAppService(
        IRepository<Bin, Guid> binRepository,
        IRepository<Item, Guid> itemRepository,
        IRepository<Warehouse, Guid> warehouseRepository,
        IRepository<StockLedgerEntry, Guid> sleRepository,
        IRepository<Batch, Guid> batchRepository,
        DomainServices.BinService binService,
        IRepository<ProductBundle, Guid>? productBundleRepository = null)
    {
        _binRepository = binRepository;
        _itemRepository = itemRepository;
        _warehouseRepository = warehouseRepository;
        _sleRepository = sleRepository;
        _batchRepository = batchRepository;
        _binService = binService;
        _productBundleRepository = productBundleRepository;
    }

    /// <summary>
    /// Get stock balance report — all Bins with their projected quantities.
    /// </summary>
    public async Task<PagedResultDto<StockBalanceDto>> GetStockBalanceAsync(GetStockBalanceRequestDto input)
    {
        var query = await _binRepository.GetQueryableAsync();

        if (input.ItemId.HasValue)
            query = query.Where(b => b.ItemId == input.ItemId.Value);
        if (input.WarehouseId.HasValue)
        {
            var targetWhIds = await ExpandWarehouseIdsAsync(input.WarehouseId.Value);
            query = query.Where(b => targetWhIds.Contains(b.WarehouseId));
        }

        // Per ERPNext PR #57458: include zero stock items by default
        if (input.ExcludeZeroStock)
            query = query.Where(b => b.ActualQty != 0 || b.OrderedQty != 0 || b.ReservedQty != 0 || b.PlannedQty != 0);

        var totalCount = query.Count();
        var items = query
            .OrderBy(b => b.ItemId)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var dtos = items.Select(ObjectMapper.Map<Bin, StockBalanceDto>).ToList();

        // Resolve item and warehouse names
        var itemIds = dtos.Select(d => d.ItemId).Distinct().ToList();
        var warehouseIds = dtos.Select(d => d.WarehouseId).Distinct().ToList();

        var itemQuery = await _itemRepository.GetQueryableAsync();
        var itemNames = itemQuery.Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.ItemCode, i.ItemName }).ToList()
            .ToDictionary(i => i.Id, i => $"{i.ItemCode} — {i.ItemName}");

        var whQuery = await _warehouseRepository.GetQueryableAsync();
        var warehouseNames = whQuery.Where(w => warehouseIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Name }).ToList()
            .ToDictionary(w => w.Id, w => w.Name);

        foreach (var dto in dtos)
        {
            dto.ItemName = itemNames.GetValueOrDefault(dto.ItemId, dto.ItemId.ToString()[..8]);
            dto.WarehouseName = warehouseNames.GetValueOrDefault(dto.WarehouseId, dto.WarehouseId.ToString()[..8]);
        }

        return new PagedResultDto<StockBalanceDto>(totalCount, dtos);
    }

    /// <summary>
    /// Get a single item's stock across all warehouses.
    /// </summary>
    public async Task<List<StockBalanceDto>> GetItemStockAsync(Guid itemId)
    {
        var query = await _binRepository.GetQueryableAsync();
        var bins = query.Where(b => b.ItemId == itemId && b.ActualQty != 0).ToList();

        var dtos = bins.Select(ObjectMapper.Map<Bin, StockBalanceDto>).ToList();

        // Resolve warehouse names
        var warehouseIds = dtos.Select(d => d.WarehouseId).Distinct().ToList();
        var whQuery = await _warehouseRepository.GetQueryableAsync();
        var warehouseNames = whQuery.Where(w => warehouseIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Name }).ToList()
            .ToDictionary(w => w.Id, w => w.Name);

        foreach (var dto in dtos)
        {
            dto.WarehouseName = warehouseNames.GetValueOrDefault(dto.WarehouseId, dto.WarehouseId.ToString()[..8]);
        }

        return dtos;
    }

    /// <summary>
    /// Batch stock availability check for multiple items — used by transaction forms
    /// to show real-time stock alongside item selection. Per ERPNext update_bin_details.
    /// Returns projected qty per item (across all company warehouses).
    /// </summary>
    public async Task<List<ItemAvailabilityDto>> GetItemsAvailabilityAsync(GetItemsAvailabilityInput input)
    {
        if (input.ItemIds == null || input.ItemIds.Count == 0)
            return new List<ItemAvailabilityDto>();

        var query = await _binRepository.GetQueryableAsync();

        // Filter by company warehouses if companyId provided
        IQueryable<Bin> binQuery = query.Where(b => input.ItemIds.Contains(b.ItemId));

        if (input.WarehouseId.HasValue)
        {
            var targetWhIds = await ExpandWarehouseIdsAsync(input.WarehouseId.Value);
            binQuery = binQuery.Where(b => targetWhIds.Contains(b.WarehouseId));
        }

        var bins = binQuery.ToList();

        // Aggregate per item (sum across all matching warehouses)
        var grouped = bins.GroupBy(b => b.ItemId).Select(g => new ItemAvailabilityDto
        {
            ItemId = g.Key,
            ActualQty = g.Sum(b => b.ActualQty),
            ReservedQty = g.Sum(b => b.ReservedQty),
            OrderedQty = g.Sum(b => b.OrderedQty),
            ProjectedQty = g.Sum(b => b.ProjectedQty),
            AvailableQty = g.Sum(b => b.ActualQty) - g.Sum(b => b.ReservedQty),
        }).ToList();

        // Items not in Bin table (zero stock) — include with zero values
        var foundItemIds = grouped.Select(g => g.ItemId).ToHashSet();
        foreach (var itemId in input.ItemIds.Where(id => !foundItemIds.Contains(id)))
        {
            grouped.Add(new ItemAvailabilityDto { ItemId = itemId });
        }

        return grouped;
    }

    /// <summary>
    /// Serial and Batch-Wise Stock Balance: shows per-batch and serialized stock across warehouses.
    /// Per ERPNext PR #59321 (Serial and batch wise stock balance report): aggregates SLE by batch/serial with in-stock serial numbers.
    /// </summary>
    public async Task<BatchWiseBalanceReportDto> GetBatchWiseBalanceAsync(GetBatchWiseBalanceRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        var sleQuery = await _sleRepository.GetQueryableAsync();
        sleQuery = sleQuery.Where(s => !s.IsCancelled && (s.BatchId != null || s.SerialNoId != null || s.SerialAndBatchBundleId != null));

        if (input.CompanyId.HasValue)
            sleQuery = sleQuery.Where(s => s.CompanyId == input.CompanyId.Value);
        if (input.ItemId.HasValue)
            sleQuery = sleQuery.Where(s => s.ItemId == input.ItemId.Value);
        HashSet<Guid>? expandedWarehouseIds = null;
        if (input.WarehouseId.HasValue)
        {
            expandedWarehouseIds = await ExpandWarehouseIdsAsync(input.WarehouseId.Value);
            sleQuery = sleQuery.Where(s => expandedWarehouseIds.Contains(s.WarehouseId));
        }
        if (input.BatchId.HasValue)
            sleQuery = sleQuery.Where(s => s.BatchId == input.BatchId.Value);
        if (input.FromDate.HasValue)
            sleQuery = sleQuery.Where(s => s.PostingDateTime >= input.FromDate.Value.Date);

        // Per ERPNext PR #60757 / commit 7485463837:
        // Unconditionally apply batch report cutoff for to_date (including when to_date is today).
        // Uses end-of-day cutoff on PostingDateTime to prevent transactions posted after cutoff
        // or on future dates from leaking into the report.
        var toDateCutoff = (input.ToDate?.Date ?? DateTime.UtcNow.Date).AddDays(1).AddTicks(-1);
        sleQuery = sleQuery.Where(s => s.PostingDateTime <= toDateCutoff);

        // Aggregate by (item, batch, warehouse) — net qty from SLE
        var grouped = sleQuery
            .GroupBy(s => new { s.ItemId, s.BatchId, s.WarehouseId })
            .Select(g => new
            {
                g.Key.ItemId,
                BatchId = g.Key.BatchId,
                g.Key.WarehouseId,
                Balance = g.Sum(s => s.QuantityChange),
                StockValue = g.Sum(s => s.QuantityChange * s.ValuationRate),
            })
            .ToList();

        // Filter out zero-balance batches unless requested
        if (!input.IncludeZeroBalance)
            grouped = grouped.Where(g => g.Balance != 0).ToList();

        // Resolve names
        var itemIds = grouped.Select(g => g.ItemId).Distinct().ToList();
        var batchIds = grouped.Where(g => g.BatchId.HasValue).Select(g => g.BatchId!.Value).Distinct().ToList();
        var warehouseIds = grouped.Select(g => g.WarehouseId).Distinct().ToList();

        var itemQ = await _itemRepository.GetQueryableAsync();
        var itemMap = itemQ.Where(i => itemIds.Contains(i.Id))
            .Select(i => new
            {
                i.Id,
                i.ItemCode,
                i.ItemName,
                i.HasSerialNo,
                i.HasBatchNo,
                i.ValuationMethod,
                i.UseSerialNoWiseValuation,
                i.StandardBuyingPrice
            }).ToList()
            .ToDictionary(i => i.Id);

        var settingProvider = LazyServiceProvider?.LazyGetService<ISettingProvider>();
        var doNotUseBatchwiseValuation = settingProvider != null && await settingProvider.IsTrueAsync(MyERPSettings.Stock.DoNotUseBatchwiseValuation);

        // Per ERPNext PR #60673 / commits c520e2f067 & 90aa56065e:
        // Value pooled batches at the warehouse rate at report cutoff.
        var pooledItemIds = itemMap.Values
            .Where(i => (i.HasSerialNo && !i.UseSerialNoWiseValuation) || (doNotUseBatchwiseValuation && i.ValuationMethod == ValuationMethod.WeightedAverage))
            .Select(i => i.Id)
            .ToHashSet();

        var pooledRates = new Dictionary<(Guid ItemId, Guid WarehouseId), decimal>();
        if (pooledItemIds.Count > 0)
        {
            var cutoff = toDateCutoff;
            var allSleQuery = await _sleRepository.GetQueryableAsync();
            var latestSles = allSleQuery
                .Where(s => !s.IsCancelled && pooledItemIds.Contains(s.ItemId) && warehouseIds.Contains(s.WarehouseId) && s.PostingDateTime <= cutoff)
                .OrderByDescending(s => s.PostingDateTime).ThenByDescending(s => s.CreationTime)
                .ToList();

            foreach (var s in latestSles)
            {
                var key = (s.ItemId, s.WarehouseId);
                if (!pooledRates.ContainsKey(key))
                {
                    pooledRates[key] = s.ValuationRate;
                }
            }
        }

        var batchQ = await _batchRepository.GetQueryableAsync();
        var batchMap = batchQ.Where(b => batchIds.Contains(b.Id))
            .Select(b => new { b.Id, b.BatchNo, b.ExpiryDate, b.IsDisabled }).ToList()
            .ToDictionary(b => b.Id);

        var whQ = await _warehouseRepository.GetQueryableAsync();
        var whMap = whQ.Where(w => warehouseIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Name }).ToList()
            .ToDictionary(w => w.Id, w => w.Name);

        // Query active serial numbers in stock (PR #59321)
        var serialMap = new Dictionary<(Guid ItemId, Guid WarehouseId, Guid? BatchId), List<string>>();
        var serialRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
        if (serialRepo != null && grouped.Count > 0)
        {
            var serialQuery = await serialRepo.GetQueryableAsync();
            serialQuery = serialQuery.Where(s => s.Status == SerialNoStatus.Active && s.WarehouseId != null && itemIds.Contains(s.ItemId));
            if (input.CompanyId.HasValue)
                serialQuery = serialQuery.Where(s => s.CompanyId == input.CompanyId.Value);
            if (expandedWarehouseIds != null)
                serialQuery = serialQuery.Where(s => s.WarehouseId.HasValue && expandedWarehouseIds.Contains(s.WarehouseId.Value));

            var serials = serialQuery.Select(s => new { s.ItemId, s.WarehouseId, s.BatchId, s.SerialNumber }).ToList();
            foreach (var s in serials)
            {
                var key = (s.ItemId, s.WarehouseId!.Value, s.BatchId);
                if (!serialMap.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    serialMap[key] = list;
                }
                list.Add(s.SerialNumber);
            }
        }

        // Query active reserved stock (PR #59008 / commit 000dcfc23d)
        var reservedMap = new Dictionary<(Guid ItemId, Guid WarehouseId, Guid? BatchId), decimal>();
        var sreRepo = LazyServiceProvider?.LazyGetService<IRepository<StockReservationEntry, Guid>>();
        if (sreRepo != null && grouped.Count > 0)
        {
            var sreQuery = await sreRepo.GetQueryableAsync();
            sreQuery = sreQuery.Where(s => s.Status == Core.DocumentStatus.Submitted
                && (s.ReservedQty - s.DeliveredQty - s.TransferredQty - s.ConsumedQty) > 0);

            if (input.CompanyId.HasValue)
                sreQuery = sreQuery.Where(s => s.CompanyId == input.CompanyId.Value);
            if (input.ItemId.HasValue)
                sreQuery = sreQuery.Where(s => s.ItemId == input.ItemId.Value);
            if (expandedWarehouseIds != null)
                sreQuery = sreQuery.Where(s => expandedWarehouseIds.Contains(s.WarehouseId));

            var sres = sreQuery.ToList();

            // 1) Direct BatchId reservations
            foreach (var sre in sres.Where(s => s.BatchId.HasValue && batchIds.Contains(s.BatchId!.Value)))
            {
                var key = (sre.ItemId, sre.WarehouseId, (Guid?)sre.BatchId!.Value);
                var activeReserved = Math.Max(0m, sre.ReservedQty - sre.DeliveredQty - sre.TransferredQty - sre.ConsumedQty);
                reservedMap[key] = reservedMap.GetValueOrDefault(key, 0m) + activeReserved;
            }

            // 2) Serial and Batch Bundle reservations
            var bundleIds = sres
                .Where(s => s.SerialAndBatchBundleId.HasValue)
                .Select(s => s.SerialAndBatchBundleId!.Value)
                .Distinct()
                .ToList();

            if (bundleIds.Count > 0)
            {
                var bundleRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialAndBatchBundle, Guid>>();
                if (bundleRepo != null)
                {
                    var bundleQuery = await bundleRepo.GetQueryableAsync();
                    var bundles = bundleQuery.Where(b => bundleIds.Contains(b.Id) && !b.IsCancelled).ToList();
                    var bundleLookup = bundles.ToDictionary(b => b.Id);

                    foreach (var sre in sres.Where(s => s.SerialAndBatchBundleId.HasValue))
                    {
                        if (bundleLookup.TryGetValue(sre.SerialAndBatchBundleId!.Value, out var bundle))
                        {
                            var totalBundleQty = Math.Abs(bundle.TotalQty) > 0 ? Math.Abs(bundle.TotalQty) : bundle.Entries.Sum(e => e.Qty);
                            var unfulfilledSre = Math.Max(0m, sre.ReservedQty - sre.DeliveredQty - sre.TransferredQty - sre.ConsumedQty);
                            var ratio = totalBundleQty > 0 ? Math.Min(1m, unfulfilledSre / totalBundleQty) : 1m;

                            foreach (var entry in bundle.Entries.Where(e => e.BatchId.HasValue && batchIds.Contains(e.BatchId!.Value)))
                            {
                                var key = (sre.ItemId, sre.WarehouseId, (Guid?)entry.BatchId!.Value);
                                var entryReserved = entry.Qty * ratio;
                                reservedMap[key] = reservedMap.GetValueOrDefault(key, 0m) + entryReserved;
                            }
                        }
                    }
                }
            }
        }

        var rows = grouped.Select(g =>
        {
            var item = itemMap.GetValueOrDefault(g.ItemId);
            var batch = g.BatchId.HasValue ? batchMap.GetValueOrDefault(g.BatchId.Value) : null;
            var reservedKey = (g.ItemId, g.WarehouseId, g.BatchId);
            var serialList = serialMap.GetValueOrDefault(reservedKey)
                ?? (g.BatchId == null ? serialMap.GetValueOrDefault((g.ItemId, g.WarehouseId, null)) : null);

            var isPooled = pooledItemIds.Contains(g.ItemId);
            decimal stockValue;
            decimal valRate;

            if (isPooled)
            {
                var rate = pooledRates.GetValueOrDefault((g.ItemId, g.WarehouseId));
                if (rate == 0 && item?.StandardBuyingPrice.HasValue == true)
                    rate = item.StandardBuyingPrice.Value;

                stockValue = Math.Round(g.Balance * rate, 4);
                valRate = Math.Round(rate, 4);
            }
            else
            {
                stockValue = g.StockValue;
                valRate = g.Balance != 0 ? Math.Round(g.StockValue / g.Balance, 4) : 0m;
            }

            return new BatchWiseBalanceRowDto
            {
                ItemId = g.ItemId,
                ItemName = item != null ? $"{item.ItemCode} — {item.ItemName}" : "—",
                BatchId = g.BatchId ?? Guid.Empty,
                BatchNo = batch?.BatchNo ?? (g.BatchId.HasValue ? "—" : (item != null && item.HasSerialNo ? "(Serialized)" : "—")),
                WarehouseId = g.WarehouseId,
                WarehouseName = whMap.GetValueOrDefault(g.WarehouseId, "—"),
                Balance = g.Balance,
                StockValue = stockValue,
                ValuationRate = valRate,
                SerialNos = serialList != null && serialList.Count > 0 ? string.Join(", ", serialList.OrderBy(x => x)) : null,
                ReservedStockQty = Math.Round(reservedMap.GetValueOrDefault(reservedKey, 0m), 4),
                ExpiryDate = batch?.ExpiryDate,
                ExpiresInDays = batch?.ExpiryDate.HasValue == true ? (int)(batch.ExpiryDate.Value.Date - DateTime.UtcNow.Date).TotalDays : null,
                IsExpired = batch?.ExpiryDate.HasValue == true && batch.ExpiryDate < DateTime.UtcNow.Date,
                IsDisabled = batch?.IsDisabled ?? false,
            };
        })
        .OrderBy(r => r.ItemName).ThenBy(r => r.BatchNo).ThenBy(r => r.WarehouseName)
        .ToList();

        // Per ERPNext PR #60757 (available_batch_report.py):
        // When include_expired_batches is false, exclude expired batches from report and totals.
        if (!input.IncludeExpiredBatches)
        {
            rows = rows.Where(r => !r.IsExpired).ToList();
        }

        return new BatchWiseBalanceReportDto
        {
            Rows = rows,
            TotalBatches = rows.Where(r => r.BatchId != Guid.Empty).Select(r => r.BatchId).Distinct().Count(),
            TotalQuantity = rows.Sum(r => r.Balance),
            TotalStockValue = rows.Sum(r => r.StockValue),
            TotalReservedStock = rows.Sum(r => r.ReservedStockQty),
            ExpiredBatchCount = rows.Count(r => r.IsExpired),
        };
    }

    /// <summary>
    /// Stock Balance Report — shows opening, inward, outward, and closing quantities and values.
    /// Incorporates inventory dimension handling and applies reconciliations against total warehouse balance
    /// to prevent dimension double-counting per ERPNext PR #60698 / commit c8eb481d32.
    /// </summary>
    public async Task<StockBalanceReportDto> GetStockBalanceReportAsync(GetStockBalanceReportRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new UserFriendlyException("From Date must be before To Date.");
        }

        var fromDate = input.FromDate ?? DateTime.MinValue;
        var toDate = input.ToDate?.Date.AddDays(1).AddTicks(-1) ?? DateTime.MaxValue;

        var sleQuery = await _sleRepository.GetQueryableAsync();
        sleQuery = sleQuery.Where(s => !s.IsCancelled && s.PostingDateTime <= toDate);

        if (input.CompanyId.HasValue)
            sleQuery = sleQuery.Where(s => s.CompanyId == input.CompanyId.Value);
        if (input.ItemId.HasValue)
            sleQuery = sleQuery.Where(s => s.ItemId == input.ItemId.Value);
        if (input.WarehouseId.HasValue)
        {
            var targetWhIds = await ExpandWarehouseIdsAsync(input.WarehouseId.Value);
            sleQuery = sleQuery.Where(s => targetWhIds.Contains(s.WarehouseId));
        }

        var entries = sleQuery
            .OrderBy(s => s.PostingDateTime)
            .ThenBy(s => s.CreationTime)
            .ToList();

        var rowMap = new Dictionary<(Guid ItemId, Guid WarehouseId, Guid? BatchId), StockBalanceReportRowDto>();
        var itemWarehouseBalances = new Dictionary<(Guid ItemId, Guid WarehouseId), (decimal BalQty, decimal BalVal)>();

        foreach (var entry in entries)
        {
            var itemWhKey = (entry.ItemId, entry.WarehouseId);
            if (!itemWarehouseBalances.TryGetValue(itemWhKey, out var whBal))
            {
                whBal = (0m, 0m);
            }

            var batchKey = input.ShowDimensionWiseStock ? entry.BatchId : null;
            var groupKey = (entry.ItemId, entry.WarehouseId, batchKey);

            if (!rowMap.TryGetValue(groupKey, out var row))
            {
                row = new StockBalanceReportRowDto
                {
                    ItemId = entry.ItemId,
                    WarehouseId = entry.WarehouseId,
                    BatchId = batchKey
                };
                rowMap[groupKey] = row;
            }

            decimal qtyDiff;
            decimal valueDiff;

            if (entry.VoucherType == "StockReconciliation")
            {
                if (input.ShowDimensionWiseStock)
                {
                    // Per ERPNext PR #60698 / commit c8eb481d32:
                    // A normal Stock Reconciliation has no inventory dimension, so with Show
                    // Dimension Wise Stock it lands on the row without dimensions.
                    // Calculate change against total item-warehouse balance, not the dimension row's balance,
                    // so the row does not absorb other dimensions' stock.
                    qtyDiff = entry.BalanceQuantity - whBal.BalQty;
                    valueDiff = entry.BalanceValue - whBal.BalVal;
                }
                else
                {
                    qtyDiff = entry.BalanceQuantity - row.BalanceQty;
                    valueDiff = entry.BalanceValue - row.BalanceValue;
                }
            }
            else
            {
                qtyDiff = entry.QuantityChange;
                valueDiff = entry.StockValueDifference != 0 ? entry.StockValueDifference : entry.StockValue;
            }

            // Update row balance
            if (entry.PostingDateTime < fromDate)
            {
                row.OpeningQty += qtyDiff;
                row.OpeningValue += valueDiff;
            }
            else
            {
                if (qtyDiff > 0)
                {
                    row.InQty += qtyDiff;
                    row.InValue += valueDiff;
                }
                else if (qtyDiff < 0)
                {
                    row.OutQty += Math.Abs(qtyDiff);
                    row.OutValue += Math.Abs(valueDiff);
                }
            }

            row.BalanceQty += qtyDiff;
            row.BalanceValue += valueDiff;
            row.ValuationRate = entry.ValuationRate;

            // Always update running item-warehouse balance
            whBal.BalQty += qtyDiff;
            whBal.BalVal += valueDiff;
            itemWarehouseBalances[itemWhKey] = whBal;
        }

        var rows = rowMap.Values.ToList();

        if (input.ExcludeZeroStock)
        {
            rows = rows.Where(r => DomainServices.BinService.FilterStockBalanceRowPreservingValuationRate(
                new DomainServices.StockBalanceTransactionSnapshot(
                    r.OpeningQty, r.OpeningValue,
                    r.InQty, r.InValue,
                    r.OutQty, r.OutValue,
                    r.BalanceQty, r.BalanceValue,
                    r.ValuationRate),
                floatPrecision: 4).HasTransactions).ToList();
        }

        // Resolve names
        var itemIds = rows.Select(r => r.ItemId).Distinct().ToList();
        var whIds = rows.Select(r => r.WarehouseId).Distinct().ToList();
        var batchIds = rows.Where(r => r.BatchId.HasValue).Select(r => r.BatchId!.Value).Distinct().ToList();

        var itemQ = await _itemRepository.GetQueryableAsync();
        var items = itemQ.Where(i => itemIds.Contains(i.Id))
            .Select(i => new
            {
                i.Id,
                i.ItemCode,
                i.ItemName,
                i.HasSerialNo,
                i.HasBatchNo,
                i.ValuationMethod,
                i.UseSerialNoWiseValuation,
                i.StandardBuyingPrice
            })
            .ToDictionary(i => i.Id);

        var whQ = await _warehouseRepository.GetQueryableAsync();
        var warehouses = whQ.Where(w => whIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Name })
            .ToDictionary(w => w.Id, w => w.Name);

        var batchQ = await _batchRepository.GetQueryableAsync();
        var batches = batchQ.Where(b => batchIds.Contains(b.Id))
            .Select(b => new { b.Id, b.BatchNo })
            .ToDictionary(b => b.Id, b => b.BatchNo);

        if (input.ShowDimensionWiseStock)
        {
            var settingProvider = LazyServiceProvider?.LazyGetService<ISettingProvider>();
        var doNotUseBatchwiseValuation = settingProvider != null && await settingProvider.IsTrueAsync(MyERPSettings.Stock.DoNotUseBatchwiseValuation);

            // Per ERPNext PR #60693 / commits 80c155243f & 8430921d87:
            // Items valued in the pool (plain items, serial nos without serial-wise valuation,
            // moving average batches with batch-wise valuation off) have one rate per item and warehouse.
            // Dimension rows of such items use the item-warehouse valuation rate at report cutoff date (toDate).
            var pooledItemIds = items.Values
                .Where(i => (i.HasSerialNo && !i.UseSerialNoWiseValuation) ||
                            (!i.HasSerialNo && !i.HasBatchNo) ||
                            (i.HasBatchNo && doNotUseBatchwiseValuation && i.ValuationMethod == ValuationMethod.WeightedAverage))
                .Select(i => i.Id)
                .ToHashSet();

            if (pooledItemIds.Count > 0)
            {
                var latestRates = new Dictionary<(Guid ItemId, Guid WarehouseId), decimal>();
                foreach (var entry in entries)
                {
                    if (pooledItemIds.Contains(entry.ItemId) && entry.ValuationRate > 0)
                    {
                        latestRates[(entry.ItemId, entry.WarehouseId)] = entry.ValuationRate;
                    }
                }

                foreach (var r in rows)
                {
                    if (pooledItemIds.Contains(r.ItemId))
                    {
                        var rate = latestRates.GetValueOrDefault((r.ItemId, r.WarehouseId));
                        if (rate == 0 && items.TryGetValue(r.ItemId, out var itm) && itm.StandardBuyingPrice.HasValue)
                        {
                            rate = itm.StandardBuyingPrice.Value;
                        }

                        r.ValuationRate = rate;
                        r.BalanceValue = Math.Round(r.BalanceQty * rate, 4);
                    }
                }

                // Per ERPNext PR #60739 / commits 63bd3cebc6 & 6ea7e1d60d:
                // Keep stranded pool value on the row without dimensions.
                // Valuing every dimension-wise row at qty times the pool rate dropped pool
                // value that no quantity carries, such as a residue left at zero qty.
                // Keep that value on the row without dimensions, and add the row when the pool has none.
                foreach (var (key, poolBal) in itemWarehouseBalances)
                {
                    if (!pooledItemIds.Contains(key.ItemId))
                        continue;

                    var rate = latestRates.GetValueOrDefault(key);
                    if (rate == 0 && items.TryGetValue(key.ItemId, out var itm) && itm.StandardBuyingPrice.HasValue)
                    {
                        rate = itm.StandardBuyingPrice.Value;
                    }

                    var strandedValue = poolBal.BalVal - (poolBal.BalQty * rate);
                    strandedValue = Math.Round(strandedValue, 4);

                    if (strandedValue != 0)
                    {
                        var existingRow = rows.FirstOrDefault(r => r.ItemId == key.ItemId && r.WarehouseId == key.WarehouseId && r.BatchId == null);
                        if (existingRow != null)
                        {
                            existingRow.BalanceValue += strandedValue;
                        }
                        else
                        {
                            var newRow = new StockBalanceReportRowDto
                            {
                                ItemId = key.ItemId,
                                WarehouseId = key.WarehouseId,
                                BatchId = null,
                                ValuationRate = rate,
                                BalanceQty = 0,
                                BalanceValue = strandedValue
                            };
                            rows.Add(newRow);
                        }
                    }
                }
            }
        }

        foreach (var r in rows)
        {
            if (items.TryGetValue(r.ItemId, out var item))
            {
                r.ItemCode = item.ItemCode;
                r.ItemName = item.ItemName;
            }
            r.WarehouseName = warehouses.GetValueOrDefault(r.WarehouseId, "Unknown");
            if (r.BatchId.HasValue)
            {
                r.BatchNo = batches.GetValueOrDefault(r.BatchId.Value, "Unknown");
            }
        }

        rows = rows.OrderBy(r => r.ItemCode).ThenBy(r => r.WarehouseName).ThenBy(r => r.BatchNo).ToList();

        return new StockBalanceReportDto
        {
            FromDate = input.FromDate ?? DateTime.MinValue,
            ToDate = input.ToDate ?? DateTime.UtcNow,
            Rows = rows,
            TotalOpeningQty = rows.Sum(r => r.OpeningQty),
            TotalInQty = rows.Sum(r => r.InQty),
            TotalOutQty = rows.Sum(r => r.OutQty),
            TotalBalanceQty = rows.Sum(r => r.BalanceQty),
            TotalBalanceValue = rows.Sum(r => r.BalanceValue)
        };
    }

    /// <summary>
    /// Recalculates the stock quantities in the Bin for the specified item and warehouse from source ledger entries.
    /// Per ERPNext PR #47125 / commit 36081413d8: provision to recalculate the qty in the Bin.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Edit)]
    public async Task RecalculateBinQtyAsync(Guid itemId, Guid warehouseId)
    {
        await _binService.RecalculateFullBinAsync(itemId, warehouseId, _sleRepository, CurrentTenant.Id);
    }

    /// <summary>
    /// Product Bundle Balance Report — calculates available product bundle quantities based on component stock.
    /// Per ERPNext PR #60627 / commit 6632996587 (prevent negative product bundle quantities):
    /// Bundle qty is never negative (max(0, actual_qty // minimum_qty)).
    /// </summary>
    public async Task<ProductBundleBalanceReportDto> GetProductBundleBalanceAsync(GetProductBundleBalanceRequestDto input)
    {
        var bundleRepo = _productBundleRepository ?? LazyServiceProvider.LazyGetRequiredService<IRepository<ProductBundle, Guid>>();
        var bundleQuery = (await bundleRepo.WithDetailsAsync()).AsQueryable();

        bundleQuery = bundleQuery.Where(b => b.IsActive && !b.IsDisabled);
        if (input.ParentItemId.HasValue)
            bundleQuery = bundleQuery.Where(b => b.ItemId == input.ParentItemId.Value);

        var bundles = bundleQuery.ToList();
        if (bundles.Count == 0)
        {
            return new ProductBundleBalanceReportDto();
        }

        var parentItemIds = bundles.Select(b => b.ItemId).Distinct().ToList();
        var componentItemIds = bundles.SelectMany(b => b.Items.Select(i => i.ComponentItemId)).Distinct().ToList();
        var allItemIds = parentItemIds.Concat(componentItemIds).Distinct().ToList();

        var itemQuery = await _itemRepository.GetQueryableAsync();
        var items = itemQuery.Where(i => allItemIds.Contains(i.Id)).ToList().ToDictionary(i => i.Id);

        var whQuery = await _warehouseRepository.GetQueryableAsync();
        if (input.WarehouseId.HasValue)
        {
            var targetWhIds = await ExpandWarehouseIdsAsync(input.WarehouseId.Value);
            whQuery = whQuery.Where(w => targetWhIds.Contains(w.Id));
        }
        if (input.CompanyId.HasValue)
            whQuery = whQuery.Where(w => w.CompanyId == input.CompanyId.Value);

        var warehouses = whQuery.Where(w => !w.IsGroup && w.IsActive).ToList();
        var warehouseIds = warehouses.Select(w => w.Id).ToList();

        var binQuery = await _binRepository.GetQueryableAsync();
        binQuery = binQuery.Where(b => componentItemIds.Contains(b.ItemId) && warehouseIds.Contains(b.WarehouseId));
        var bins = binQuery.ToList();

        var uomService = LazyServiceProvider?.LazyGetService<DomainServices.UomConversionService>();
        var rows = new List<ProductBundleBalanceRowDto>();

        foreach (var bundle in bundles)
        {
            if (!items.TryGetValue(bundle.ItemId, out var parentItem))
                continue;

            List<Warehouse> targetWarehouses;
            if (input.WarehouseId.HasValue)
            {
                targetWarehouses = warehouses;
            }
            else
            {
                var bundleComponentIds = bundle.Items.Select(i => i.ComponentItemId).ToHashSet();
                var activeWhIds = bins.Where(b => bundleComponentIds.Contains(b.ItemId) && b.ActualQty > 0)
                                      .Select(b => b.WarehouseId)
                                      .ToHashSet();
                targetWarehouses = warehouses.Where(w => activeWhIds.Contains(w.Id)).ToList();
            }

            foreach (var wh in targetWarehouses)
            {
                var childRows = new List<ProductBundleBalanceRowDto>();
                foreach (var child in bundle.Items)
                {
                    items.TryGetValue(child.ComponentItemId, out var childItem);
                    var childBin = bins.FirstOrDefault(b => b.ItemId == child.ComponentItemId && b.WarehouseId == wh.Id);
                    var actualQty = childBin?.ActualQty ?? 0m;
                    // Per ERPNext PR #71216: convert bundle component qty from bundle row UOM to stock UOM
                    var conversionFactor = 1m;
                    if (uomService != null
                        && childItem != null
                        && !string.IsNullOrWhiteSpace(child.Uom)
                        && !string.IsNullOrWhiteSpace(childItem.Uom)
                        && !string.Equals(child.Uom, childItem.Uom, StringComparison.OrdinalIgnoreCase))
                    {
                        conversionFactor = await uomService.GetConversionFactorAsync(
                            childItem.Id, child.Uom, childItem.Uom, childItem.VariantOfId);
                    }

                    var minimumQty = Math.Round(child.Qty * conversionFactor, 9);
                    // Never negative per ERPNext PR #60627 (max(0, actual_qty // minimum_qty))
                    var childBundleQty = Math.Max(0m, Math.Floor(minimumQty > 0 ? actualQty / minimumQty : 0m));

                    childRows.Add(new ProductBundleBalanceRowDto
                    {
                        Indent = 1,
                        ParentItemId = bundle.ItemId,
                        ItemId = child.ComponentItemId,
                        ItemCode = childItem?.ItemCode ?? string.Empty,
                        ItemName = childItem?.ItemName ?? child.ItemName ?? string.Empty,
                        Description = childItem?.Description,
                        WarehouseId = wh.Id,
                        WarehouseName = wh.Name,
                        CompanyId = wh.CompanyId,
                        Uom = childItem?.Uom ?? child.Uom,
                        ActualQty = actualQty,
                        MinimumQty = minimumQty,
                        BundleQty = childBundleQty
                    });
                }

                var minBundleQty = childRows.Count > 0 ? childRows.Min(r => r.BundleQty) : 0m;
                var parentRow = new ProductBundleBalanceRowDto
                {
                    Indent = 0,
                    ParentItemId = null,
                    ItemId = bundle.ItemId,
                    ItemCode = parentItem.ItemCode,
                    ItemName = parentItem.ItemName,
                    Description = parentItem.Description,
                    WarehouseId = wh.Id,
                    WarehouseName = wh.Name,
                    CompanyId = wh.CompanyId,
                    Uom = parentItem.Uom,
                    ActualQty = 0m,
                    MinimumQty = 0m,
                    BundleQty = minBundleQty
                };

                rows.Add(parentRow);
                rows.AddRange(childRows);
            }
        }

        return new ProductBundleBalanceReportDto { Rows = rows };
    }

    public async Task<QuickStockBalanceDto> GetQuickStockBalanceAsync(QuickStockBalanceRequestDto input)
    {
        if (input.WarehouseId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please enter Warehouse and Date.");
        }

        var warehouse = await _warehouseRepository.GetAsync(input.WarehouseId);
        var asOfDate = (input.Date ?? DateTime.UtcNow).Date;
        var asOfEnd = asOfDate.AddDays(1).AddTicks(-1);

        var itemQuery = await _itemRepository.WithDetailsAsync(i => i.Barcodes);
        Item? item = null;
        string? matchedBarcode = null;

        if (!string.IsNullOrWhiteSpace(input.Barcode))
        {
            var trimmedBarcode = input.Barcode.Trim();
            item = await AsyncExecuter.FirstOrDefaultAsync(
                itemQuery.Where(i => i.Barcode == trimmedBarcode
                                     || i.Barcodes.Any(b => b.Barcode == trimmedBarcode)));

            if (item == null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Invalid Barcode. There is no Item attached to this barcode.");
            }

            matchedBarcode = trimmedBarcode;
        }
        else if (input.ItemId.HasValue && input.ItemId.Value != Guid.Empty)
        {
            item = await AsyncExecuter.FirstOrDefaultAsync(itemQuery.Where(i => i.Id == input.ItemId.Value));
            if (item == null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Item not found.");
            }
        }
        else
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Specify Item or Barcode.");
        }

        var leafWarehouseIds = await ResolveLeafWarehouseIdsAsync(warehouse);

        var sleQuery = (await _sleRepository.GetQueryableAsync())
            .Where(s => !s.IsCancelled
                        && s.ItemId == item.Id
                        && leafWarehouseIds.Contains(s.WarehouseId)
                        && s.PostingDate <= asOfEnd);

        var sles = await AsyncExecuter.ToListAsync(sleQuery);
        var latestByWarehouse = sles
            .GroupBy(s => s.WarehouseId)
            .Select(g => g.OrderByDescending(s => s.PostingDateTime)
                .ThenByDescending(s => s.CreationTime)
                .First())
            .ToList();

        var totalQty = latestByWarehouse.Sum(s => s.BalanceQuantity);
        var totalValue = latestByWarehouse.Sum(s => s.BalanceValue);
        var valuationRate = totalQty != 0m ? Math.Round(totalValue / totalQty, 4) : 0m;

        var barcodes = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.Barcode))
            barcodes.Add(item.Barcode);
        foreach (var b in item.Barcodes)
        {
            if (!string.IsNullOrWhiteSpace(b.Barcode) && !barcodes.Contains(b.Barcode))
                barcodes.Add(b.Barcode);
        }

        return new QuickStockBalanceDto
        {
            ItemId = item.Id,
            ItemCode = item.ItemCode,
            ItemName = item.ItemName,
            Description = item.Description,
            Uom = item.Uom,
            WarehouseId = warehouse.Id,
            WarehouseName = warehouse.Name,
            AsOfDate = asOfDate,
            Qty = totalQty,
            Value = totalValue,
            ValuationRate = valuationRate,
            MatchedBarcode = matchedBarcode,
            Barcodes = barcodes,
        };
    }

    private async Task<HashSet<Guid>> ExpandWarehouseIdsAsync(Guid warehouseId)
    {
        var allWarehouses = (await _warehouseRepository.GetQueryableAsync()).ToList();
        return HierarchyTreeHelper.ExpandDescendantIds(
            warehouseId, allWarehouses, w => w.Id, w => w.ParentWarehouseId);
    }

    private async Task<List<Guid>> ResolveLeafWarehouseIdsAsync(Warehouse rootWarehouse)
    {
        if (!rootWarehouse.IsGroup)
        {
            return new List<Guid> { rootWarehouse.Id };
        }

        var allWarehouses = await _warehouseRepository.GetListAsync(w => w.CompanyId == rootWarehouse.CompanyId);
        var byParent = allWarehouses
            .Where(w => w.ParentWarehouseId.HasValue)
            .ToLookup(w => w.ParentWarehouseId!.Value);

        var leafIds = new List<Guid>();
        var visited = new HashSet<Guid> { rootWarehouse.Id };
        var queue = new Queue<Guid>();
        queue.Enqueue(rootWarehouse.Id);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            foreach (var child in byParent[cur])
            {
                if (!visited.Add(child.Id))
                    continue;

                if (child.IsGroup)
                    queue.Enqueue(child.Id);
                else
                    leafIds.Add(child.Id);
            }
        }

        return leafIds.Count > 0 ? leafIds : new List<Guid> { rootWarehouse.Id };
    }
}

