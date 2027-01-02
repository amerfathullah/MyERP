using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Dtos;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.Budgets.Default)]
public class BudgetAppService : ApplicationService, IBudgetAppService
{
    private readonly IRepository<Budget, Guid> _repository;

    public BudgetAppService(IRepository<Budget, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<PagedResultDto<BudgetDto>> GetListAsync(GetBudgetListDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(b => b.CompanyId == input.CompanyId.Value);
        if (input.FiscalYearId.HasValue)
            query = query.Where(b => b.FiscalYearId == input.FiscalYearId.Value);
        if (!string.IsNullOrWhiteSpace(input.Status))
        {
            if (Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
                query = query.Where(b => b.Status == status);
        }
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(b => (b.BudgetAgainstName ?? "").Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderByDescending(b => b.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<BudgetDto>(totalCount, items.Select(x => ObjectMapper.Map<Budget, BudgetDto>(x)).ToList());
    }

    public async Task<BudgetDto> GetAsync(Guid id)
    {
        var budget = (await _repository.WithDetailsAsync()).First(b => b.Id == id);
        return ObjectMapper.Map<Budget, BudgetDto>(budget);
    }

    [Authorize(MyERPPermissions.Budgets.Create)]
    public async Task<BudgetDto> CreateAsync(CreateBudgetDto input)
    {
        if (input.Accounts.Length > 0)
        {
            var accountRepo = LazyServiceProvider?.LazyGetService<IRepository<Account, Guid>>();
            if (accountRepo != null)
            {
                foreach (var accountId in input.Accounts.Select(a => a.AccountId).Distinct())
                {
                    var account = await accountRepo.FindAsync(accountId)
                        ?? (await accountRepo.GetQueryableAsync()).FirstOrDefault(a => a.Id == accountId);
                    if (account == null) continue;

                    if (input.CompanyId != Guid.Empty && account.CompanyId != Guid.Empty && account.CompanyId != input.CompanyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("accountCompany", account.CompanyId)
                            .WithData("budgetCompany", input.CompanyId);
                    }
                    if (account.IsGroup)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                            .WithData("accountCode", account.AccountCode)
                            .WithData("accountName", account.AccountName);
                    }
                }
            }
        }

        var budget = new Budget(GuidGenerator.Create(), input.CompanyId, input.FiscalYearId,
            input.BudgetAgainst, input.BudgetAgainstId, CurrentTenant.Id)
        {
            BudgetAgainstName = input.BudgetAgainstName,
            MonthlyDistributionId = input.MonthlyDistributionId,
            ActionIfAnnualBudgetExceeded = input.ActionIfAnnualBudgetExceeded,
            ActionIfAccumulatedMonthlyBudgetExceeded = input.ActionIfAccumulatedMonthlyBudgetExceeded,
            ActionIfAnnualBudgetExceededOnPo = input.ActionIfAnnualBudgetExceededOnPo,
            ActionIfAccumulatedMonthlyBudgetExceededOnPo = input.ActionIfAccumulatedMonthlyBudgetExceededOnPo,
            ActionIfAnnualBudgetExceededOnMr = input.ActionIfAnnualBudgetExceededOnMr,
            ActionIfAccumulatedMonthlyBudgetExceededOnMr = input.ActionIfAccumulatedMonthlyBudgetExceededOnMr,
            ApplicableOnCumulativeExpense = input.ApplicableOnCumulativeExpense,
            ActionIfAnnualExceededOnCumulativeExpense = input.ActionIfAnnualExceededOnCumulativeExpense,
            ActionIfAccumulatedMonthlyExceededOnCumulativeExpense = input.ActionIfAccumulatedMonthlyExceededOnCumulativeExpense,
        };

        foreach (var acc in input.Accounts)
            budget.AddAccount(acc.AccountId, acc.BudgetAmount, acc.AccountName);

        await _repository.InsertAsync(budget);
        return ObjectMapper.Map<Budget, BudgetDto>(budget);
    }

    [Authorize(MyERPPermissions.Budgets.Submit)]
    public async Task<BudgetDto> SubmitAsync(Guid id)
    {
        var budget = (await _repository.WithDetailsAsync()).First(b => b.Id == id);
        await ValidateBudgetSubmitAsync(budget);
        budget.Submit();
        await _repository.UpdateAsync(budget);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Budget", budget.Id, "Submitted",
            budget.CompanyId, budget.BudgetAgainstName ?? budget.Id.ToString(), "Draft", "Submitted",
            CurrentUser.Id, tenantId: budget.TenantId));

        return ObjectMapper.Map<Budget, BudgetDto>(budget);
    }

    private async Task ValidateBudgetSubmitAsync(Budget budget)
    {
        var fyRepo = LazyServiceProvider?.LazyGetService<IRepository<FiscalYear, Guid>>();
        if (fyRepo != null)
        {
            var fy = await fyRepo.FindAsync(budget.FiscalYearId);
            if (fy != null && fy.IsClosed)
            {
                throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                    .WithData("fiscalYear", fy.Name);
            }
        }

        // Per ERPNext budget.py (validate_duplicate): block submitting a duplicate active Budget
        // for the same Company, Fiscal Year, and BudgetAgainst dimension with overlapping accounts.
        var existingQuery = await _repository.WithDetailsAsync();
        var activeSiblings = existingQuery
            .Where(b => b.Id != budget.Id
                && b.CompanyId == budget.CompanyId
                && b.FiscalYearId == budget.FiscalYearId
                && b.Status == DocumentStatus.Submitted
                && b.BudgetAgainst == budget.BudgetAgainst
                && b.BudgetAgainstId == budget.BudgetAgainstId)
            .ToList();

        if (activeSiblings.Count > 0)
        {
            var targetAccountIds = budget.Accounts.Select(a => a.AccountId).ToHashSet();
            var overlapping = activeSiblings.FirstOrDefault(s =>
                targetAccountIds.Count == 0
                || s.Accounts.Count == 0
                || s.Accounts.Any(a => targetAccountIds.Contains(a.AccountId)));
            if (overlapping != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Another active Budget ({overlapping.Id}) already exists for {budget.BudgetAgainst} '{budget.BudgetAgainstName ?? budget.BudgetAgainstId.ToString()}' in the same Fiscal Year with overlapping accounts.");
            }
        }
    }

    [Authorize(MyERPPermissions.Budgets.Cancel)]
    public async Task<BudgetDto> CancelAsync(Guid id)
    {
        var budget = await _repository.GetAsync(id);
        budget.Cancel();
        await _repository.UpdateAsync(budget);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Budget", budget.Id, "Cancelled",
            budget.CompanyId, budget.BudgetAgainstName ?? budget.Id.ToString(), "Submitted", "Cancelled",
            CurrentUser.Id, tenantId: budget.TenantId));

        return ObjectMapper.Map<Budget, BudgetDto>(budget);
    }
}

