using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Shared;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.PaymentOrders.Default)]
public class PaymentOrderAppService : ApplicationService, IPaymentOrderAppService
{
    private readonly IRepository<PaymentOrder, Guid> _repository;
    private readonly IRepository<Supplier, Guid> _supplierRepository;
    private readonly IRepository<BankAccount, Guid> _bankAccountRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IRepository<PaymentRequest, Guid> _paymentRequestRepository;
    private readonly IRepository<PaymentEntry, Guid> _paymentEntryRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public PaymentOrderAppService(
        IRepository<PaymentOrder, Guid> repository,
        IRepository<Supplier, Guid> supplierRepository,
        IRepository<BankAccount, Guid> bankAccountRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<JournalEntry, Guid> journalEntryRepository,
        IRepository<PaymentRequest, Guid> paymentRequestRepository,
        IRepository<PaymentEntry, Guid> paymentEntryRepository,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _supplierRepository = supplierRepository;
        _bankAccountRepository = bankAccountRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _journalEntryRepository = journalEntryRepository;
        _paymentRequestRepository = paymentRequestRepository;
        _paymentEntryRepository = paymentEntryRepository;
        _numberGenerator = numberGenerator;
    }

    public async Task<PaymentOrderDto> GetAsync(Guid id)
    {
        var entity = (await _repository.WithDetailsAsync()).First(o => o.Id == id);
        var fulfillmentStatus = await ResolveFulfillmentStatusAsync(entity);
        return MapToDto(entity, fulfillmentStatus);
    }

    public async Task<PagedResultDto<PaymentOrderDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(o => o.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter;
            query = query.Where(o => o.OrderNumber != null && o.OrderNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(o => o.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(o => o.PostingDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(o => o.PostingDate < input.ToDate.Value.Date.AddDays(1));

        var totalCount = query.Count();
        var items = query.OrderByDescending(o => o.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        var dtos = new List<PaymentOrderDto>(items.Count);
        foreach (var item in items)
        {
            var fulfillmentStatus = await ResolveFulfillmentStatusAsync(item);
            dtos.Add(MapToDto(item, fulfillmentStatus));
        }

        return new PagedResultDto<PaymentOrderDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.PaymentOrders.Create)]
    public async Task<PaymentOrderDto> CreateAsync(CreatePaymentOrderDto input)
    {
        // Per ERPNext PR #61602, #61664 & #62159: validate company bank account and reference company match
        var bankAccount = await _bankAccountRepository.FindAsync(input.CompanyBankAccountId);
        if (bankAccount == null || bankAccount.IsDisabled || !bankAccount.IsCompanyAccount || bankAccount.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Bank Account must be an active company account belonging to the Payment Order's company.");
        }

        // Per ERPNext commit b831144207: prevent mixed payment sources in payment orders
        var expectedType = input.PaymentOrderType == PaymentOrderType.PaymentRequest ? "PaymentRequest" : "PaymentEntry";
        foreach (var r in input.References)
        {
            if (!string.Equals(r.ReferenceType, expectedType, StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Only {expectedType} references are allowed in this Payment Order.");
            }

            if (r.Amount <= 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "Amount");
            }

            if (string.Equals(r.ReferenceType, "PaymentRequest", StringComparison.OrdinalIgnoreCase))
            {
                var pr = await _paymentRequestRepository.FindAsync(r.ReferenceId);
                if (pr == null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Payment Request {r.ReferenceId} not found.");
                }
                if (pr.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("referenceType", r.ReferenceType)
                        .WithData("referenceId", r.ReferenceId);
                }
                // Per ERPNext payment_order.py validate_reference: must be submitted/initiated and not already paid
                if (!pr.IsOpen)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Payment Request {r.ReferenceId} must be Initiated (not Draft, Paid, or Cancelled).");
                }
            }
            else if (string.Equals(r.ReferenceType, "PaymentEntry", StringComparison.OrdinalIgnoreCase))
            {
                var pe = await _paymentEntryRepository.FindAsync(r.ReferenceId);
                if (pe == null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Payment Entry {r.ReferenceId} not found.");
                }
                if (pe.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("referenceType", r.ReferenceType)
                        .WithData("referenceId", r.ReferenceId);
                }
                if (pe.Status != DocumentStatus.Submitted && pe.Status != DocumentStatus.Posted)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Payment Entry {r.ReferenceId} must be submitted.");
                }
            }
        }

        // Per ERPNext payment_order.py validate_references_not_in_other_orders: block double-ordering
        await ValidateReferencesNotInOtherOrdersAsync(
            input.CompanyId,
            input.References.Select(r => (r.ReferenceType, r.ReferenceId)),
            excludeOrderId: null);

        var orderNumber = await _numberGenerator.GenerateAsync("PaymentOrder", input.CompanyId, input.PostingDate);

        var entity = new PaymentOrder(GuidGenerator.Create(), input.CompanyId, input.PaymentOrderType,
            input.PostingDate, input.CompanyBankAccountId, CurrentTenant.Id)
        {
            OrderNumber = orderNumber,
            PartyId = input.PartyId,
        };

        foreach (var r in input.References)
        {
            entity.AddReference(r.ReferenceType, r.ReferenceId, r.Amount, r.SupplierId, r.ModeOfPayment, r.BankAccountId, r.PaymentReference);
        }

        await _repository.InsertAsync(entity);
        await TryLogPaymentOrderActivityAsync(entity, "Created", "Draft", entity.Status.ToString(),
            $"Payment Order '{entity.OrderNumber}' created ({entity.References.Count} references)");
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.PaymentOrders.Submit)]
    public async Task<PaymentOrderDto> SubmitAsync(Guid id)
    {
        var entity = (await _repository.WithDetailsAsync()).First(o => o.Id == id);
        await ValidateReferencesNotInOtherOrdersAsync(
            entity.CompanyId,
            entity.References.Select(r => (r.ReferenceType, r.ReferenceId)),
            excludeOrderId: entity.Id);
        entity.Submit();
        await _repository.UpdateAsync(entity);
        await TryLogPaymentOrderActivityAsync(entity, "Submitted", "Draft", entity.Status.ToString(),
            $"Payment Order '{entity.OrderNumber}' submitted");
        var fulfillmentStatus = await ResolveFulfillmentStatusAsync(entity);
        return MapToDto(entity, fulfillmentStatus);
    }

    private async Task ValidateReferencesNotInOtherOrdersAsync(
        Guid companyId,
        IEnumerable<(string ReferenceType, Guid ReferenceId)> references,
        Guid? excludeOrderId)
    {
        var refList = references.ToList();
        if (refList.Count == 0) return;

        var seen = new HashSet<(string, Guid)>();
        foreach (var (refType, refId) in refList)
        {
            var key = (refType.ToUpperInvariant(), refId);
            if (!seen.Add(key))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Duplicate reference {refType} {refId} in Payment Order.");
            }
        }

        var existingOrders = await _repository.WithDetailsAsync();
        if (existingOrders == null) return;

        var activeOtherOrders = existingOrders
            .Where(o => o.CompanyId == companyId
                && o.Status != DocumentStatus.Cancelled
                && (!excludeOrderId.HasValue || o.Id != excludeOrderId.Value))
            .ToList();

        foreach (var other in activeOtherOrders)
        {
            foreach (var existingRef in other.References)
            {
                var key = (existingRef.ReferenceType.ToUpperInvariant(), existingRef.ReferenceId);
                if (seen.Contains(key))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"{existingRef.ReferenceType} {existingRef.ReferenceId} is already included in Payment Order {other.OrderNumber ?? other.Id.ToString()}.");
                }
            }
        }
    }

    [Authorize(MyERPPermissions.PaymentOrders.Cancel)]
    public async Task<PaymentOrderDto> CancelAsync(Guid id)
    {
        var entity = (await _repository.WithDetailsAsync()).First(o => o.Id == id);

        var orchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        if (orchestrator != null && entity.Status == DocumentStatus.Submitted)
        {
            await orchestrator.ValidatePostingPeriodAsync(entity.CompanyId, entity.PostingDate, "PaymentOrder");
        }

        await ReversePaymentOrderSettlementsAsync(entity, orchestrator);

        entity.Cancel();

        // Reverse any posted bank/cash Journal Entries created by MakePaymentRecordsAsync
        if (orchestrator != null)
        {
            await orchestrator.ReverseGlForDocumentAsync("PaymentOrder", entity.Id);
        }

        await _repository.UpdateAsync(entity);
        await TryLogPaymentOrderActivityAsync(entity, "Cancelled", "Submitted", entity.Status.ToString(),
            $"Payment Order '{entity.OrderNumber}' cancelled");
        var fulfillmentStatus = await ResolveFulfillmentStatusAsync(entity);
        return MapToDto(entity, fulfillmentStatus);
    }

    private async Task TryLogPaymentOrderActivityAsync(
        PaymentOrder order,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PaymentOrder", order.Id,
            action, order.CompanyId,
            order.OrderNumber ?? order.Id.ToString(), fromStatus, toStatus, CurrentUser.Id,
            description, CurrentTenant.Id));
    }

    [Authorize(MyERPPermissions.PaymentOrders.Create)]
    public async Task<PaymentOrderDto> AmendAsync(Guid id)
    {
        var cancelled = (await _repository.WithDetailsAsync()).First(o => o.Id == id);
        if (cancelled.Status != DocumentStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only cancelled Payment Orders can be amended.");
        }

        var bankAccount = await _bankAccountRepository.FindAsync(cancelled.CompanyBankAccountId);
        if (bankAccount == null || bankAccount.IsDisabled || !bankAccount.IsCompanyAccount || bankAccount.CompanyId != cancelled.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Bank Account must be an active company account belonging to the Payment Order's company.");
        }

        foreach (var r in cancelled.References)
        {
            if (string.Equals(r.ReferenceType, "PaymentRequest", StringComparison.OrdinalIgnoreCase))
            {
                var pr = await _paymentRequestRepository.FindAsync(r.ReferenceId);
                if (pr == null || !pr.IsOpen)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Payment Request {r.ReferenceId} must be Initiated to amend this Payment Order.");
                }
            }
            else if (string.Equals(r.ReferenceType, "PaymentEntry", StringComparison.OrdinalIgnoreCase))
            {
                var pe = await _paymentEntryRepository.FindAsync(r.ReferenceId);
                if (pe == null || (pe.Status != DocumentStatus.Submitted && pe.Status != DocumentStatus.Posted))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Payment Entry {r.ReferenceId} must be submitted to amend this Payment Order.");
                }
            }
        }

        await ValidateReferencesNotInOtherOrdersAsync(
            cancelled.CompanyId,
            cancelled.References.Select(r => (r.ReferenceType, r.ReferenceId)),
            excludeOrderId: cancelled.Id);

        var nextOrderNumber = await GenerateNextAmendmentOrderNumberAsync(cancelled);

        var amended = new PaymentOrder(
            GuidGenerator.Create(),
            cancelled.CompanyId,
            cancelled.PaymentOrderType,
            cancelled.PostingDate,
            cancelled.CompanyBankAccountId,
            cancelled.TenantId ?? CurrentTenant.Id)
        {
            OrderNumber = nextOrderNumber,
            PartyId = cancelled.PartyId,
            AmendedFromId = cancelled.Id,
        };

        foreach (var r in cancelled.References)
        {
            amended.AddReference(
                r.ReferenceType,
                r.ReferenceId,
                r.Amount,
                r.SupplierId,
                r.ModeOfPayment,
                r.BankAccountId,
                r.PaymentReference);
        }

        await _repository.InsertAsync(amended);
        return MapToDto(amended);
    }

    private async Task<string> GenerateNextAmendmentOrderNumberAsync(PaymentOrder cancelled)
    {
        var raw = cancelled.OrderNumber;
        if (string.IsNullOrWhiteSpace(raw))
            return await _numberGenerator.GenerateAsync("PaymentOrder", cancelled.CompanyId, cancelled.PostingDate);

        var baseNumber = raw;
        var currentIndex = 0;
        if (cancelled.AmendedFromId.HasValue)
        {
            var lastDash = raw.LastIndexOf('-');
            if (lastDash > 0 && int.TryParse(raw[(lastDash + 1)..], out var parsedIdx) && parsedIdx > 0)
            {
                baseNumber = raw[..lastDash];
                currentIndex = parsedIdx;
            }
        }

        var nextIndex = currentIndex + 1;
        var existingQuery = await _repository.GetQueryableAsync();
        if (existingQuery != null)
        {
            var prefix = baseNumber + "-";
            var existingNumbers = existingQuery
                .Where(o => o.CompanyId == cancelled.CompanyId && o.OrderNumber != null && o.OrderNumber.StartsWith(prefix))
                .Select(o => o.OrderNumber!)
                .ToList();
            foreach (var num in existingNumbers)
            {
                if (int.TryParse(num[prefix.Length..], out var idx) && idx >= nextIndex)
                    nextIndex = idx + 1;
            }
        }

        return $"{baseNumber}-{nextIndex}";
    }

    [Authorize(MyERPPermissions.PaymentOrders.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.Status != Core.DocumentStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Submitted or cancelled Payment Orders cannot be deleted; cancel with reversal instead.");
        }

        await _repository.DeleteAsync(entity);
    }

    /// <summary>
    /// Batches all reference rows for one supplier into a single Journal Entry — the bank
    /// submission run. Mirrors ERPNext's payment_order.py make_payment_records/make_journal_entry:
    /// DR supplier's payable account per reference row (linked via PartyId), CR the company bank account
    /// for the total. Voucher type is Bank Entry unless the mode of payment is "Cash".
    /// </summary>
    [Authorize(MyERPPermissions.PaymentOrders.Submit)]
    public async Task<Guid> MakePaymentRecordsAsync(Guid id, MakePaymentRecordsDto input)
    {
        var order = (await _repository.WithDetailsAsync()).First(o => o.Id == id);
        if (order.Status != DocumentStatus.Submitted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Payment records can only be created from a submitted Payment Order.");
        }

        var rows = order.ReferencesForSupplier(input.SupplierId).ToList();
        if (rows.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.PaymentOrderHasNoReferences);

        // Guard against duplicate bank/cash JE creation for the same (PaymentOrder, Supplier)
        var jeQuery = await _journalEntryRepository.WithDetailsAsync(j => j.Lines);
        if (jeQuery == null || !jeQuery.Any())
        {
            jeQuery = await _journalEntryRepository.GetQueryableAsync();
        }
        if (jeQuery != null && jeQuery.Any(j =>
            j.ReferenceType == "PaymentOrder"
            && j.ReferenceId == order.Id
            && j.Status != DocumentStatus.Cancelled
            && j.Lines.Any(l => l.PartyId == input.SupplierId)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Payment record already exists for supplier {input.SupplierId} on Payment Order {order.OrderNumber}.");
        }

        var supplier = await _supplierRepository.GetAsync(input.SupplierId);
        if (!supplier.DefaultPayableAccountId.HasValue)
            throw new BusinessException(MyERPDomainErrorCodes.PartyNotAllowedOnAccount)
                .WithData("partyType", "Supplier").WithData("accountSubType", "AccountsPayable");

        var bankAccount = await _bankAccountRepository.GetAsync(order.CompanyBankAccountId);

        // Per ERPNext PR #70448 (commits f66592e5dd & e0001ab745): resolve company, party, and bank
        // currencies, require an exchange rate for foreign-currency accounts, and book multi-currency
        // supplier/bank rows + exchange gain/loss when party or bank differs from company currency.
        var fxContext = await ResolvePaymentOrderCurrencyContextAsync(
            order.CompanyId, supplier, bankAccount, order.PostingDate);

        var postingDate = order.PostingDate.Date;
        var postOrchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        if (postOrchestrator != null)
        {
            await postOrchestrator.ValidatePostingPeriodAsync(order.CompanyId, order.PostingDate, "PaymentOrder");
        }

        var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
        var fiscalYear = fyQuery
            .Where(f => f.CompanyId == order.CompanyId && !f.IsClosed)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= postingDate && f.EndDate.Date >= postingDate);
        if (fiscalYear == null)
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", order.PostingDate.ToString("yyyy-MM-dd"));

        // Per ERPNext PR #72137 (commit a20c37e4c4 — get_unpaid_rows / get_requests_still_owed):
        // Only pay what is still owed on each referenced Payment Request; skip requests already Paid/Cancelled
        // elsewhere and cap partially-paid requests to their remaining OutstandingAmount.
        var payableRows = new List<(PaymentOrderReference Row, decimal PayableAmount)>();
        foreach (var row in rows)
        {
            var payableAmount = row.Amount;
            if (string.Equals(row.ReferenceType, "PaymentRequest", StringComparison.OrdinalIgnoreCase))
            {
                var pr = await _paymentRequestRepository.FindAsync(row.ReferenceId);
                if (pr != null)
                {
                    if (pr.Status is PaymentRequestStatus.Paid or PaymentRequestStatus.Cancelled
                        || pr.OutstandingAmount <= 0m)
                    {
                        continue;
                    }

                    payableAmount = Math.Min(row.Amount, pr.OutstandingAmount);
                }
            }

            if (payableAmount > 0m)
            {
                payableRows.Add((row, payableAmount));
            }
        }

        if (payableRows.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Payments are already created for Supplier {input.SupplierId} on Payment Order {order.OrderNumber}.");
        }

        var totalAmount = payableRows.Sum(r => r.PayableAmount);
        var modeOfPayment = input.ModeOfPayment ?? payableRows.First().Row.ModeOfPayment;
        var voucherType = string.Equals(modeOfPayment, "Cash", StringComparison.OrdinalIgnoreCase)
            ? JournalEntryVoucherType.CashEntry
            : JournalEntryVoucherType.BankEntry;

        var je = new JournalEntry(GuidGenerator.Create(), order.CompanyId, fiscalYear.Id, order.PostingDate, order.TenantId)
        {
            VoucherType = voucherType,
            ReferenceType = "PaymentOrder",
            ReferenceId = order.Id,
            ReferenceNumber = order.OrderNumber,
            Narration = $"Payment Order {order.OrderNumber} — {payableRows.Count} reference(s) for supplier",
        };

        if (fxContext != null && fxContext.IsMultiCurrency)
        {
            je.IsMultiCurrency = true;

            foreach (var (row, payableAmount) in payableRows)
            {
                var partyRate = await ResolveReferenceExchangeRateAsync(
                    row, fxContext.PartyCurrency, fxContext.CompanyCurrency, order.PostingDate, fxContext.ExchangeService);
                var debitInCompanyCurrency = Math.Round(payableAmount * partyRate, 2, MidpointRounding.AwayFromZero);

                var partyLine = new JournalEntryLine(
                    GuidGenerator.Create(),
                    je.Id,
                    supplier.DefaultPayableAccountId.Value,
                    debitInCompanyCurrency,
                    isDebit: true,
                    fxContext.PartyCurrency,
                    payableAmount,
                    partyRate,
                    row.PaymentReference)
                {
                    TenantId = order.TenantId,
                    PartyId = input.SupplierId,
                    PartyType = "Supplier",
                    AgainstVoucherType = row.ReferenceType,
                    AgainstVoucherId = row.ReferenceId,
                };
                je.AddLine(partyLine);
            }

            var bankRate = fxContext.BankExchangeRate;
            var samePartyAndBankCurrency = string.Equals(
                fxContext.BankCurrency, fxContext.PartyCurrency, StringComparison.OrdinalIgnoreCase);

            var creditInBankCurrency = samePartyAndBankCurrency
                ? totalAmount
                : Math.Round(je.TotalDebit / bankRate, 2, MidpointRounding.AwayFromZero);
            var creditInCompanyCurrency = Math.Round(creditInBankCurrency * bankRate, 2, MidpointRounding.AwayFromZero);

            // Per ERPNext commit f66592e5dd (set_exchange_gain_loss): book difference between invoice
            // rates and the payment date rate of the bank to the company exchange gain/loss account.
            var difference = Math.Round(je.TotalDebit - creditInCompanyCurrency, 2, MidpointRounding.AwayFromZero);
            var isGain = difference > 0m;
            var gainLossAccountId = difference != 0m
                ? fxContext.Company.GetExchangeGainLossAccountId(isGain)
                : null;

            if (difference != 0m
                && !gainLossAccountId.HasValue
                && !samePartyAndBankCurrency
                && Math.Abs(difference) <= 0.05m)
            {
                // Absorb minor conversion rounding residual into bank company-currency amount
                // when no exchange gain/loss account is configured on the company.
                creditInCompanyCurrency = je.TotalDebit;
                difference = 0m;
            }

            var bankLine = new JournalEntryLine(
                GuidGenerator.Create(),
                je.Id,
                bankAccount.AccountId,
                creditInCompanyCurrency,
                isDebit: false,
                fxContext.BankCurrency,
                creditInBankCurrency,
                bankRate,
                $"Payment Order {order.OrderNumber}")
            {
                TenantId = order.TenantId,
            };
            je.AddLine(bankLine);

            if (difference != 0m && gainLossAccountId.HasValue)
            {
                var gainLossAmount = Math.Abs(difference);
                var gainLossLine = new JournalEntryLine(
                    GuidGenerator.Create(),
                    je.Id,
                    gainLossAccountId.Value,
                    gainLossAmount,
                    isDebit: !isGain,
                    fxContext.CompanyCurrency,
                    gainLossAmount,
                    1m,
                    $"Exchange Gain/Loss — Payment Order {order.OrderNumber}")
                {
                    TenantId = order.TenantId,
                };
                je.AddLine(gainLossLine);
            }
        }
        else
        {
            foreach (var (row, payableAmount) in payableRows)
            {
                je.AddLineWithParty(supplier.DefaultPayableAccountId.Value, payableAmount, isDebit: true,
                    partyId: input.SupplierId, partyType: "Supplier", accountSubType: AccountSubType.AccountsPayable,
                    description: row.PaymentReference);
                var addedLine = je.Lines[je.Lines.Count - 1];
                addedLine.AgainstVoucherType = row.ReferenceType;
                addedLine.AgainstVoucherId = row.ReferenceId;
            }

            je.AddLine(bankAccount.AccountId, totalAmount, isDebit: false, description: $"Payment Order {order.OrderNumber}");
        }

        je.Post();
        await _journalEntryRepository.InsertAsync(je);

        await ApplyPaymentOrderSettlementsAsync(
            order, je, input.SupplierId, supplier.DefaultPayableAccountId.Value, payableRows, fxContext);

        return je.Id;
    }

    private async Task ApplyPaymentOrderSettlementsAsync(
        PaymentOrder order,
        JournalEntry je,
        Guid supplierId,
        Guid payableAccountId,
        List<(PaymentOrderReference Row, decimal PayableAmount)> payableRows,
        PaymentOrderCurrencyContext? fxContext)
    {
        var pleService = LazyServiceProvider?.LazyGetService<PaymentLedgerService>();
        var piRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Purchasing.Entities.PurchaseInvoice, Guid>>();
        var accountCurrency = fxContext?.PartyCurrency ?? fxContext?.CompanyCurrency ?? "MYR";

        foreach (var (row, payableAmount) in payableRows)
        {
            if (payableAmount <= 0m) continue;

            var matchedLine = je.Lines.FirstOrDefault(l =>
                l.IsDebit && l.AgainstVoucherId == row.ReferenceId);
            var baseAmount = matchedLine?.Amount ?? payableAmount;

            if (string.Equals(row.ReferenceType, "PaymentRequest", StringComparison.OrdinalIgnoreCase))
            {
                var pr = await _paymentRequestRepository.FindAsync(row.ReferenceId);
                if (pr != null && pr.IsOpen)
                {
                    pr.ApplyPayment(payableAmount, je.Id);
                    await _paymentRequestRepository.UpdateAsync(pr);
                }

                if (pr != null && string.Equals(pr.ReferenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
                {
                    if (pleService != null)
                    {
                        await pleService.CreateEntryAsync(
                            order.CompanyId, order.PostingDate, payableAccountId,
                            "Supplier", supplierId,
                            "JournalEntry", je.Id,
                            "PurchaseInvoice", pr.ReferenceId,
                            -baseAmount, -payableAmount, accountCurrency,
                            tenantId: order.TenantId);
                    }

                    if (piRepo != null)
                    {
                        var pi = await piRepo.FindAsync(pr.ReferenceId);
                        if (pi != null)
                        {
                            pi.AmountPaid = Math.Max(0m, pi.AmountPaid + payableAmount);
                            await piRepo.UpdateAsync(pi);
                        }
                    }
                }
            }
            else if (string.Equals(row.ReferenceType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
            {
                if (pleService != null)
                {
                    await pleService.CreateEntryAsync(
                        order.CompanyId, order.PostingDate, payableAccountId,
                        "Supplier", supplierId,
                        "JournalEntry", je.Id,
                        "PurchaseInvoice", row.ReferenceId,
                        -baseAmount, -payableAmount, accountCurrency,
                        tenantId: order.TenantId);
                }

                if (piRepo != null)
                {
                    var pi = await piRepo.FindAsync(row.ReferenceId);
                    if (pi != null)
                    {
                        pi.AmountPaid = Math.Max(0m, pi.AmountPaid + payableAmount);
                        await piRepo.UpdateAsync(pi);
                    }
                }
            }
        }
    }

    private async Task ReversePaymentOrderSettlementsAsync(
        PaymentOrder order,
        DocumentPostingOrchestrator? orchestrator)
    {
        var jeQuery = await _journalEntryRepository.WithDetailsAsync(j => j.Lines);
        if (jeQuery == null || !jeQuery.Any())
        {
            jeQuery = await _journalEntryRepository.GetQueryableAsync();
        }
        if (jeQuery == null) return;

        var postedOrderJes = jeQuery
            .Where(j => j.ReferenceType == "PaymentOrder"
                && j.ReferenceId == order.Id
                && j.Status == DocumentStatus.Posted
                && j.VoucherType != JournalEntryVoucherType.Reversal)
            .ToList();
        if (postedOrderJes.Count == 0) return;

        var piRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Purchasing.Entities.PurchaseInvoice, Guid>>();

        foreach (var je in postedOrderJes)
        {
            if (orchestrator != null)
            {
                await orchestrator.ReversePleForDocumentAsync("JournalEntry", je.Id);
            }

            foreach (var line in je.Lines.Where(l => l.IsDebit && l.AgainstVoucherId.HasValue))
            {
                var amount = line.AmountInAccountCurrency > 0m ? line.AmountInAccountCurrency : line.Amount;
                if (amount <= 0m) continue;

                if (string.Equals(line.AgainstVoucherType, "PaymentRequest", StringComparison.OrdinalIgnoreCase))
                {
                    var pr = await _paymentRequestRepository.FindAsync(line.AgainstVoucherId!.Value);
                    if (pr != null)
                    {
                        pr.ReversePayment(amount, remainingPaymentEntryId: null);
                        await _paymentRequestRepository.UpdateAsync(pr);

                        if (piRepo != null && string.Equals(pr.ReferenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
                        {
                            var pi = await piRepo.FindAsync(pr.ReferenceId);
                            if (pi != null)
                            {
                                pi.AmountPaid = Math.Max(0m, pi.AmountPaid - amount);
                                await piRepo.UpdateAsync(pi);
                            }
                        }
                    }
                }
                else if (piRepo != null && string.Equals(line.AgainstVoucherType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
                {
                    var pi = await piRepo.FindAsync(line.AgainstVoucherId!.Value);
                    if (pi != null)
                    {
                        pi.AmountPaid = Math.Max(0m, pi.AmountPaid - amount);
                        await piRepo.UpdateAsync(pi);
                    }
                }
            }
        }
    }

    private sealed record PaymentOrderCurrencyContext(
        MyERP.Core.Entities.Company Company,
        CurrencyExchangeService ExchangeService,
        string CompanyCurrency,
        string PartyCurrency,
        string BankCurrency,
        decimal BankExchangeRate,
        bool IsMultiCurrency);

    private async Task<PaymentOrderCurrencyContext?> ResolvePaymentOrderCurrencyContextAsync(
        Guid companyId,
        Supplier supplier,
        BankAccount bankAccount,
        DateTime postingDate)
    {
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var exchangeService = LazyServiceProvider?.LazyGetService<CurrencyExchangeService>();
        if (companyRepo == null || exchangeService == null)
            return null;

        var company = await companyRepo.FindAsync(companyId);
        if (company == null)
            return null;

        var companyCurrency = string.IsNullOrWhiteSpace(company.CurrencyCode) ? "MYR" : company.CurrencyCode;
        var bankCurrency = !string.IsNullOrWhiteSpace(bankAccount.CurrencyCode)
            ? bankAccount.CurrencyCode
            : companyCurrency;
        var partyCurrency = !string.IsNullOrWhiteSpace(supplier.DefaultCurrency)
            ? supplier.DefaultCurrency!
            : companyCurrency;

        var accountRepo = LazyServiceProvider?.LazyGetService<IRepository<Account, Guid>>();
        if (accountRepo != null)
        {
            if (bankAccount.AccountId != Guid.Empty)
            {
                var bankGlAccount = await accountRepo.FindAsync(bankAccount.AccountId);
                if (!string.IsNullOrWhiteSpace(bankGlAccount?.Currency))
                {
                    bankCurrency = bankGlAccount.Currency!;
                }
            }

            if (supplier.DefaultPayableAccountId.HasValue && supplier.DefaultPayableAccountId.Value != Guid.Empty)
            {
                var partyGlAccount = await accountRepo.FindAsync(supplier.DefaultPayableAccountId.Value);
                if (!string.IsNullOrWhiteSpace(partyGlAccount?.Currency))
                {
                    partyCurrency = partyGlAccount.Currency!;
                }
            }
        }

        var bankIsForeign = !string.Equals(bankCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase);
        var partyIsForeign = !string.Equals(partyCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase);

        // Per ERPNext commit e0001ab745: require an exchange rate for a foreign-currency bank account
        // rather than silently falling back to 1.0 and balancing the bank row with the wrong amount.
        var bankRate = bankIsForeign
            ? await exchangeService.GetExchangeRateAsync(bankCurrency, companyCurrency, postingDate, throwOnMissing: true)
            : 1m;

        return new PaymentOrderCurrencyContext(
            company,
            exchangeService,
            companyCurrency,
            partyCurrency,
            bankCurrency,
            bankRate,
            IsMultiCurrency: bankIsForeign || partyIsForeign);
    }

    private async Task<decimal> ResolveReferenceExchangeRateAsync(
        PaymentOrderReference row,
        string partyCurrency,
        string companyCurrency,
        DateTime postingDate,
        CurrencyExchangeService exchangeService)
    {
        if (string.Equals(partyCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
            return 1m;

        var purchaseInvoiceRepo = LazyServiceProvider?.LazyGetService<IRepository<PurchaseInvoice, Guid>>();
        if (purchaseInvoiceRepo != null)
        {
            Guid? purchaseInvoiceId = null;
            if (string.Equals(row.ReferenceType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
            {
                purchaseInvoiceId = row.ReferenceId;
            }
            else if (string.Equals(row.ReferenceType, "PaymentRequest", StringComparison.OrdinalIgnoreCase))
            {
                var pr = await _paymentRequestRepository.FindAsync(row.ReferenceId);
                if (pr != null && string.Equals(pr.ReferenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
                {
                    purchaseInvoiceId = pr.ReferenceId;
                }
            }

            if (purchaseInvoiceId.HasValue)
            {
                var pi = await purchaseInvoiceRepo.FindAsync(purchaseInvoiceId.Value);
                if (pi != null
                    && pi.ExchangeRate > 0m
                    && string.Equals(pi.CurrencyCode, partyCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    return pi.ExchangeRate;
                }
            }
        }

        return await exchangeService.GetExchangeRateAsync(partyCurrency, companyCurrency, postingDate, throwOnMissing: true);
    }

    /// <summary>
    /// Gets candidate pending Payment Requests for import into Payment Order.
    /// Per ERPNext payment_order.js: filters to Initiated outward payment requests not already in active payment orders.
    /// </summary>
    public async Task<List<CandidatePaymentRequestDto>> GetCandidatePaymentRequestsAsync(Guid companyId)
    {
        var existingOrderRefs = (await _repository.WithDetailsAsync())
            .Where(o => o.CompanyId == companyId && o.Status != DocumentStatus.Cancelled)
            .SelectMany(o => o.References)
            .Where(r => r.ReferenceType == "PaymentRequest")
            .Select(r => r.ReferenceId)
            .ToHashSet();

        var prQuery = await _paymentRequestRepository.GetQueryableAsync();
        var candidates = prQuery
            .Where(pr => pr.CompanyId == companyId
                && (pr.Status == PaymentRequestStatus.Initiated || pr.Status == PaymentRequestStatus.PartiallyPaid)
                && pr.PaymentRequestType == "Outward"
                && !existingOrderRefs.Contains(pr.Id))
            .OrderByDescending(pr => pr.CreationTime)
            .ToList();

        return candidates.Select(pr => new CandidatePaymentRequestDto
        {
            Id = pr.Id,
            ReferenceDoctype = pr.ReferenceDoctype,
            ReferenceId = pr.ReferenceId,
            ReferenceNumber = pr.ReferenceNumber,
            PartyId = pr.PartyId,
            PartyType = pr.PartyType,
            PartyName = pr.PartyName,
            GrandTotal = pr.GrandTotal,
            OutstandingAmount = pr.OutstandingAmount,
            Currency = pr.Currency,
            BankAccountId = pr.BankAccountId
        }).ToList();
    }

    /// <summary>
    /// Gets candidate submitted Payment Entries for import into Payment Order.
    /// Per ERPNext payment_order.js: filters to submitted outward/pay payment entries not already in active payment orders.
    /// </summary>
    public async Task<List<CandidatePaymentEntryDto>> GetCandidatePaymentEntriesAsync(Guid companyId)
    {
        var existingOrderRefs = (await _repository.WithDetailsAsync())
            .Where(o => o.CompanyId == companyId && o.Status != DocumentStatus.Cancelled)
            .SelectMany(o => o.References)
            .Where(r => r.ReferenceType == "PaymentEntry")
            .Select(r => r.ReferenceId)
            .ToHashSet();

        var peQuery = await _paymentEntryRepository.GetQueryableAsync();
        var candidates = peQuery
            .Where(pe => pe.CompanyId == companyId
                && (pe.Status == DocumentStatus.Submitted || pe.Status == DocumentStatus.Posted)
                && pe.PaymentType != PaymentType.Receive
                && !existingOrderRefs.Contains(pe.Id))
            .OrderByDescending(pe => pe.PostingDate)
            .ToList();

        return candidates.Select(pe => new CandidatePaymentEntryDto
        {
            Id = pe.Id,
            EntryNumber = pe.PaymentNumber ?? pe.Id.ToShortCode(),
            PostingDate = pe.PostingDate,
            PaymentType = pe.PaymentType.ToString(),
            PartyId = pe.PartyId,
            PartyType = pe.PartyType,
            PaidAmount = pe.BasePaidAmount,
            ReceivedAmount = Math.Round(pe.BaseReceivedAmount, 2, MidpointRounding.AwayFromZero),
            ModeOfPayment = pe.ModeOfPayment,
            PaidFromBankAccountId = pe.PaidFromAccountId,
            PaidToBankAccountId = pe.PaidToAccountId
        }).ToList();
    }

    /// <summary>
    /// Generates structured bank file (CSV) from a submitted Payment Order (Gotcha #6005).
    /// </summary>
    [Authorize(MyERPPermissions.PaymentOrders.Default)]
    public async Task<BankPaymentFileResultDto> GenerateBankFileAsync(Guid id, GenerateBankFileInput? input = null)
    {
        var order = (await _repository.WithDetailsAsync()).First(o => o.Id == id);
        if (order.Status != DocumentStatus.Submitted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Bank payment files can only be generated from submitted Payment Orders.");
        }

        if (order.References.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PaymentOrderHasNoReferences);
        }

        var supplierIds = order.References.Where(r => r.SupplierId.HasValue).Select(r => r.SupplierId!.Value).Distinct().ToList();
        var supplierQuery = await _supplierRepository.GetQueryableAsync();
        var suppliers = supplierQuery.Where(s => supplierIds.Contains(s.Id)).ToDictionary(s => s.Id, s => s.Name);

        var bankAccountIds = order.References.Select(r => r.BankAccountId).Distinct().ToList();
        var bankQuery = await _bankAccountRepository.GetQueryableAsync();
        var bankAccounts = bankQuery.Where(b => bankAccountIds.Contains(b.Id)).ToDictionary(b => b.Id);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("ReferenceType,ReferenceId,PaymentReference,PartyName,BankAccountNo,BankName,SwiftCode,Iban,Amount,ModeOfPayment");

        decimal totalAmount = 0m;
        foreach (var r in order.References)
        {
            var partyName = r.SupplierId.HasValue && suppliers.TryGetValue(r.SupplierId.Value, out var sName) ? sName : "";
            bankAccounts.TryGetValue(r.BankAccountId, out var bAccount);

            var bAccountNo = bAccount?.BankAccountNo ?? "";
            var bName = bAccount?.BankName ?? "";
            var swift = bAccount?.SwiftCode ?? "";
            var iban = bAccount?.Iban ?? "";
            var mode = r.ModeOfPayment ?? "Bank";

            sb.AppendLine($"\"{r.ReferenceType}\",\"{r.ReferenceId}\",\"{r.PaymentReference ?? ""}\",\"{partyName}\",\"{bAccountNo}\",\"{bName}\",\"{swift}\",\"{iban}\",{r.Amount:F2},\"{mode}\"");
            totalAmount += r.Amount;
        }

        var orderNum = string.IsNullOrWhiteSpace(order.OrderNumber) ? order.Id.ToShortCode() : order.OrderNumber;
        var fileName = $"PaymentOrder_{orderNum}_{order.PostingDate:yyyyMMdd}.csv";

        return new BankPaymentFileResultDto
        {
            FileName = fileName,
            FileContent = sb.ToString(),
            MimeType = "text/csv",
            TotalRecords = order.References.Count,
            TotalAmount = totalAmount
        };
    }

    /// <summary>
    /// Calculates summary and breakdown metrics for the Payment Order (Gotcha #6005).
    /// </summary>
    [Authorize(MyERPPermissions.PaymentOrders.Default)]
    public async Task<PaymentOrderSummaryDto> GetSummaryAsync(Guid id)
    {
        var order = (await _repository.WithDetailsAsync()).First(o => o.Id == id);

        var totalAmount = order.References.Sum(r => r.Amount);
        var totalReferences = order.References.Count;
        var distinctSuppliers = order.References.Where(r => r.SupplierId.HasValue).Select(r => r.SupplierId!.Value).Distinct().Count();

        var breakdown = order.References
            .GroupBy(r => string.IsNullOrWhiteSpace(r.ModeOfPayment) ? "Unspecified" : r.ModeOfPayment)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Amount));

        var fulfillmentStatus = await ResolveFulfillmentStatusAsync(order);

        return new PaymentOrderSummaryDto
        {
            PaymentOrderId = order.Id,
            OrderNumber = order.OrderNumber,
            Status = (int)order.Status,
            FulfillmentStatus = fulfillmentStatus,
            TotalReferences = totalReferences,
            TotalAmount = totalAmount,
            DistinctSuppliersCount = distinctSuppliers,
            AmountByModeOfPayment = breakdown
        };
    }

    private async Task<string> ResolveFulfillmentStatusAsync(PaymentOrder order)
    {
        if (order.Status is DocumentStatus.Draft or DocumentStatus.Cancelled
            || order.PaymentOrderType == PaymentOrderType.PaymentEntry)
        {
            return PaymentOrder.ResolveFulfillmentStatus(order.Status, order.PaymentOrderType, null);
        }

        var prIds = order.References
            .Where(r => string.Equals(r.ReferenceType, "PaymentRequest", StringComparison.OrdinalIgnoreCase))
            .Select(r => r.ReferenceId)
            .Distinct()
            .ToList();

        var prMap = new Dictionary<Guid, PaymentRequest>();
        if (prIds.Count > 0)
        {
            var prQuery = await _paymentRequestRepository.GetQueryableAsync();
            if (prQuery != null)
            {
                foreach (var pr in prQuery.Where(p => prIds.Contains(p.Id)).ToList())
                {
                    prMap[pr.Id] = pr;
                }
            }
        }

        // Submitted/posted JEs created by MakePaymentRecordsAsync for this order mark the supplier's rows as paid
        var paidSupplierIds = new HashSet<Guid>();
        var jeQuery = await _journalEntryRepository.WithDetailsAsync(j => j.Lines);
        if (jeQuery == null || !jeQuery.Any())
        {
            jeQuery = await _journalEntryRepository.GetQueryableAsync();
        }
        if (jeQuery != null)
        {
            var orderJes = jeQuery
                .Where(j => j.ReferenceType == "PaymentOrder"
                    && j.ReferenceId == order.Id
                    && (j.Status == DocumentStatus.Submitted || j.Status == DocumentStatus.Posted))
                .ToList();
            foreach (var je in orderJes)
            {
                foreach (var line in je.Lines)
                {
                    if (line.PartyId.HasValue)
                    {
                        paidSupplierIds.Add(line.PartyId.Value);
                    }
                }
            }
        }

        var inputs = order.References.Select(r =>
        {
            prMap.TryGetValue(r.ReferenceId, out var pr);
            var hasPaidJe = r.SupplierId.HasValue && paidSupplierIds.Contains(r.SupplierId.Value);
            return new PaymentOrderReferenceStatusInput(
                RequestStatus: pr?.Status,
                RequestGrandTotal: pr?.GrandTotal ?? r.Amount,
                RequestOutstandingAmount: pr?.OutstandingAmount ?? r.Amount,
                HasSubmittedPaymentRecord: hasPaidJe);
        }).ToList();

        return PaymentOrder.ResolveFulfillmentStatus(order.Status, order.PaymentOrderType, inputs);
    }

    private static PaymentOrderDto MapToDto(PaymentOrder entity, string? fulfillmentStatus = null) => new()
    {
        Id = entity.Id,
        CompanyId = entity.CompanyId,
        OrderNumber = entity.OrderNumber,
        PaymentOrderType = entity.PaymentOrderType,
        PostingDate = entity.PostingDate,
        PartyId = entity.PartyId,
        CompanyBankAccountId = entity.CompanyBankAccountId,
        Status = (int)entity.Status,
        FulfillmentStatus = fulfillmentStatus ?? PaymentOrder.ResolveFulfillmentStatus(entity.Status, entity.PaymentOrderType, null),
        AmendedFromId = entity.AmendedFromId,
        CreationTime = entity.CreationTime,
        LastModificationTime = entity.LastModificationTime,
        References = entity.References.Select(r => new PaymentOrderReferenceDto
        {
            Id = r.Id,
            ReferenceType = r.ReferenceType,
            ReferenceId = r.ReferenceId,
            Amount = r.Amount,
            SupplierId = r.SupplierId,
            ModeOfPayment = r.ModeOfPayment,
            BankAccountId = r.BankAccountId,
            PaymentReference = r.PaymentReference,
        }).ToList(),
    };
}
