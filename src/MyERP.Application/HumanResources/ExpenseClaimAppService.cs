using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using MyERP.HumanResources.DomainServices;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.HumanResources;

[Authorize(MyERPPermissions.Employees.Default)]
public class ExpenseClaimAppService : ApplicationService, IExpenseClaimAppService
{
    private readonly IRepository<ExpenseClaim, Guid> _repository;
    private readonly IRepository<Employee, Guid> _employeeRepository;

    public ExpenseClaimAppService(IRepository<ExpenseClaim, Guid> repository, IRepository<Employee, Guid> employeeRepository)
    {
        _repository = repository;
        _employeeRepository = employeeRepository;
    }

    public async Task<PagedResultDto<ExpenseClaimDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter;
             query = query.Where(x => x.EmployeeName != null && x.EmployeeName.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(x => x.PostingDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.PostingDate < input.ToDate.Value.Date.AddDays(1));

        var totalCount = query.Count();
        var items = query.OrderByDescending(e => e.PostingDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<ExpenseClaimDto>(totalCount, items.Select(x => ObjectMapper.Map<ExpenseClaim, ExpenseClaimDto>(x)).ToList());
    }

    public async Task<ExpenseClaimDto> GetAsync(Guid id)
    {
        var ec = (await _repository.WithDetailsAsync()).First(e => e.Id == id);
        return ObjectMapper.Map<ExpenseClaim, ExpenseClaimDto>(ec);
    }

    [Authorize(MyERPPermissions.Employees.Create)]
    public async Task<ExpenseClaimDto> CreateAsync(CreateExpenseClaimDto input)
    {
        if (input.Expenses == null || input.Expenses.Length == 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        if (input.Expenses.Any(e => e.Amount <= 0))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "Amount");
        }

        Employee? employee = null;
        if (input.EmployeeId != Guid.Empty)
        {
            employee = await _employeeRepository.FindAsync(input.EmployeeId);
            if (input.CompanyId != Guid.Empty && employee != null && employee.CompanyId != Guid.Empty && employee.CompanyId != input.CompanyId)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("employeeCompany", employee.CompanyId)
                    .WithData("claimCompany", input.CompanyId);
            }
        }

        var employeeName = !string.IsNullOrWhiteSpace(input.EmployeeName)
            ? input.EmployeeName
            : employee != null
                ? $"{employee.FirstName} {employee.LastName}".Trim()
                : null;

        var ec = new ExpenseClaim(GuidGenerator.Create(), input.CompanyId, input.EmployeeId,
            input.PostingDate, CurrentTenant.Id)
        {
            EmployeeName = employeeName,
            ExpenseType = input.ExpenseType,
            PayableAccountId = input.PayableAccountId,
            AdvancePaymentEntryId = input.AdvancePaymentEntryId,
            AdvanceAmount = input.AdvanceAmount,
        };
        foreach (var e in input.Expenses)
            ec.AddExpense(e.ExpenseDate, e.Description, e.Amount, e.ExpenseAccountId);
        await _repository.InsertAsync(ec);
        return ObjectMapper.Map<ExpenseClaim, ExpenseClaimDto>(ec);
    }

    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<ExpenseClaimDto> ApproveAsync(Guid id)
    {
        var ec = (await _repository.WithDetailsAsync()).First(e => e.Id == id);
        await ValidateActingUserIsApproverAsync(ec);
        ec.Approve();
        await _repository.UpdateAsync(ec);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "ExpenseClaim", ec.Id,
            "Approved", ec.CompanyId,
            ec.EmployeeName ?? ec.Id.ToString(), "Draft", "Approved", CurrentUser.Id,
            $"Expense Claim for {ec.EmployeeName} ({ec.TotalClaimedAmount:C}) approved", CurrentTenant.Id));

        return ObjectMapper.Map<ExpenseClaim, ExpenseClaimDto>(ec);
    }

    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<ExpenseClaimDto> SubmitAsync(Guid id)
    {
        var ec = await _repository.GetAsync(id);
        ec.Submit();
        await _repository.UpdateAsync(ec);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "ExpenseClaim", ec.Id,
            "Submitted", ec.CompanyId,
            ec.EmployeeName ?? ec.Id.ToString(), "Approved", "Submitted", CurrentUser.Id,
            $"Expense Claim for {ec.EmployeeName} ({ec.TotalClaimedAmount:C}) submitted", CurrentTenant.Id));

        return ObjectMapper.Map<ExpenseClaim, ExpenseClaimDto>(ec);
    }

    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<ExpenseClaimDto> RejectAsync(Guid id)
    {
        var ec = await _repository.GetAsync(id);
        await ValidateActingUserIsApproverAsync(ec);
        ec.Reject();
        await _repository.UpdateAsync(ec);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "ExpenseClaim", ec.Id,
            "Rejected", ec.CompanyId,
            ec.EmployeeName ?? ec.Id.ToString(), "Draft", "Rejected", CurrentUser.Id,
            $"Expense Claim for {ec.EmployeeName} rejected", CurrentTenant.Id));

        return ObjectMapper.Map<ExpenseClaim, ExpenseClaimDto>(ec);
    }

    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<ExpenseClaimDto> CancelAsync(Guid id)
    {
        var ec = await _repository.GetAsync(id);

        // Per ERPNext expense_claim.py: block cancelling an Expense Claim that has an active linked reimbursement Payment Entry
        var peRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Accounting.Entities.PaymentEntry, Guid>>();
        if (peRepo != null)
        {
            var peQuery = await peRepo.WithDetailsAsync(p => p.References);
            var linkedPe = peQuery
                .Where(p => p.Status != Core.DocumentStatus.Cancelled
                    && p.References.Any(r => r.ReferenceType == "ExpenseClaim" && r.ReferenceId == ec.Id))
                .Select(p => p.PaymentNumber)
                .FirstOrDefault();
            if (linkedPe != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot cancel Expense Claim {ec.Id} because active Payment Entry {linkedPe} is linked to it. Cancel the payment entry first.");
            }
        }
        if (ec.TotalAmountReimbursed > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot cancel Expense Claim {ec.Id} with reimbursed amount {ec.TotalAmountReimbursed:F2}. Cancel linked reimbursement payment first.");
        }

        // Reverse any advance-only settlement GL posted directly against this Expense Claim
        var jeRepoForCancel = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Accounting.Entities.JournalEntry, Guid>>();
        var cancelOrchestrator = LazyServiceProvider?.LazyGetService<MyERP.Accounting.DomainServices.DocumentPostingOrchestrator>();
        if (jeRepoForCancel != null && cancelOrchestrator != null)
        {
            var hasPostedClaimJe = (await jeRepoForCancel.GetQueryableAsync())
                .Any(j => j.ReferenceType == "ExpenseClaim"
                    && j.ReferenceId == ec.Id
                    && j.Status == Core.DocumentStatus.Posted
                    && j.VoucherType != MyERP.Accounting.JournalEntryVoucherType.Reversal);
            if (hasPostedClaimJe)
            {
                await cancelOrchestrator.ValidatePostingPeriodAsync(ec.CompanyId, ec.PostingDate, "ExpenseClaim");
                await cancelOrchestrator.ReverseGlForDocumentAsync("ExpenseClaim", ec.Id);
            }
        }

        ec.Cancel();
        await _repository.UpdateAsync(ec);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ExpenseClaim", ec.Id,
                "Cancelled", ec.CompanyId,
                ec.EmployeeName ?? ec.Id.ToString(), "Submitted", "Cancelled", CurrentUser.Id,
                $"Expense Claim for {ec.EmployeeName} cancelled", CurrentTenant.Id));
        }

        return ObjectMapper.Map<ExpenseClaim, ExpenseClaimDto>(ec);
    }

    /// <summary>
    /// Creates a Payment Entry to reimburse an approved/submitted expense claim.
    /// Per ERPNext: validates advance linkage to prevent double-payment.
    /// Per DO-NOT: "Allow expense claim GL posting without verifying advance linkage"
    /// Uses ExpenseClaimManager domain service for validation per DDD.
    /// </summary>
    [Authorize(MyERPPermissions.PaymentEntries.Create)]
    public async Task<Guid> ReimburseAsync(Guid id, Guid paidFromAccountId)
    {
        var ec = (await _repository.WithDetailsAsync()).First(e => e.Id == id);

        // Delegate validation to domain service
        var claimManager = LazyServiceProvider.LazyGetRequiredService<ExpenseClaimManager>();
        var isAdvanceOnly = claimManager.CanSettleAdvanceOnly(ec);
        if (!isAdvanceOnly)
        {
            claimManager.ValidateForReimbursement(ec);
        }

        // Per DO-NOT: "Allow expense claim GL posting without verifying advance linkage
        // (double-payment risk)" — validate advance existence, status, company, employee, and cumulative cap.
        MyERP.Accounting.Entities.PaymentEntry? advancePe = null;
        if (ec.AdvancePaymentEntryId.HasValue)
        {
            var advancePeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Accounting.Entities.PaymentEntry, Guid>>();
            advancePe = await advancePeRepo.FindAsync(ec.AdvancePaymentEntryId.Value);

            var existingClaimsQuery = await _repository.GetQueryableAsync();
            var alreadyClaimedAdvance = existingClaimsQuery
                .Where(c => c.Id != ec.Id
                    && c.AdvancePaymentEntryId == ec.AdvancePaymentEntryId
                    && c.Status != DocumentStatus.Cancelled
                    && c.Status != DocumentStatus.Rejected)
                .Select(c => c.AdvanceAmount)
                .ToList()
                .Sum();

            claimManager.ValidateAdvancePayment(ec, advancePe, alreadyClaimedAdvance);
        }

        // Calculate reimbursable via domain service (single source of truth)
        var reimbursableAmount = claimManager.CalculateReimbursableAmount(ec);

        var companyRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var company = companyRepo != null ? await companyRepo.FindAsync(ec.CompanyId) : null;

        // Validate posting period is not frozen/closed before creating Payment Entry / GL
        var postingOrchestrator = LazyServiceProvider.LazyGetService<MyERP.Accounting.DomainServices.DocumentPostingOrchestrator>();
        if (postingOrchestrator != null)
        {
            await postingOrchestrator.ValidatePostingPeriodAsync(ec.CompanyId, MalaysiaTime.Today, "ExpenseClaim");
        }

        var numberGenerator = LazyServiceProvider.LazyGetRequiredService<IDocumentNumberGenerator>();

        if (isAdvanceOnly)
        {
            if (advancePe == null || advancePe.PaidToAccountId == Guid.Empty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Linked advance Payment Entry must specify an Employee Advance account before settling an advance-only Expense Claim.");
            }

            var advanceJeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Accounting.Entities.JournalEntry, Guid>>();
            var alreadySettled = (await advanceJeRepo.GetQueryableAsync())
                .Any(j => j.ReferenceType == "ExpenseClaim"
                    && j.ReferenceId == ec.Id
                    && j.Status == DocumentStatus.Posted
                    && j.VoucherType != MyERP.Accounting.JournalEntryVoucherType.Reversal);
            if (alreadySettled)
            {
                throw new BusinessException("MyERP:14003")
                    .WithData("claimId", ec.Id)
                    .WithData("detail", "Advance-covered Expense Claim has already been settled.");
            }

            var settleDate = MalaysiaTime.Today;
            var advFyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Accounting.Entities.FiscalYear, Guid>>();
            var advFy = (await advFyRepo.GetQueryableAsync())
                .Where(f => f.CompanyId == ec.CompanyId)
                .ToList()
                .FirstOrDefault(f => f.StartDate.Date <= settleDate && f.EndDate.Date >= settleDate);
            if (advFy == null || advFy.IsClosed)
                throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                    .WithData("postingDate", settleDate.ToString("yyyy-MM-dd"))
                    .WithData("fiscalYear", advFy?.Name ?? "None");

            string advJeNumber;
            try
            {
                advJeNumber = await numberGenerator.GenerateAsync("JE", ec.CompanyId);
            }
            catch
            {
                advJeNumber = $"EC-ADV-{settleDate:yyyyMMdd}-{ec.Id.ToShortCode()}";
            }

            var advJe = new MyERP.Accounting.Entities.JournalEntry(
                GuidGenerator.Create(), ec.CompanyId, advFy.Id, settleDate, ec.TenantId)
            {
                EntryNumber = advJeNumber,
                ReferenceType = "ExpenseClaim",
                ReferenceId = ec.Id,
                Narration = $"Expense claim advance settlement for {ec.EmployeeName} ({advancePe.PaymentNumber ?? advancePe.Id.ToString()})",
            };

            var advClaimedTotal = ec.Expenses.Sum(e => e.Amount);
            if (advClaimedTotal > 0)
            {
                var expenses = ec.Expenses.ToList();
                decimal allocated = 0;
                for (int i = 0; i < expenses.Count; i++)
                {
                    var expense = expenses[i];
                    var share = i == expenses.Count - 1
                        ? ec.AdvanceAmount - allocated
                        : Math.Round(expense.Amount / advClaimedTotal * ec.AdvanceAmount, 2);
                    allocated += share;
                    if (share <= 0) continue;

                    var lineDebitAccountId = expense.ExpenseAccountId ?? ec.PayableAccountId ?? company?.DefaultExpenseAccountId;
                    if (!lineDebitAccountId.HasValue || lineDebitAccountId.Value == advancePe.PaidToAccountId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", "Configure an Expense Account on each expense line, a Payable Account on the claim, or a Default Expense Account on the Company before settling.");
                    }

                    advJe.AddLine(
                        accountId: lineDebitAccountId.Value,
                        amount: share,
                        isDebit: true,
                        description: expense.Description,
                        costCenterId: company?.DefaultCostCenterId);
                }
            }
            else
            {
                var fallbackDebitAccountId = ec.PayableAccountId ?? company?.DefaultExpenseAccountId;
                if (!fallbackDebitAccountId.HasValue || fallbackDebitAccountId.Value == advancePe.PaidToAccountId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Configure a Payable Account on the claim or a Default Expense Account on the Company before settling.");
                }

                advJe.AddLine(
                    accountId: fallbackDebitAccountId.Value,
                    amount: ec.AdvanceAmount,
                    isDebit: true,
                    description: $"Expense claim advance settlement ({ec.ExpenseType})",
                    costCenterId: company?.DefaultCostCenterId);
            }

            advJe.AddLine(
                advancePe.PaidToAccountId,
                ec.AdvanceAmount,
                isDebit: false,
                description: $"Employee advance offset ({advancePe.PaymentNumber ?? advancePe.Id.ToString()})");

            advJe.Post();
            await advanceJeRepo.InsertAsync(advJe, autoSave: true);
            return advJe.Id;
        }

        var effectivePaidFromAccountId = paidFromAccountId != Guid.Empty
            ? paidFromAccountId
            : (company?.DefaultBankAccountId ?? Guid.Empty);
        if (effectivePaidFromAccountId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please select a bank or cash account (or configure a Default Bank Account on the Company) to reimburse this expense claim.");
        }

        // Create Payment Entry (company pays employee)
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Accounting.Entities.PaymentEntry, Guid>>();
        var paymentNumber = await numberGenerator.GenerateAsync("PaymentEntry", ec.CompanyId);

        var defaultDebitAccountId = ec.PayableAccountId ?? company?.DefaultExpenseAccountId;
        var pe = new MyERP.Accounting.Entities.PaymentEntry(
            GuidGenerator.Create(),
            ec.CompanyId,
            MyERP.Accounting.PaymentType.Pay,
            MalaysiaTime.Today,
            reimbursableAmount,
            effectivePaidFromAccountId,
            defaultDebitAccountId ?? effectivePaidFromAccountId,
            ec.TenantId);

        pe.PaymentNumber = paymentNumber;
        pe.PartyType = "Employee";
        pe.PartyId = ec.EmployeeId;
        pe.Notes = $"Reimbursement for expense claim {ec.ExpenseType} (Posted: {ec.PostingDate:yyyy-MM-dd})";

        // Reference row: this is what ExpenseClaimPaymentStatusJob matches on (ReferenceType ==
        // "ExpenseClaim") to keep TotalAmountReimbursed in sync.
        pe.References.Add(new MyERP.Accounting.Entities.PaymentEntryReference(
            GuidGenerator.Create(), pe.Id, "ExpenseClaim", ec.Id,
            totalAmount: ec.TotalSanctionedAmount, outstandingAmount: reimbursableAmount,
            allocatedAmount: reimbursableAmount));

        await peRepo.InsertAsync(pe, autoSave: true);

        pe.Submit();
        pe.Post();
        await peRepo.UpdateAsync(pe, autoSave: true);

        var postingDate = pe.PostingDate.Date;
        var fyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Accounting.Entities.FiscalYear, Guid>>();
        var fyQuery = await fyRepo.GetQueryableAsync();
        var fy = fyQuery
            .Where(f => f.CompanyId == ec.CompanyId)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= postingDate && f.EndDate.Date >= postingDate);
        if (fy == null || fy.IsClosed)
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", pe.PostingDate.ToString("yyyy-MM-dd"))
                .WithData("fiscalYear", fy?.Name ?? "None");
        var fiscalYearId = fy.Id;

        string? jeNumber = null;
        try
        {
            jeNumber = await numberGenerator.GenerateAsync("JE", ec.CompanyId);
        }
        catch
        {
            jeNumber = $"EC-{postingDate:yyyyMMdd}-{pe.Id.ToShortCode()}";
        }

        var je = new MyERP.Accounting.Entities.JournalEntry(
            GuidGenerator.Create(), ec.CompanyId, fiscalYearId, pe.PostingDate, ec.TenantId)
        {
            EntryNumber = jeNumber,
            ReferenceType = "PaymentEntry",
            ReferenceId = pe.Id,
            Narration = $"Expense claim reimbursement for {ec.EmployeeName} ({paymentNumber})",
        };

        // Per ERPNext expense_claim.py: recognize full sanctioned expense (reimbursable cash + employee advance offset)
        // and clear the Employee Advance account on the credit side so advances are never left dangling on the balance sheet.
        var advanceOffsetToClear = ec.AdvanceAmount > 0 && advancePe != null && advancePe.PaidToAccountId != Guid.Empty
            ? ec.AdvanceAmount
            : 0m;
        var totalExpenseToBook = reimbursableAmount + advanceOffsetToClear;

        var claimedTotal = ec.Expenses.Sum(e => e.Amount);
        if (claimedTotal > 0)
        {
            var expenses = ec.Expenses.ToList();
            decimal allocated = 0;
            for (int i = 0; i < expenses.Count; i++)
            {
                var expense = expenses[i];
                var share = i == expenses.Count - 1
                    ? totalExpenseToBook - allocated
                    : Math.Round(expense.Amount / claimedTotal * totalExpenseToBook, 2);
                allocated += share;
                if (share <= 0) continue;

                // Never fall back to effectivePaidFromAccountId — DR Bank / CR Bank recognizes RM 0 expense.
                var lineDebitAccountId = expense.ExpenseAccountId ?? ec.PayableAccountId ?? company?.DefaultExpenseAccountId;
                if (!lineDebitAccountId.HasValue || lineDebitAccountId.Value == effectivePaidFromAccountId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Configure an Expense Account on each expense line, a Payable Account on the claim, or a Default Expense Account on the Company before reimbursing.");
                }

                je.AddLine(
                    accountId: lineDebitAccountId.Value,
                    amount: share,
                    isDebit: true,
                    description: expense.Description,
                    costCenterId: company?.DefaultCostCenterId);
            }
        }
        else
        {
            var fallbackDebitAccountId = ec.PayableAccountId ?? company?.DefaultExpenseAccountId;
            if (!fallbackDebitAccountId.HasValue || fallbackDebitAccountId.Value == effectivePaidFromAccountId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Configure a Payable Account on the claim or a Default Expense Account on the Company before reimbursing.");
            }

            je.AddLine(
                accountId: fallbackDebitAccountId.Value,
                amount: totalExpenseToBook,
                isDebit: true,
                description: $"Expense claim reimbursement ({paymentNumber})",
                costCenterId: company?.DefaultCostCenterId);
        }
        je.AddLine(effectivePaidFromAccountId, reimbursableAmount, isDebit: false, description: "Expense claim reimbursement");
        if (advanceOffsetToClear > 0 && advancePe != null)
        {
            je.AddLine(advancePe.PaidToAccountId, advanceOffsetToClear, isDebit: false, description: $"Employee advance offset ({advancePe.PaymentNumber ?? advancePe.Id.ToString()})");
        }

        je.Post();
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Accounting.Entities.JournalEntry, Guid>>();
        await jeRepo.InsertAsync(je, autoSave: true);

        // Update expense claim with reimbursement amount
        ec.TotalAmountReimbursed += reimbursableAmount;
        await _repository.UpdateAsync(ec, autoSave: true);

        return pe.Id;
    }

    /// <summary>
    /// Per ERPNext expense_claim.py: only the claimant's reporting manager (or an HR-manager
    /// role) may approve/reject. Unlike LeaveApplication, ExpenseClaim never stored an approver
    /// field to begin with (its ApprovalStatusBy is dead/unused) — resolved dynamically from the
    /// claimant's ReportsToEmployeeId here instead, matching ERPNext's own get_approvers()
    /// approach even more directly than the stored-field pattern used for Leave. Same
    /// incremental-adoption behavior: a no-op until ReportsTo/UserId are both linked.
    /// </summary>
    private async Task ValidateActingUserIsApproverAsync(ExpenseClaim ec)
    {
        var claimant = await _employeeRepository.FindAsync(ec.EmployeeId);
        if (claimant?.ReportsToEmployeeId == null)
        {
            return;
        }

        var manager = await _employeeRepository.FindAsync(claimant.ReportsToEmployeeId.Value);
        if (manager?.UserId == null)
        {
            return;
        }

        if (manager.UserId != CurrentUser.Id)
        {
            throw new BusinessException("MyERP:HR:009", "Only the claimant's reporting manager may approve or reject this expense claim.");
        }
    }
}

