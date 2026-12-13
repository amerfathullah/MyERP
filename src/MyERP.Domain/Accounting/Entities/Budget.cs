using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// Budget — tracks expense budget limits per account for a fiscal year.
/// Enforcement at 3 levels: MR → PO → Actual Expense (GL).
/// Maps to ERPNext accounts/doctype/budget.
/// </summary>
public class Budget : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }
    public Guid FiscalYearId { get; set; }

    /// <summary>Budget dimension: cost_center, project, or accounting dimension.</summary>
    public string BudgetAgainst { get; set; } = null!;

    /// <summary>ID of the cost center, project, or dimension entity.</summary>
    public Guid BudgetAgainstId { get; set; }

    /// <summary>Display name of the budget target (e.g., "Marketing" cost center).</summary>
    public string? BudgetAgainstName { get; set; }

    /// <summary>Monthly distribution for seasonal / accumulated monthly budget enforcement.</summary>
    public Guid? MonthlyDistributionId { get; set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    // Level 3: Actual expense (booking) — always enabled
    public BudgetAction ActionIfAnnualBudgetExceeded { get; set; } = BudgetAction.Stop;
    public BudgetAction ActionIfAccumulatedMonthlyBudgetExceeded { get; set; } = BudgetAction.Warn;

    // Level 2: Purchase Order
    public BudgetAction ActionIfAnnualBudgetExceededOnPo { get; set; } = BudgetAction.Ignore;
    public BudgetAction ActionIfAccumulatedMonthlyBudgetExceededOnPo { get; set; } = BudgetAction.Ignore;

    // Level 1: Material Request (requires Level 2 + 3)
    public BudgetAction ActionIfAnnualBudgetExceededOnMr { get; set; } = BudgetAction.Ignore;
    public BudgetAction ActionIfAccumulatedMonthlyBudgetExceededOnMr { get; set; } = BudgetAction.Ignore;

    // Cumulative Expense Control (Purchase Order + Material Request + Actual Expense)
    // Per ERPNext commits 45368f983b / 3eb07fba2a
    public bool ApplicableOnCumulativeExpense { get; set; }
    public BudgetAction ActionIfAnnualExceededOnCumulativeExpense { get; set; } = BudgetAction.Ignore;
    public BudgetAction ActionIfAccumulatedMonthlyExceededOnCumulativeExpense { get; set; } = BudgetAction.Ignore;

    private readonly List<BudgetAccount> _accounts = new();
    public IReadOnlyList<BudgetAccount> Accounts => _accounts.AsReadOnly();

    protected Budget() { }

    public Budget(Guid id, Guid companyId, Guid fiscalYearId,
        string budgetAgainst, Guid budgetAgainstId, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        FiscalYearId = Check.NotDefaultOrNull<Guid>(fiscalYearId, nameof(fiscalYearId));
        BudgetAgainst = budgetAgainst;
        BudgetAgainstId = budgetAgainstId;
        TenantId = tenantId;
    }

    public void AddAccount(Guid accountId, decimal budgetAmount, string? accountName = null)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (budgetAmount <= 0)
            throw new ArgumentException("Budget amount must be positive.", nameof(budgetAmount));

        _accounts.Add(new BudgetAccount(Guid.NewGuid(), Id, accountId, budgetAmount, accountName));
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!_accounts.Any())
            throw new BusinessException(MyERPDomainErrorCodes.BudgetHasNoAccounts);

        ValidateEnforcementHierarchy();
        Status = DocumentStatus.Submitted;
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>
    /// Level 1 requires Level 2+3 enabled. Level 2 requires Level 3 enabled.
    /// </summary>
    private void ValidateEnforcementHierarchy()
    {
        bool level1Active = ActionIfAnnualBudgetExceededOnMr != BudgetAction.Ignore
                         || ActionIfAccumulatedMonthlyBudgetExceededOnMr != BudgetAction.Ignore;
        bool level2Active = ActionIfAnnualBudgetExceededOnPo != BudgetAction.Ignore
                         || ActionIfAccumulatedMonthlyBudgetExceededOnPo != BudgetAction.Ignore;
        bool level3Active = ActionIfAnnualBudgetExceeded != BudgetAction.Ignore
                         || ActionIfAccumulatedMonthlyBudgetExceeded != BudgetAction.Ignore;

        if (level1Active && !level2Active)
            throw new BusinessException(MyERPDomainErrorCodes.BudgetLevel1RequiresLevel2);
        if (level2Active && !level3Active)
            throw new BusinessException(MyERPDomainErrorCodes.BudgetLevel2RequiresLevel3);
    }

    /// <summary>
    /// Returns true when at least one enabled budget category has a <see cref="BudgetAction.Stop"/> action
    /// per ERPNext PR #67390 (<c>budget.py: has_stop_action / CATEGORY_ACTION_FIELDS</c>).
    /// Hidden Stop actions on disabled categories are ignored so they do not acquire unnecessary row locks.
    /// </summary>
    public static bool HasApplicableStopAction(
        bool applicableOnMr,
        BudgetAction mrAnnualAction,
        BudgetAction mrMonthlyAction,
        bool applicableOnPo,
        BudgetAction poAnnualAction,
        BudgetAction poMonthlyAction,
        bool applicableOnActual,
        BudgetAction actualAnnualAction,
        BudgetAction actualMonthlyAction,
        bool applicableOnCumulative = false,
        BudgetAction cumulativeAnnualAction = BudgetAction.Ignore,
        BudgetAction cumulativeMonthlyAction = BudgetAction.Ignore)
    {
        return (applicableOnMr && (mrAnnualAction == BudgetAction.Stop || mrMonthlyAction == BudgetAction.Stop))
            || (applicableOnPo && (poAnnualAction == BudgetAction.Stop || poMonthlyAction == BudgetAction.Stop))
            || (applicableOnActual && (actualAnnualAction == BudgetAction.Stop || actualMonthlyAction == BudgetAction.Stop))
            || (applicableOnCumulative && (cumulativeAnnualAction == BudgetAction.Stop || cumulativeMonthlyAction == BudgetAction.Stop));
    }

    /// <summary>
    /// Verifies optimistic <c>CommitmentVersion</c> snapshots against row-locked versions during
    /// concurrent budget validation per ERPNext PR #67390 (<c>budget.py: claim_budgets</c>).
    /// Throws if any budget row's commitment version changed between snapshot read and row lock,
    /// and otherwise returns the incremented versions to persist.
    /// </summary>
    public static IReadOnlyDictionary<Guid, int> ValidateAndBumpCommitmentVersions(
        IReadOnlyDictionary<Guid, int> snapshotVersions,
        IReadOnlyDictionary<Guid, int> lockedVersions)
    {
        if (snapshotVersions == null || snapshotVersions.Count == 0)
            return new Dictionary<Guid, int>();

        var changed = new List<Guid>();
        foreach (var (budgetId, snapshotVersion) in snapshotVersions)
        {
            if (!lockedVersions.TryGetValue(budgetId, out var lockedVersion) || lockedVersion != snapshotVersion)
            {
                changed.Add(budgetId);
            }
        }

        if (changed.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("budgetIds", string.Join(", ", changed))
                .WithData("detail",
                    $"Another transaction changed the committed amount of Budget {string.Join(", ", changed)}. Please try again.");
        }

        return lockedVersions.ToDictionary(kv => kv.Key, kv => kv.Value + 1);
    }
}
