using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.HumanResources.DomainServices;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.HumanResources;

[Authorize(MyERPPermissions.Employees.Default)]
public class LoanAppService : ApplicationService, ILoanAppService
{
    private readonly IRepository<Loan, Guid> _repository;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public LoanAppService(
        IRepository<Loan, Guid> repository,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _numberGenerator = numberGenerator;
    }

    public async Task<PagedResultDto<LoanDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter; query = query.Where(x => x.LoanNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<LoanStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        var totalCount = query.Count();
        var items = query.OrderByDescending(l => l.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        var dtos = items.Select(ObjectMapper.Map<Loan, LoanDto>).ToList();
        await PopulateEmployeeNamesAsync(dtos);
        return new PagedResultDto<LoanDto>(totalCount, dtos);
    }

    public async Task<LoanDto> GetAsync(Guid id)
    {
        var loan = (await _repository.WithDetailsAsync()).First(l => l.Id == id);
        var dto = ObjectMapper.Map<Loan, LoanDto>(loan);
        await PopulateEmployeeNamesAsync(new[] { dto });
        return dto;
    }

    [Authorize(MyERPPermissions.Employees.Create)]
    public async Task<LoanDto> CreateAsync(CreateLoanDto input)
    {
        if (input.LoanAmount <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "LoanAmount");
        }

        if (input.TenureMonths <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "TenureMonths");
        }

        if (input.AnnualInterestRate < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "AnnualInterestRate");
        }

        await ValidateEmployeeCompanyAsync(input.CompanyId, input.EmployeeId);

        var number = await _numberGenerator.GenerateAsync("LOAN", input.CompanyId);

        var loan = new Loan(
            GuidGenerator.Create(), input.CompanyId, input.EmployeeId, number,
            (LoanType)input.LoanType, (InterestCalculationMethod)input.InterestMethod,
            input.LoanAmount, input.AnnualInterestRate, input.TenureMonths,
            CurrentTenant.Id)
        {
            GracePeriodMonths = input.GracePeriodMonths,
            PenaltyRate = input.PenaltyRate,
            LoanAccountId = input.LoanAccountId,
            InterestIncomeAccountId = input.InterestIncomeAccountId,
        };

        await _repository.InsertAsync(loan);
        var dto = ObjectMapper.Map<Loan, LoanDto>(loan);
        await PopulateEmployeeNamesAsync(new[] { dto });
        return dto;
    }

    /// <summary>Approve the loan for disbursement.</summary>
    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<LoanDto> SanctionAsync(Guid id)
    {
        var loan = (await _repository.WithDetailsAsync()).First(l => l.Id == id);
        loan.Sanction();
        await _repository.UpdateAsync(loan);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new DocumentActivityLog(
            GuidGenerator.Create(), "Loan", loan.Id,
            "Sanctioned", loan.CompanyId,
            loan.LoanNumber, "Draft", "Sanctioned", CurrentUser.Id,
            $"Loan {loan.LoanNumber} ({loan.LoanAmount:C}) sanctioned", CurrentTenant.Id));

        var dto = ObjectMapper.Map<Loan, LoanDto>(loan);
        await PopulateEmployeeNamesAsync(new[] { dto });
        return dto;
    }

    /// <summary>
    /// Disburse the loan, generate the repayment schedule, and post disbursement GL
    /// (DR Loan Receivable / CR Bank or Cash) when accounts and Fiscal Year are configured.
    /// </summary>
    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<LoanDto> DisburseAsync(Guid id, DisburseLoanDto input)
    {
        var loan = (await _repository.WithDetailsAsync()).First(l => l.Id == id);

        var disbursementDate = input.DisbursementDate == default
            ? DateTime.UtcNow.Date
            : input.DisbursementDate.Date;
        var repaymentStartDate = input.RepaymentStartDate == default
            ? disbursementDate.AddMonths(1)
            : input.RepaymentStartDate.Date;

        var postingOrchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        if (postingOrchestrator != null)
        {
            await postingOrchestrator.ValidatePostingPeriodAsync(loan.CompanyId, disbursementDate, "Loan");
        }

        loan.Disburse(disbursementDate, repaymentStartDate);
        await _repository.UpdateAsync(loan);

        await TryPostDisbursementGlAsync(loan, disbursementDate, input.PaymentAccountId);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new DocumentActivityLog(
                GuidGenerator.Create(), "Loan", loan.Id,
                "Disbursed", loan.CompanyId,
                loan.LoanNumber, "Sanctioned", "Disbursed", CurrentUser.Id,
                $"Loan {loan.LoanNumber} disbursed on {disbursementDate:yyyy-MM-dd}", CurrentTenant.Id));
        }

        var dto = ObjectMapper.Map<Loan, LoanDto>(loan);
        await PopulateEmployeeNamesAsync(new[] { dto });
        return dto;
    }

    /// <summary>
    /// Record a repayment against the loan, mark covered schedule installments paid,
    /// and post repayment GL (DR Bank / CR Loan Receivable / CR Interest Income) when configured.
    /// When only total amount is provided (PrincipalAmount=0 AND InterestAmount=0),
    /// uses LoanManager to auto-split into principal+interest per the loan's interest method.
    /// </summary>
    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<LoanDto> RecordRepaymentAsync(Guid id, RecordRepaymentDto input)
    {
        var loan = (await _repository.WithDetailsAsync()).First(l => l.Id == id);

        decimal principal = input.PrincipalAmount;
        decimal interest = input.InterestAmount;

        // Auto-split when caller provides only total (e.g., payroll deduction or UI repayment modal)
        if (principal == 0m && interest == 0m && input.TotalAmount > 0m)
        {
            var loanManager = LazyServiceProvider.LazyGetRequiredService<LoanManager>();
            (principal, interest) = loanManager.SplitRepayment(loan, input.TotalAmount);
        }

        if (principal <= 0m && interest <= 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "TotalAmount");
        }

        var paymentDate = input.PaymentDate.HasValue && input.PaymentDate.Value != default
            ? input.PaymentDate.Value.Date
            : DateTime.UtcNow.Date;

        var postingOrchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        if (postingOrchestrator != null)
        {
            await postingOrchestrator.ValidatePostingPeriodAsync(loan.CompanyId, paymentDate, "Loan");
        }

        loan.RecordRepayment(principal, interest);

        // Mark schedule installments covered by cumulative principal repaid
        MarkPaidScheduleInstallments(loan);

        await _repository.UpdateAsync(loan);

        await TryPostRepaymentGlAsync(loan, paymentDate, principal, interest, input.PaymentAccountId);

        var dto = ObjectMapper.Map<Loan, LoanDto>(loan);
        await PopulateEmployeeNamesAsync(new[] { dto });
        return dto;
    }

    /// <summary>Cancel the loan and reverse any posted disbursement GL entry.</summary>
    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<LoanDto> CancelAsync(Guid id)
    {
        var loan = (await _repository.WithDetailsAsync()).First(l => l.Id == id);
        if (loan.TotalAmountRepaid > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot cancel Loan {loan.LoanNumber} because repayments totaling {loan.TotalAmountRepaid:F2} have been recorded. Reverse repayments first.");
        }

        var previousStatus = loan.Status;
        if (previousStatus == LoanStatus.Disbursed && loan.DisbursementDate.HasValue)
        {
            var postingOrchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
            if (postingOrchestrator != null)
            {
                await postingOrchestrator.ValidatePostingPeriodAsync(loan.CompanyId, loan.DisbursementDate.Value, "Loan");
            }
        }

        loan.Cancel();
        await _repository.UpdateAsync(loan);

        if (previousStatus == LoanStatus.Disbursed)
        {
            await TryReverseDisbursementGlAsync(loan);
        }

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new DocumentActivityLog(
                GuidGenerator.Create(), "Loan", loan.Id,
                "Cancelled", loan.CompanyId,
                loan.LoanNumber, previousStatus.ToString(), "Cancelled", CurrentUser.Id,
                $"Loan {loan.LoanNumber} cancelled", CurrentTenant.Id));
        }

        var dto = ObjectMapper.Map<Loan, LoanDto>(loan);
        await PopulateEmployeeNamesAsync(new[] { dto });
        return dto;
    }

    private static void MarkPaidScheduleInstallments(Loan loan)
    {
        if (loan.RepaymentSchedule == null || loan.RepaymentSchedule.Count == 0)
            return;

        decimal cumulativePrincipal = 0m;
        foreach (var installment in loan.RepaymentSchedule.OrderBy(s => s.InstallmentNumber))
        {
            cumulativePrincipal += installment.PrincipalAmount;
            if (installment.PrincipalAmount > 0m && loan.TotalPrincipalRepaid + 0.01m >= cumulativePrincipal)
            {
                installment.IsPaid = true;
            }
        }
    }

    private async Task TryPostDisbursementGlAsync(Loan loan, DateTime postingDate, Guid? paymentAccountId)
    {
        if (LazyServiceProvider == null)
            return;

        var jeRepo = LazyServiceProvider.LazyGetService<IRepository<JournalEntry, Guid>>();
        var fyRepo = LazyServiceProvider.LazyGetService<IRepository<FiscalYear, Guid>>();
        var companyRepo = LazyServiceProvider.LazyGetService<IRepository<Company, Guid>>();
        if (jeRepo == null || fyRepo == null)
            return;

        var company = companyRepo != null ? await companyRepo.FindAsync(loan.CompanyId) : null;
        var loanAccountId = loan.LoanAccountId ?? company?.DefaultReceivableAccountId;
        var bankAccountId = paymentAccountId ?? company?.DefaultBankAccountId;
        if (!loanAccountId.HasValue || !bankAccountId.HasValue || loanAccountId.Value == bankAccountId.Value)
            return;

        var fy = await ResolveOpenFiscalYearAsync(fyRepo, loan.CompanyId, postingDate);
        if (fy == null)
            return;

        var je = new JournalEntry(GuidGenerator.Create(), loan.CompanyId, fy.Id, postingDate, loan.TenantId)
        {
            EntryNumber = await GenerateJeNumberAsync(loan.CompanyId, postingDate, "LN-DISB"),
            ReferenceType = "Loan",
            ReferenceId = loan.Id,
            ReferenceNumber = loan.LoanNumber,
            Narration = $"Loan disbursement ({loan.LoanNumber})",
        };

        je.AddLine(loanAccountId.Value, loan.LoanAmount, isDebit: true,
            description: $"Loan disbursement to employee ({loan.LoanNumber})",
            partyId: loan.EmployeeId, partyType: "Employee");
        je.AddLine(bankAccountId.Value, loan.LoanAmount, isDebit: false,
            description: $"Loan disbursement ({loan.LoanNumber})");

        je.Post();
        await jeRepo.InsertAsync(je, autoSave: true);
    }

    private async Task TryPostRepaymentGlAsync(
        Loan loan, DateTime postingDate, decimal principal, decimal interest, Guid? paymentAccountId)
    {
        if (LazyServiceProvider == null)
            return;

        var jeRepo = LazyServiceProvider.LazyGetService<IRepository<JournalEntry, Guid>>();
        var fyRepo = LazyServiceProvider.LazyGetService<IRepository<FiscalYear, Guid>>();
        var companyRepo = LazyServiceProvider.LazyGetService<IRepository<Company, Guid>>();
        if (jeRepo == null || fyRepo == null)
            return;

        var company = companyRepo != null ? await companyRepo.FindAsync(loan.CompanyId) : null;
        var loanAccountId = loan.LoanAccountId ?? company?.DefaultReceivableAccountId;
        var bankAccountId = paymentAccountId ?? company?.DefaultBankAccountId;
        var interestAccountId = loan.InterestIncomeAccountId ?? company?.DefaultIncomeAccountId;

        if (!bankAccountId.HasValue)
            return;
        if (principal > 0m && !loanAccountId.HasValue)
            return;
        if (interest > 0m && !interestAccountId.HasValue)
            return;

        var fy = await ResolveOpenFiscalYearAsync(fyRepo, loan.CompanyId, postingDate);
        if (fy == null)
            return;

        var total = Math.Round(principal + interest, 2, MidpointRounding.AwayFromZero);
        if (total <= 0m)
            return;

        var je = new JournalEntry(GuidGenerator.Create(), loan.CompanyId, fy.Id, postingDate, loan.TenantId)
        {
            EntryNumber = await GenerateJeNumberAsync(loan.CompanyId, postingDate, "LN-REP"),
            ReferenceType = "LoanRepayment",
            ReferenceId = loan.Id,
            ReferenceNumber = loan.LoanNumber,
            Narration = $"Loan repayment ({loan.LoanNumber})",
        };

        je.AddLine(bankAccountId.Value, total, isDebit: true,
            description: $"Loan repayment received ({loan.LoanNumber})");
        if (principal > 0m && loanAccountId.HasValue)
        {
            je.AddLine(loanAccountId.Value, principal, isDebit: false,
                description: $"Loan principal repayment ({loan.LoanNumber})",
                partyId: loan.EmployeeId, partyType: "Employee");
        }
        if (interest > 0m && interestAccountId.HasValue)
        {
            je.AddLine(interestAccountId.Value, interest, isDebit: false,
                description: $"Loan interest income ({loan.LoanNumber})",
                costCenterId: company?.DefaultCostCenterId);
        }

        je.Post();
        await jeRepo.InsertAsync(je, autoSave: true);
    }

    private async Task TryReverseDisbursementGlAsync(Loan loan)
    {
        if (LazyServiceProvider == null)
            return;

        var jeRepo = LazyServiceProvider.LazyGetService<IRepository<JournalEntry, Guid>>();
        if (jeRepo == null)
            return;

        var jeWithDetails = await jeRepo.WithDetailsAsync(j => j.Lines);
        var sourceJe = jeWithDetails.FirstOrDefault(j =>
            j.ReferenceType == "Loan" && j.ReferenceId == loan.Id && !j.ReversalOfId.HasValue && j.Status == DocumentStatus.Posted);

        if (sourceJe == null || !sourceJe.Lines.Any())
            return;

        var reversal = new JournalEntry(
            GuidGenerator.Create(), sourceJe.CompanyId, sourceJe.FiscalYearId, sourceJe.PostingDate, sourceJe.TenantId)
        {
            EntryNumber = await GenerateJeNumberAsync(loan.CompanyId, sourceJe.PostingDate, "LN-REV"),
            VoucherType = JournalEntryVoucherType.Reversal,
            ReversalOfId = sourceJe.Id,
            ReferenceType = "Loan",
            ReferenceId = loan.Id,
            ReferenceNumber = loan.LoanNumber,
            Narration = $"Reversal of cancelled loan disbursement ({loan.LoanNumber})",
        };

        foreach (var line in sourceJe.Lines)
        {
            reversal.AddReversalLine(line);
        }

        reversal.Post();
        await jeRepo.InsertAsync(reversal, autoSave: true);
    }

    private async Task<string> GenerateJeNumberAsync(Guid companyId, DateTime postingDate, string prefix)
    {
        try
        {
            return await _numberGenerator.GenerateAsync("JE", companyId);
        }
        catch
        {
            return $"{prefix}-{postingDate:yyyyMMdd}-{GuidGenerator.Create().ToString("N")[..6].ToUpperInvariant()}";
        }
    }

    private static async Task<FiscalYear?> ResolveOpenFiscalYearAsync(
        IRepository<FiscalYear, Guid> fyRepo, Guid companyId, DateTime postingDate)
    {
        var day = postingDate.Date;
        var fyQuery = await fyRepo.GetQueryableAsync();
        return fyQuery
            .Where(f => f.CompanyId == companyId && !f.IsClosed)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= day && f.EndDate.Date >= day);
    }

    private async Task PopulateEmployeeNamesAsync(IEnumerable<LoanDto> dtos)
    {
        if (LazyServiceProvider == null)
            return;

        var list = dtos.ToList();
        var employeeIds = list.Select(d => d.EmployeeId).Where(id => id != Guid.Empty).Distinct().ToList();
        if (employeeIds.Count == 0)
            return;

        var empRepo = LazyServiceProvider.LazyGetService<IRepository<Employee, Guid>>();
        if (empRepo == null)
            return;

        var empQuery = await empRepo.GetQueryableAsync();
        var names = empQuery
            .Where(e => employeeIds.Contains(e.Id))
            .Select(e => new { e.Id, e.FirstName, e.LastName })
            .ToList()
            .ToDictionary(e => e.Id, e => $"{e.FirstName} {e.LastName}".Trim());

        foreach (var dto in list)
        {
            if (names.TryGetValue(dto.EmployeeId, out var name))
            {
                dto.EmployeeName = name;
            }
        }
    }

    private async Task ValidateEmployeeCompanyAsync(Guid companyId, Guid employeeId)
    {
        if (companyId == Guid.Empty || employeeId == Guid.Empty || LazyServiceProvider == null)
            return;

        var empRepo = LazyServiceProvider.LazyGetService<IRepository<Employee, Guid>>();
        if (empRepo == null)
            return;

        var employee = await empRepo.FindAsync(employeeId)
            ?? (await empRepo.GetQueryableAsync())?.FirstOrDefault(e => e.Id == employeeId);
        if (employee != null && employee.CompanyId != Guid.Empty && employee.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("employeeCompany", employee.CompanyId)
                .WithData("loanCompany", companyId);
        }
    }
}
