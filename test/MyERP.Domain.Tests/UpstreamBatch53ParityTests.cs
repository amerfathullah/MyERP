using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.HumanResources.DomainServices;
using MyERP.HumanResources.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 53:
/// - PayrollPostingService rejects missing company DefaultExpenseAccountId/DefaultPayableAccountId
///   instead of falling back to Company.Id as a JournalEntryLine.AccountId.
/// - BudgetValidationService resolves company-scoped ItemDefault.ExpenseAccountId before Item.DefaultExpenseAccountId.
/// </summary>
public class UpstreamBatch53ParityTests
{
    private static (PayrollPostingService Service, IRepository<Company, Guid> CompanyRepo, Guid CompanyId) CreatePayrollPosting()
    {
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var loanRepo = Substitute.For<IRepository<Loan, Guid>>();
        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        var guidGen = Substitute.For<IGuidGenerator>();

        numberGen.GenerateAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<DateTime?>()).Returns("JE-2026-0001");
        guidGen.Create().Returns(_ => Guid.NewGuid());
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(Enumerable.Empty<FiscalYear>().AsQueryable()));

        var service = new PayrollPostingService(jeRepo, companyRepo, fyRepo, loanRepo, numberGen, guidGen);
        return (service, companyRepo, Guid.NewGuid());
    }

    [Fact]
    public async Task PayrollPosting_MissingDefaultExpenseAccount_ThrowsDefaultAccountNotConfigured()
    {
        var (service, companyRepo, companyId) = CreatePayrollPosting();
        companyRepo.GetAsync(companyId).Returns(new Company(companyId, "No Expense Co")
        {
            DefaultExpenseAccountId = null,
            DefaultPayableAccountId = Guid.NewGuid(),
        });

        var payroll = new PayrollEntry(Guid.NewGuid(), companyId, "PAY-001", 2026, 12, new DateTime(2026, 12, 1));
        payroll.AddLine(Guid.NewGuid(), "Alice", 4000m, 440m, 520m, 10m, 30m, 10m, 10m, 100m);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.PostPayrollAsync(payroll));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.DefaultAccountNotConfigured);
        ex.Data["accountType"]?.ToString().ShouldBe("DefaultExpenseAccount");
    }

    [Fact]
    public async Task PayrollPosting_MissingDefaultPayableAccount_ThrowsDefaultAccountNotConfigured()
    {
        var (service, companyRepo, companyId) = CreatePayrollPosting();
        companyRepo.GetAsync(companyId).Returns(new Company(companyId, "No Payable Co")
        {
            DefaultExpenseAccountId = Guid.NewGuid(),
            DefaultPayableAccountId = null,
        });

        var payroll = new PayrollEntry(Guid.NewGuid(), companyId, "PAY-002", 2026, 12, new DateTime(2026, 12, 1));
        payroll.AddLine(Guid.NewGuid(), "Bob", 4000m, 440m, 520m, 10m, 30m, 10m, 10m, 100m);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.PostPayrollAsync(payroll));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.DefaultAccountNotConfigured);
        ex.Data["accountType"]?.ToString().ShouldBe("DefaultPayableAccount");
    }

    [Fact]
    public async Task BudgetValidation_PurchaseOrderCommitments_PreferCompanyItemDefaultOverItemExpenseAccount()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var costCenterId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var globalItemExpenseAcc = Guid.NewGuid();
        var companyItemDefaultAcc = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var fy = new FiscalYear(fyId, companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var budget = new Budget(Guid.NewGuid(), companyId, fyId, "CostCenter", costCenterId)
        {
            ActionIfAnnualBudgetExceeded = BudgetAction.Stop,
            ActionIfAnnualBudgetExceededOnPo = BudgetAction.Stop,
            ApplicableOnCumulativeExpense = true,
            ActionIfAnnualExceededOnCumulativeExpense = BudgetAction.Stop,
        };
        budget.AddAccount(companyItemDefaultAcc, 1000m);
        budget.Submit();

        var po = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-001", new DateTime(2026, 6, 1));
        po.AddItem(itemId, "Office Supplies", 10m, 80m, 0m); // 800m already committed on PO
        po.Submit();

        var item = new Item(itemId, companyId, "ITEM-01", "Office Supplies", MyERP.Inventory.ItemType.Goods) { DefaultExpenseAccountId = globalItemExpenseAcc };
        var itemDefault = new ItemDefault(Guid.NewGuid(), itemId, companyId) { ExpenseAccountId = companyItemDefaultAcc };

        var budgetRepo = Substitute.For<IRepository<Budget, Guid>>();
        budgetRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { budget }.AsQueryable()));
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(Enumerable.Empty<JournalEntry>().AsQueryable()));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.FindAsync(fyId).Returns(fy);

        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { po }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var itemDefaultRepo = Substitute.For<IRepository<ItemDefault, Guid>>();
        itemDefaultRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { itemDefault }.AsQueryable()));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId).Returns(new Company(companyId, "Test Co"));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<PurchaseOrder, Guid>>().Returns(poRepo);
        lazy.LazyGetService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetService<IRepository<ItemDefault, Guid>>().Returns(itemDefaultRepo);
        lazy.LazyGetService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetService<IRepository<MaterialRequest, Guid>>().Returns((IRepository<MaterialRequest, Guid>?)null);

        var svc = new BudgetValidationService(budgetRepo, jeRepo, fyRepo)
        {
            LazyServiceProvider = lazy,
        };

        // 800m existing PO commitment (attributed via ItemDefault -> companyItemDefaultAcc) + 300m new = 1100m > 1000m budget -> Stop
        var ex = await Should.ThrowAsync<BusinessException>(() => svc.ValidateForPurchaseOrderAsync(
            companyId,
            fyId,
            new DateTime(2026, 6, 15),
            new[] { new BudgetCheckItem(companyItemDefaultAcc, 300m) },
            tenantId: null));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.BudgetExceeded);
    }
}
