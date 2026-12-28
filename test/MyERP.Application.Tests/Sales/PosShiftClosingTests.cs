using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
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
/// End-to-end coverage of a POS shift: sell, close, cancel the close. Asserts on the ledger, because each
/// step used to "succeed" while leaving it wrong: revenue booked at sale and again at close, the opening
/// float booked as takings, other customers' and other batches' sales dropped, and the shift never closed.
/// </summary>
public abstract class PosShiftClosingTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private sealed record Shift(
        Guid CompanyId, Guid ProfileId, Guid OpeningId, Guid CashierId, Guid ItemId,
        Guid CustomerA, Guid CustomerB, Guid CashMode, Guid CardMode,
        Guid Receivable, Guid Income, Guid Tax, Guid CashAccount, Guid CardAccount);

    [Fact]
    public async Task PosInvoiceProfile_PostsNothingAtSale_ThenEverythingOnceAtClose()
    {
        var shift = await OpenShiftAsync("POS Invoice");
        await SellAsync(shift, shift.CustomerA, 100m, tax: 6m, ("Cash", 150m));
        (await BalancesAsync(shift)).ShouldAllBe(b => b.Value == 0m);

        await SellAsync(shift, shift.CustomerB, 200m, tax: 12m, ("Cash", 12m), ("Card", 200m));
        var closing = await CloseAsync(shift);

        closing.Status.ShouldBe("Submitted");
        var balances = await BalancesAsync(shift);
        balances[shift.Income].ShouldBe(-300m);
        balances[shift.Tax].ShouldBe(-18m);
        balances[shift.Receivable].ShouldBe(0m);
        // 106 of the 150 tendered (44 change) + 12; the 500 opening float is not takings.
        balances[shift.CashAccount].ShouldBe(118m);
        balances[shift.CardAccount].ShouldBe(200m);

        await WithUnitOfWorkAsync(async () =>
        {
            var invoices = await GetRequiredService<IRepository<SalesInvoice, Guid>>().GetListAsync(i => i.CompanyId == shift.CompanyId);
            var consolidated = invoices.Where(i => i.IsConsolidated).ToList();
            consolidated.Select(i => i.CustomerId).ShouldBe(new[] { shift.CustomerA, shift.CustomerB }, ignoreOrder: true);
            invoices.Where(i => !i.IsConsolidated).ShouldAllBe(i => i.ConsolidatedSalesInvoiceId != null);

            var ledger = GetRequiredService<PaymentLedgerService>();
            foreach (var invoice in consolidated)
                (await ledger.GetOutstandingAsync("SalesInvoice", invoice.Id)).ShouldBe(0m);

            var opening = await GetRequiredService<IRepository<PosOpeningEntry, Guid>>().GetAsync(shift.OpeningId);
            opening.Status.ShouldBe(PosOpeningStatus.Closed);
            opening.PosClosingEntryId.ShouldBe(closing.Id);
        });
    }

    [Fact]
    public async Task SalesInvoiceProfile_KeepsSaleLedger_AndOnlyBooksCashAtClose()
    {
        var shift = await OpenShiftAsync("Sales Invoice");
        await SellAsync(shift, shift.CustomerA, 100m, tax: 0m, ("Cash", 100m));
        (await BalancesAsync(shift))[shift.Income].ShouldBe(-100m);

        var closing = await CloseAsync(shift);

        closing.Status.ShouldBe("Submitted");
        closing.ConsolidatedSalesInvoiceId.ShouldBeNull();
        var balances = await BalancesAsync(shift);
        balances[shift.Income].ShouldBe(-100m);
        balances[shift.Receivable].ShouldBe(0m);
        balances[shift.CashAccount].ShouldBe(100m);
    }

    [Fact]
    public async Task CancelClosing_ReversesLedger_ReopensShift_AndItCanBeClosedAgain()
    {
        var shift = await OpenShiftAsync("POS Invoice");
        await SellAsync(shift, shift.CustomerA, 100m, tax: 6m, ("Cash", 106m));
        var closing = await CloseAsync(shift);

        await WithUnitOfWorkAsync(() => Closings.CancelAsync(closing.Id));

        (await BalancesAsync(shift)).ShouldAllBe(b => b.Value == 0m);
        await WithUnitOfWorkAsync(async () =>
        {
            var opening = await GetRequiredService<IRepository<PosOpeningEntry, Guid>>().GetAsync(shift.OpeningId);
            opening.Status.ShouldBe(PosOpeningStatus.Open);
            var ledger = GetRequiredService<PaymentLedgerService>();
            foreach (var invoice in await GetRequiredService<IRepository<SalesInvoice, Guid>>().GetListAsync(i => i.CompanyId == shift.CompanyId))
                (await ledger.GetOutstandingAsync("SalesInvoice", invoice.Id)).ShouldBe(0m);
        });

        (await CloseAsync(shift)).Status.ShouldBe("Submitted");
        var balances = await BalancesAsync(shift);
        balances[shift.Income].ShouldBe(-100m);
        balances[shift.CashAccount].ShouldBe(106m);
    }

    [Fact]
    public async Task FailedClose_KeepsReason_LeavesShiftOpen_AndRetrySucceeds()
    {
        var shift = await OpenShiftAsync("POS Invoice", cardAccountConfigured: false);
        await SellAsync(shift, shift.CustomerA, 100m, tax: 0m, ("Card", 100m));

        var closing = await CloseAsync(shift);

        closing.Status.ShouldBe("Failed");
        closing.CanRetry.ShouldBeTrue();
        closing.ErrorMessage.ShouldNotBeNull().ShouldContain("Card");
        (await BalancesAsync(shift)).ShouldAllBe(b => b.Value == 0m);
        await WithUnitOfWorkAsync(async () =>
        {
            (await GetRequiredService<IRepository<PosOpeningEntry, Guid>>().GetAsync(shift.OpeningId)).Status.ShouldBe(PosOpeningStatus.Open);
            var modes = GetRequiredService<IRepository<ModeOfPayment, Guid>>();
            var card = await modes.GetAsync(shift.CardMode);
            card.DefaultAccountId = shift.CardAccount;
            await modes.UpdateAsync(card, autoSave: true);
        });

        var retried = await WithUnitOfWorkAsync(() => Closings.RetryAsync(closing.Id));

        retried.Status.ShouldBe("Submitted");
        retried.ErrorMessage.ShouldBeNull();
        (await BalancesAsync(shift))[shift.CardAccount].ShouldBe(100m);
    }

    [Fact]
    public async Task Submit_RejectsClosingThatMissesASaleOfTheShift()
    {
        var shift = await OpenShiftAsync("POS Invoice");
        await SellAsync(shift, shift.CustomerA, 100m, tax: 0m, ("Cash", 100m));
        var draft = await CreateClosingAsync(shift);
        var late = await SellAsync(shift, shift.CustomerA, 50m, tax: 0m, ("Cash", 50m));

        var ex = await Should.ThrowAsync<BusinessException>(() => WithUnitOfWorkAsync(() => Closings.SubmitAsync(draft.Id)));

        ex.Data["detail"]!.ToString()!.ShouldContain(late.InvoiceNumber);
        (await WithUnitOfWorkAsync(() => Closings.GetAsync(draft.Id))).Status.ShouldBe("Draft");
    }

    [Fact]
    public async Task ExpectedAmounts_SplitTakingsByModeNetOfChange()
    {
        var shift = await OpenShiftAsync("POS Invoice");
        await SellAsync(shift, shift.CustomerA, 100m, tax: 0m, ("Cash", 80m), ("Card", 40m));

        var expected = await WithUnitOfWorkAsync(() => Closings.CalculateExpectedAmountsAsync(shift.OpeningId));

        expected.Single(e => e.ModeOfPaymentId == shift.CashMode).ExpectedAmount.ShouldBe(560m); // 500 float + 80 - 20 change
        expected.Single(e => e.ModeOfPaymentId == shift.CardMode).ExpectedAmount.ShouldBe(40m);
    }

    [Fact]
    public async Task Sale_AppliesLineDiscount()
    {
        var shift = await OpenShiftAsync("Sales Invoice");

        var sale = await WithUnitOfWorkAsync(() => GetRequiredService<IPosAppService>().CompleteSaleAsync(new CreatePosInvoiceDto
        {
            CompanyId = shift.CompanyId,
            CustomerId = shift.CustomerA,
            PosProfileId = shift.ProfileId,
            Items = { new PosLineItemDto { ItemId = shift.ItemId, Description = "Tea", Quantity = 2, UnitPrice = 50m, DiscountPercentage = 10m } },
            Payments = { new PosTenderDto { ModeName = "Cash", Amount = 90m } },
        }));

        sale.GrandTotal.ShouldBe(90m);
        (await BalancesAsync(shift))[shift.Income].ShouldBe(-90m);
    }

    [Fact]
    public async Task WalkInSale_UsesProfileDefaultCustomer_AndIsRejectedWithoutOne()
    {
        var shift = await OpenShiftAsync("POS Invoice");
        CreatePosInvoiceDto WalkIn() => new()
        {
            CompanyId = shift.CompanyId,
            PosProfileId = shift.ProfileId,
            Items = { new PosLineItemDto { ItemId = shift.ItemId, Description = "Tea", Quantity = 1, UnitPrice = 10m } },
            Payments = { new PosTenderDto { ModeName = "Cash", Amount = 10m } },
        };
        var pos = GetRequiredService<IPosAppService>();

        var ex = await Should.ThrowAsync<BusinessException>(() => WithUnitOfWorkAsync(() => pos.CompleteSaleAsync(WalkIn())));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.PosCustomerRequired);

        await WithUnitOfWorkAsync(async () =>
        {
            var profiles = GetRequiredService<IRepository<PosProfile, Guid>>();
            var profile = await profiles.GetAsync(shift.ProfileId);
            profile.DefaultCustomerId = shift.CustomerB;
            await profiles.UpdateAsync(profile, autoSave: true);
        });
        var sale = await WithUnitOfWorkAsync(() => pos.CompleteSaleAsync(WalkIn()));

        await WithUnitOfWorkAsync(async () =>
        {
            (await GetRequiredService<IRepository<SalesInvoice, Guid>>().GetAsync(sale.Id)).CustomerId.ShouldBe(shift.CustomerB);
            var dto = (await GetRequiredService<IPosProfileAppService>().GetForCurrentUserAsync(shift.CompanyId)).Single();
            dto.DefaultCustomerName.ShouldBe("Member");
            dto.PaymentMethods.Single().ModeOfPaymentName.ShouldBe("Cash");
        });
    }

    [Fact]
    public async Task CancelOpening_AllowedWithoutSales_BlockedWithSales()
    {
        var empty = await OpenShiftAsync("POS Invoice");
        var openings = GetRequiredService<IPosOpeningAppService>();
        (await WithUnitOfWorkAsync(() => openings.CancelAsync(empty.OpeningId))).Status.ShouldBe("Cancelled");

        var used = await OpenShiftAsync("POS Invoice");
        await SellAsync(used, used.CustomerA, 10m, tax: 0m, ("Cash", 10m));
        var ex = await Should.ThrowAsync<BusinessException>(() => WithUnitOfWorkAsync(() => openings.CancelAsync(used.OpeningId)));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.PosOpeningHasUnconsolidatedInvoices);
    }

    [Fact]
    public async Task CreateClosing_ExplicitZeroClosingAmount_PreservesShortage_AndEnforcesCashierAndProfileMatch()
    {
        var shift = await OpenShiftAsync("POS Invoice");

        // Mismatched cashier UserId rejected
        var badCashierEx = await Should.ThrowAsync<BusinessException>(() => WithUnitOfWorkAsync(() => Closings.CreateAsync(new CreatePosClosingDto
        {
            CompanyId = shift.CompanyId,
            PosProfileId = shift.ProfileId,
            PosOpeningEntryId = shift.OpeningId,
            UserId = Guid.NewGuid(),
        })));
        badCashierEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (badCashierEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cashier must match");

        // Mismatched POS Profile rejected
        var badProfileEx = await Should.ThrowAsync<BusinessException>(() => WithUnitOfWorkAsync(() => Closings.CreateAsync(new CreatePosClosingDto
        {
            CompanyId = shift.CompanyId,
            PosProfileId = Guid.NewGuid(),
            PosOpeningEntryId = shift.OpeningId,
            UserId = shift.CashierId,
        })));
        badProfileEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (badProfileEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("POS Profile must match");

        // Explicit 0 closing amount preserves full cash shortage instead of snapping to ExpectedAmount
        var closing = await WithUnitOfWorkAsync(() => Closings.CreateAsync(new CreatePosClosingDto
        {
            CompanyId = shift.CompanyId,
            PosProfileId = shift.ProfileId,
            PosOpeningEntryId = shift.OpeningId,
            UserId = shift.CashierId,
            Payments =
            {
                new CreatePosClosingPaymentDto
                {
                    ModeOfPaymentId = shift.CashMode,
                    ModeName = "Cash",
                    ExpectedAmount = 500m,
                    ClosingAmount = 0m,
                    IsClosingAmountExplicit = true,
                },
            },
        }));

        closing.Payments.Single().ClosingAmount.ShouldBe(0m);
        closing.Payments.Single().Difference.ShouldBe(-500m);
        closing.TotalDifference.ShouldBe(-500m);
    }

    private IPosClosingAppService Closings => GetRequiredService<IPosClosingAppService>();

    private Task<PosInvoiceDto> SellAsync(
        Shift shift, Guid customerId, decimal net, decimal tax, params (string Mode, decimal Amount)[] tenders) =>
        WithUnitOfWorkAsync(() => GetRequiredService<IPosAppService>().CompleteSaleAsync(new CreatePosInvoiceDto
        {
            CompanyId = shift.CompanyId,
            CustomerId = customerId,
            PosProfileId = shift.ProfileId,
            Items = { new PosLineItemDto { ItemId = shift.ItemId, Description = "Tea", Quantity = 1, UnitPrice = net, TaxAmount = tax } },
            Payments = tenders.Select(t => new PosTenderDto { ModeName = t.Mode, Amount = t.Amount }).ToList(),
        }));

    private Task<PosClosingDto> CreateClosingAsync(Shift shift) => WithUnitOfWorkAsync(async () =>
    {
        var invoices = await Closings.GetUnconsolidatedInvoicesAsync(shift.OpeningId);
        var expected = await Closings.CalculateExpectedAmountsAsync(shift.OpeningId);
        return await Closings.CreateAsync(new CreatePosClosingDto
        {
            CompanyId = shift.CompanyId,
            PosProfileId = shift.ProfileId,
            PosOpeningEntryId = shift.OpeningId,
            UserId = shift.CashierId,
            Invoices = invoices.Select(i => new CreatePosClosingInvoiceDto
            {
                PosInvoiceId = i.PosInvoiceId, InvoiceNumber = i.InvoiceNumber, GrandTotal = i.GrandTotal,
            }).ToList(),
            Payments = expected.Select(e => new CreatePosClosingPaymentDto
            {
                ModeOfPaymentId = e.ModeOfPaymentId, ModeName = e.ModeName,
                ExpectedAmount = e.ExpectedAmount, ClosingAmount = e.ExpectedAmount,
            }).ToList(),
        });
    });

    private async Task<PosClosingDto> CloseAsync(Shift shift)
    {
        var draft = await CreateClosingAsync(shift);
        return await WithUnitOfWorkAsync(() => Closings.SubmitAsync(draft.Id));
    }

    /// <summary>Debit-minus-credit balance per account over every posted journal of the company.</summary>
    private Task<Dictionary<Guid, decimal>> BalancesAsync(Shift shift) => WithUnitOfWorkAsync(async () =>
    {
        var journals = (await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines))
            .Where(j => j.CompanyId == shift.CompanyId && j.Status == DocumentStatus.Posted)
            .ToList();
        var lines = journals.SelectMany(j => j.Lines).ToList();
        return new[] { shift.Receivable, shift.Income, shift.Tax, shift.CashAccount, shift.CardAccount }
            .ToDictionary(a => a, a => lines.Where(l => l.AccountId == a).Sum(l => l.IsDebit ? l.Amount : -l.Amount));
    });

    private Task<Shift> OpenShiftAsync(string invoiceType, bool cardAccountConfigured = true) => WithUnitOfWorkAsync(async () =>
    {
        var companies = GetRequiredService<IRepository<Company, Guid>>();
        var company = await companies.InsertAsync(new Company(Guid.NewGuid(), $"POS Shift {Guid.NewGuid():N}"), autoSave: true);

        async Task<Guid> Account(string code, AccountType type) =>
            (await GetRequiredService<IRepository<Account, Guid>>().InsertAsync(
                new Account(Guid.NewGuid(), company.Id, code, code, type), autoSave: true)).Id;
        var receivable = await Account("1130", AccountType.Asset);
        var income = await Account("4000", AccountType.Revenue);
        var tax = await Account("2200", AccountType.Liability);
        var cash = await Account("1110", AccountType.Asset);
        var card = await Account("1120", AccountType.Asset);

        var costCenter = await GetRequiredService<IRepository<CostCenter, Guid>>().InsertAsync(
            new CostCenter(Guid.NewGuid(), company.Id, "Main"), autoSave: true);
        company.DefaultReceivableAccountId = receivable;
        company.DefaultIncomeAccountId = income;
        company.DefaultCostCenterId = costCenter.Id;
        await companies.UpdateAsync(company, autoSave: true);

        await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, "FY", DateTime.UtcNow.Date.AddYears(-1), DateTime.UtcNow.Date.AddYears(1)), autoSave: true);
        var rules = GetRequiredService<IRepository<AccountingRule, Guid>>();
        await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, "DR AR", "SalesInvoice", true,
            AccountSource.CustomerReceivable, AmountSource.GrandTotal) { SortOrder = 1 }, autoSave: true);
        await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, "CR Income", "SalesInvoice", false,
            AccountSource.ItemIncome, AmountSource.NetTotal) { SortOrder = 2 }, autoSave: true);
        await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, "CR Tax", "SalesInvoice", false,
            AccountSource.FixedAccount, AmountSource.TaxAmount) { SortOrder = 3, FixedAccountId = tax }, autoSave: true);

        var series = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "POS", "POS", "POS-"), autoSave: true);
        await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "SI", "SalesInvoice", "SI-"), autoSave: true);

        var customers = GetRequiredService<IRepository<Customer, Guid>>();
        var customerA = await customers.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Walk-in"), autoSave: true);
        var customerB = await customers.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Member"), autoSave: true);
        var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
            new Item(Guid.NewGuid(), company.Id, "TEA", "Tea", ItemType.Service) { MaintainStock = false }, autoSave: true);
        var warehouse = await GetRequiredService<IRepository<Warehouse, Guid>>().InsertAsync(
            new Warehouse(Guid.NewGuid(), company.Id, "Counter"), autoSave: true);

        // Modes are shared masters, so reuse seeded ones and set accounts on the profile where possible.
        var modes = GetRequiredService<IRepository<ModeOfPayment, Guid>>();
        async Task<ModeOfPayment> Mode(string name, string type, Guid? account)
        {
            var mode = await modes.FindAsync(m => m.Name == name)
                ?? await modes.InsertAsync(new ModeOfPayment(Guid.NewGuid(), name, type), autoSave: true);
            mode.DefaultAccountId = account;
            return await modes.UpdateAsync(mode, autoSave: true);
        }
        var cashMode = await Mode("Cash", "Cash", null);
        var cardMode = await Mode("Card", "Bank", cardAccountConfigured ? card : null);

        var profile = new PosProfile(Guid.NewGuid(), company.Id, "Counter 1", warehouse.Id) { InvoiceType = invoiceType };
        profile.AddPaymentMethod(new PosProfilePaymentMethod(Guid.NewGuid(), profile.Id, cashMode.Id, cash));
        await GetRequiredService<IRepository<PosProfile, Guid>>().InsertAsync(profile, autoSave: true);

        var opening = new PosOpeningEntry(Guid.NewGuid(), company.Id, profile.Id, Guid.NewGuid(), openingTime: DateTime.UtcNow.Date);
        opening.AddOpeningBalance(cashMode.Id, "Cash", 500m);
        await GetRequiredService<IRepository<PosOpeningEntry, Guid>>().InsertAsync(opening, autoSave: true);

        return new Shift(company.Id, profile.Id, opening.Id, opening.UserId, item.Id, customerA.Id, customerB.Id,
            cashMode.Id, cardMode.Id, receivable, income, tax, cash, card);
    });
}
