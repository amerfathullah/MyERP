using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.HumanResources;

/// <summary>
/// End-to-end integration tests for Expense Claim and Employee Loan workflows + GL posting:
/// - ExpenseClaim CreateAsync persists ExpenseAccountId/PayableAccountId &amp; auto-resolves EmployeeName
/// - ReimburseAsync resolves DefaultBankAccountId when Guid.Empty, refuses self-offsetting DR Bank/CR Bank
/// - Loan DisburseAsync defaults blank RepaymentStartDate &amp; posts DR Loan / CR Bank GL
/// - Loan RecordRepaymentAsync rejects zero amount, splits EMI, marks schedule IsPaid, posts DR Bank / CR Loan / CR Interest
/// - Loan CancelAsync reverses disbursement GL when disbursed with zero repayments
/// </summary>
public abstract class ExpenseClaimAndLoanFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private IExpenseClaimAppService ExpenseClaims => GetRequiredService<IExpenseClaimAppService>();
    private ILoanAppService Loans => GetRequiredService<ILoanAppService>();
    private IRepository<Company, Guid> CompanyRepo => GetRequiredService<IRepository<Company, Guid>>();
    private IRepository<FiscalYear, Guid> FiscalYearRepo => GetRequiredService<IRepository<FiscalYear, Guid>>();
    private IRepository<DocumentSeries, Guid> SeriesRepo => GetRequiredService<IRepository<DocumentSeries, Guid>>();
    private IRepository<Account, Guid> AccountRepo => GetRequiredService<IRepository<Account, Guid>>();
    private IRepository<CostCenter, Guid> CostCenterRepo => GetRequiredService<IRepository<CostCenter, Guid>>();
    private IRepository<Employee, Guid> EmployeeRepo => GetRequiredService<IRepository<Employee, Guid>>();
    private IRepository<JournalEntry, Guid> JeRepo => GetRequiredService<IRepository<JournalEntry, Guid>>();

    private sealed record Fixture(
        Company Company,
        Employee Employee,
        Account BankAccount,
        Account ExpenseAccount,
        Account LoanAccount,
        Account InterestIncomeAccount,
        CostCenter CostCenter);

    private async Task<Fixture> ProvisionAsync(string tag, bool setDefaultExpenseAccount = true)
    {
        var companyId = Guid.NewGuid();
        var year = MalaysiaTime.Today.Year;

        var cc = await CostCenterRepo.InsertAsync(
            new CostCenter(Guid.NewGuid(), companyId, $"HR CC {tag}"), autoSave: true);

        var bank = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"1110-{tag}", $"Main Bank {tag}", AccountType.Asset)
            {
                AccountSubType = AccountSubType.BankAccount,
            }, autoSave: true);

        var expense = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"5310-{tag}", $"Travel Expense {tag}", AccountType.Expense)
            {
                AccountSubType = AccountSubType.OperatingExpense,
            }, autoSave: true);

        var loanAcct = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"1250-{tag}", $"Employee Loans {tag}", AccountType.Asset)
            {
                AccountSubType = AccountSubType.CurrentAsset,
            }, autoSave: true);

        var interestAcct = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"4210-{tag}", $"Loan Interest Income {tag}", AccountType.Revenue)
            {
                AccountSubType = AccountSubType.OtherIncome,
            }, autoSave: true);

        var company = await CompanyRepo.InsertAsync(new Company(companyId, $"HR Flow Co {tag}")
        {
            ShortName = tag,
            CurrencyCode = "MYR",
            DefaultBankAccountId = bank.Id,
            DefaultExpenseAccountId = setDefaultExpenseAccount ? expense.Id : null,
            DefaultCostCenterId = cc.Id,
        }, autoSave: true);

        await FiscalYearRepo.InsertAsync(new FiscalYear(
            Guid.NewGuid(), companyId, $"FY{year}-{tag}",
            new DateTime(year, 1, 1), new DateTime(year, 12, 31)), autoSave: true);

        await SeriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), companyId, $"PE-{tag}", "PaymentEntry", $"PE-{tag}-"), autoSave: true);
        await SeriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), companyId, $"JE-{tag}", "JE", $"JE-{tag}-"), autoSave: true);
        await SeriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), companyId, $"LOAN-{tag}", "LOAN", $"LN-{tag}-"), autoSave: true);

        var emp = await EmployeeRepo.InsertAsync(
            new Employee(Guid.NewGuid(), companyId, $"EMP-{tag}", "Aisyah") { LastName = "Rahman" },
            autoSave: true);

        return new Fixture(company, emp, bank, expense, loanAcct, interestAcct, cc);
    }

    [Fact]
    public async Task ExpenseClaim_PersistsAccounts_AutoFillsEmployeeName_AndNeverPostsSelfOffsettingBankGl()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("EC1", setDefaultExpenseAccount: false);
            var today = MalaysiaTime.Today;

            // 1. Claim WITHOUT any expense/payable account and company has no DefaultExpenseAccount -> must reject instead of DR Bank/CR Bank
            var noAcctClaim = await ExpenseClaims.CreateAsync(new CreateExpenseClaimDto
            {
                CompanyId = f.Company.Id,
                EmployeeId = f.Employee.Id,
                PostingDate = today,
                ExpenseType = "Travel",
                Expenses = [new CreateExpenseDetailDto { ExpenseDate = today, Description = "Grab", Amount = 50m }],
            });
            noAcctClaim.EmployeeName.ShouldBe("Aisyah Rahman");

            await ExpenseClaims.ApproveAsync(noAcctClaim.Id);
            await ExpenseClaims.SubmitAsync(noAcctClaim.Id);

            var badGlEx = await Should.ThrowAsync<BusinessException>(
                () => ExpenseClaims.ReimburseAsync(noAcctClaim.Id, f.BankAccount.Id));
            badGlEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            // 2. Claim WITH ExpenseAccountId on line -> Reimburse with Guid.Empty resolves DefaultBankAccountId & posts DR Expense / CR Bank
            var validClaim = await ExpenseClaims.CreateAsync(new CreateExpenseClaimDto
            {
                CompanyId = f.Company.Id,
                EmployeeId = f.Employee.Id,
                PostingDate = today,
                ExpenseType = "Travel",
                Expenses =
                [
                    new CreateExpenseDetailDto
                    {
                        ExpenseDate = today,
                        Description = "Flight ticket",
                        Amount = 420m,
                        ExpenseAccountId = f.ExpenseAccount.Id,
                    },
                ],
            });
            validClaim.Expenses.Single().ExpenseAccountId.ShouldBe(f.ExpenseAccount.Id);

            await ExpenseClaims.ApproveAsync(validClaim.Id);
            await ExpenseClaims.SubmitAsync(validClaim.Id);

            var peId = await ExpenseClaims.ReimburseAsync(validClaim.Id, Guid.Empty);
            peId.ShouldNotBe(Guid.Empty);

            var je = (await JeRepo.GetQueryableAsync()).Single(j => j.ReferenceType == "PaymentEntry" && j.ReferenceId == peId);
            je.EntryNumber.ShouldNotBeNullOrWhiteSpace();
            je.TotalDebit.ShouldBe(420m);
            je.TotalCredit.ShouldBe(420m);
            je.Lines.Single(l => l.IsDebit).AccountId.ShouldBe(f.ExpenseAccount.Id);
            je.Lines.Single(l => l.IsDebit).CostCenterId.ShouldBe(f.CostCenter.Id);
            je.Lines.Single(l => !l.IsDebit).AccountId.ShouldBe(f.BankAccount.Id);
        });
    }

    [Fact]
    public async Task Loan_FullLifecycle_PostsDisbursementAndRepaymentGl_MarksSchedulePaid_AndReversesOnCancel()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("LN1");
            var disburseDate = new DateTime(MalaysiaTime.Today.Year, 2, 1);

            var created = await Loans.CreateAsync(new CreateLoanDto
            {
                CompanyId = f.Company.Id,
                EmployeeId = f.Employee.Id,
                LoanType = (int)LoanType.TermLoan,
                InterestMethod = (int)InterestCalculationMethod.FlatRate,
                LoanAmount = 12_000m,
                AnnualInterestRate = 6m,
                TenureMonths = 12,
                PenaltyRate = 2m,
                LoanAccountId = f.LoanAccount.Id,
                InterestIncomeAccountId = f.InterestIncomeAccount.Id,
            });
            created.EmployeeName.ShouldBe("Aisyah Rahman");
            created.PenaltyRate.ShouldBe(2m);
            created.LoanAccountId.ShouldBe(f.LoanAccount.Id);

            await Loans.SanctionAsync(created.Id);

            // Disburse with default (empty) RepaymentStartDate -> defaults to disbursementDate + 1 month (never year 0001)
            var disbursed = await Loans.DisburseAsync(created.Id, new DisburseLoanDto
            {
                DisbursementDate = disburseDate,
                RepaymentStartDate = default,
                PaymentAccountId = f.BankAccount.Id,
            });

            disbursed.Status.ShouldBe((int)LoanStatus.Disbursed);
            disbursed.RepaymentStartDate.ShouldBe(disburseDate.AddMonths(1));
            disbursed.Schedule.Length.ShouldBe(12);
            disbursed.Schedule[0].PaymentDate.Year.ShouldBe(MalaysiaTime.Today.Year);

            // Disbursement GL: DR LoanAccount 12,000 / CR BankAccount 12,000
            var disbJe = (await JeRepo.GetQueryableAsync())
                .Single(j => j.ReferenceType == "Loan" && j.ReferenceId == created.Id && j.ReversalOfId == null);
            disbJe.TotalDebit.ShouldBe(12_000m);
            disbJe.TotalCredit.ShouldBe(12_000m);
            disbJe.Lines.Single(l => l.IsDebit).AccountId.ShouldBe(f.LoanAccount.Id);
            disbJe.Lines.Single(l => !l.IsDebit).AccountId.ShouldBe(f.BankAccount.Id);

            // Zero repayment must be rejected
            await Should.ThrowAsync<BusinessException>(() => Loans.RecordRepaymentAsync(created.Id, new RecordRepaymentDto
            {
                TotalAmount = 0m,
            }));

            // Record first EMI repayment -> auto-splits principal + interest, marks 1st schedule row paid, posts GL
            var afterRepayment = await Loans.RecordRepaymentAsync(created.Id, new RecordRepaymentDto
            {
                PaymentDate = disburseDate.AddMonths(1),
                TotalAmount = disbursed.Emi,
                PaymentAccountId = f.BankAccount.Id,
            });

            afterRepayment.Status.ShouldBe((int)LoanStatus.PartiallyRepaid);
            afterRepayment.TotalPrincipalRepaid.ShouldBeGreaterThan(0m);
            afterRepayment.TotalInterestCharged.ShouldBeGreaterThan(0m);
            afterRepayment.Schedule[0].IsPaid.ShouldBeTrue();

            var repayJe = (await JeRepo.GetQueryableAsync())
                .Single(j => j.ReferenceType == "LoanRepayment" && j.ReferenceId == created.Id);
            repayJe.TotalDebit.ShouldBe(repayJe.TotalCredit);
            repayJe.TotalDebit.ShouldBe(disbursed.Emi);
            repayJe.Lines.Single(l => l.IsDebit).AccountId.ShouldBe(f.BankAccount.Id);
            repayJe.Lines.ShouldContain(l => !l.IsDebit && l.AccountId == f.LoanAccount.Id);
            repayJe.Lines.ShouldContain(l => !l.IsDebit && l.AccountId == f.InterestIncomeAccount.Id);

            // Second loan: disburse then cancel with 0 repayments -> disbursement GL is reversed
            var loan2 = await Loans.CreateAsync(new CreateLoanDto
            {
                CompanyId = f.Company.Id,
                EmployeeId = f.Employee.Id,
                LoanType = (int)LoanType.TermLoan,
                InterestMethod = (int)InterestCalculationMethod.DiminishingBalance,
                LoanAmount = 5_000m,
                AnnualInterestRate = 0m,
                TenureMonths = 5,
                LoanAccountId = f.LoanAccount.Id,
            });
            await Loans.SanctionAsync(loan2.Id);
            await Loans.DisburseAsync(loan2.Id, new DisburseLoanDto
            {
                DisbursementDate = disburseDate,
                RepaymentStartDate = disburseDate.AddMonths(1),
                PaymentAccountId = f.BankAccount.Id,
            });

            var cancelled = await Loans.CancelAsync(loan2.Id);
            cancelled.Status.ShouldBe((int)LoanStatus.Cancelled);

            var revJe = (await JeRepo.GetQueryableAsync())
                .Single(j => j.ReferenceType == "Loan" && j.ReferenceId == loan2.Id && j.ReversalOfId != null);
            revJe.VoucherType.ShouldBe(JournalEntryVoucherType.Reversal);
            revJe.TotalDebit.ShouldBe(5_000m);
            revJe.Lines.Single(l => l.IsDebit).AccountId.ShouldBe(f.BankAccount.Id);
            revJe.Lines.Single(l => !l.IsDebit).AccountId.ShouldBe(f.LoanAccount.Id);
        });
    }
}
