using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Core.DomainServices;
using MyERP.HumanResources.DomainServices;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.HumanResources;

[Authorize(MyERPPermissions.Payroll.Default)]
public class PayrollAppService : ApplicationService, IPayrollAppService
{
    private readonly IRepository<PayrollEntry, Guid> _repository;
    private readonly IRepository<Employee, Guid> _employeeRepository;
    private readonly IRepository<SalarySlip, Guid> _salarySlipRepository;
    private readonly IRepository<SalaryComponent, Guid> _salaryComponentRepository;
    private readonly PayrollEngine _payrollEngine;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public PayrollAppService(
        IRepository<PayrollEntry, Guid> repository,
        IRepository<Employee, Guid> employeeRepository,
        IRepository<SalarySlip, Guid> salarySlipRepository,
        IRepository<SalaryComponent, Guid> salaryComponentRepository,
        PayrollEngine payrollEngine,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _employeeRepository = employeeRepository;
        _salarySlipRepository = salarySlipRepository;
        _salaryComponentRepository = salaryComponentRepository;
        _payrollEngine = payrollEngine;
        _numberGenerator = numberGenerator;
    }

    public async Task<PayrollEntryDto> GetAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        return ObjectMapper.Map<PayrollEntry, PayrollEntryDto>(entry);
    }

    public async Task<PagedResultDto<PayrollEntryDto>> GetListAsync(GetPayrollListDto input)
    {
        var queryable = await _repository.WithDetailsAsync();
        if (input.CompanyId.HasValue)
            queryable = queryable.Where(e => e.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<Core.DocumentStatus>(input.Status, true, out var status))
            queryable = queryable.Where(e => e.Status == status);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter.Trim().ToLower();
            queryable = queryable.Where(e => e.PayrollNumber.ToLower().Contains(filter));
        }
        var totalCount = await AsyncExecuter.CountAsync(queryable);

        var entries = await AsyncExecuter.ToListAsync(
            queryable.OrderByDescending(e => e.Year).ThenByDescending(e => e.Month)
                .Skip(input.SkipCount)
                .Take(input.MaxResultCount));

        return new PagedResultDto<PayrollEntryDto>(totalCount, entries.Select(x => ObjectMapper.Map<PayrollEntry, PayrollEntryDto>(x)).ToList());
    }

    [Authorize(MyERPPermissions.Payroll.Create)]
    public async Task<PayrollEntryDto> CreateAsync(CreatePayrollEntryDto input)
    {
        if (input.Month < 1 || input.Month > 12)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        var existingQ = await _repository.GetQueryableAsync();
        var alreadyExists = existingQ.Any(p => p.CompanyId == input.CompanyId && p.Year == input.Year && p.Month == input.Month && p.Status != Core.DocumentStatus.Cancelled);
        if (alreadyExists)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicatePayrollEntry)
                .WithData("year", input.Year)
                .WithData("month", input.Month);
        }

        var payrollNumber = await _numberGenerator.GenerateAsync("Payroll", input.CompanyId);
        var postingDate = new DateTime(input.Year, input.Month, DateTime.DaysInMonth(input.Year, input.Month));

        var entry = new PayrollEntry(
            GuidGenerator.Create(), input.CompanyId, payrollNumber,
            input.Year, input.Month, postingDate, CurrentTenant.Id);

        // Get all active employees for the company
        var employees = await _employeeRepository.GetListAsync(e =>
            e.CompanyId == input.CompanyId && e.Status == EmploymentStatus.Active);

        // Resolve standard Salary Components by name for the individual Salary Slips (best-effort;
        // SalarySlipComponent has no FK on SalaryComponentId, so a miss just falls back to Guid.Empty).
        var components = await _salaryComponentRepository.GetListAsync();
        Guid ComponentId(string name) => components
            .FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))?.Id ?? Guid.Empty;
        var basicSalaryComponentId = ComponentId("Basic Salary");
        var epfComponentId = ComponentId("EPF");
        var socsoComponentId = ComponentId("SOCSO");
        var eisComponentId = ComponentId("EIS");
        var pcbComponentId = ComponentId("PCB");
        var loanComponentId = ComponentId("Loan Repayment");

        var salarySlips = new List<SalarySlip>();
        var totalWorkingDays = DateTime.DaysInMonth(input.Year, input.Month);

        foreach (var employee in employees)
        {
            if (!employee.BasicSalary.HasValue || employee.BasicSalary.Value <= 0)
                continue;

            var age = employee.DateOfBirth.HasValue
                ? (int)((postingDate - employee.DateOfBirth.Value).TotalDays / 365.25)
                : 30;

            // Check for unpaid leave (LWP) and prorate salary
            var lwpService = LazyServiceProvider.LazyGetRequiredService<HumanResources.DomainServices.UnpaidLeaveProrationService>();
            var periodStart = new DateTime(input.Year, input.Month, 1);
            var periodEnd = new DateTime(input.Year, input.Month, DateTime.DaysInMonth(input.Year, input.Month));
            var unpaidDays = await lwpService.GetUnpaidLeaveDaysAsync(employee.Id, periodStart, periodEnd);
            var grossSalary = employee.BasicSalary.Value;

            if (unpaidDays > 0)
            {
                var (proratedGross, _, _) = UnpaidLeaveProrationService.CalculateProration(
                    grossSalary, unpaidDays, totalWorkingDays);
                grossSalary = proratedGross;
            }

            var context = new PayrollContext
            {
                EmployeeId = employee.Id,
                GrossSalary = grossSalary,
                PayrollDate = postingDate,
                EmployeeAge = age,
                Citizenship = employee.Citizenship,
            };

            var calc = await _payrollEngine.CalculateAsync(context);

            entry.AddLine(employee.Id, employee.FullName, calc.GrossSalary,
                calc.EpfEmployee, calc.EpfEmployer, calc.SocsoEmployee, calc.SocsoEmployer,
                calc.EisEmployee, calc.EisEmployer, calc.Pcb);

            // Auto-deduct loan EMI if employee has an active disbursed loan
            var loanRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.HumanResources.Entities.Loan, Guid>>();
            var loanQuery = await loanRepo.GetQueryableAsync();
            var activeLoan = loanQuery.FirstOrDefault(l =>
                l.EmployeeId == employee.Id
                && l.CompanyId == input.CompanyId
                && (l.Status == MyERP.HumanResources.LoanStatus.Disbursed
                    || l.Status == MyERP.HumanResources.LoanStatus.PartiallyRepaid)
                && (l.LoanAmount - l.TotalPrincipalRepaid) > 0);

            if (activeLoan != null && activeLoan.Emi > 0)
            {
                // Deduct the smaller of EMI or outstanding balance
                var emiDeduction = Math.Min(activeLoan.Emi, activeLoan.OutstandingBalance);
                var lastLine = entry.Lines.Last();
                lastLine.LoanDeduction = emiDeduction;
                lastLine.LoanId = activeLoan.Id;

                // AddLine's own RecalculateTotals() ran before LoanDeduction was set above, so
                // TotalNetSalary is still stale (too high, doesn't reflect the loan) until this
                // runs again — otherwise the accrual JE credits the wrong net-salary amount.
                entry.RecalculateTotals();
            }

            // Build the individual Salary Slip for this employee (payslip view, per ERPNext salary_slip).
            // Only the employee-side deductions are shown; employer contributions don't affect net pay.
            var payLine = entry.Lines.Last();
            var roundedUnpaidDays = Math.Max(0, (int)Math.Round(unpaidDays, MidpointRounding.AwayFromZero));
            var slip = new SalarySlip(GuidGenerator.Create(), input.CompanyId, employee.Id,
                periodStart, periodEnd, postingDate, CurrentTenant.Id)
            {
                EmployeeName = employee.FullName,
                PayrollEntryId = entry.Id,
                TotalWorkingDays = totalWorkingDays,
                PaymentDays = Math.Max(0, totalWorkingDays - roundedUnpaidDays),
                LeavesWithoutPay = roundedUnpaidDays,
            };
            slip.AddEarning(basicSalaryComponentId, "Basic Salary", payLine.GrossSalary);
            if (payLine.EpfEmployee > 0) slip.AddDeduction(epfComponentId, "EPF", payLine.EpfEmployee, isStatutory: true);
            if (payLine.SocsoEmployee > 0) slip.AddDeduction(socsoComponentId, "SOCSO", payLine.SocsoEmployee, isStatutory: true);
            if (payLine.EisEmployee > 0) slip.AddDeduction(eisComponentId, "EIS", payLine.EisEmployee, isStatutory: true);
            if (payLine.Pcb > 0) slip.AddDeduction(pcbComponentId, "PCB", payLine.Pcb, isStatutory: true);
            if (payLine.LoanDeduction > 0) slip.AddDeduction(loanComponentId, "Loan Repayment", payLine.LoanDeduction);
            salarySlips.Add(slip);
        }

        await _repository.InsertAsync(entry, autoSave: true);
        foreach (var slip in salarySlips)
            await _salarySlipRepository.InsertAsync(slip, autoSave: true);

        return ObjectMapper.Map<PayrollEntry, PayrollEntryDto>(entry);
    }

    [Authorize(MyERPPermissions.Payroll.Submit)]
    public async Task<PayrollEntryDto> SubmitAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);

        var postingOrchestrator = LazyServiceProvider.LazyGetService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        if (postingOrchestrator != null)
        {
            await postingOrchestrator.ValidatePostingPeriodAsync(entry.CompanyId, entry.PostingDate, "PayrollEntry");
        }

        entry.Submit();

        // Create payroll accounting entries (DR Expense, CR Payable per category)
        var postingService = LazyServiceProvider
            .LazyGetRequiredService<HumanResources.DomainServices.PayrollPostingService>();
        var journalEntryId = await postingService.PostPayrollAsync(entry);

        // Submit the linked Salary Slips (individual payslips) alongside the payroll run
        var slipsQuery = await _salarySlipRepository.GetQueryableAsync();
        foreach (var slip in slipsQuery.Where(s => s.PayrollEntryId == entry.Id && s.Status == Core.DocumentStatus.Draft).ToList())
        {
            slip.Submit();
            await _salarySlipRepository.UpdateAsync(slip);
        }

        // Record loan repayments for employees with EMI deductions (load RepaymentSchedule so IsPaid updates persist)
        var loanRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.HumanResources.Entities.Loan, Guid>>();
        var loanManager = LazyServiceProvider.LazyGetRequiredService<LoanManager>();
        var loanDetailsQuery = await loanRepo.WithDetailsAsync(l => l.RepaymentSchedule);
        foreach (var line in entry.Lines.Where(l => l.LoanId.HasValue && l.LoanDeduction > 0))
        {
            var loan = loanDetailsQuery.FirstOrDefault(l => l.Id == line.LoanId!.Value)
                ?? await loanRepo.GetAsync(line.LoanId!.Value);
            var (principalPortion, interestPortion) = loanManager.SplitRepayment(loan, line.LoanDeduction);

            loan.RecordRepayment(principalPortion, interestPortion);
            await loanRepo.UpdateAsync(loan);
        }

        await _repository.UpdateAsync(entry, autoSave: true);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PayrollEntry", entry.Id,
            "Submitted", entry.CompanyId,
            entry.PayrollNumber, "Draft", "Submitted", CurrentUser.Id,
            $"Payroll Entry {entry.PayrollNumber} ({entry.Month}/{entry.Year}) submitted", CurrentTenant.Id));

        return ObjectMapper.Map<PayrollEntry, PayrollEntryDto>(entry);
    }

    [Authorize(MyERPPermissions.Payroll.Cancel)]
    public async Task<PayrollEntryDto> CancelAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id, includeDetails: true);

        var postingOrchestrator = LazyServiceProvider.LazyGetService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        if (postingOrchestrator != null)
        {
            await postingOrchestrator.ValidatePostingPeriodAsync(entry.CompanyId, entry.PostingDate, "PayrollEntry");
        }

        // Per ERPNext payroll_entry.py: block cancellation while an active Bank Entry JE exists
        var jeRepo = LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.JournalEntry, Guid>>();
        if (jeRepo != null)
        {
            var jeQuery = await jeRepo.GetQueryableAsync();
            var activeBankEntry = jeQuery.FirstOrDefault(j =>
                j.ReferenceType == "PayrollEntry"
                && j.ReferenceId == entry.Id
                && j.VoucherType == Accounting.JournalEntryVoucherType.BankEntry
                && j.Status != Core.DocumentStatus.Cancelled);
            if (activeBankEntry != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot cancel Payroll Entry {entry.PayrollNumber} while Bank Entry {activeBankEntry.EntryNumber ?? activeBankEntry.Id.ToString()} is still active. Cancel the Bank Entry first.");
            }
        }

        // Enforce state transition BEFORE mutating loans, ledgers, or salary slips
        entry.Cancel();

        // Reverse loan repayments using exact pre-repayment split (reopens FullyRepaid loans & unmarks schedule installments)
        var loanRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.HumanResources.Entities.Loan, Guid>>();
        var loanManager = LazyServiceProvider.LazyGetRequiredService<LoanManager>();
        var loanDetailsQuery = await loanRepo.WithDetailsAsync(l => l.RepaymentSchedule);
        foreach (var line in entry.Lines.Where(l => l.LoanId.HasValue && l.LoanDeduction > 0))
        {
            var loan = loanDetailsQuery.FirstOrDefault(l => l.Id == line.LoanId!.Value)
                ?? await loanRepo.FindAsync(line.LoanId!.Value);
            if (loan != null)
            {
                var (principalPortion, interestPortion) = loanManager.SplitReversal(loan, line.LoanDeduction);
                loan.ReverseRepayment(principalPortion, interestPortion);
                await loanRepo.UpdateAsync(loan);
            }
        }

        // Reverse GL entries by creating a cancellation JE (opposite of posting)
        postingOrchestrator ??= LazyServiceProvider
            .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        await postingOrchestrator.ReversePleForDocumentAsync("PayrollEntry", entry.Id);
        await postingOrchestrator.ReverseGlForDocumentAsync("PayrollEntry", entry.Id);

        // Cancel the linked Salary Slips alongside the payroll run
        var slipsQuery = await _salarySlipRepository.GetQueryableAsync();
        foreach (var slip in slipsQuery.Where(s => s.PayrollEntryId == entry.Id && s.Status == Core.DocumentStatus.Submitted).ToList())
        {
            slip.Cancel();
            await _salarySlipRepository.UpdateAsync(slip);
        }

        await _repository.UpdateAsync(entry, autoSave: true);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PayrollEntry", entry.Id,
            "Cancelled", entry.CompanyId,
            entry.PayrollNumber, "Submitted", "Cancelled", CurrentUser.Id,
            $"Payroll Entry {entry.PayrollNumber} ({entry.Month}/{entry.Year}) cancelled", CurrentTenant.Id));

        return ObjectMapper.Map<PayrollEntry, PayrollEntryDto>(entry);
    }

    [Authorize(MyERPPermissions.Payroll.Default)]
    public async Task<PayrollPreviewDto> GetEmployeePreviewAsync(CreatePayrollEntryDto input)
    {
        var employees = await _employeeRepository.GetListAsync(e =>
            e.CompanyId == input.CompanyId && e.Status == EmploymentStatus.Active);

        var eligible = employees.Where(e => e.BasicSalary.HasValue && e.BasicSalary.Value > 0).ToList();

        return new PayrollPreviewDto
        {
            EmployeeCount = eligible.Count,
            EstimatedGrossTotal = eligible.Sum(e => e.BasicSalary!.Value),
            Employees = eligible.Select(e => new PayrollEmployeePreviewDto
            {
                EmployeeId = e.Id,
                EmployeeName = e.FullName,
                Department = e.Department,
                Designation = e.Designation,
                BasicSalary = e.BasicSalary!.Value,
            }).ToList(),
        };
    }

    /// <summary>
    /// Create Bank Entry (Journal Entry) for a submitted payroll.
    /// Per ERPNext payroll_entry.py make_bank_entry():
    /// DR Salary Payable → CR Bank for total net salary.
    /// </summary>
    [Authorize(MyERPPermissions.Payroll.Submit)]
    public async Task<PayrollBankEntryResultDto> CreateBankEntryAsync(CreatePayrollBankEntryDto input)
    {
        var entry = await _repository.GetAsync(input.PayrollEntryId);

        if (entry.Status != Core.DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("expected", "Submitted")
                .WithData("actual", entry.Status.ToString());

        if (entry.TotalNetSalary <= 0)
            throw new BusinessException("MyERP:Payroll:NoNetSalary");

        var fiscalYearRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.FiscalYear, Guid>>();
        var numberGen = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.IDocumentNumberGenerator>();

        var paymentDate = input.PaymentDate ?? entry.PostingDate;

        // Resolve open fiscal year (date-only comparison)
        var paymentDay = paymentDate.Date;
        var fyQuery = await fiscalYearRepo.GetQueryableAsync();
        var fy = fyQuery
            .Where(f => f.CompanyId == entry.CompanyId && !f.IsClosed)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= paymentDay && f.EndDate.Date >= paymentDay);
        if (fy == null)
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", paymentDate.ToString("yyyy-MM-dd"));

        var postingOrchestrator = LazyServiceProvider.LazyGetService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        if (postingOrchestrator != null)
        {
            await postingOrchestrator.ValidatePostingPeriodAsync(entry.CompanyId, paymentDate, "JournalEntry");
        }

        // Prevent duplicate bank payment JEs for the same Payroll Entry
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.JournalEntry, Guid>>();
        var existingJeQuery = await jeRepo.GetQueryableAsync();
        var existingBankEntry = existingJeQuery.FirstOrDefault(j =>
            j.ReferenceType == "PayrollEntry"
            && j.ReferenceId == entry.Id
            && j.VoucherType == Accounting.JournalEntryVoucherType.BankEntry
            && j.Status != Core.DocumentStatus.Cancelled);
        if (existingBankEntry != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Bank Entry {existingBankEntry.EntryNumber ?? existingBankEntry.Id.ToString()} already exists for Payroll Entry {entry.PayrollNumber}.");
        }

        var jeNumber = await numberGen.GenerateAsync("JE", entry.CompanyId);
        var trimmedRef = input.ReferenceNumber?.Trim();
        var je = new Accounting.Entities.JournalEntry(
            GuidGenerator.Create(), entry.CompanyId, fy.Id, paymentDate, CurrentTenant.Id)
        {
            EntryNumber = jeNumber,
            VoucherType = Accounting.JournalEntryVoucherType.BankEntry,
            ReferenceType = "PayrollEntry",
            ReferenceId = entry.Id,
            ReferenceNumber = !string.IsNullOrWhiteSpace(trimmedRef) ? trimmedRef : entry.PayrollNumber,
            Narration = !string.IsNullOrWhiteSpace(trimmedRef)
                ? $"Salary payment for {entry.PeriodLabel} (Ref: {trimmedRef})"
                : $"Salary payment for {entry.PeriodLabel}",
        };

        // Find Salary Payable account (non-group AccountSubType = AccountsPayable with "Salary" in name)
        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.Account, Guid>>();
        var accounts = await accountRepo.GetQueryableAsync();

        var bankAccount = await accountRepo.FindAsync(input.BankAccountId)
            ?? accounts.FirstOrDefault(a => a.Id == input.BankAccountId);
        if (bankAccount != null)
        {
            if (entry.CompanyId != Guid.Empty && bankAccount.CompanyId != Guid.Empty && bankAccount.CompanyId != entry.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("accountCompany", bankAccount.CompanyId)
                    .WithData("documentCompany", entry.CompanyId);
            }

            if (bankAccount.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                    .WithData("accountCode", bankAccount.AccountCode)
                    .WithData("accountName", bankAccount.AccountName);
            }
        }

        var salaryPayableAccount = accounts
            .FirstOrDefault(a => a.CompanyId == entry.CompanyId
                && !a.IsGroup
                && a.AccountSubType == Accounting.AccountSubType.AccountsPayable
                && a.AccountName != null && a.AccountName.Contains("Salary"));

        // Fallback: any non-group AccountsPayable account
        salaryPayableAccount ??= accounts
            .FirstOrDefault(a => a.CompanyId == entry.CompanyId
                && !a.IsGroup
                && a.AccountSubType == Accounting.AccountSubType.AccountsPayable);

        if (salaryPayableAccount == null)
            throw new BusinessException("MyERP:Payroll:NoPayableAccount");

        // DR Salary Payable (reduces the payable liability)
        je.AddLine(salaryPayableAccount.Id, entry.TotalNetSalary, true, "Salary Payable");

        // CR Bank (payment out)
        je.AddLine(input.BankAccountId, entry.TotalNetSalary, false, "Bank Payment - Salaries");

        await jeRepo.InsertAsync(je, autoSave: true);

        return new PayrollBankEntryResultDto
        {
            JournalEntryId = je.Id,
            JournalEntryNumber = je.EntryNumber!,
            TotalAmount = entry.TotalNetSalary,
            EmployeeCount = entry.Lines.Count,
        };
    }
}
