using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.HumanResources;
using MyERP.HumanResources.DomainServices;
using MyERP.HumanResources.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Authorization;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Batch 230 parity tests covering:
/// - ERPNext PR #72006: AccountAppService blocks Balance Sheet <-> P&amp;L Report Type change when a submitted
///   Period Closing Voucher has closing balances for the account or its descendants
/// - Open and date-only Fiscal Year resolution in PayrollAppService and OpeningBalanceAppService
/// </summary>
public class UpstreamBatch230ParityTests
{
    [Fact]
    public async Task AccountAppService_UpdateAsync_BlocksReportTypeChangeWhenClosedPeriodHasBalance_PR72006()
    {
        var companyId = Guid.NewGuid();
        var parentGroupId = Guid.NewGuid();
        var childLedgerId = Guid.NewGuid();
        var cleanLedgerId = Guid.NewGuid();
        var pcvId = Guid.NewGuid();

        var parentGroup = new Account(parentGroupId, companyId, "1000", "Current Assets", AccountType.Asset)
        {
            IsGroup = true,
        };
        var childLedger = new Account(childLedgerId, companyId, "1100", "Cash Ledger", AccountType.Asset)
        {
            ParentAccountId = parentGroupId,
        };
        var cleanLedger = new Account(cleanLedgerId, companyId, "1200", "Unused Asset", AccountType.Asset);
        var allAccounts = new List<Account> { parentGroup, childLedger, cleanLedger };

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetAsync(parentGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(parentGroup);
        accountRepo.GetAsync(childLedgerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(childLedger);
        accountRepo.GetAsync(cleanLedgerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cleanLedger);
        accountRepo.FindAsync(parentGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(parentGroup);
        accountRepo.GetQueryableAsync().Returns(Task.FromResult(allAccounts.AsQueryable()));
        accountRepo.UpdateAsync(Arg.Any<Account>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Account>()));

        var pcv = new PeriodClosingVoucher(
            pcvId, companyId, Guid.NewGuid(),
            new DateTime(2026, 12, 31), new DateTime(2026, 12, 31), Guid.NewGuid());
        pcv.Submit();

        var pcvRepo = Substitute.For<IRepository<PeriodClosingVoucher, Guid>>();
        pcvRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pcv }.AsQueryable()));

        var acb = new AccountClosingBalance(
            Guid.NewGuid(), companyId, childLedgerId, new DateTime(2026, 12, 31),
            period: "2026-12", debit: 500m, credit: 0m)
        {
            PeriodClosingVoucherId = pcvId,
        };
        var acbRepo = Substitute.For<IRepository<AccountClosingBalance, Guid>>();
        acbRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { acb }.AsQueryable()));

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<Account, AccountDto>(Arg.Any<Account>())
            .Returns(ci => new AccountDto { Id = ci.Arg<Account>().Id, AccountType = ci.Arg<Account>().AccountType });

        var authService = Substitute.For<IAbpAuthorizationService>();
        authService.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(AuthorizationResult.Success()));
        authService.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<IEnumerable<IAuthorizationRequirement>>())
            .Returns(Task.FromResult(AuthorizationResult.Success()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IAuthorizationService>().Returns(authService);
        lazy.LazyGetService<IRepository<PeriodClosingVoucher, Guid>>().Returns(pcvRepo);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);

        var svc = new AccountAppService(accountRepo, closingBalanceRepository: acbRepo) { LazyServiceProvider = lazy };

        // Changing direct ledger from Balance Sheet (Asset) to P&L (Expense) is blocked
        var directEx = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(childLedgerId, new CreateUpdateAccountDto
        {
            CompanyId = companyId,
            AccountCode = "1100",
            AccountName = "Cash Ledger",
            AccountType = AccountType.Expense,
            ParentAccountId = parentGroupId,
        }));
        directEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        directEx.Data["periodClosingVoucherId"].ShouldBe(pcvId);

        // Changing parent group from Balance Sheet to P&L is blocked because child has closing balance
        var parentEx = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(parentGroupId, new CreateUpdateAccountDto
        {
            CompanyId = companyId,
            AccountCode = "1000",
            AccountName = "Current Assets",
            AccountType = AccountType.Revenue,
            IsGroup = true,
        }));
        parentEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Changing within Balance Sheet (Asset -> Liability) is allowed even with closing balance
        var sameReportDto = await svc.UpdateAsync(childLedgerId, new CreateUpdateAccountDto
        {
            CompanyId = companyId,
            AccountCode = "1100",
            AccountName = "Cash Ledger",
            AccountType = AccountType.Liability,
            ParentAccountId = parentGroupId,
        });
        sameReportDto.AccountType.ShouldBe(AccountType.Liability);

        // Account with no closing balance in its subtree can change Report Type freely
        var cleanDto = await svc.UpdateAsync(cleanLedgerId, new CreateUpdateAccountDto
        {
            CompanyId = companyId,
            AccountCode = "1200",
            AccountName = "Unused Asset",
            AccountType = AccountType.Expense,
        });
        cleanDto.AccountType.ShouldBe(AccountType.Expense);
    }

    [Fact]
    public async Task PayrollAppService_CreateBankEntryAsync_RejectsClosedFiscalYear()
    {
        var companyId = Guid.NewGuid();
        var payrollId = Guid.NewGuid();
        var paymentDate = new DateTime(2026, 12, 31, 19, 0, 0);

        var entry = new PayrollEntry(
            payrollId, companyId, "PR-2026-12", 2026, 12, new DateTime(2026, 12, 31));
        entry.AddLine(Guid.NewGuid(), "Alice", 5000m, 0m, 0m, 0m, 0m, 0m, 0m, 0m);
        entry.Submit();

        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))
        {
            IsClosed = true,
        };

        var payrollRepo = Substitute.For<IRepository<PayrollEntry, Guid>>();
        payrollRepo.GetAsync(payrollId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(entry);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedFy }.AsQueryable()));

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<FiscalYear, Guid>>().Returns(fyRepo);
        lazy.LazyGetRequiredService<IDocumentNumberGenerator>().Returns(numGen);

        var svc = new PayrollAppService(
            payrollRepo,
            Substitute.For<IRepository<Employee, Guid>>(),
            Substitute.For<IRepository<SalarySlip, Guid>>(),
            Substitute.For<IRepository<SalaryComponent, Guid>>(),
            new PayrollEngine(Substitute.For<IRepository<ContributionRule, Guid>>()),
            numGen)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CreateBankEntryAsync(new CreatePayrollBankEntryDto
        {
            PayrollEntryId = payrollId,
            BankAccountId = Guid.NewGuid(),
            PaymentDate = paymentDate,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);
    }

    [Fact]
    public async Task OpeningBalanceAppService_CreateOpeningJournalEntry_RejectsClosedFiscalYear()
    {
        var companyId = Guid.NewGuid();
        var cashAcctId = Guid.NewGuid();
        var tempAcctId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 31, 16, 0, 0);

        var company = new Company(companyId, "Opening Co");
        var cashAcct = new Account(cashAcctId, companyId, "1010", "Cash", AccountType.Asset);
        var tempAcct = new Account(tempAcctId, companyId, "9999", "Temporary Opening", AccountType.Equity)
        {
            AccountSubType = AccountSubType.TemporaryOpening,
        };
        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))
        {
            IsClosed = true,
        };

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Account> { cashAcct }));
        accountRepo.FindAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Account?>(tempAcct));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedFy }.AsQueryable()));

        var svc = new OpeningBalanceAppService(
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntryLine, Guid>>(),
            accountRepo,
            companyRepo,
            fyRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!);

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CreateOpeningJournalEntryAsync(new CreateOpeningJournalEntryDto
        {
            CompanyId = companyId,
            PostingDate = postingDate,
            Lines = new List<OpeningJournalLineDto>
            {
                new() { AccountId = cashAcctId, Debit = 1000m, Credit = 0m },
            },
        }));
        ex.Code.ShouldBe("MyERP:02002");
    }
}
