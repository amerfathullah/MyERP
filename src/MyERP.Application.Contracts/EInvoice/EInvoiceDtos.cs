using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Volo.Abp.Application.Dtos;

namespace MyERP.EInvoice;

public class EInvoiceSubmissionDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public string? SubmissionUid { get; set; }
    public string? DocumentUuid { get; set; }
    public string? LongId { get; set; }
    public string SourceDocumentType { get; set; } = null!;
    public Guid SourceDocumentId { get; set; }
    public string? SourceDocumentNumber { get; set; }
    public string DocumentTypeCode { get; set; } = null!;
    public string Status { get; set; } = null!;
    public string? Reason { get; set; }
    public string? RawResponse { get; set; }
    public string? QrCodeUrl { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public DateTime? ValidatedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
}

public class SubmitEInvoiceDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required][StringLength(50)] public string SourceDocumentType { get; set; } = null!;
    [Required] public Guid SourceDocumentId { get; set; }
    [StringLength(5)] public string DocumentTypeCode { get; set; } = "01";
    /// <summary>
    /// When true (explicit user-initiated "Submit to LHDN" action), disabled LHDN settings or
    /// unchecked IsSubmitToLhdn throw a validation error instead of silently returning NotSubmitted
    /// (per myinvois commit d9adf36).
    /// </summary>
    public bool IsExplicitManualSubmission { get; set; }
}

public class CancelEInvoiceDto
{
    [Required] public Guid SubmissionId { get; set; }
    [Required][StringLength(500)] public string Reason { get; set; } = null!;
}

public class RejectEInvoiceDto
{
    [Required] public Guid SubmissionId { get; set; }
    [Required][StringLength(300)] public string Reason { get; set; } = null!;
}

public class GetEInvoiceSubmissionListDto : PagedAndSortedResultRequestDto
{
    public Guid? CompanyId { get; set; }
    public string? Status { get; set; }
    public string? SourceDocumentType { get; set; }
    public string? Filter { get; set; }
}

public class ValidateTaxpayerTinDto
{
    [Required][StringLength(50)] public string Tin { get; set; } = null!;
    [Required][StringLength(20)] public string IdType { get; set; } = "BRN";
    [Required][StringLength(50)] public string IdValue { get; set; } = null!;
}

public class TaxpayerTinValidationResultDto
{
    public bool IsValid { get; set; }
    public int StatusCode { get; set; }
    public string? Tin { get; set; }
    public string? IdType { get; set; }
    public string? IdValue { get; set; }
    public string? ErrorMessage { get; set; }
}

public class GetRecentLhdnDocumentsDto
{
    public int PageNo { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    public string? Direction { get; set; }
    public string? Status { get; set; }
}

public class LhdnRecentDocumentsResultDto
{
    public bool IsSuccess { get; set; }
    public int TotalCount { get; set; }
    public List<LhdnRecentDocumentDto> Documents { get; set; } = new();
    public string? ErrorMessage { get; set; }
}

public class LhdnRecentDocumentDto
{
    public string? Uuid { get; set; }
    public string? SubmissionUid { get; set; }
    public string? LongId { get; set; }
    public string? InternalId { get; set; }
    public string? TypeName { get; set; }
    public string? IssuerTin { get; set; }
    public string? IssuerName { get; set; }
    public string? ReceiverId { get; set; }
    public string? ReceiverName { get; set; }
    public DateTime? DateTimeIssued { get; set; }
    public DateTime? DateTimeReceived { get; set; }
    public DateTime? DateTimeValidated { get; set; }
    public decimal? TotalExcludingTax { get; set; }
    public decimal? TotalPayableAmount { get; set; }
    public string? Status { get; set; }
    public string? Direction { get; set; }
    public string? DocumentStatusReason { get; set; }
    public string? QrCodeUrl { get; set; }
}

public class RejectLhdnDocumentByUuidDto
{
    [Required][StringLength(100)] public string DocumentUuid { get; set; } = null!;
    [Required][StringLength(300)] public string Reason { get; set; } = null!;
}

public class LhdnDocumentRawDto
{
    public bool IsSuccess { get; set; }
    public string? Uuid { get; set; }
    public string? InternalId { get; set; }
    public string? Status { get; set; }
    public string? Document { get; set; }
    public string? RawJson { get; set; }
    public string? ErrorMessage { get; set; }
}

public class BatchSubmitEInvoiceDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public string SourceDocumentType { get; set; } = "SalesInvoice";
    [Required] public List<Guid> DocumentIds { get; set; } = new();
}

public class BatchSubmitResultDto
{
    public int TotalRequested { get; set; }
    public int SucceededCount { get; set; }
    public int FailedCount { get; set; }
    public int SkippedCount { get; set; }
    public List<BatchSubmitItemResult> Results { get; set; } = new();
}

public class BatchSubmitItemResult
{
    public Guid DocumentId { get; set; }
    public string DocumentNumber { get; set; } = null!;
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public string? LhdnUuid { get; set; }
    public string? Status { get; set; }
}

public class ConsolidateInvoicesDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public List<Guid> InvoiceIds { get; set; } = new();
}

public class SearchTaxpayerDto
{
    [StringLength(20)]
    public string? IdType { get; set; } = "BRN";

    [StringLength(50)]
    public string? IdValue { get; set; }

    [StringLength(200)]
    public string? TaxpayerName { get; set; }

    public Guid? CustomerId { get; set; }
    public Guid? SupplierId { get; set; }
    public Guid? CompanyId { get; set; }
    public Guid? SalesInvoiceId { get; set; }
    public Guid? PurchaseInvoiceId { get; set; }
}

public class LhdnStatusReportRequestDto
{
    public Guid? CompanyId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public string? Status { get; set; }
}

public class LhdnStatusReportItemDto
{
    public Guid InvoiceId { get; set; }
    public string InvoiceNumber { get; set; } = null!;
    public DateTime PostingDate { get; set; }
    public string PartyName { get; set; } = null!;
    public decimal GrandTotal { get; set; }
    public decimal TaxAmount { get; set; }
    public string Status { get; set; } = null!;
    public string? DocumentUuid { get; set; }
    public string? QrCodeUrl { get; set; }
    public DateTime? SubmittedAt { get; set; }
}

public class LhdnVatReportRequestDto
{
    public Guid? CompanyId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
}

public class LhdnVatCategorySummaryDto
{
    public string CategoryCode { get; set; } = null!;
    public string CategoryName { get; set; } = null!;
    public decimal Amount { get; set; }
    public decimal Adjustment { get; set; }
    public decimal VatAmount { get; set; }
}

public class LhdnVatReportDto
{
    public List<LhdnVatCategorySummaryDto> SalesCategories { get; set; } = new();
    public List<LhdnVatCategorySummaryDto> PurchaseCategories { get; set; } = new();
    public decimal TotalSalesAmount { get; set; }
    public decimal TotalSalesAdjustment { get; set; }
    public decimal TotalSalesVat { get; set; }
    public decimal TotalPurchaseAmount { get; set; }
    public decimal TotalPurchaseAdjustment { get; set; }
    public decimal TotalPurchaseVat { get; set; }
    public decimal NetVatPayable { get; set; }
}

public class LhdnDashboardStatsDto
{
    public int SalesValid { get; set; }
    public int SalesInvalid { get; set; }
    public int SalesSubmitted { get; set; }
    public int SalesCancelled { get; set; }
    public int SalesFailed { get; set; }
    public int SalesNotSubmitted { get; set; }

    public int PurchaseValid { get; set; }
    public int PurchaseInvalid { get; set; }
    public int PurchaseSubmitted { get; set; }
    public int PurchaseCancelled { get; set; }
    public int PurchaseFailed { get; set; }
    public int PurchaseNotSubmitted { get; set; }
}

public class LhdnMonthlyTrendDto
{
    public string Month { get; set; } = string.Empty;
    public int Valid { get; set; }
    public int Invalid { get; set; }
    public int Submitted { get; set; }
}

public class GetConsolidationCandidatesInputDto
{
    public Guid? CompanyId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public decimal? MaxAmount { get; set; }
}

public class ConsolidationCandidateDto
{
    public Guid InvoiceId { get; set; }
    public string InvoiceNumber { get; set; } = null!;
    public DateTime IssueDate { get; set; }
    public Guid CustomerId { get; set; }
    public string CustomerName { get; set; } = null!;
    public decimal GrandTotal { get; set; }
    public int ItemCount { get; set; }
    public string CurrencyCode { get; set; } = "MYR";
    public bool IsEligible { get; set; } = true;
}

public class EInvoiceConsolidationDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public Guid ConsolidatedInvoiceId { get; set; }
    public string ConsolidatedInvoiceNumber { get; set; } = null!;
    public DateTime ConsolidatedIssueDate { get; set; }
    public decimal ConsolidatedGrandTotal { get; set; }
    public string? LhdnUuid { get; set; }
    public Guid? LhdnSubmissionId { get; set; }
    public DateTime? LhdnSubmittedAt { get; set; }
    public string? EInvoiceStatus { get; set; }
    public string? QrCodeUrl { get; set; }
    public List<ConsolidationCandidateDto> OriginalInvoices { get; set; } = new();
    public DateTime CreationTime { get; set; }
}

public class GetConsolidationsInputDto : PagedAndSortedResultRequestDto
{
    public Guid? CompanyId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
}

public class LhdnSuccessLogDto : EntityDto<Guid>
{
    public Guid CompanyId { get; set; }
    public Guid SubmissionId { get; set; }
    public string DocumentUuid { get; set; } = null!;
    public string? LongId { get; set; }
    public string SourceDocumentType { get; set; } = null!;
    public Guid SourceDocumentId { get; set; }
    public string? SourceDocumentNumber { get; set; }
    public string DocumentTypeCode { get; set; } = "01";
    public DateTime SubmittedAt { get; set; }
    public DateTime? ValidatedAt { get; set; }
    public string? ResponseJson { get; set; }
    public string? QrCodeUrl { get; set; }
    public decimal GrandTotal { get; set; }
    public string CurrencyCode { get; set; } = "MYR";
}

public class GetLhdnSuccessLogsInputDto : PagedAndSortedResultRequestDto
{
    public Guid? CompanyId { get; set; }
    public string? SourceDocumentType { get; set; }
    public string? SearchFilter { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
}

public class SearchLhdnDocumentsDto
{
    public string? Uuid { get; set; }
    public DateTime? SubmissionDateFrom { get; set; }
    public DateTime? SubmissionDateTo { get; set; }
    public DateTime? IssueDateFrom { get; set; }
    public DateTime? IssueDateTo { get; set; }
    public string? Direction { get; set; }
    public string? Status { get; set; }
    public string? DocumentType { get; set; }
    public string? ReceiverId { get; set; }
    public string? IssuerId { get; set; }
    public int PageNo { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}

public class LhdnValidationStepDto
{
    public string? Name { get; set; }
    public string? Status { get; set; }
    public string? ErrorMessage { get; set; }
}

public class LhdnDocumentDetailsDto
{
    public bool IsSuccess { get; set; }
    public string? Uuid { get; set; }
    public string? SubmissionUid { get; set; }
    public string? LongId { get; set; }
    public string? InternalId { get; set; }
    public string? Status { get; set; }
    public string? DocumentStatusReason { get; set; }
    public DateTime? DateTimeIssued { get; set; }
    public DateTime? DateTimeValidated { get; set; }
    public string? QrCodeUrl { get; set; }
    public List<LhdnValidationStepDto> ValidationSteps { get; set; } = new();
    public string? RawJson { get; set; }
    public string? ErrorMessage { get; set; }
}

public class GetLhdnNotificationsDto
{
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public string? Type { get; set; }
    public string? Language { get; set; }
    public string? Status { get; set; }
    public string? Channel { get; set; }
    public int PageNo { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}

public class LhdnNotificationDto
{
    public string? NotificationId { get; set; }
    public string? ReceiverName { get; set; }
    public string? NotificationDeliveryId { get; set; }
    public DateTime? CreationDateTime { get; set; }
    public DateTime? ReceivedDateTime { get; set; }
    public DateTime? DeliveredDateTime { get; set; }
    public string? NotificationSubject { get; set; }
    public string? TypeId { get; set; }
    public string? TypeName { get; set; }
    public string? FinalMessage { get; set; }
    public string? Address { get; set; }
    public string? Language { get; set; }
    public string? Status { get; set; }
}

public class LhdnNotificationsResultDto
{
    public bool IsSuccess { get; set; }
    public bool HasNext { get; set; }
    public List<LhdnNotificationDto> Notifications { get; set; } = new();
    public string? ErrorMessage { get; set; }
}
