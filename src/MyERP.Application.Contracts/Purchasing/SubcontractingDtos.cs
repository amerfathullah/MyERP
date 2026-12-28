using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using MyERP.Manufacturing;
using Volo.Abp.Application.Dtos;

namespace MyERP.Purchasing;

// === Subcontracting Order DTOs ===

public class SubcontractingOrderDto : AuditedEntityDto<Guid>
{
    public string OrderNumber { get; set; } = null!;
    public DateTime OrderDate { get; set; }
    public Guid SupplierId { get; set; }
    public string? SupplierName { get; set; }
    public Guid CompanyId { get; set; }
    public string CurrencyCode { get; set; } = "MYR";
    public decimal ExchangeRate { get; set; } = 1m;
    public decimal NetTotal { get; set; }
    public decimal GrandTotal { get; set; }
    public SubcontractingOrderStatus Status { get; set; }
    public decimal PerReceived { get; set; }
    public Guid? SupplierWarehouseId { get; set; }
    /// <summary>Warehouse raw materials are reserved in and sent from; null uses each row's own warehouse.</summary>
    public Guid? ReserveWarehouseId { get; set; }
    /// <summary>"Open", "Partial Material Transferred" or "Material Transferred".</summary>
    public string MaterialTransferStatus { get; set; } = "Open";
    public Guid? ProjectId { get; set; }
    public List<ScoItemDto> Items { get; set; } = new();
    public List<ScoSuppliedItemDto> SuppliedItems { get; set; } = new();
}

/// <summary>Raw material the order needs, with what the supplier got and used so far.</summary>
public class ScoSuppliedItemDto : EntityDto<Guid>
{
    public Guid? SubcontractingOrderItemId { get; set; }
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public decimal RequiredQty { get; set; }
    public decimal TransferredQty { get; set; }
    public decimal ConsumedQty { get; set; }
    public Guid? ReserveWarehouseId { get; set; }
}

public class UpdateSubcontractingOrderWarehousesDto
{
    public Guid? SupplierWarehouseId { get; set; }
    public Guid? ReserveWarehouseId { get; set; }
}

public class ScoItemDto : EntityDto<Guid>
{
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    public decimal ServiceCostPerQty { get; set; }
    public decimal ReceivedQty { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? BomId { get; set; }
    public Guid? WarehouseId { get; set; }
}

public class CreateSubcontractingOrderDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public Guid SupplierId { get; set; }
    [Required] public DateTime OrderDate { get; set; }
    public Guid? PurchaseOrderId { get; set; }
    public Guid? ProjectId { get; set; }
    public string? CurrencyCode { get; set; }
    public decimal? ExchangeRate { get; set; }
    public string? Notes { get; set; }
    /// <summary>Where the supplier holds the raw materials. Needed before an order with raw materials is submitted.</summary>
    public Guid? SupplierWarehouseId { get; set; }
    public Guid? ReserveWarehouseId { get; set; }
    public List<CreateScoItemDto> Items { get; set; } = new();
}

public class CreateScoItemDto
{
    [Required] public Guid ItemId { get; set; }
    [Required] public string ItemName { get; set; } = null!;
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    public decimal ServiceCostPerQty { get; set; }
    public Guid? BomId { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? ProjectId { get; set; }
}

public class GetScoListDto : PagedAndSortedResultRequestDto
{
    public SubcontractingOrderStatus? Status { get; set; }
    public Guid? CompanyId { get; set; }
}

public class SubcontractingOrderSummaryDto
{
    public Guid Id { get; set; }
    public string OrderNumber { get; set; } = null!;
    public int Status { get; set; }
    public decimal NetTotal { get; set; }
    public decimal PerReceived { get; set; }
    public int TotalItemsCount { get; set; }
    public int TotalSuppliedItemsCount { get; set; }
    public decimal TotalOrderedQty { get; set; }
    public decimal TotalReceivedQty { get; set; }
    public bool CanReopen { get; set; }
    public bool CanClose { get; set; }
    public bool CanCancel { get; set; }
}

// === Subcontracting Receipt DTOs ===

public class SubcontractingReceiptDto : AuditedEntityDto<Guid>
{
    public string ReceiptNumber { get; set; } = null!;
    public DateTime PostingDate { get; set; }
    public Guid SupplierId { get; set; }
    public Guid SubcontractingOrderId { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? SupplierWarehouseId { get; set; }
    public decimal NetTotal { get; set; }
    public SubcontractingReceiptStatus Status { get; set; }
    public bool IsReturn { get; set; }
    public Guid? ReturnAgainstReceiptId { get; set; }
    public Guid? ProjectId { get; set; }
    public bool HasRejectedQtyToReturn { get; set; }
    public List<SubcontractingReceiptItemDto> Items { get; set; } = new();
}

public class SubcontractingReceiptItemDto : EntityDto<Guid>
{
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public decimal Qty { get; set; }
    public decimal RejectedQty { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount { get; set; }
    public decimal RmCostPerQty { get; set; }
    public decimal ServiceCostPerQty { get; set; }
    public decimal SecondaryItemsCostPerQty { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? RejectedWarehouseId { get; set; }
    public bool ReturnQtyFromRejectedWarehouse { get; set; }
    public Guid? ExpenseAccountId { get; set; }
    public Guid? ServiceExpenseAccountId { get; set; }
    public Guid? CostCenterId { get; set; }
    public Guid? ProjectId { get; set; }
    public string? SecondaryItemType { get; set; }
    public SecondaryItemValuationType? ValuationType { get; set; }
    public decimal? CostAllocationPercentage { get; set; }
    public Guid? BomSecondaryItemId { get; set; }
}

public class CreateSubcontractingReceiptDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public Guid SupplierId { get; set; }
    [Required] public Guid SubcontractingOrderId { get; set; }
    [Required] public DateTime PostingDate { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? SupplierWarehouseId { get; set; }
    public Guid? ProjectId { get; set; }
    public List<CreateScrItemDto> Items { get; set; } = new();
}

public class CreateScrItemDto
{
    [Required] public Guid ItemId { get; set; }
    [Required] public string ItemName { get; set; } = null!;
    public decimal Qty { get; set; }
    public decimal RejectedQty { get; set; }
    public decimal Rate { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? RejectedWarehouseId { get; set; }
    public Guid? ExpenseAccountId { get; set; }
    public Guid? ServiceExpenseAccountId { get; set; }
    public Guid? CostCenterId { get; set; }
    public Guid? ProjectId { get; set; }
    public string? SecondaryItemType { get; set; }
    public SecondaryItemValuationType? ValuationType { get; set; }
    public decimal? CostAllocationPercentage { get; set; }
    public Guid? BomSecondaryItemId { get; set; }
}

public class CreateSubcontractingReceiptReturnDto
{
    [Required] public Guid ReturnAgainstReceiptId { get; set; }
    [Required] public DateTime PostingDate { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? SupplierWarehouseId { get; set; }
    public List<CreateScrReturnItemDto> Items { get; set; } = new();
}

public class CreateScrReturnItemDto
{
    [Required] public Guid ItemId { get; set; }
    [Required] public string ItemName { get; set; } = null!;
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    public Guid? WarehouseId { get; set; }
    public bool ReturnQtyFromRejectedWarehouse { get; set; }
}

public class SubcontractingReceiptSummaryDto
{
    public Guid Id { get; set; }
    public string ReceiptNumber { get; set; } = null!;
    public int Status { get; set; }
    public decimal NetTotal { get; set; }
    public decimal TotalReceivedQty { get; set; }
    public int TotalItemsCount { get; set; }
    public bool IsReturn { get; set; }
    public Guid? ReturnAgainstReceiptId { get; set; }
    public string? ReturnAgainstReceiptNumber { get; set; }
}

public class RmTransferResultDto
{
    public Guid StockEntryId { get; set; }
    public string EntryNumber { get; set; } = null!;
    public int ItemCount { get; set; }
    public decimal TotalQty { get; set; }
}

// === Subcontracting Inward Order DTOs ===

public class SubcontractingInwardOrderDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public string OrderNumber { get; set; } = null!;
    public DateTime OrderDate { get; set; }
    public Guid SupplierId { get; set; }
    public Guid? SalesOrderId { get; set; }
    public Guid? SubcontractingOrderId { get; set; }
    public string CurrencyCode { get; set; } = "MYR";
    public decimal NetTotal { get; set; }
    public decimal GrandTotal { get; set; }
    public SubcontractingInwardOrderStatus Status { get; set; }
    public decimal PerReceived { get; set; }
    public decimal PerBilled { get; set; }
    public List<SubcontractingInwardOrderItemDto> Items { get; set; } = new();
}

public class SubcontractingInwardOrderItemDto : EntityDto<Guid>
{
    public Guid ItemId { get; set; }
    public Guid? BomId { get; set; }
    public decimal Quantity { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount { get; set; }
    public decimal ReceivedQty { get; set; }
    public decimal BilledQty { get; set; }
    public decimal PendingReceiptQty { get; set; }
    public Guid? WarehouseId { get; set; }
    public decimal ServiceCostPerQty { get; set; }
}

public class CreateSubcontractingInwardOrderDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public Guid SupplierId { get; set; }
    [Required] public DateTime OrderDate { get; set; }
    public Guid? SalesOrderId { get; set; }
    public Guid? SubcontractingOrderId { get; set; }
    public string CurrencyCode { get; set; } = "MYR";
    public List<CreateScioItemDto> Items { get; set; } = new();
}

public class CreateScioItemDto
{
    [Required] public Guid ItemId { get; set; }
    public Guid? BomId { get; set; }
    public decimal Quantity { get; set; }
    public decimal Rate { get; set; }
    public Guid? WarehouseId { get; set; }
    public decimal ServiceCostPerQty { get; set; }
}

public class MapSubcontractingInwardOrderFromSalesOrderDto
{
    [Required] public Guid SalesOrderId { get; set; }
    [Required] public Guid SupplierId { get; set; }
}

public class SubcontractingInwardOrderActionSummaryDto
{
    public Guid OrderId { get; set; }
    public SubcontractingInwardOrderStatus Status { get; set; }
    public decimal PerReceived { get; set; }
    public decimal PerBilled { get; set; }
    public bool CanReopen { get; set; }
    public bool CanClose { get; set; }
    public bool CanCancel { get; set; }
    public int PendingItemCount { get; set; }
    public bool AllowDeliveryOfOverproducedQty { get; set; }
}

public class ScioReceiveItemsDto
{
    [Required] public DateTime PostingDate { get; set; }
    public List<ScioReceiveItemDto> Items { get; set; } = new();
}

public class ScioReceiveItemDto
{
    public Guid? SubcontractingInwardOrderItemId { get; set; }
    [Required] public Guid ItemId { get; set; }
    public decimal Qty { get; set; }
}
