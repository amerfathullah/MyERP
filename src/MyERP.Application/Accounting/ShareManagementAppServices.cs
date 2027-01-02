using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.ShareManagement.Default)]
public class ShareTypeAppService : ApplicationService, IShareTypeAppService
{
    private readonly IRepository<ShareType, Guid> _repository;

    public ShareTypeAppService(IRepository<ShareType, Guid> repository) => _repository = repository;

    public async Task<ListResultDto<ShareTypeDto>> GetListAsync()
    {
        var query = await _repository.GetQueryableAsync();
        var items = query.OrderBy(t => t.Title).ToList();
        return new ListResultDto<ShareTypeDto>(items.Select(ObjectMapper.Map<ShareType, ShareTypeDto>).ToList());
    }

    [Authorize(MyERPPermissions.ShareManagement.Create)]
    public async Task<ShareTypeDto> CreateAsync(CreateUpdateShareTypeDto input)
    {
        var type = new ShareType(GuidGenerator.Create(), input.Title, CurrentTenant.Id) { Description = input.Description };
        await _repository.InsertAsync(type);
        return ObjectMapper.Map<ShareType, ShareTypeDto>(type);
    }

    [Authorize(MyERPPermissions.ShareManagement.Edit)]
    public async Task<ShareTypeDto> UpdateAsync(Guid id, CreateUpdateShareTypeDto input)
    {
        var type = await _repository.GetAsync(id);
        type.Title = input.Title;
        type.Description = input.Description;
        await _repository.UpdateAsync(type);
        return ObjectMapper.Map<ShareType, ShareTypeDto>(type);
    }

    [Authorize(MyERPPermissions.ShareManagement.Delete)]
    public async Task DeleteAsync(Guid id) => await _repository.DeleteAsync(id);
}

[Authorize(MyERPPermissions.ShareManagement.Default)]
public class ShareholderAppService : ApplicationService, IShareholderAppService
{
    private readonly IRepository<Shareholder, Guid> _repository;
    private readonly IRepository<ShareTransfer, Guid> _shareTransferRepository;

    public ShareholderAppService(
        IRepository<Shareholder, Guid> repository,
        IRepository<ShareTransfer, Guid> shareTransferRepository)
    {
        _repository = repository;
        _shareTransferRepository = shareTransferRepository;
    }

    public async Task<PagedResultDto<ShareholderDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(s => s.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter.Trim().ToLower();
            query = query.Where(s =>
                s.Title.ToLower().Contains(f)
                || (s.FolioNo != null && s.FolioNo.ToLower().Contains(f)));
        }

        var totalCount = query.Count();
        var items = query.OrderBy(s => s.Title).Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<ShareholderDto>(totalCount, items.Select(ObjectMapper.Map<Shareholder, ShareholderDto>).ToList());
    }

    public async Task<ShareholderDto> GetAsync(Guid id)
    {
        var shareholder = (await _repository.WithDetailsAsync()).FirstOrDefault(s => s.Id == id)
            ?? throw new EntityNotFoundException(typeof(Shareholder), id);
        return ObjectMapper.Map<Shareholder, ShareholderDto>(shareholder);
    }

    [Authorize(MyERPPermissions.ShareManagement.Create)]
    public async Task<ShareholderDto> CreateAsync(CreateUpdateShareholderDto input)
    {
        var shareholder = new Shareholder(GuidGenerator.Create(), input.CompanyId, input.Title, isCompany: false, tenantId: CurrentTenant.Id)
        {
            FolioNo = input.FolioNo,
        };
        await _repository.InsertAsync(shareholder);
        return ObjectMapper.Map<Shareholder, ShareholderDto>(shareholder);
    }

    [Authorize(MyERPPermissions.ShareManagement.Edit)]
    public async Task<ShareholderDto> UpdateAsync(Guid id, CreateUpdateShareholderDto input)
    {
        var shareholder = (await _repository.WithDetailsAsync()).FirstOrDefault(s => s.Id == id)
            ?? throw new EntityNotFoundException(typeof(Shareholder), id);

        // Per ERPNext PR #61496 / commits 3421cba306 & 6ddb6d8617: protect shareholder registers
        if (shareholder.CompanyId != input.CompanyId)
        {
            if (shareholder.ShareBalances.Any(b => b.NoOfShares > 0))
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot change company of a shareholder with active shares.");
            }

            var transferQuery = await _shareTransferRepository.GetQueryableAsync();
            var hasSubmittedTransfers = transferQuery.Any(t =>
                t.Status == Core.DocumentStatus.Submitted &&
                (t.FromShareholderId == id || t.ToShareholderId == id || (shareholder.IsCompany && t.CompanyId == shareholder.CompanyId)));

            if (hasSubmittedTransfers)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot change company of a shareholder with submitted share transfers.");
            }

            shareholder.CompanyId = input.CompanyId;
        }

        shareholder.Title = input.Title;
        shareholder.FolioNo = input.FolioNo;
        await _repository.UpdateAsync(shareholder);
        return ObjectMapper.Map<Shareholder, ShareholderDto>(shareholder);
    }

    [Authorize(MyERPPermissions.ShareManagement.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var shareholder = (await _repository.WithDetailsAsync()).FirstOrDefault(s => s.Id == id)
            ?? throw new EntityNotFoundException(typeof(Shareholder), id);

        // Per ERPNext PR #61496 / commits 3421cba306 & 6ddb6d8617: protect shareholder registers
        if (shareholder.ShareBalances.Any(b => b.NoOfShares > 0))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot delete a shareholder with active shares. Transfer shares first.");
        }

        var transferQuery = await _shareTransferRepository.GetQueryableAsync();
        var hasSubmittedTransfers = transferQuery.Any(t =>
            t.Status == Core.DocumentStatus.Submitted &&
            (t.FromShareholderId == id || t.ToShareholderId == id || (shareholder.IsCompany && t.CompanyId == shareholder.CompanyId)));

        if (hasSubmittedTransfers)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot delete a shareholder with submitted share transfers.");
        }

        await _repository.DeleteAsync(id);
    }
}

[Authorize(MyERPPermissions.ShareManagement.Default)]
public class ShareTransferAppService : ApplicationService, IShareTransferAppService
{
    private readonly IRepository<ShareTransfer, Guid> _repository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly ShareTransferService _shareTransferService;

    public ShareTransferAppService(
        IRepository<ShareTransfer, Guid> repository,
        IRepository<Company, Guid> companyRepository,
        ShareTransferService shareTransferService)
    {
        _repository = repository;
        _companyRepository = companyRepository;
        _shareTransferService = shareTransferService;
    }

    public async Task<PagedResultDto<ShareTransferDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(t => t.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(t => t.Status == status);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter.Trim().ToLower();
            var matchedType = Enum.TryParse<ShareTransferType>(input.Filter.Trim(), true, out var parsedType);
            query = query.Where(t =>
                (matchedType && t.TransferType == parsedType)
                || (t.FromFolioNo != null && t.FromFolioNo.ToLower().Contains(f))
                || (t.ToFolioNo != null && t.ToFolioNo.ToLower().Contains(f))
                || (t.Remarks != null && t.Remarks.ToLower().Contains(f)));
        }

        if (input.FromDate.HasValue)
            query = query.Where(t => t.Date >= input.FromDate.Value);

        if (input.ToDate.HasValue)
            query = query.Where(t => t.Date <= input.ToDate.Value);

        var totalCount = query.Count();
        var items = query.OrderByDescending(t => t.Date).ThenByDescending(t => t.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<ShareTransferDto>(totalCount, items.Select(ObjectMapper.Map<ShareTransfer, ShareTransferDto>).ToList());
    }

    public async Task<ShareTransferDto> GetAsync(Guid id)
    {
        var transfer = await _repository.GetAsync(id);
        return ObjectMapper.Map<ShareTransfer, ShareTransferDto>(transfer);
    }

    [Authorize(MyERPPermissions.ShareManagement.Create)]
    public async Task<ShareTransferDto> CreateAsync(CreateUpdateShareTransferDto input)
    {
        await ValidateTransferAccountsAsync(input.CompanyId, input.EquityOrLiabilityAccountId, input.AssetAccountId);

        var transfer = new ShareTransfer(GuidGenerator.Create(), input.CompanyId, input.TransferType, input.Date,
            input.ShareTypeId, input.FromNo, input.ToNo, input.Rate, CurrentTenant.Id);
        ApplyInput(transfer, input);
        transfer.Validate();
        await PopulateAndValidateShareholdersAsync(transfer);
        await _repository.InsertAsync(transfer);

        await LogActivityAsync(transfer, "Created", "Draft", "Draft",
            $"Share transfer ({transfer.TransferType}) created for shares {transfer.FromNo}-{transfer.ToNo}");

        return ObjectMapper.Map<ShareTransfer, ShareTransferDto>(transfer);
    }

    [Authorize(MyERPPermissions.ShareManagement.Edit)]
    public async Task<ShareTransferDto> UpdateAsync(Guid id, CreateUpdateShareTransferDto input)
    {
        var transfer = await _repository.GetAsync(id);
        if (transfer.Status != DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "ShareTransfer")
                .WithData("status", transfer.Status.ToString());
        await ValidateTransferAccountsAsync(input.CompanyId, input.EquityOrLiabilityAccountId, input.AssetAccountId);
        ApplyInput(transfer, input);
        transfer.Validate();
        await PopulateAndValidateShareholdersAsync(transfer);
        await _repository.UpdateAsync(transfer);
        return ObjectMapper.Map<ShareTransfer, ShareTransferDto>(transfer);
    }

    private async Task ValidateTransferAccountsAsync(
        Guid companyId, Guid? equityOrLiabilityAccountId, Guid? assetAccountId)
    {
        if (LazyServiceProvider == null)
            return;

        var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Account, Guid>>();
        if (accountRepo == null)
            return;

        var ids = new[] { equityOrLiabilityAccountId ?? Guid.Empty, assetAccountId ?? Guid.Empty }
            .Where(id => id != Guid.Empty)
            .Distinct();

        IQueryable<Account>? queryable = null;
        foreach (var accountId in ids)
        {
            var account = await accountRepo.FindAsync(accountId);
            if (account == null)
            {
                queryable ??= await accountRepo.GetQueryableAsync();
                account = queryable?.FirstOrDefault(a => a.Id == accountId);
            }
            if (account == null) continue;

            if (companyId != Guid.Empty && account.CompanyId != Guid.Empty && account.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("accountCompany", account.CompanyId)
                    .WithData("documentCompany", companyId);
            }
            if (account.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                    .WithData("accountCode", account.AccountCode)
                    .WithData("accountName", account.AccountName);
            }
        }
    }

    [Authorize(MyERPPermissions.ShareManagement.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var transfer = await _repository.GetAsync(id);
        if (transfer.Status != Core.DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "ShareTransfer")
                .WithData("status", transfer.Status.ToString());
        await _repository.DeleteAsync(transfer);
    }

    [Authorize(MyERPPermissions.ShareManagement.Submit)]
    public async Task<ShareTransferDto> SubmitAsync(Guid id)
    {
        var transfer = await _repository.GetAsync(id);
        var company = await _companyRepository.GetAsync(transfer.CompanyId);
        await _shareTransferService.SubmitAsync(transfer, company.Name);
        await _repository.UpdateAsync(transfer);

        await LogActivityAsync(transfer, "Submitted", "Draft", "Submitted",
            $"Share transfer ({transfer.TransferType}) submitted for {transfer.NoOfShares} share(s) ({transfer.FromNo}-{transfer.ToNo})");

        return ObjectMapper.Map<ShareTransfer, ShareTransferDto>(transfer);
    }

    [Authorize(MyERPPermissions.ShareManagement.Cancel)]
    public async Task<ShareTransferDto> CancelAsync(Guid id)
    {
        var transfer = await _repository.GetAsync(id);

        // Block cancelling Share Transfer while an active linked Journal Entry exists
        var jeRepo = LazyServiceProvider?.LazyGetService<IRepository<JournalEntry, Guid>>();
        if (jeRepo != null)
        {
            var activeJe = (await jeRepo.GetQueryableAsync())
                .FirstOrDefault(j => j.ReferenceType == "ShareTransfer"
                    && j.ReferenceId == transfer.Id
                    && (j.Status == DocumentStatus.Submitted || j.Status == DocumentStatus.Posted));
            if (activeJe != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents)
                    .WithData("documentType", "ShareTransfer")
                    .WithData("dependent", $"Journal Entry {activeJe.EntryNumber ?? activeJe.Id.ToShortCode()}");
            }
        }

        var company = await _companyRepository.GetAsync(transfer.CompanyId);
        await _shareTransferService.CancelAsync(transfer, company.Name);
        await _repository.UpdateAsync(transfer);

        await LogActivityAsync(transfer, "Cancelled", "Submitted", "Cancelled",
            $"Share transfer ({transfer.TransferType}) cancelled for shares {transfer.FromNo}-{transfer.ToNo}");

        return ObjectMapper.Map<ShareTransfer, ShareTransferDto>(transfer);
    }

    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<JournalEntryDto> CreateJournalEntryAsync(Guid id)
    {
        var transfer = await _repository.GetAsync(id);
        if (transfer.Status != DocumentStatus.Submitted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Journal Entry can only be created for a Submitted Share Transfer.");
        }

        if (transfer.TransferType == ShareTransferType.Transfer)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Journal Entry applies only to Issue or Purchase share transfers.");
        }

        if (transfer.Amount <= 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "Amount");
        }

        if (transfer.EquityOrLiabilityAccountId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ShareTransferMissingAccount)
                .WithData("field", "EquityOrLiabilityAccount");
        }

        if (!transfer.AssetAccountId.HasValue || transfer.AssetAccountId.Value == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ShareTransferMissingAccount)
                .WithData("field", "AssetAccount");
        }

        await ValidateCreateJournalEntryGuardsAsync(transfer);

        var fyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<FiscalYear, Guid>>();
        var fyQuery = await fyRepo.GetQueryableAsync();
        var postingDate = transfer.Date.Date;
        var fiscalYear = fyQuery
            .Where(f => f.CompanyId == transfer.CompanyId && f.StartDate <= postingDate && f.EndDate >= postingDate)
            .OrderByDescending(f => f.StartDate)
            .FirstOrDefault()
            ?? throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"No fiscal year covers posting date {postingDate:yyyy-MM-dd}.");

        var isIssue = transfer.TransferType == ShareTransferType.Issue;
        var debitAccountId = isIssue ? transfer.AssetAccountId.Value : transfer.EquityOrLiabilityAccountId;
        var creditAccountId = isIssue ? transfer.EquityOrLiabilityAccountId : transfer.AssetAccountId.Value;
        var narration = isIssue
            ? $"Share Issue: {transfer.NoOfShares} share(s) ({transfer.FromNo}-{transfer.ToNo}) @ {transfer.Rate:0.00}"
            : $"Share Purchase (Buyback): {transfer.NoOfShares} share(s) ({transfer.FromNo}-{transfer.ToNo}) @ {transfer.Rate:0.00}";

        var jeService = LazyServiceProvider.LazyGetRequiredService<IJournalEntryAppService>();
        var je = await jeService.CreateAsync(new CreateJournalEntryDto
        {
            CompanyId = transfer.CompanyId,
            FiscalYearId = fiscalYear.Id,
            PostingDate = postingDate,
            VoucherType = JournalEntryVoucherType.JournalEntry,
            ReferenceType = "ShareTransfer",
            ReferenceId = transfer.Id,
            Narration = narration,
            Lines = new List<CreateJournalEntryLineDto>
            {
                new()
                {
                    AccountId = debitAccountId,
                    Amount = transfer.Amount,
                    IsDebit = true,
                    Description = narration,
                },
                new()
                {
                    AccountId = creditAccountId,
                    Amount = transfer.Amount,
                    IsDebit = false,
                    Description = narration,
                },
            },
        });

        await LogActivityAsync(transfer, "JournalEntryCreated", "Submitted", "Submitted",
            $"Journal Entry {je.EntryNumber ?? je.Id.ToShortCode()} created for amount {transfer.Amount:C}");

        return je;
    }

    private async Task ValidateCreateJournalEntryGuardsAsync(ShareTransfer transfer)
    {
        var jeRepo = LazyServiceProvider?.LazyGetService<IRepository<JournalEntry, Guid>>();
        if (jeRepo != null)
        {
            var existingJe = (await jeRepo.GetQueryableAsync())
                .FirstOrDefault(j => j.ReferenceType == "ShareTransfer"
                    && j.ReferenceId == transfer.Id
                    && j.Status != DocumentStatus.Cancelled);
            if (existingJe != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Journal Entry {existingJe.EntryNumber ?? existingJe.Id.ToShortCode()} already exists for this Share Transfer.");
            }
        }

        var orchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        if (orchestrator != null)
        {
            await orchestrator.ValidatePostingPeriodAsync(transfer.CompanyId, transfer.Date, "ShareTransfer");
        }
    }

    private async Task PopulateAndValidateShareholdersAsync(ShareTransfer transfer)
    {
        if (LazyServiceProvider == null) return;
        var shareholderRepo = LazyServiceProvider.LazyGetService<IRepository<Shareholder, Guid>>();
        if (shareholderRepo == null) return;

        if (transfer.FromShareholderId.HasValue)
        {
            var fromHolder = await shareholderRepo.FindAsync(transfer.FromShareholderId.Value);
            if (fromHolder != null)
            {
                if (transfer.CompanyId != Guid.Empty && fromHolder.CompanyId != Guid.Empty && fromHolder.CompanyId != transfer.CompanyId)
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("shareholderCompany", fromHolder.CompanyId)
                        .WithData("documentCompany", transfer.CompanyId);
                transfer.FromFolioNo = fromHolder.FolioNo;
            }
        }

        if (transfer.ToShareholderId.HasValue)
        {
            var toHolder = await shareholderRepo.FindAsync(transfer.ToShareholderId.Value);
            if (toHolder != null)
            {
                if (transfer.CompanyId != Guid.Empty && toHolder.CompanyId != Guid.Empty && toHolder.CompanyId != transfer.CompanyId)
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("shareholderCompany", toHolder.CompanyId)
                        .WithData("documentCompany", transfer.CompanyId);
                transfer.ToFolioNo = toHolder.FolioNo;
            }
        }
    }

    private async Task LogActivityAsync(ShareTransfer transfer, string action, string fromStatus, string toStatus, string detail)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;
        await activityLogRepo.InsertAsync(new DocumentActivityLog(
            GuidGenerator?.Create() ?? Guid.NewGuid(),
            "ShareTransfer",
            transfer.Id,
            action,
            transfer.CompanyId,
            $"{transfer.TransferType} {transfer.FromNo}-{transfer.ToNo}",
            fromStatus,
            toStatus,
            CurrentUser?.Id,
            detail,
            CurrentTenant?.Id));
    }

    private static void ApplyInput(ShareTransfer transfer, CreateUpdateShareTransferDto input)
    {
        transfer.CompanyId = input.CompanyId;
        transfer.TransferType = input.TransferType;
        transfer.Date = input.Date;
        transfer.FromShareholderId = input.FromShareholderId;
        transfer.ToShareholderId = input.ToShareholderId;
        transfer.ShareTypeId = input.ShareTypeId;
        transfer.FromNo = input.FromNo;
        transfer.ToNo = input.ToNo;
        transfer.Rate = input.Rate;
        transfer.Amount = input.Rate * (input.ToNo - input.FromNo + 1);
        transfer.EquityOrLiabilityAccountId = input.EquityOrLiabilityAccountId;
        transfer.AssetAccountId = input.AssetAccountId;
        transfer.Remarks = input.Remarks;
    }
}
