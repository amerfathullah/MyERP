using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.PaymentEntries.Default)]
public class PaymentRequestAppService : ApplicationService, IPaymentRequestAppService
{
    private readonly IRepository<PaymentRequest, Guid> _repository;
    public PaymentRequestAppService(IRepository<PaymentRequest, Guid> repository) => _repository = repository;

    public async Task<PagedResultDto<PaymentRequestDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter.Trim().ToLower();
            query = query.Where(x =>
                (x.PartyName != null && x.PartyName.ToLower().Contains(filter))
                || (x.ReferenceNumber != null && x.ReferenceNumber.ToLower().Contains(filter))
                || x.ReferenceDoctype.ToLower().Contains(filter)
                || x.PaymentRequestType.ToLower().Contains(filter)
                || (x.EmailTo != null && x.EmailTo.ToLower().Contains(filter))
                || (x.PaymentGateway != null && x.PaymentGateway.ToLower().Contains(filter)));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<PaymentRequestStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(x => x.CreationTime >= input.FromDate.Value);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.CreationTime <= input.ToDate.Value.Date.AddDays(1).AddTicks(-1));

        var totalCount = query.Count();
        var items = query.OrderByDescending(p => p.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<PaymentRequestDto>(totalCount, items.Select(x => ObjectMapper.Map<PaymentRequest, PaymentRequestDto>(x)).ToList());
    }

    public async Task<PaymentRequestDto> GetAsync(Guid id)
    {
        var pr = await _repository.GetAsync(id);
        return ObjectMapper.Map<PaymentRequest, PaymentRequestDto>(pr);
    }

    [Authorize(MyERPPermissions.PaymentEntries.Create)]
    public async Task<PaymentRequestDto> CreateAsync(CreatePaymentRequestDto input)
    {
        PaymentRequest.ValidateReferenceDoctype(input.ReferenceDoctype);

        if (input.GrandTotal <= 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "GrandTotal");
        }

        var effectiveRequestType = string.Equals(input.PartyType, "Supplier", StringComparison.OrdinalIgnoreCase)
            || string.Equals(input.ReferenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase)
            || string.Equals(input.ReferenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase)
            ? "Outward"
            : "Inward";

        PaymentRequest.ValidatePaymentRoute(effectiveRequestType, input.BankAccountId, input.PaymentGateway);

        decimal maxPayable = decimal.MaxValue;
        bool isAlreadyPaid = false;
        string? referenceNumber = null;
        string? orderCurrency = null;
        decimal orderExchangeRate = 1m;
        Guid? resolvedPartyId = null;

        // Per ERPNext PR #46626 / commit 913c60d77b: correct payment request amount
        // Outstanding amount / order balance validation
        if (string.Equals(input.ReferenceDoctype, "SalesInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            var si = await siRepo.FindAsync(input.ReferenceId);
            EnsureReferenceUsable(si, si?.Status == Core.DocumentStatus.Cancelled, input.ReferenceDoctype);
            if (si != null)
            {
                if (input.CompanyId != Guid.Empty && si.CompanyId != Guid.Empty && si.CompanyId != input.CompanyId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("referenceType", input.ReferenceDoctype)
                        .WithData("referenceCompany", si.CompanyId)
                        .WithData("documentCompany", input.CompanyId);
                }
                PaymentRequest.ValidatePartyMatchesReference(input.PartyType, input.PartyId, input.ReferenceDoctype, "Customer", si.CustomerId);
                resolvedPartyId = si.CustomerId;
                referenceNumber = si.InvoiceNumber;
                if (si.OutstandingAmount <= 0)
                {
                    isAlreadyPaid = true;
                }
                maxPayable = si.OutstandingAmount;
            }
        }
        else if (string.Equals(input.ReferenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var pi = await piRepo.FindAsync(input.ReferenceId);
            EnsureReferenceUsable(pi, pi?.Status == Core.DocumentStatus.Cancelled, input.ReferenceDoctype);
            if (pi != null)
            {
                if (input.CompanyId != Guid.Empty && pi.CompanyId != Guid.Empty && pi.CompanyId != input.CompanyId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("referenceType", input.ReferenceDoctype)
                        .WithData("referenceCompany", pi.CompanyId)
                        .WithData("documentCompany", input.CompanyId);
                }
                PaymentRequest.ValidatePartyMatchesReference(input.PartyType, input.PartyId, input.ReferenceDoctype, "Supplier", pi.SupplierId);
                resolvedPartyId = pi.SupplierId;
                referenceNumber = pi.InvoiceNumber;
                if (pi.OutstandingAmount <= 0)
                {
                    isAlreadyPaid = true;
                }
                maxPayable = pi.OutstandingAmount;
            }
        }
        else if (string.Equals(input.ReferenceDoctype, "SalesOrder", StringComparison.OrdinalIgnoreCase))
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(input.ReferenceId);
            EnsureReferenceUsable(so, so?.Status == Core.DocumentStatus.Cancelled, input.ReferenceDoctype);
            if (so != null)
            {
                if (input.CompanyId != Guid.Empty && so.CompanyId != Guid.Empty && so.CompanyId != input.CompanyId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("referenceType", input.ReferenceDoctype)
                        .WithData("referenceCompany", so.CompanyId)
                        .WithData("documentCompany", input.CompanyId);
                }
                PaymentRequest.ValidatePartyMatchesReference(input.PartyType, input.PartyId, input.ReferenceDoctype, "Customer", so.CustomerId);
                resolvedPartyId = so.CustomerId;
                referenceNumber = so.OrderNumber;
                orderCurrency = so.CurrencyCode;
                orderExchangeRate = so.ExchangeRate;
                // Per ERPNext commit b570d97b4d: convert advance amount based on transaction currency
                var advanceAmount = so.AdvancePaid;
                if (so.ExchangeRate > 0 && so.ExchangeRate != 1m && !string.Equals(so.CurrencyCode, input.Currency, StringComparison.OrdinalIgnoreCase))
                {
                    advanceAmount = Math.Round(so.AdvancePaid / so.ExchangeRate, 2);
                }
                var remainingOrderAmount = so.GrandTotal - advanceAmount;
                if (remainingOrderAmount <= 0)
                {
                    isAlreadyPaid = true;
                }
                maxPayable = Math.Max(0, remainingOrderAmount);
            }
        }
        else if (string.Equals(input.ReferenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
            var po = await poRepo.FindAsync(input.ReferenceId);
            EnsureReferenceUsable(po, po?.Status == Core.DocumentStatus.Cancelled, input.ReferenceDoctype);
            if (po != null)
            {
                if (input.CompanyId != Guid.Empty && po.CompanyId != Guid.Empty && po.CompanyId != input.CompanyId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("referenceType", input.ReferenceDoctype)
                        .WithData("referenceCompany", po.CompanyId)
                        .WithData("documentCompany", input.CompanyId);
                }
                PaymentRequest.ValidatePartyMatchesReference(input.PartyType, input.PartyId, input.ReferenceDoctype, "Supplier", po.SupplierId);
                resolvedPartyId = po.SupplierId;
                referenceNumber = po.OrderNumber;
                orderCurrency = po.CurrencyCode;
                orderExchangeRate = po.ExchangeRate;
                // Per ERPNext commit b570d97b4d: convert advance amount based on transaction currency
                var advanceAmount = po.AdvancePaid;
                if (po.ExchangeRate > 0 && po.ExchangeRate != 1m && !string.Equals(po.CurrencyCode, input.Currency, StringComparison.OrdinalIgnoreCase))
                {
                    advanceAmount = Math.Round(po.AdvancePaid / po.ExchangeRate, 2);
                }
                var remainingOrderAmount = po.GrandTotal - advanceAmount;
                if (remainingOrderAmount <= 0)
                {
                    isAlreadyPaid = true;
                }
                maxPayable = Math.Max(0, remainingOrderAmount);
            }
        }

        if (isAlreadyPaid)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvoiceAlreadySettled);
        }

        if (maxPayable != decimal.MaxValue)
        {
            var existingPrQuery = await _repository.GetQueryableAsync();
            var existingPrAmount = existingPrQuery
                .Where(p => p.ReferenceDoctype == input.ReferenceDoctype
                            && p.ReferenceId == input.ReferenceId
                            && p.Status != PaymentRequestStatus.Cancelled
                            && p.Status != PaymentRequestStatus.Paid
                            && p.Status != PaymentRequestStatus.Failed)
                .Sum(p => p.OutstandingAmount);

            // Per ERPNext PR #72137 (commit 77ffa99d51): don't re-request amounts already paid
            // against an order's invoices (excluding advances moved from the order, which are
            // already counted in AdvancePaid).
            if (string.Equals(input.ReferenceDoctype, "SalesOrder", StringComparison.OrdinalIgnoreCase)
                || string.Equals(input.ReferenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
            {
                existingPrAmount += await GetRequestedAmountPaidOnInvoicesAsync(
                    input.ReferenceDoctype,
                    input.ReferenceId,
                    existingPrQuery,
                    string.Equals(orderCurrency, input.Currency, StringComparison.OrdinalIgnoreCase) ? 1m : orderExchangeRate);
            }

            var remainingAllowed = Math.Round(maxPayable - existingPrAmount, 2, MidpointRounding.AwayFromZero);
            if (remainingAllowed <= 0)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PaymentRequestAlreadyCreated);
            }

            // ERPNext validate_payment_request_amount: refuse the excess, never lower it silently
            if (input.GrandTotal > remainingAllowed)
            {
                throw ExceedsRemaining(input.GrandTotal, remainingAllowed, input.ReferenceDoctype);
            }
        }

        var effectivePartyId = input.PartyId != Guid.Empty ? input.PartyId : (resolvedPartyId ?? Guid.Empty);
        var partyName = input.PartyName;
        var emailTo = input.EmailTo;
        if (effectivePartyId != Guid.Empty && (string.IsNullOrWhiteSpace(partyName) || string.IsNullOrWhiteSpace(emailTo)))
        {
            var (resolvedName, resolvedEmail) = await ResolvePartyContactAsync(input.PartyType, effectivePartyId);
            if (string.IsNullOrWhiteSpace(partyName)) partyName = resolvedName;
            if (string.IsNullOrWhiteSpace(emailTo)) emailTo = resolvedEmail;
        }

        var isSubscription = input.IsASubscription;
        var subscriptionId = input.SubscriptionId;

        if (!isSubscription && input.ReferenceDoctype == "SalesInvoice")
        {
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            var si = await siRepo.FindAsync(input.ReferenceId);
            if (si?.SubscriptionId != null)
            {
                isSubscription = true;
                subscriptionId = si.SubscriptionId;
            }
        }
        else if (!isSubscription && input.ReferenceDoctype == "PurchaseInvoice")
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var pi = await piRepo.FindAsync(input.ReferenceId);
            if (pi?.SubscriptionId != null)
            {
                isSubscription = true;
                subscriptionId = pi.SubscriptionId;
            }
        }
        else if (!isSubscription && input.ReferenceDoctype == "Subscription")
        {
            isSubscription = true;
            subscriptionId = input.ReferenceId;
        }

        var isOutward = string.Equals(effectiveRequestType, "Outward", StringComparison.OrdinalIgnoreCase);
        var pr = new PaymentRequest(GuidGenerator.Create(), input.CompanyId,
            input.ReferenceDoctype, input.ReferenceId, effectivePartyId, input.PartyType,
            input.GrandTotal, CurrentTenant.Id)
        {
            ReferenceNumber = referenceNumber,
            PartyName = partyName,
            Currency = string.IsNullOrWhiteSpace(input.Currency) ? "MYR" : input.Currency.Trim(),
            EmailTo = string.IsNullOrWhiteSpace(emailTo) ? null : emailTo.Trim(),
            Subject = string.IsNullOrWhiteSpace(input.Subject) ? null : input.Subject.Trim(),
            Message = string.IsNullOrWhiteSpace(input.Message) ? null : input.Message.Trim(),
            PaymentGateway = isOutward || string.IsNullOrWhiteSpace(input.PaymentGateway) ? null : input.PaymentGateway.Trim(),
            PaymentUrl = isOutward || string.IsNullOrWhiteSpace(input.PaymentUrl) ? null : input.PaymentUrl.Trim(),
            IsASubscription = isSubscription,
            SubscriptionId = subscriptionId,
            BankAccountId = input.BankAccountId,
            MuteEmail = input.MuteEmail,
        };

        if (input.BankAccountId.HasValue)
        {
            var bankAccountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BankAccount, Guid>>();
            var bankAccount = await bankAccountRepo.FindAsync(input.BankAccountId.Value);
            pr.ValidateBankAccount(bankAccount, input.BankAccountId);
        }

        if (!isOutward)
        {
            // Without a subject or message the customer could not be emailed
            var (subject, message) = SuggestEmailText(pr.PaymentRequestType, pr.PartyName, pr.Currency, pr.GrandTotal, pr.ReferenceNumber ?? pr.ReferenceDoctype);
            pr.Subject ??= subject;
            pr.Message ??= message;
        }

        await _repository.InsertAsync(pr);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PaymentRequest", pr.Id,
            "Created", pr.CompanyId,
            pr.PartyName ?? pr.Id.ToShortCode(), "Draft", "Draft",
            CurrentUser.Id,
            $"Payment request created for party '{pr.PartyName}' with amount {pr.GrandTotal:C}", CurrentTenant.Id));

        return ObjectMapper.Map<PaymentRequest, PaymentRequestDto>(pr);
    }

    [Authorize(MyERPPermissions.PaymentEntries.Edit)]
    public async Task<PaymentRequestDto> UpdateAsync(Guid id, UpdatePaymentRequestDto input)
    {
        var pr = await _repository.GetAsync(id);
        if (pr.Status != PaymentRequestStatus.Draft)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft Payment Requests can be updated.");
        }

        if (input.GrandTotal <= 0m)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "GrandTotal");
        }

        var remainingAllowed = await CalculateRemainingAllowedForReferenceAsync(
            pr.ReferenceDoctype, pr.ReferenceId, input.Currency, excludePaymentRequestId: pr.Id);
        if (remainingAllowed.HasValue)
        {
            if (remainingAllowed.Value <= 0m)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PaymentRequestAlreadyCreated);
            }
            if (input.GrandTotal > remainingAllowed.Value)
            {
                throw ExceedsRemaining(input.GrandTotal, remainingAllowed.Value, pr.ReferenceDoctype);
            }
        }

        if (input.BankAccountId.HasValue)
        {
            var bankAccountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BankAccount, Guid>>();
            var bankAccount = await bankAccountRepo.FindAsync(input.BankAccountId.Value);
            pr.ValidateBankAccount(bankAccount, input.BankAccountId);
        }

        pr.UpdateDraft(
            input.GrandTotal,
            input.Currency,
            input.BankAccountId,
            input.PaymentGateway,
            input.PaymentUrl,
            input.EmailTo,
            input.Subject,
            input.Message);
        pr.MuteEmail = input.MuteEmail;

        await _repository.UpdateAsync(pr);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator?.Create() ?? Guid.NewGuid(), "PaymentRequest", pr.Id,
                "Updated", pr.CompanyId,
                pr.PartyName ?? pr.Id.ToShortCode(), "Draft", "Draft",
                CurrentUser?.Id,
                $"Payment request updated to amount {pr.GrandTotal:C}", CurrentTenant?.Id));
        }

        return ObjectMapper.Map<PaymentRequest, PaymentRequestDto>(pr);
    }

    [Authorize(MyERPPermissions.PaymentEntries.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var pr = await _repository.GetAsync(id);
        if (pr.Status != PaymentRequestStatus.Draft)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft Payment Requests can be deleted.");
        }

        await _repository.DeleteAsync(pr);
    }

    [Authorize(MyERPPermissions.PaymentEntries.Submit)]
    public async Task<PaymentRequestDto> SubmitAsync(Guid id)
    {
        var pr = await _repository.GetAsync(id);
        pr.ValidatePaymentDestination();
        pr.Submit();

        // The request stands even when the email cannot go out: the user is told and can send it again
        string? emailWarning = null;
        if (pr.PaymentRequestType == "Inward" && !pr.MuteEmail)
        {
            emailWarning = await EmailSender.TrySendAsync(pr);
            if (emailWarning == null)
                pr.LastEmailSentAt = Clock.Now;
        }

        await _repository.UpdateAsync(pr);
        await SyncReferenceAdvancePaymentStatusAsync(pr);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PaymentRequest", pr.Id,
            "Submitted", pr.CompanyId,
            pr.PartyName ?? pr.Id.ToShortCode(), "Draft", "Requested",
            CurrentUser.Id,
            $"Payment request submitted for party '{pr.PartyName}'", CurrentTenant.Id));

        var dto = ObjectMapper.Map<PaymentRequest, PaymentRequestDto>(pr);
        dto.EmailWarning = emailWarning;
        return dto;
    }

    public async Task<List<PaymentRequestPaymentDto>> GetPaymentsAsync(Guid id)
    {
        var settlementRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentRequestSettlement, Guid>>();
        var settlements = await settlementRepo.GetListAsync(s => s.PaymentRequestId == id);
        return settlements
            .OrderByDescending(s => s.CreationTime)
            .Select(ObjectMapper.Map<PaymentRequestSettlement, PaymentRequestPaymentDto>)
            .ToList();
    }

    private static (string Subject, string Message) SuggestEmailText(
        string paymentRequestType, string? partyName, string currency, decimal amount, string referenceLabel) =>
        ($"Payment Request for {referenceLabel}", paymentRequestType == "Inward"
            ? $"Dear {partyName ?? "Customer"}, please process payment of {currency} {amount:0.00} for {referenceLabel}."
            : $"Payment request of {currency} {amount:0.00} for {referenceLabel} to {partyName ?? "Supplier"}.");

    private PaymentRequestEmailSender EmailSender =>
        LazyServiceProvider.LazyGetRequiredService<PaymentRequestEmailSender>();

    private static void EnsureReferenceUsable(object? reference, bool isCancelled, string referenceDoctype)
    {
        if (reference == null || isCancelled)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", reference == null
                    ? $"The {referenceDoctype} to request payment for does not exist."
                    : $"Payment cannot be requested for a cancelled {referenceDoctype}.");
        }
    }

    private static Volo.Abp.BusinessException ExceedsRemaining(decimal requested, decimal remaining, string referenceDoctype) =>
        new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("detail", $"Requested amount {requested:0.00} exceeds remaining payable amount {remaining:0.00} for {referenceDoctype}.");

    [Authorize(MyERPPermissions.PaymentEntries.Submit)]
    public async Task<PaymentRequestDto> CancelAsync(Guid id)
    {
        var pr = await _repository.GetAsync(id);
        await ValidateNoActivePaymentOrderAsync(pr.Id);
        var previousStatus = pr.Status.ToString();
        pr.Cancel();
        await _repository.UpdateAsync(pr);
        await SyncReferenceAdvancePaymentStatusAsync(pr, isCancel: true);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PaymentRequest", pr.Id,
            "Cancelled", pr.CompanyId,
            pr.PartyName ?? pr.Id.ToShortCode(), previousStatus, "Cancelled",
            CurrentUser.Id,
            $"Payment request cancelled for party '{pr.PartyName}'", CurrentTenant.Id));

        return ObjectMapper.Map<PaymentRequest, PaymentRequestDto>(pr);
    }

    [Authorize(MyERPPermissions.PaymentEntries.Submit)]
    public async Task<PaymentRequestDto> MarkFailedAsync(Guid id, string? reason = null)
    {
        var pr = await _repository.GetAsync(id);
        pr.MarkFailed();
        await _repository.UpdateAsync(pr);
        await SyncReferenceAdvancePaymentStatusAsync(pr, isCancel: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            var detail = string.IsNullOrWhiteSpace(reason)
                ? $"Payment request marked failed for party '{pr.PartyName}'"
                : $"Payment request marked failed: {reason.Trim()}";
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator?.Create() ?? Guid.NewGuid(), "PaymentRequest", pr.Id,
                "Failed", pr.CompanyId,
                pr.PartyName ?? pr.Id.ToShortCode(), "Initiated", "Failed",
                CurrentUser?.Id, detail, CurrentTenant?.Id));
        }

        return ObjectMapper.Map<PaymentRequest, PaymentRequestDto>(pr);
    }

    [Authorize(MyERPPermissions.PaymentEntries.Submit)]
    public async Task<PaymentRequestDto> RetryAsync(Guid id)
    {
        var pr = await _repository.GetAsync(id);
        pr.Retry();
        await _repository.UpdateAsync(pr);
        await SyncReferenceAdvancePaymentStatusAsync(pr);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator?.Create() ?? Guid.NewGuid(), "PaymentRequest", pr.Id,
                "Retried", pr.CompanyId,
                pr.PartyName ?? pr.Id.ToShortCode(), "Failed", "Initiated",
                CurrentUser?.Id,
                $"Payment request re-initiated for party '{pr.PartyName}'", CurrentTenant?.Id));
        }

        return ObjectMapper.Map<PaymentRequest, PaymentRequestDto>(pr);
    }

    /// <summary>
    /// Creates, submits, and posts a real Payment Entry for everything still outstanding on this request.
    /// Posting settles the request. For part of the amount, or other accounts, a Payment Entry is made
    /// from the payment form with <see cref="CreatePaymentEntryDto.PaymentRequestId"/>.
    /// </summary>
    [Authorize(MyERPPermissions.PaymentEntries.Create)]
    public async Task<PaymentRequestDto> PayAsync(Guid id)
    {
        var pr = await _repository.GetAsync(id);

        // Per ERPNext PR #72137 (commit 5f6da989bf): a gateway/callback can confirm the same
        // payment twice; when already Paid with a linked Payment Entry, return idempotently
        // without creating a duplicate Payment Entry.
        if (pr.Status == PaymentRequestStatus.Paid && pr.PaymentEntryId.HasValue)
        {
            return ObjectMapper.Map<PaymentRequest, PaymentRequestDto>(pr);
        }

        if (!pr.IsOpen)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only an Initiated or Partially Paid Payment Request can create a Payment Entry.");

        if (pr.OutstandingAmount <= 0)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "OutstandingAmount");

        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.Company, Guid>>();
        var company = await companyRepo.GetAsync(pr.CompanyId);

        // Per ERPNext PR #72137 (commit 4c2ef737fe): pay into the bank account named on the Payment Request
        // when configured, falling back to the company default bank account. An Outward request names the
        // supplier's account, which the money goes to, not the one it leaves.
        Guid? bankGlAccountId = null;
        if (pr.BankAccountId.HasValue)
        {
            var bankAccountRepo = LazyServiceProvider.LazyGetService<IRepository<BankAccount, Guid>>();
            if (bankAccountRepo != null)
            {
                var prBankAccount = await bankAccountRepo.FindAsync(pr.BankAccountId.Value);
                if (prBankAccount is { IsCompanyAccount: true } && prBankAccount.AccountId != Guid.Empty)
                {
                    bankGlAccountId = prBankAccount.AccountId;
                }
            }
        }
        bankGlAccountId ??= company.DefaultBankAccountId;

        if (!bankGlAccountId.HasValue)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("reason", "No default bank account configured. Set Default Bank Account in Company settings.");

        var isReceive = pr.PaymentRequestType == "Inward";
        Guid partyAccountId;
        if (isReceive)
        {
            if (!company.DefaultReceivableAccountId.HasValue)
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                    .WithData("reason", "No default receivable account configured. Set Default Receivable Account in Company settings.");
            partyAccountId = company.DefaultReceivableAccountId.Value;
            if (pr.ReferenceDoctype == "SalesInvoice")
            {
                // A discounted invoice no longer sits in the default receivable account
                var discountingAccounts = LazyServiceProvider.LazyGetService<InvoiceDiscountingAccountResolver>();
                if (discountingAccounts != null)
                    partyAccountId = await discountingAccounts.GetPartyAccountAsync(pr.ReferenceId) ?? partyAccountId;
            }
        }
        else
        {
            if (!company.DefaultPayableAccountId.HasValue)
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                    .WithData("reason", "No default payable account configured. Set Default Payable Account in Company settings.");
            partyAccountId = company.DefaultPayableAccountId.Value;
        }

        decimal exchangeRate = 1m;
        if (!string.IsNullOrWhiteSpace(pr.Currency)
            && !string.Equals(pr.Currency, company.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            exchangeRate = await ResolveReferenceExchangeRateAsync(pr.ReferenceDoctype, pr.ReferenceId);
        }

        // Same Receive/Pay -> PaidFrom/PaidTo convention as the Angular payment-entry form's own
        // resolveAccounts() (Receive: PaidFrom=Receivable, PaidTo=Bank; Pay: PaidFrom=Bank, PaidTo=Payable).
        var input = new CreatePaymentEntryDto
        {
            CompanyId = pr.CompanyId,
            PaymentType = isReceive ? PaymentType.Receive : PaymentType.Pay,
            PostingDate = MalaysiaTime.Today,
            PaidAmount = pr.OutstandingAmount,
            PaidFromAccountId = isReceive ? partyAccountId : bankGlAccountId.Value,
            PaidToAccountId = isReceive ? bankGlAccountId.Value : partyAccountId,
            PartyType = pr.PartyType,
            PartyId = pr.PartyId,
            // Bank payments require a reference no + date (ERPNext validate_transaction_reference).
            ReferenceNumber = pr.ReferenceNumber ?? $"PR-{pr.Id.ToShortCode()}",
            ReferenceDate = MalaysiaTime.Today,
            PaymentCurrency = pr.Currency,
            ExchangeRate = exchangeRate,
            PaymentRequestId = pr.Id,
        };

        if (pr.ReferenceDoctype is "SalesInvoice" or "PurchaseInvoice")
        {
            input.AgainstInvoiceId = pr.ReferenceId;
            input.AgainstInvoiceType = pr.ReferenceDoctype;
        }
        else if (pr.ReferenceDoctype is "SalesOrder" or "PurchaseOrder")
        {
            input.AgainstOrderId = pr.ReferenceId;
            input.AgainstOrderType = pr.ReferenceDoctype;
        }

        var peService = LazyServiceProvider.LazyGetRequiredService<IPaymentEntryAppService>();
        var pe = await peService.CreateAsync(input);
        await peService.SubmitAsync(pe.Id);
        await peService.PostAsync(pe.Id);

        pr.RecordPaymentIdempotent(pe.Id);
        await _repository.UpdateAsync(pr, autoSave: true);
        await SyncReferenceAdvancePaymentStatusAsync(pr, explicitStatus: "Fully Paid");

        var activityLogRepo2 = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo2.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PaymentRequest", pr.Id,
            "Paid", pr.CompanyId,
            pr.PartyName ?? pr.Id.ToShortCode(), "Requested", "Paid",
            CurrentUser.Id,
            $"Payment request settled via Payment Entry {pe.PaymentNumber ?? pe.Id.ToShortCode()}", CurrentTenant.Id));

        return ObjectMapper.Map<PaymentRequest, PaymentRequestDto>(pr);
    }

    /// <summary>
    /// Emails the bank details or the payment link of an open Inward request, and fails when it cannot be sent.
    /// </summary>
    [Authorize(MyERPPermissions.PaymentEntries.Submit)]
    public async Task<ResendPaymentEmailResultDto> ResendPaymentEmailAsync(Guid id)
    {
        var pr = await _repository.GetAsync(id);
        if (!pr.IsOpen || pr.PaymentRequestType != "Inward")
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Payment emails can only be sent for a submitted Inward Payment Request that is not fully paid.");
        }

        var problem = await EmailSender.TrySendAsync(pr);
        if (problem != null)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", problem);
        }

        pr.LastEmailSentAt = Clock.Now;
        await _repository.UpdateAsync(pr);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator?.Create() ?? Guid.NewGuid(), "PaymentRequest", pr.Id,
                "ResentEmail", pr.CompanyId,
                pr.PartyName ?? pr.Id.ToShortCode(), pr.Status.ToString(), pr.Status.ToString(),
                CurrentUser?.Id,
                $"Payment email sent to {pr.EmailTo}", CurrentTenant?.Id));
        }

        return new ResendPaymentEmailResultDto
        {
            Success = true,
            Message = $"Payment email sent to {pr.EmailTo}",
            SentTo = pr.EmailTo
        };
    }

    /// <summary>
    /// Gets comprehensive summary metrics and capability flags for Payment Request (Gotcha #6012).
    /// </summary>
    public async Task<PaymentRequestSummaryDto> GetSummaryAsync(Guid id)
    {
        var pr = await _repository.GetAsync(id);
        return new PaymentRequestSummaryDto
        {
            Id = pr.Id,
            PaymentRequestType = pr.PaymentRequestType,
            ReferenceDoctype = pr.ReferenceDoctype,
            ReferenceId = pr.ReferenceId,
            PartyType = pr.PartyType,
            PartyId = pr.PartyId,
            PartyName = pr.PartyName,
            GrandTotal = pr.GrandTotal,
            OutstandingAmount = pr.OutstandingAmount,
            Currency = pr.Currency,
            Status = (int)pr.Status,
            StatusName = pr.Status.ToString(),
            PaymentUrl = pr.PaymentUrl,
            PaymentGateway = pr.PaymentGateway,
            PaymentEntryId = pr.PaymentEntryId,
            CanEdit = pr.Status == PaymentRequestStatus.Draft,
            CanDelete = pr.Status == PaymentRequestStatus.Draft,
            CanSubmit = pr.Status == PaymentRequestStatus.Draft,
            CanPay = pr.IsOpen && pr.OutstandingAmount > 0,
            CanResendEmail = pr.IsOpen && pr.PaymentRequestType == "Inward",
            CanMarkFailed = pr.Status == PaymentRequestStatus.Initiated,
            CanRetry = pr.Status == PaymentRequestStatus.Failed,
            CanCancel = pr.Status is PaymentRequestStatus.Draft or PaymentRequestStatus.Initiated or PaymentRequestStatus.Failed
        };
    }

    private async Task ValidateNoActivePaymentOrderAsync(Guid paymentRequestId)
    {
        var poRepo = LazyServiceProvider?.LazyGetService<IRepository<PaymentOrder, Guid>>();
        if (poRepo == null) return;

        var hasActiveOrder = (await poRepo.WithDetailsAsync(o => o.References)).Any(o =>
            o.Status != DocumentStatus.Cancelled
            && o.References.Any(r => r.ReferenceType == "PaymentRequest" && r.ReferenceId == paymentRequestId));
        if (!hasActiveOrder)
        {
            hasActiveOrder = (await poRepo.GetQueryableAsync()).Any(o =>
                o.Status != DocumentStatus.Cancelled
                && o.References.Any(r => r.ReferenceType == "PaymentRequest" && r.ReferenceId == paymentRequestId));
        }

        if (hasActiveOrder)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents)
                .WithData("documentType", "Payment Request")
                .WithData("dependent", "Payment Order");
        }
    }

    public async Task<PaymentRequestReferenceDefaultsDto> GetReferenceDefaultsAsync(string referenceDoctype, Guid referenceId)
    {
        PaymentRequest.ValidateReferenceDoctype(referenceDoctype);

        Guid companyId;
        string paymentRequestType;
        string partyType;
        Guid partyId;
        string? referenceNumber;
        string currency;
        decimal referenceGrandTotal;
        decimal maxPayable;
        decimal exchangeRate = 1m;
        bool isSubscription = false;
        Guid? subscriptionId = null;

        if (string.Equals(referenceDoctype, "SalesInvoice", StringComparison.OrdinalIgnoreCase))
        {
            await AuthorizationService.CheckAsync(MyERPPermissions.SalesInvoices.Default);
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            var si = await siRepo.GetAsync(referenceId);
            companyId = si.CompanyId;
            paymentRequestType = "Inward";
            partyType = "Customer";
            partyId = si.CustomerId;
            referenceNumber = si.InvoiceNumber;
            currency = string.IsNullOrWhiteSpace(si.CurrencyCode) ? "MYR" : si.CurrencyCode;
            referenceGrandTotal = si.GrandTotal;
            maxPayable = Math.Max(0m, si.OutstandingAmount);
            isSubscription = si.SubscriptionId.HasValue;
            subscriptionId = si.SubscriptionId;
        }
        else if (string.Equals(referenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            await AuthorizationService.CheckAsync(MyERPPermissions.PurchaseInvoices.Default);
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var pi = await piRepo.GetAsync(referenceId);
            companyId = pi.CompanyId;
            paymentRequestType = "Outward";
            partyType = "Supplier";
            partyId = pi.SupplierId;
            referenceNumber = pi.InvoiceNumber;
            currency = string.IsNullOrWhiteSpace(pi.CurrencyCode) ? "MYR" : pi.CurrencyCode;
            referenceGrandTotal = pi.GrandTotal;
            maxPayable = Math.Max(0m, pi.OutstandingAmount);
            isSubscription = pi.SubscriptionId.HasValue;
            subscriptionId = pi.SubscriptionId;
        }
        else if (string.Equals(referenceDoctype, "SalesOrder", StringComparison.OrdinalIgnoreCase))
        {
            await AuthorizationService.CheckAsync(MyERPPermissions.SalesOrders.Default);
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var so = await soRepo.GetAsync(referenceId);
            companyId = so.CompanyId;
            paymentRequestType = "Inward";
            partyType = "Customer";
            partyId = so.CustomerId;
            referenceNumber = so.OrderNumber;
            currency = string.IsNullOrWhiteSpace(so.CurrencyCode) ? "MYR" : so.CurrencyCode;
            referenceGrandTotal = so.GrandTotal;
            exchangeRate = so.ExchangeRate;
            maxPayable = Math.Max(0m, so.GrandTotal - so.AdvancePaid);
        }
        else if (string.Equals(referenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
        {
            await AuthorizationService.CheckAsync(MyERPPermissions.PurchaseOrders.Default);
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
            var po = await poRepo.GetAsync(referenceId);
            companyId = po.CompanyId;
            paymentRequestType = "Outward";
            partyType = "Supplier";
            partyId = po.SupplierId;
            referenceNumber = po.OrderNumber;
            currency = string.IsNullOrWhiteSpace(po.CurrencyCode) ? "MYR" : po.CurrencyCode;
            referenceGrandTotal = po.GrandTotal;
            exchangeRate = po.ExchangeRate;
            maxPayable = Math.Max(0m, po.GrandTotal - po.AdvancePaid);
        }
        else
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Reference defaults lookup is not supported for '{referenceDoctype}'.");
        }

        var existingPrQuery = await _repository.GetQueryableAsync();
        var existingPrAmount = existingPrQuery
            .Where(p => p.ReferenceDoctype == referenceDoctype
                        && p.ReferenceId == referenceId
                        && p.Status != PaymentRequestStatus.Cancelled
                        && p.Status != PaymentRequestStatus.Paid
                        && p.Status != PaymentRequestStatus.Failed)
            .Sum(p => p.OutstandingAmount);

        if (string.Equals(referenceDoctype, "SalesOrder", StringComparison.OrdinalIgnoreCase)
            || string.Equals(referenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
        {
            existingPrAmount += await GetRequestedAmountPaidOnInvoicesAsync(
                referenceDoctype, referenceId, existingPrQuery, exchangeRate);
        }

        var remaining = Math.Max(0m, Math.Round(maxPayable - existingPrAmount, 2, MidpointRounding.AwayFromZero));
        var (partyName, emailTo) = await ResolvePartyContactAsync(partyType, partyId);
        var defaultBankAccountId = await ResolveDefaultBankAccountIdAsync(companyId, paymentRequestType, partyType, partyId);

        var refLabel = !string.IsNullOrWhiteSpace(referenceNumber) ? referenceNumber : referenceDoctype;
        var (suggestedSubject, suggestedMessage) = SuggestEmailText(paymentRequestType, partyName, currency, remaining, refLabel);

        return new PaymentRequestReferenceDefaultsDto
        {
            CompanyId = companyId,
            PaymentRequestType = paymentRequestType,
            ReferenceDoctype = referenceDoctype,
            ReferenceId = referenceId,
            ReferenceNumber = referenceNumber,
            PartyType = partyType,
            PartyId = partyId,
            PartyName = partyName,
            EmailTo = emailTo,
            Currency = currency,
            ReferenceGrandTotal = referenceGrandTotal,
            ExistingRequestedAmount = Math.Round(existingPrAmount, 2, MidpointRounding.AwayFromZero),
            RemainingRequestableAmount = remaining,
            DefaultBankAccountId = defaultBankAccountId,
            IsASubscription = isSubscription,
            SubscriptionId = subscriptionId,
            SuggestedSubject = suggestedSubject,
            SuggestedMessage = suggestedMessage,
        };
    }

    /// <summary>
    /// Resolves subscription details for a document (SalesInvoice, PurchaseInvoice, Subscription) per PR #58438.
    /// Requires read permission on the reference document.
    /// </summary>
    public async Task<List<PaymentRequestSubscriptionPlanDto>> GetSubscriptionDetailsAsync(string referenceDoctype, Guid referenceId)
    {
        Guid? subscriptionId = null;

        if (string.Equals(referenceDoctype, "SalesInvoice", StringComparison.OrdinalIgnoreCase))
        {
            await AuthorizationService.CheckAsync(MyERPPermissions.SalesInvoices.Default);
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            var si = await siRepo.FindAsync(referenceId);
            subscriptionId = si?.SubscriptionId;
        }
        else if (string.Equals(referenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            await AuthorizationService.CheckAsync(MyERPPermissions.PurchaseInvoices.Default);
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var pi = await piRepo.FindAsync(referenceId);
            subscriptionId = pi?.SubscriptionId;
        }
        else if (string.Equals(referenceDoctype, "Subscription", StringComparison.OrdinalIgnoreCase))
        {
            await AuthorizationService.CheckAsync(MyERPPermissions.Subscriptions.Default);
            subscriptionId = referenceId;
        }

        if (!subscriptionId.HasValue)
        {
            return new List<PaymentRequestSubscriptionPlanDto>();
        }

        var subRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Subscription, Guid>>();
        var sub = await subRepo.FindAsync(subscriptionId.Value);
        if (sub == null || !sub.Plans.Any())
        {
            return new List<PaymentRequestSubscriptionPlanDto>();
        }

        return sub.Plans.Select(p => new PaymentRequestSubscriptionPlanDto
        {
            PlanId = p.Id,
            ItemId = p.ItemId,
            ItemName = p.ItemName,
            Qty = p.Qty,
            Rate = p.Rate,
            Amount = p.Amount
        }).ToList();
    }

    private async Task SyncReferenceAdvancePaymentStatusAsync(PaymentRequest pr, string? explicitStatus = null, bool isCancel = false)
    {
        if (string.Equals(pr.ReferenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
            var po = await poRepo.FindAsync(pr.ReferenceId);
            if (po != null)
            {
                // Per ERPNext PR #61480 / commit 83f9a1785e: consider actual AdvancePaid on the order
                // so orders with direct advance payments do not revert to Not Initiated or prematurely show Fully Paid.
                if (po.AdvancePaid >= po.GrandTotal && po.GrandTotal > 0)
                {
                    po.SetAdvancePaymentStatus("Fully Paid");
                }
                else if (explicitStatus != null)
                {
                    po.SetAdvancePaymentStatus(
                        explicitStatus == "Fully Paid" && po.GrandTotal > 0 && Math.Max(po.AdvancePaid, pr.GrandTotal) < po.GrandTotal
                            ? "Partially Paid"
                            : explicitStatus);
                }
                else if (po.AdvancePaid > 0)
                {
                    po.SetAdvancePaymentStatus("Partially Paid");
                }
                else if (isCancel)
                {
                    var prQuery = await _repository.GetQueryableAsync();
                    var hasOtherInitiated = prQuery.Any(p => p.Id != pr.Id
                        && p.ReferenceDoctype == pr.ReferenceDoctype
                        && p.ReferenceId == pr.ReferenceId
                        && (p.Status == PaymentRequestStatus.Initiated || p.Status == PaymentRequestStatus.PartiallyPaid));

                    po.SetAdvancePaymentStatus(hasOtherInitiated ? "Initiated" : "Not Initiated");
                }
                else
                {
                    po.SetAdvancePaymentStatus("Initiated");
                }

                await poRepo.UpdateAsync(po);
            }
        }
        else if (string.Equals(pr.ReferenceDoctype, "SalesOrder", StringComparison.OrdinalIgnoreCase))
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(pr.ReferenceId);
            if (so != null)
            {
                // Per ERPNext PR #64511 / commit 97de257a13 & test_sales_order_advance_payment_status:
                // Tracks SO advance payment status: Not Requested, Requested, Partially Paid, Fully Paid
                if (so.AdvancePaid >= so.GrandTotal && so.GrandTotal > 0)
                {
                    so.SetAdvancePaymentStatus("Fully Paid");
                }
                else if (explicitStatus != null)
                {
                    so.SetAdvancePaymentStatus(
                        explicitStatus == "Fully Paid" && so.GrandTotal > 0 && Math.Max(so.AdvancePaid, pr.GrandTotal) < so.GrandTotal
                            ? "Partially Paid"
                            : explicitStatus);
                }
                else if (so.AdvancePaid > 0)
                {
                    so.SetAdvancePaymentStatus("Partially Paid");
                }
                else if (isCancel)
                {
                    var prQuery = await _repository.GetQueryableAsync();
                    var hasOtherInitiated = prQuery.Any(p => p.Id != pr.Id
                        && p.ReferenceDoctype == pr.ReferenceDoctype
                        && p.ReferenceId == pr.ReferenceId
                        && (p.Status == PaymentRequestStatus.Initiated || p.Status == PaymentRequestStatus.PartiallyPaid || p.Status == PaymentRequestStatus.Paid));

                    so.SetAdvancePaymentStatus(hasOtherInitiated ? "Requested" : "Not Requested");
                }
                else
                {
                    so.SetAdvancePaymentStatus("Requested");
                }

                await soRepo.UpdateAsync(so);
            }
        }
    }

    private async Task<decimal> ResolveReferenceExchangeRateAsync(string referenceDoctype, Guid referenceId)
    {
        if (string.Equals(referenceDoctype, "SalesInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var repo = LazyServiceProvider.LazyGetService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            var doc = repo != null ? await repo.FindAsync(referenceId) : null;
            if (doc != null && doc.ExchangeRate > 0m) return doc.ExchangeRate;
        }
        else if (string.Equals(referenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var repo = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var doc = repo != null ? await repo.FindAsync(referenceId) : null;
            if (doc != null && doc.ExchangeRate > 0m) return doc.ExchangeRate;
        }
        else if (string.Equals(referenceDoctype, "SalesOrder", StringComparison.OrdinalIgnoreCase))
        {
            var repo = LazyServiceProvider.LazyGetService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var doc = repo != null ? await repo.FindAsync(referenceId) : null;
            if (doc != null && doc.ExchangeRate > 0m) return doc.ExchangeRate;
        }
        else if (string.Equals(referenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
        {
            var repo = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
            var doc = repo != null ? await repo.FindAsync(referenceId) : null;
            if (doc != null && doc.ExchangeRate > 0m) return doc.ExchangeRate;
        }

        return 1m;
    }

    /// <summary>
    /// Computes the total amount already requested against <paramref name="orderDoctype"/>/<paramref name="orderId"/>
    /// and paid via submitted/posted Payment Entry references allocated to invoices rather than the order itself,
    /// excluding advances moved from the order (which are already counted in <c>order.AdvancePaid</c>).
    /// Per ERPNext PR #72137 (commit 77ffa99d51). Settlements are in the currency of the request; payments
    /// made before settlements were recorded are read from their references and divided by <paramref name="referenceRate"/>.
    /// </summary>
    private async Task<decimal> GetRequestedAmountPaidOnInvoicesAsync(
        string orderDoctype,
        Guid orderId,
        IQueryable<PaymentRequest> prQuery,
        decimal referenceRate)
    {
        var peRefRepo = LazyServiceProvider?.LazyGetService<IRepository<PaymentEntryReference, Guid>>();
        if (peRefRepo == null)
        {
            return 0m;
        }

        var submittedPrIds = prQuery
            .Where(p => p.ReferenceDoctype == orderDoctype
                        && p.ReferenceId == orderId
                        && (p.Status == PaymentRequestStatus.Initiated || p.Status == PaymentRequestStatus.PartiallyPaid || p.Status == PaymentRequestStatus.Paid))
            .Select(p => p.Id)
            .ToList();

        if (submittedPrIds.Count == 0)
        {
            return 0m;
        }

        var settledAmount = 0m;
        var settledPaymentIds = new HashSet<Guid>();
        var settlementRepo = LazyServiceProvider?.LazyGetService<IRepository<PaymentRequestSettlement, Guid>>();
        if (settlementRepo != null)
        {
            var settlements = await settlementRepo.GetListAsync(s => submittedPrIds.Contains(s.PaymentRequestId));
            settledPaymentIds = settlements.Select(s => s.PaymentEntryId).ToHashSet();
            settledAmount = settlements
                .Where(s => !s.IsReversed && !string.Equals(s.AgainstVoucherType, orderDoctype, StringComparison.OrdinalIgnoreCase))
                .Sum(s => s.Amount);
        }

        var peRefQuery = await peRefRepo.GetQueryableAsync();
        var matchingRefs = peRefQuery
            .Where(r => r.PaymentRequestId != null
                        && submittedPrIds.Contains(r.PaymentRequestId.Value)
                        && (r.AdvanceVoucherId == null || r.AdvanceVoucherId != orderId))
            .Select(r => new { r.PaymentEntryId, r.ReferenceType, r.AllocatedAmount })
            .ToList()
            .Where(r => !settledPaymentIds.Contains(r.PaymentEntryId)
                        && !string.Equals(r.ReferenceType, orderDoctype, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matchingRefs.Count == 0)
        {
            return settledAmount;
        }

        decimal InRequestCurrency(decimal amount) => referenceRate > 0m && referenceRate != 1m
            ? Math.Round(amount / referenceRate, 2, MidpointRounding.AwayFromZero)
            : amount;

        var peRepo = LazyServiceProvider?.LazyGetService<IRepository<PaymentEntry, Guid>>();
        if (peRepo != null)
        {
            var peIds = matchingRefs.Select(r => r.PaymentEntryId).Distinct().ToList();
            var peQuery = await peRepo.GetQueryableAsync();
            var activePeIds = peQuery
                .Where(pe => peIds.Contains(pe.Id)
                             && (pe.Status == Core.DocumentStatus.Submitted || pe.Status == Core.DocumentStatus.Posted))
                .Select(pe => pe.Id)
                .ToHashSet();

            return settledAmount + InRequestCurrency(matchingRefs
                .Where(r => activePeIds.Contains(r.PaymentEntryId))
                .Sum(r => r.AllocatedAmount));
        }

        return settledAmount + InRequestCurrency(matchingRefs.Sum(r => r.AllocatedAmount));
    }

    private async Task<decimal?> CalculateRemainingAllowedForReferenceAsync(
        string referenceDoctype,
        Guid referenceId,
        string? currency,
        Guid? excludePaymentRequestId)
    {
        decimal maxPayable = decimal.MaxValue;
        string? orderCurrency = null;
        decimal orderExchangeRate = 1m;

        if (string.Equals(referenceDoctype, "SalesInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var repo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            var si = repo != null ? await repo.FindAsync(referenceId) : null;
            if (si != null) maxPayable = Math.Max(0m, si.OutstandingAmount);
        }
        else if (string.Equals(referenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var repo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var pi = repo != null ? await repo.FindAsync(referenceId) : null;
            if (pi != null) maxPayable = Math.Max(0m, pi.OutstandingAmount);
        }
        else if (string.Equals(referenceDoctype, "SalesOrder", StringComparison.OrdinalIgnoreCase))
        {
            var repo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var so = repo != null ? await repo.FindAsync(referenceId) : null;
            if (so != null)
            {
                orderCurrency = so.CurrencyCode;
                orderExchangeRate = so.ExchangeRate;
                var advance = so.AdvancePaid;
                if (so.ExchangeRate > 0 && so.ExchangeRate != 1m && !string.Equals(so.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase))
                {
                    advance = Math.Round(so.AdvancePaid / so.ExchangeRate, 2);
                }
                maxPayable = Math.Max(0m, so.GrandTotal - advance);
            }
        }
        else if (string.Equals(referenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
        {
            var repo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
            var po = repo != null ? await repo.FindAsync(referenceId) : null;
            if (po != null)
            {
                orderCurrency = po.CurrencyCode;
                orderExchangeRate = po.ExchangeRate;
                var advance = po.AdvancePaid;
                if (po.ExchangeRate > 0 && po.ExchangeRate != 1m && !string.Equals(po.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase))
                {
                    advance = Math.Round(po.AdvancePaid / po.ExchangeRate, 2);
                }
                maxPayable = Math.Max(0m, po.GrandTotal - advance);
            }
        }

        if (maxPayable == decimal.MaxValue)
        {
            return null;
        }

        var existingPrQuery = await _repository.GetQueryableAsync();
        var existingPrAmount = existingPrQuery
            .Where(p => p.ReferenceDoctype == referenceDoctype
                        && p.ReferenceId == referenceId
                        && (!excludePaymentRequestId.HasValue || p.Id != excludePaymentRequestId.Value)
                        && p.Status != PaymentRequestStatus.Cancelled
                        && p.Status != PaymentRequestStatus.Paid
                        && p.Status != PaymentRequestStatus.Failed)
            .Sum(p => p.OutstandingAmount);

        if (string.Equals(referenceDoctype, "SalesOrder", StringComparison.OrdinalIgnoreCase)
            || string.Equals(referenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
        {
            existingPrAmount += await GetRequestedAmountPaidOnInvoicesAsync(
                referenceDoctype, referenceId, existingPrQuery,
                string.Equals(orderCurrency, currency, StringComparison.OrdinalIgnoreCase) ? 1m : orderExchangeRate);
        }

        return Math.Round(maxPayable - existingPrAmount, 2, MidpointRounding.AwayFromZero);
    }

    private async Task<(string? Name, string? Email)> ResolvePartyContactAsync(string? partyType, Guid partyId)
    {
        if (partyId == Guid.Empty || string.IsNullOrWhiteSpace(partyType))
        {
            return (null, null);
        }

        if (string.Equals(partyType, "Customer", StringComparison.OrdinalIgnoreCase))
        {
            var customerRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.Customer, Guid>>();
            var customer = customerRepo != null ? await customerRepo.FindAsync(partyId) : null;
            return (customer?.Name, customer?.Email);
        }

        if (string.Equals(partyType, "Supplier", StringComparison.OrdinalIgnoreCase))
        {
            var supplierRepo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.Supplier, Guid>>();
            var supplier = supplierRepo != null ? await supplierRepo.FindAsync(partyId) : null;
            return (supplier?.Name, supplier?.Email);
        }

        return (null, null);
    }

    private async Task<Guid?> ResolveDefaultBankAccountIdAsync(Guid companyId, string paymentRequestType, string partyType, Guid partyId)
    {
        var bankAccountRepo = LazyServiceProvider?.LazyGetService<IRepository<BankAccount, Guid>>();
        if (bankAccountRepo == null)
        {
            return null;
        }

        var query = await bankAccountRepo.GetQueryableAsync();
        if (string.Equals(paymentRequestType, "Inward", StringComparison.OrdinalIgnoreCase))
        {
            var account = query
                .Where(b => b.CompanyId == companyId && b.IsCompanyAccount && !b.IsDisabled)
                .OrderByDescending(b => b.IsDefault)
                .FirstOrDefault();
            return account?.Id;
        }

        var partyAccount = query
            .Where(b => !b.IsCompanyAccount && !b.IsDisabled && b.PartyId == partyId && b.PartyType == partyType)
            .OrderByDescending(b => b.IsDefault)
            .FirstOrDefault();
        return partyAccount?.Id;
    }
}
