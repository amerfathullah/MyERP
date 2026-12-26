using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Purchasing.Entities;

/// <summary>
/// Request for Quotation — sent to multiple suppliers to collect competitive quotes.
/// Maps to ERPNext buying/doctype/request_for_quotation.
/// Flow: Material Request → RFQ → Supplier Quotation → Purchase Order.
/// </summary>
public class RequestForQuotation : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string RfqNumber { get; set; } = null!;
    public DateTime TransactionDate { get; set; }
    public string CurrencyCode { get; set; } = "MYR";
    public string? MessageForSupplier { get; set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    private readonly List<RfqItem> _items = new();
    public IReadOnlyList<RfqItem> Items => _items.AsReadOnly();

    private readonly List<RfqSupplier> _suppliers = new();
    public IReadOnlyList<RfqSupplier> Suppliers => _suppliers.AsReadOnly();

    protected RequestForQuotation() { }

    public RequestForQuotation(Guid id, Guid companyId, string rfqNumber, DateTime transactionDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        RfqNumber = Check.NotNullOrWhiteSpace(rfqNumber, nameof(rfqNumber), 50);
        TransactionDate = transactionDate;
        TenantId = tenantId;
    }

    public void AddItem(Guid itemId, string description, decimal qty, string uom, Guid? warehouseId = null, Guid? materialRequestItemId = null)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (qty < 0) throw new ArgumentException("Quantity cannot be negative.", nameof(qty));

        _items.Add(new RfqItem(Guid.NewGuid(), Id, itemId, description, qty, uom)
        {
            WarehouseId = warehouseId,
            MaterialRequestItemId = materialRequestItemId,
        });
    }

    /// <summary>
    /// Adds a supplier to receive this RFQ. No duplicate suppliers allowed.
    /// </summary>
    public void AddSupplier(Guid supplierId, string supplierName, string? email = null)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (_suppliers.Any(s => s.SupplierId == supplierId))
            throw new BusinessException("MyERP:04010")
                .WithData("supplierName", supplierName);

        _suppliers.Add(new RfqSupplier(Guid.NewGuid(), Id, supplierId, supplierName)
        {
            Email = email,
        });
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft || !_items.Any() || !_suppliers.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Submitted;
        foreach (var supplier in _suppliers)
        {
            supplier.EmailSent = false;
            supplier.QuoteStatus = "Pending";
        }
    }

    public void Cancel()
    {
        if (Status == DocumentStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>
    /// Validates RFQ items against their linked source Material Request and Material Request Item
    /// (<c>CompanyId</c>, <c>ItemId</c>, and <c>Uom</c>) per ERPNext commit 0bf6a5cdca (<c>request_for_quotation.py</c>).
    /// </summary>
    public void ValidateWithSourceMaterialRequests(
        IReadOnlyDictionary<Guid, (Guid CompanyId, Guid ItemId, string Uom)> sourceMaterialRequestItemsById)
    {
        if (sourceMaterialRequestItemsById == null)
        {
            return;
        }

        for (var idx = 0; idx < _items.Count; idx++)
        {
            var row = _items[idx];
            if (!row.MaterialRequestItemId.HasValue ||
                !sourceMaterialRequestItemsById.TryGetValue(row.MaterialRequestItemId.Value, out var mrItem))
            {
                continue;
            }

            if (mrItem.CompanyId != CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{idx + 1}: Company does not match source Material Request.");
            }

            if (mrItem.ItemId != row.ItemId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{idx + 1}: Item does not match source Material Request Item.");
            }

            if (!string.Equals(mrItem.Uom, row.Uom, StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{idx + 1}: UOM '{row.Uom}' does not match source Material Request Item UOM '{mrItem.Uom}'.");
            }
        }
    }

    /// <summary>
    /// Determines whether an existing user account may be linked as a Supplier portal user on RFQ submit
    /// per ERPNext PR #70104 (<c>request_for_quotation.py: can_link_portal_user</c>):
    /// only a <c>Website User</c> not already linked as a portal user to another party may be linked.
    /// </summary>
    public static bool CanLinkSupplierPortalUser(
        string? userType,
        Guid targetSupplierId,
        IEnumerable<(string PartyType, Guid PartyId)>? existingPortalLinks)
    {
        if (!string.Equals(userType?.Trim(), "Website User", StringComparison.OrdinalIgnoreCase))
            return false;

        if (existingPortalLinks == null)
            return true;

        return existingPortalLinks.All(link =>
            string.Equals(link.PartyType?.Trim(), "Supplier", StringComparison.OrdinalIgnoreCase)
            && link.PartyId == targetSupplierId);
    }

    /// <summary>
    /// Resolves an RFQ supplier row's contact and email on save per ERPNext PR #70565
    /// (commit f08d20b3fb, <c>set_contact_and_email_id</c> + <c>clear_previous_supplier_contact</c>):
    /// - When the row's supplier changed since the last save, clears any unchanged previous contact/email.
    /// - Preserves an explicitly provided email; otherwise resolves the supplier's default contact
    ///   (when contact is blank) and populates the email from that contact.
    /// </summary>
    public static (Guid? ContactId, string? Email) ResolveSupplierContactAndEmail(
        Guid supplierId,
        Guid? currentContactId,
        string? currentEmail,
        Guid? savedSupplierId,
        Guid? savedContactId,
        string? savedEmail,
        Func<Guid, Guid?> getDefaultContactId,
        Func<Guid, string?> getContactEmail)
    {
        var contactId = currentContactId;
        var email = string.IsNullOrWhiteSpace(currentEmail) ? null : currentEmail.Trim();

        if (savedSupplierId.HasValue && savedSupplierId.Value != supplierId)
        {
            if (contactId.HasValue && contactId == savedContactId)
            {
                contactId = null;
                email = null;
            }
            else if (string.Equals(email, savedEmail?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                email = null;
            }
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            return (contactId, email);
        }

        if (!contactId.HasValue || contactId.Value == Guid.Empty)
        {
            contactId = getDefaultContactId(supplierId);
        }

        if (contactId.HasValue && contactId.Value != Guid.Empty)
        {
            var fetchedEmail = getContactEmail(contactId.Value);
            email = string.IsNullOrWhiteSpace(fetchedEmail) ? null : fetchedEmail.Trim();
        }

        return (contactId, email);
    }

    /// <summary>
    /// Maps an RFQ item row and supplier-submitted quote response into a Supplier Quotation item payload
    /// per ERPNext PR #65267 (<c>request_for_quotation/mapper.py: create_rfq_items</c>):
    /// - Preserves item, UOM, warehouse, Material Request links, cost center, project, and all registered
    ///   accounting dimensions from the RFQ row.
    /// - Takes only <c>qty</c> and <c>rate</c> (rounded to <paramref name="ratePrecision"/>) from the supplier response.
    /// - Rejects rows not belonging to the RFQ.
    /// </summary>
    public static SupplierQuotationItemFromRfqResult MapSupplierQuotationItemFromRfqRow(
        IReadOnlyDictionary<Guid, RfqRowForSupplierQuotation> rfqRowsById,
        Guid rfqRowId,
        decimal supplierQty,
        decimal supplierRate,
        IEnumerable<string>? accountingDimensionFields,
        string rfqNumber,
        int rowIndex = 1,
        int ratePrecision = 4)
    {
        if (rfqRowsById == null || !rfqRowsById.TryGetValue(rfqRowId, out var rfqRow))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Row #{rowIndex} is not part of Request for Quotation {rfqNumber}.");
        }

        var dimensions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (accountingDimensionFields != null && rfqRow.AccountingDimensions != null)
        {
            foreach (var dimField in accountingDimensionFields)
            {
                if (string.IsNullOrWhiteSpace(dimField))
                    continue;

                var key = dimField.Trim();
                if (rfqRow.AccountingDimensions.TryGetValue(key, out var dimVal))
                {
                    dimensions[key] = dimVal;
                }
            }
        }

        return new SupplierQuotationItemFromRfqResult(
            RfqRowId: rfqRow.RowId,
            ItemId: rfqRow.ItemId,
            Description: rfqRow.Description,
            Uom: rfqRow.Uom,
            WarehouseId: rfqRow.WarehouseId,
            MaterialRequestItemId: rfqRow.MaterialRequestItemId,
            ProjectId: rfqRow.ProjectId,
            CostCenterId: rfqRow.CostCenterId,
            Qty: supplierQty,
            Rate: Math.Round(supplierRate, ratePrecision, MidpointRounding.AwayFromZero),
            AccountingDimensions: dimensions);
    }

    /// <summary>
    /// Sanitizes RFQ supplier email preview HTML per ERPNext PR #65951 (<c>request_for_quotation.py: get_supplier_email_preview</c>)
    /// by stripping executable tags (<c>script</c>, <c>iframe</c>, <c>object</c>, <c>embed</c>, <c>style</c>),
    /// inline event handler attributes (<c>on*=</c>), and <c>javascript:</c>/<c>vbscript:</c>/<c>data:text/html</c> URIs.
    /// </summary>
    public static string SanitizeEmailPreviewHtml(string? html)
    {
        if (string.IsNullOrEmpty(html))
            return string.Empty;

        var sanitized = System.Text.RegularExpressions.Regex.Replace(
            html,
            @"<\s*(script|iframe|object|embed|style)\b[^>]*>[\s\S]*?<\s*/\s*\1\s*>",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        sanitized = System.Text.RegularExpressions.Regex.Replace(
            sanitized,
            @"<\s*(script|iframe|object|embed|style)\b[^>]*/?\s*>",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        sanitized = System.Text.RegularExpressions.Regex.Replace(
            sanitized,
            @"\s+on[a-z]+\s*=\s*(""[^""]*""|'[^']*'|[^\s>]+)",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        sanitized = System.Text.RegularExpressions.Regex.Replace(
            sanitized,
            @"(href|src|action)\s*=\s*([""']?)\s*(?:javascript|vbscript|data\s*:\s*text/html)\s*:[^""'\s>]*\2",
            "$1=$2#$2",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return sanitized;
    }
}

public sealed record RfqRowForSupplierQuotation(
    Guid RowId,
    Guid ItemId,
    string Description,
    string Uom,
    Guid? WarehouseId = null,
    Guid? MaterialRequestItemId = null,
    Guid? ProjectId = null,
    Guid? CostCenterId = null,
    IReadOnlyDictionary<string, string?>? AccountingDimensions = null);

public sealed record SupplierQuotationItemFromRfqResult(
    Guid RfqRowId,
    Guid ItemId,
    string Description,
    string Uom,
    Guid? WarehouseId,
    Guid? MaterialRequestItemId,
    Guid? ProjectId,
    Guid? CostCenterId,
    decimal Qty,
    decimal Rate,
    IReadOnlyDictionary<string, string?> AccountingDimensions);

public class RfqItem : CreationAuditedEntity<Guid>
{
    public Guid RequestForQuotationId { get; set; }
    public Guid ItemId { get; set; }
    public string Description { get; set; } = null!;
    public decimal Qty { get; set; }
    public string Uom { get; set; } = "Unit";
    public Guid? WarehouseId { get; set; }
    public Guid? MaterialRequestItemId { get; set; }

    protected RfqItem() { }
    public RfqItem(Guid id, Guid rfqId, Guid itemId, string description, decimal qty, string uom) : base(id)
    {
        RequestForQuotationId = rfqId;
        ItemId = itemId;
        Description = description;
        Qty = qty;
        Uom = uom;
    }
}

public class RfqSupplier : CreationAuditedEntity<Guid>
{
    public Guid RequestForQuotationId { get; set; }
    public Guid SupplierId { get; set; }
    public string SupplierName { get; set; } = null!;
    public string? Email { get; set; }
    public bool EmailSent { get; set; }
    public string QuoteStatus { get; set; } = "Pending";

    /// <summary>Marks quote received when a Supplier Quotation is submitted against this RFQ.</summary>
    public void MarkQuoteReceived() => QuoteStatus = "Received";

    protected RfqSupplier() { }
    public RfqSupplier(Guid id, Guid rfqId, Guid supplierId, string supplierName) : base(id)
    {
        RequestForQuotationId = rfqId;
        SupplierId = supplierId;
        SupplierName = supplierName;
    }
}
