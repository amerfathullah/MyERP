using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Guids;

namespace MyERP.HumanResources.DomainServices;

/// <summary>
/// Creates accounting entries (Journal Entry) from a submitted Payroll Entry.
/// 
/// Standard payroll GL pattern:
///   DR  Salary Expense          (TotalGrossSalary + employer contributions)
///   CR  Salary Payable          (TotalNetSalary — net amount owed to employees)
///   CR  EPF Payable             (EpfEmployee + EpfEmployer)
///   CR  SOCSO Payable           (SocsoEmployee + SocsoEmployer)
///   CR  EIS Payable             (EisEmployee + EisEmployer)
///   CR  PCB/Tax Payable         (Pcb — withheld income tax)
///
/// The JE is auto-posted (submitted) on creation. Payroll entry keeps a reference
/// to the generated JE for audit trail.
///
/// Per ERPNext: payroll_entry.py → make_accrual_jv_entry()
/// - One JE per payroll run (not per employee)
/// - Aggregated amounts by category
/// - Cost center from Company default
/// </summary>
public class PayrollPostingService : DomainService
{
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<Accounting.Entities.FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<Loan, Guid> _loanRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly IGuidGenerator _guidGenerator;

    public PayrollPostingService(
        IRepository<JournalEntry, Guid> journalEntryRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<Accounting.Entities.FiscalYear, Guid> fiscalYearRepository,
        IRepository<Loan, Guid> loanRepository,
        IDocumentNumberGenerator numberGenerator,
        IGuidGenerator guidGenerator)
    {
        _journalEntryRepository = journalEntryRepository;
        _companyRepository = companyRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _loanRepository = loanRepository;
        _numberGenerator = numberGenerator;
        _guidGenerator = guidGenerator;
    }

    /// <summary>
    /// Creates and posts a Journal Entry for the payroll run.
    /// Returns the created JE ID for linking back to the PayrollEntry.
    /// </summary>
    public async Task<Guid> PostPayrollAsync(PayrollEntry payroll)
    {
        var company = await _companyRepository.GetAsync(payroll.CompanyId);
        var jeNumber = await _numberGenerator.GenerateAsync("JournalEntry", payroll.CompanyId);

        // Resolve fiscal year for the posting date (reject closed FY; preserve fallback if unseeded)
        var postingDay = payroll.PostingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
        var fy = fyQuery
            .Where(f =>
                f.CompanyId == payroll.CompanyId &&
                f.StartDate < nextDay &&
                f.EndDate >= postingDay)
            .OrderBy(f => f.IsClosed)
            .FirstOrDefault();
        if (fy != null && fy.IsClosed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", payroll.PostingDate.ToString("yyyy-MM-dd"))
                .WithData("fiscalYear", fy.Name);
        }
        var fiscalYearId = fy?.Id ?? payroll.CompanyId; // fallback

        var je = new JournalEntry(
            _guidGenerator.Create(),
            payroll.CompanyId,
            fiscalYearId,
            payroll.PostingDate,
            payroll.TenantId);

        je.EntryNumber = jeNumber;
        je.ReferenceType = "PayrollEntry";
        je.ReferenceId = payroll.Id;
        je.Narration = $"Payroll accrual for {payroll.PeriodLabel} ({payroll.PayrollNumber})";

        // Aggregate amounts
        decimal totalEpf = payroll.Lines.Sum(l => l.EpfEmployee + l.EpfEmployer);
        decimal totalSocso = payroll.Lines.Sum(l => l.SocsoEmployee + l.SocsoEmployer);
        decimal totalEis = payroll.Lines.Sum(l => l.EisEmployee + l.EisEmployer);
        decimal totalPcb = payroll.Lines.Sum(l => l.Pcb);
        decimal totalExpense = payroll.TotalGrossSalary + payroll.TotalEmployerContributions;

        var loanLines = payroll.Lines.Where(l => l.LoanId.HasValue && l.LoanDeduction > 0).ToList();
        var needsExpenseAccount = totalExpense > 0;
        var needsPayableAccount = payroll.TotalNetSalary > 0 || totalEpf > 0 || totalSocso > 0 || totalEis > 0 || totalPcb > 0;

        if (needsExpenseAccount && !company.DefaultExpenseAccountId.HasValue)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("accountType", "DefaultExpenseAccount")
                .WithData("company", company.Name);
        }

        if (needsPayableAccount && !company.DefaultPayableAccountId.HasValue)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("accountType", "DefaultPayableAccount")
                .WithData("company", company.Name);
        }

        // DR: Salary Expense (total cost to company)
        if (totalExpense > 0)
        {
            je.AddLine(
                accountId: company.DefaultExpenseAccountId!.Value,
                amount: totalExpense,
                isDebit: true,
                description: $"Salary expense - {payroll.PeriodLabel}");
        }

        // CR: Salary Payable (net amount owed to employees)
        if (payroll.TotalNetSalary > 0)
        {
            je.AddLine(
                accountId: company.DefaultPayableAccountId!.Value,
                amount: payroll.TotalNetSalary,
                isDebit: false,
                description: $"Net salary payable - {payroll.PeriodLabel}");
        }

        // CR: EPF Payable (employee + employer portions due to KWSP)
        if (totalEpf > 0)
        {
            je.AddLine(
                accountId: company.DefaultPayableAccountId!.Value,
                amount: totalEpf,
                isDebit: false,
                description: $"EPF payable (employee + employer) - {payroll.PeriodLabel}");
        }

        // CR: SOCSO Payable
        if (totalSocso > 0)
        {
            je.AddLine(
                accountId: company.DefaultPayableAccountId!.Value,
                amount: totalSocso,
                isDebit: false,
                description: $"SOCSO payable (employee + employer) - {payroll.PeriodLabel}");
        }

        // CR: EIS Payable
        if (totalEis > 0)
        {
            je.AddLine(
                accountId: company.DefaultPayableAccountId!.Value,
                amount: totalEis,
                isDebit: false,
                description: $"EIS payable (employee + employer) - {payroll.PeriodLabel}");
        }

        // CR: PCB/Tax Payable (income tax withheld for LHDN)
        if (totalPcb > 0)
        {
            je.AddLine(
                accountId: company.DefaultPayableAccountId!.Value,
                amount: totalPcb,
                isDebit: false,
                description: $"PCB payable (income tax) - {payroll.PeriodLabel}");
        }

        // CR: Loan Receivable — employees' loan EMI deductions already reduced TotalNetSalary
        // (via NetSalary => GrossSalary - TotalDeductions, which includes LoanDeduction), so
        // without an offsetting credit here total debits exceed total credits by that amount
        // and Post() below throws UnbalancedJournalEntry for any payroll run with an active
        // loan deduction. Grouped by loan since different loans can carry different receivable
        // accounts.
        if (loanLines.Any())
        {
            var loanManager = LazyServiceProvider?.LazyGetService<LoanManager>() ?? new LoanManager(_loanRepository);
            foreach (var group in loanLines.GroupBy(l => l.LoanId!.Value))
            {
                var loan = await _loanRepository.FindAsync(group.Key);
                var loanAmount = group.Sum(l => l.LoanDeduction);
                var loanAccountId = loan?.LoanAccountId ?? company.DefaultPayableAccountId
                    ?? throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                        .WithData("accountType", "LoanAccount")
                        .WithData("company", company.Name);

                // Per ERPNext payroll/loan GL: split interest-bearing EMI into CR Loan Receivable (principal)
                // and CR Interest Income (interest) when InterestIncomeAccountId is configured so Loan Receivable
                // never goes negative by the collected interest.
                if (loan != null && loan.InterestIncomeAccountId.HasValue && loan.AnnualInterestRate > 0)
                {
                    var (principalPortion, interestPortion) = loanManager.SplitRepayment(loan, loanAmount);
                    if (principalPortion > 0)
                    {
                        je.AddLine(
                            accountId: loanAccountId,
                            amount: principalPortion,
                            isDebit: false,
                            description: $"Loan principal repayment via payroll - {payroll.PeriodLabel}",
                            partyId: loan.EmployeeId,
                            partyType: "Employee");
                    }
                    if (interestPortion > 0)
                    {
                        je.AddLine(
                            accountId: loan.InterestIncomeAccountId.Value,
                            amount: interestPortion,
                            isDebit: false,
                            description: $"Loan interest income via payroll - {payroll.PeriodLabel}");
                    }
                }
                else
                {
                    je.AddLine(
                        accountId: loanAccountId,
                        amount: loanAmount,
                        isDebit: false,
                        description: $"Loan repayment via payroll - {payroll.PeriodLabel}");
                }
            }
        }

        // Auto-post the JE
        je.Post();

        await _journalEntryRepository.InsertAsync(je, autoSave: true);
        return je.Id;
    }
}
