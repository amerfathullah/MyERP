using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Core;

[Authorize(MyERPPermissions.Companies.Default)]
public class DocumentSeriesAppService : ApplicationService, IDocumentSeriesAppService
{
    private readonly IRepository<DocumentSeries, Guid> _repository;
    public DocumentSeriesAppService(IRepository<DocumentSeries, Guid> repository) => _repository = repository;

    public async Task<PagedResultDto<DocumentSeriesDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(d => d.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var term = input.Filter.Trim().ToLower();
            query = query.Where(d => d.Name.ToLower().Contains(term) || d.DocumentType.ToLower().Contains(term) || d.Prefix.ToLower().Contains(term));
        }
        var totalCount = query.Count();
        var items = query.OrderBy(d => d.DocumentType).ThenBy(d => d.Prefix)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<DocumentSeriesDto>(totalCount, items.Select(ObjectMapper.Map<DocumentSeries, DocumentSeriesDto>).ToList());
    }

    [Authorize(MyERPPermissions.Companies.Create)]
    public async Task<DocumentSeriesDto> CreateAsync(CreateDocumentSeriesDto input)
    {
        var ds = new DocumentSeries(GuidGenerator.Create(), input.CompanyId,
            input.Name, input.DocumentType, input.Prefix, CurrentTenant.Id)
        { NumberPadding = input.NumberPadding };
        await _repository.InsertAsync(ds);
        return ObjectMapper.Map<DocumentSeries, DocumentSeriesDto>(ds);
    }
}
