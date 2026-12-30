using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Shared;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Accounting;

/// <summary>
/// End-to-end Period Closing Voucher flow tests covering:
/// - VoucherNumber generation, TransactionDate default, and ClosingAccountName population
/// - Persisting PCV Entries and TotalClosingAmount when closing P&amp;L accounts
/// - Balanced closing JournalEntry + cancellation reversal and status guard
/// </summary>
public abstract class PeriodClosingVoucherFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task CreateSubmitAndCancel_PopulatesVoucherNumberEntriesTotalAndClosingAccountName()
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();
        var pcvAppService = GetRequiredService<IPeriodClosingVoucherAppService>();

        // Cancelling posts today, so today must be in the closed year
        var year = MalaysiaTime.Today.Year;
        var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "PCV Flow Co"), autoSave: true);
        var fy = await fyRepo.InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, $"FY{year}-Flow", new DateTime(year, 1, 1), new DateTime(year, 12, 31)),
            autoSave: true);

        var cashAccount = await accountRepo.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "1100-PCV", "Cash", AccountType.Asset), autoSave: true);
        var revenueAccount = await accountRepo.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "4100-PCV", "Service Revenue", AccountType.Revenue), autoSave: true);
        var expenseAccount = await accountRepo.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "5100-PCV", "Operating Expense", AccountType.Expense), autoSave: true);
        var retainedEarnings = await accountRepo.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "3100-PCV", "Retained Earnings", AccountType.Equity), autoSave: true);

        // Post P&L activity: Revenue 1000, Expense 400 (net profit = 600)
        var revJe = new JournalEntry(Guid.NewGuid(), company.Id, fy.Id, new DateTime(year, 6, 15));
        revJe.AddLine(cashAccount.Id, 1000m, isDebit: true);
        revJe.AddLine(revenueAccount.Id, 1000m, isDebit: false);
        revJe.Post();
        await jeRepo.InsertAsync(revJe, autoSave: true);

        var expJe = new JournalEntry(Guid.NewGuid(), company.Id, fy.Id, new DateTime(year, 7, 20));
        expJe.AddLine(expenseAccount.Id, 400m, isDebit: true);
        expJe.AddLine(cashAccount.Id, 400m, isDebit: false);
        expJe.Post();
        await jeRepo.InsertAsync(expJe, autoSave: true);

        // Create PCV with default TransactionDate (omitted)
        var created = await pcvAppService.CreateAsync(new CreatePeriodClosingVoucherDto
        {
            CompanyId = company.Id,
            FiscalYearId = fy.Id,
            PostingDate = new DateTime(year, 12, 31),
            ClosingAccountId = retainedEarnings.Id,
            Remarks = $"FY{year} Close",
        });

        created.VoucherNumber.ShouldNotBeNullOrWhiteSpace();
        created.VoucherNumber!.ShouldStartWith($"PCV-{year}1231-");
        created.TransactionDate.Date.ShouldBe(new DateTime(year, 12, 31));
        created.ClosingAccountName.ShouldBe("3100-PCV - Retained Earnings");

        // Cancelling a Draft PCV must fail with InvalidStatusTransition
        var draftCancelEx = await Should.ThrowAsync<BusinessException>(() => pcvAppService.CancelAsync(created.Id));
        draftCancelEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Submit PCV: must persist 2 closing entries (1000 + 400 => TotalClosingAmount 1400)
        var submitted = await pcvAppService.SubmitAsync(created.Id);
        submitted.Status.ShouldBe((int)DocumentStatus.Submitted);
        submitted.EntryCount.ShouldBe(2);
        submitted.TotalClosingAmount.ShouldBe(1400m);
        submitted.ClosingAccountName.ShouldBe("3100-PCV - Retained Earnings");

        // GetAsync and GetListAsync preserve EntryCount, TotalClosingAmount, VoucherNumber, ClosingAccountName
        var fetched = await pcvAppService.GetAsync(created.Id);
        fetched.EntryCount.ShouldBe(2);
        fetched.TotalClosingAmount.ShouldBe(1400m);
        fetched.ClosingAccountName.ShouldBe("3100-PCV - Retained Earnings");

        var list = await pcvAppService.GetListAsync(new CompanyFilteredPagedRequestDto
        {
            CompanyId = company.Id,
            Filter = created.VoucherNumber,
            MaxResultCount = 20,
        });
        list.TotalCount.ShouldBe(1);
        list.Items[0].ClosingAccountName.ShouldBe("3100-PCV - Retained Earnings");

        // GL entries endpoint returns balanced closing lines (DR Revenue 1000, CR Expense 400, CR Retained Earnings 600)
        var glEntries = await pcvAppService.GetGlEntriesAsync(created.Id);
        glEntries.Length.ShouldBe(3);
        glEntries.Sum(e => e.Debit).ShouldBe(1000m);
        glEntries.Sum(e => e.Credit).ShouldBe(1000m);

        // Cancel PCV transitions to Cancelled (4)
        var cancelled = await pcvAppService.CancelAsync(created.Id);
        cancelled.Status.ShouldBe((int)DocumentStatus.Cancelled);
        cancelled.ClosingAccountName.ShouldBe("3100-PCV - Retained Earnings");
    }
}
