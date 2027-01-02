using System;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.ProcessDeferredAccountings.Default)]
public class ProcessDeferredAccountingAppService : MyERPAppService, IProcessDeferredAccountingAppService
{
    private readonly IRepository<ProcessDeferredAccounting, Guid> _repository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<Account, Guid> _accountRepository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly IRepository<PurchaseInvoice, Guid> _purchaseInvoiceRepository;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly DeferredAccountingService _deferredAccountingService;

    public ProcessDeferredAccountingAppService(
        IRepository<ProcessDeferredAccounting, Guid> repository,
        IRepository<Company, Guid> companyRepository,
        IRepository<Account, Guid> accountRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        IRepository<PurchaseInvoice, Guid> purchaseInvoiceRepository,
        IRepository<JournalEntry, Guid> journalEntryRepository,
        DeferredAccountingService deferredAccountingService)
    {
        _repository = repository;
        _companyRepository = companyRepository;
        _accountRepository = accountRepository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _journalEntryRepository = journalEntryRepository;
        _deferredAccountingService = deferredAccountingService;
    }

    public async Task<PagedResultDto<ProcessDeferredAccountingDto>> GetListAsync(ProcessDeferredAccountingGetListInput input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid)
                .WithData("detail", "From Date cannot be greater than To Date.");
        }

        var queryable = await _repository.GetQueryableAsync();

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            queryable = queryable.Where(x => x.ProcessNumber.Contains(input.Filter));
        }

        if (input.CompanyId.HasValue)
        {
            queryable = queryable.Where(x => x.CompanyId == input.CompanyId.Value);
        }

        if (input.Type.HasValue)
        {
            queryable = queryable.Where(x => x.Type == input.Type.Value);
        }

        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            queryable = queryable.Where(x => x.PostingDate >= fromDate);
        }

        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            queryable = queryable.Where(x => x.PostingDate < toDateExclusive);
        }

        var totalCount = await AsyncExecuter.CountAsync(queryable);
        var sorting = string.IsNullOrWhiteSpace(input.Sorting) ? $"{nameof(ProcessDeferredAccounting.PostingDate)} desc, {nameof(ProcessDeferredAccounting.CreationTime)} desc" : input.Sorting;

        var items = await AsyncExecuter.ToListAsync(queryable
            .OrderBy(sorting)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount));

        var companies = (await _companyRepository.GetListAsync()).ToDictionary(c => c.Id, c => c.Name);
        var accounts = (await _accountRepository.GetListAsync()).ToDictionary(a => a.Id, a => a.AccountName);

        var mapper = new ProcessDeferredAccountingMapper();
        var dtos = items.Select(x =>
        {
            var dto = mapper.Map(x);
            if (companies.TryGetValue(x.CompanyId, out var compName)) dto.CompanyName = compName;
            if (x.AccountId.HasValue && accounts.TryGetValue(x.AccountId.Value, out var accName)) dto.AccountName = accName;
            return dto;
        }).ToList();

        return new PagedResultDto<ProcessDeferredAccountingDto>(totalCount, dtos);
    }

    public async Task<ProcessDeferredAccountingDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var dto = new ProcessDeferredAccountingMapper().Map(entity);

        var company = await _companyRepository.FindAsync(entity.CompanyId);
        if (company != null) dto.CompanyName = company.Name;

        if (entity.AccountId.HasValue)
        {
            var account = await _accountRepository.FindAsync(entity.AccountId.Value);
            if (account != null) dto.AccountName = account.AccountName;
        }

        return dto;
    }

    [Authorize(MyERPPermissions.ProcessDeferredAccountings.Create)]
    public async Task<ProcessDeferredAccountingDto> CreateAsync(CreateProcessDeferredAccountingDto input)
    {
        await ValidateAccountCompanyAsync(input.CompanyId, input.AccountId);
        await ValidateFiscalYearRangeAsync(input.CompanyId, input.StartDate, input.EndDate);

        var processNumber = $"ACC-PDA-{MalaysiaTime.Now:yyyyMMdd}-{GuidGenerator.Create().ToShortCode()}";

        var entity = new ProcessDeferredAccounting(
            GuidGenerator.Create(),
            processNumber,
            input.CompanyId,
            input.Type,
            input.PostingDate,
            input.StartDate,
            input.EndDate,
            input.AccountId,
            CurrentTenant.Id);

        await _repository.InsertAsync(entity, autoSave: true);
        await TryLogDeferredActivityAsync(entity, "Created", "Draft", "Draft",
            $"Process Deferred Accounting '{entity.ProcessNumber}' created ({entity.Type})");
        return await GetAsync(entity.Id);
    }

    [Authorize(MyERPPermissions.ProcessDeferredAccountings.Edit)]
    public async Task<ProcessDeferredAccountingDto> UpdateAsync(Guid id, UpdateProcessDeferredAccountingDto input)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.IsSubmitted)
        {
            throw new BusinessException("MyERP:ProcessDeferredAccounting:CannotEditSubmitted", "Cannot edit a submitted Process Deferred Accounting.");
        }

        await ValidateAccountCompanyAsync(input.CompanyId, input.AccountId);
        await ValidateFiscalYearRangeAsync(input.CompanyId, input.StartDate, input.EndDate);

        entity.CompanyId = input.CompanyId;
        entity.Type = input.Type;
        entity.AccountId = input.AccountId;
        entity.PostingDate = input.PostingDate.Date;
        entity.StartDate = input.StartDate.Date;
        entity.EndDate = input.EndDate.Date;
        entity.ValidateDates();

        await _repository.UpdateAsync(entity, autoSave: true);
        return await GetAsync(entity.Id);
    }

    /// <summary>
    /// Validates that the selected deferred account belongs to the run's company
    /// per ERPNext PR #67736 (<c>ProcessDeferredAccounting.validate_account_company</c>).
    /// </summary>
    private async Task ValidateAccountCompanyAsync(Guid companyId, Guid? accountId)
    {
        if (!accountId.HasValue)
            return;

        var account = await _accountRepository.FindAsync(accountId.Value);
        if (account != null && account.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("accountId", accountId.Value)
                .WithData("companyId", companyId)
                .WithData("detail", $"Account '{account.AccountName}' does not belong to the selected Company.");
        }
        if (account?.IsGroup == true)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                .WithData("accountCode", account.AccountCode)
                .WithData("accountName", account.AccountName);
        }
    }

    /// <summary>
    /// Validates that configured Fiscal Years cover the full <c>[startDate, endDate]</c> period
    /// per ERPNext PR #71261 (<c>ProcessDeferredAccounting.validate_fiscal_year</c>).
    /// </summary>
    private async Task ValidateFiscalYearRangeAsync(Guid companyId, DateTime startDate, DateTime endDate)
    {
        if (endDate.Date < startDate.Date)
            return;

        var fyRepo = LazyServiceProvider?.LazyGetService<IRepository<FiscalYear, Guid>>();
        if (fyRepo == null)
            return;

        var query = await fyRepo.GetQueryableAsync();
        var companyYears = query?
            .Where(fy => fy.CompanyId == companyId)
            .ToList();

        if (companyYears == null || companyYears.Count == 0)
            return;

        DeferredAccountingService.ValidateFiscalYearCoverage(companyYears, companyId, startDate, endDate);
    }

    [Authorize(MyERPPermissions.ProcessDeferredAccountings.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.IsSubmitted)
        {
            throw new BusinessException("MyERP:ProcessDeferredAccounting:CannotDeleteSubmitted", "Cannot delete a submitted Process Deferred Accounting.");
        }

        await _repository.DeleteAsync(entity);
    }

    [Authorize(MyERPPermissions.ProcessDeferredAccountings.Submit)]
    public async Task<ProcessDeferredAccountingDto> SubmitAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.IsSubmitted)
        {
            throw new BusinessException("MyERP:ProcessDeferredAccounting:AlreadySubmitted", "Process Deferred Accounting is already submitted.");
        }

        await ValidateFiscalYearRangeAsync(entity.CompanyId, entity.StartDate, entity.EndDate);

        int processed = 0;
        if (entity.Type == DeferredAccountingType.Income)
        {
            processed = await _deferredAccountingService.ProcessDeferredRevenueAsync(
                entity.CompanyId, entity.EndDate, CurrentTenant.Id, entity.AccountId, entity.StartDate, entity.Id);
        }
        else
        {
            processed = await _deferredAccountingService.ProcessDeferredExpenseAsync(
                entity.CompanyId, entity.EndDate, CurrentTenant.Id, entity.AccountId, entity.StartDate, entity.Id);
        }

        entity.Submit(processed);
        await _repository.UpdateAsync(entity, autoSave: true);
        await TryLogDeferredActivityAsync(entity, "Submitted", "Draft", "Submitted",
            $"Process Deferred Accounting '{entity.ProcessNumber}' submitted ({processed} entries processed)");
        return await GetAsync(entity.Id);
    }

    [Authorize(MyERPPermissions.ProcessDeferredAccountings.Cancel)]
    public async Task<ProcessDeferredAccountingDto> CancelAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        await ValidateFiscalYearRangeAsync(entity.CompanyId, entity.StartDate, entity.EndDate);
        if (entity.EntriesProcessed > 0)
        {
            var orchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
            if (orchestrator != null)
            {
                await orchestrator.ValidatePostingPeriodAsync(entity.CompanyId, entity.EndDate, "ProcessDeferredAccounting");
            }
        }
        entity.Cancel();

        // Per ERPNext ProcessDeferredAccounting.on_cancel: take back what this run booked.
        await _deferredAccountingService.ReverseProcessAsync(entity.Id, entity.Type == DeferredAccountingType.Income);

        await _repository.UpdateAsync(entity, autoSave: true);
        await TryLogDeferredActivityAsync(entity, "Cancelled", "Submitted", "Cancelled",
            $"Process Deferred Accounting '{entity.ProcessNumber}' cancelled and entries reversed");
        return await GetAsync(entity.Id);
    }

    private async Task TryLogDeferredActivityAsync(
        ProcessDeferredAccounting entity,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "ProcessDeferredAccounting", entity.Id,
            action, entity.CompanyId,
            entity.ProcessNumber, fromStatus, toStatus, CurrentUser.Id,
            description, CurrentTenant.Id));
    }

    /// <summary>
    /// Previews deferred revenue or expense recognitions for a given period without posting JEs (Gotcha #5995).
    /// </summary>
    [Authorize(MyERPPermissions.ProcessDeferredAccountings.Default)]
    public async Task<DeferredAccountingPreviewDto> PreviewDeferredAccountingAsync(PreviewDeferredAccountingInput input)
    {
        if (input.StartDate > input.EndDate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange)
                .WithData("detail", "StartDate cannot be after EndDate.");
        }

        var result = new DeferredAccountingPreviewDto
        {
            CompanyId = input.CompanyId,
            Type = input.Type,
            StartDate = input.StartDate,
            EndDate = input.EndDate
        };

        // Same plan the submit books from, so the preview cannot drift from what gets posted.
        var plan = input.Type == DeferredAccountingType.Income
            ? await _deferredAccountingService.PlanDeferredRevenueAsync(input.CompanyId, input.EndDate, input.AccountId, input.StartDate)
            : await _deferredAccountingService.PlanDeferredExpenseAsync(input.CompanyId, input.EndDate, input.AccountId, input.StartDate);

        result.Items = plan
            .Select(entry => new DeferredAccountingPreviewItemDto
            {
                InvoiceId = entry.InvoiceId,
                InvoiceNumber = entry.InvoiceNumber,
                ItemId = entry.ItemId,
                ItemDescription = entry.Description,
                ServiceStartDate = entry.ServiceStartDate,
                ServiceEndDate = entry.ServiceEndDate,
                TotalAmount = entry.TotalAmount,
                AmountToRecognize = entry.BaseAmount,
                DeferredAccountId = entry.DeferredAccountId,
                PostingDate = entry.PostingDate
            })
            .ToList();
        result.TotalInvoicesCount = plan.Select(entry => entry.InvoiceId).Distinct().Count();
        result.TotalAmountToRecognize = result.Items.Sum(i => i.AmountToRecognize);

        return result;
    }

    /// <summary>
    /// Retrieves summary metrics for a Process Deferred Accounting document (Gotcha #5995).
    /// </summary>
    [Authorize(MyERPPermissions.ProcessDeferredAccountings.Default)]
    public async Task<ProcessDeferredAccountingSummaryDto> GetSummaryAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return new ProcessDeferredAccountingSummaryDto
        {
            Id = entity.Id,
            ProcessNumber = entity.ProcessNumber,
            IsSubmitted = entity.IsSubmitted,
            IsCancelled = entity.IsCancelled,
            EntriesProcessed = entity.EntriesProcessed
        };
    }
}
