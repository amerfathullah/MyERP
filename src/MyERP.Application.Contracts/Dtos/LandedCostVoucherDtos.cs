using System;
using MyERP.Core;
using MyERP.Inventory;
using Volo.Abp.Application.Dtos;

namespace MyERP.Dtos;

public class LandedCostVoucherDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public string? VoucherNumber { get; set; }
    public DateTime PostingDate { get; set; }
    public LandedCostDistributionMethod DistributionMethod { get; set; }
    public DocumentStatus Status { get; set; }
    public decimal TotalCharges { get; set; }
    public decimal TotalDistributedAmount { get; set; }
    public string? Notes { get; set; }
    public LandedCostItemDto[] Items { get; set; } = [];
    public LandedCostChargeDto[] Charges { get; set; } = [];
    public DateTime CreationTime { get; set; }
}

public class LandedCostItemDto : EntityDto<Guid>
{
    public Guid ReceiptId { get; set; }
    public string ReceiptType { get; set; } = null!;
    public string? ReceiptNumber { get; set; }
    public Guid? ReceiptItemId { get; set; }
    public Guid? WarehouseId { get; set; }
    public string? WarehouseName { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemCode { get; set; }
    public string? ItemName { get; set; }
    public string? Description { get; set; }
    public decimal Quantity { get; set; }
    public decimal Amount { get; set; }
    public decimal ApplicableCharges { get; set; }
}

public class LandedCostChargeDto : EntityDto<Guid>
{
    public string Description { get; set; } = null!;
    public Guid ExpenseAccountId { get; set; }
    public string? ExpenseAccountName { get; set; }
    public decimal Amount { get; set; }
    public string? CurrencyCode { get; set; }
    public decimal ExchangeRate { get; set; }
    public decimal BaseAmount { get; set; }
    public Guid? CostCenterId { get; set; }
    public Guid? ProjectId { get; set; }
}

public class CreateLandedCostVoucherDto
{
    public Guid CompanyId { get; set; }
    public DateTime PostingDate { get; set; }
    public LandedCostDistributionMethod DistributionMethod { get; set; } = LandedCostDistributionMethod.BasedOnAmount;
    public string? Notes { get; set; }
    public CreateLandedCostItemDto[] Items { get; set; } = [];
    public CreateLandedCostChargeDto[] Charges { get; set; } = [];
}

public class CreateLandedCostItemDto
{
    public Guid ReceiptId { get; set; }
    public string ReceiptType { get; set; } = null!;
    /// <summary>Row of the receipt. Leave empty to spread the charge over every row of the item.</summary>
    public Guid? ReceiptItemId { get; set; }
    public Guid ItemId { get; set; }
    public string? Description { get; set; }
    public decimal Quantity { get; set; }
    public decimal Amount { get; set; }
    /// <summary>Read only when charges are distributed manually.</summary>
    public decimal ApplicableCharges { get; set; }
}

public class CreateLandedCostChargeDto
{
    public string Description { get; set; } = null!;
    public Guid ExpenseAccountId { get; set; }
    /// <summary>Amount in the charge account's currency.</summary>
    public decimal Amount { get; set; }
    /// <summary>Rate to company currency. Leave empty to use the rate on file for the posting date.</summary>
    public decimal? ExchangeRate { get; set; }
    public Guid? CostCenterId { get; set; }
    public Guid? ProjectId { get; set; }
}

public class GetLandedCostVoucherListDto : PagedAndSortedResultRequestDto
{
    public Guid? CompanyId { get; set; }
    public string? Filter { get; set; }
}

public class GetLandedCostReceiptItemsInput
{
    public Guid CompanyId { get; set; }
    public string ReceiptType { get; set; } = "PurchaseReceipt"; // PurchaseReceipt, PurchaseInvoice, StockEntry, SubcontractingReceipt
    public System.Collections.Generic.List<Guid> ReceiptIds { get; set; } = new();
}

public class GetEligibleLandedCostReceiptsInput
{
    public Guid CompanyId { get; set; }
    public string ReceiptType { get; set; } = "PurchaseReceipt";
}

public class LandedCostReceiptLookupDto
{
    public Guid Id { get; set; }
    public string ReceiptType { get; set; } = string.Empty;
    public string DocumentNumber { get; set; } = string.Empty;
    public DateTime PostingDate { get; set; }
}

public class CalculateLandedCostDistributionDto
{
    public LandedCostDistributionMethod DistributionMethod { get; set; } = LandedCostDistributionMethod.BasedOnAmount;
    public decimal TotalCharges { get; set; }
    public System.Collections.Generic.List<CreateLandedCostChargeDto> Charges { get; set; } = new();
    public System.Collections.Generic.List<LandedCostItemDto> Items { get; set; } = new();
}

public class LandedCostDistributionResultDto
{
    public decimal TotalCharges { get; set; }
    public decimal TotalDistributedAmount { get; set; }
    public System.Collections.Generic.List<LandedCostItemDto> DistributedItems { get; set; } = new();
}
