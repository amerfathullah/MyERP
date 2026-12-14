using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.Accounts.Default)]
public class CostCenterAppService : ApplicationService, ICostCenterAppService
{
    private readonly IRepository<CostCenter, Guid> _repository;

    public CostCenterAppService(IRepository<CostCenter, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<PagedResultDto<CostCenterDto>> GetListAsync(GetCostCenterListDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(c => c.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(c => c.Name.Contains(f));
        }

        query = query.Where(c => c.IsActive);
        var totalCount = query.Count();
        var items = query
            .OrderBy(c => c.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<CostCenterDto>(totalCount, items.Select(ObjectMapper.Map<CostCenter, CostCenterDto>).ToList());
    }

    /// <summary>
    /// Formats Cost Center name with optional number and company abbreviation per ERPNext accounts/utils.py get_autoname_with_number
    /// (PR #62103 / commit cf4e3a0715).
    /// </summary>
    public static string FormatCostCenterName(string rawName, string? costCenterNumber, string companyAbbr)
    {
        if (string.IsNullOrWhiteSpace(companyAbbr))
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Company does not exist or has no abbreviation.");

        var cleanTitle = rawName.Trim();
        var cleanAbbr = companyAbbr.Trim();

        if (cleanTitle.EndsWith($" - {cleanAbbr}", StringComparison.OrdinalIgnoreCase))
        {
            cleanTitle = cleanTitle[..^(cleanAbbr.Length + 3)].Trim();
        }

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(costCenterNumber))
        {
            parts.Add(costCenterNumber.Trim());
        }
        parts.Add(cleanTitle);
        parts.Add(cleanAbbr);

        return string.Join(" - ", parts);
    }

    [Authorize(MyERPPermissions.Accounts.Create)]
    public async Task<CostCenterDto> CreateAsync(CreateCostCenterDto input)
    {
        // Validate company exists and has abbreviation (ERPNext PR #62103 / commit cf4e3a0715)
        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.Company, Guid>>();
        var company = await companyRepo.FindAsync(input.CompanyId);
        if (company == null || string.IsNullOrWhiteSpace(company.ShortName))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Company {input.CompanyId} does not exist or has no abbreviation.");
        }

        await ValidateParentCostCenterAsync(input.CompanyId, null, input.ParentId);

        var formattedName = FormatCostCenterName(input.Name, input.CostCenterNumber, company.ShortName);
        var cc = new CostCenter(GuidGenerator.Create(), input.CompanyId, formattedName,
            input.IsGroup, input.ParentId, CurrentTenant.Id)
        { CostCenterNumber = input.CostCenterNumber };
        await _repository.InsertAsync(cc);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "CostCenter", cc.Id,
            "Created", cc.CompanyId,
            cc.Name, "Draft", "Active",
            CurrentUser.Id,
            $"Cost center '{cc.Name}' created", CurrentTenant.Id));

        return ObjectMapper.Map<CostCenter, CostCenterDto>(cc);
    }

    [Authorize(MyERPPermissions.Accounts.Edit)]
    public async Task<CostCenterDto> UpdateAsync(Guid id, CreateCostCenterDto input)
    {
        if (input.ParentId == id)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "A cost center cannot be its own parent.");
        }

        var cc = await _repository.GetAsync(id);
        await ValidateParentCostCenterAsync(cc.CompanyId, id, input.ParentId);

        if (cc.IsGroup && !input.IsGroup)
        {
            var ccQuery = await _repository.GetQueryableAsync();
            if (ccQuery.Any(c => c.ParentId == id))
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot convert a Group Cost Center with existing child cost centers into a ledger.");
            }
        }

        cc.Name = input.Name;
        cc.CostCenterNumber = input.CostCenterNumber;
        cc.IsGroup = input.IsGroup;
        cc.ParentId = input.ParentId;
        await _repository.UpdateAsync(cc);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "CostCenter", cc.Id,
            "Updated", cc.CompanyId,
            cc.Name, "Active", "Active",
            CurrentUser.Id,
            $"Cost center '{cc.Name}' updated", CurrentTenant.Id));

        return ObjectMapper.Map<CostCenter, CostCenterDto>(cc);
    }

    /// <summary>
    /// Returns the hierarchical Cost Center tree for a company (ERPNext PR #58520 / commit a1b402020e).
    /// </summary>
    public async Task<System.Collections.Generic.List<CostCenterTreeNodeDto>> GetTreeAsync(Guid companyId, bool includeDisabled = false)
    {
        var query = await _repository.GetQueryableAsync();
        var baseQuery = query.Where(c => c.CompanyId == companyId);
        if (!includeDisabled)
        {
            baseQuery = baseQuery.Where(c => c.IsActive);
        }

        var costCenters = baseQuery
            .OrderBy(c => c.CostCenterNumber)
            .ThenBy(c => c.Name)
            .ToList();

        var nodes = costCenters.Select(c => new CostCenterTreeNodeDto
        {
            Id = c.Id,
            CompanyId = c.CompanyId,
            Name = c.Name,
            CostCenterNumber = c.CostCenterNumber,
            IsGroup = c.IsGroup,
            ParentId = c.ParentId,
            IsActive = c.IsActive
        }).ToList();

        var nodeMap = nodes.ToDictionary(n => n.Id);
        var rootNodes = new System.Collections.Generic.List<CostCenterTreeNodeDto>();

        foreach (var node in nodes)
        {
            if (node.ParentId.HasValue && nodeMap.TryGetValue(node.ParentId.Value, out var parent))
            {
                parent.Children.Add(node);
            }
            else
            {
                rootNodes.Add(node);
            }
        }

        return rootNodes;
    }

    private async Task ValidateParentCostCenterAsync(Guid companyId, Guid? currentId, Guid? parentId)
    {
        if (!parentId.HasValue)
            return;

        if (currentId.HasValue && parentId.Value == currentId.Value)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "A cost center cannot be its own parent.");
        }

        var parent = await _repository.FindAsync(parentId.Value);
        if (parent == null)
            return;

        if (companyId != Guid.Empty && parent.CompanyId != Guid.Empty && parent.CompanyId != companyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("parentCompany", parent.CompanyId)
                .WithData("costCenterCompany", companyId);
        }

        if (!parent.IsGroup)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Parent Cost Center '{parent.Name}' must be a group cost center.");
        }

        if (currentId.HasValue)
        {
            var visited = new HashSet<Guid> { currentId.Value };
            var cursor = parent.ParentId;
            while (cursor.HasValue)
            {
                if (!visited.Add(cursor.Value))
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Circular parent hierarchy detected in Cost Center tree.");
                }

                var ancestor = await _repository.FindAsync(cursor.Value);
                cursor = ancestor?.ParentId;
            }
        }
    }
}
