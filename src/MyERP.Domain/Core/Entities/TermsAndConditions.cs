using System;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Core.Entities;

/// <summary>
/// Terms and Conditions — standard legal and commercial terms attached to sales and purchases.
/// Maps to ERPNext setup/doctype/terms_and_conditions.
/// </summary>
public class TermsAndConditions : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string Title { get; set; } = null!;

    private string? _terms;

    /// <summary>
    /// Raw or HTML terms content, sanitized on write per ERPNext PR #69154
    /// (<c>terms_and_conditions.py</c>) to strip script/iframe/event-handler XSS payloads.
    /// </summary>
    public string? Terms
    {
        get => _terms;
        set => _terms = value == null
            ? null
            : MyERP.Core.DomainServices.TransactionValidationService.SanitizeRichTextInput(value);
    }

    /// <summary>Applicable for Selling transactions (Quotation, Sales Order, Sales Invoice, Delivery Note).</summary>
    public bool IsSelling { get; set; } = true;

    /// <summary>Applicable for Buying transactions (Purchase Order, Purchase Receipt, Purchase Invoice, RFQ, Supplier Quotation).</summary>
    public bool IsBuying { get; set; } = true;

    public bool IsDisabled { get; set; }

    public bool CopyAttachmentsToTransaction { get; set; }

    protected TermsAndConditions() { }

    public TermsAndConditions(Guid id, Guid companyId, string title, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        Title = Check.NotNullOrWhiteSpace(title, nameof(title), TermsAndConditionsConsts.MaxTitleLength);
        TenantId = tenantId;
    }

    /// <summary>
    /// Returns the company's default Terms and Conditions template for <paramref name="module"/>
    /// (<c>"selling"</c> or <c>"buying"</c>) only when it is enabled, applicable to the module,
    /// and readable by the user (ERPNext PR #70606 / <c>terms_and_conditions.py:get_default_terms</c>).
    /// </summary>
    public static TermsAndConditions? ResolveDefaultTermsTemplate(
        TermsAndConditions? companyDefaultTemplate,
        string? module,
        bool hasReadPermission = true)
    {
        if (companyDefaultTemplate == null || companyDefaultTemplate.IsDisabled || !hasReadPermission)
        {
            return null;
        }

        var isApplicable = string.Equals(module, "selling", StringComparison.OrdinalIgnoreCase)
            ? companyDefaultTemplate.IsSelling
            : string.Equals(module, "buying", StringComparison.OrdinalIgnoreCase) && companyDefaultTemplate.IsBuying;

        return isApplicable ? companyDefaultTemplate : null;
    }

    /// <summary>
    /// Clears previously rendered terms when <c>tc_name</c> changed since last save while <c>terms</c>
    /// stayed equal to <c>before_save.terms</c>, so the new template renders without clobbering
    /// user-edited terms (ERPNext PR #70606 / <c>terms_and_conditions.py:clear_stale_terms</c>).
    /// </summary>
    public static string? ClearStaleTermsOnTemplateChange(
        string? currentTemplateName,
        string? currentTerms,
        string? previousTemplateName,
        string? previousTerms)
    {
        if (!string.IsNullOrWhiteSpace(currentTemplateName)
            && previousTemplateName != null
            && !string.Equals(previousTemplateName, currentTemplateName, StringComparison.Ordinal)
            && string.Equals(previousTerms ?? string.Empty, currentTerms ?? string.Empty, StringComparison.Ordinal))
        {
            return null;
        }

        return currentTerms;
    }

    /// <summary>
    /// Resolves and renders terms on save/insert just as the form does: picks the company default
    /// template on insert when both template and terms are blank, clears stale terms when only the
    /// template changed, and skips rendering templates the user cannot read
    /// (ERPNext PR #70606 / <c>terms_and_conditions.py:set_terms</c>).
    /// </summary>
    public static TermsResolutionResult ResolveTermsOnSave(
        bool isNew,
        string? currentTemplateName,
        string? currentTerms,
        string? previousTemplateName,
        string? previousTerms,
        TermsAndConditions? companyDefaultTemplate,
        string? module,
        Func<string, bool>? hasReadPermission = null,
        Func<string, string?>? renderTemplate = null)
    {
        var templateName = currentTemplateName;
        var terms = currentTerms;

        if (isNew && string.IsNullOrWhiteSpace(templateName) && string.IsNullOrWhiteSpace(terms))
        {
            var canReadDefault = companyDefaultTemplate != null
                && (hasReadPermission?.Invoke(companyDefaultTemplate.Title) ?? true);
            var defaultTemplate = ResolveDefaultTermsTemplate(companyDefaultTemplate, module, canReadDefault);
            if (defaultTemplate != null)
            {
                templateName = defaultTemplate.Title;
            }
        }

        if (!string.IsNullOrWhiteSpace(templateName)
            && (hasReadPermission?.Invoke(templateName) ?? true))
        {
            if (!isNew)
            {
                terms = ClearStaleTermsOnTemplateChange(templateName, terms, previousTemplateName, previousTerms);
            }

            if (string.IsNullOrWhiteSpace(terms) && renderTemplate != null)
            {
                terms = renderTemplate(templateName);
            }
        }

        return new TermsResolutionResult(templateName, terms);
    }
}

public sealed record TermsResolutionResult(string? TemplateName, string? Terms);
