using System;
using System.Text.RegularExpressions;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Purchasing.Entities;

/// <summary>
/// Supplier Scorecard Variable — catalog of named variables (e.g. total_ordered_qty,
/// total_late_days) that a <see cref="ScorecardCriterion"/> formula can reference.
/// Reference/documentation data only; formulas themselves remain free-text.
/// Maps to ERPNext buying/doctype/supplier_scorecard_variable.
/// </summary>
public class SupplierScorecardVariable : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    private static readonly Regex ValidParamNameRegex = new(@"^[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.Compiled);

    public Guid? TenantId { get; set; }

    public string VariableLabel { get; set; } = null!;
    public string ParamName { get; set; } = null!;
    public string Path { get; set; } = null!;
    public bool IsCustom { get; set; }
    public string? Description { get; set; }

    protected SupplierScorecardVariable() { }

    public SupplierScorecardVariable(Guid id, string variableLabel, string paramName, string path,
        bool isCustom = false, string? description = null, Guid? tenantId = null)
        : base(id)
    {
        VariableLabel = Check.NotNullOrWhiteSpace(variableLabel, nameof(variableLabel), maxLength: SupplierScorecardVariableConsts.MaxVariableLabelLength);
        SetParamName(paramName);
        Path = Check.NotNullOrWhiteSpace(path, nameof(path), maxLength: SupplierScorecardVariableConsts.MaxPathLength);
        IsCustom = isCustom;
        Description = description;
        TenantId = tenantId;
    }

    public void SetParamName(string paramName)
    {
        var trimmed = Check.NotNullOrWhiteSpace(paramName, nameof(paramName), maxLength: SupplierScorecardVariableConsts.MaxParamNameLength).Trim();
        if (!ValidParamNameRegex.IsMatch(trimmed))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Parameter name '{trimmed}' must start with a letter or underscore and contain only letters, digits, and underscores.");
        }

        ParamName = trimmed;
    }
}
