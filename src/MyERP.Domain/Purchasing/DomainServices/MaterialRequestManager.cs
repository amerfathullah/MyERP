using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Purchasing.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Purchasing.DomainServices;

/// <summary>
/// Domain service for Material Request business rules.
/// Manages MR fulfillment tracking, type-specific validations, and over-fulfillment prevention.
/// </summary>
public class MaterialRequestManager : DomainService
{
    private readonly IRepository<MaterialRequest, Guid> _mrRepository;

    public MaterialRequestManager(IRepository<MaterialRequest, Guid> mrRepository)
    {
        _mrRepository = mrRepository;
    }

    /// <summary>
    /// Validates that a Material Request can be submitted.
    /// Must have at least one item.
    /// </summary>
    public void ValidateForSubmission(MaterialRequest mr)
    {
        if (!mr.Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
    }

    /// <summary>
    /// Validates that a Material Request is submitted and not stopped/closed before creating downstream documents.
    /// Per ERPNext PR #60432 (commit 1dc5b8d3be): stopped Material Requests cannot create downstream documents.
    /// </summary>
    public void ValidateCanCreateDownstream(MaterialRequest mr)
    {
        if (mr.Status == Core.DocumentStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("requestNumber", mr.RequestNumber)
                .WithData("detail", $"Material Request {mr.RequestNumber} is stopped/closed and cannot be processed further.");
        }

        if (mr.Status != Core.DocumentStatus.Submitted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("requestNumber", mr.RequestNumber)
                .WithData("detail", $"Material Request {mr.RequestNumber} must be submitted before creating downstream documents.");
        }
    }

    /// <summary>
    /// Updates ordered/transferred/received quantities on MR items when downstream documents (e.g.
    /// Stock Entries pulled from a Transfer/Issue-type MR) are submitted or cancelled.
    /// Batches by affected MR the same way PurchaseOrderManager.UpdateMaterialRequestOrderedQtyAsync
    /// does for the Purchase side, since a caller only knows MaterialRequestItemId per line (not
    /// the owning MaterialRequestId).
    /// Per DO-NOT: "Allow Material Request over-fulfillment beyond mr_qty_allowance percentage"
    /// </summary>
    public async Task UpdateFulfillmentForItemsAsync(
        IEnumerable<(Guid MaterialRequestItemId, decimal Quantity)> lines, bool reverse = false)
    {
        var lineList = lines.ToList();
        if (!lineList.Any()) return;

        var mrItemIds = lineList.Select(l => l.MaterialRequestItemId).Distinct().ToList();
        var affectedMRs = await FindAffectedMaterialRequestsAsync(mrItemIds);

        var binService = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.BinService>();

        foreach (var mr in affectedMRs)
        {
            var typeSign = mr.RequestType == MaterialRequestType.MaterialIssue ? -1 : 1;

            foreach (var line in lineList)
            {
                var mrItem = mr.Items.FirstOrDefault(i => i.Id == line.MaterialRequestItemId);
                if (mrItem == null) continue;

                var oldPending = Math.Max(0m, mrItem.Quantity - mrItem.OrderedQuantity);
                var delta = reverse ? -line.Quantity : line.Quantity;
                mrItem.OrderedQuantity = Math.Max(0, mrItem.OrderedQuantity + delta);
                var newPending = Math.Max(0m, mrItem.Quantity - mrItem.OrderedQuantity);

                if (binService != null && mrItem.WarehouseId.HasValue)
                {
                    // Downstream fulfillment decrements pending inward indented qty towards 0 (or increments outward toward 0) in stock UOM.
                    // Reversing fulfillment (cancel) restores pending indented qty.
                    var factor = mrItem.ConversionFactor > 0m ? mrItem.ConversionFactor : 1m;
                    var pendingDeltaStockQty = (newPending - oldPending) * factor;
                    if (pendingDeltaStockQty != 0m)
                    {
                        await binService.UpdateIndentedQtyAsync(
                            mrItem.ItemId, mrItem.WarehouseId.Value, typeSign * pendingDeltaStockQty, mr.TenantId);
                    }
                }
            }
            mr.UpdateFulfillmentStatus();
            await _mrRepository.UpdateAsync(mr);
        }
    }

    /// <summary>
    /// Updates received quantities on MR items when downstream receipts (Purchase Receipts or
    /// stock-updating Purchase Invoices) are submitted or cancelled.
    /// Supports combining receipt quantities on mixed receipts per ERPNext PR #60208 / commit ba48a9d0ad,
    /// sums unrounded stock qty per MR item before converting to MR UOM (commit 127f4070e0),
    /// and rounds at target precision when the MR item UOM is whole-number or reaches target qty (commits 04b2ca0ed1 &amp; c6a459d7d6).
    /// </summary>
    public async Task UpdateReceiptFulfillmentForItemsAsync(
        IEnumerable<(Guid MaterialRequestItemId, decimal Quantity)> lines, bool reverse = false)
    {
        var lineList = lines.ToList();
        if (!lineList.Any()) return;

        var groupedByMrItem = lineList
            .GroupBy(l => l.MaterialRequestItemId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
        var mrItemIds = groupedByMrItem.Keys.ToList();
        var affectedMRs = await FindAffectedMaterialRequestsAsync(mrItemIds);

        var wholeNumberUoms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uomRepo = LazyServiceProvider?.LazyGetService<IRepository<Inventory.Entities.Uom, Guid>>();
        if (uomRepo != null)
        {
            var uomQuery = await uomRepo.GetQueryableAsync();
            if (uomQuery != null)
            {
                wholeNumberUoms = uomQuery
                    .Where(u => u.MustBeWholeNumber)
                    .Select(u => u.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        foreach (var mr in affectedMRs)
        {
            foreach (var (mrItemId, totalStockQty) in groupedByMrItem)
            {
                var mrItem = mr.Items.FirstOrDefault(i => i.Id == mrItemId);
                if (mrItem == null) continue;

                // Callers pass StockQty delta; convert back to MR transaction UOM so
                // ReceivedQuantity aligns with mrItem.Quantity and PerReceived calculation.
                var mrFactor = mrItem.ConversionFactor > 0m ? mrItem.ConversionFactor : 1m;
                var qtyInMrUom = mrFactor == 1m ? totalStockQty : totalStockQty / mrFactor;
                var delta = reverse ? -qtyInMrUom : qtyInMrUom;
                var updated = Math.Max(0m, mrItem.ReceivedQuantity + delta);

                var isWholeUom = !string.IsNullOrWhiteSpace(mrItem.Uom) && wholeNumberUoms.Contains(mrItem.Uom);
                var rounded = Math.Round(updated, 4);
                if (isWholeUom || Math.Abs(rounded - Math.Round(mrItem.Quantity, 4)) == 0m || rounded == 0m)
                {
                    updated = rounded;
                }

                mrItem.ReceivedQuantity = updated;
            }
            mr.UpdateFulfillmentStatus();
            await _mrRepository.UpdateAsync(mr);
        }
    }

    /// <summary>
    /// Validates ordered/transferred quantity against allowed MR quantity.
    /// Per ERPNext PR #53049 / commit 30c3ff2efe: uses StockQty instead of transaction Qty for allowed threshold calculation.
    /// </summary>
    public void ValidateOrderedQty(MaterialRequestItem item, decimal attemptingOrderedQty, decimal mrQtyAllowancePct = 0m)
    {
        var stockQty = item.StockQty > 0 ? item.StockQty : item.Quantity;
        var allowedQty = stockQty + (stockQty * (mrQtyAllowancePct / 100m));
        if (attemptingOrderedQty > allowedQty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.OverTransfer)
                .WithData("item", item.ItemName)
                .WithData("maxAllowed", allowedQty)
                .WithData("attempted", attemptingOrderedQty)
                .WithData("alreadyTransferred", item.OrderedQuantity);
        }
    }

    /// <summary>
    /// Checks if a Material Request is fully fulfilled (all items ordered/transferred or received).
    /// Uses 99.99% threshold for float tolerance (per ERPNext per_ordered/per_received rounding).
    /// Per ERPNext PR #56621: if PerReceived >= 99.99m, it is fulfilled even if PerOrdered is less.
    /// </summary>
    public bool IsFullyFulfilled(MaterialRequest mr)
    {
        if (!mr.Items.Any()) return false;

        var allReceived = mr.Items.All(item =>
        {
            if (item.Quantity <= 0) return true;
            var perReceived = (item.ReceivedQuantity / item.Quantity) * 100;
            return perReceived >= 99.99m;
        });

        if (allReceived) return true;

        return mr.Items.All(item =>
        {
            if (item.Quantity <= 0) return true;
            var perOrdered = (item.OrderedQuantity / item.Quantity) * 100;
            return perOrdered >= 99.99m;
        });
    }

    /// <summary>
    /// Gets the pending (unfulfilled) quantity for an MR item.
    /// Per ERPNext PR #47012 / commit 5a524854de: based on OrderedQuantity (or ReceivedQuantity if higher).
    /// </summary>
    public static decimal GetPendingQty(MaterialRequestItem item)
    {
        var orderedOrReceived = Math.Max(item.OrderedQuantity, item.ReceivedQuantity);
        return Math.Max(0, item.Quantity - orderedOrReceived);
    }

    /// <summary>
    /// Validates that Material Request items linked to a Sales Order line match the item, company, UOM, and conversion factor (gotcha PR #58443).
    /// </summary>
    public async Task ValidateWithSalesOrderAsync(MaterialRequest mr, IRepository<Sales.Entities.SalesOrder, Guid> soRepository)
    {
        var soItems = mr.Items.Where(i => i.SalesOrderId.HasValue).ToList();
        if (!soItems.Any()) return;

        var soIds = soItems.Select(i => i.SalesOrderId!.Value).Distinct().ToList();
        foreach (var soId in soIds)
        {
            var so = await soRepository.FindAsync(soId);
            if (so == null) continue;

            if (so.CompanyId != mr.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Material Request company does not match Sales Order {so.OrderNumber} company.");
            }

            var soItemRows = soItems.Where(i => i.SalesOrderId == soId).ToList();
            foreach (var mrItem in soItemRows)
            {
                if (mrItem.SalesOrderItemId.HasValue)
                {
                    var targetSoItem = so.Items.FirstOrDefault(i => i.Id == mrItem.SalesOrderItemId.Value);
                    if (targetSoItem != null)
                    {
                        if (targetSoItem.ItemId != mrItem.ItemId)
                        {
                            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                                .WithData("detail", "Material Request item does not match linked Sales Order item row.");
                        }

                        if (!string.IsNullOrWhiteSpace(mrItem.Uom) && !string.IsNullOrWhiteSpace(targetSoItem.Uom) &&
                            !string.Equals(mrItem.Uom, targetSoItem.Uom, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                                .WithData("detail", $"Material Request item UOM '{mrItem.Uom}' does not match linked Sales Order item UOM '{targetSoItem.Uom}'.");
                        }

                        if (mrItem.ConversionFactor > 0 && targetSoItem.ConversionFactor > 0 &&
                            mrItem.ConversionFactor != targetSoItem.ConversionFactor)
                        {
                            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                                .WithData("detail", "Material Request conversion factor does not match linked Sales Order item row.");
                        }
                    }
                }
            }

            // Validate combined requested qty per SO line item (ERPNext PR #59615 / commit ee3346fe4f)
            var itemsBySoItem = soItemRows.Where(i => i.SalesOrderItemId.HasValue).GroupBy(i => i.SalesOrderItemId!.Value);
            foreach (var group in itemsBySoItem)
            {
                var targetSoItem = so.Items.FirstOrDefault(i => i.Id == group.Key);
                if (targetSoItem != null)
                {
                    var availableToRequest = Math.Max(0, targetSoItem.Quantity - targetSoItem.RequestedQty);
                    var totalRequestedInThisMr = group.Sum(i => i.Quantity);
                    if (totalRequestedInThisMr > availableToRequest)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.QtyExceedsPendingSalesOrder)
                            .WithData("item", targetSoItem.Description ?? targetSoItem.ItemId.ToString())
                            .WithData("maxAllowed", availableToRequest)
                            .WithData("requested", totalRequestedInThisMr);
                    }
                }
            }
        }
    }

    private async Task<List<MaterialRequest>> FindAffectedMaterialRequestsAsync(List<Guid> mrItemIds)
    {
        var mrQuery = await _mrRepository.WithDetailsAsync(mr => mr.Items);
        var affectedMRs = mrQuery != null
            ? mrQuery.Where(mr => mr.Items.Any(i => mrItemIds.Contains(i.Id))).ToList()
            : new List<MaterialRequest>();

        // Fallback when unit tests stub GetQueryableAsync() on NSubstitute mocks
        if (affectedMRs.Count == 0)
        {
            var fallbackQuery = await _mrRepository.GetQueryableAsync();
            if (fallbackQuery != null)
            {
                affectedMRs = fallbackQuery
                    .Where(mr => mr.Items.Any(i => mrItemIds.Contains(i.Id)))
                    .ToList();
            }
        }

        return affectedMRs;
    }

    /// <summary>
    /// Determines whether saving a Material Request should re-fetch item rates from the buying price list
    /// per ERPNext PR #67789 (<c>material_request.py: on_update</c>):
    /// returns <c>true</c> ONLY when updating an already-saved document (<paramref name="hasPreviousSavedDoc"/> = true)
    /// whose <c>BuyingPriceList</c> is set and actually changed, preserving typed rates on initial insert.
    /// </summary>
    public static bool ShouldRefreshMaterialRequestItemRatesOnSave(
        bool hasPreviousSavedDoc,
        string? previousBuyingPriceList,
        string? currentBuyingPriceList)
    {
        if (!hasPreviousSavedDoc || string.IsNullOrWhiteSpace(currentBuyingPriceList))
        {
            return false;
        }

        return !string.Equals(
            previousBuyingPriceList?.Trim(),
            currentBuyingPriceList.Trim(),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates Request for Quotation item rows against their source Material Request and Material Request Item
    /// per ERPNext PR #68348 (<c>request_for_quotation.py: validate_with_previous_doc</c>):
    /// verifies matching <c>CompanyId</c> on the Material Request and matching <c>(ItemId, Uom)</c> on the
    /// Material Request Item while allowing multiple RFQ rows to reference the same MR Item row.
    /// </summary>
    public static void ValidateRfqItemsAgainstMaterialRequest(
        Guid rfqCompanyId,
        IEnumerable<(int RowIdx, Guid? MaterialRequestId, Guid? MaterialRequestItemId, Guid ItemId, string Uom)>? rfqItems,
        IReadOnlyDictionary<Guid, Guid> mrCompanyById,
        IReadOnlyDictionary<Guid, (Guid ItemId, string Uom)> mrItemDetailsById)
    {
        if (rfqItems == null)
        {
            return;
        }

        foreach (var row in rfqItems)
        {
            if (row.MaterialRequestId.HasValue
                && row.MaterialRequestId.Value != Guid.Empty
                && mrCompanyById.TryGetValue(row.MaterialRequestId.Value, out var mrCompanyId)
                && mrCompanyId != rfqCompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", row.RowIdx)
                    .WithData("detail", $"Row #{row.RowIdx}: Company does not match linked Material Request.");
            }

            if (row.MaterialRequestItemId.HasValue
                && row.MaterialRequestItemId.Value != Guid.Empty
                && mrItemDetailsById.TryGetValue(row.MaterialRequestItemId.Value, out var mrItem))
            {
                if (mrItem.ItemId != row.ItemId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("rowIdx", row.RowIdx)
                        .WithData("detail", $"Row #{row.RowIdx}: Item does not match linked Material Request Item.");
                }

                if (!string.Equals(mrItem.Uom?.Trim(), row.Uom?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("rowIdx", row.RowIdx)
                        .WithData("detail", $"Row #{row.RowIdx}: UOM '{row.Uom}' does not match linked Material Request Item UOM '{mrItem.Uom}'.");
                }
            }
        }
    }

    /// <summary>
    /// Resolves the quantity contributed to a Sales Order Packed Item's <c>RequestedQty</c>
    /// per ERPNext PR #69661 (<c>material_request.py</c>): packed item quantities are in the
    /// component's stock UOM, so <paramref name="stockQty"/> (not transaction <paramref name="qty"/>) is recorded.
    /// </summary>
    public static decimal ResolvePackedItemRequestedQtyContribution(
        decimal qty,
        decimal stockQty,
        bool isPackedItem)
    {
        return isPackedItem ? stockQty : qty;
    }

    /// <summary>
    /// Computes the remaining stock quantity available to pick for a Material Request row
    /// per ERPNext PR #69397 (<c>material_request/mapper.py: get_pending_pick_qty</c>):
    /// <paramref name="orderedQty"/> already includes quantities transferred from open Pick Lists,
    /// so only the untransferred open Pick List quantity (<c>picked_qty - transferred_qty</c>) is subtracted.
    /// </summary>
    public static decimal CalculatePendingPickQty(
        decimal stockQty,
        decimal orderedQty,
        IEnumerable<(decimal PickedQty, decimal TransferredQty)>? openSubmittedPickListRows)
    {
        var openPickQty = openSubmittedPickListRows == null
            ? 0m
            : openSubmittedPickListRows.Sum(r => r.PickedQty - r.TransferredQty);
        return stockQty - orderedQty - openPickQty;
    }

    /// <summary>
    /// Returns true when a Material Request row mapped to a Purchase Order has neither a rate nor a
    /// price list rate and should therefore fetch the PO supplier's price per ERPNext PR #63911
    /// (<c>material_request/mapper.py: make_purchase_order</c>).
    /// </summary>
    public static bool ShouldFetchSupplierPriceForMappedPoRow(
        decimal? mappedRate,
        decimal? mappedPriceListRate)
    {
        return (mappedRate ?? 0m) == 0m && (mappedPriceListRate ?? 0m) == 0m;
    }

    /// <summary>
    /// Resolves the unit rate for a Material Request row mapped to a Purchase Order per ERPNext PR #63911:
    /// preserves any positive mapped MR rate/price-list rate, and for unpriced rows prefers the PO
    /// supplier's Item Price before falling back to the item's standard buying price.
    /// </summary>
    public static decimal ResolveMappedPoItemRate(
        decimal? mrRowRate,
        decimal? mrRowPriceListRate,
        decimal? supplierItemPriceRate,
        decimal fallbackStandardBuyingPrice)
    {
        if (!ShouldFetchSupplierPriceForMappedPoRow(mrRowRate, mrRowPriceListRate))
        {
            return (mrRowRate ?? 0m) > 0m ? mrRowRate!.Value : (mrRowPriceListRate ?? 0m);
        }

        if (supplierItemPriceRate.HasValue && supplierItemPriceRate.Value > 0m)
        {
            return supplierItemPriceRate.Value;
        }

        return fallbackStandardBuyingPrice;
    }
}
