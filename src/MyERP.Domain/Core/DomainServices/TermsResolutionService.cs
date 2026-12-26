using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Core.DomainServices;

/// <summary>
/// Resolves and applies terms and conditions on draft selling and buying transactions.
/// Per ERPNext PR #62189 / commit 3a1b24cd70:
/// - Terms are auto-populated from specified tc_name (TermsAndConditionsId) or company default terms.
/// - Invariant: Company default terms are applied ONLY on draft transactions (docstatus.is_draft()).
///   Submitted, cancelled, or amended documents never have their terms overwritten.
/// </summary>
public class TermsResolutionService : DomainService
{
    private readonly IRepository<TermsAndConditions, Guid> _termsRepository;
    private readonly IRepository<Company, Guid> _companyRepository;

    public TermsResolutionService(
        IRepository<TermsAndConditions, Guid> termsRepository,
        IRepository<Company, Guid> companyRepository)
    {
        _termsRepository = termsRepository;
        _companyRepository = companyRepository;
    }

    /// <summary>
    /// Resolves selling terms for a transaction (Quotation, Sales Order, Sales Invoice).
    /// </summary>
    public async Task<(Guid? termsId, string? terms)> ResolveSellingTermsAsync(
        DocumentStatus status,
        Guid companyId,
        Guid? requestedTermsId,
        string? currentTerms)
    {
        if (status != DocumentStatus.Draft)
            return (requestedTermsId, currentTerms);

        if (!string.IsNullOrWhiteSpace(currentTerms))
            return (requestedTermsId, currentTerms);

        var termsId = requestedTermsId;
        var usedCompanyDefault = !termsId.HasValue;
        if (usedCompanyDefault)
        {
            var company = await _companyRepository.FindAsync(companyId);
            termsId = company?.DefaultSellingTermsId;
        }

        if (termsId.HasValue)
        {
            var tc = await _termsRepository.FindAsync(termsId.Value);
            // Per ERPNext commit 88fbd79b00: skip templates that are disabled or not applicable to selling.
            if (tc != null && !tc.IsDisabled && tc.IsSelling)
            {
                return (termsId, tc.Terms);
            }

            if (usedCompanyDefault)
            {
                return (null, currentTerms);
            }
        }

        return (requestedTermsId, currentTerms);
    }

    /// <summary>
    /// Resolves buying terms for a transaction (Purchase Order, Purchase Invoice).
    /// </summary>
    public async Task<(Guid? termsId, string? terms)> ResolveBuyingTermsAsync(
        DocumentStatus status,
        Guid companyId,
        Guid? requestedTermsId,
        string? currentTerms)
    {
        if (status != DocumentStatus.Draft)
            return (requestedTermsId, currentTerms);

        if (!string.IsNullOrWhiteSpace(currentTerms))
            return (requestedTermsId, currentTerms);

        var termsId = requestedTermsId;
        var usedCompanyDefault = !termsId.HasValue;
        if (usedCompanyDefault)
        {
            var company = await _companyRepository.FindAsync(companyId);
            termsId = company?.DefaultBuyingTermsId;
        }

        if (termsId.HasValue)
        {
            var tc = await _termsRepository.FindAsync(termsId.Value);
            // Per ERPNext commit 88fbd79b00: skip templates that are disabled or not applicable to buying.
            if (tc != null && !tc.IsDisabled && tc.IsBuying)
            {
                return (termsId, tc.Terms);
            }

            if (usedCompanyDefault)
            {
                return (null, currentTerms);
            }
        }

        return (requestedTermsId, currentTerms);
    }

    /// <summary>
    /// Clears unchanged terms text when a draft switches Terms and Conditions templates so the
    /// newly selected template is re-rendered on save (per ERPNext commit 1ca3e2dcd3).
    /// </summary>
    public static string? ClearStaleTerms(
        Guid? previousTermsId,
        string? previousTerms,
        Guid? requestedTermsId,
        string? requestedTerms)
    {
        if (requestedTermsId.HasValue
            && previousTermsId != requestedTermsId
            && string.Equals(previousTerms, requestedTerms, StringComparison.Ordinal))
        {
            return null;
        }

        return requestedTerms;
    }

    /// <summary>
    /// Returns <c>"selling"</c> or <c>"buying"</c> for documents that enforce side-specific
    /// Terms and Conditions templates per ERPNext PR #65671 (<c>terms_and_conditions.py: get_terms_module</c>).
    /// </summary>
    public static string? GetTermsModule(string? docType)
    {
        if (string.IsNullOrWhiteSpace(docType))
        {
            return null;
        }

        return docType.Replace(" ", string.Empty).ToUpperInvariant() switch
        {
            "QUOTATION" or "SALESORDER" or "DELIVERYNOTE" or "SALESINVOICE" or "POSINVOICE" or "POSPROFILE" => "selling",
            "SUPPLIERQUOTATION" or "PURCHASEORDER" or "PURCHASERECEIPT" or "PURCHASEINVOICE"
                or "REQUESTFORQUOTATION" or "SUBCONTRACTINGORDER" or "SUBCONTRACTINGRECEIPT" => "buying",
            _ => null
        };
    }

    /// <summary>
    /// Clears a mapped Terms and Conditions template and rendered terms when the template is not
    /// enabled for the target document's selling/buying side per ERPNext PR #65671
    /// (<c>terms_and_conditions.py: clear_inapplicable_terms</c>).
    /// </summary>
    public static (Guid? TermsId, string? TermsText) ClearInapplicableMappedTerms(
        string? targetDocType,
        Guid? termsId,
        string? termsText,
        bool templateIsSelling,
        bool templateIsBuying)
    {
        if (!termsId.HasValue || termsId.Value == Guid.Empty)
        {
            return (termsId, termsText);
        }

        var module = GetTermsModule(targetDocType);
        if (module == "selling" && !templateIsSelling)
        {
            return (null, null);
        }

        if (module == "buying" && !templateIsBuying)
        {
            return (null, null);
        }

        return (termsId, termsText);
    }

    /// <summary>
    /// Validates Terms and Conditions template syntax before save per ERPNext PR #65594
    /// (<c>terms_and_conditions.py</c>): rejects unbalanced template delimiters (<c>{{ }}</c>,
    /// <c>{% %}</c>) and disallowed dunder introspection attributes.
    /// </summary>
    public static void ValidateTemplateSyntax(string? templateText, string? templateName = null)
    {
        if (string.IsNullOrWhiteSpace(templateText))
        {
            return;
        }

        var openExpr = CountOccurrences(templateText, "{{");
        var closeExpr = CountOccurrences(templateText, "}}");
        if (openExpr != closeExpr)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("template", templateName ?? string.Empty)
                .WithData("detail", $"Terms and Conditions {templateName ?? string.Empty} has unbalanced expression delimiters ('{{{{' / '}}}}').");
        }

        var openStmt = CountOccurrences(templateText, "{%");
        var closeStmt = CountOccurrences(templateText, "%}");
        if (openStmt != closeStmt)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("template", templateName ?? string.Empty)
                .WithData("detail", $"Terms and Conditions {templateName ?? string.Empty} has unbalanced block delimiters ('{{%' / '%}}').");
        }

        // Verify matching {% if ... %}/{% endif %} and {% for ... %}/{% endfor %} blocks
        var ifCount = System.Text.RegularExpressions.Regex.Matches(templateText, @"\{%-?\s*if\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
        var endIfCount = System.Text.RegularExpressions.Regex.Matches(templateText, @"\{%-?\s*endif\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
        var forCount = System.Text.RegularExpressions.Regex.Matches(templateText, @"\{%-?\s*for\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
        var endForCount = System.Text.RegularExpressions.Regex.Matches(templateText, @"\{%-?\s*endfor\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
        if (ifCount != endIfCount || forCount != endForCount)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("template", templateName ?? string.Empty)
                .WithData("detail", $"Terms and Conditions {templateName ?? string.Empty} has unclosed template control blocks.");
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(
            templateText,
            @"__(?:class|bases|subclasses|mro|globals|builtins|import|dict)__",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("template", templateName ?? string.Empty)
                .WithData("detail", $"Terms and Conditions {templateName ?? string.Empty} contains disallowed template attribute access.");
        }
    }

    /// <summary>
    /// Renders missing terms for a document per ERPNext PRs #65594 &amp; #65632
    /// (<c>accounts_controller.py: set_missing_terms</c> / <c>set_missing_terms_for_display</c>):
    /// - Skips rendering if <paramref name="templateName"/> is empty or <paramref name="currentTerms"/> is already set.
    /// - When <paramref name="raiseOnError"/> is <c>true</c> (save/submit), rethrows render failures as a
    ///   <see cref="Volo.Abp.BusinessException"/>.
    /// - When <paramref name="raiseOnError"/> is <c>false</c> (opening/printing a draft), catches template,
    ///   argument, and permission errors and returns empty terms with a warning message so drafts remain openable.
    /// </summary>
    public static (string? Terms, string? WarningMessage) RenderTermsForDocument(
        string? templateName,
        string? currentTerms,
        Func<string?> renderTerms,
        bool raiseOnError = true)
    {
        if (string.IsNullOrWhiteSpace(templateName) || !string.IsNullOrWhiteSpace(currentTerms))
        {
            return (currentTerms, null);
        }

        try
        {
            var rendered = renderTerms();
            return (rendered, null);
        }
        catch (UnauthorizedAccessException)
        {
            if (raiseOnError)
            {
                throw;
            }

            return (null, $"Terms and Conditions {templateName} could not be rendered due to missing permissions.");
        }
        catch (Exception ex) when (ex is Volo.Abp.BusinessException or FormatException or InvalidOperationException or ArgumentException)
        {
            var message = $"Terms and Conditions {templateName} could not be rendered: {ex.Message}";
            if (raiseOnError)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("template", templateName)
                    .WithData("detail", message);
            }

            return (null, message);
        }
    }

    private static int CountOccurrences(string source, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }
        return count;
    }

    /// <summary>
    /// Validates that a Terms and Conditions template is enabled and applicable to the target module
    /// (<c>"selling"</c> or <c>"buying"</c>) per ERPNext PR #61834 (<c>terms_and_conditions.py: validate_terms_and_conditions</c>).
    /// </summary>
    public static void ValidateTermsApplicability(
        string? templateName,
        bool isDisabled,
        bool isSelling,
        bool isBuying,
        string? module)
    {
        if (string.IsNullOrWhiteSpace(templateName))
        {
            return;
        }

        if (isDisabled)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("template", templateName)
                .WithData("detail", $"Terms and Conditions {templateName} is disabled");
        }

        var normalizedModule = module?.Trim().ToLowerInvariant();
        if (normalizedModule == "selling" && !isSelling)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("template", templateName)
                .WithData("module", "Selling")
                .WithData("detail", $"Terms and Conditions {templateName} is not applicable to Selling");
        }

        if (normalizedModule == "buying" && !isBuying)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("template", templateName)
                .WithData("module", "Buying")
                .WithData("detail", $"Terms and Conditions {templateName} is not applicable to Buying");
        }
    }

    /// <summary>
    /// Returns true only for Draft documents when deciding whether <c>before_print</c> may render missing
    /// terms per ERPNext PR #61834 (<c>accounts_controller.py: before_print</c>).
    /// </summary>
    public static bool ShouldRenderMissingTermsBeforePrint(bool isDraft) => isDraft;

    /// <summary>
    /// Computes the intersection of fields readable by BOTH the template author and the current caller,
    /// stripping masked and password fields so a privileged renderer never unmasks restricted fields
    /// per ERPNext PR #61834 (<c>terms_and_conditions.py: get_terms_list</c>).
    /// </summary>
    public static HashSet<string> ResolvePermittedTermsQueryFields(
        IEnumerable<string>? authorPermittedFields,
        IEnumerable<string>? callerPermittedFields,
        IEnumerable<string>? maskedOrPasswordFields = null)
    {
        var result = new HashSet<string>(authorPermittedFields ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        result.IntersectWith(callerPermittedFields ?? Array.Empty<string>());
        if (maskedOrPasswordFields != null)
        {
            result.ExceptWith(maskedOrPasswordFields);
        }

        return result;
    }
}
