using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.Accounts.Default)]
public class PaymentTermsTemplateAppService : ApplicationService, IPaymentTermsTemplateAppService
{
    private readonly IRepository<PaymentTermsTemplate, Guid> _repository;

    public PaymentTermsTemplateAppService(IRepository<PaymentTermsTemplate, Guid> repository)
        => _repository = repository;

    private async Task EnsureUniqueNameAsync(string name, Guid? excludeId = null)
    {
        var query = await _repository.GetQueryableAsync();
        if (query == null) return;

        var normalized = name.Trim().ToLowerInvariant();
        var duplicate = query.Any(t =>
            (!excludeId.HasValue || t.Id != excludeId.Value) &&
            t.Name.ToLower() == normalized);

        if (duplicate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("field", nameof(PaymentTermsTemplate.Name))
                .WithData("value", name.Trim())
                .WithData("detail", $"Payment Terms Template '{name.Trim()}' already exists.");
        }
    }

    public async Task<PagedResultDto<PaymentTermsTemplateDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var totalCount = query.Count();
        var items = query.OrderBy(t => t.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<PaymentTermsTemplateDto>(totalCount,
            items.Select(ObjectMapper.Map<PaymentTermsTemplate, PaymentTermsTemplateDto>).ToList());
    }

    public async Task<PaymentTermsTemplateDto> GetAsync(Guid id)
        => ObjectMapper.Map<PaymentTermsTemplate, PaymentTermsTemplateDto>(await _repository.GetAsync(id));

    [Authorize(MyERPPermissions.Accounts.Create)]
    public async Task<PaymentTermsTemplateDto> CreateAsync(CreateUpdatePaymentTermsTemplateDto input)
    {
        var trimmedName = Check.NotNullOrWhiteSpace(input.Name, nameof(input.Name), 200).Trim();
        await EnsureUniqueNameAsync(trimmedName);

        var template = new PaymentTermsTemplate(GuidGenerator.Create(), trimmedName, CurrentTenant.Id);
        template.ReplaceTerms((input.Terms ?? [])
            .Select(t => (t.InvoicePortion, t.CreditDays, t.Description, t.ModeOfPaymentId)));
        await _repository.InsertAsync(template);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "PaymentTermsTemplate", template.Id,
                "Created", Guid.Empty,
                template.Name, "Draft", "Active",
                CurrentUser.Id,
                $"Payment terms template '{template.Name}' created with {template.Terms.Count} terms", CurrentTenant.Id));
        }

        return ObjectMapper.Map<PaymentTermsTemplate, PaymentTermsTemplateDto>(template);
    }

    [Authorize(MyERPPermissions.Accounts.Edit)]
    public async Task<PaymentTermsTemplateDto> UpdateAsync(Guid id, CreateUpdatePaymentTermsTemplateDto input)
    {
        var trimmedName = Check.NotNullOrWhiteSpace(input.Name, nameof(input.Name), 200).Trim();
        await EnsureUniqueNameAsync(trimmedName, id);

        var template = await _repository.GetAsync(id);
        template.SetName(trimmedName);
        template.ReplaceTerms((input.Terms ?? [])
            .Select(t => (t.InvoicePortion, t.CreditDays, t.Description, t.ModeOfPaymentId)));
        await _repository.UpdateAsync(template);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "PaymentTermsTemplate", template.Id,
                "Updated", Guid.Empty,
                template.Name, "Active", "Active",
                CurrentUser.Id,
                $"Payment terms template '{template.Name}' updated", CurrentTenant.Id));
        }

        return ObjectMapper.Map<PaymentTermsTemplate, PaymentTermsTemplateDto>(template);
    }

    [Authorize(MyERPPermissions.Accounts.Delete)]
    public async Task DeleteAsync(Guid id) => await _repository.DeleteAsync(id);
}
