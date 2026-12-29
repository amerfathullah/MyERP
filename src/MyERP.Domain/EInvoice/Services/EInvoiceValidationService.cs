using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;

namespace MyERP.EInvoice.Services;

/// <summary>
/// Pre-submission validation for LHDN e-Invoice compliance.
/// Migrated from myinvois original.py: validate_before(), validate_before_submit(),
/// and submit_purchase.py: validate_before(), validate_before_submit().
/// Ensures documents meet LHDN requirements before submission.
/// </summary>
public class EInvoiceValidationService : ITransientDependency
{
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<Supplier, Guid> _supplierRepository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly IRepository<PurchaseInvoice, Guid> _purchaseInvoiceRepository;
    private readonly IRepository<Entities.EInvoiceConsolidation, Guid>? _consolidationRepository;

    public EInvoiceValidationService(
        IRepository<Company, Guid> companyRepository,
        IRepository<Customer, Guid> customerRepository,
        IRepository<Supplier, Guid> supplierRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        IRepository<PurchaseInvoice, Guid> purchaseInvoiceRepository,
        IRepository<Entities.EInvoiceConsolidation, Guid>? consolidationRepository = null)
    {
        _companyRepository = companyRepository;
        _customerRepository = customerRepository;
        _supplierRepository = supplierRepository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _consolidationRepository = consolidationRepository;
    }

    /// <summary>
    /// Validate a sales invoice is ready for LHDN submission.
    /// Returns list of validation errors (empty = valid).
    /// </summary>
    public async Task<List<string>> ValidateForSubmissionAsync(SalesInvoice invoice, Guid companyId)
    {
        var errors = new List<string>();
        var company = await _companyRepository.GetAsync(companyId);

        // Company validations
        if (!company.EnableLhdnInvoice)
            errors.Add("LHDN Invoice Submission is not enabled for company in settings.");

        if (!invoice.IsSubmitToLhdn)
            errors.Add("Invoice is not marked for submission to LHDN.");

        if (string.IsNullOrWhiteSpace(company.TaxId))
            errors.Add("Company TIN (Tax Identification Number) is required for e-Invoice submission.");

        if (string.IsNullOrWhiteSpace(company.MsicCode))
            errors.Add("Company MSIC code is required for e-Invoice submission.");

        if (string.IsNullOrWhiteSpace(company.RegistrationNumber))
            errors.Add("Company registration number (BRN) is required for e-Invoice submission.");

        // Invoice status validations
        if (invoice.Status != Core.DocumentStatus.Posted && invoice.Status != Core.DocumentStatus.Submitted)
            errors.Add("Invoice must be in Submitted or Posted status before e-Invoice submission.");

        if (invoice.EInvoiceStatus == Sales.EInvoiceStatus.Valid)
            errors.Add("Invoice already has a Valid LHDN e-Invoice submission and cannot be resubmitted.");

        if (invoice.EInvoiceStatus == Sales.EInvoiceStatus.Pending)
            errors.Add("Invoice already has a Pending LHDN e-Invoice submission awaiting validation and cannot be resubmitted.");

        // Consolidated invoice check (MyInvois commit 0e3fc83: cannot submit individual invoice once merged into consolidated)
        if (await IsPartOfActiveConsolidationAsync(invoice))
        {
            errors.Add("This invoice has already been merged into a consolidated invoice and cannot be submitted to LHDN individually.");
        }

        if (invoice.IsEInvoiceOnly && invoice.EInvoiceStatus == Sales.EInvoiceStatus.Cancelled)
        {
            errors.Add("This consolidated e-Invoice was cancelled at LHDN and its original invoices were released. Consolidate or submit those instead.");
        }

        if (invoice.Items.Count == 0)
            errors.Add("Invoice must have at least one line item.");

        if (invoice.GrandTotal < 0 && !invoice.IsReturn)
            errors.Add("Invoice grand total must be non-negative unless it is a return document.");

        if (string.IsNullOrWhiteSpace(invoice.BuyerTin))
        {
            var customer = await _customerRepository.FindAsync(invoice.CustomerId);
            if (string.IsNullOrWhiteSpace(customer?.Tin))
                errors.Add("Buyer TIN is required. For Malaysian consumers/general public, use generic TIN 'EI00000000010'; for foreign buyers, use 'EI00000000020'.");
        }

        // Multi-currency conversion rate check (gotcha: no hardcoded 4.72 fallback allowed)
        if (!string.Equals(invoice.CurrencyCode, "MYR", StringComparison.OrdinalIgnoreCase) && invoice.ExchangeRate <= 0)
        {
            errors.Add("Currency conversion rate must be greater than zero for foreign currency e-Invoice.");
        }

        // Document type code validation
        var validTypeCodes = new[] { "01", "02", "03", "04", "11", "12", "13", "14" };
        var typeCode = invoice.EInvoiceDocType.HasValue
            ? ((int)invoice.EInvoiceDocType.Value).ToString("D2")
            : (invoice.IsDebitNote
                ? "03"
                : (invoice.IsReturn
                    ? (invoice.IsReturnRefund ? "04" : "02")
                    : "01"));

        if (!Array.Exists(validTypeCodes, c => c == typeCode))
            errors.Add($"Invalid document type code: {typeCode}. Must be one of: 01, 02, 03, 04, 11-14.");

        var isDebitNoteDoc = invoice.IsDebitNote || typeCode == "03";

        // LHDN specific regulation checks (myinvois PR #37d716d, original.py line 911)
        if (invoice.IsDebitNote && typeCode != "03")
        {
            errors.Add("As per LHDN Regulation, choose the invoice type code as '03 : Debit Note'.");
        }

        if (invoice.IsReturn && invoice.IsReturnRefund && typeCode != "04")
        {
            errors.Add("As per LHDN Regulation, choose the invoice type code as '04 : Refund Note'.");
        }

        if (invoice.IsReturn && !invoice.IsReturnRefund && typeCode != "02")
        {
            errors.Add("As per LHDN Regulation, choose the invoice type code as '02 : Credit Note'.");
        }

        // Cross-validation: return vs non-return document types
        if (invoice.IsReturn)
        {
            if (typeCode is not ("02" or "04"))
            {
                errors.Add("Return Sales Invoice must use Document Type Code '02' (Credit Note) or '04' (Refund Note).");
            }
        }
        else if (!isDebitNoteDoc && typeCode is "02" or "04")
        {
            errors.Add("Credit Note or Refund Note type code can only be used on return invoices.");
        }

        // Original invoice reference validation for Debit Notes
        if (isDebitNoteDoc)
        {
            if (!company.AllowCreditNoteWithoutOriginalInvoice)
            {
                if (!invoice.ReturnAgainstId.HasValue)
                    errors.Add("Debit Note must reference an original invoice (ReturnAgainstId).");
                else
                {
                    var originalInvoice = await _salesInvoiceRepository.FindAsync(invoice.ReturnAgainstId.Value);
                    if (originalInvoice != null && originalInvoice.CompanyId != Guid.Empty && companyId != Guid.Empty && originalInvoice.CompanyId != companyId)
                        errors.Add("The original invoice belongs to a different company.");
                    else if (string.IsNullOrWhiteSpace(originalInvoice?.LhdnUuid))
                        errors.Add("The original invoice must have a valid LHDN submission (LhdnUuid) before its Debit Note can be submitted.");
                    else if (originalInvoice!.EInvoiceStatus is Sales.EInvoiceStatus.Cancelled or Sales.EInvoiceStatus.Rejected or Sales.EInvoiceStatus.Invalid)
                        errors.Add($"Cannot submit Debit Note against an original invoice with LHDN status '{originalInvoice.EInvoiceStatus}'.");
                }
            }
            else
            {
                if (!invoice.ReturnAgainstId.HasValue && string.IsNullOrWhiteSpace(invoice.OriginalInvoiceNumber) && string.IsNullOrWhiteSpace(invoice.OriginalInvoiceUuid))
                {
                    errors.Add("Debit Note without an internal original invoice must have OriginalInvoiceNumber or OriginalInvoiceUuid specified for LHDN BillingReference.");
                }
            }
        }
        // Original invoice reference validation for Credit Notes / Returns
        else if (invoice.IsReturn || typeCode is "02" or "04")
        {
            if (!company.AllowCreditNoteWithoutOriginalInvoice)
            {
                if (!invoice.ReturnAgainstId.HasValue)
                    errors.Add("Credit Note / Return Invoice must reference an original invoice (ReturnAgainstId).");
                else
                {
                    // LHDN requires the BillingReference to carry the original invoice's LHDN-assigned
                    // UUID — submitting a Credit Note before the original has one produces a
                    // non-compliant document LHDN cannot resolve back to the invoice it corrects.
                    var originalInvoice = await _salesInvoiceRepository.FindAsync(invoice.ReturnAgainstId.Value);
                    if (originalInvoice != null && originalInvoice.CompanyId != Guid.Empty && companyId != Guid.Empty && originalInvoice.CompanyId != companyId)
                        errors.Add("The original invoice belongs to a different company.");
                    else if (string.IsNullOrWhiteSpace(originalInvoice?.LhdnUuid))
                        errors.Add("The original invoice must have a valid LHDN submission (LhdnUuid) before its Credit Note can be submitted.");
                    else if (originalInvoice!.EInvoiceStatus is Sales.EInvoiceStatus.Cancelled or Sales.EInvoiceStatus.Rejected or Sales.EInvoiceStatus.Invalid)
                        errors.Add($"Cannot submit Credit Note against an original invoice with LHDN status '{originalInvoice.EInvoiceStatus}'.");
                }
            }
            else
            {
                if (!invoice.ReturnAgainstId.HasValue && string.IsNullOrWhiteSpace(invoice.OriginalInvoiceNumber) && string.IsNullOrWhiteSpace(invoice.OriginalInvoiceUuid))
                {
                    errors.Add("Credit Note / Return Invoice without an internal original invoice must have OriginalInvoiceNumber or OriginalInvoiceUuid specified for LHDN BillingReference.");
                }
            }
        }

        // All-or-nothing tax template rule (per LHDN regulation & original.py line 857)
        var anyItemHasTax = invoice.Items.Any(i => i.TaxCategoryId.HasValue);
        var allItemsHaveTax = invoice.Items.All(i => i.TaxCategoryId.HasValue);
        if (anyItemHasTax && !allItemsHaveTax)
        {
            errors.Add("As per LHDN Regulation, if any one item has a Tax Category/Template, all items must have a Tax Category/Template.");
        }

        // Currency validation
        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode))
            errors.Add("Currency code is required.");

        // Line item validations
        foreach (var item in invoice.Items)
        {
            if (item.Quantity <= 0 && !invoice.IsReturn)
                errors.Add($"Item '{item.Description}': Quantity must be greater than zero.");

            if (item.UnitPrice < 0)
                errors.Add($"Item '{item.Description}': Unit price cannot be negative.");
        }

        return errors;
    }

    /// <summary>
    /// Validate a purchase invoice (Self-billed e-Invoice) is ready for LHDN submission.
    /// Migrated from myinvois submit_purchase.py: validate_before(), validate_before_submit().
    /// </summary>
    public async Task<List<string>> ValidatePurchaseInvoiceForSubmissionAsync(PurchaseInvoice invoice, Guid companyId)
    {
        var errors = new List<string>();
        var company = await _companyRepository.GetAsync(companyId);
        var supplier = await _supplierRepository.FindAsync(invoice.SupplierId);

        // Company validations (in self-billed, Company is Buyer)
        if (!company.EnableLhdnInvoice)
            errors.Add("LHDN Invoice Submission is not enabled for company in settings.");

        if (!invoice.IsSubmitToLhdn)
            errors.Add("Purchase Invoice is not marked for submission to LHDN.");

        if (string.IsNullOrWhiteSpace(company.TaxId))
            errors.Add("Company TIN (Tax Identification Number) is required for e-Invoice submission.");

        if (string.IsNullOrWhiteSpace(company.MsicCode))
            errors.Add("Company MSIC code is required for e-Invoice submission.");

        if (string.IsNullOrWhiteSpace(company.RegistrationNumber))
            errors.Add("Company registration number (BRN) is required for e-Invoice submission.");

        // Supplier validations (in self-billed, Supplier is Seller)
        var supplierTin = !string.IsNullOrWhiteSpace(invoice.SupplierTin) ? invoice.SupplierTin : supplier?.Tin;
        if (string.IsNullOrWhiteSpace(supplierTin))
            errors.Add("Supplier TIN is required for self-billed e-Invoice submission. For Malaysian general public use 'EI00000000010'; for foreign suppliers use 'EI00000000030'.");

        // Invoice status validations
        if (invoice.Status != Core.DocumentStatus.Posted && invoice.Status != Core.DocumentStatus.Submitted)
            errors.Add("Purchase Invoice must be in Submitted or Posted status before e-Invoice submission.");

        if (invoice.EInvoiceStatus == Sales.EInvoiceStatus.Valid)
            errors.Add("Purchase Invoice already has a Valid LHDN e-Invoice submission and cannot be resubmitted.");

        if (invoice.EInvoiceStatus == Sales.EInvoiceStatus.Pending)
            errors.Add("Purchase Invoice already has a Pending LHDN e-Invoice submission awaiting validation and cannot be resubmitted.");

        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode))
            errors.Add("Currency code is required.");

        if (invoice.Items.Count == 0)
            errors.Add("Purchase Invoice must have at least one line item.");

        if (invoice.GrandTotal < 0 && !invoice.IsReturn)
            errors.Add("Purchase Invoice grand total must be non-negative unless it is a return document.");

        // Multi-currency conversion rate check
        if (!string.Equals(invoice.CurrencyCode, "MYR", StringComparison.OrdinalIgnoreCase) && invoice.ExchangeRate <= 0)
        {
            errors.Add("Currency conversion rate must be greater than zero for foreign currency e-Invoice.");
        }

        // Document type code validation for self-billed (11=Self-billed Invoice, 12=Self-billed CN, 13=Self-billed DN, 14=Self-billed Refund)
        var validSelfBilledCodes = new[] { "11", "12", "13", "14" };
        var typeCode = invoice.EInvoiceDocType.HasValue 
            ? ((int)invoice.EInvoiceDocType.Value).ToString("D2") 
            : (invoice.IsDebitNote
                ? "13"
                : (invoice.IsReturn
                    ? (invoice.IsReturnRefund ? "14" : "12")
                    : "11"));

        if (!Array.Exists(validSelfBilledCodes, c => c == typeCode))
            errors.Add($"Invalid document type code for Self-Billed Purchase Invoice: {typeCode}. Must be one of: 11, 12, 13, 14.");

        var isDebitNoteDoc = invoice.IsDebitNote || typeCode == "13";

        // LHDN specific regulation checks (submit_purchase.py and PR #37d716d)
        if (invoice.IsDebitNote && typeCode != "13")
        {
            errors.Add("As per LHDN Regulation, choose the invoice type code as '13 : Self-billed Debit Note'.");
        }

        if (invoice.IsReturn && invoice.IsReturnRefund && typeCode != "14")
        {
            errors.Add("As per LHDN Regulation, choose the invoice type code as '14 : Self-billed Refund Note'.");
        }

        if (invoice.IsReturn && !invoice.IsReturnRefund && typeCode is not ("12" or "13"))
        {
            errors.Add("As per LHDN Regulation, choose the invoice type code as Self-billed Credit Note ('12') or Self-billed Debit Note ('13').");
        }

        // Cross-validation: return vs non-return document types
        if (invoice.IsReturn)
        {
            if (typeCode is not ("12" or "13" or "14"))
            {
                errors.Add("Return purchase invoice must use Document Type Code '12' (Self-billed Credit Note), '13' (Self-billed Debit Note), or '14' (Self-billed Refund Note).");
            }
        }
        else if (!isDebitNoteDoc && typeCode is "12" or "14")
        {
            errors.Add("Self-Billed Credit Note or Refund Note type code can only be used on return purchase invoices.");
        }

        // Original invoice reference validation for Debit Notes
        if (isDebitNoteDoc)
        {
            if (!company.AllowCreditNoteWithoutOriginalInvoice)
            {
                if (!invoice.ReturnAgainstId.HasValue)
                    errors.Add("Self-billed Debit Note must reference an original purchase invoice (ReturnAgainstId).");
                else
                {
                    var originalInvoice = await _purchaseInvoiceRepository.FindAsync(invoice.ReturnAgainstId.Value);
                    if (originalInvoice != null && originalInvoice.CompanyId != Guid.Empty && companyId != Guid.Empty && originalInvoice.CompanyId != companyId)
                        errors.Add("The original purchase invoice belongs to a different company.");
                    else if (string.IsNullOrWhiteSpace(originalInvoice?.LhdnUuid))
                        errors.Add("The original purchase invoice must have a valid LHDN submission (LhdnUuid) before its Debit Note can be submitted.");
                    else if (originalInvoice!.EInvoiceStatus is Sales.EInvoiceStatus.Cancelled or Sales.EInvoiceStatus.Rejected or Sales.EInvoiceStatus.Invalid)
                        errors.Add($"Cannot submit Self-billed Debit Note against an original purchase invoice with LHDN status '{originalInvoice.EInvoiceStatus}'.");
                }
            }
            else
            {
                if (!invoice.ReturnAgainstId.HasValue && string.IsNullOrWhiteSpace(invoice.OriginalInvoiceNumber) && string.IsNullOrWhiteSpace(invoice.OriginalInvoiceUuid))
                {
                    errors.Add("Self-billed Debit Note without an internal original purchase invoice must have OriginalInvoiceNumber or OriginalInvoiceUuid specified for LHDN BillingReference.");
                }
            }
        }
        // Original invoice reference validation for Credit Notes / Returns
        else if (invoice.IsReturn || typeCode is "12" or "14")
        {
            if (!company.AllowCreditNoteWithoutOriginalInvoice)
            {
                if (!invoice.ReturnAgainstId.HasValue)
                    errors.Add("Self-billed Credit Note / Return must reference an original purchase invoice (ReturnAgainstId).");
                else
                {
                    var originalInvoice = await _purchaseInvoiceRepository.FindAsync(invoice.ReturnAgainstId.Value);
                    if (originalInvoice != null && originalInvoice.CompanyId != Guid.Empty && companyId != Guid.Empty && originalInvoice.CompanyId != companyId)
                        errors.Add("The original purchase invoice belongs to a different company.");
                    else if (string.IsNullOrWhiteSpace(originalInvoice?.LhdnUuid))
                        errors.Add("The original purchase invoice must have a valid LHDN submission (LhdnUuid) before its Credit Note can be submitted.");
                    else if (originalInvoice!.EInvoiceStatus is Sales.EInvoiceStatus.Cancelled or Sales.EInvoiceStatus.Rejected or Sales.EInvoiceStatus.Invalid)
                        errors.Add($"Cannot submit Self-billed Credit Note against an original purchase invoice with LHDN status '{originalInvoice.EInvoiceStatus}'.");
                }
            }
            else
            {
                if (!invoice.ReturnAgainstId.HasValue && string.IsNullOrWhiteSpace(invoice.OriginalInvoiceNumber) && string.IsNullOrWhiteSpace(invoice.OriginalInvoiceUuid))
                {
                    errors.Add("Self-billed Credit Note / Return without an internal original purchase invoice must have OriginalInvoiceNumber or OriginalInvoiceUuid specified for LHDN BillingReference.");
                }
            }
        }

        // All-or-nothing tax template rule
        var anyItemHasTax = invoice.Items.Any(i => i.TaxCategoryId.HasValue);
        var allItemsHaveTax = invoice.Items.All(i => i.TaxCategoryId.HasValue);
        if (anyItemHasTax && !allItemsHaveTax)
        {
            errors.Add("As per LHDN Regulation, if any one item has a Tax Category/Template, all items must have a Tax Category/Template.");
        }

        // Line item validations
        foreach (var item in invoice.Items)
        {
            if (item.Quantity <= 0 && !invoice.IsReturn)
                errors.Add($"Item '{item.Description}': Quantity must be greater than zero.");

            if (item.UnitPrice < 0)
                errors.Add($"Item '{item.Description}': Unit price cannot be negative.");
        }

        return errors;
    }

    /// <summary>
    /// Quick check if a sales invoice can be submitted to LHDN.
    /// </summary>
    public async Task<bool> CanSubmitAsync(SalesInvoice invoice, Guid companyId)
    {
        var errors = await ValidateForSubmissionAsync(invoice, companyId);
        return errors.Count == 0;
    }

    /// <summary>
    /// Validate and throw BusinessException if sales invoice is not valid for submission.
    /// </summary>
    public async Task EnsureValidForSubmissionAsync(SalesInvoice invoice, Guid companyId)
    {
        var errors = await ValidateForSubmissionAsync(invoice, companyId);
        if (errors.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceSubmissionFailed)
                .WithData("reason", string.Join("; ", errors));
        }
    }

    /// <summary>
    /// Validate and throw BusinessException if purchase invoice is not valid for submission.
    /// </summary>
    public async Task EnsureValidPurchaseInvoiceForSubmissionAsync(PurchaseInvoice invoice, Guid companyId)
    {
        var errors = await ValidatePurchaseInvoiceForSubmissionAsync(invoice, companyId);
        if (errors.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceSubmissionFailed)
                .WithData("reason", string.Join("; ", errors));
        }
    }

    /// <summary>
    /// A consolidation row outlives its consolidated invoice, so a cancelled parent (in MyERP or at LHDN)
    /// no longer ties up the original.
    /// </summary>
    private async Task<bool> IsPartOfActiveConsolidationAsync(SalesInvoice invoice)
    {
        if (invoice.ConsolidatedSalesInvoiceId.HasValue)
            return true;
        if (_consolidationRepository == null)
            return false;

        var rows = await _consolidationRepository.GetListAsync(c => c.OriginalInvoiceId == invoice.Id);
        if (rows is not { Count: > 0 })
            return false;

        var parentIds = rows.Select(r => r.ConsolidatedInvoiceId).Distinct().ToList();
        var releasedCount = (await _salesInvoiceRepository.GetQueryableAsync())
            .Count(p => parentIds.Contains(p.Id)
                && (p.Status == Core.DocumentStatus.Cancelled || p.EInvoiceStatus == Sales.EInvoiceStatus.Cancelled));
        return releasedCount < parentIds.Count;
    }

    /// <summary>
    /// Validates mandatory buyer identification, address, state code, phone, and email fields
    /// for non-consolidated LHDN e-Invoices per myinvois <c>createxml.py: customer_data()</c>.
    /// Consolidated e-Invoices skip strict buyer checks because LHDN requires <c>"NA"</c> placeholders.
    /// </summary>
    public static List<string> ValidateBuyerAddressAndContactForLhdn(
        string? buyerIdValue,
        string? addressLine1,
        string? stateCode,
        string? phone,
        string? email,
        bool isConsolidated)
    {
        var errors = new List<string>();
        if (isConsolidated)
            return errors;

        if (string.IsNullOrWhiteSpace(buyerIdValue))
            errors.Add("Customer Registration/Identification Number is missing.");

        if (string.IsNullOrWhiteSpace(addressLine1))
            errors.Add("Customer address must have Address Line 1 filled.");

        if (string.IsNullOrWhiteSpace(stateCode))
            errors.Add("Customer address must have a State Code filled.");

        if (InvoiceDocumentBuilder.IsNotApplicable(phone))
            errors.Add("Customer address must have a phone number filled.");

        if (InvoiceDocumentBuilder.IsNotApplicable(email) || !InvoiceDocumentBuilder.IsValidEmail(email))
            errors.Add("Customer address must have a valid email address filled.");

        return errors;
    }

    /// <summary>
    /// Validates mandatory company (supplier) address, state code, phone, and email fields
    /// for standard LHDN e-Invoices per myinvois <c>createxml.py: company_data()</c>.
    /// </summary>
    public static List<string> ValidateCompanyAddressAndContactForLhdn(
        string? addressLine1,
        string? stateCode,
        string? phone,
        string? email)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(addressLine1))
            errors.Add("Company address must have Address Line 1 filled.");

        if (string.IsNullOrWhiteSpace(stateCode))
            errors.Add("Company address must have a State Code filled.");

        if (InvoiceDocumentBuilder.IsNotApplicable(phone))
            errors.Add("Company address must have a phone number filled.");

        if (InvoiceDocumentBuilder.IsNotApplicable(email) || !InvoiceDocumentBuilder.IsValidEmail(email))
            errors.Add("Company address must have a valid email address filled.");

        return errors;
    }

    /// <summary>
    /// Evaluates whether an LHDN e-Invoice submission should proceed, skip non-blockingly, or throw
    /// per myinvois commit <c>d9adf36</c> (<c>original.py</c> / <c>submit_purchase.py: submit_document_wrapper</c>):
    /// - Automatic submission hooks (<paramref name="isExplicitManualSubmission"/> = false): when Company LHDN
    ///   e-Invoice is disabled or the invoice's submit-to-LHDN flag is unchecked, returns <c>false</c> (skip
    ///   non-blockingly so normal Sales/Purchase Invoice submission succeeds).
    /// - Explicit manual submission (<paramref name="isExplicitManualSubmission"/> = true): throws
    ///   <see cref="BusinessException"/> when Company LHDN e-Invoice is disabled or unchecked.
    /// </summary>
    public static bool ShouldProceedWithLhdnSubmission(
        bool companyLhdnEnabled,
        bool submitToLhdnChecked,
        bool isExplicitManualSubmission)
    {
        if (!companyLhdnEnabled)
        {
            if (isExplicitManualSubmission)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "LHDN Invoice Submission is not enabled in settings.");
            }

            return false;
        }

        if (!submitToLhdnChecked)
        {
            if (isExplicitManualSubmission)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Invoice is not marked for submission to LHDN.");
            }

            return false;
        }

        return true;
    }
}
