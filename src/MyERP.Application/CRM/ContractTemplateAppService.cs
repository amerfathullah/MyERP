using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.CRM.Entities;
using MyERP.Permissions;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.CRM;

[Authorize(MyERPPermissions.Leads.Default)]
public class ContractTemplateAppService : ApplicationService, IContractTemplateAppService
{
    private readonly IRepository<ContractTemplate, Guid> _repository;

    public ContractTemplateAppService(IRepository<ContractTemplate, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<ContractTemplateDto> GetAsync(Guid id)
    {
        var entity = (await _repository.WithDetailsAsync()).First(t => t.Id == id);
        return MapToDto(entity);
    }

    public async Task<PagedResultDto<ContractTemplateDto>> GetListAsync(GetContractTemplateListDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(t => t.Title.Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderBy(t => t.Title)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<ContractTemplateDto>(totalCount, items.Select(MapToDto).ToList());
    }

    [Authorize(MyERPPermissions.Leads.Create)]
    public async Task<ContractTemplateDto> CreateAsync(CreateUpdateContractTemplateDto input)
    {
        await GuardUniqueTitleAsync(input.Title, null);

        var entity = new ContractTemplate(GuidGenerator.Create(), input.Title, CurrentTenant.Id)
        {
            ContractTerms = input.ContractTerms,
            RequiresFulfilment = input.RequiresFulfilment,
        };

        foreach (var term in input.FulfilmentTerms ?? Enumerable.Empty<CreateFulfilmentTermDto>())
        {
            entity.AddFulfilmentTerm(new ContractTemplateFulfilmentTerm(GuidGenerator.Create(), entity.Id, term.TermText));
        }

        await _repository.InsertAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ContractTemplate", entity.Id,
                "Created", Guid.Empty,
                entity.Title, "Draft", "Active",
                CurrentUser?.Id,
                $"Contract template '{entity.Title}' created with {entity.FulfilmentTerms.Count} fulfilment terms", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<ContractTemplateDto> UpdateAsync(Guid id, CreateUpdateContractTemplateDto input)
    {
        await GuardUniqueTitleAsync(input.Title, id);

        var entity = (await _repository.WithDetailsAsync()).First(t => t.Id == id);
        entity.Title = Check.NotNullOrWhiteSpace(input.Title, nameof(input.Title), ContractTemplateConsts.MaxTitleLength);
        entity.ContractTerms = input.ContractTerms;
        entity.RequiresFulfilment = input.RequiresFulfilment;

        if (input.FulfilmentTerms != null)
        {
            entity.ClearFulfilmentTerms();
            foreach (var term in input.FulfilmentTerms)
            {
                entity.AddFulfilmentTerm(new ContractTemplateFulfilmentTerm(GuidGenerator.Create(), entity.Id, term.TermText));
            }
        }

        await _repository.UpdateAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ContractTemplate", entity.Id,
                "Updated", Guid.Empty,
                entity.Title, "Active", "Active",
                CurrentUser?.Id,
                $"Contract template '{entity.Title}' updated ({entity.FulfilmentTerms.Count} fulfilment terms)", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Renders contract template terms replacing field placeholders with provided context values.
    /// Per ERPNext PR #59919 (commits cdaa83185d &amp; 897cffd9f3):
    /// - Blank/null/missing fields render as empty string ("") rather than "None" or the raw placeholder.
    /// - Single-line terms ending in a file extension (e.g. https://example.com/terms.html) are rendered cleanly as text.
    /// </summary>
    public async Task<RenderedContractTermsDto> RenderContractTermsAsync(RenderContractTermsDto input)
    {
        var template = await _repository.GetAsync(input.TemplateId);
        if (string.IsNullOrEmpty(template.ContractTerms))
        {
            return new RenderedContractTermsDto
            {
                TemplateId = template.Id,
                ContractTerms = null,
            };
        }

        var rendered = RenderTerms(template.ContractTerms, input.Context);
        return new RenderedContractTermsDto
        {
            TemplateId = template.Id,
            ContractTerms = rendered,
        };
    }

    public static string RenderTerms(string? terms, System.Collections.Generic.IDictionary<string, string?>? context)
    {
        if (string.IsNullOrEmpty(terms))
            return terms ?? string.Empty;

        // Replace placeholders: {{ fieldname }} or {{fieldname}}
        var rendered = System.Text.RegularExpressions.Regex.Replace(
            terms,
            @"\{\{\s*([a-zA-Z0-9_]+)\s*\}\}",
            match =>
            {
                var fieldName = match.Groups[1].Value;
                if (context != null && context.TryGetValue(fieldName, out var value) && value != null)
                {
                    return value;
                }
                return string.Empty;
            });

        return rendered;
    }

    private async Task GuardUniqueTitleAsync(string title, Guid? excludeId)
    {
        var trimmed = Check.NotNullOrWhiteSpace(title, nameof(title), ContractTemplateConsts.MaxTitleLength).Trim();
        var query = await _repository.GetQueryableAsync();
        if (query == null) return;

        var existingTitles = query
            .Where(t => !excludeId.HasValue || t.Id != excludeId.Value)
            .Select(t => t.Title)
            .ToList();

        if (existingTitles.Any(t => string.Equals(t?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("detail", $"Contract Template '{trimmed}' already exists.");
        }
    }

    private static ContractTemplateDto MapToDto(ContractTemplate e) => new()
    {
        Id = e.Id,
        Title = e.Title,
        ContractTerms = e.ContractTerms,
        RequiresFulfilment = e.RequiresFulfilment,
        CreationTime = e.CreationTime,
        LastModificationTime = e.LastModificationTime,
        FulfilmentTerms = e.FulfilmentTerms.Select(t => new ContractTemplateFulfilmentTermDto
        {
            Id = t.Id,
            TermText = t.TermText,
        }).ToList(),
    };
}
