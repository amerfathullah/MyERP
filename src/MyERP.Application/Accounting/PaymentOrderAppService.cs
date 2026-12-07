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
        return MapToDto(entity);
    }

    public async Task<PagedResultDto<PaymentOrderDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(o => o.CompanyId == input.CompanyId.Value);

        var totalCount = query.Count();
        var items = query.OrderByDescending(o => o.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<PaymentOrderDto>(totalCount, items.Select(MapToDto).ToList());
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
                if (pr.Status != PaymentRequestStatus.Initiated)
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
        return MapToDto(entity);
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
        entity.Cancel();

        // Reverse any posted bank/cash Journal Entries created by MakePaymentRecordsAsync
        var orchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        if (orchestrator != null)
        {
            await orchestrator.ReverseGlForDocumentAsync("PaymentOrder", entity.Id);
        }

        await _repository.UpdateAsync(entity);
        return MapToDto(entity);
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

        // Per ERPNext commit e0001ab745: require an exchange rate for a foreign-currency bank account
        // rather than silently falling back to 1.0 and balancing the bank row with the wrong amount.
        await ValidateBankAccountExchangeRateAsync(order.CompanyId, bankAccount, order.PostingDate);

        var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
        var fiscalYear = fyQuery.FirstOrDefault(f => f.CompanyId == order.CompanyId
            && f.StartDate <= order.PostingDate && f.EndDate >= order.PostingDate);
        if (fiscalYear == null)
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", order.PostingDate.ToString("yyyy-MM-dd"));

        var totalAmount = rows.Sum(r => r.Amount);
        var modeOfPayment = input.ModeOfPayment ?? rows.First().ModeOfPayment;
        var voucherType = string.Equals(modeOfPayment, "Cash", StringComparison.OrdinalIgnoreCase)
            ? JournalEntryVoucherType.CashEntry
            : JournalEntryVoucherType.BankEntry;

        var je = new JournalEntry(GuidGenerator.Create(), order.CompanyId, fiscalYear.Id, order.PostingDate, order.TenantId)
        {
            VoucherType = voucherType,
            ReferenceType = "PaymentOrder",
            ReferenceId = order.Id,
            ReferenceNumber = order.OrderNumber,
            Narration = $"Payment Order {order.OrderNumber} — {rows.Count} reference(s) for supplier",
        };

        foreach (var row in rows)
        {
            je.AddLineWithParty(supplier.DefaultPayableAccountId.Value, row.Amount, isDebit: true,
                partyId: input.SupplierId, partyType: "Supplier", accountSubType: AccountSubType.AccountsPayable,
                description: row.PaymentReference);
        }

        je.AddLine(bankAccount.AccountId, totalAmount, isDebit: false, description: $"Payment Order {order.OrderNumber}");

        je.Post();
        await _journalEntryRepository.InsertAsync(je);

        return je.Id;
    }

    private async Task ValidateBankAccountExchangeRateAsync(
        Guid companyId,
        BankAccount bankAccount,
        DateTime postingDate)
    {
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var exchangeService = LazyServiceProvider?.LazyGetService<CurrencyExchangeService>();
        if (companyRepo == null || exchangeService == null)
            return;

        var company = await companyRepo.FindAsync(companyId);
        if (company == null)
            return;

        var companyCurrency = string.IsNullOrWhiteSpace(company.CurrencyCode) ? "MYR" : company.CurrencyCode;
        var bankCurrency = !string.IsNullOrWhiteSpace(bankAccount.CurrencyCode)
            ? bankAccount.CurrencyCode
            : companyCurrency;

        var accountRepo = LazyServiceProvider?.LazyGetService<IRepository<Account, Guid>>();
        if (accountRepo != null && bankAccount.AccountId != Guid.Empty)
        {
            var glAccount = await accountRepo.FindAsync(bankAccount.AccountId);
            if (!string.IsNullOrWhiteSpace(glAccount?.Currency))
            {
                bankCurrency = glAccount.Currency!;
            }
        }

        if (!string.Equals(bankCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            await exchangeService.GetExchangeRateAsync(bankCurrency, companyCurrency, postingDate, throwOnMissing: true);
        }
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
                && pr.Status == PaymentRequestStatus.Initiated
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
            EntryNumber = pe.PaymentNumber ?? pe.Id.ToString()[..8].ToUpperInvariant(),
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

        var orderNum = string.IsNullOrWhiteSpace(order.OrderNumber) ? order.Id.ToString()[..8] : order.OrderNumber;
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

        return new PaymentOrderSummaryDto
        {
            PaymentOrderId = order.Id,
            OrderNumber = order.OrderNumber,
            Status = (int)order.Status,
            TotalReferences = totalReferences,
            TotalAmount = totalAmount,
            DistinctSuppliersCount = distinctSuppliers,
            AmountByModeOfPayment = breakdown
        };
    }

    private static PaymentOrderDto MapToDto(PaymentOrder entity) => new()
    {
        Id = entity.Id,
        CompanyId = entity.CompanyId,
        OrderNumber = entity.OrderNumber,
        PaymentOrderType = entity.PaymentOrderType,
        PostingDate = entity.PostingDate,
        PartyId = entity.PartyId,
        CompanyBankAccountId = entity.CompanyBankAccountId,
        Status = (int)entity.Status,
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
