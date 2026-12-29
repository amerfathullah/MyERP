using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MyERP.Accounting;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.BackgroundWorkers;
using MyERP.Core.BackgroundJobs;
using MyERP.Core.Entities;
using MyERP.EInvoice.BackgroundJobs;
using MyERP.HumanResources;
using MyERP.HumanResources.BackgroundJobs;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.BackgroundJobs;
using MyERP.Projects;
using MyERP.Projects.BackgroundJobs;
using MyERP.Projects.Entities;
using MyERP.Sales.BackgroundJobs;
using MyERP.Settings;
using NSubstitute;
using Shouldly;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Modularity;
using Volo.Abp.MultiTenancy;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;
using Volo.Abp.TenantManagement;
using Xunit;

namespace MyERP.Core;

public abstract class NightlyProcessingWorkerTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly Type[] TenantJobs =
    [
        typeof(LedgerHealthCheckJobArgs),
        typeof(ExchangeRateAutoFetchJobArgs),
        typeof(FiscalYearAutoCreationJobArgs),
        typeof(SerialMaintenanceStatusJobArgs),
        typeof(BankTransactionAutoMatchJobArgs),
        typeof(MonthlySalesCacheJobArgs),
        typeof(ProjectStatusCollectionJobArgs),
        typeof(LhdnPendingStatusSyncJobArgs),
        typeof(EmployeeLoanDeductionJobArgs),
    ];

    private static readonly Type[] HostJobs =
    [
        .. TenantJobs,
        typeof(RecurringInvoiceJobArgs),
        typeof(RecurringJournalEntryJobArgs),
        typeof(RecurringSalesOrderJobArgs),
        typeof(RecurringPurchaseOrderJobArgs),
        typeof(LhdnConsolidationReminderJobArgs),
        typeof(WorkOrderOperationSyncJobArgs),
    ];

    private static readonly DateTime Today = DateTime.UtcNow.Date;

    private readonly IBackgroundJobManager _jobManager = Substitute.For<IBackgroundJobManager>();
    private readonly ICurrencyExchangeProvider _rates = Substitute.For<ICurrencyExchangeProvider>();

    protected override void AfterAddApplication(IServiceCollection services)
    {
        services.RemoveAll<IBackgroundJobManager>().AddSingleton(_jobManager);
        services.RemoveAll<ICurrencyExchangeProvider>().AddSingleton(_rates);
        services.RemoveAll<IEmailSender>().AddSingleton(Substitute.For<IEmailSender>());
        _rates.FetchRateAsync("USD", "MYR", Arg.Any<DateTime>()).Returns(4.2m);
    }

    [Fact]
    public async Task EachCompanyGetsOnlyTheJobsThatAreOn()
    {
        var host = await CreateCompanyAsync(null);
        var tenant = await CreateCompanyAsync(await CreateTenantAsync());
        var inactive = await CreateCompanyAsync(null, isActive: false);

        var queued = await RunWorkerAsync();

        TypesFor(queued, host).ShouldBe(HostJobs, ignoreOrder: true);
        TypesFor(queued, tenant).ShouldBe(TenantJobs, ignoreOrder: true);
        TypesFor(queued, inactive).ShouldBeEmpty();
        For(queued, tenant).ShouldAllBe(a => ((IMultiTenant)a).TenantId == tenant.TenantId);
    }

    [Fact]
    public async Task ASwitchCanBeTurnedOffForOneTenantOnly()
    {
        var host = await CreateCompanyAsync(null);
        var quiet = await CreateCompanyAsync(await CreateTenantAsync());
        var other = await CreateCompanyAsync(await CreateTenantAsync());

        // Through the settings API, which saves other settings for every tenant at once
        using (GetRequiredService<ICurrentTenant>().Change(quiet.TenantId))
            await GetRequiredService<IErpSettingsAppService>().SetAsync(Switch("FiscalYearAutoCreation"), "false");
        var queued = await RunWorkerAsync();

        TypesFor(queued, quiet).ShouldNotContain(typeof(FiscalYearAutoCreationJobArgs));
        TypesFor(queued, quiet).Length.ShouldBe(TenantJobs.Length - 1);
        TypesFor(queued, host).ShouldContain(typeof(FiscalYearAutoCreationJobArgs));
        TypesFor(queued, other).ShouldContain(typeof(FiscalYearAutoCreationJobArgs));
    }

    [Fact]
    public async Task AJobThatIsNotReadyForTenantsStaysAwayFromThemEvenWhenSwitchedOn()
    {
        var host = await CreateCompanyAsync(null);
        var tenant = await CreateCompanyAsync(await CreateTenantAsync());
        var settings = GetRequiredService<ISettingManager>();
        await settings.SetGlobalAsync(Switch("QuotationExpiry"), "true");
        await settings.SetForTenantAsync(tenant.TenantId!.Value, Switch("AutoReorder"), "true");

        var queued = await RunWorkerAsync();

        TypesFor(queued, host).ShouldBe([.. HostJobs, typeof(QuotationExpiryJobArgs)], ignoreOrder: true);
        TypesFor(queued, tenant).ShouldBe(TenantJobs, ignoreOrder: true);
    }

    [Fact]
    public async Task EveryJobHasASwitchAndEverySwitchHasAJob()
    {
        var switches = MyERPSettings.NightlyJobs.OnByDefault.Concat(MyERPSettings.NightlyJobs.OffByDefault)
            .Select(Switch)
            .Append(MyERPSettings.Stock.AutoRepostIncorrectValuationEntries);

        NightlyJobCatalog.All.Select(j => j.SettingName).ShouldBe(switches, ignoreOrder: true);
        foreach (var job in NightlyJobCatalog.All)
            (await GetRequiredService<ISettingDefinitionManager>().GetOrNullAsync(job.SettingName)).ShouldNotBeNull();
    }

    /// <summary>Runs what the worker queued through ABP's executer, which supplies no unit of work and picks the tenant.</summary>
    [Fact]
    public async Task QueuedJobsUpdateTheRecordsOfTheirOwnTenant()
    {
        var host = await SeedAsync(await CreateCompanyAsync(null));
        var tenant = await SeedAsync(await CreateCompanyAsync(await CreateTenantAsync()));
        var queued = await RunWorkerAsync();

        await ExecuteAsync(For(queued, tenant.Company));
        await ShouldBeUpdatedAsync(tenant);
        await ShouldBeUntouchedAsync(host);

        await ExecuteAsync(For(queued, host.Company));
        await ShouldBeUpdatedAsync(host);
    }

    [Fact]
    public async Task RatesAreNotFetchedWhenTheServiceIsDisabled()
    {
        var seeded = await SeedAsync(await CreateCompanyAsync(await CreateTenantAsync()));
        await InsertAsync(seeded.Company.TenantId, new CurrencyExchangeSettings(
            Guid.NewGuid(), "frankfurter.dev", "https://example.com", null, null, false, disabled: true, seeded.Company.TenantId));

        await ExecuteAsync(For(await RunWorkerAsync(), seeded.Company).OfType<ExchangeRateAutoFetchJobArgs>());

        await _rates.DidNotReceiveWithAnyArgs().FetchRateAsync(default!, default!, default);
    }

    private sealed record Seeded(Company Company, Guid Loan, Guid Serial, Guid Project, Guid ManualProject, Guid Transaction);

    private async Task<Seeded> SeedAsync(Company company)
    {
        var tenantId = company.TenantId;

        await InsertAsync(tenantId, new FiscalYear(Guid.NewGuid(), company.Id, "Old", Today.AddYears(-1), Today.AddDays(-1), tenantId));
        await InsertAsync(tenantId, new CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 4m, Today.AddDays(-9), tenantId));

        var employee = await InsertAsync(tenantId, new Employee(Guid.NewGuid(), company.Id, "E1", "Ali", tenantId));
        var loan = new Loan(Guid.NewGuid(), company.Id, employee.Id, "L1", LoanType.TermLoan,
            InterestCalculationMethod.DiminishingBalance, 100m, 0m, 1, tenantId);
        loan.Sanction();
        loan.Disburse(Today.AddMonths(-2), Today.AddMonths(-1));
        loan.TotalPrincipalRepaid = 100m;
        await InsertAsync(tenantId, loan);

        var item = await InsertAsync(tenantId, new Item(Guid.NewGuid(), company.Id, "I1", "Item", ItemType.Goods, tenantId));
        var serial = await InsertAsync(tenantId, new SerialNo(Guid.NewGuid(), item.Id, "S1", company.Id, tenantId: tenantId)
        {
            WarrantyExpiryDate = Today.AddDays(-1),
        });

        var project = new Project(Guid.NewGuid(), company.Id, "P1", "By tasks", tenantId);
        await InsertAsync(tenantId, project);
        var done = new ProjectTask(Guid.NewGuid(), project.Id, "T1", "Done");
        done.Complete();
        await InsertAsync(tenantId, done);
        await InsertAsync(tenantId, new ProjectTask(Guid.NewGuid(), project.Id, "T2", "Open"));

        var manual = new Project(Guid.NewGuid(), company.Id, "P2", "By hand", tenantId)
        {
            PercentCompleteMethod = PercentCompleteMethod.Manual,
        };
        manual.SetPercentComplete(40m);
        await InsertAsync(tenantId, manual);

        var account = await InsertAsync(tenantId, new Account(Guid.NewGuid(), company.Id, "1000", "Bank", AccountType.Asset, tenantId: tenantId));
        var bank = await InsertAsync(tenantId, new BankAccount(Guid.NewGuid(), company.Id, "Main", account.Id, "Bank", tenantId));
        var rule = new BankTransactionRule(Guid.NewGuid(), company.Id, "Rent", 1, tenantId);
        rule.AddCondition(BankRuleMatchType.Contains, "rent");
        await InsertAsync(tenantId, rule);
        var transaction = await InsertAsync(tenantId, new BankTransaction(
            Guid.NewGuid(), company.Id, bank.Id, Today.AddDays(-1), "Office rent", -50m, tenantId));

        return new Seeded(company, loan.Id, serial.Id, project.Id, manual.Id, transaction.Id);
    }

    private async Task ShouldBeUpdatedAsync(Seeded seeded)
    {
        var tenantId = seeded.Company.TenantId;
        (await GetAsync<Loan>(tenantId, seeded.Loan)).Status.ShouldBe(LoanStatus.FullyRepaid);
        (await GetAsync<SerialNo>(tenantId, seeded.Serial)).MaintenanceStatus.ShouldBe("Out of Warranty");
        (await GetAsync<Project>(tenantId, seeded.Project)).PercentComplete.ShouldBe(50m);
        (await GetAsync<Project>(tenantId, seeded.ManualProject)).PercentComplete.ShouldBe(40m);
        (await GetAsync<BankTransaction>(tenantId, seeded.Transaction)).MatchedTransactionRuleId.ShouldNotBeNull();
        (await ListAsync<FiscalYear>(tenantId)).Count(f => f.CompanyId == seeded.Company.Id).ShouldBe(2);
        (await ListAsync<CurrencyExchange>(tenantId)).ShouldContain(r => r.Date == Today && r.ExchangeRate == 4.2m && r.TenantId == tenantId);
    }

    private async Task ShouldBeUntouchedAsync(Seeded seeded)
    {
        var tenantId = seeded.Company.TenantId;
        (await GetAsync<Loan>(tenantId, seeded.Loan)).Status.ShouldBe(LoanStatus.Disbursed);
        (await GetAsync<Project>(tenantId, seeded.Project)).PercentComplete.ShouldBe(0m);
        (await ListAsync<FiscalYear>(tenantId)).Count(f => f.CompanyId == seeded.Company.Id).ShouldBe(1);
        (await ListAsync<CurrencyExchange>(tenantId)).ShouldNotContain(r => r.Date == Today);
    }

    private static string Switch(string job) => MyERPSettings.NightlyJobs.Prefix + job;

    private static object[] For(IEnumerable<object> queued, Company company)
        => queued.Where(a => (Guid)a.GetType().GetProperty("CompanyId")!.GetValue(a)! == company.Id).ToArray();

    private static Type[] TypesFor(IEnumerable<object> queued, Company company)
        => For(queued, company).Select(a => a.GetType()).ToArray();

    private async Task<object[]> RunWorkerAsync()
    {
        _jobManager.ClearReceivedCalls();
        await NightlyProcessingWorker.EnqueueCompanyJobsAsync(ServiceProvider);
        return _jobManager.ReceivedCalls().Select(c => c.GetArguments()[0]!).ToArray();
    }

    private async Task ExecuteAsync(IEnumerable<object> queued)
    {
        var jobs = GetRequiredService<IOptions<AbpBackgroundJobOptions>>().Value;
        foreach (var args in queued)
            await GetRequiredService<IBackgroundJobExecuter>().ExecuteAsync(
                new JobExecutionContext(ServiceProvider, jobs.GetJob(args.GetType()).JobType, args));
    }

    private async Task<Guid> CreateTenantAsync()
    {
        var tenant = await GetRequiredService<ITenantManager>().CreateAsync("T" + Guid.NewGuid().ToString("N")[..8]);
        await GetRequiredService<ITenantRepository>().InsertAsync(tenant, autoSave: true);
        return tenant.Id;
    }

    private Task<Company> CreateCompanyAsync(Guid? tenantId, bool isActive = true)
        => InsertAsync(tenantId, new Company(Guid.NewGuid(), "Co " + Guid.NewGuid().ToString("N")[..8], tenantId)
        {
            CurrencyCode = "MYR",
            IsActive = isActive,
        });

    private async Task<T> InsertAsync<T>(Guid? tenantId, T entity) where T : class, IEntity<Guid>
    {
        using (GetRequiredService<ICurrentTenant>().Change(tenantId))
            return await GetRequiredService<IRepository<T, Guid>>().InsertAsync(entity, autoSave: true);
    }

    private async Task<T> GetAsync<T>(Guid? tenantId, Guid id) where T : class, IEntity<Guid>
    {
        using (GetRequiredService<ICurrentTenant>().Change(tenantId))
            return await GetRequiredService<IRepository<T, Guid>>().GetAsync(id);
    }

    private async Task<List<T>> ListAsync<T>(Guid? tenantId) where T : class, IEntity<Guid>
    {
        using (GetRequiredService<ICurrentTenant>().Change(tenantId))
            return await GetRequiredService<IRepository<T, Guid>>().GetListAsync();
    }
}
