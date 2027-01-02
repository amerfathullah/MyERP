using System;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.HumanResources.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Services;

namespace MyERP.HumanResources.DomainServices;

/// <summary>
/// Domain service for Expense Claim business rules.
/// Handles reimbursement calculation, advance linkage validation, and payment creation.
/// Per DO-NOT: "Allow expense claim GL posting without verifying advance linkage (double-payment risk)"
/// </summary>
public class ExpenseClaimManager : DomainService
{
    /// <summary>
    /// Calculates the reimbursable amount for an expense claim.
    /// Reimbursable = TotalSanctioned - AdvanceAmount - AlreadyReimbursed.
    /// Returns 0 if nothing pending.
    /// </summary>
    public decimal CalculateReimbursableAmount(ExpenseClaim claim)
    {
        var pending = claim.TotalSanctionedAmount - claim.AdvanceAmount - claim.TotalAmountReimbursed;
        return Math.Max(0, pending);
    }

    /// <summary>
    /// Validates that the claim can be reimbursed.
    /// Must be Submitted and have pending reimbursable amount.
    /// </summary>
    public void ValidateForReimbursement(ExpenseClaim claim)
    {
        if (claim.Status != DocumentStatus.Submitted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("currentStatus", claim.Status.ToString())
                .WithData("action", "Reimburse");
        }

        var reimbursable = CalculateReimbursableAmount(claim);
        if (reimbursable <= 0)
        {
            throw new BusinessException("MyERP:14003")
                .WithData("claimId", claim.Id)
                .WithData("totalSanctioned", claim.TotalSanctionedAmount)
                .WithData("advance", claim.AdvanceAmount)
                .WithData("alreadyReimbursed", claim.TotalAmountReimbursed);
        }
    }

    /// <summary>
    /// Returns true when the submitted Expense Claim is 100% covered by a linked Employee Advance
    /// (zero cash reimbursement needed, only GL expense recognition clearing Employee Advance).
    /// </summary>
    public bool CanSettleAdvanceOnly(ExpenseClaim claim)
    {
        return claim.Status == DocumentStatus.Submitted
            && CalculateReimbursableAmount(claim) == 0m
            && claim.AdvanceAmount > 0m
            && claim.AdvancePaymentEntryId.HasValue
            && claim.TotalAmountReimbursed == 0m;
    }

    /// <summary>
    /// Validates advance payment linkage is consistent.
    /// If advance is linked, AdvanceAmount must not exceed the Payment Entry amount.
    /// Prevents double-payment when both advance and reimbursement are processed.
    /// </summary>
    public void ValidateAdvanceLinkage(ExpenseClaim claim, decimal? advancePaymentAmount)
    {
        if (claim.AdvancePaymentEntryId.HasValue && advancePaymentAmount.HasValue)
        {
            if (claim.AdvanceAmount > advancePaymentAmount.Value)
            {
                throw new BusinessException("MyERP:14005")
                    .WithData("advanceAmount", claim.AdvanceAmount)
                    .WithData("paymentAmount", advancePaymentAmount.Value);
            }
        }
    }

    /// <summary>
    /// Full advance linkage check per ERPNext expense_claim.py: verifies the referenced Payment Entry
    /// exists, is not cancelled, matches the claim's Company and Employee (when set), and that
    /// cumulative AdvanceAmount across active claims does not exceed the advance Payment Entry total.
    /// </summary>
    public void ValidateAdvancePayment(
        ExpenseClaim claim,
        PaymentEntry? advancePayment,
        decimal alreadyClaimedAdvanceOnSamePe = 0m)
    {
        if (!claim.AdvancePaymentEntryId.HasValue)
            return;

        if (advancePayment == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                .WithData("detail", $"Linked advance Payment Entry {claim.AdvancePaymentEntryId} was not found.");
        }

        if (advancePayment.Status == DocumentStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot link a cancelled advance Payment Entry to an Expense Claim.");
        }

        if (advancePayment.CompanyId != claim.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Linked advance Payment Entry belongs to a different company.");
        }

        if (advancePayment.PartyId.HasValue && advancePayment.PartyId.Value != claim.EmployeeId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Linked advance Payment Entry belongs to a different employee.");
        }

        var cumulativeAdvance = claim.AdvanceAmount + Math.Max(0m, alreadyClaimedAdvanceOnSamePe);
        if (cumulativeAdvance > advancePayment.PaidAmount)
        {
            throw new BusinessException("MyERP:14005")
                .WithData("advanceAmount", cumulativeAdvance)
                .WithData("paymentAmount", advancePayment.PaidAmount);
        }
    }
}
