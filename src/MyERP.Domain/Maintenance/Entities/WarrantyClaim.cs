using System;
using MyERP.Maintenance;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Maintenance.Entities;

/// <summary>
/// Warranty Claim — customer complaint about product quality or defect within warranty period.
/// Per ERPNext: warranty claims are tracked against Serial Numbers and Items.
/// Links to: Customer, Item, SerialNo, SalesInvoice, Address.
/// 
/// Lifecycle: Open → WorkInProgress → Closed / Cancelled
/// When resolved: can trigger Maintenance Visit or Stock Entry (replacement).
/// Cancel blocked when Maintenance Visits exist (must cancel visits first).
/// 
/// Per ERPNext gotcha: resolution_date auto-set on Close, cancel cascades restoration.
/// </summary>
public class WarrantyClaim : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string ClaimNumber { get; set; } = null!;
    public Guid CustomerId { get; set; }
    public Guid ItemId { get; set; }

    /// <summary>Serial number of the defective item (if serialized).</summary>
    public Guid? SerialNoId { get; set; }

    /// <summary>Sales Invoice that originally sold the item (for warranty verification).</summary>
    public Guid? SalesInvoiceId { get; set; }

    /// <summary>Warranty expiry date from Item/SerialNo.</summary>
    public DateTime? WarrantyExpiryDate { get; set; }

    /// <summary>AMC (Annual Maintenance Contract) expiry date.</summary>
    public DateTime? AmcExpiryDate { get; set; }

    /// <summary>Date when the complaint was received.</summary>
    public DateTime ComplaintDate { get; set; }

    private string? _complaint;
    private string? _resolution;

    /// <summary>Description of the complaint/defect, sanitized on write per ERPNext PR #62747/#69154.</summary>
    public string? Complaint
    {
        get => _complaint;
        set => _complaint = value == null
            ? null
            : MyERP.Core.DomainServices.TransactionValidationService.SanitizeRichTextInput(value);
    }

    /// <summary>Description of the resolution applied, sanitized on write per ERPNext PR #62747/#69154.</summary>
    public string? Resolution
    {
        get => _resolution;
        set => _resolution = value == null
            ? null
            : MyERP.Core.DomainServices.TransactionValidationService.SanitizeRichTextInput(value);
    }

    /// <summary>Date when the issue was resolved.</summary>
    public DateTime? ResolutionDate { get; set; }

    /// <summary>Customer's service address for this claim.</summary>
    public Guid? ServiceAddressId { get; set; }

    public WarrantyClaimStatus Status { get; private set; } = WarrantyClaimStatus.Open;

    protected WarrantyClaim() { }

    public WarrantyClaim(Guid id, Guid companyId, Guid customerId, Guid itemId,
        DateTime complaintDate, Guid? tenantId = null) : base(id)
    {
        Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        Check.NotDefaultOrNull<Guid>(customerId, nameof(customerId));
        Check.NotDefaultOrNull<Guid>(itemId, nameof(itemId));

        CompanyId = companyId;
        CustomerId = customerId;
        ItemId = itemId;
        ComplaintDate = complaintDate;
        TenantId = tenantId;
    }

    /// <summary>Transition to Work In Progress (investigation/repair started).</summary>
    public void StartWork()
    {
        if (Status != WarrantyClaimStatus.Open)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", Status.ToString()).WithData("to", "WorkInProgress");
        Status = WarrantyClaimStatus.WorkInProgress;
    }

    /// <summary>Close the warranty claim (resolved).</summary>
    public void Close(string? resolution = null)
    {
        if (Status is WarrantyClaimStatus.Closed or WarrantyClaimStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", Status.ToString()).WithData("to", "Closed");
        Status = WarrantyClaimStatus.Closed;
        Resolution = resolution ?? Resolution;
        ResolutionDate = MalaysiaTime.Now;
    }

    /// <summary>Cancel the warranty claim.</summary>
    public void Cancel()
    {
        if (Status == WarrantyClaimStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", Status.ToString()).WithData("to", "Cancelled");
        Status = WarrantyClaimStatus.Cancelled;
    }

    /// <summary>Set status back to Work In Progress (when a completed visit is cancelled but other active visits exist).</summary>
    public void SetWorkInProgress()
    {
        if (Status == WarrantyClaimStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", Status.ToString()).WithData("to", "WorkInProgress");
        Status = WarrantyClaimStatus.WorkInProgress;
        ResolutionDate = null;
    }

    /// <summary>Reopen the claim back to Open (when all linked visits are cancelled).</summary>
    public void Reopen()
    {
        if (Status == WarrantyClaimStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", Status.ToString()).WithData("to", "Open");
        Status = WarrantyClaimStatus.Open;
        ResolutionDate = null;
    }

    /// <summary>Update editable claim fields while Open or WorkInProgress.</summary>
    public void UpdateDetails(
        Guid customerId,
        Guid itemId,
        DateTime complaintDate,
        Guid? serialNoId,
        Guid? salesInvoiceId,
        DateTime? warrantyExpiryDate,
        DateTime? amcExpiryDate,
        string? complaint)
    {
        if (Status is not (WarrantyClaimStatus.Open or WarrantyClaimStatus.WorkInProgress))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", Status.ToString())
                .WithData("detail", "Only Open or Work In Progress Warranty Claims can be edited.");

        Check.NotDefaultOrNull<Guid>(customerId, nameof(customerId));
        Check.NotDefaultOrNull<Guid>(itemId, nameof(itemId));

        CustomerId = customerId;
        ItemId = itemId;
        ComplaintDate = complaintDate;
        SerialNoId = serialNoId;
        SalesInvoiceId = salesInvoiceId;
        WarrantyExpiryDate = warrantyExpiryDate;
        AmcExpiryDate = amcExpiryDate;
        Complaint = complaint;
    }

    /// <summary>Check if the claim is within warranty coverage.</summary>
    public bool IsUnderWarranty(DateTime? asOfDate = null)
    {
        var checkDate = (asOfDate ?? MalaysiaTime.Now).Date;
        if (WarrantyExpiryDate.HasValue && WarrantyExpiryDate.Value.Date >= checkDate)
            return true;
        if (AmcExpiryDate.HasValue && AmcExpiryDate.Value.Date >= checkDate)
            return true;
        return false;
    }

    /// <summary>
    /// Compute ERPNext warranty_amc_status evaluated on ComplaintDate (or asOfDate):
    /// Under Warranty > Under AMC > Out of AMC > Out of Warranty.
    /// </summary>
    public string? GetWarrantyAmcStatus(DateTime? asOfDate = null)
    {
        var checkDate = (asOfDate ?? ComplaintDate).Date;
        return ComputeWarrantyAmcStatus(WarrantyExpiryDate, AmcExpiryDate, checkDate);
    }

    /// <summary>Pure helper matching ERPNext warranty_claim.py set_warranty_amc_status().</summary>
    public static string? ComputeWarrantyAmcStatus(
        DateTime? warrantyExpiryDate,
        DateTime? amcExpiryDate,
        DateTime referenceDate)
    {
        var checkDate = referenceDate.Date;
        if (warrantyExpiryDate.HasValue && warrantyExpiryDate.Value.Date >= checkDate)
            return "Under Warranty";
        if (amcExpiryDate.HasValue && amcExpiryDate.Value.Date >= checkDate)
            return "Under AMC";
        if (amcExpiryDate.HasValue && amcExpiryDate.Value.Date < checkDate)
            return "Out of AMC";
        if (warrantyExpiryDate.HasValue && warrantyExpiryDate.Value.Date < checkDate)
            return "Out of Warranty";
        return null;
    }

    /// <summary>
    /// Evaluates whether the Serial No on this claim is associated with a different customer or still held in a warehouse.
    /// Per ERPNext PR #61465 (commit d729190b51): warn (do not block) when the serial no is not delivered to the claim customer.
    /// </summary>
    public static string? GetSerialNoOwnershipWarning(
        string serialNumber,
        Guid claimCustomerId,
        string? claimCustomerName,
        Guid? serialCustomerId,
        string? serialCustomerName,
        Guid? serialWarehouseId,
        string? serialWarehouseName = null)
    {
        if (serialCustomerId.HasValue && serialCustomerId.Value != claimCustomerId)
        {
            var serialCustDisplay = !string.IsNullOrWhiteSpace(serialCustomerName) ? serialCustomerName : serialCustomerId.Value.ToString();
            var claimCustDisplay = !string.IsNullOrWhiteSpace(claimCustomerName) ? claimCustomerName : claimCustomerId.ToString();
            return $"Serial No {serialNumber} is associated with Customer {serialCustDisplay}, not {claimCustDisplay}.";
        }

        if (!serialCustomerId.HasValue && serialWarehouseId.HasValue)
        {
            var whDisplay = !string.IsNullOrWhiteSpace(serialWarehouseName) ? serialWarehouseName : serialWarehouseId.Value.ToString();
            var claimCustDisplay = !string.IsNullOrWhiteSpace(claimCustomerName) ? claimCustomerName : claimCustomerId.ToString();
            return $"Serial No {serialNumber} is in Warehouse {whDisplay} and has not been delivered to Customer {claimCustDisplay}.";
        }

        return null;
    }
}
