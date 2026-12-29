using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Shared;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.HumanResources;

public abstract class PayrollAndSalarySlipParityTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task PayrollAppService_ListFilters_BankEntryGuards_ClosedPeriod_AndLoanDto()
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var periodRepo = GetRequiredService<IRepository<AccountingPeriod, Guid>>();
        var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var empRepo = GetRequiredService<IRepository<Employee, Guid>>();
        var loanRepo = GetRequiredService<IRepository<Loan, Guid>>();
        var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();
        var payrollService = GetRequiredService<IPayrollAppService>();
        var slipService = GetRequiredService<ISalarySlipAppService>();

        var year = DateTime.UtcNow.Year;
        const int month = 7;
        var postingDate = new DateTime(year, month, DateTime.DaysInMonth(year, month));

        Guid companyId = Guid.Empty, bankAccId = Guid.Empty, empId = Guid.Empty, loanId = Guid.Empty;
        Guid periodId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Payroll Parity Co"), autoSave: true);
            companyId = company.Id;

            await fyRepo.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{year}-PP",
                new DateTime(year, 1, 1), new DateTime(year, 12, 31)), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "Payroll PP", "Payroll", "PAY-PP-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "JE PP", "JE", "JE-PP-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "JournalEntry PP", "JournalEntry", "JEP-PP-"), autoSave: true);

            var expAcc = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "5190", "Salary Expense", AccountType.Expense), autoSave: true);
            var payAcc = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "2190", "Salary Payable", AccountType.Liability)
            {
                AccountSubType = AccountSubType.AccountsPayable,
            }, autoSave: true);
            var bankAcc = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1190", "Maybank Payroll", AccountType.Asset)
            {
                AccountSubType = AccountSubType.BankAccount,
            }, autoSave: true);
            bankAccId = bankAcc.Id;

            company.DefaultExpenseAccountId = expAcc.Id;
            company.DefaultPayableAccountId = payAcc.Id;
            await companyRepo.UpdateAsync(company, autoSave: true);

            var emp = await empRepo.InsertAsync(new Employee(Guid.NewGuid(), company.Id, "EMP-PP-1", "Aisha")
            {
                LastName = "Rahman",
                BasicSalary = 5000m,
                Status = EmploymentStatus.Active,
            }, autoSave: true);
            empId = emp.Id;

            var loan = new Loan(Guid.NewGuid(), company.Id, emp.Id, "LN-PP-1",
                LoanType.TermLoan, InterestCalculationMethod.FlatRate,
                loanAmount: 1000m, annualInterestRate: 0m, tenureMonths: 2)
            {
                LoanAccountId = payAcc.Id,
            };
            loan.Sanction();
            loan.Disburse(postingDate.AddMonths(-1), postingDate);
            await loanRepo.InsertAsync(loan, autoSave: true);
            loanId = loan.Id;
        });

        // 1. Create payroll -> LoanDeduction & LoanId exposed on DTO; SalarySlip exposes PayrollEntryId + working days
        var created = await payrollService.CreateAsync(new CreatePayrollEntryDto
        {
            CompanyId = companyId,
            Year = year,
            Month = month,
        });
        created.Lines.Count.ShouldBe(1);
        created.Lines[0].LoanDeduction.ShouldBe(500m);
        created.Lines[0].LoanId.ShouldBe(loanId);

        var slips = await slipService.GetListAsync(new CompanyFilteredPagedRequestDto
        {
            CompanyId = companyId,
            MaxResultCount = 10,
        });
        slips.Items.Count.ShouldBe(1);
        slips.Items[0].PayrollEntryId.ShouldBe(created.Id);
        slips.Items[0].TotalWorkingDays.ShouldBe(DateTime.DaysInMonth(year, month));
        slips.Items[0].PaymentDays.ShouldBe(DateTime.DaysInMonth(year, month));

        // 2. GetListAsync honors Filter and Status
        var byNumber = await payrollService.GetListAsync(new GetPayrollListDto
        {
            CompanyId = companyId,
            Filter = created.PayrollNumber.ToLowerInvariant(),
            Status = "Draft",
            MaxResultCount = 10,
        });
        byNumber.TotalCount.ShouldBe(1);

        var wrongStatus = await payrollService.GetListAsync(new GetPayrollListDto
        {
            CompanyId = companyId,
            Status = "Submitted",
            MaxResultCount = 10,
        });
        wrongStatus.TotalCount.ShouldBe(0);

        // 3. Closed AccountingPeriod blocks SubmitAsync
        await WithUnitOfWorkAsync(async () =>
        {
            var period = new AccountingPeriod(Guid.NewGuid(), companyId, "Closed PP",
                new DateTime(year, month, 1), postingDate);
            period.CloseDocumentType("PayrollEntry");
            period.CloseDocumentType("JournalEntry");
            await periodRepo.InsertAsync(period, autoSave: true);
            periodId = period.Id;
        });

        var submitClosedEx = await Should.ThrowAsync<BusinessException>(() => payrollService.SubmitAsync(created.Id));
        submitClosedEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);

        // Reopen PayrollEntry only -> SubmitAsync succeeds, CreateBankEntryAsync still blocked by closed JournalEntry period
        await WithUnitOfWorkAsync(async () =>
        {
            var p = await periodRepo.GetAsync(periodId);
            p.ReopenDocumentType("PayrollEntry");
            await periodRepo.UpdateAsync(p, autoSave: true);
        });

        var submitted = await payrollService.SubmitAsync(created.Id);
        submitted.Status.ShouldBe("Submitted");

        var bankClosedEx = await Should.ThrowAsync<BusinessException>(() => payrollService.CreateBankEntryAsync(
            new CreatePayrollBankEntryDto
            {
                PayrollEntryId = created.Id,
                BankAccountId = bankAccId,
                PaymentDate = postingDate,
                ReferenceNumber = "IBG-2026-07",
            }));
        bankClosedEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);

        // Reopen JournalEntry -> CreateBankEntryAsync succeeds and persists ReferenceNumber
        await WithUnitOfWorkAsync(async () =>
        {
            var p = await periodRepo.GetAsync(periodId);
            p.ReopenDocumentType("JournalEntry");
            await periodRepo.UpdateAsync(p, autoSave: true);
        });

        var bankResult = await payrollService.CreateBankEntryAsync(new CreatePayrollBankEntryDto
        {
            PayrollEntryId = created.Id,
            BankAccountId = bankAccId,
            PaymentDate = postingDate,
            ReferenceNumber = "IBG-2026-07",
        });
        bankResult.TotalAmount.ShouldBe(submitted.TotalNetSalary);

        await WithUnitOfWorkAsync(async () =>
        {
            var bankJe = await jeRepo.GetAsync(bankResult.JournalEntryId);
            bankJe.ReferenceNumber.ShouldBe("IBG-2026-07");
            bankJe.Narration!.ShouldContain("IBG-2026-07");
        });

        // 4. Duplicate CreateBankEntryAsync blocked
        var dupBankEx = await Should.ThrowAsync<BusinessException>(() => payrollService.CreateBankEntryAsync(
            new CreatePayrollBankEntryDto
            {
                PayrollEntryId = created.Id,
                BankAccountId = bankAccId,
                PaymentDate = postingDate,
            }));
        dupBankEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 5. CancelAsync blocked while active Bank Entry exists
        var cancelBlockedEx = await Should.ThrowAsync<BusinessException>(() => payrollService.CancelAsync(created.Id));
        cancelBlockedEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Post & cancel the bank entry JE -> now closed PayrollEntry period still blocks cancel, then reopening allows cancel
        await WithUnitOfWorkAsync(async () =>
        {
            var bankJe = await jeRepo.GetAsync(bankResult.JournalEntryId);
            bankJe.Post();
            bankJe.Cancel();
            await jeRepo.UpdateAsync(bankJe, autoSave: true);

            var p = await periodRepo.GetAsync(periodId);
            p.CloseDocumentType("PayrollEntry");
            await periodRepo.UpdateAsync(p, autoSave: true);
        });

        var cancelClosedEx = await Should.ThrowAsync<BusinessException>(() => payrollService.CancelAsync(created.Id));
        cancelClosedEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);

        await WithUnitOfWorkAsync(async () =>
        {
            var p = await periodRepo.GetAsync(periodId);
            p.ReopenDocumentType("PayrollEntry");
            await periodRepo.UpdateAsync(p, autoSave: true);
        });

        var cancelled = await payrollService.CancelAsync(created.Id);
        cancelled.Status.ShouldBe("Cancelled");
    }

    [Fact]
    public async Task SalarySlipAppService_ValidatesDaysNegativeAmountsOverlapAndClosedPeriod()
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var periodRepo = GetRequiredService<IRepository<AccountingPeriod, Guid>>();
        var empRepo = GetRequiredService<IRepository<Employee, Guid>>();
        var slipService = GetRequiredService<ISalarySlipAppService>();

        var year = DateTime.UtcNow.Year;
        var startDate = new DateTime(year, 5, 1);
        var endDate = new DateTime(year, 5, 31);
        Guid companyId = Guid.Empty, empId = Guid.Empty, periodId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Slip Parity Co"), autoSave: true);
            companyId = company.Id;
            await fyRepo.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{year}-SP",
                new DateTime(year, 1, 1), new DateTime(year, 12, 31)), autoSave: true);
            var emp = await empRepo.InsertAsync(new Employee(Guid.NewGuid(), company.Id, "EMP-SP-1", "Farah"), autoSave: true);
            empId = emp.Id;
        });

        // Negative working days rejected
        await Should.ThrowAsync<BusinessException>(() => slipService.CreateAsync(new CreateSalarySlipDto
        {
            CompanyId = companyId,
            EmployeeId = empId,
            StartDate = startDate,
            EndDate = endDate,
            PostingDate = endDate,
            TotalWorkingDays = -1,
            PaymentDays = 0,
        }));

        // PaymentDays > TotalWorkingDays rejected
        await Should.ThrowAsync<BusinessException>(() => slipService.CreateAsync(new CreateSalarySlipDto
        {
            CompanyId = companyId,
            EmployeeId = empId,
            StartDate = startDate,
            EndDate = endDate,
            PostingDate = endDate,
            TotalWorkingDays = 20,
            PaymentDays = 25,
        }));

        // Negative earning amount rejected
        await Should.ThrowAsync<BusinessException>(() => slipService.CreateAsync(new CreateSalarySlipDto
        {
            CompanyId = companyId,
            EmployeeId = empId,
            StartDate = startDate,
            EndDate = endDate,
            PostingDate = endDate,
            TotalWorkingDays = 22,
            PaymentDays = 22,
            Earnings = new List<SalarySlipComponentInputDto>
            {
                new() { SalaryComponentId = Guid.NewGuid(), ComponentName = "Basic", Amount = -100m },
            },
        }));

        // Valid slip round-trips TotalWorkingDays / PaymentDays / LeavesWithoutPay
        var slip = await slipService.CreateAsync(new CreateSalarySlipDto
        {
            CompanyId = companyId,
            EmployeeId = empId,
            StartDate = startDate,
            EndDate = endDate,
            PostingDate = endDate,
            TotalWorkingDays = 22,
            PaymentDays = 20,
            LeavesWithoutPay = 2,
            Earnings = new List<SalarySlipComponentInputDto>
            {
                new() { SalaryComponentId = Guid.NewGuid(), ComponentName = "Basic", Amount = 4000m },
            },
        });

        var loaded = await slipService.GetAsync(slip.Id);
        loaded.TotalWorkingDays.ShouldBe(22);
        loaded.PaymentDays.ShouldBe(20);
        loaded.LeavesWithoutPay.ShouldBe(2);

        // Overlapping slip for same employee rejected
        var overlapEx = await Should.ThrowAsync<BusinessException>(() => slipService.CreateAsync(new CreateSalarySlipDto
        {
            CompanyId = companyId,
            EmployeeId = empId,
            StartDate = startDate.AddDays(15),
            EndDate = endDate.AddDays(15),
            PostingDate = endDate,
            TotalWorkingDays = 22,
            PaymentDays = 22,
        }));
        overlapEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Closed AccountingPeriod blocks SubmitAsync and CancelAsync
        await WithUnitOfWorkAsync(async () =>
        {
            var period = new AccountingPeriod(Guid.NewGuid(), companyId, "Closed Slip Period", startDate, endDate);
            period.CloseDocumentType("SalarySlip");
            await periodRepo.InsertAsync(period, autoSave: true);
            periodId = period.Id;
        });

        var subClosedEx = await Should.ThrowAsync<BusinessException>(() => slipService.SubmitAsync(slip.Id));
        subClosedEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);

        await WithUnitOfWorkAsync(async () =>
        {
            var p = await periodRepo.GetAsync(periodId);
            p.ReopenDocumentType("SalarySlip");
            await periodRepo.UpdateAsync(p, autoSave: true);
        });

        await slipService.SubmitAsync(slip.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var p = await periodRepo.GetAsync(periodId);
            p.CloseDocumentType("SalarySlip");
            await periodRepo.UpdateAsync(p, autoSave: true);
        });

        var cancelClosedEx = await Should.ThrowAsync<BusinessException>(() => slipService.CancelAsync(slip.Id));
        cancelClosedEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);

        await WithUnitOfWorkAsync(async () =>
        {
            var p = await periodRepo.GetAsync(periodId);
            p.ReopenDocumentType("SalarySlip");
            await periodRepo.UpdateAsync(p, autoSave: true);
        });

        await slipService.CancelAsync(slip.Id);

        // After cancelling original slip, re-creating slip for same period succeeds
        var recreated = await slipService.CreateAsync(new CreateSalarySlipDto
        {
            CompanyId = companyId,
            EmployeeId = empId,
            StartDate = startDate,
            EndDate = endDate,
            PostingDate = endDate,
            TotalWorkingDays = 22,
            PaymentDays = 22,
        });
        recreated.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task PayrollSubmitAndCancel_SyncsLoanSchedulePaidFlags_AndSplitsInterestIncomeInGl()
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var empRepo = GetRequiredService<IRepository<Employee, Guid>>();
        var loanRepo = GetRequiredService<IRepository<Loan, Guid>>();
        var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();
        var payrollService = GetRequiredService<IPayrollAppService>();

        var year = DateTime.UtcNow.Year;
        const int month = 9;
        var postingDate = new DateTime(year, month, DateTime.DaysInMonth(year, month));

        Guid companyId = Guid.Empty, loanId = Guid.Empty, loanAccId = Guid.Empty, interestAccId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Payroll Loan Split Co"), autoSave: true);
            companyId = company.Id;

            await fyRepo.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{year}-LS",
                new DateTime(year, 1, 1), new DateTime(year, 12, 31)), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "Payroll LS", "Payroll", "PAY-LS-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "JE LS", "JournalEntry", "JELS-"), autoSave: true);

            var expAcc = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "5290", "Salary Expense", AccountType.Expense), autoSave: true);
            var payAcc = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "2290", "Salary Payable", AccountType.Liability)
            {
                AccountSubType = AccountSubType.AccountsPayable,
            }, autoSave: true);
            var loanAcc = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1290", "Employee Loan Receivable", AccountType.Asset), autoSave: true);
            var interestAcc = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "4290", "Loan Interest Income", AccountType.Revenue), autoSave: true);
            loanAccId = loanAcc.Id;
            interestAccId = interestAcc.Id;

            company.DefaultExpenseAccountId = expAcc.Id;
            company.DefaultPayableAccountId = payAcc.Id;
            await companyRepo.UpdateAsync(company, autoSave: true);

            var emp = await empRepo.InsertAsync(new Employee(Guid.NewGuid(), company.Id, "EMP-LS-1", "Farid")
            {
                LastName = "Zain",
                BasicSalary = 6000m,
                Status = EmploymentStatus.Active,
            }, autoSave: true);

            // 12% flat rate over 12 months on RM 1,200 -> EMI = 112 (100 principal + 12 interest)
            var loan = new Loan(Guid.NewGuid(), company.Id, emp.Id, "LN-LS-1",
                LoanType.TermLoan, InterestCalculationMethod.FlatRate,
                loanAmount: 1200m, annualInterestRate: 12m, tenureMonths: 12)
            {
                LoanAccountId = loanAcc.Id,
                InterestIncomeAccountId = interestAcc.Id,
            };
            loan.Sanction();
            loan.Disburse(postingDate.AddMonths(-1), postingDate);
            await loanRepo.InsertAsync(loan, autoSave: true);
            loanId = loan.Id;
        });

        var created = await payrollService.CreateAsync(new CreatePayrollEntryDto
        {
            CompanyId = companyId,
            Year = year,
            Month = month,
        });

        await payrollService.SubmitAsync(created.Id);

        // Verify GL splits loan EMI into CR Loan Receivable (principal) + CR Interest Income (interest)
        await WithUnitOfWorkAsync(async () =>
        {
            var je = (await jeRepo.WithDetailsAsync(j => j.Lines))
                .First(j => j.ReferenceType == "PayrollEntry" && j.ReferenceId == created.Id);
            je.TotalDebit.ShouldBe(je.TotalCredit);
            je.Lines.ShouldContain(l => l.AccountId == loanAccId && !l.IsDebit && l.Amount > 0m);
            je.Lines.ShouldContain(l => l.AccountId == interestAccId && !l.IsDebit && l.Amount > 0m);

            var loan = (await loanRepo.WithDetailsAsync(l => l.RepaymentSchedule)).First(l => l.Id == loanId);
            loan.RepaymentSchedule.OrderBy(s => s.InstallmentNumber).First().IsPaid.ShouldBeTrue();
        });

        // Cancel payroll -> schedule installment IsPaid reverts back to false
        await payrollService.CancelAsync(created.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var loan = (await loanRepo.WithDetailsAsync(l => l.RepaymentSchedule)).First(l => l.Id == loanId);
            loan.TotalPrincipalRepaid.ShouldBe(0m);
            loan.RepaymentSchedule.All(s => !s.IsPaid).ShouldBeTrue();
        });
    }
}
