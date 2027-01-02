using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Volo.Abp.Application.Dtos;

namespace MyERP.Sales;

public class PaymentScheduleDto
{
    public Guid Id { get; set; }
    public DateTime DueDate { get; set; }
    public decimal InvoicePortion { get; set; }
    public decimal PaymentAmount { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal Outstanding { get; set; }
    public decimal BasePaymentAmount { get; set; }
    public decimal BaseOutstanding { get; set; }

    // Early Payment Discount fields (per ERPNext payment_schedule.discount_type)
    public string? DiscountType { get; set; }
    public decimal DiscountPercentage { get; set; }
    public DateTime? DiscountValidTill { get; set; }
    public decimal DiscountedAmount { get; set; }
}

public class SalesTeamEntryDto
{
    public Guid SalesPersonId { get; set; }
    public string? SalesPersonName { get; set; }
    public decimal AllocatedPercentage { get; set; }
    public decimal AllocatedAmount { get; set; }
    public decimal CommissionRate { get; set; }
    public decimal Incentives { get; set; }
}

public class SalesTeamAllocationInputDto
{
    [Required]
    public Guid SalesPersonId { get; set; }

    [Range(0, 100)]
    public decimal AllocatedPercentage { get; set; }

    /// <summary>Row-level commission rate override. Falls back to the Sales Person's own rate when null.</summary>
    [Range(0, 100)]
    public decimal? CommissionRate { get; set; }
}

public class InvoicePaymentHistoryDto
{
    public Guid Id { get; set; }
    public string? PaymentNumber { get; set; }
    public DateTime PostingDate { get; set; }
    public string? PaymentType { get; set; }
    public decimal Amount { get; set; }
}

public class SalesInvoiceDto : FullAuditedEntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public string InvoiceNumber { get; set; } = null!;
    public DateTime IssueDate { get; set; }
    public DateTime? DueDate { get; set; }
    public string? CustomerPoNumber { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public Guid CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public Guid? ContactPersonId { get; set; }
    public Guid? ShippingContactPersonId { get; set; }
    public string CurrencyCode { get; set; } = null!;
    public decimal ExchangeRate { get; set; } = 1m;
    public Guid? PriceListId { get; set; }
    public decimal NetTotal { get; set; }
    public decimal AdditionalDiscountPercentage { get; set; }
    public decimal DiscountAmount { get; set; }
    public string? ApplyDiscountOn { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal GrandTotal { get; set; }
    public decimal AmountPaid { get; set; }
    public decimal WriteOffAmount { get; set; }
    public decimal TotalAdvance { get; set; }
    public int LoyaltyPointsRedeemed { get; set; }
    public decimal LoyaltyRedemptionAmount { get; set; }
    public int LoyaltyPointsEarned { get; set; }
    public Guid? LoyaltyProgramId { get; set; }
    public decimal OutstandingAmount { get; set; }
    public decimal BaseNetTotal { get; set; }
    public decimal BaseTaxAmount { get; set; }
    public decimal BaseGrandTotal { get; set; }
    public decimal BaseOutstandingAmount { get; set; }
    public string Status { get; set; } = null!;
    public EInvoiceDocumentType? EInvoiceDocType { get; set; }
    public string? EInvoiceStatus { get; set; }
    public string? LhdnUuid { get; set; }
    public string? LhdnLongId { get; set; }
    public DateTime? LhdnValidationDate { get; set; }
    public string? QrCodeUrl { get; set; }
    public Guid? LhdnSubmissionId { get; set; }
    public DateTime? LhdnSubmittedAt { get; set; }
    public string? LhdnErrorReason { get; set; }
    public bool IsSubmitToLhdn { get; set; } = true;
    public bool IsReturn { get; set; }
    public bool IsDebitNote { get; set; }
    public bool IsReturnRefund { get; set; }
    public bool UpdateBilledAmountInSalesOrder { get; set; } = true;
    public Guid? ReturnAgainstId { get; set; }
    public string? OriginalInvoiceNumber { get; set; }
    public string? OriginalInvoiceUuid { get; set; }
    public Guid? AmendedFromId { get; set; }
    public int AmendmentIndex { get; set; }
    public Guid DebitToAccountId { get; set; }
    public Guid? CostCenterId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? SalesPartnerId { get; set; }
    public decimal CommissionRate { get; set; }
    public bool IsPos { get; set; }
    public bool IsConsolidated { get; set; }
    /// <summary>Created by LHDN consolidation only to be submitted to LHDN; never posted to the ledger.</summary>
    public bool IsEInvoiceOnly { get; set; }
    public bool IsDiscounted { get; set; }
    public Guid? ConsolidatedSalesInvoiceId { get; set; }
    public string? ConsolidatedSalesInvoiceNumber { get; set; }
    public string? BuyerTin { get; set; }
    public string? SupplierTin { get; set; }
    public Guid? PosProfileId { get; set; }

    /// <summary>Days past due date. 0 when not overdue or no due date.</summary>
    public int DaysOverdue { get; set; }

    /// <summary>True when posted, has outstanding, past due date, and not a return.</summary>
    public bool IsOverdue { get; set; }

    public List<SalesInvoiceItemDto> Items { get; set; } = new();

    /// <summary>Commission split across sales persons. Empty when no commission is tracked.</summary>
    public List<SalesTeamEntryDto> SalesTeam { get; set; } = new();

    /// <summary>Sum of SalesTeam.Incentives — total commission payable on this invoice.</summary>
    public decimal TotalCommission { get; set; }

    /// <summary>Set when auto-created from an inter-company Purchase Invoice, or when this SI auto-created one.</summary>
    public Guid? InterCompanyPurchaseInvoiceId { get; set; }
    public string? InterCompanyPurchaseInvoiceNumber { get; set; }
    public string? InterCompanyCompanyName { get; set; }
    /// <summary>True when the invoice customer represents another company (enables inter-company Purchase Invoice creation).</summary>
    public bool IsInternalCustomer { get; set; }
    /// <summary>True when posted, non-return, internal customer, not created from counterpart PI, and uninvoiced qty remains.</summary>
    public bool CanCreateInterCompanyPurchaseInvoice { get; set; }
    public Guid? TermsAndConditionsId { get; set; }
    public string? Terms { get; set; }
    public string? Notes { get; set; }
}

public class SalesInvoiceItemDto
{
    public Guid Id { get; set; }
    public Guid ItemId { get; set; }
    public string Description { get; set; } = null!;
    public string Uom { get; set; } = null!;
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal LineTotal { get; set; }
    public decimal ValuationRate { get; set; }
    public decimal GrossProfit { get; set; }
    public bool EnableDeferredRevenue { get; set; }
    public Guid? DeferredRevenueAccountId { get; set; }
    public DateTime? ServiceStartDate { get; set; }
    public DateTime? ServiceEndDate { get; set; }
    public DateTime? ServiceStopDate { get; set; }
    public bool IsFixedAsset { get; set; }
    public Guid? AssetId { get; set; }
    /// <summary>Number and name of the asset. Only filled when a single invoice is read.</summary>
    public string? AssetDisplayName { get; set; }
    /// <summary>Gross and book value the asset had when it was sold. Empty until submitted.</summary>
    public decimal? AssetGrossValue { get; set; }
    public decimal? AssetValueAfterDepreciation { get; set; }
    public Guid? ProductBundleId { get; set; }
    public string? ClassificationCode { get; set; }
    public Guid? PurchaseInvoiceItemId { get; set; }
}

/// <summary>Employee time log charged on a Sales Invoice.</summary>
public class SalesInvoiceTimesheetDto : EntityDto<Guid>
{
    public Guid TimesheetId { get; set; }
    public string? EmployeeName { get; set; }
    public string ActivityType { get; set; } = null!;
    public string? Description { get; set; }
    public DateTime? FromTime { get; set; }
    public decimal BillingHours { get; set; }

    /// <summary>In invoice currency.</summary>
    public decimal BillingAmount { get; set; }
}

public class CreateSalesInvoiceDto
{
    [Required]
    public Guid CompanyId { get; set; }

    [Required]
    public Guid CustomerId { get; set; }

    public Guid? ContactPersonId { get; set; }
    public Guid? ShippingContactPersonId { get; set; }

    [Required]
    public DateTime IssueDate { get; set; }

    public DateTime? DueDate { get; set; }

    [StringLength(SalesInvoiceConsts.MaxCustomerPoLength)]
    public string? CustomerPoNumber { get; set; }

    public DateTime? FromDate { get; set; }

    public DateTime? ToDate { get; set; }

    [StringLength(SalesInvoiceConsts.MaxCurrencyCodeLength)]
    public string CurrencyCode { get; set; } = "MYR";

    /// <summary>Selling Price List. When omitted, defaults from Customer.DefaultPriceListId.</summary>
    public Guid? PriceListId { get; set; }

    public Guid? TermsAndConditionsId { get; set; }
    [StringLength(SalesInvoiceConsts.MaxTermsLength)]
    public string? Terms { get; set; }
    public string? Notes { get; set; }

    public Guid? PaymentTermsTemplateId { get; set; }
    public bool IsReturn { get; set; }
    public bool IsDebitNote { get; set; }
    public bool IsReturnRefund { get; set; }
    public bool UpdateBilledAmountInSalesOrder { get; set; } = true;
    public Guid? ReturnAgainstId { get; set; }
    public string? OriginalInvoiceNumber { get; set; }
    public string? OriginalInvoiceUuid { get; set; }

    /// <summary>Mark as opening balance invoice (data migration). Blocks update_stock, clears payment terms.</summary>
    public bool IsOpening { get; set; }

    /// <summary>Cost center for departmental P&L attribution (per ERPNext: mandatory for P&L accounts).</summary>
    public Guid? CostCenterId { get; set; }

    /// <summary>Project the invoice belongs to. Time logs are billed from the timesheet screens.</summary>
    public Guid? ProjectId { get; set; }
    public Guid? SalesPartnerId { get; set; }
    public decimal CommissionRate { get; set; }
    public decimal TotalCommission { get; set; }

    /// <summary>When true, stock is deducted on invoice submit (POS/direct sale without DN).</summary>
    public bool UpdateStock { get; set; }

    /// <summary>Warehouse for stock deduction when UpdateStock=true.</summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>If true, this invoice is created from a POS terminal/session.</summary>
    public bool IsPos { get; set; }

    /// <summary>If true, this is a consolidated summary invoice created from POS closing.</summary>
    public bool IsConsolidated { get; set; }

    /// <summary>If this is an original invoice merged into a consolidated invoice, the target consolidated SI ID.</summary>
    public Guid? ConsolidatedSalesInvoiceId { get; set; }

    /// <summary>Buyer TIN override for LHDN e-Invoice.</summary>
    public string? BuyerTin { get; set; }

    /// <summary>Supplier TIN override for LHDN e-Invoice.</summary>
    public string? SupplierTin { get; set; }

    /// <summary>LHDN e-Invoice document type (Invoice=1, CreditNote=2, DebitNote=3, RefundNote=4). When omitted, auto-derived from IsReturn.</summary>
    public EInvoiceDocumentType? EInvoiceDocType { get; set; }

    /// <summary>Whether this sales invoice should be submitted to LHDN e-Invoice.</summary>
    public bool IsSubmitToLhdn { get; set; } = true;

    /// <summary>Linked POS Profile for POS invoices. Per ERPNext PR #46907 / commit 3de1b22480.</summary>
    public Guid? PosProfileId { get; set; }

    /// <summary>Coupon code to apply pricing discount (validated + recorded on creation).</summary>
    public string? CouponCode { get; set; }

    /// <summary>Loyalty points to redeem against this invoice (reduces payable amount).</summary>
    public int LoyaltyPointsToRedeem { get; set; }

    /// <summary>
    /// Document-level additional discount percentage (0–100, validated against Item.MaxDiscount per ERPNext validate_max_discount).
    /// </summary>
    public decimal AdditionalDiscountPercentage { get; set; }

    /// <summary>
    /// Document-level discount amount (per ERPNext additional_discount_section).
    /// Reduces net total and tax in proportion. Takes precedence over the percentage when both are given.
    /// </summary>
    public decimal DiscountAmount { get; set; }

    /// <summary>"GrandTotal" (default) or "NetTotal" — the total the discount refers to.</summary>
    [StringLength(20)]
    public string? ApplyDiscountOn { get; set; }

    [Required]
    [MinLength(1)]
    public List<CreateSalesInvoiceItemDto> Items { get; set; } = new();

    /// <summary>
    /// Commission split across sales persons (per ERPNext Sales Team child table).
    /// When provided, AllocatedPercentage across all rows must sum to exactly 100.
    /// </summary>
    public List<SalesTeamAllocationInputDto>? SalesTeam { get; set; }
}

public class CreateSalesInvoiceItemDto
{
    [Required]
    public Guid ItemId { get; set; }

    [Required]
    [StringLength(500)]
    public string Description { get; set; } = null!;

    /// <summary>Quantity (positive for normal invoices, negative for credit notes/returns).</summary>
    [Required]
    public decimal Quantity { get; set; }

    [Required]
    [Range(0, double.MaxValue)]
    public decimal UnitPrice { get; set; }

    /// <summary>Row tax before the document discount, always positive. Subtracted on returns.</summary>
    [Range(0, double.MaxValue)]
    public decimal TaxAmount { get; set; }

    [StringLength(20)]
    public string Uom { get; set; } = "Unit";

    public Guid? SalesOrderItemId { get; set; }
    public Guid? DeliveryNoteItemId { get; set; }

    public bool EnableDeferredRevenue { get; set; }
    public Guid? DeferredRevenueAccountId { get; set; }
    public DateTime? ServiceStartDate { get; set; }
    public DateTime? ServiceEndDate { get; set; }
    public DateTime? ServiceStopDate { get; set; }
    public bool IsFixedAsset { get; set; }
    public Guid? AssetId { get; set; }
    public decimal? ConversionFactor { get; set; }
    public Guid? ProductBundleId { get; set; }
    [StringLength(EInvoice.EInvoiceConsts.MaxClassificationInputLength)]
    public string? ClassificationCode { get; set; }
}

/// <summary>
/// Creates a consolidated Sales Invoice from multiple submitted Delivery Notes.
/// Per ERPNext: primary billing workflow for goods-based businesses (deliver daily, invoice weekly/monthly).
/// All DNs must belong to the same customer and company.
/// </summary>
public class CreateInvoiceFromDeliveryNotesDto
{
    [Required]
    public Guid CompanyId { get; set; }

    [Required]
    public Guid CustomerId { get; set; }

    /// <summary>List of Delivery Note IDs to consolidate into one invoice.</summary>
    [Required]
    [MinLength(1)]
    public List<Guid> DeliveryNoteIds { get; set; } = new();

    public DateTime? IssueDate { get; set; }

    [StringLength(SalesInvoiceConsts.MaxCurrencyCodeLength)]
    public string CurrencyCode { get; set; } = "MYR";

    public Guid? PaymentTermsTemplateId { get; set; }

    public string? Notes { get; set; }
}

/// <summary>
/// KPI summary for the Sales Invoice list page.
/// Enables dashboard-style cards (outstanding, overdue, monthly revenue) without fetching all invoices.
/// </summary>
public class SalesInvoiceListSummaryDto
{
    /// <summary>Total outstanding amount across all posted non-return invoices.</summary>
    public decimal TotalOutstanding { get; set; }

    /// <summary>Number of invoices with outstanding > 0 and past due date.</summary>
    public int OverdueCount { get; set; }

    /// <summary>Total overdue amount (sum of outstanding on past-due invoices).</summary>
    public decimal OverdueAmount { get; set; }

    /// <summary>Revenue posted this month (sum of GrandTotal for invoices posted this calendar month).</summary>
    public decimal MonthlyRevenue { get; set; }

    /// <summary>Number of invoices posted this month.</summary>
    public int MonthlyInvoiceCount { get; set; }

    /// <summary>Total number of posted invoices (all time for this company).</summary>
    public int PostedInvoiceCount { get; set; }
}

