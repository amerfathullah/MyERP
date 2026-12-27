using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

/// <summary>
/// End-to-end Loyalty Program tests across CRUD, date-range gating, AutoOptIn,
/// Sales Invoice earn/redeem/GL/PLE/cancel/return, tier promotion &amp; demotion, and POS checkout.
/// </summary>
public abstract class LoyaltyEndToEndFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime Today = DateTime.UtcNow.Date;

    private sealed record Setup(
        Guid CompanyId,
        Guid CustomerId,
        Guid ItemId,
        Guid ReceivableId,
        Guid IncomeId,
        Guid LoyaltyExpenseId,
        Guid CostCenterId);

    [Fact]
    public async Task LoyaltyProgram_CreateUpdateTiers_AndDeleteGuards_WorkEndToEnd()
    {
        var setup = await SeedAsync("Loyalty CRUD Co");

        var created = await InUow<ILoyaltyProgramAppService, LoyaltyProgramDto>(s => s.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = setup.CompanyId,
            Name = "Rewards Plus",
            ConversionFactor = 10m,
            ExpiryDurationDays = 180,
            FromDate = Today.AddDays(-10),
            ToDate = Today.AddDays(30),
            AutoOptIn = true,
            ExpenseAccountId = setup.LoyaltyExpenseId,
            CostCenterId = setup.CostCenterId,
            Tiers =
            [
                new LoyaltyProgramTierDto { TierName = "Bronze", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 0.50m },
                new LoyaltyProgramTierDto { TierName = "Gold", MinSpent = 1000m, CollectionFactor = 2m, RedemptionFactor = 1.00m },
            ],
        }));

        created.AutoOptIn.ShouldBeTrue();
        created.FromDate!.Value.Date.ShouldBe(Today.AddDays(-10));
        created.ToDate!.Value.Date.ShouldBe(Today.AddDays(30));
        created.ExpenseAccountName.ShouldNotBeNullOrWhiteSpace();
        created.CostCenterName.ShouldBe("Retail CC");
        created.Tiers.Count.ShouldBe(2);

        // UpdateAsync replaces tiers and updates fields
        var updated = await InUow<ILoyaltyProgramAppService, LoyaltyProgramDto>(s => s.UpdateAsync(created.Id, new UpdateLoyaltyProgramDto
        {
            Name = "Rewards Plus v2",
            ConversionFactor = 10m,
            ExpiryDurationDays = 365,
            IsEnabled = true,
            FromDate = Today.AddDays(-5),
            ToDate = Today.AddDays(60),
            AutoOptIn = true,
            ExpenseAccountId = setup.LoyaltyExpenseId,
            CostCenterId = setup.CostCenterId,
            Tiers =
            [
                new LoyaltyProgramTierDto { TierName = "Starter", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 0.25m },
                new LoyaltyProgramTierDto { TierName = "Silver", MinSpent = 500m, CollectionFactor = 1.5m, RedemptionFactor = 0.50m },
                new LoyaltyProgramTierDto { TierName = "Platinum", MinSpent = 2000m, CollectionFactor = 2m, RedemptionFactor = 1.00m },
            ],
        }));

        updated.Name.ShouldBe("Rewards Plus v2");
        updated.Tiers.Select(t => t.TierName).OrderBy(n => n).ShouldBe(["Platinum", "Silver", "Starter"]);

        // Enrolling a customer blocks deletion
        await WithUnitOfWorkAsync(async () =>
        {
            var custRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.GetAsync(setup.CustomerId);
            cust.LoyaltyProgramId = created.Id;
            await custRepo.UpdateAsync(cust, autoSave: true);
        });

        await Should.ThrowAsync<BusinessException>(() =>
            WithUnitOfWorkAsync(() => GetRequiredService<ILoyaltyProgramAppService>().DeleteAsync(created.Id)));

        // Unlinking allows deletion when no entries exist
        await WithUnitOfWorkAsync(async () =>
        {
            var custRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.GetAsync(setup.CustomerId);
            cust.LoyaltyProgramId = null;
            await custRepo.UpdateAsync(cust, autoSave: true);
        });

        await WithUnitOfWorkAsync(() => GetRequiredService<ILoyaltyProgramAppService>().DeleteAsync(created.Id));
    }

    [Fact]
    public async Task SalesInvoice_AutoOptIn_DateRangeGate_RedemptionGlAndPle_AndCancelReversal()
    {
        var setup = await SeedAsync("Loyalty SI GL Co");

        var program = await InUow<ILoyaltyProgramAppService, LoyaltyProgramDto>(s => s.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = setup.CompanyId,
            Name = "Auto Rewards",
            ConversionFactor = 10m,
            ExpiryDurationDays = 365,
            FromDate = Today.AddDays(-5),
            ToDate = Today.AddDays(30),
            AutoOptIn = true,
            ExpenseAccountId = setup.LoyaltyExpenseId,
            CostCenterId = setup.CostCenterId,
            Tiers =
            [
                new LoyaltyProgramTierDto { TierName = "Bronze", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 1.00m },
                new LoyaltyProgramTierDto { TierName = "Gold", MinSpent = 1000m, CollectionFactor = 2m, RedemptionFactor = 1.00m },
            ],
        }));

        // 1. Invoice BEFORE program FromDate earns 0 points (date range gate)
        var earlyInv = await CreateSubmitPostInvoiceAsync(setup, Today.AddDays(-20), 500m, pointsToRedeem: 0);
        earlyInv.LoyaltyPointsEarned.ShouldBe(0);

        // 2. Invoice inside active period auto-enrolls customer, earns points, records PurchaseAmount, updates tier
        var earnInv = await CreateSubmitPostInvoiceAsync(setup, Today, 600m, pointsToRedeem: 0);
        earnInv.LoyaltyPointsEarned.ShouldBe(60); // 600 / 10 * 1
        earnInv.LoyaltyProgramId.ShouldBe(program.Id);

        var details = await InUow<ILoyaltyProgramAppService, CustomerLoyaltyDetailsDto>(
            s => s.GetCustomerProgramDetailsAsync(setup.CustomerId, setup.CompanyId, Today));
        details.IsEnrolled.ShouldBeTrue();
        details.ProgramId.ShouldBe(program.Id);
        details.AvailablePoints.ShouldBe(60);
        details.TotalSpent.ShouldBe(600m);
        details.CurrentTier.ShouldBe("Bronze");
        details.RedemptionFactor.ShouldBe(1.00m);

        // 3. Second invoice redeems 40 points (= RM 40) on RM 500 invoice -> Outstanding RM 460, GL DR LoyaltyExpense 40 / CR AR 40, PLE net 460
        var redeemInv = await CreateSubmitPostInvoiceAsync(setup, Today, 500m, pointsToRedeem: 40);
        redeemInv.LoyaltyPointsRedeemed.ShouldBe(40);
        redeemInv.LoyaltyRedemptionAmount.ShouldBe(40m);
        redeemInv.OutstandingAmount.ShouldBe(460m);
        // Combined spend = 600 + 460 = 1060 >= 1000 (Gold 2x): floor(460 / 10) * 2 = 92 points earned!
        redeemInv.LoyaltyPointsEarned.ShouldBe(92);

        // Verify balanced GL for Loyalty Expense and AR
        (await NetDebitAsync(setup.CompanyId, setup.LoyaltyExpenseId)).ShouldBe(40m);
        // AR debits: earlyInv (500) + earnInv (600) + redeemInv (500) - loyalty credit (40) = 1560
        (await NetDebitAsync(setup.CompanyId, setup.ReceivableId)).ShouldBe(1560m);

        // Verify PLE outstanding for redeemInv equals 460 (500 DR - 40 CR)
        var redeemPleNet = await InUow<IRepository<PaymentLedgerEntry, Guid>, decimal>(async r =>
            (await r.GetQueryableAsync())
                .Where(p => p.AgainstVoucherId == redeemInv.Id && !p.Delinked)
                .Sum(p => p.Amount));
        redeemPleNet.ShouldBe(460m);

        // Customer tier promoted to Gold
        var custAfterRedeem = await InUow<IRepository<Customer, Guid>, Customer>(r => r.GetAsync(setup.CustomerId));
        custAfterRedeem.LoyaltyProgramTier.ShouldBe("Gold");

        // 4. Cannot cancel earning invoice while its points are redeemed on redeemInv
        var cancelBlocked = await Should.ThrowAsync<BusinessException>(() =>
            WithUnitOfWorkAsync(() => GetRequiredService<ISalesInvoiceAppService>().CancelAsync(earnInv.Id)));
        cancelBlocked.Code.ShouldBe("MyERP:03014");

        // 5. Cancel redeeming invoice: reverses GL + PLE, restores points, demotes tier back to Bronze
        await WithUnitOfWorkAsync(() => GetRequiredService<ISalesInvoiceAppService>().CancelAsync(redeemInv.Id));

        (await NetDebitAsync(setup.CompanyId, setup.LoyaltyExpenseId)).ShouldBe(0m);
        var custAfterCancel = await InUow<IRepository<Customer, Guid>, Customer>(r => r.GetAsync(setup.CustomerId));
        custAfterCancel.LoyaltyProgramTier.ShouldBe("Bronze");

        var afterCancelBalance = await InUow<ILoyaltyProgramAppService, LoyaltyBalanceDto>(
            s => s.GetCustomerBalanceAsync(setup.CustomerId, program.Id));
        afterCancelBalance.AvailablePoints.ShouldBe(60);
        afterCancelBalance.TotalSpent.ShouldBe(600m);

        // 6. Now original earning invoice CAN be cancelled
        await WithUnitOfWorkAsync(() => GetRequiredService<ISalesInvoiceAppService>().CancelAsync(earnInv.Id));
        var finalBalance = await InUow<ILoyaltyProgramAppService, LoyaltyBalanceDto>(
            s => s.GetCustomerBalanceAsync(setup.CustomerId, program.Id));
        finalBalance.AvailablePoints.ShouldBe(0);
    }

    [Fact]
    public async Task SalesInvoiceReturn_AdjustsOriginalEarnedPoints_AndRestoresOnReturnCancel()
    {
        var setup = await SeedAsync("Loyalty Return Co");

        var program = await InUow<ILoyaltyProgramAppService, LoyaltyProgramDto>(s => s.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = setup.CompanyId,
            Name = "Return Rewards",
            ConversionFactor = 10m,
            ExpiryDurationDays = 365,
            AutoOptIn = true,
            ExpenseAccountId = setup.LoyaltyExpenseId,
            Tiers =
            [
                new LoyaltyProgramTierDto { TierName = "Bronze", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 0.50m },
                new LoyaltyProgramTierDto { TierName = "Silver", MinSpent = 800m, CollectionFactor = 2m, RedemptionFactor = 1.00m },
            ],
        }));

        // RM 1000 qualifies for Silver (2x) -> 100 * 2 = 200 pts
        var origInv = await CreateSubmitPostInvoiceAsync(setup, Today, 1000m, pointsToRedeem: 0);
        origInv.LoyaltyPointsEarned.ShouldBe(200);

        // Partial credit note for RM 400 -> eligible drops to RM 600 (Bronze 1x) -> 60 pts, customer demoted to Bronze
        var retInv = await InUow<ISalesInvoiceAppService, SalesInvoiceDto>(async s =>
        {
            var created = await s.CreateAsync(new CreateSalesInvoiceDto
            {
                CompanyId = setup.CompanyId,
                CustomerId = setup.CustomerId,
                IssueDate = Today,
                CostCenterId = setup.CostCenterId,
                IsReturn = true,
                ReturnAgainstId = origInv.Id,
                Items =
                [
                    new CreateSalesInvoiceItemDto { ItemId = setup.ItemId, Description = "Goods", Quantity = -4m, UnitPrice = 100m, TaxAmount = 0m },
                ],
            });
            await s.SubmitAsync(created.Id);
            return await s.PostAsync(created.Id);
        });

        var origAfterReturn = await InUow<ISalesInvoiceAppService, SalesInvoiceDto>(s => s.GetAsync(origInv.Id));
        origAfterReturn.LoyaltyPointsEarned.ShouldBe(60);

        var balanceAfterReturn = await InUow<ILoyaltyProgramAppService, LoyaltyBalanceDto>(
            s => s.GetCustomerBalanceAsync(setup.CustomerId, program.Id));
        balanceAfterReturn.AvailablePoints.ShouldBe(60);
        balanceAfterReturn.CurrentTier.ShouldBe("Bronze");

        // Cancel return -> original invoice points restored back to 200 (Silver)
        await WithUnitOfWorkAsync(() => GetRequiredService<ISalesInvoiceAppService>().CancelAsync(retInv.Id));

        var origAfterReturnCancel = await InUow<ISalesInvoiceAppService, SalesInvoiceDto>(s => s.GetAsync(origInv.Id));
        origAfterReturnCancel.LoyaltyPointsEarned.ShouldBe(200);

        var balanceAfterCancel = await InUow<ILoyaltyProgramAppService, LoyaltyBalanceDto>(
            s => s.GetCustomerBalanceAsync(setup.CustomerId, program.Id));
        balanceAfterCancel.AvailablePoints.ShouldBe(200);
        balanceAfterCancel.CurrentTier.ShouldBe("Silver");
    }

    [Fact]
    public async Task PosCompleteSale_RedeemsAndEarnsLoyaltyPoints_AndBooksLoyaltyGl()
    {
        var setup = await SeedAsync("Loyalty POS Co");

        var program = await InUow<ILoyaltyProgramAppService, LoyaltyProgramDto>(s => s.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = setup.CompanyId,
            Name = "POS Rewards",
            ConversionFactor = 10m,
            ExpiryDurationDays = 365,
            AutoOptIn = true,
            ExpenseAccountId = setup.LoyaltyExpenseId,
            CostCenterId = setup.CostCenterId,
            Tiers =
            [
                new LoyaltyProgramTierDto { TierName = "Member", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 1.00m },
            ],
        }));

        // Seed POS Opening Entry + 50 existing points for customer
        await WithUnitOfWorkAsync(async () =>
        {
            var custRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.GetAsync(setup.CustomerId);
            cust.LoyaltyProgramId = program.Id;
            await custRepo.UpdateAsync(cust, autoSave: true);

            await GetRequiredService<IRepository<LoyaltyPointEntry, Guid>>().InsertAsync(
                new LoyaltyPointEntry(Guid.NewGuid(), setup.CompanyId, setup.CustomerId, program.Id, 50, Today.AddDays(-1))
                {
                    PurchaseAmount = 500m,
                    TierName = "Member",
                }, autoSave: true);

            await GetRequiredService<IRepository<PosOpeningEntry, Guid>>().InsertAsync(
                new PosOpeningEntry(Guid.NewGuid(), setup.CompanyId, Guid.NewGuid(), Guid.NewGuid(), openingDate: Today), autoSave: true);
        });

        // POS sale of RM 200, redeem 30 pts (= RM 30), customer pays RM 200 cash -> change RM 30, earns 17 pts on RM 170
        var posResult = await InUow<IPosAppService, PosInvoiceDto>(s => s.CompleteSaleAsync(new CreatePosInvoiceDto
        {
            CompanyId = setup.CompanyId,
            CustomerId = setup.CustomerId,
            PostingDate = Today,
            AmountReceived = 200m,
            LoyaltyPointsToRedeem = 30,
            Items =
            [
                new PosLineItemDto { ItemId = setup.ItemId, Description = "Widget", Quantity = 2m, UnitPrice = 100m, TaxAmount = 0m },
            ],
        }));

        posResult.LoyaltyPointsRedeemed.ShouldBe(30);
        posResult.LoyaltyRedemptionAmount.ShouldBe(30m);
        posResult.Change.ShouldBe(30m);
        posResult.LoyaltyPointsEarned.ShouldBe(17);

        (await NetDebitAsync(setup.CompanyId, setup.LoyaltyExpenseId)).ShouldBe(30m);

        var balance = await InUow<ILoyaltyProgramAppService, LoyaltyBalanceDto>(
            s => s.GetCustomerBalanceAsync(setup.CustomerId, program.Id));
        balance.AvailablePoints.ShouldBe(37); // 50 - 30 + 17
    }

    private async Task<SalesInvoiceDto> CreateSubmitPostInvoiceAsync(
        Setup setup, DateTime issueDate, decimal amount, int pointsToRedeem)
    {
        return await InUow<ISalesInvoiceAppService, SalesInvoiceDto>(async s =>
        {
            var qty = amount / 100m;
            var created = await s.CreateAsync(new CreateSalesInvoiceDto
            {
                CompanyId = setup.CompanyId,
                CustomerId = setup.CustomerId,
                IssueDate = issueDate,
                CostCenterId = setup.CostCenterId,
                LoyaltyPointsToRedeem = pointsToRedeem,
                Items =
                [
                    new CreateSalesInvoiceItemDto { ItemId = setup.ItemId, Description = "Goods", Quantity = qty, UnitPrice = 100m, TaxAmount = 0m },
                ],
            });
            await s.SubmitAsync(created.Id);
            return await s.PostAsync(created.Id);
        });
    }

    private async Task<Setup> SeedAsync(string companyName)
    {
        Setup? setup = null;
        await WithUnitOfWorkAsync(async () =>
        {
            var companies = GetRequiredService<IRepository<Company, Guid>>();
            var accounts = GetRequiredService<IRepository<Account, Guid>>();
            var rules = GetRequiredService<IRepository<AccountingRule, Guid>>();

            var company = await companies.InsertAsync(
                new Company(Guid.NewGuid(), companyName) { CurrencyCode = "MYR" }, autoSave: true);

            await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(
                new FiscalYear(Guid.NewGuid(), company.Id, "FY", Today.AddYears(-1), Today.AddYears(1)), autoSave: true);

            await GetRequiredService<IRepository<DocumentSeries, Guid>>().InsertAsync(
                new DocumentSeries(Guid.NewGuid(), company.Id, "SI Series", "SalesInvoice", "SI-LP-"), autoSave: true);
            await GetRequiredService<IRepository<DocumentSeries, Guid>>().InsertAsync(
                new DocumentSeries(Guid.NewGuid(), company.Id, "POS Series", "POS", "POS-LP-"), autoSave: true);

            async Task<Guid> AddAccountAsync(string code, string name, AccountType type, AccountSubType? subType = null)
            {
                var acc = new Account(Guid.NewGuid(), company.Id, code, name, type) { Currency = "MYR" };
                if (subType.HasValue) acc.AccountSubType = subType.Value;
                return (await accounts.InsertAsync(acc, autoSave: true)).Id;
            }

            var receivable = await AddAccountAsync("1130", "Accounts Receivable", AccountType.Asset, AccountSubType.AccountsReceivable);
            var income = await AddAccountAsync("4100", "Sales Revenue", AccountType.Revenue);
            var loyaltyExpense = await AddAccountAsync("5210", "Loyalty Program Expense", AccountType.Expense);

            var costCenter = await GetRequiredService<IRepository<CostCenter, Guid>>().InsertAsync(
                new CostCenter(Guid.NewGuid(), company.Id, "Retail CC"), autoSave: true);

            company.DefaultReceivableAccountId = receivable;
            company.DefaultIncomeAccountId = income;
            company.DefaultExpenseAccountId = loyaltyExpense;
            company.DefaultCostCenterId = costCenter.Id;
            await companies.UpdateAsync(company, autoSave: true);

            await rules.InsertAsync(
                new AccountingRule(Guid.NewGuid(), company.Id, "AR Debit", "SalesInvoice", isDebit: true, AccountSource.CustomerReceivable, AmountSource.GrandTotal) { SortOrder = 1 }, autoSave: true);
            await rules.InsertAsync(
                new AccountingRule(Guid.NewGuid(), company.Id, "Sales Credit", "SalesInvoice", isDebit: false, AccountSource.ItemIncome, AmountSource.NetTotal) { SortOrder = 2 }, autoSave: true);

            var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Loyalty Customer") { DefaultReceivableAccountId = receivable }, autoSave: true);

            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "LP-ITEM", "Goods", ItemType.Service) { MaintainStock = false }, autoSave: true);

            setup = new Setup(company.Id, customer.Id, item.Id, receivable, income, loyaltyExpense, costCenter.Id);
        });
        return setup!;
    }

    private Task<decimal> NetDebitAsync(Guid companyId, Guid accountId)
        => InUow<IRepository<JournalEntry, Guid>, decimal>(async r => (await r.WithDetailsAsync(j => j.Lines))
            .Where(j => j.CompanyId == companyId && j.Status == DocumentStatus.Posted)
            .ToList()
            .SelectMany(j => j.Lines)
            .Where(l => l.AccountId == accountId)
            .Sum(l => l.IsDebit ? l.Amount : -l.Amount));

    private async Task<TResult> InUow<TService, TResult>(Func<TService, Task<TResult>> action) where TService : notnull
    {
        TResult result = default!;
        await WithUnitOfWorkAsync(async () => result = await action(GetRequiredService<TService>()));
        return result;
    }
}
