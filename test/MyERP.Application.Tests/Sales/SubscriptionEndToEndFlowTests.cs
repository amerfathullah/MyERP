using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

public abstract class SubscriptionEndToEndFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task CreateAsync_GeneratesNumber_ComputesTrialEndDate_AndPersistsAllFlags()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, _, item) = await SeedBaseEntitiesAsync("SubCreate");
            var appService = GetRequiredService<ISubscriptionAppService>();

            var start = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
            var dto = await appService.CreateAsync(new CreateSubscriptionDto
            {
                CompanyId = company.Id,
                PartyId = customer.Id,
                PartyType = "Customer",
                PartyName = customer.Name,
                BillingInterval = "Monthly",
                BillingIntervalCount = 1,
                FollowCalendarMonths = true,
                IsPrepaid = true,
                StartDate = start,
                EndDate = start.AddMonths(3),
                DaysUntilDue = 10,
                CancelAfterGraceDays = 5,
                TrialPeriodDays = 14,
                CancelAtPeriodEnd = true,
                Plans = [new CreateSubscriptionPlanDto { ItemId = item.Id, ItemName = item.ItemName, Qty = 2m, Rate = 50m }],
            });

            dto.SubscriptionNumber.ShouldNotBeNullOrWhiteSpace();
            dto.TrialPeriodDays.ShouldBe(14);
            dto.TrialEndDate.ShouldBe(start.AddDays(13));
            dto.FollowCalendarMonths.ShouldBeTrue();
            dto.IsPrepaid.ShouldBeTrue();
            dto.DaysUntilDue.ShouldBe(10);
            dto.CancelAfterGraceDays.ShouldBe(5);
            dto.CancelAtPeriodEnd.ShouldBeTrue();
            // FollowCalendarMonths snaps first period end to Jan 31
            dto.CurrentInvoiceStart.ShouldBe(start);
            dto.CurrentInvoiceEnd.ShouldBe(new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc));
            dto.TotalPerInterval.ShouldBe(100m);

            var reloaded = await appService.GetAsync(dto.Id);
            reloaded.SubscriptionNumber.ShouldBe(dto.SubscriptionNumber);
            reloaded.IsPrepaid.ShouldBeTrue();
            reloaded.FollowCalendarMonths.ShouldBeTrue();
            reloaded.TrialEndDate.ShouldBe(start.AddDays(13));
        });
    }

    [Fact]
    public async Task CustomerSubscription_GenerateInvoice_LinksSubscriptionId_SetsPeriodDates_AndPostsGl()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, _, item) = await SeedBaseEntitiesAsync("SubCustInv");
            await SeedGlFixtureAsync(company);
            var appService = GetRequiredService<ISubscriptionAppService>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();

            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var sub = await appService.CreateAsync(new CreateSubscriptionDto
            {
                CompanyId = company.Id,
                PartyId = customer.Id,
                PartyType = "Customer",
                PartyName = customer.Name,
                BillingInterval = "Monthly",
                StartDate = start,
                DaysUntilDue = 7,
                Plans = [new CreateSubscriptionPlanDto { ItemId = item.Id, ItemName = item.ItemName, Qty = 1m, Rate = 250m }],
            });

            var generated = await appService.GenerateInvoiceAsync(sub.Id);
            generated.InvoiceType.ShouldBe("SalesInvoice");
            generated.GrandTotal.ShouldBe(250m);
            generated.PeriodStart.ShouldBe(new DateTime(2026, 1, 1));
            generated.PeriodEnd.ShouldBe(new DateTime(2026, 1, 31));

            var si = await siRepo.GetAsync(generated.InvoiceId);
            si.SubscriptionId.ShouldBe(sub.Id);
            si.FromDate.ShouldBe(new DateTime(2026, 1, 1));
            si.ToDate.ShouldBe(new DateTime(2026, 1, 31));
            si.DueDate.ShouldBe(new DateTime(2026, 1, 8));
            si.Status.ShouldBe(DocumentStatus.Posted);

            var jes = (await jeRepo.WithDetailsAsync(j => j.Lines))
                .Where(g => g.ReferenceType == "SalesInvoice" && g.ReferenceId == si.Id)
                .ToList();
            jes.Count.ShouldBe(1);
            jes[0].Lines.Count.ShouldBeGreaterThanOrEqualTo(2);
            jes[0].Lines.Sum(l => l.Debit).ShouldBe(250m);
            jes[0].Lines.Sum(l => l.Credit).ShouldBe(250m);

            var linked = await appService.GetInvoicesAsync(sub.Id);
            linked.Count.ShouldBe(1);
            linked[0].Id.ShouldBe(si.Id);
            linked[0].InvoiceType.ShouldBe("SalesInvoice");
            linked[0].GrandTotal.ShouldBe(250m);
        });
    }

    [Fact]
    public async Task SupplierSubscription_GenerateInvoice_CreatesPurchaseInvoiceWithSubscriptionLinkAndGl()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, _, supplier, item) = await SeedBaseEntitiesAsync("SubSupInv");
            await SeedGlFixtureAsync(company);
            var appService = GetRequiredService<ISubscriptionAppService>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();

            var start = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
            var sub = await appService.CreateAsync(new CreateSubscriptionDto
            {
                CompanyId = company.Id,
                PartyId = supplier.Id,
                PartyType = "Supplier",
                PartyName = supplier.Name,
                BillingInterval = "Monthly",
                StartDate = start,
                DaysUntilDue = 15,
                Plans = [new CreateSubscriptionPlanDto { ItemId = item.Id, ItemName = item.ItemName, Qty = 1m, Rate = 400m }],
            });

            var generated = await appService.GenerateInvoiceAsync(sub.Id);
            generated.InvoiceType.ShouldBe("PurchaseInvoice");
            generated.GrandTotal.ShouldBe(400m);
            generated.PeriodStart.ShouldBe(new DateTime(2026, 2, 1));
            generated.PeriodEnd.ShouldBe(new DateTime(2026, 2, 28));

            var pi = await piRepo.GetAsync(generated.InvoiceId);
            pi.SupplierId.ShouldBe(supplier.Id);
            pi.SubscriptionId.ShouldBe(sub.Id);
            pi.FromDate.ShouldBe(new DateTime(2026, 2, 1));
            pi.ToDate.ShouldBe(new DateTime(2026, 2, 28));
            pi.DueDate.ShouldBe(new DateTime(2026, 2, 16));
            pi.Status.ShouldBe(DocumentStatus.Posted);

            var jes = (await jeRepo.WithDetailsAsync(j => j.Lines))
                .Where(g => g.ReferenceType == "PurchaseInvoice" && g.ReferenceId == pi.Id)
                .ToList();
            jes.Count.ShouldBe(1);
            jes[0].Lines.Count.ShouldBeGreaterThanOrEqualTo(2);
            jes[0].Lines.Sum(l => l.Debit).ShouldBe(400m);
            jes[0].Lines.Sum(l => l.Credit).ShouldBe(400m);

            var linked = await appService.GetInvoicesAsync(sub.Id);
            linked.Count.ShouldBe(1);
            linked[0].InvoiceType.ShouldBe("PurchaseInvoice");
            linked[0].Id.ShouldBe(pi.Id);
        });
    }

    [Fact]
    public async Task TrialPeriod_GenerateInvoice_ZeroRateDuringTrial_FullRateAfterTrial()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, _, item) = await SeedBaseEntitiesAsync("SubTrial");
            await SeedGlFixtureAsync(company);
            var appService = GetRequiredService<ISubscriptionAppService>();

            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var sub = await appService.CreateAsync(new CreateSubscriptionDto
            {
                CompanyId = company.Id,
                PartyId = customer.Id,
                PartyType = "Customer",
                PartyName = customer.Name,
                BillingInterval = "Monthly",
                StartDate = start,
                TrialPeriodDays = 31, // Jan 1..Jan 31 free trial
                Plans = [new CreateSubscriptionPlanDto { ItemId = item.Id, ItemName = item.ItemName, Qty = 1m, Rate = 120m }],
            });

            // Period 1 (Jan 1..Jan 31) falls inside trial -> 0 total
            var trialInvoice = await appService.GenerateInvoiceAsync(sub.Id);
            trialInvoice.GrandTotal.ShouldBe(0m);

            // Period 2 (Feb 1..Feb 28) is after trial -> full 120 total
            var regularInvoice = await appService.GenerateInvoiceAsync(sub.Id);
            regularInvoice.GrandTotal.ShouldBe(120m);
        });
    }

    [Fact]
    public async Task Lifecycle_Update_Pause_Reactivate_Cancel_AndRestart_WorksEndToEnd()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, _, item) = await SeedBaseEntitiesAsync("SubLifecycle");
            var appService = GetRequiredService<ISubscriptionAppService>();

            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var sub = await appService.CreateAsync(new CreateSubscriptionDto
            {
                CompanyId = company.Id,
                PartyId = customer.Id,
                PartyType = "Customer",
                PartyName = customer.Name,
                BillingInterval = "Monthly",
                StartDate = start,
                IsPrepaid = true,
                Plans = [new CreateSubscriptionPlanDto { ItemId = item.Id, ItemName = item.ItemName, Qty = 1m, Rate = 100m }],
            });

            var updated = await appService.UpdateAsync(sub.Id, new UpdateSubscriptionDto
            {
                IsPrepaid = true,
                DaysUntilDue = 14,
                CancelAfterGraceDays = 7,
                CancelAtPeriodEnd = true,
                Plans = [new CreateSubscriptionPlanDto { ItemId = item.Id, ItemName = item.ItemName, Qty = 2m, Rate = 75m }],
            });
            updated.DaysUntilDue.ShouldBe(14);
            updated.CancelAfterGraceDays.ShouldBe(7);
            updated.CancelAtPeriodEnd.ShouldBeTrue();
            updated.TotalPerInterval.ShouldBe(150m);

            var paused = await appService.PauseAsync(sub.Id);
            paused.Status.ShouldBe((int)SubscriptionStatus.PastDueDate);

            var reactivated = await appService.ReactivateAsync(sub.Id);
            reactivated.Status.ShouldBe((int)SubscriptionStatus.Active);

            var cancelled = await appService.CancelAsync(sub.Id);
            cancelled.Status.ShouldBe((int)SubscriptionStatus.Cancelled);
            cancelled.CancellationDate.ShouldNotBeNull();

            await Should.ThrowAsync<BusinessException>(() =>
                appService.UpdateAsync(sub.Id, new UpdateSubscriptionDto { DaysUntilDue = 5 }));

            var restartDate = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
            var restarted = await appService.RestartAsync(sub.Id, restartDate);
            restarted.Status.ShouldBe((int)SubscriptionStatus.Active);
            restarted.CancellationDate.ShouldBeNull();
            restarted.CancelAtPeriodEnd.ShouldBeFalse();
            restarted.StartDate.ShouldBe(restartDate);
            restarted.CurrentInvoiceStart.ShouldBe(restartDate);
            restarted.CurrentInvoiceEnd.ShouldBe(new DateTime(2026, 3, 31, 0, 0, 0, DateTimeKind.Utc));
        });
    }

    [Fact]
    public async Task SyncStatusAsync_TransitionsActive_ToGracePeriod_ToCancelledAfterGrace()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, _, item) = await SeedBaseEntitiesAsync("SubSync");
            await SeedGlFixtureAsync(company);
            var appService = GetRequiredService<ISubscriptionAppService>();

            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var sub = await appService.CreateAsync(new CreateSubscriptionDto
            {
                CompanyId = company.Id,
                PartyId = customer.Id,
                PartyType = "Customer",
                PartyName = customer.Name,
                BillingInterval = "Monthly",
                StartDate = start,
                DaysUntilDue = 5,          // Invoice due Jan 6
                CancelAfterGraceDays = 7,  // Grace ends Jan 13
                Plans = [new CreateSubscriptionPlanDto { ItemId = item.Id, ItemName = item.ItemName, Qty = 1m, Rate = 200m }],
            });

            await appService.GenerateInvoiceAsync(sub.Id);

            // Jan 6 (on due date): still Active
            var onDue = await appService.SyncStatusAsync(sub.Id, new DateTime(2026, 1, 6));
            onDue.Status.ShouldBe((int)SubscriptionStatus.Active);

            // Jan 10 (past due Jan 6, within 7-day grace ending Jan 13): GracePeriod
            var inGrace = await appService.SyncStatusAsync(sub.Id, new DateTime(2026, 1, 10));
            inGrace.Status.ShouldBe((int)SubscriptionStatus.GracePeriod);

            // Jan 14 (past grace end Jan 13, CancelAfterGraceDays > 0): Cancelled
            var afterGrace = await appService.SyncStatusAsync(sub.Id, new DateTime(2026, 1, 14));
            afterGrace.Status.ShouldBe((int)SubscriptionStatus.Cancelled);
        });
    }

    [Fact]
    public async Task SubscriptionBillingJob_GeneratesCustomerAndSupplierInvoices_AndSyncsGraceStatus()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, supplier, item) = await SeedBaseEntitiesAsync("SubJob");
            await SeedGlFixtureAsync(company);
            var appService = GetRequiredService<ISubscriptionAppService>();
            var job = GetRequiredService<SubscriptionBillingJob>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();

            var jan1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var custSub = await appService.CreateAsync(new CreateSubscriptionDto
            {
                CompanyId = company.Id,
                PartyId = customer.Id,
                PartyType = "Customer",
                PartyName = customer.Name,
                BillingInterval = "Monthly",
                StartDate = jan1,
                DaysUntilDue = 5,
                CancelAfterGraceDays = 10,
                Plans = [new CreateSubscriptionPlanDto { ItemId = item.Id, ItemName = item.ItemName, Qty = 1m, Rate = 300m }],
            });
            var supSub = await appService.CreateAsync(new CreateSubscriptionDto
            {
                CompanyId = company.Id,
                PartyId = supplier.Id,
                PartyType = "Supplier",
                PartyName = supplier.Name,
                BillingInterval = "Monthly",
                StartDate = jan1,
                DaysUntilDue = 5,
                Plans = [new CreateSubscriptionPlanDto { ItemId = item.Id, ItemName = item.ItemName, Qty = 1m, Rate = 150m }],
            });

            await job.ExecuteAsync(new SubscriptionBillingJobArgs { CompanyId = company.Id, AsOfDate = jan1 });

            var custInvoices = await siRepo.GetListAsync(i => i.SubscriptionId == custSub.Id);
            custInvoices.Count.ShouldBe(1);
            custInvoices[0].GrandTotal.ShouldBe(300m);
            custInvoices[0].FromDate.ShouldBe(jan1);
            custInvoices[0].ToDate.ShouldBe(new DateTime(2026, 1, 31));
            custInvoices[0].DueDate.ShouldBe(new DateTime(2026, 1, 6));

            var supInvoices = await piRepo.GetListAsync(i => i.SubscriptionId == supSub.Id);
            supInvoices.Count.ShouldBe(1);
            supInvoices[0].GrandTotal.ShouldBe(150m);
            supInvoices[0].FromDate.ShouldBe(jan1);
            supInvoices[0].ToDate.ShouldBe(new DateTime(2026, 1, 31));

            // Run job on Jan 10 (past Jan 6 due date, inside 10-day grace) -> Customer sub transitions to GracePeriod
            await job.ExecuteAsync(new SubscriptionBillingJobArgs { CompanyId = company.Id, AsOfDate = new DateTime(2026, 1, 10) });
            var reloadedCustSub = await appService.GetAsync(custSub.Id);
            reloadedCustSub.Status.ShouldBe((int)SubscriptionStatus.GracePeriod);
        });
    }

    private async Task<(Company Company, Customer Customer, Supplier Supplier, Item Item)> SeedBaseEntitiesAsync(string prefix)
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
        var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();

        var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), $"{prefix} Co"), autoSave: true);
        var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, $"{prefix} Customer"), autoSave: true);
        var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, $"{prefix} Supplier"), autoSave: true);
        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, $"{prefix}-ITEM", $"{prefix} Service", ItemType.Service), autoSave: true);

        return (company, customer, supplier, item);
    }

    private async Task SeedGlFixtureAsync(Company company)
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var fiscalYearRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var ruleRepo = GetRequiredService<IRepository<AccountingRule, Guid>>();
        var costCenterRepo = GetRequiredService<IRepository<CostCenter, Guid>>();

        var suffix = company.Id.ToString("N")[..6];
        var receivable = await accountRepo.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "1130-" + suffix, "Receivable", AccountType.Asset), autoSave: true);
        var payable = await accountRepo.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "2110-" + suffix, "Payable", AccountType.Liability), autoSave: true);
        var income = await accountRepo.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "4000-" + suffix, "Revenue", AccountType.Revenue), autoSave: true);
        var expense = await accountRepo.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "5000-" + suffix, "Expense", AccountType.Expense), autoSave: true);
        var cc = await costCenterRepo.InsertAsync(
            new CostCenter(Guid.NewGuid(), company.Id, "Main CC"), autoSave: true);

        company.DefaultReceivableAccountId = receivable.Id;
        company.DefaultPayableAccountId = payable.Id;
        company.DefaultIncomeAccountId = income.Id;
        company.DefaultExpenseAccountId = expense.Id;
        company.DefaultCostCenterId = cc.Id;
        await companyRepo.UpdateAsync(company, autoSave: true);

        await fiscalYearRepo.InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, "FY 2026", new DateTime(2025, 1, 1), new DateTime(2027, 12, 31)),
            autoSave: true);

        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, "SI DR Receivable", "SalesInvoice", true, AccountSource.CustomerReceivable, AmountSource.GrandTotal) { SortOrder = 1 },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, "SI CR Revenue", "SalesInvoice", false, AccountSource.ItemIncome, AmountSource.NetTotal) { SortOrder = 2 },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, "PI DR Expense", "PurchaseInvoice", true, AccountSource.ItemExpense, AmountSource.NetTotal) { SortOrder = 1 },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, "PI CR Payable", "PurchaseInvoice", false, AccountSource.SupplierPayable, AmountSource.GrandTotal) { SortOrder = 2 },
            autoSave: true);
    }
}
