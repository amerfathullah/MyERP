using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

/// <summary>
/// Budget Variance Report — compares budgeted amounts vs actual GL postings per account.
/// ERPNext equivalent: accounts/report/budget_variance_report/budget_variance_report.py
/// 
/// Shows per account:
/// - Budget amount (from submitted Budget documents)
/// - Actual amount (from posted GL entries in the period)
/// - Variance = Budget - Actual (positive = under budget, negative = over budget)
/// - Variance % = (Variance / Budget) × 100
/// </summary>
[Authorize(MyERPPermissions.Accounts.Default)]
public class BudgetVarianceReportAppService : ApplicationService, IBudgetVarianceReportAppService
{
    private readonly IRepository<Budget, Guid> _budgetRepository;
    private readonly IRepository<Account, Guid> _accountRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly AccountBalanceService _balanceService;

    public BudgetVarianceReportAppService(
        IRepository<Budget, Guid> budgetRepository,
        IRepository<Account, Guid> accountRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        AccountBalanceService balanceService)
    {
        _budgetRepository = budgetRepository;
        _accountRepository = accountRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _balanceService = balanceService;
    }

    public async Task<BudgetVarianceReportDto> GetReportAsync(BudgetVarianceRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        // Get submitted budgets for the fiscal year
        var budgets = await _budgetRepository.GetListAsync(b =>
            b.CompanyId == input.CompanyId &&
            b.FiscalYearId == input.FiscalYearId &&
            b.Status == DocumentStatus.Submitted);

        // Filter budgets by dimension if specified
        var targetBudgetAgainst = input.BudgetAgainst;
        var targetBudgetAgainstId = input.BudgetAgainstId;

        if (!targetBudgetAgainstId.HasValue && input.CostCenterId.HasValue)
        {
            targetBudgetAgainst = string.IsNullOrWhiteSpace(targetBudgetAgainst) ? "Cost Center" : targetBudgetAgainst;
            targetBudgetAgainstId = input.CostCenterId;
        }
        else if (!targetBudgetAgainstId.HasValue && input.ProjectId.HasValue)
        {
            targetBudgetAgainst = string.IsNullOrWhiteSpace(targetBudgetAgainst) ? "Project" : targetBudgetAgainst;
            targetBudgetAgainstId = input.ProjectId;
        }

        if (!string.IsNullOrWhiteSpace(targetBudgetAgainst))
        {
            budgets = budgets.Where(b => string.Equals(b.BudgetAgainst, targetBudgetAgainst, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (targetBudgetAgainstId.HasValue)
        {
            budgets = budgets.Where(b => b.BudgetAgainstId == targetBudgetAgainstId.Value).ToList();
        }

        if (!budgets.Any())
            return new BudgetVarianceReportDto { CompanyId = input.CompanyId, Rows = new() };

        // Get fiscal year dates for period balance query
        var fiscalYear = await _fiscalYearRepository.GetAsync(input.FiscalYearId);

        // Use input date range or full FY
        var fromDate = input.FromDate ?? fiscalYear.StartDate;
        var toDate = input.ToDate ?? fiscalYear.EndDate;
        if (fromDate.Date > toDate.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        // Build budget map: accountId → total budget amount
        var budgetMap = new Dictionary<Guid, decimal>();
        foreach (var budget in budgets)
        {
            foreach (var account in budget.Accounts)
            {
                if (!budgetMap.ContainsKey(account.AccountId))
                    budgetMap[account.AccountId] = 0;
                budgetMap[account.AccountId] += account.BudgetAmount;
            }
        }

        // Get account details
        var accountIds = budgetMap.Keys.ToList();
        var accounts = await _accountRepository.GetListAsync(a => accountIds.Contains(a.Id));
        var accountLookup = accounts.ToDictionary(a => a.Id);

        // Cost center filter for GL query
        var costCenterFilter = input.CostCenterId ??
            (string.Equals(targetBudgetAgainst, "Cost Center", StringComparison.OrdinalIgnoreCase) ? targetBudgetAgainstId : null);

        // Get actual GL totals for the period per account
        var rows = new List<BudgetVarianceRowDto>();
        foreach (var (accountId, budgetAmount) in budgetMap.OrderBy(kvp => accountLookup.GetValueOrDefault(kvp.Key)?.AccountCode))
        {
            if (!accountLookup.TryGetValue(accountId, out var account))
                continue;

            // ERPNext PR #60001: exclude Period Closing Vouchers from actuals and respect finance book filter
            var actualBalance = await _balanceService.GetPeriodBalanceAsync(
                input.CompanyId,
                accountId,
                fromDate,
                toDate,
                costCenterId: costCenterFilter,
                financeBook: input.FinanceBook,
                excludePeriodClosing: true);

            // For expense accounts: actual = debit - credit (expenses are debit-normal)
            // For revenue accounts: actual = credit - debit (revenue is credit-normal)
            decimal actual = account.AccountType == AccountType.Expense
                ? actualBalance.Debit - actualBalance.Credit
                : actualBalance.Credit - actualBalance.Debit;

            var variance = budgetAmount - actual;
            var variancePercent = budgetAmount != 0
                ? Math.Round((variance / budgetAmount) * 100, 2)
                : 0;

            rows.Add(new BudgetVarianceRowDto
            {
                AccountId = accountId,
                AccountCode = account.AccountCode,
                AccountName = account.AccountName,
                AccountType = account.AccountType.ToString(),
                BudgetAmount = budgetAmount,
                ActualAmount = actual,
                Variance = variance,
                VariancePercent = variancePercent,
                IsOverBudget = variance < 0
            });
        }

        return new BudgetVarianceReportDto
        {
            CompanyId = input.CompanyId,
            FiscalYearId = input.FiscalYearId,
            FromDate = fromDate,
            ToDate = toDate,
            Rows = rows,
            TotalBudget = rows.Sum(r => r.BudgetAmount),
            TotalActual = rows.Sum(r => r.ActualAmount),
            TotalVariance = rows.Sum(r => r.Variance),
            OverBudgetCount = rows.Count(r => r.IsOverBudget)
        };
    }
}

