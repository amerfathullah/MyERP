using System;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.HumanResources.Entities;

/// <summary>
/// Department master — hierarchical org unit per company. Maps to ERPNext setup/doctype/department.
/// Referenced by Employee.Department via its unique (per company) Name.
/// </summary>
public class Department : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    public string Name { get; private set; } = null!;
    public Guid CompanyId { get; set; }

    /// <summary>Parent department (null = root).</summary>
    public Guid? ParentId { get; set; }

    /// <summary>If true, this is a category group (cannot be assigned to employees directly).</summary>
    public bool IsGroup { get; set; }

    public bool IsActive { get; set; } = true;

    protected Department() { }

    public Department(Guid id, string name, Guid companyId, bool isGroup = false, Guid? parentId = null, Guid? tenantId = null)
        : base(id)
    {
        Rename(name);
        CompanyId = companyId;
        IsGroup = isGroup;
        ParentId = parentId;
        TenantId = tenantId;
    }

    public void Rename(string name)
        => Name = Check.NotNullOrWhiteSpace(name, nameof(name), 200);

    /// <summary>
    /// Appends <c>" - {companyAbbr}"</c> when renaming a Department only if <paramref name="newName"/>
    /// does not already end with that suffix per ERPNext PR #60333 (<c>department.py: before_rename</c>),
    /// avoiding false substring matches when the company abbreviation appears earlier in the name.
    /// </summary>
    public static string NormalizeAbbreviatedRename(string newName, string? companyAbbr)
    {
        var trimmed = (newName ?? string.Empty).Trim();
        var abbr = companyAbbr?.Trim();
        if (string.IsNullOrWhiteSpace(abbr))
        {
            return trimmed;
        }

        var suffix = $" - {abbr}";
        return trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"{trimmed}{suffix}";
    }

    /// <summary>
    /// Rejects assigning a disabled Department to an Employee unless restoring a previously archived
    /// department reference per ERPNext PR #60333 (<c>employee.py: validate</c>).
    /// </summary>
    public static void ValidateEmployeeDepartmentAssignment(
        bool departmentChanged,
        bool targetDepartmentDisabled,
        bool isRestoringDepartment = false)
    {
        if (departmentChanged && !isRestoringDepartment && targetDepartmentDisabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot assign a disabled Department");
        }
    }
}
