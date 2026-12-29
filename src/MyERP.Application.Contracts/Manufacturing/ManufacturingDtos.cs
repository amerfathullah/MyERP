using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using System.Threading.Tasks;

namespace MyERP.Manufacturing;

// === BOM DTOs ===

public class BomDto : AuditedEntityDto<Guid>
{
    public string BomNumber { get; set; } = null!;
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; }
    public string? Uom { get; set; }
    public Guid CompanyId { get; set; }
    public bool IsActive { get; set; }
    public bool IsDefault { get; set; }
    public bool WithOperations { get; set; }
    public bool IsPhantomBom { get; set; }
    public bool FgBasedOperatingCost { get; set; }
    public decimal OperatingCostPerBomQuantity { get; set; }
    public decimal TotalMaterialCost { get; set; }
    public decimal OperatingCost { get; set; }
    public decimal SecondaryItemsCost { get; set; }
    public decimal TotalCost { get; set; }
    public decimal ProcessLossPercentage { get; set; }
    public decimal FgCostAllocationPercentage { get; set; }
    public Guid? ScrapWarehouseId { get; set; }
    public bool SetQtyBasedOnPercentage { get; set; }
    public List<BomItemDto> Items { get; set; } = new();
    public List<BomOperationDto> Operations { get; set; } = new();
    public List<BomSecondaryItemDto> SecondaryItems { get; set; } = new();
}

public class ReplaceBomDto
{
    [Required]
    public Guid CurrentBomId { get; set; }

    [Required]
    public Guid NewBomId { get; set; }
}

public class ReplaceBomResultDto
{
    public int UpdatedBomItemCount { get; set; }
    public int RecostedBomCount { get; set; }
}

// === BOM Comparison / Diff DTOs (ERPNext PR #60755 / commit 5461b27589 / 1795a37bef) ===

public class BomDiffRequestDto
{
    [Required]
    public Guid BomId1 { get; set; }

    [Required]
    public Guid BomId2 { get; set; }
}

public class BomFieldChangeDto
{
    public string FieldName { get; set; } = string.Empty;
    public string FieldLabel { get; set; } = string.Empty;
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
}

public class BomRowChangedDto
{
    public string TableName { get; set; } = string.Empty;
    public int RowIndex { get; set; }
    public string Identifier { get; set; } = string.Empty;
    public List<BomFieldChangeDto> Changes { get; set; } = new();
}

public class BomChildRowDiffDto
{
    public string TableName { get; set; } = string.Empty;
    public Guid? ItemId { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount { get; set; }
    public string? Uom { get; set; }
    public Guid? OperationId { get; set; }
    public string? OperationName { get; set; }
    public decimal? TimeInMins { get; set; }
    public decimal? OperatingCost { get; set; }
    public int? SequenceId { get; set; }
}

public class BomDiffResultDto
{
    public Guid BomId1 { get; set; }
    public string BomNumber1 { get; set; } = string.Empty;
    public Guid BomId2 { get; set; }
    public string BomNumber2 { get; set; } = string.Empty;
    public List<BomFieldChangeDto> HeaderChanges { get; set; } = new();
    public List<BomRowChangedDto> RowChanges { get; set; } = new();
    public List<BomChildRowDiffDto> AddedRows { get; set; } = new();
    public List<BomChildRowDiffDto> RemovedRows { get; set; } = new();
}

public class BomOperationDto
{
    public Guid Id { get; set; }
    public Guid OperationId { get; set; }
    public Guid? WorkstationId { get; set; }
    public Guid? WorkstationTypeId { get; set; }
    public int SequenceId { get; set; }
    public decimal TimeInMins { get; set; }
    public decimal OperatingCost { get; set; }
    public int BatchSize { get; set; }
    public decimal FixedTime { get; set; }
    public string? Description { get; set; }
    public bool IsSubcontracted { get; set; }
    public bool QualityInspectionRequired { get; set; }
    public bool BatchSplit { get; set; }
    public decimal? WeightPerPiece { get; set; }
    public bool SetCostBasedOnBomQty { get; set; }
    public decimal CostPerUnit { get; set; }
    public Guid? TargetWarehouseId { get; set; }
}

public class BomItemDto
{
    public Guid Id { get; set; }
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public decimal Quantity { get; set; }
    public string? Uom { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount { get; set; }
    public decimal Percentage { get; set; }
    public bool IsBalanceItem { get; set; }
    public bool DoNotExplode { get; set; }
    public Guid? SubBomId { get; set; }
    public bool SetRateOfSubAssemblyItemBasedOnBom { get; set; } = true;
}

public class BomSecondaryItemDto
{
    public Guid Id { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public SecondaryItemType SecondaryItemType { get; set; }
    public SecondaryItemValuationType ValuationType { get; set; }
    public decimal Quantity { get; set; }
    public decimal EffectiveQuantity { get; set; }
    public string? StockUom { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount { get; set; }
    public decimal CostAllocationPercentage { get; set; }
    public decimal ProcessLossPercentage { get; set; }
    public Guid? WarehouseId { get; set; }
}

public class CreateBomDto
{
    [Required] public Guid ItemId { get; set; }
    [Range(0.01, double.MaxValue)] public decimal Quantity { get; set; } = 1;
    public string? Uom { get; set; }
    [Required] public Guid CompanyId { get; set; }
    public bool IsDefault { get; set; }
    public bool WithOperations { get; set; }
    public bool IsPhantomBom { get; set; }
    public bool FgBasedOperatingCost { get; set; }
    [Range(0, double.MaxValue)] public decimal OperatingCostPerBomQuantity { get; set; }
    public Guid? SourceWarehouseId { get; set; }
    public Guid? TargetWarehouseId { get; set; }
    public Guid? RoutingId { get; set; }
    public Guid? ScrapWarehouseId { get; set; }
    public decimal ProcessLossPercentage { get; set; }
    [Range(0, 100)] public decimal? FgCostAllocationPercentage { get; set; }
    public bool SetQtyBasedOnPercentage { get; set; }
    public List<CreateBomItemDto> Items { get; set; } = new();
    public List<CreateBomOperationDto> Operations { get; set; } = new();
    public List<CreateBomSecondaryItemDto> SecondaryItems { get; set; } = new();
}

public class CreateBomSecondaryItemDto
{
    [Required] public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public SecondaryItemType SecondaryItemType { get; set; }
    public SecondaryItemValuationType ValuationType { get; set; } = SecondaryItemValuationType.ValuationRate;
    [Range(0.01, double.MaxValue)] public decimal Quantity { get; set; }
    public string? StockUom { get; set; }
    [Range(0, double.MaxValue)] public decimal Rate { get; set; }
    [Range(0, 100)] public decimal CostAllocationPercentage { get; set; }
    [Range(0, 99.99)] public decimal ProcessLossPercentage { get; set; }
    public Guid? WarehouseId { get; set; }
}

public class CreateBomOperationDto
{
    [Required] public Guid OperationId { get; set; }
    public Guid? WorkstationId { get; set; }
    public Guid? WorkstationTypeId { get; set; }
    [Range(1, int.MaxValue)] public int SequenceId { get; set; }
    [Range(0, double.MaxValue)] public decimal TimeInMins { get; set; }
    [Range(0, int.MaxValue)] public int BatchSize { get; set; }
    [Range(0, double.MaxValue)] public decimal FixedTime { get; set; }
    public string? Description { get; set; }
    public bool IsSubcontracted { get; set; }
    public bool QualityInspectionRequired { get; set; }
    public bool BatchSplit { get; set; }
    [Range(0, double.MaxValue)] public decimal? WeightPerPiece { get; set; }
    [Range(0, double.MaxValue)] public decimal WorkstationHourRate { get; set; }
    public Guid? FinishedGoodItemId { get; set; }
    public bool SetCostBasedOnBomQty { get; set; }
    public Guid? TargetWarehouseId { get; set; }
}

public class CreateBomItemDto
{
    [Required] public Guid ItemId { get; set; }
    [Required] public string ItemName { get; set; } = null!;
    [Range(0, double.MaxValue)] public decimal Quantity { get; set; }
    public string? Uom { get; set; }
    [Range(0, double.MaxValue)] public decimal Rate { get; set; }
    public decimal Percentage { get; set; }
    public bool IsBalanceItem { get; set; }
    public bool DoNotExplode { get; set; }
    public Guid? SubBomId { get; set; }
    public bool SetRateOfSubAssemblyItemBasedOnBom { get; set; } = true;
}

// === Work Order DTOs ===

public class WorkOrderDto : AuditedEntityDto<Guid>
{
    public string WorkOrderNumber { get; set; } = null!;
    public WorkOrderStatus Status { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public Guid BomId { get; set; }
    public decimal Quantity { get; set; }
    public decimal ProducedQuantity { get; set; }
    public decimal DisassembledQuantity { get; set; }
    public decimal MaterialTransferred { get; set; }
    public decimal ProcessLossQty { get; set; }
    public decimal ProcessLossPercentage { get; set; }
    public decimal EffectiveFgQuantity { get; set; }
    public decimal PercentComplete { get; set; }
    public Guid CompanyId { get; set; }
    public Guid? SalesOrderId { get; set; }
    public Guid? SalesOrderItemId { get; set; }
    public Guid? ProductionPlanId { get; set; }
    public Guid? ProductionPlanItemId { get; set; }
    public Guid? ProductionPlanSubAssemblyItemId { get; set; }
    public Guid? MaterialRequestId { get; set; }
    public Guid? MaterialRequestItemId { get; set; }
    public DateTime? PlannedStartDate { get; set; }
    public DateTime? PlannedEndDate { get; set; }
    public DateTime? ActualStartDate { get; set; }
    public DateTime? ActualEndDate { get; set; }
    public decimal? LeadTime { get; set; }
    public decimal BatchSize { get; set; }
    public decimal PlannedOperatingCost { get; set; }
    public decimal ActualOperatingCost { get; set; }
    public decimal AdditionalOperatingCost { get; set; }
    public decimal CorrectiveOperationCost { get; set; }
    public decimal TotalOperatingCost { get; set; }
    public Guid? SourceWarehouseId { get; set; }
    public Guid? WipWarehouseId { get; set; }
    public Guid? FgWarehouseId { get; set; }
    public Guid? ScrapWarehouseId { get; set; }
    public string? Notes { get; set; }
    public bool SkipTransfer { get; set; }
    public bool FromWipWarehouse { get; set; }
    public bool ReserveStock { get; set; }
    public decimal OverproductionPercentage { get; set; }
    public decimal TransferExtraMaterialsPercentage { get; set; }
    public List<WorkOrderItemDto> RequiredItems { get; set; } = new();
}

public class WorkOrderItemDto
{
    public Guid Id { get; set; }
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public decimal RequiredQuantity { get; set; }
    public decimal TransferredQuantity { get; set; }
    public decimal ConsumedQuantity { get; set; }
    public decimal StockReservedQty { get; set; }
    public decimal AvailableQtyAtSourceWarehouse { get; set; }
    public decimal AvailableQtyAtWipWarehouse { get; set; }
    public bool IsAdditionalItem { get; set; }
    public Guid? VoucherDetailReference { get; set; }
}

public class CreateWorkOrderDto
{
    [Required] public Guid ItemId { get; set; }
    [Required] public Guid BomId { get; set; }
    [Required] [Range(0.01, double.MaxValue)] public decimal Quantity { get; set; }
    [Required] public Guid CompanyId { get; set; }
    public decimal BatchSize { get; set; }
    public decimal PlannedOperatingCost { get; set; }
    public decimal ActualOperatingCost { get; set; }
    public decimal AdditionalOperatingCost { get; set; }
    public decimal CorrectiveOperationCost { get; set; }
    public decimal TotalOperatingCost { get; set; }
    public Guid? SalesOrderId { get; set; }
    public Guid? SalesOrderItemId { get; set; }
    public Guid? ProductionPlanId { get; set; }
    public Guid? ProductionPlanItemId { get; set; }
    public Guid? ProductionPlanSubAssemblyItemId { get; set; }
    public Guid? MaterialRequestId { get; set; }
    public Guid? MaterialRequestItemId { get; set; }
    public Guid? SourceWarehouseId { get; set; }
    public Guid? WipWarehouseId { get; set; }
    public Guid? FgWarehouseId { get; set; }
    public Guid? ScrapWarehouseId { get; set; }
    public DateTime? PlannedStartDate { get; set; }
    public DateTime? PlannedEndDate { get; set; }
    public bool SkipTransfer { get; set; }
    public bool FromWipWarehouse { get; set; }
    public bool ReserveStock { get; set; }
    [StringLength(WorkOrderConsts.MaxNoteLength)] public string? Notes { get; set; }
}

public class GetWorkOrderListDto : PagedAndSortedResultRequestDto
{
    public WorkOrderStatus? Status { get; set; }
    public string? Filter { get; set; }
    public Guid? CompanyId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
}

// === Material Consumption DTO ===

public class ConsumptionItemDto
{
    [Required] public Guid ItemId { get; set; }
    [Required] [Range(0.0001, double.MaxValue)] public decimal Quantity { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? BatchId { get; set; }
}

public class CreateMaterialConsumptionDto
{
    [Required] public Guid WorkOrderId { get; set; }
    [Required] public List<ConsumptionItemDto> Items { get; set; } = new();
}

public class MaterialConsumptionResultDto
{
    public Guid StockEntryId { get; set; }
    public string EntryNumber { get; set; } = null!;
    public decimal TotalConsumedValue { get; set; }
    public int ItemCount { get; set; }
}

/// <summary>Input for creating a Disassembly Stock Entry from Work Order.</summary>
public class CreateDisassemblyDto
{
    [Required] public Guid WorkOrderId { get; set; }
    [Required] [Range(0.0001, double.MaxValue)] public decimal Quantity { get; set; }
    public Guid? SourceStockEntryId { get; set; }
}

/// <summary>Result DTO for Disassembly Stock Entry creation.</summary>
public class DisassemblyResultDto
{
    public Guid StockEntryId { get; set; }
    public string EntryNumber { get; set; } = null!;
    public decimal DisassembledQty { get; set; }
    public int ItemCount { get; set; }
    public decimal RemainingDisassemblable { get; set; }
}

/// <summary>Production cost breakdown per ERPNext BOM Costing + WO actual cost tracking.</summary>
public class ProductionCostBreakdownDto
{
    public Guid WorkOrderId { get; set; }
    public string? WorkOrderNumber { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public decimal ProducedQty { get; set; }
    public decimal TotalRmCost { get; set; }
    public decimal ProcessLossQty { get; set; }
    public decimal ProcessLossValue { get; set; }
    public decimal AdditionalCosts { get; set; }
    public decimal TotalProductionCost { get; set; }
    public decimal FgUnitCost { get; set; }
    public decimal BomStandardCost { get; set; }
    public decimal CostVariance { get; set; }
    public decimal CostVariancePercent { get; set; }
}

/// <summary>Result DTO for Stock Entry creation from Work Order.</summary>
public class StockEntryResultDto
{
    public Guid StockEntryId { get; set; }
    public string? EntryNumber { get; set; }
    public string? EntryType { get; set; }
    public int ItemCount { get; set; }
    public decimal TotalValue { get; set; }
}

/// <summary>Input for creating a Manufacture Stock Entry from Work Order.</summary>
public class CreateManufactureStockEntryDto
{
    [Required] public Guid WorkOrderId { get; set; }
    [Required] [Range(0.0001, double.MaxValue)] public decimal FgQuantity { get; set; }
    public decimal ProcessLossQty { get; set; }
}

/// <summary>Details of available alternative finished goods for a Work Order (upstream PR #58479).</summary>
public class AlternativeFinishedGoodsDetailsDto
{
    public List<AlternativeFinishedGoodItemDto> AlternativeItems { get; set; } = new();
    public decimal AvailableQty { get; set; }
}

public class AlternativeFinishedGoodItemDto
{
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
}

/// <summary>Input for converting produced Work Order finished goods to alternative finished goods.</summary>
public class CreateFgConversionEntryDto
{
    [Required]
    public Guid WorkOrderId { get; set; }

    [Required]
    public Guid AlternativeItemId { get; set; }

    [Range(0.0001, double.MaxValue)]
    public decimal Quantity { get; set; }
}

// === Interface ===

public interface IManufacturingAppService : IApplicationService
{
    // BOM
    Task<BomDto> GetBomAsync(Guid id);
    Task<PagedResultDto<BomDto>> GetBomListAsync(MyERP.Shared.CompanyFilteredPagedRequestDto input);
    Task<BomDto> CreateBomAsync(CreateBomDto input);
    Task<BomDto> UpdateBomAsync(Guid id, CreateBomDto input);
    Task DeleteBomAsync(Guid id);
    Task<BomDto> UpdateBomCostAsync(Guid bomId);
    Task<ReplaceBomResultDto> ReplaceBomAsync(ReplaceBomDto input);
    Task<BomDiffResultDto> GetBomDiffAsync(BomDiffRequestDto input);
    Task<SubcontractingBomItemsDto> GetBomItemsForSubcontractingAsync(Guid itemId, Guid companyId, decimal fgQty = 1);
    Task<BomDto> CreateBomFromWorkOrderAsync(Guid workOrderId);

    // Work Order
    Task<WorkOrderDto> GetWorkOrderAsync(Guid id);
    Task<PagedResultDto<WorkOrderDto>> GetWorkOrderListAsync(GetWorkOrderListDto input);
    Task<WorkOrderDto> CreateWorkOrderAsync(CreateWorkOrderDto input);
    Task<WorkOrderDto> UpdateWorkOrderAsync(Guid id, CreateWorkOrderDto input);
    Task DeleteWorkOrderAsync(Guid id);
    Task<WorkOrderDto> SubmitWorkOrderAsync(Guid id);
    Task<WorkOrderDto> StartWorkOrderAsync(Guid id);
    Task<WorkOrderDto> RecordProductionAsync(Guid id, decimal quantity, decimal processLossQty = 0);
    Task<WorkOrderDto> StopWorkOrderAsync(Guid id);
    Task<WorkOrderDto> UnstopWorkOrderAsync(Guid id);
    Task<WorkOrderDto> CloseWorkOrderAsync(Guid id);
    Task<WorkOrderDto> CancelWorkOrderAsync(Guid id);

    // Material Consumption
    Task<MaterialConsumptionResultDto> CreateMaterialConsumptionAsync(CreateMaterialConsumptionDto input);

    // Material Transfer & Manufacture Stock Entry from Work Order
    Task<StockEntryResultDto> CreateMaterialTransferForManufactureAsync(Guid workOrderId, decimal? quantity = null);
    Task<MyERP.Purchasing.DTOs.MaterialRequestDto> CreateMaterialRequestFromWorkOrderAsync(Guid workOrderId, decimal? quantity = null);
    Task<StockEntryResultDto> CreateMaterialReturnForManufactureAsync(Guid workOrderId);
    Task<StockEntryResultDto> CreateManufactureStockEntryAsync(CreateManufactureStockEntryDto input);

    // Finished Good Conversion to Alternative FG (upstream PR #58479)
    Task<AlternativeFinishedGoodsDetailsDto> GetFgConversionDetailsAsync(Guid workOrderId);
    Task<StockEntryResultDto> CreateFgConversionEntryAsync(CreateFgConversionEntryDto input);

    // Job Cards for Work Order
    Task<PagedResultDto<WorkOrderJobCardDto>> GetWorkOrderJobCardsAsync(Guid workOrderId);
    Task<List<WorkOrderJobCardDto>> CreateJobCardsForWorkOrderAsync(Guid workOrderId);

    // Disassembly
    Task<DisassemblyResultDto> CreateDisassemblyStockEntryAsync(CreateDisassemblyDto input);

    // Batch WO from Sales Order
    Task<BatchCreateWorkOrdersResultDto> CreateWorkOrdersFromSalesOrderAsync(Guid salesOrderId);

    // Batch WO from Material Request (ERPNext PR #59584 / commit 6e24ef9cce)
    Task<BatchCreateWorkOrdersResultDto> CreateWorkOrdersFromMaterialRequestAsync(Guid materialRequestId);

    // Cost Analysis
    Task<ProductionCostBreakdownDto> GetProductionCostBreakdownAsync(Guid workOrderId);

    // Planning & Reporting
    Task<ProductionScheduleDto> GetProductionScheduleAsync(Guid companyId);
    Task<MaterialShortageAcrossOrdersDto> GetMaterialShortageAcrossOrdersAsync(Guid companyId);

    // Material Availability & Readiness
    Task<List<MaterialAvailabilityDto>> GetMaterialAvailabilityAsync(Guid workOrderId);
    Task<List<WorkOrderMaterialReadinessDto>> GetBatchMaterialReadinessAsync(Guid? companyId);

    // Open Work Orders, In Progress & Completed Reports (ERPNext PR #60657 / commit ff9e9f88af)
    Task<List<OpenWorkOrderItemDto>> GetOpenWorkOrdersReportAsync(Guid companyId);
    Task<List<WorkOrderInProgressItemDto>> GetWorkOrdersInProgressReportAsync(Guid companyId);
    Task<List<CompletedWorkOrderItemDto>> GetCompletedWorkOrdersReportAsync(Guid companyId);
}

/// <summary>
/// Lightweight Job Card summary for Work Order operations progress display.
/// </summary>
public class WorkOrderJobCardDto
{
    public Guid Id { get; set; }
    public int SequenceId { get; set; }
    public Guid OperationId { get; set; }
    public int Status { get; set; }
    public decimal ForQuantity { get; set; }
    public decimal CompletedQty { get; set; }
    public decimal TotalTimeInMins { get; set; }
    public decimal PlannedTimeInMins { get; set; }
    public string? OperationName { get; set; }
}

// === Subcontracting BOM DTOs ===

/// <summary>
/// Returned by GetBomItemsForSubcontractingAsync — BOM raw materials for subcontracting PO creation.
/// Per ERPNext: when creating a subcontracting PO, BOM components auto-populate as supplied items.
/// </summary>
public class SubcontractingBomItemsDto
{
    public Guid? BomId { get; set; }
    public string? BomNumber { get; set; }
    public Guid? FgItemId { get; set; }
    public decimal FgQty { get; set; }
    public Guid? SourceWarehouseId { get; set; }
    public List<SubcontractingBomItemLineDto> Items { get; set; } = new();
}

public class SubcontractingBomItemLineDto
{
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = "";
    public string ItemCode { get; set; } = "";
    public decimal RequiredQty { get; set; }
    public decimal Rate { get; set; }
    public string Uom { get; set; } = "Unit";
    public Guid? SourceWarehouseId { get; set; }
}

/// <summary>
/// Per-item material availability for a Work Order.
/// Per ERPNext: shown before starting production to verify material readiness.
/// </summary>
public class MaterialAvailabilityDto
{
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = "—";
    public string ItemCode { get; set; } = "—";
    public decimal RequiredQty { get; set; }
    public decimal TransferredQty { get; set; }
    public decimal PendingQty { get; set; }
    public decimal AvailableQty { get; set; }
    public decimal Shortage { get; set; }
    public bool HasSufficientStock { get; set; }
    public Guid WarehouseId { get; set; }
}

/// <summary>Per-WO material readiness summary for dashboard display.</summary>
public class WorkOrderMaterialReadinessDto
{
    public Guid WorkOrderId { get; set; }
    public string WorkOrderNumber { get; set; } = "—";
    public string ItemName { get; set; } = "—";

    /// <summary>All materials available — production can start immediately.</summary>
    public bool IsReady { get; set; }

    /// <summary>Some materials transferred but not all.</summary>
    public bool IsPartial { get; set; }

    /// <summary>Critical shortage exists — production blocked.</summary>
    public bool HasShortage { get; set; }

    public int TotalMaterials { get; set; }
    public int MaterialsAvailable { get; set; }
    public int MaterialsShort { get; set; }
    public decimal TotalShortageValue { get; set; }

    /// <summary>"Ready" | "Partial" | "Blocked"</summary>
    public string ReadinessStatus => IsReady ? "Ready" : HasShortage ? "Blocked" : "Partial";
}

// === Production Schedule DTOs ===

public class ProductionScheduleItemDto
{
    public Guid WorkOrderId { get; set; }
    public string WorkOrderNumber { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal ProducedQuantity { get; set; }
    public decimal PercentComplete { get; set; }
    public int Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public DateTime? PlannedStartDate { get; set; }
    public DateTime? PlannedEndDate { get; set; }
    public DateTime? ActualStartDate { get; set; }
    public DateTime? ActualEndDate { get; set; }
    public bool IsOverdue { get; set; }
    public int DaysOverdue { get; set; }
    public string StatusColor { get; set; } = "secondary";
}

public class ProductionScheduleDto
{
    public List<ProductionScheduleItemDto> Items { get; set; } = new();
    public int TotalOrders { get; set; }
    public int NotStarted { get; set; }
    public int InProcess { get; set; }
    public int Completed { get; set; }
    public int Overdue { get; set; }
    public decimal OverallCompletionRate { get; set; }
}

public class OpenWorkOrderItemDto
{
    public Guid WorkOrderId { get; set; }
    public string WorkOrderNumber { get; set; } = string.Empty;
    public DateTime CreationTime { get; set; }
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal ProducedQuantity { get; set; }
    public decimal RemainingQuantity => Math.Max(0, Quantity - ProducedQuantity);
    public int Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public DateTime? PlannedStartDate { get; set; }
    public DateTime? PlannedEndDate { get; set; }
}

public class WorkOrderInProgressItemDto
{
    public Guid WorkOrderId { get; set; }
    public string WorkOrderNumber { get; set; } = string.Empty;
    public DateTime CreationTime { get; set; }
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal ProducedQuantity { get; set; }
    public decimal ProcessLossQty { get; set; }
    public decimal RemainingQuantity => Math.Max(0, Quantity - ProducedQuantity - ProcessLossQty);
    public int Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public DateTime? PlannedStartDate { get; set; }
    public DateTime? PlannedEndDate { get; set; }
    public int StockEntryCount { get; set; }
}

public class CompletedWorkOrderItemDto
{
    public Guid WorkOrderId { get; set; }
    public string WorkOrderNumber { get; set; } = string.Empty;
    public DateTime CreationTime { get; set; }
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal ProducedQuantity { get; set; }
    public decimal ProcessLossQty { get; set; }
    public int Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public DateTime? PlannedStartDate { get; set; }
    public DateTime? PlannedEndDate { get; set; }
    public DateTime? ActualStartDate { get; set; }
    public DateTime? ActualEndDate { get; set; }
}

// === Cross-WO Material Shortage Summary DTOs ===

public class MaterialShortageItemDto
{
    public Guid ItemId { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public decimal TotalRequired { get; set; }
    public decimal TotalAvailable { get; set; }
    public decimal ShortageQty { get; set; }
    public int AffectedWorkOrders { get; set; }
    public string MostUrgentWO { get; set; } = string.Empty;
}

public class MaterialShortageAcrossOrdersDto
{
    public List<MaterialShortageItemDto> Items { get; set; } = new();
    public int TotalItemsShort { get; set; }
    public int TotalAffectedOrders { get; set; }
    public decimal TotalShortageValue { get; set; }
}

// === Batch Work Order Creation DTOs ===

public class BatchCreateWorkOrdersResultDto
{
    public int CreatedCount { get; set; }
    public int SkippedCount { get; set; }
    public List<CreatedWorkOrderInfo> WorkOrders { get; set; } = new();
}

public class CreatedWorkOrderInfo
{
    public Guid WorkOrderId { get; set; }
    public string WorkOrderNumber { get; set; } = string.Empty;
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; }
}
