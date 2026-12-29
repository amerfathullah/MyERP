using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Settings;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.MultiTenancy;

namespace MyERP.BackgroundWorkers;

/// <summary>A job <see cref="NightlyProcessingWorker"/> queues for each company whose switch is on.</summary>
/// <param name="SettingName">The switch. Off unless <see cref="MyERPSettings.NightlyJobs"/> lists it as on.</param>
/// <param name="RunsForTenants">Whether companies that belong to a tenant get it as well as host companies.</param>
public sealed record NightlyJob(
    string SettingName,
    Type ArgsType,
    bool RunsForTenants,
    Func<Company, DateTime, bool> IsDue,
    Func<IBackgroundJobManager, Company, DateTime, Task> EnqueueAsync);

/// <summary>
/// Every nightly job, in the order they are queued. Before moving one to <c>HostAndTenants</c> or switching it on,
/// check what its first run does to old data, and that ExecuteAsync has a unit of work: the job server supplies
/// none, and without one its queries throw.
/// </summary>
public static class NightlyJobCatalog
{
    public static readonly IReadOnlyList<NightlyJob> All =
    [
        HostOnly<Inventory.BackgroundJobs.AutoReorderJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostAndTenants<Assets.BackgroundJobs.DepreciationSchedulerArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Sales.BackgroundJobs.SubscriptionBillingJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Sales.BackgroundJobs.AutoDunningJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Accounting.BackgroundJobs.DeferredRevenueJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Sales.BackgroundJobs.QuotationExpiryJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        // Covers sales and purchase invoices. Do not also queue RecurringPurchaseInvoiceJob: it would duplicate them.
        HostOnly<Core.BackgroundJobs.RecurringInvoiceJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Core.BackgroundJobs.RecurringJournalEntryJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Core.BackgroundJobs.RecurringSalesOrderJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Core.BackgroundJobs.RecurringPurchaseOrderJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostAndTenants<Accounting.BackgroundJobs.LedgerHealthCheckJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostAndTenants<Accounting.BackgroundJobs.ExchangeRateAutoFetchJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, MaxStaleDays = 1 }),
        // After the rate refresh above
        HostOnly<Accounting.BackgroundJobs.ExchangeRateRevaluationJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, PostingDate = day },
            isDue: Accounting.BackgroundJobs.ExchangeRateRevaluationJob.IsDue),
        HostOnly<Accounting.BackgroundJobs.InvoiceStatusUpdateJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostOnly<Accounting.BackgroundJobs.PaymentReminderJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day, ReminderCooldownDays = 7 }),
        HostOnly<Manufacturing.BackgroundJobs.BomCostAutoUpdateJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostOnly<Manufacturing.BackgroundJobs.WorkOrderOverdueNotificationJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Purchasing.BackgroundJobs.PurchaseOrderOverdueAlertJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Inventory.BackgroundJobs.BatchExpiryAlertJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day, AlertDaysAhead = 30 }),
        HostOnly<Inventory.BackgroundJobs.SafetyStockAlertJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostOnly<Accounting.BackgroundJobs.UpcomingPaymentDueAlertJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        // InactiveDays stays unset so the job uses MyERPSettings.CRM.CloseOpportunityAfterDays
        HostOnly<CRM.BackgroundJobs.OpportunityAutoCloseJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<CRM.BackgroundJobs.AppointmentExpiryJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = DateTime.UtcNow }),
        HostOnly<CRM.BackgroundJobs.ContractStatusUpdateJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        // InactiveDays stays unset so the job uses SupportSettings.CloseIssueAfterDays
        HostOnly<Support.BackgroundJobs.IssueAutoCloseJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Purchasing.BackgroundJobs.SupplierQuotationExpiryJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Projects.BackgroundJobs.TaskOverdueJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostAndTenants<Accounting.BackgroundJobs.FiscalYearAutoCreationJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostAndTenants<Inventory.BackgroundJobs.SerialMaintenanceStatusJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Inventory.BackgroundJobs.QualityReviewJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostAndTenants<Accounting.BackgroundJobs.BankTransactionAutoMatchJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostAndTenants<Sales.BackgroundJobs.MonthlySalesCacheJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostAndTenants<Projects.BackgroundJobs.ProjectStatusCollectionJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<CRM.BackgroundJobs.CrmEventReopenJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Projects.BackgroundJobs.ProjectStatusEmailJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Sales.BackgroundJobs.UnbilledOrdersNotificationJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<HumanResources.BackgroundJobs.LeaveAutoAllocationJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<CRM.BackgroundJobs.LeadFollowupJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day, InactivityThresholdDays = 7 }),
        // Resets the reimbursed amount to zero, so the claim can be paid again, when it finds no linked payment. That is
        // every claim paid before payments were linked, and a tenant's older ones, whose payments were saved without a tenant.
        HostOnly<HumanResources.BackgroundJobs.ExpenseClaimPaymentStatusJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<HumanResources.BackgroundJobs.ShiftAssignmentExpiryJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<EInvoice.BackgroundJobs.LhdnConsolidationReminderJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostAndTenants<EInvoice.BackgroundJobs.LhdnPendingStatusSyncJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostOnly<Sales.BackgroundJobs.PromotionalExpiryJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Inventory.BackgroundJobs.StockReservationAutoCancelJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostOnly<Sales.BackgroundJobs.DunningStatusSyncJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostOnly<Inventory.BackgroundJobs.StockValuationCorrectionJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        // Weekly, with a switch of its own that existed before the others (ERPNext PR #63403)
        HostOnly<Inventory.BackgroundJobs.StockLedgerAuditJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day },
            isDue: (_, day) => day.DayOfWeek == DayOfWeek.Sunday,
            settingName: MyERPSettings.Stock.AutoRepostIncorrectValuationEntries),
        HostOnly<Inventory.BackgroundJobs.StockClosingJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Inventory.BackgroundJobs.QualityInspectionReminderJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Inventory.BackgroundJobs.DeliveryTripNotificationJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Support.BackgroundJobs.SupportSlaBreachJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostOnly<Manufacturing.BackgroundJobs.WorkOrderOperationSyncJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostOnly<Accounting.BackgroundJobs.PaymentOrderNotificationJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<HumanResources.BackgroundJobs.PayrollStatutoryRemittanceReminderJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostAndTenants<HumanResources.BackgroundJobs.EmployeeLoanDeductionJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Sales.BackgroundJobs.CustomerCreditLimitSyncJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId }),
        HostOnly<Sales.BackgroundJobs.BlanketOrderExpiryJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Projects.BackgroundJobs.TimesheetBillingStatusJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Maintenance.BackgroundJobs.AssetMaintenanceAutoLogJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<CRM.BackgroundJobs.ContractExpiryJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Maintenance.BackgroundJobs.MaintenanceScheduleReminderJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
        HostOnly<Purchasing.BackgroundJobs.SupplierScorecardEvaluationJobArgs>((c, day) => new() { CompanyId = c.Id, TenantId = c.TenantId, AsOfDate = day }),
    ];

    private static NightlyJob HostOnly<TArgs>(
        Func<Company, DateTime, TArgs> createArgs,
        Func<Company, DateTime, bool>? isDue = null,
        string? settingName = null)
        => Create(createArgs, false, isDue, settingName);

    /// <remarks>The job server only runs a job in its tenant when the args implement <see cref="IMultiTenant"/>.</remarks>
    private static NightlyJob HostAndTenants<TArgs>(Func<Company, DateTime, TArgs> createArgs)
        where TArgs : IMultiTenant
        => Create(createArgs, true, null, null);

    private static NightlyJob Create<TArgs>(
        Func<Company, DateTime, TArgs> createArgs,
        bool runsForTenants,
        Func<Company, DateTime, bool>? isDue,
        string? settingName)
        => new(
            settingName ?? MyERPSettings.NightlyJobs.Prefix + JobName(typeof(TArgs)),
            typeof(TArgs),
            runsForTenants,
            isDue ?? ((_, _) => true),
            (jobManager, company, day) => jobManager.EnqueueAsync(createArgs(company, day)));

    /// <summary>AutoReorderJobArgs and DepreciationSchedulerArgs become AutoReorder and DepreciationScheduler.</summary>
    private static string JobName(Type argsType)
    {
        var name = argsType.Name[..^"Args".Length];
        return name.EndsWith("Job", StringComparison.Ordinal) ? name[..^"Job".Length] : name;
    }
}
