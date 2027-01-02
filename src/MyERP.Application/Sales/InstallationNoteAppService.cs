using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

/// <summary>
/// Manages Installation Notes — tracks equipment/product installation after delivery.
/// Linked to Delivery Notes; validates installation date >= DN posting date and installed
/// qty <= DN qty (per DO-NOT on both InstallationNote and its ValidateInstallationDate method).
/// </summary>
[Authorize(MyERPPermissions.DeliveryNotes.Default)]
public class InstallationNoteAppService : ApplicationService, IInstallationNoteAppService
{
    private readonly IRepository<InstallationNote, Guid> _repository;
    private readonly IRepository<DeliveryNote, Guid> _deliveryNoteRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public InstallationNoteAppService(
        IRepository<InstallationNote, Guid> repository,
        IRepository<DeliveryNote, Guid> deliveryNoteRepository,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _deliveryNoteRepository = deliveryNoteRepository;
        _numberGenerator = numberGenerator;
    }

    public async Task<InstallationNoteDto> GetAsync(Guid id)
    {
        var note = await _repository.GetAsync(id);
        var dto = ObjectMapper.Map<InstallationNote, InstallationNoteDto>(note);
        await EnrichInstallationNoteDtoAsync(dto);
        return dto;
    }

    private async Task EnrichInstallationNoteDtoAsync(InstallationNoteDto dto)
    {
        var dn = await _deliveryNoteRepository.FindAsync(dto.DeliveryNoteId);
        if (dn != null)
            dto.DeliveryNoteNumber = dn.DeliveryNumber;

        var custRepo = LazyServiceProvider?.LazyGetService<IRepository<Customer, Guid>>();
        if (custRepo != null)
        {
            var customer = await custRepo.FindAsync(dto.CustomerId);
            if (customer != null)
                dto.CustomerName = customer.Name;
        }

        var itemIds = dto.Items.Select(i => i.ItemId).Where(id => id != Guid.Empty).Distinct().ToList();
        if (itemIds.Count > 0)
        {
            var itemRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            if (itemRepo != null)
            {
                var itemMap = (await itemRepo.GetQueryableAsync())
                    .Where(i => itemIds.Contains(i.Id))
                    .Select(i => new { i.Id, i.ItemName })
                    .ToDictionary(i => i.Id, i => i.ItemName);
                foreach (var row in dto.Items)
                {
                    if (itemMap.TryGetValue(row.ItemId, out var name))
                        row.ItemName = name;
                }
            }
        }
    }

    public async Task<PagedResultDto<InstallationNoteDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter; query = query.Where(x => x.InstallationNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(x => x.InstallationDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.InstallationDate < input.ToDate.Value.Date.AddDays(1));

        var count = query.Count();
        var list = query.OrderByDescending(x => x.InstallationDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<InstallationNoteDto>(count, list.Select(x => ObjectMapper.Map<InstallationNote, InstallationNoteDto>(x)).ToList());
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Create)]
    public async Task<InstallationNoteDto> CreateAsync(CreateInstallationNoteDto input)
    {
        if (input.Items == null || input.Items.Count == 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        var itemIds = input.Items.Select(i => i.ItemId).Distinct().ToArray();
        var itemValidation = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        if (itemValidation != null)
        {
            await itemValidation.ValidateItemsForTransactionAsync(itemIds);
        }

        foreach (var item in input.Items)
        {
            if (item.Qty <= 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", nameof(item.Qty));
            }
        }

        var deliveryNote = await _deliveryNoteRepository.GetAsync(input.DeliveryNoteId, includeDetails: true);
        if (deliveryNote.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch);
        }

        // Per ERPNext PR #61806 / commit 6128ae894d: validate DN status, return flag, and customer match
        if (deliveryNote.Status == DocumentStatus.Cancelled || deliveryNote.IsReturn)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Installation Note cannot be created against a cancelled or return Delivery Note.");
        }

        if (deliveryNote.CustomerId != input.CustomerId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Installation Note customer must match Delivery Note customer.");
        }

        var companyRestriction = LazyServiceProvider?.LazyGetService<CompanyRestrictionValidationService>();
        if (companyRestriction != null)
        {
            await companyRestriction.ValidateTransactionCompanyAsync(
                "InstallationNote", input.CompanyId, itemIds: itemIds, customerIds: new[] { input.CustomerId });
        }

        var number = await _numberGenerator.GenerateAsync("IN", input.CompanyId);
        var note = new InstallationNote(
            GuidGenerator.Create(),
            input.CompanyId,
            number,
            input.CustomerId,
            input.DeliveryNoteId,
            input.InstallationDate,
            CurrentTenant.Id);

        // Per DO-NOT on InstallationNote: cannot install before the DN was delivered.
        note.ValidateInstallationDate(deliveryNote.PostingDate);

        foreach (var item in input.Items)
        {
            var dnItemId = item.DeliveryNoteItemId;
            if (dnItemId.HasValue)
            {
                if (!deliveryNote.Items.Any(d => d.Id == dnItemId.Value && d.ItemId == item.ItemId))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Delivery Note Item {dnItemId.Value} does not belong to Delivery Note {deliveryNote.DeliveryNumber}.");
                }
            }
            else
            {
                dnItemId = deliveryNote.Items.FirstOrDefault(d => d.ItemId == item.ItemId)?.Id;
            }
            note.AddItem(item.ItemId, item.Qty, item.SerialNo, dnItemId);
        }

        // Per DO-NOT: installed qty must never exceed the DN's item qty, across all
        // (non-cancelled) Installation Notes raised against this DN.
        await ValidateItemQtyAsync(deliveryNote, note);

        await _repository.InsertAsync(note);
        return ObjectMapper.Map<InstallationNote, InstallationNoteDto>(note);
    }

    private async Task ValidateItemQtyAsync(DeliveryNote deliveryNote, InstallationNote note)
    {
        var query = await _repository.GetQueryableAsync();
        var priorNotes = query
            .Where(n => n.DeliveryNoteId == deliveryNote.Id
                     && n.Id != note.Id
                     && n.Status != DocumentStatus.Cancelled)
            .ToList();

        var alreadyInstalledByItem = priorNotes
            .SelectMany(n => n.Items)
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => i.Qty));

        // Per ERPNext PR #61806: deduct returned qty from DN item qty when validating installable qty
        var dnQtyByItem = deliveryNote.Items
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Max(0m, i.Quantity - Math.Abs(i.ReturnedQty))));

        foreach (var item in note.Items)
        {
            var dnQty = dnQtyByItem.GetValueOrDefault(item.ItemId);
            var alreadyInstalled = alreadyInstalledByItem.GetValueOrDefault(item.ItemId);
            var totalInstalled = alreadyInstalled + item.Qty;

            if (totalInstalled > dnQty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InstallationQtyExceedsDeliveryNote)
                    .WithData("itemId", item.ItemId)
                    .WithData("deliveryNoteQty", dnQty)
                    .WithData("alreadyInstalled", alreadyInstalled)
                    .WithData("newQty", item.Qty);
            }
        }
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Submit)]
    public async Task SubmitAsync(Guid id)
    {
        var note = await _repository.GetAsync(id);
        var deliveryNote = await _deliveryNoteRepository.GetAsync(note.DeliveryNoteId, includeDetails: true);

        // Per ERPNext installation_note.py validate_prevdoc_references(): Delivery Note must be submitted
        if (deliveryNote.Status != DocumentStatus.Submitted || deliveryNote.IsReturn)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Installation can only be recorded against a submitted Delivery Note.");
        }

        // Per ERPNext installation_note.py on_submit() -> validate_serial_no() / is_serial_no_added()
        var itemRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        if (itemRepo != null)
        {
            var itemIds = note.Items.Select(i => i.ItemId).Distinct().ToList();
            var itemsById = (await itemRepo.GetListAsync(i => itemIds.Contains(i.Id))).ToDictionary(i => i.Id);
            foreach (var row in note.Items)
            {
                if (!itemsById.TryGetValue(row.ItemId, out var itemEntity)) continue;
                var hasSerialText = !string.IsNullOrWhiteSpace(row.SerialNo);
                if (itemEntity.HasSerialNo && !hasSerialText)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("itemCode", itemEntity.ItemCode)
                        .WithData("detail", $"Serial No is mandatory for Item '{itemEntity.ItemCode}'.");
                }
                if (!itemEntity.HasSerialNo && hasSerialText)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("itemCode", itemEntity.ItemCode)
                        .WithData("detail", $"Item '{itemEntity.ItemCode}' is not a serialized Item.");
                }
            }
        }

        // Per ERPNext PR #61806 / commit d2f0e2981a: validate installable limit on submit in case returns occurred after creation
        await ValidateItemQtyAsync(deliveryNote, note);

        note.Submit();
        await _repository.UpdateAsync(note);

        // Update DeliveryNoteItem.InstalledQty and DeliveryNote status (per ERPNext status_updater)
        foreach (var item in note.Items)
        {
            DeliveryNoteItem? dnItem = null;
            if (item.DeliveryNoteItemId.HasValue)
            {
                dnItem = deliveryNote.Items.FirstOrDefault(d => d.Id == item.DeliveryNoteItemId.Value);
            }
            dnItem ??= deliveryNote.Items.FirstOrDefault(d => d.ItemId == item.ItemId);
            if (dnItem != null)
            {
                dnItem.InstalledQty += item.Qty;
            }
        }
        await _deliveryNoteRepository.UpdateAsync(deliveryNote, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "InstallationNote", note.Id,
                "Submitted", note.CompanyId,
                note.InstallationNumber, "Draft", "Submitted", CurrentUser.Id,
                $"Installation Note {note.InstallationNumber} submitted", CurrentTenant.Id));
        }
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Cancel)]
    public async Task CancelAsync(Guid id)
    {
        var note = await _repository.GetAsync(id);
        note.Cancel();
        await _repository.UpdateAsync(note);

        // Reverse DeliveryNoteItem.InstalledQty (per ERPNext status_updater)
        var deliveryNote = await _deliveryNoteRepository.GetAsync(note.DeliveryNoteId, includeDetails: true);
        foreach (var item in note.Items)
        {
            DeliveryNoteItem? dnItem = null;
            if (item.DeliveryNoteItemId.HasValue)
            {
                dnItem = deliveryNote.Items.FirstOrDefault(d => d.Id == item.DeliveryNoteItemId.Value);
            }
            dnItem ??= deliveryNote.Items.FirstOrDefault(d => d.ItemId == item.ItemId);
            if (dnItem != null)
            {
                dnItem.InstalledQty = Math.Max(0, dnItem.InstalledQty - item.Qty);
            }
        }
        await _deliveryNoteRepository.UpdateAsync(deliveryNote, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "InstallationNote", note.Id,
                "Cancelled", note.CompanyId,
                note.InstallationNumber, "Submitted", "Cancelled", CurrentUser.Id,
                $"Installation Note {note.InstallationNumber} cancelled", CurrentTenant.Id));
        }
    }
}
