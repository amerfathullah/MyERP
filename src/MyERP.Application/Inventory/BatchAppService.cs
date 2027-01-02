using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using MyERP.Settings;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Inventory;

[Authorize(MyERPPermissions.Items.Default)]
public class BatchAppService : ApplicationService, IBatchAppService
{
    private readonly IRepository<Batch, Guid> _repository;
    private readonly IRepository<StockLedgerEntry, Guid> _sleRepository;
    private readonly IRepository<Warehouse, Guid> _warehouseRepository;
    private readonly IStockEntryAppService _stockEntryAppService;
    private readonly IRepository<SerialAndBatchBundle, Guid>? _bundleRepository;

    public BatchAppService(
        IRepository<Batch, Guid> repository,
        IRepository<StockLedgerEntry, Guid> sleRepository,
        IRepository<Warehouse, Guid> warehouseRepository,
        IStockEntryAppService stockEntryAppService,
        IRepository<SerialAndBatchBundle, Guid>? bundleRepository = null)
    {
        _repository = repository;
        _sleRepository = sleRepository;
        _warehouseRepository = warehouseRepository;
        _stockEntryAppService = stockEntryAppService;
        _bundleRepository = bundleRepository;
    }

    public async Task<BatchDto> GetAsync(Guid id)
    {
        var batch = await _repository.GetAsync(id);
        return ObjectMapper.Map<Batch, BatchDto>(batch);
    }

    public async Task<PagedResultDto<BatchDto>> GetListAsync(GetBatchListDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.ItemId.HasValue)
            query = query.Where(b => b.ItemId == input.ItemId.Value);
        if (input.IsDisabled.HasValue)
            query = query.Where(b => b.IsDisabled == input.IsDisabled.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(b => b.BatchNo.Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderByDescending(b => b.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<BatchDto>(totalCount, items.Select(ObjectMapper.Map<Batch, BatchDto>).ToList());
    }

    [Authorize(MyERPPermissions.Items.Create)]
    public async Task<BatchDto> CreateAsync(CreateBatchDto input)
    {
        if (string.IsNullOrWhiteSpace(input.BatchNo))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Batch number is required.");
        }

        var normalizedBatchNo = input.BatchNo.Trim();
        var existingQuery = await _repository.GetQueryableAsync();
        if (existingQuery.Any(b => b.ItemId == input.ItemId && b.BatchNo == normalizedBatchNo))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("batchNo", normalizedBatchNo);
        }

        var batch = new Batch(GuidGenerator.Create(), input.ItemId, normalizedBatchNo, tenantId: CurrentTenant.Id)
        {
            ManufacturingDate = input.ManufacturingDate,
            ExpiryDate = input.ExpiryDate,
            ShelfLifeInDays = input.ShelfLifeInDays,
            SupplierBatchNo = input.SupplierBatchNo,
            AllowNegativeStock = input.AllowNegativeStock,
            Description = input.Description,
        };

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var item = await itemRepo.FindAsync(input.ItemId);
        if (item != null)
        {
            if (!batch.ShelfLifeInDays.HasValue && item.ShelfLifeInDays.HasValue)
            {
                batch.ShelfLifeInDays = item.ShelfLifeInDays.Value;
            }

            // Per ERPNext commits 65ba79bb85 and cc171d9706:
            // Batchwise valuation is ALLOWED for Moving Average items, UNLESS StockSettings.DoNotUseBatchwiseValuation is enabled.
            var doNotUseBatchwiseValuation = await SettingProvider.IsTrueAsync(MyERPSettings.Stock.DoNotUseBatchwiseValuation);
            batch.EvaluateBatchwiseValuation(item.ValuationMethod, doNotUseBatchwiseValuation);
        }

        // Per ERPNext PR #72571: default ManufacturingDate to today BEFORE validating expiry date,
        // so a batch saved with only a past ExpiryDate is rejected against the default manufacturing date.
        if (!batch.ManufacturingDate.HasValue)
        {
            batch.ManufacturingDate = MalaysiaTime.Today;
        }

        if (batch.ManufacturingDate.HasValue && batch.ShelfLifeInDays.HasValue && !batch.ExpiryDate.HasValue)
            batch.SetExpiryFromShelfLife();

        batch.ValidateDates();

        await _repository.InsertAsync(batch);
        await LogDocumentActivityAsync(batch, "Created", string.Empty, "Active", $"Created Batch {batch.BatchNo}");
        return ObjectMapper.Map<Batch, BatchDto>(batch);
    }

    [Authorize(MyERPPermissions.Items.Edit)]
    public async Task DisableAsync(Guid id)
    {
        var batch = await _repository.GetAsync(id);
        batch.IsDisabled = true;
        await _repository.UpdateAsync(batch);
        await LogDocumentActivityAsync(batch, "Disabled", "Active", "Disabled", $"Disabled Batch {batch.BatchNo}");
    }

    /// <summary>
    /// Per-warehouse stock balance for a batch. Derived from SLE aggregation.
    /// Incorporates active stock reservation entries per ERPNext PR #59008 / commit 000dcfc23d.
    /// ERPNext equivalent: Batch stock dashboard showing qty per warehouse with Move/Split actions.
    /// </summary>
    public async Task<BatchStockBalanceDto> GetStockBalanceAsync(Guid batchId)
    {
        var batch = await _repository.GetAsync(batchId);

        var sleQuery = await _sleRepository.GetQueryableAsync();
        var warehouseQuery = await _warehouseRepository.GetQueryableAsync();

        var warehouseBalances = sleQuery
            .Where(s => s.BatchId == batchId && !s.IsCancelled)
            .GroupBy(s => s.WarehouseId)
            .Select(g => new { WarehouseId = g.Key, Qty = g.Sum(s => s.QuantityChange), Value = g.Sum(s => s.StockValue) })
            .Where(g => g.Qty != 0)
            .ToList();

        var warehouseIds = warehouseBalances.Select(w => w.WarehouseId).ToList();
        var warehouseNames = warehouseQuery
            .Where(w => warehouseIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Name })
            .ToList()
            .ToDictionary(w => w.Id, w => w.Name);

        // Query active reserved stock (PR #59008 / commit 000dcfc23d)
        var reservedByWarehouse = new Dictionary<Guid, decimal>();
        var sreRepo = LazyServiceProvider.LazyGetService<IRepository<StockReservationEntry, Guid>>();
        if (sreRepo != null)
        {
            var sreQuery = await sreRepo.GetQueryableAsync();
            var activeSres = sreQuery
                .Where(s => s.Status == DocumentStatus.Submitted
                    && (s.ReservedQty - s.DeliveredQty - s.TransferredQty - s.ConsumedQty) > 0)
                .ToList();

            // Resolve active non-cancelled bundles first so SREs carrying both BatchId and SerialAndBatchBundleId
            // are not double-counted (ERPNext commit 8cf7652623).
            var bundleIds = activeSres
                .Where(s => s.SerialAndBatchBundleId.HasValue)
                .Select(s => s.SerialAndBatchBundleId!.Value)
                .Distinct()
                .ToList();

            var bundleLookup = new Dictionary<Guid, SerialAndBatchBundle>();
            if (bundleIds.Count > 0)
            {
                var bundleRepo = LazyServiceProvider.LazyGetService<IRepository<SerialAndBatchBundle, Guid>>();
                if (bundleRepo != null)
                {
                    var bundleQuery = await bundleRepo.GetQueryableAsync();
                    var bundles = bundleQuery.Where(b => bundleIds.Contains(b.Id) && !b.IsCancelled).ToList();
                    bundleLookup = bundles.ToDictionary(b => b.Id);
                }
            }

            // 1) Direct batch reservations (skip SREs already represented by a SerialAndBatchBundle)
            foreach (var sre in activeSres.Where(s => s.BatchId == batchId
                && (!s.SerialAndBatchBundleId.HasValue || !bundleLookup.ContainsKey(s.SerialAndBatchBundleId.Value))))
            {
                var unfulfilled = Math.Max(0m, sre.ReservedQty - sre.DeliveredQty - sre.TransferredQty - sre.ConsumedQty);
                reservedByWarehouse[sre.WarehouseId] = reservedByWarehouse.GetValueOrDefault(sre.WarehouseId, 0m) + unfulfilled;
            }

            // 2) Bundle-based reservations
            if (bundleLookup.Count > 0)
            {
                foreach (var sre in activeSres.Where(s => s.SerialAndBatchBundleId.HasValue))
                {
                    if (bundleLookup.TryGetValue(sre.SerialAndBatchBundleId!.Value, out var bundle))
                    {
                        var totalBundleQty = Math.Abs(bundle.TotalQty) > 0 ? Math.Abs(bundle.TotalQty) : bundle.Entries.Sum(e => e.Qty);
                        var unfulfilledSre = Math.Max(0m, sre.ReservedQty - sre.DeliveredQty - sre.TransferredQty - sre.ConsumedQty);
                        var ratio = totalBundleQty > 0 ? Math.Min(1m, unfulfilledSre / totalBundleQty) : 1m;

                        foreach (var entry in bundle.Entries.Where(e => e.BatchId == batchId))
                        {
                            var whId = entry.WarehouseId ?? sre.WarehouseId;
                            var entryReserved = entry.Qty * ratio;
                            reservedByWarehouse[whId] = reservedByWarehouse.GetValueOrDefault(whId, 0m) + entryReserved;
                        }
                    }
                }
            }
        }

        var itemRepo = LazyServiceProvider.LazyGetService<IRepository<Item, Guid>>();
        var item = itemRepo != null ? await itemRepo.FindAsync(batch.ItemId) : null;
        var doNotUseBatchwiseValuation = await SettingProvider.IsTrueAsync(MyERPSettings.Stock.DoNotUseBatchwiseValuation);
        var isPooled = item != null && ((item.HasSerialNo && !item.UseSerialNoWiseValuation) || (doNotUseBatchwiseValuation && item.ValuationMethod == ValuationMethod.WeightedAverage));

        var pooledWhRates = new Dictionary<Guid, decimal>();
        if (isPooled)
        {
            var latestSles = sleQuery
                .Where(s => s.ItemId == batch.ItemId && warehouseIds.Contains(s.WarehouseId) && !s.IsCancelled)
                .OrderByDescending(s => s.PostingDateTime).ThenByDescending(s => s.CreationTime)
                .ToList();

            foreach (var s in latestSles)
            {
                if (!pooledWhRates.ContainsKey(s.WarehouseId))
                {
                    pooledWhRates[s.WarehouseId] = s.ValuationRate;
                }
            }
        }

        var entries = warehouseBalances.Select(w =>
        {
            var reserved = Math.Round(reservedByWarehouse.GetValueOrDefault(w.WarehouseId, 0m), 4);
            var stockVal = w.Value;
            var valRate = w.Qty != 0 ? w.Value / w.Qty : 0m;

            if (isPooled)
            {
                var rate = pooledWhRates.GetValueOrDefault(w.WarehouseId);
                if (rate == 0 && item?.StandardBuyingPrice.HasValue == true)
                    rate = item.StandardBuyingPrice.Value;

                stockVal = Math.Round(w.Qty * rate, 4);
                valRate = Math.Round(rate, 4);
            }

            return new BatchWarehouseBalanceDto
            {
                WarehouseId = w.WarehouseId,
                WarehouseName = warehouseNames.GetValueOrDefault(w.WarehouseId, "Unknown"),
                Quantity = w.Qty,
                StockValue = stockVal,
                ValuationRate = valRate,
                ReservedQuantity = reserved,
                AvailableQuantity = Math.Max(0m, w.Qty - reserved),
            };
        }).OrderByDescending(e => e.Quantity).ToList();

        var totalQty = entries.Sum(e => e.Quantity);
        var totalReserved = entries.Sum(e => e.ReservedQuantity);

        return new BatchStockBalanceDto
        {
            BatchId = batchId,
            BatchNo = batch.BatchNo,
            ItemId = batch.ItemId,
            TotalQuantity = totalQty,
            TotalValue = entries.Sum(e => e.StockValue),
            TotalReservedQuantity = totalReserved,
            TotalAvailableQuantity = Math.Max(0m, totalQty - totalReserved),
            WarehouseBalances = entries,
        };
    }

    /// <summary>
    /// Stock ledger entries for a specific batch (movement history).
    /// ERPNext equivalent: Stock Ledger filtered by batch_no showing all movements.
    /// </summary>
    /// <summary>
    /// Traces which customers received a specific batch via delivery notes/sales invoices.
    /// Critical for product recalls and food safety compliance (Malaysia HACCP/GMP).
    /// Per ERPNext serial_batch_traceability report: traces batch → DN → Customer.
    /// </summary>
    public async Task<BatchTraceabilityDto> GetTraceabilityAsync(Guid batchId)
    {
        var batch = await _repository.GetAsync(batchId);

        var sleQuery = await _sleRepository.GetQueryableAsync();

        // Find all outward movements for this batch (deliveries to customers)
        var outwardEntries = sleQuery
            .Where(s => s.BatchId == batchId && !s.IsCancelled && s.QuantityChange < 0)
            .OrderByDescending(s => s.PostingDateTime)
            .ToList();

        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.Customer, Guid>>();

        // Resolve delivery notes and customers
        var dnIds = outwardEntries
            .Where(e => e.VoucherType == "DeliveryNote" && e.VoucherId.HasValue)
            .Select(e => e.VoucherId!.Value)
            .Distinct().ToList();
        var dns = dnIds.Count > 0
            ? (await dnRepo.GetQueryableAsync())
                .Where(d => dnIds.Contains(d.Id))
                .Select(d => new { d.Id, d.CustomerId, d.DeliveryNumber, d.PostingDate })
                .ToList()
            : new();

        var customerIds = dns.Select(d => d.CustomerId).Distinct().ToList();
        var customerNames = customerIds.Count > 0
            ? (await customerRepo.GetQueryableAsync())
                .Where(c => customerIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Name })
                .ToList()
                .ToDictionary(c => c.Id, c => c.Name)
            : new Dictionary<Guid, string>();

        var dnMap = dns.ToDictionary(d => d.Id);

        var deliveries = outwardEntries
            .Where(e => e.VoucherType == "DeliveryNote" && e.VoucherId.HasValue && dnMap.ContainsKey(e.VoucherId!.Value))
            .Select(e =>
            {
                var dn = dnMap[e.VoucherId!.Value];
                return new BatchDeliveryTraceDto
                {
                    DeliveryNoteId = dn.Id,
                    DeliveryNumber = dn.DeliveryNumber,
                    DeliveryDate = dn.PostingDate,
                    CustomerId = dn.CustomerId,
                    CustomerName = customerNames.GetValueOrDefault(dn.CustomerId, "Unknown"),
                    QuantityDelivered = Math.Abs(e.QuantityChange),
                    WarehouseId = e.WarehouseId,
                };
            })
            .ToList();

        // Group by customer for summary
        var customerSummary = deliveries
            .GroupBy(d => d.CustomerId)
            .Select(g => new BatchCustomerSummaryDto
            {
                CustomerId = g.Key,
                CustomerName = g.First().CustomerName,
                TotalQuantity = g.Sum(d => d.QuantityDelivered),
                DeliveryCount = g.Count(),
                FirstDeliveryDate = g.Min(d => d.DeliveryDate),
                LastDeliveryDate = g.Max(d => d.DeliveryDate),
            })
            .OrderByDescending(c => c.TotalQuantity)
            .ToList();

        return new BatchTraceabilityDto
        {
            BatchId = batchId,
            BatchNo = batch.BatchNo,
            ItemId = batch.ItemId,
            ManufacturingDate = batch.ManufacturingDate,
            ExpiryDate = batch.ExpiryDate,
            TotalProduced = outwardEntries.Count > 0
                ? sleQuery.Where(s => s.BatchId == batchId && !s.IsCancelled && s.QuantityChange > 0).Sum(s => s.QuantityChange)
                : 0,
            TotalDelivered = deliveries.Sum(d => d.QuantityDelivered),
            CustomerCount = customerSummary.Count,
            Deliveries = deliveries,
            CustomerSummary = customerSummary,
        };
    }

    public async Task<BatchMovementHistoryDto> GetMovementHistoryAsync(Guid batchId, int maxEntries = 50)
    {
        var batch = await _repository.GetAsync(batchId);

        var sleQuery = await _sleRepository.GetQueryableAsync();
        var warehouseQuery = await _warehouseRepository.GetQueryableAsync();

        var entries = sleQuery
            .Where(s => s.BatchId == batchId && !s.IsCancelled)
            .OrderByDescending(s => s.PostingDateTime)
            .ThenByDescending(s => s.CreationTime)
            .Take(maxEntries)
            .ToList();

        var warehouseIds = entries.Select(e => e.WarehouseId).Distinct().ToList();
        var warehouseNames = warehouseQuery
            .Where(w => warehouseIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Name })
            .ToList()
            .ToDictionary(w => w.Id, w => w.Name);

        return new BatchMovementHistoryDto
        {
            BatchId = batchId,
            BatchNo = batch.BatchNo,
            Entries = entries.Select(e => new BatchMovementEntryDto
            {
                Id = e.Id,
                PostingDate = e.PostingDate,
                WarehouseId = e.WarehouseId,
                WarehouseName = warehouseNames.GetValueOrDefault(e.WarehouseId, "Unknown"),
                QuantityChange = e.QuantityChange,
                ValuationRate = e.ValuationRate,
                VoucherType = e.VoucherType,
                VoucherId = e.VoucherId,
                IsInward = e.QuantityChange > 0,
            }).ToList(),
        };
    }

    /// <summary>
    /// Splits an existing batch by generating a new Batch entity and a Repack Stock Entry
    /// to transfer the split quantity at the specified warehouse (Gotcha #5992).
    /// </summary>
    [Authorize(MyERPPermissions.Items.Edit)]
    public async Task<SplitBatchResultDto> SplitBatchAsync(SplitBatchDto input)
    {
        if (input.SplitQuantity <= 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Split quantity must be greater than zero.");
        }

        var sourceBatch = await _repository.GetAsync(input.SourceBatchId);
        if (sourceBatch.IsDisabled || sourceBatch.IsCancelled)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Source batch {sourceBatch.BatchNo} is {(sourceBatch.IsCancelled ? "cancelled" : "disabled")}.");
        }

        var warehouse = await _warehouseRepository.GetAsync(input.WarehouseId);
        if (warehouse.IsGroup)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock)
                .WithData("warehouseName", warehouse.Name)
                .WithData("detail", $"Group warehouse '{warehouse.Name}' cannot be used in stock transactions.");
        }

        // Verify available stock in the specified warehouse
        var sleQuery = await _sleRepository.GetQueryableAsync();
        var availableQty = sleQuery
            .Where(s => s.BatchId == input.SourceBatchId && s.WarehouseId == input.WarehouseId && !s.IsCancelled)
            .Sum(s => (decimal?)s.QuantityChange) ?? 0m;

        if (availableQty < input.SplitQuantity)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                .WithData("available", availableQty)
                .WithData("required", input.SplitQuantity);
        }

        // Check if target batch number already exists for this item
        var batchQuery = await _repository.GetQueryableAsync();
        var batchExists = batchQuery.Any(b => b.ItemId == sourceBatch.ItemId && b.BatchNo == input.NewBatchNo);
        if (batchExists)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("batchNo", input.NewBatchNo);
        }

        // Create new batch inheriting source attributes
        var splitBatchId = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var splitTenantId = sourceBatch.TenantId ?? (LazyServiceProvider != null ? CurrentTenant.Id : null);
        var newBatch = new Batch(splitBatchId, sourceBatch.ItemId, input.NewBatchNo, tenantId: splitTenantId)
        {
            ManufacturingDate = sourceBatch.ManufacturingDate,
            ExpiryDate = sourceBatch.ExpiryDate,
            ShelfLifeInDays = sourceBatch.ShelfLifeInDays,
            SupplierBatchNo = sourceBatch.SupplierBatchNo,
            Description = input.Description ?? $"Split from {sourceBatch.BatchNo}",
        };
        await _repository.InsertAsync(newBatch, autoSave: true);

        // Generate Repack Stock Entry
        var createEntryDto = new CreateStockEntryDto
        {
            CompanyId = warehouse.CompanyId,
            EntryType = StockEntryType.Repack,
            PostingDate = MalaysiaTime.Now,
            Notes = $"Split batch {sourceBatch.BatchNo} into {newBatch.BatchNo}",
            Items = new List<CreateStockEntryItemDto>
            {
                new()
                {
                    ItemId = sourceBatch.ItemId,
                    SourceWarehouseId = input.WarehouseId,
                    Quantity = input.SplitQuantity,
                    IsFinishedItem = false,
                    BatchId = sourceBatch.Id,
                },
                new()
                {
                    ItemId = sourceBatch.ItemId,
                    TargetWarehouseId = input.WarehouseId,
                    Quantity = input.SplitQuantity,
                    IsFinishedItem = true,
                    BatchId = newBatch.Id,
                }
            }
        };

        var createdEntry = await _stockEntryAppService.CreateAsync(createEntryDto);
        await _stockEntryAppService.SubmitAsync(createdEntry.Id);
        await _stockEntryAppService.PostAsync(createdEntry.Id);
        await LogDocumentActivityAsync(sourceBatch, "Split", "Active", "Active", $"Split {input.SplitQuantity:N2} from Batch {sourceBatch.BatchNo} into {newBatch.BatchNo}");

        return new SplitBatchResultDto
        {
            NewBatchId = newBatch.Id,
            NewBatchNo = newBatch.BatchNo,
            StockEntryId = createdEntry.Id,
            StockEntryNumber = createdEntry.EntryNumber,
        };
    }

    /// <summary>
    /// Moves batch stock from source warehouse to target warehouse via Material Transfer Stock Entry (Gotcha #5992).
    /// </summary>
    [Authorize(MyERPPermissions.Items.Edit)]
    public async Task<MoveBatchResultDto> MoveBatchAsync(MoveBatchDto input)
    {
        if (input.Quantity <= 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Move quantity must be greater than zero.");
        }

        if (input.SourceWarehouseId == input.TargetWarehouseId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Source and target warehouses cannot be identical.");
        }

        var batch = await _repository.GetAsync(input.BatchId);
        if (batch.IsDisabled || batch.IsCancelled)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Batch {batch.BatchNo} is {(batch.IsCancelled ? "cancelled" : "disabled")}.");
        }

        var sourceWarehouse = await _warehouseRepository.GetAsync(input.SourceWarehouseId);
        var targetWarehouse = await _warehouseRepository.GetAsync(input.TargetWarehouseId);

        if (sourceWarehouse.IsGroup)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock)
                .WithData("warehouseName", sourceWarehouse.Name)
                .WithData("detail", $"Group warehouse '{sourceWarehouse.Name}' cannot be used in stock transactions.");
        }

        if (targetWarehouse.IsGroup)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock)
                .WithData("warehouseName", targetWarehouse.Name)
                .WithData("detail", $"Group warehouse '{targetWarehouse.Name}' cannot be used in stock transactions.");
        }

        if (sourceWarehouse.CompanyId != targetWarehouse.CompanyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Source and target warehouses must belong to the same company.");
        }

        // Verify available stock in source warehouse
        var sleQuery = await _sleRepository.GetQueryableAsync();
        var availableQty = sleQuery
            .Where(s => s.BatchId == input.BatchId && s.WarehouseId == input.SourceWarehouseId && !s.IsCancelled)
            .Sum(s => (decimal?)s.QuantityChange) ?? 0m;

        if (availableQty < input.Quantity)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                .WithData("available", availableQty)
                .WithData("required", input.Quantity);
        }

        // Generate Material Transfer Stock Entry
        var createEntryDto = new CreateStockEntryDto
        {
            CompanyId = sourceWarehouse.CompanyId,
            EntryType = StockEntryType.MaterialTransfer,
            PostingDate = MalaysiaTime.Now,
            Notes = input.Description ?? $"Move batch {batch.BatchNo} from {sourceWarehouse.Name} to {targetWarehouse.Name}",
            Items = new List<CreateStockEntryItemDto>
            {
                new()
                {
                    ItemId = batch.ItemId,
                    SourceWarehouseId = input.SourceWarehouseId,
                    TargetWarehouseId = input.TargetWarehouseId,
                    Quantity = input.Quantity,
                    BatchId = batch.Id,
                }
            }
        };

        var createdEntry = await _stockEntryAppService.CreateAsync(createEntryDto);
        await _stockEntryAppService.SubmitAsync(createdEntry.Id);
        await _stockEntryAppService.PostAsync(createdEntry.Id);
        await LogDocumentActivityAsync(batch, "Moved", "Active", "Active", $"Moved {input.Quantity:N2} of Batch {batch.BatchNo} from {sourceWarehouse.Name} to {targetWarehouse.Name}");

        return new MoveBatchResultDto
        {
            BatchId = batch.Id,
            StockEntryId = createdEntry.Id,
            StockEntryNumber = createdEntry.EntryNumber,
        };
    }

    private async Task LogDocumentActivityAsync(Batch batch, string action, string fromStatus, string toStatus, string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        var id = LazyServiceProvider?.LazyGetService<Volo.Abp.Guids.IGuidGenerator>()?.Create() ?? Guid.NewGuid();
        var userId = LazyServiceProvider?.LazyGetService<Volo.Abp.Users.ICurrentUser>()?.Id;
        var tenantId = LazyServiceProvider?.LazyGetService<Volo.Abp.MultiTenancy.ICurrentTenant>()?.Id;
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            id, "Batch", batch.Id, action, Guid.Empty,
            batch.BatchNo, fromStatus, toStatus, userId, description, tenantId));
    }

    /// <summary>
    /// Returns available batch stock filtered by company, item, and warehouse.
    /// Per ERPNext PR #58065 / #57995 (available_batch_report): filters strictly by company to prevent cross-company leakage.
    /// Also incorporates active stock reservation entries per ERPNext PR #59008 / commit 000dcfc23d and auto-batch logic.
    /// </summary>
    public async Task<List<AvailableBatchItemDto>> GetAvailableBatchesAsync(GetAvailableBatchesDto input)
    {
        var sleQuery = await _sleRepository.GetQueryableAsync();
        var warehouseQuery = await _warehouseRepository.GetQueryableAsync();
        var batchQuery = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
        {
            var companyWarehouseIds = warehouseQuery
                .Where(w => w.CompanyId == input.CompanyId.Value)
                .Select(w => w.Id)
                .ToList();
            sleQuery = sleQuery.Where(s => s.BatchId.HasValue && companyWarehouseIds.Contains(s.WarehouseId) && !s.IsCancelled);
        }
        else
        {
            sleQuery = sleQuery.Where(s => s.BatchId.HasValue && !s.IsCancelled);
        }

        HashSet<Guid>? targetWarehouseIds = null;
        if (input.WarehouseId.HasValue)
        {
            var allWarehouses = warehouseQuery.ToList();
            targetWarehouseIds = HierarchyTreeHelper.ExpandDescendantIds(
                input.WarehouseId.Value, allWarehouses, w => w.Id, w => w.ParentWarehouseId);
            sleQuery = sleQuery.Where(s => targetWarehouseIds.Contains(s.WarehouseId));
        }

        if (input.ItemId.HasValue)
            sleQuery = sleQuery.Where(s => s.ItemId == input.ItemId.Value);

        // Apply ToDate end-of-day cutoff even for today per ERPNext PR #60757 & #66255
        if (input.ToDate.HasValue)
        {
            var cutoffExclusive = input.ToDate.Value.Date.AddDays(1);
            sleQuery = sleQuery.Where(s => s.PostingDate < cutoffExclusive);
        }

        var batchBalances = sleQuery
            .GroupBy(s => new { s.BatchId, s.WarehouseId, s.ItemId })
            .Select(g => new { g.Key.BatchId, g.Key.WarehouseId, g.Key.ItemId, Qty = g.Sum(s => s.QuantityChange) })
            .Where(g => g.Qty > 0)
            .ToList();

        if (!batchBalances.Any()) return new List<AvailableBatchItemDto>();

        var today = (input.ToDate ?? MalaysiaTime.Now).Date;
        var batchIds = batchBalances.Select(b => b.BatchId!.Value).Distinct().ToList();
        var batches = batchQuery.Where(b => batchIds.Contains(b.Id))
            .Select(b => new { b.Id, b.BatchNo, b.ExpiryDate, b.IsDisabled, b.IsCancelled })
            // Per ERPNext PR #65211 / commit 173ca23551: count disabled batches in stock-level batch queries
            .Where(b => !b.IsCancelled && (input.ForStockLevels || (!b.IsDisabled && (!b.ExpiryDate.HasValue || b.ExpiryDate.Value.Date >= today))))
            .ToDictionary(b => b.Id);

        if (batches.Count == 0) return new List<AvailableBatchItemDto>();
        var availableBatchIds = batches.Keys.ToHashSet();

        var warehouseIds = batchBalances.Select(b => b.WarehouseId).Distinct().ToList();
        var warehouses = warehouseQuery.Where(w => warehouseIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Name })
            .ToDictionary(w => w.Id, w => w.Name);

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var itemIds = batchBalances.Select(b => b.ItemId).Distinct().ToList();
        var itemQuery = await itemRepo.GetQueryableAsync();
        var items = itemQuery.Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.ItemName })
            .ToDictionary(i => i.Id, i => i.ItemName);

        // Query active reserved stock (PR #59008 / commit 000dcfc23d & serial_and_batch_bundle.get_reserved_batches_for_sre)
        var reservedMap = new Dictionary<(Guid WarehouseId, Guid BatchId), decimal>();
        if (!input.IgnoreReservedStock)
        {
            var sreRepo = LazyServiceProvider.LazyGetService<IRepository<StockReservationEntry, Guid>>();
            if (sreRepo != null)
            {
                var sreQuery = await sreRepo.GetQueryableAsync();
                sreQuery = sreQuery.Where(s => s.Status == DocumentStatus.Submitted
                    && (s.ReservedQty - s.DeliveredQty - s.TransferredQty - s.ConsumedQty) > 0);

                if (input.CompanyId.HasValue)
                    sreQuery = sreQuery.Where(s => s.CompanyId == input.CompanyId.Value);
                if (targetWarehouseIds != null)
                    sreQuery = sreQuery.Where(s => targetWarehouseIds.Contains(s.WarehouseId));
                if (input.ItemId.HasValue)
                    sreQuery = sreQuery.Where(s => s.ItemId == input.ItemId.Value);
                if (input.ToDate.HasValue)
                {
                    var cutoffTime = input.ToDate.Value.Date.AddDays(1);
                    sreQuery = sreQuery.Where(s => s.CreationTime < cutoffTime);
                }

                var sres = sreQuery.ToList();

                // Resolve active non-cancelled bundles first so SREs carrying both BatchId and SerialAndBatchBundleId
                // are not double-counted (ERPNext commit 8cf7652623).
                var bundleIds = sres
                    .Where(s => s.SerialAndBatchBundleId.HasValue)
                    .Select(s => s.SerialAndBatchBundleId!.Value)
                    .Distinct()
                    .ToList();

                var bundleLookup = new Dictionary<Guid, SerialAndBatchBundle>();
                if (bundleIds.Count > 0)
                {
                    var bundleRepo = LazyServiceProvider.LazyGetService<IRepository<SerialAndBatchBundle, Guid>>();
                    if (bundleRepo != null)
                    {
                        var bundleQuery = await bundleRepo.GetQueryableAsync();
                        var bundles = bundleQuery.Where(b => bundleIds.Contains(b.Id) && !b.IsCancelled).ToList();
                        bundleLookup = bundles.ToDictionary(b => b.Id);
                    }
                }

                // 1) Direct BatchId reservations (only for available, non-expired batches per ERPNext 6caabeb477 / 73c5f3a6b4;
                // skip SREs already represented by a SerialAndBatchBundle per commit 8cf7652623)
                foreach (var sre in sres.Where(s => s.BatchId.HasValue
                    && availableBatchIds.Contains(s.BatchId!.Value)
                    && (!s.SerialAndBatchBundleId.HasValue || !bundleLookup.ContainsKey(s.SerialAndBatchBundleId.Value))))
                {
                    var key = (sre.WarehouseId, sre.BatchId!.Value);
                    var activeReserved = Math.Max(0m, sre.ReservedQty - sre.DeliveredQty - sre.TransferredQty - sre.ConsumedQty);
                    reservedMap[key] = reservedMap.GetValueOrDefault(key, 0m) + activeReserved;
                }

                // 2) Bundle-based reservations
                if (bundleLookup.Count > 0)
                {
                    foreach (var sre in sres.Where(s => s.SerialAndBatchBundleId.HasValue))
                    {
                        if (bundleLookup.TryGetValue(sre.SerialAndBatchBundleId!.Value, out var bundle))
                        {
                            var totalBundleQty = Math.Abs(bundle.TotalQty) > 0 ? Math.Abs(bundle.TotalQty) : bundle.Entries.Sum(e => e.Qty);
                            var unfulfilledSre = Math.Max(0m, sre.ReservedQty - sre.DeliveredQty - sre.TransferredQty - sre.ConsumedQty);
                            var ratio = totalBundleQty > 0 ? Math.Min(1m, unfulfilledSre / totalBundleQty) : 1m;

                            foreach (var entry in bundle.Entries.Where(e => e.BatchId.HasValue && availableBatchIds.Contains(e.BatchId!.Value)))
                            {
                                var whId = entry.WarehouseId ?? sre.WarehouseId;
                                if (targetWarehouseIds != null && !targetWarehouseIds.Contains(whId))
                                    continue;
                                var key = (whId, entry.BatchId!.Value);
                                var entryReserved = entry.Qty * ratio;
                                reservedMap[key] = reservedMap.GetValueOrDefault(key, 0m) + entryReserved;
                            }
                        }
                    }
                }
            }

            // 3) Unconsolidated POS Invoice batch reservations filtered by warehouse and batch
            // Per ERPNext commits 39e0571409 / 1cf758a36f and PR #70644 (count POS batch reservation in stock UOM).
            var siRepo = LazyServiceProvider?.LazyGetService<IRepository<SalesInvoice, Guid>>();
            var posBundleRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialAndBatchBundle, Guid>>();
            if (siRepo != null)
            {
                var siQuery = await siRepo.GetQueryableAsync();
                siQuery = siQuery.Where(si => si.IsPos
                    && !si.ConsolidatedSalesInvoiceId.HasValue
                    && !si.UpdateStock
                    && (si.Status == DocumentStatus.Submitted || si.Status == DocumentStatus.Posted));

                if (input.CompanyId.HasValue)
                    siQuery = siQuery.Where(si => si.CompanyId == input.CompanyId.Value);

                var posInvoices = siQuery.ToList();
                var posInvoiceIds = posInvoices.Select(si => si.Id).ToList();
                if (posInvoiceIds.Count > 0)
                {
                    var bundledInvoiceBatches = new HashSet<(Guid InvoiceId, Guid BatchId)>();

                    if (posBundleRepo != null)
                    {
                        var posBundleQuery = await posBundleRepo.GetQueryableAsync();
                        var posBundles = posBundleQuery
                            .Where(b => !b.IsCancelled
                                && posInvoiceIds.Contains(b.VoucherId)
                                && (b.VoucherType == "PosInvoice" || b.VoucherType == "SalesInvoice"))
                            .WhereIf(input.ItemId.HasValue, b => b.ItemId == input.ItemId!.Value)
                            .ToList();

                        foreach (var posBundle in posBundles)
                        {
                            foreach (var entry in posBundle.Entries.Where(e => e.BatchId.HasValue && availableBatchIds.Contains(e.BatchId!.Value)))
                            {
                                var whId = entry.WarehouseId ?? posBundle.WarehouseId;
                                if (whId == Guid.Empty)
                                    continue;
                                if (targetWarehouseIds != null && !targetWarehouseIds.Contains(whId))
                                    continue;

                                var key = (whId, entry.BatchId!.Value);
                                reservedMap[key] = reservedMap.GetValueOrDefault(key, 0m) + Math.Abs(entry.Qty);
                                bundledInvoiceBatches.Add((posBundle.VoucherId, entry.BatchId!.Value));
                            }
                        }
                    }

                    // Direct batch-tracked POS invoice items without a SerialAndBatchBundle (PR #70644: use StockQty in stock UOM)
                    foreach (var posInv in posInvoices)
                    {
                        if (!posInv.WarehouseId.HasValue || posInv.WarehouseId.Value == Guid.Empty)
                            continue;

                        var whId = posInv.WarehouseId.Value;
                        if (targetWarehouseIds != null && !targetWarehouseIds.Contains(whId))
                            continue;

                        foreach (var item in posInv.Items)
                        {
                            if (!item.BatchId.HasValue || item.SerialAndBatchBundleId.HasValue)
                                continue;
                            if (!availableBatchIds.Contains(item.BatchId.Value))
                                continue;
                            if (input.ItemId.HasValue && item.ItemId != input.ItemId.Value)
                                continue;
                            if (bundledInvoiceBatches.Contains((posInv.Id, item.BatchId.Value)))
                                continue;

                            var stockQty = posInv.IsReturn ? -Math.Abs(item.StockQty) : item.StockQty;
                            var key = (whId, item.BatchId.Value);
                            reservedMap[key] = reservedMap.GetValueOrDefault(key, 0m) + stockQty;
                        }
                    }
                }
            }
        }

        var list = batchBalances
            .Where(b => batches.ContainsKey(b.BatchId!.Value))
            .Select(b =>
            {
                var batch = batches[b.BatchId!.Value];
                var reserved = Math.Round(reservedMap.GetValueOrDefault((b.WarehouseId, b.BatchId!.Value), 0m), 4);
                return new AvailableBatchItemDto
                {
                    BatchId = b.BatchId!.Value,
                    BatchNo = batch.BatchNo,
                    ItemId = b.ItemId,
                    ItemName = items.GetValueOrDefault(b.ItemId),
                    WarehouseId = b.WarehouseId,
                    WarehouseName = warehouses.GetValueOrDefault(b.WarehouseId, "Unknown"),
                    BalanceQuantity = b.Qty,
                    ReservedQuantity = reserved,
                    AvailableQuantity = Math.Max(0m, b.Qty - reserved),
                    ExpiryDate = batch.ExpiryDate,
                    IsExpired = batch.ExpiryDate.HasValue && batch.ExpiryDate.Value.Date < today,
                };
            })
            .Where(item => item.AvailableQuantity > 0)
            .ToList();

        // Per ERPNext commit 199cae9496, PR #60120, & PR #66306:
        // Subtract stock qty of same-document rows from batch availability, rounding each row's qty
        // to the Serial and Batch Entry precision (4dp) so unrounded fractional UOM conversions don't leave negative batch stock.
        const int entryQtyPrecision = 4;
        if (input.SameDocumentBatchQuantities != null && input.SameDocumentBatchQuantities.Count > 0)
        {
            var whGrouped = input.SameDocumentBatchQuantities
                .Where(x => x.WarehouseId.HasValue)
                .GroupBy(x => (x.BatchId, WarehouseId: x.WarehouseId!.Value))
                .ToDictionary(g => g.Key, g => g.Sum(x => Math.Round(x.StockQty, entryQtyPrecision, MidpointRounding.AwayFromZero)));

            var globalGrouped = input.SameDocumentBatchQuantities
                .Where(x => !x.WarehouseId.HasValue)
                .GroupBy(x => x.BatchId)
                .ToDictionary(g => g.Key, g => g.Sum(x => Math.Round(x.StockQty, entryQtyPrecision, MidpointRounding.AwayFromZero)));

            foreach (var item in list)
            {
                var consumedQty = 0m;
                if (whGrouped.TryGetValue((item.BatchId, item.WarehouseId), out var whConsumed))
                {
                    consumedQty += whConsumed;
                }
                if (globalGrouped.TryGetValue(item.BatchId, out var gConsumed))
                {
                    consumedQty += gConsumed;
                }

                if (consumedQty > 0)
                {
                    item.AvailableQuantity = Math.Round(item.AvailableQuantity - consumedQty, entryQtyPrecision, MidpointRounding.AwayFromZero);
                }
            }

            list = list.Where(item => item.AvailableQuantity > 0).ToList();
        }

        return list
            .OrderBy(b => b.ExpiryDate == null)
            .ThenBy(b => b.ExpiryDate)
            .ThenBy(b => b.BatchNo)
            .ToList();
    }

    /// <summary>
    /// Returns the first batch in FIFO/expiry order that can cover the full required quantity.
    /// Per ERPNext PR #58668 / commit 9261c9b47f:
    /// Assign batch_no only when the first batch covers the full qty. If no single batch covers the qty,
    /// return null so the system doesn't bind a partial batch that later causes negative stock errors.
    /// Also per commit 199cae9496: subtract stock qty of same-document rows.
    /// </summary>
    public async Task<AvailableBatchItemDto?> GetBatchCoveringQuantityAsync(AutoPickBatchDto input)
    {
        if (input.RequiredStockQty <= 0)
            return null;

        var availableBatches = await GetAvailableBatchesAsync(new GetAvailableBatchesDto
        {
            CompanyId = input.CompanyId,
            ItemId = input.ItemId,
            WarehouseId = input.WarehouseId,
            SameDocumentBatchQuantities = input.SameDocumentBatchQuantities,
        });

        // Exclude expired batches
        var validBatches = availableBatches.Where(b => !b.IsExpired).ToList();

        var roundedRequiredQty = Math.Round(input.RequiredStockQty, 4, MidpointRounding.AwayFromZero);
        var effectiveRequiredQty = roundedRequiredQty > 0m ? roundedRequiredQty : input.RequiredStockQty;

        var firstBatch = validBatches.FirstOrDefault();
        if (firstBatch != null && firstBatch.AvailableQuantity >= effectiveRequiredQty)
        {
            return firstBatch;
        }

        return null;
    }

    /// <summary>
    /// Auto-picks batches for multiple document rows sequentially, preventing identical batch
    /// allocation when multiple rows require stock from the same item and warehouse.
    /// Per ERPNext PR #60120 (commits d148eeebfd, 79d66532e2, bd1fa04508) and PR #66306.
    /// </summary>
    public async Task<List<AutoPickedBatchAllocationDto>> AutoPickBatchesForDocumentAsync(AutoPickBatchesForDocumentDto input)
    {
        var result = new List<AutoPickedBatchAllocationDto>();
        var cumulativeExclusions = new List<ExcludedBatchQtyDto>();

        // Pre-fetch batch nos for rows with preselected batches
        var preselectedBatchIds = input.Rows
            .Where(r => r.PreselectedBatchId.HasValue)
            .Select(r => r.PreselectedBatchId!.Value)
            .Distinct()
            .ToList();

        var batchNoMap = new Dictionary<Guid, string>();
        if (preselectedBatchIds.Any())
        {
            var batchQuery = await _repository.GetQueryableAsync();
            batchNoMap = batchQuery
                .Where(b => preselectedBatchIds.Contains(b.Id))
                .Select(b => new { b.Id, b.BatchNo })
                .ToDictionary(b => b.Id, b => b.BatchNo);
        }

        // 1. Pre-register all rows with preselected batch or SerialAndBatchBundle (PR #66306)
        foreach (var row in input.Rows.Where(r => r.PreselectedBatchId.HasValue && r.RequiredStockQty > 0))
        {
            cumulativeExclusions.Add(new ExcludedBatchQtyDto
            {
                BatchId = row.PreselectedBatchId!.Value,
                WarehouseId = row.WarehouseId,
                StockQty = Math.Round(row.RequiredStockQty, 4, MidpointRounding.AwayFromZero),
            });
        }

        var bundleRows = input.Rows
            .Where(r => !r.PreselectedBatchId.HasValue && r.SerialAndBatchBundleId.HasValue)
            .ToList();
        if (bundleRows.Any())
        {
            var bundleRepo = _bundleRepository ?? LazyServiceProvider?.LazyGetService<IRepository<SerialAndBatchBundle, Guid>>();
            if (bundleRepo != null)
            {
                var bundleIds = bundleRows.Select(r => r.SerialAndBatchBundleId!.Value).Distinct().ToList();
                var bundleQuery = await bundleRepo.WithDetailsAsync(b => b.Entries);
                var bundleMap = bundleQuery
                    .Where(b => bundleIds.Contains(b.Id))
                    .ToDictionary(b => b.Id);

                foreach (var row in bundleRows)
                {
                    if (!bundleMap.TryGetValue(row.SerialAndBatchBundleId!.Value, out var bundle))
                        continue;

                    foreach (var entry in bundle.Entries.Where(e => e.BatchId.HasValue && e.Qty != 0m))
                    {
                        cumulativeExclusions.Add(new ExcludedBatchQtyDto
                        {
                            BatchId = entry.BatchId!.Value,
                            WarehouseId = row.WarehouseId,
                            StockQty = Math.Round(Math.Abs(entry.Qty), 4, MidpointRounding.AwayFromZero),
                        });
                    }
                }
            }
        }

        // 2. Iterate through rows in order
        foreach (var row in input.Rows)
        {
            if (row.PreselectedBatchId.HasValue)
            {
                result.Add(new AutoPickedBatchAllocationDto
                {
                    RowId = row.RowId,
                    ItemId = row.ItemId,
                    WarehouseId = row.WarehouseId,
                    BatchId = row.PreselectedBatchId,
                    BatchNo = batchNoMap.GetValueOrDefault(row.PreselectedBatchId.Value),
                    AllocatedQty = row.RequiredStockQty,
                });
                continue;
            }

            if (row.SerialAndBatchBundleId.HasValue)
            {
                result.Add(new AutoPickedBatchAllocationDto
                {
                    RowId = row.RowId,
                    ItemId = row.ItemId,
                    WarehouseId = row.WarehouseId,
                    BatchId = null,
                    BatchNo = null,
                    AllocatedQty = row.RequiredStockQty,
                });
                continue;
            }

            if (row.RequiredStockQty <= 0)
            {
                result.Add(new AutoPickedBatchAllocationDto
                {
                    RowId = row.RowId,
                    ItemId = row.ItemId,
                    WarehouseId = row.WarehouseId,
                    BatchId = null,
                    BatchNo = null,
                    AllocatedQty = 0,
                });
                continue;
            }

            var picked = await GetBatchCoveringQuantityAsync(new AutoPickBatchDto
            {
                CompanyId = input.CompanyId,
                ItemId = row.ItemId,
                WarehouseId = row.WarehouseId,
                RequiredStockQty = row.RequiredStockQty,
                SameDocumentBatchQuantities = cumulativeExclusions.ToList(),
            });

            if (picked != null)
            {
                result.Add(new AutoPickedBatchAllocationDto
                {
                    RowId = row.RowId,
                    ItemId = row.ItemId,
                    WarehouseId = row.WarehouseId,
                    BatchId = picked.BatchId,
                    BatchNo = picked.BatchNo,
                    AllocatedQty = row.RequiredStockQty,
                });

                cumulativeExclusions.Add(new ExcludedBatchQtyDto
                {
                    BatchId = picked.BatchId,
                    WarehouseId = row.WarehouseId,
                    StockQty = Math.Round(row.RequiredStockQty, 4, MidpointRounding.AwayFromZero),
                });
            }
            else
            {
                result.Add(new AutoPickedBatchAllocationDto
                {
                    RowId = row.RowId,
                    ItemId = row.ItemId,
                    WarehouseId = row.WarehouseId,
                    BatchId = null,
                    BatchNo = null,
                    AllocatedQty = 0,
                });
            }
        }

        return result;
    }

    /// <summary>
    /// Returns the hierarchical tree of batches split from parent batches.
    /// Per ERPNext PR #58530 / commit 0223223385 (Batch Split Tree report).
    /// </summary>
    public async Task<List<BatchSplitTreeNodeDto>> GetBatchSplitTreeAsync(GetBatchSplitTreeDto input)
    {
        var batchQuery = (await _repository.GetQueryableAsync()).Where(b => !b.IsCancelled);

        List<Batch> rootBatches;
        if (input.BatchId.HasValue)
        {
            var singleBatch = await _repository.FindAsync(input.BatchId.Value);
            if (singleBatch == null || singleBatch.IsCancelled) return new List<BatchSplitTreeNodeDto>();
            rootBatches = new List<Batch> { singleBatch };
        }
        else
        {
            // Roots are batches with no ParentBatchId that have children
            var parentBatchIdsWithChildren = batchQuery
                .Where(b => b.ParentBatchId.HasValue)
                .Select(b => b.ParentBatchId!.Value)
                .Distinct()
                .ToList();

            var rootsQuery = batchQuery.Where(b => !b.ParentBatchId.HasValue && parentBatchIdsWithChildren.Contains(b.Id));
            if (input.ItemId.HasValue)
            {
                rootsQuery = rootsQuery.Where(b => b.ItemId == input.ItemId.Value);
            }

            rootBatches = rootsQuery.OrderBy(b => b.BatchNo).ToList();
        }

        if (!rootBatches.Any()) return new List<BatchSplitTreeNodeDto>();

        // Load all descendants recursively
        var allBatches = new Dictionary<Guid, Batch>();
        foreach (var root in rootBatches)
        {
            allBatches[root.Id] = root;
        }

        var currentParentIds = rootBatches.Select(b => b.Id).ToList();
        while (currentParentIds.Count > 0)
        {
            var children = batchQuery
                .Where(b => b.ParentBatchId.HasValue && currentParentIds.Contains(b.ParentBatchId.Value))
                .ToList();

            currentParentIds.Clear();
            foreach (var child in children)
            {
                if (allBatches.TryAdd(child.Id, child))
                {
                    currentParentIds.Add(child.Id);
                }
            }
        }

        var batchIds = allBatches.Keys.ToList();

        // Load item details (ItemCode, ItemName, StockUom)
        var itemIds = allBatches.Values.Select(b => b.ItemId).Distinct().ToList();
        var items = new Dictionary<Guid, (string ItemCode, string? ItemName, string? Uom)>();
        var itemRepo = LazyServiceProvider?.LazyGetService<IRepository<Item, Guid>>();
        if (itemRepo != null)
        {
            var itemQuery = await itemRepo.GetQueryableAsync();
            items = itemQuery
                .Where(i => itemIds.Contains(i.Id))
                .Select(i => new { i.Id, i.ItemCode, i.ItemName, i.Uom })
                .ToDictionary(i => i.Id, i => (i.ItemCode, (string?)i.ItemName, (string?)i.Uom));
        }

        // Load SLE stock balances
        var sleQuery = await _sleRepository.GetQueryableAsync();
        var balances = sleQuery
            .Where(s => s.BatchId.HasValue && batchIds.Contains(s.BatchId.Value) && !s.IsCancelled)
            .GroupBy(s => s.BatchId!.Value)
            .Select(g => new { BatchId = g.Key, Qty = g.Sum(s => s.QuantityChange) })
            .ToDictionary(x => x.BatchId, x => x.Qty);

        // Load reference document names (StockEntry, JobCard)
        var stockEntryIds = allBatches.Values
            .Where(b => b.ReferenceDocType == "StockEntry" && b.ReferenceDocId.HasValue)
            .Select(b => b.ReferenceDocId!.Value)
            .Distinct()
            .ToList();

        var stockEntryNames = new Dictionary<Guid, string?>();
        if (stockEntryIds.Count > 0)
        {
            var seRepo = LazyServiceProvider?.LazyGetService<IRepository<StockEntry, Guid>>();
            if (seRepo != null)
            {
                var seQuery = await seRepo.GetQueryableAsync();
                stockEntryNames = seQuery
                    .Where(se => stockEntryIds.Contains(se.Id))
                    .Select(se => new { se.Id, se.EntryNumber })
                    .ToDictionary(se => se.Id, se => (string?)se.EntryNumber);
            }
        }

        var jobCardIds = allBatches.Values
            .Where(b => b.ReferenceDocType == "JobCard" && b.ReferenceDocId.HasValue)
            .Select(b => b.ReferenceDocId!.Value)
            .Distinct()
            .ToList();

        var jobCardNames = new Dictionary<Guid, string?>();
        if (jobCardIds.Count > 0)
        {
            var jcRepo = LazyServiceProvider?.LazyGetService<IRepository<Manufacturing.Entities.JobCard, Guid>>();
            if (jcRepo != null)
            {
                var jcQuery = await jcRepo.GetQueryableAsync();
                jobCardNames = jcQuery
                    .Where(jc => jobCardIds.Contains(jc.Id))
                    .Select(jc => new { jc.Id, CardNumber = jc.Id.ToString() })
                    .ToDictionary(jc => jc.Id, jc => (string?)jc.CardNumber);
            }
        }

        // Group children by ParentBatchId
        var childrenByParent = allBatches.Values
            .Where(b => b.ParentBatchId.HasValue)
            .GroupBy(b => b.ParentBatchId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(b => b.CreationTime).ToList());

        BatchSplitTreeNodeDto BuildNode(Batch batch, int indent)
        {
            items.TryGetValue(batch.ItemId, out var itemInfo);
            var refName = batch.ReferenceDocType switch
            {
                "StockEntry" when batch.ReferenceDocId.HasValue => stockEntryNames.GetValueOrDefault(batch.ReferenceDocId.Value),
                "JobCard" when batch.ReferenceDocId.HasValue => jobCardNames.GetValueOrDefault(batch.ReferenceDocId.Value),
                _ => null
            };

            var node = new BatchSplitTreeNodeDto
            {
                BatchId = batch.Id,
                BatchNo = batch.BatchNo,
                ParentBatchId = batch.ParentBatchId,
                ItemId = batch.ItemId,
                ItemCode = !string.IsNullOrEmpty(itemInfo.ItemCode) ? itemInfo.ItemCode : "Unknown",
                ItemName = itemInfo.ItemName,
                StockUom = itemInfo.Uom,
                BatchQty = balances.GetValueOrDefault(batch.Id, 0m),
                ReferenceDocType = batch.ReferenceDocType,
                ReferenceDocId = batch.ReferenceDocId,
                ReferenceName = refName,
                ManufacturingDate = batch.ManufacturingDate,
                Indent = indent,
            };

            if (childrenByParent.TryGetValue(batch.Id, out var childBatches))
            {
                foreach (var child in childBatches)
                {
                    node.Children.Add(BuildNode(child, indent + 1));
                }
            }

            return node;
        }

        var result = new List<BatchSplitTreeNodeDto>();
        foreach (var root in rootBatches)
        {
            result.Add(BuildNode(root, 0));
        }

        return result;
    }
}

