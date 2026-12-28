using System;
using System.Collections.Generic;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.CRM.Entities;

/// <summary>
/// Contract Template — reusable contract terms text with placeholder substitution, referenced
/// by Contract.ContractTemplateId. Maps to ERPNext crm/doctype/contract_template.
/// </summary>
public class ContractTemplate : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    public string Title { get; set; } = null!;

    private string? _contractTerms;

    /// <summary>
    /// Terms text with {{placeholder}} tokens substituted at render time.
    /// Sanitized on write per ERPNext PR #62747/#69154 to strip script/iframe/event-handler XSS payloads.
    /// </summary>
    public string? ContractTerms
    {
        get => _contractTerms;
        set => _contractTerms = value == null
            ? null
            : MyERP.Core.DomainServices.TransactionValidationService.SanitizeRichTextInput(value);
    }

    public bool RequiresFulfilment { get; set; }

    private readonly List<ContractTemplateFulfilmentTerm> _fulfilmentTerms = new();
    public IReadOnlyList<ContractTemplateFulfilmentTerm> FulfilmentTerms => _fulfilmentTerms.AsReadOnly();

    protected ContractTemplate() { }

    public ContractTemplate(Guid id, string title, Guid? tenantId = null) : base(id)
    {
        Title = Check.NotNullOrWhiteSpace(title, nameof(title), ContractTemplateConsts.MaxTitleLength);
        TenantId = tenantId;
    }

    public void AddFulfilmentTerm(ContractTemplateFulfilmentTerm term)
    {
        _fulfilmentTerms.Add(term);
    }

    public void ClearFulfilmentTerms()
    {
        _fulfilmentTerms.Clear();
    }

    /// <summary>
    /// Substitutes {{token}} placeholders (with optional whitespace) in ContractTerms with values from
    /// <paramref name="values"/>; missing placeholders render as empty string per ERPNext PR #59919.
    /// </summary>
    public string Render(IReadOnlyDictionary<string, string> values)
    {
        var text = ContractTerms ?? string.Empty;
        var rendered = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"\{\{\s*([a-zA-Z0-9_]+)\s*\}\}",
            match =>
            {
                var key = match.Groups[1].Value;
                return values != null && values.TryGetValue(key, out var val) && val != null
                    ? val
                    : string.Empty;
            });
        return MyERP.Core.DomainServices.TransactionValidationService.SanitizeRichTextInput(rendered);
    }
}

/// <summary>One fulfilment condition that must be satisfied for a Contract created from this template.</summary>
public class ContractTemplateFulfilmentTerm : Entity<Guid>
{
    public Guid ContractTemplateId { get; set; }
    public string TermText { get; set; } = null!;

    protected ContractTemplateFulfilmentTerm() { }

    public ContractTemplateFulfilmentTerm(Guid id, Guid contractTemplateId, string termText) : base(id)
    {
        ContractTemplateId = contractTemplateId;
        TermText = Check.NotNullOrWhiteSpace(termText, nameof(termText), ContractTemplateConsts.MaxFulfilmentTermLength);
    }
}
