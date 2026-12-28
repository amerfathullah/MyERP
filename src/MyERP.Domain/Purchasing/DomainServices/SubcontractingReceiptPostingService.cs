using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Purchasing.Entities;
using MyERP.Settings;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Settings;

namespace MyERP.Purchasing.DomainServices;

/// <summary>
/// Posts the stock side of a Subcontracting Receipt and prices its rows from what the ledger took.
/// Per ERPNext subcontracting_controller.update_stock_ledger and
/// subcontracting_receipt.calculate_items_qty_and_amount: raw materials leave the supplier warehouse
/// first, their ledger value plus the supplier's service cost becomes the finished good's cost, and
/// rejected units come in at zero value with their cost carried by the accepted ones.
/// </summary>
public class SubcontractingReceiptPostingService : DomainService
{
    public const string VoucherType = "SubcontractingReceipt";

    private readonly IRepository<StockLedgerEntry, Guid> _sleRepository;
    private readonly IRepository<SubcontractingReceipt, Guid> _receiptRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly StockValuationService _valuationService;
    private readonly BinService _binService;

    public SubcontractingReceiptPostingService(
        IRepository<StockLedgerEntry, Guid> sleRepository,
        IRepository<SubcontractingReceipt, Guid> receiptRepository,
        IRepository<Item, Guid> itemRepository,
        StockValuationService valuationService,
        BinService binService)
    {
        _sleRepository = sleRepository;
        _receiptRepository = receiptRepository;
        _itemRepository = itemRepository;
        _valuationService = valuationService;
        _binService = binService;
    }

    /// <summary>
    /// Writes the ledger and Bin rows of a submitted receipt or return, sets each row's cost and
    /// rate, and returns the values the GL entry is composed from.
    /// </summary>
    public async Task<IReadOnlyList<SubcontractingReceiptGlRow>> PostAsync(
        SubcontractingReceipt receipt,
        SubcontractingOrder order,
        IReadOnlyList<SubcontractingRmConsumption> consumptions)
    {
        await ValidateStockFrozenDateAsync(receipt.CompanyId, receipt.PostingDate);

        var consumed = await PostRawMaterialsAsync(receipt, order, consumptions);
        var finishedRows = receipt.Items.Where(i => !SubcontractingManager.IsSecondaryItem(i)).ToList();
        var consumedByRow = AllocateConsumedValue(receipt, order, finishedRows, consumed);

        SubcontractingReceipt? original = null;
        if (receipt.IsReturn && receipt.ReturnAgainstReceiptId.HasValue)
        {
            original = await _receiptRepository.FindAsync(receipt.ReturnAgainstReceiptId.Value, includeDetails: true);
        }
        else
        {
            await PriceRowsAsync(receipt, order, finishedRows, consumedByRow);
            receipt.RecalculateNetTotal();
        }

        var glRows = new List<SubcontractingReceiptGlRow>();
        foreach (var item in receipt.Items)
        {
            var warehouseId = item.WarehouseId ?? receipt.WarehouseId
                ?? throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse);

            var stockValue = 0m;
            if (item.Qty != 0m)
            {
                var entry = await _valuationService.CreateLedgerEntryAsync(
                    receipt.CompanyId, item.ItemId, warehouseId, receipt.PostingDate,
                    item.Qty, item.Rate, VoucherType, receipt.Id, receipt.TenantId,
                    projectId: item.ProjectId ?? receipt.ProjectId,
                    voucherDetailNo: item.Id);
                stockValue = entry.StockValueDifference;
                await _binService.ApplyStockMovementAsync(
                    item.ItemId, warehouseId, item.Qty, stockValue, receipt.TenantId);
            }

            if (!receipt.IsReturn && item.RejectedQty > 0m && item.RejectedWarehouseId.HasValue)
            {
                var rejected = await _valuationService.CreateLedgerEntryAsync(
                    receipt.CompanyId, item.ItemId, item.RejectedWarehouseId.Value, receipt.PostingDate,
                    item.RejectedQty, 0m, VoucherType, receipt.Id, receipt.TenantId,
                    projectId: item.ProjectId ?? receipt.ProjectId,
                    voucherDetailNo: item.Id);
                await _binService.ApplyStockMovementAsync(
                    item.ItemId, item.RejectedWarehouseId.Value, item.RejectedQty,
                    rejected.StockValueDifference, receipt.TenantId);
            }

            glRows.Add(new SubcontractingReceiptGlRow(
                item.ItemId,
                warehouseId,
                stockValue,
                CalculateServiceCost(receipt, item, original),
                Round(item.Qty * item.Rate),
                item.ExpenseAccountId,
                item.ServiceExpenseAccountId,
                item.CostCenterId,
                item.ProjectId ?? receipt.ProjectId,
                consumedByRow.GetValueOrDefault(item.Id) ?? new List<SubcontractingConsumedValue>()));
        }

        return glRows;
    }

    /// <summary>
    /// Takes a receipt or return off the ledger: marks its entries cancelled, gives Bin back exactly
    /// what they moved, restores the order's consumed qty and revalues what was posted afterwards.
    /// </summary>
    public async Task ReverseAsync(SubcontractingReceipt receipt, SubcontractingOrder order)
    {
        await ValidateStockFrozenDateAsync(receipt.CompanyId, receipt.PostingDate);

        var entries = await _sleRepository.GetListAsync(s =>
            s.VoucherType == VoucherType && s.VoucherId == receipt.Id && !s.IsCancelled);
        if (entries.Count == 0) return;

        var reservations = receipt.IsReturn
            ? null
            : LazyServiceProvider.LazyGetService<StockReservationManager>();

        foreach (var entry in entries)
        {
            entry.IsCancelled = true;
            await _binService.ApplyStockMovementAsync(
                entry.ItemId, entry.WarehouseId, -entry.QuantityChange, -entry.LedgerValue, receipt.TenantId);

            var supplied = FindSuppliedRow(order, entry);
            if (supplied == null) continue;

            // Consumption left the ledger as a negative qty, a return's give-back as a positive one.
            supplied.ConsumedQty = Math.Max(0m, supplied.ConsumedQty + entry.QuantityChange);
            if (reservations != null && entry.QuantityChange < 0m)
            {
                await reservations.RevertSubcontractingConsumptionAsync(
                    order.Id, entry.ItemId, entry.WarehouseId, -entry.QuantityChange, entry.BatchId, supplied.Id);
            }
        }

        await _sleRepository.UpdateManyAsync(entries, autoSave: true);

        foreach (var (itemId, warehouseId) in entries.Select(e => (e.ItemId, e.WarehouseId)).Distinct())
        {
            await _valuationService.RevaluateFromDateAsync(itemId, warehouseId, receipt.PostingDate);
            await EnsureStockStaysPositiveAsync(itemId, warehouseId, receipt.PostingDate);
            await _binService.ResetBinIfNoLedgerEntriesAsync(itemId, warehouseId, _sleRepository, receipt.TenantId);
        }
    }

    /// <summary>
    /// The order's raw material row a ledger entry belongs to, or null for finished goods. Entries
    /// that name no row count for the first one of their item.
    /// </summary>
    public static SubcontractingOrderSuppliedItem? FindSuppliedRow(SubcontractingOrder order, StockLedgerEntry entry) =>
        entry.VoucherDetailNo.HasValue
            ? order.SuppliedItems.FirstOrDefault(s => s.Id == entry.VoucherDetailNo.Value)
            : order.SuppliedItems.FirstOrDefault(s => s.ItemId == entry.ItemId);

    /// <summary>
    /// Prices one finished good row and its secondary rows from the raw material value it consumed.
    /// Per ERPNext: amount = received qty × (raw material + service) − secondary items, carried by
    /// the accepted qty alone.
    /// </summary>
    public static void PriceFinishedGoodRow(
        SubcontractingReceiptItem finishedGood,
        IReadOnlyList<SubcontractingReceiptItem> secondaryRows,
        decimal consumedValue,
        decimal serviceCostPerQty,
        Func<Guid, Guid?, decimal> resolveValuationRate)
    {
        var receivedQty = finishedGood.CostingQty;
        if (receivedQty == 0m) return;

        var costing = SubcontractingManager.CalculateReceiptFinishedGoodAndSecondaryRates(
            finishedGood.Qty,
            receivedQty,
            consumedValue,
            serviceCostPerQty,
            additionalCostPerQty: 0m,
            lcvAmount: 0m,
            secondaryRows.Select(s => new SubcontractingSecondaryRowInput(
                s.Id,
                s.ItemId,
                s.WarehouseId,
                s.Qty,
                s.ValuationType ?? SecondaryItemValuationType.Manual,
                s.CostAllocationPercentage ?? 0m,
                BomSecondaryBaseCost: s.Rate,
                BomSecondaryStockQty: 1m)),
            resolveValuationRate);

        var secondaryCost = 0m;
        foreach (var row in secondaryRows)
        {
            var (rate, amount) = costing.SecondaryRatesByRowId[row.Id];
            row.Rate = rate;
            secondaryCost += amount;
        }

        finishedGood.RmCostPerQty = costing.RmCostPerQty;
        finishedGood.ServiceCostPerQty = serviceCostPerQty;
        finishedGood.SecondaryItemsCostPerQty = Math.Round(secondaryCost / receivedQty, 4, MidpointRounding.AwayFromZero);

        var amountLeft = Math.Max(0m, consumedValue + (serviceCostPerQty * receivedQty) - secondaryCost);
        finishedGood.Rate = finishedGood.Qty > 0m
            ? Math.Round(amountLeft / finishedGood.Qty, 4, MidpointRounding.AwayFromZero)
            : 0m;
    }

    private async Task<List<(Guid? OrderItemId, SubcontractingConsumedValue Value)>> PostRawMaterialsAsync(
        SubcontractingReceipt receipt,
        SubcontractingOrder order,
        IReadOnlyList<SubcontractingRmConsumption> consumptions)
    {
        var result = new List<(Guid?, SubcontractingConsumedValue)>();
        var reservations = receipt.IsReturn
            ? null
            : LazyServiceProvider.LazyGetService<StockReservationManager>();
        var originalEntries = receipt.IsReturn && receipt.ReturnAgainstReceiptId.HasValue
            ? await _sleRepository.GetListAsync(s =>
                s.VoucherType == VoucherType
                && s.VoucherId == receipt.ReturnAgainstReceiptId.Value
                && s.QuantityChange < 0
                && !s.IsCancelled)
            : new List<StockLedgerEntry>();

        // Per ERPNext PR #64070: supplied items first, so a backdated repost revalues them before the
        // finished goods made from them.
        foreach (var rm in consumptions.Where(c => c.ConsumedQty != 0m))
        {
            var supplied = order.SuppliedItems.FirstOrDefault(s => s.Id == rm.SuppliedItemId)
                ?? order.SuppliedItems.FirstOrDefault(s => s.ItemId == rm.ItemId);

            // Company stock must never stand in for material the supplier holds. A return gives back
            // to wherever its receipt took the material from.
            var warehouseId = (receipt.IsReturn ? rm.WarehouseId : null)
                ?? receipt.SupplierWarehouseId
                ?? order.SupplierWarehouseId
                ?? throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse)
                    .WithData("detail", $"Set the Supplier Warehouse of Subcontracting Order {order.OrderNumber}: its raw materials are consumed there.");

            if (supplied != null)
            {
                supplied.ConsumedQty = Math.Max(0m, supplied.ConsumedQty + rm.ConsumedQty);
            }

            if (reservations != null && rm.ConsumedQty > 0m)
            {
                await reservations.ApplySubcontractingConsumptionAsync(
                    order.Id, rm.ItemId, warehouseId, rm.ConsumedQty, rm.BatchId, supplied?.Id);
            }

            // Per ERPNext PR #64951: returned material comes back at the rate it was consumed at.
            var incomingRate = receipt.IsReturn
                ? ResolveConsumedRate(originalEntries, rm, supplied?.Id)
                : 0m;

            var entry = await _valuationService.CreateLedgerEntryAsync(
                receipt.CompanyId, rm.ItemId, warehouseId, receipt.PostingDate,
                -rm.ConsumedQty, incomingRate, VoucherType, receipt.Id, receipt.TenantId,
                batchId: rm.BatchId,
                projectId: receipt.ProjectId,
                voucherDetailNo: supplied?.Id,
                // Per ERPNext PR #64797: return entries carry the row that depends on them
                dependantSleVoucherDetailNo: receipt.IsReturn
                    ? FindFinishedRow(receipt, order, supplied)?.Id ?? supplied?.Id
                    : null);

            await _binService.ApplyStockMovementAsync(
                rm.ItemId, warehouseId, -rm.ConsumedQty, entry.StockValueDifference, receipt.TenantId);

            result.Add((supplied?.SubcontractingOrderItemId, new SubcontractingConsumedValue(
                rm.ItemId, warehouseId, -entry.StockValueDifference, supplied?.ExpenseAccountId, supplied?.CostCenterId)));
        }

        return result;
    }

    private static decimal ResolveConsumedRate(
        List<StockLedgerEntry> originalEntries, SubcontractingRmConsumption rm, Guid? suppliedRowId)
    {
        var entries = originalEntries
            .Where(s => s.ItemId == rm.ItemId && s.VoucherDetailNo == suppliedRowId && s.BatchId == rm.BatchId)
            .ToList();
        if (entries.Count == 0) entries = originalEntries.Where(s => s.ItemId == rm.ItemId && s.BatchId == rm.BatchId).ToList();
        if (entries.Count == 0) entries = originalEntries.Where(s => s.ItemId == rm.ItemId).ToList();

        var qty = entries.Sum(s => Math.Abs(s.QuantityChange));
        return qty > 0m ? entries.Sum(s => Math.Abs(s.StockValueDifference)) / qty : 0m;
    }

    private static SubcontractingReceiptItem? FindFinishedRow(
        SubcontractingReceipt receipt, SubcontractingOrder order, SubcontractingOrderSuppliedItem? supplied)
    {
        var finishedItemId = order.Items.FirstOrDefault(i => i.Id == supplied?.SubcontractingOrderItemId)?.ItemId;
        return receipt.Items.FirstOrDefault(i => i.ItemId == finishedItemId && !SubcontractingManager.IsSecondaryItem(i))
            ?? receipt.Items.FirstOrDefault();
    }

    /// <summary>
    /// Shares each consumed value over the receipt rows of its finished good by received qty. The
    /// last row takes the rounding remainder, so the shares add up to what left the ledger.
    /// </summary>
    private static Dictionary<Guid, List<SubcontractingConsumedValue>> AllocateConsumedValue(
        SubcontractingReceipt receipt,
        SubcontractingOrder order,
        List<SubcontractingReceiptItem> finishedRows,
        List<(Guid? OrderItemId, SubcontractingConsumedValue Value)> consumed)
    {
        var result = new Dictionary<Guid, List<SubcontractingConsumedValue>>();
        // Rejected units on a return take no raw material back, so they carry none of its value.
        var costedRows = finishedRows
            .Where(r => r.CostingQty != 0m
                && !(receipt.IsReturn && SubcontractingManager.IsRejectedSubcontractingReturn(
                    r.ReturnQtyFromRejectedWarehouse, r.WarehouseId, r.RejectedWarehouseId)))
            .ToList();

        foreach (var (orderItemId, value) in consumed)
        {
            var finishedItemId = order.Items.FirstOrDefault(i => i.Id == orderItemId)?.ItemId;
            var rows = finishedItemId.HasValue
                ? costedRows.Where(r => r.ItemId == finishedItemId.Value).ToList()
                : costedRows;
            if (rows.Count == 0) rows = costedRows.Count > 0 ? costedRows : finishedRows;
            if (rows.Count == 0) continue;

            var totalQty = rows.Sum(r => r.CostingQty);
            var left = value.Amount;
            for (var i = 0; i < rows.Count; i++)
            {
                var share = i == rows.Count - 1 || totalQty == 0m
                    ? left
                    : Round(value.Amount * rows[i].CostingQty / totalQty);
                left -= share;
                if (share == 0m) continue;

                if (!result.TryGetValue(rows[i].Id, out var list))
                {
                    result[rows[i].Id] = list = new List<SubcontractingConsumedValue>();
                }
                list.Add(value with { Amount = share });
            }
        }

        return result;
    }

    private async Task PriceRowsAsync(
        SubcontractingReceipt receipt,
        SubcontractingOrder order,
        List<SubcontractingReceiptItem> finishedRows,
        Dictionary<Guid, List<SubcontractingConsumedValue>> consumedByRow)
    {
        var secondaryRows = receipt.Items.Where(SubcontractingManager.IsSecondaryItem).ToList();
        var valuationRates = new Dictionary<(Guid, Guid?), decimal>();
        foreach (var row in secondaryRows.Where(r => r.ValuationType == SecondaryItemValuationType.ValuationRate))
        {
            var warehouseId = row.WarehouseId ?? receipt.WarehouseId;
            if (!warehouseId.HasValue || valuationRates.ContainsKey((row.ItemId, row.WarehouseId))) continue;
            valuationRates[(row.ItemId, row.WarehouseId)] = await _valuationService.GetValuationRateAsync(
                row.ItemId, warehouseId.Value, asOfDate: receipt.PostingDate, excludeVoucherId: receipt.Id);
        }

        foreach (var finishedGood in finishedRows)
        {
            var orderItem = order.Items.FirstOrDefault(i => i.ItemId == finishedGood.ItemId);
            var isFirst = finishedGood == finishedRows[0];
            PriceFinishedGoodRow(
                finishedGood,
                secondaryRows
                    .Where(s => s.ReferenceFinishedGoodRowId == finishedGood.Id
                        || (isFirst && finishedRows.All(f => f.Id != s.ReferenceFinishedGoodRowId)))
                    .ToList(),
                consumedByRow.GetValueOrDefault(finishedGood.Id)?.Sum(c => c.Amount) ?? 0m,
                orderItem?.GetServiceCostPerQty(order.ExchangeRate) ?? finishedGood.Rate,
                (itemId, warehouseId) => valuationRates.GetValueOrDefault((itemId, warehouseId), 0m));
        }
    }

    private static decimal CalculateServiceCost(
        SubcontractingReceipt receipt, SubcontractingReceiptItem item, SubcontractingReceipt? original)
    {
        if (SubcontractingManager.IsSecondaryItem(item)) return 0m;
        if (!receipt.IsReturn)
        {
            return SubcontractingManager.CalculateSubcontractingServiceCostForGl(
                item.ServiceCostPerQty, item.Qty, item.RejectedQty, item.ProcessLossQty);
        }

        if (SubcontractingManager.IsRejectedSubcontractingReturn(
            item.ReturnQtyFromRejectedWarehouse, item.WarehouseId, item.RejectedWarehouseId))
        {
            return 0m;
        }

        // Accepted units carried the rejected ones' service cost, so sending them back reverses both.
        var received = original?.Items.FirstOrDefault(i =>
            i.ItemId == item.ItemId && !SubcontractingManager.IsSecondaryItem(i));
        var ratio = received != null && received.Qty != 0m ? received.CostingQty / received.Qty : 1m;
        return SubcontractingManager.CalculateSubcontractingServiceCostForGl(
            item.ServiceCostPerQty, item.Qty, 0m, 0m, isReturn: true, returnReceivedQtyRatio: ratio);
    }

    private async Task EnsureStockStaysPositiveAsync(Guid itemId, Guid warehouseId, DateTime fromDate)
    {
        var item = await _itemRepository.FindAsync(itemId);
        if (item?.AllowNegativeStock == true) return;

        var settings = LazyServiceProvider.LazyGetService<ISettingProvider>();
        if (settings != null && await settings.IsTrueAsync(MyERPSettings.Stock.AllowNegativeStock)) return;

        var query = await _sleRepository.GetQueryableAsync();
        var lowest = query
            .Where(s => s.ItemId == itemId && s.WarehouseId == warehouseId
                && !s.IsCancelled && s.PostingDate >= fromDate)
            .Select(s => (decimal?)s.BalanceQuantity)
            .ToList()
            .Min();
        if (lowest < 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                .WithData("itemId", itemId)
                .WithData("warehouseId", warehouseId)
                .WithData("requested", Math.Abs(lowest.Value))
                .WithData("available", 0m);
        }
    }

    public async Task ValidateStockFrozenDateAsync(Guid companyId, DateTime postingDate)
    {
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
        if (companyRepo == null) return;

        var company = await companyRepo.FindAsync(companyId);
        if (company == null) return;

        DateTime? effectiveFrozenDate = company.StockFrozenUpto;
        if (!effectiveFrozenDate.HasValue && company.StockFrozenUptoDays > 0)
        {
            effectiveFrozenDate = DateTime.UtcNow.Date.AddDays(-company.StockFrozenUptoDays);
        }

        if (effectiveFrozenDate.HasValue && postingDate.Date <= effectiveFrozenDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.StockFrozenPeriod)
                .WithData("frozenUpto", effectiveFrozenDate.Value.ToString("yyyy-MM-dd"))
                .WithData("postingDate", postingDate.ToString("yyyy-MM-dd"));
        }
    }

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}

/// <summary>Raw material value one finished good row used up (negative when a return gives it back).</summary>
public sealed record SubcontractingConsumedValue(
    Guid ItemId, Guid WarehouseId, decimal Amount, Guid? ExpenseAccountId, Guid? CostCenterId);

/// <summary>What the stock ledger and costing say about one receipt row, for composing its GL entry.</summary>
public sealed record SubcontractingReceiptGlRow(
    Guid ItemId,
    Guid WarehouseId,
    decimal StockValueDifference,
    decimal ServiceCost,
    decimal Amount,
    Guid? ExpenseAccountId,
    Guid? ServiceExpenseAccountId,
    Guid? CostCenterId,
    Guid? ProjectId,
    IReadOnlyList<SubcontractingConsumedValue> Consumed);
