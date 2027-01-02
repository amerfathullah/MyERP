using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.PaymentEntries.Default)]
public class BankReconciliationAppService : ApplicationService, IBankReconciliationAppService
{
    private readonly IRepository<BankTransaction, Guid> _repository;
    private readonly IRepository<PaymentEntry, Guid> _paymentEntryRepository;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IRepository<BankAccount, Guid> _bankAccountRepository;
    private readonly BankAutoMatchService _autoMatchService;
    private readonly BankInternalTransferService _internalTransferService;

    public BankReconciliationAppService(
        IRepository<BankTransaction, Guid> repository,
        IRepository<PaymentEntry, Guid> paymentEntryRepository,
        IRepository<JournalEntry, Guid> journalEntryRepository,
        IRepository<BankAccount, Guid> bankAccountRepository,
        BankAutoMatchService autoMatchService,
        BankInternalTransferService internalTransferService)
    {
        _repository = repository;
        _paymentEntryRepository = paymentEntryRepository;
        _journalEntryRepository = journalEntryRepository;
        _bankAccountRepository = bankAccountRepository;
        _autoMatchService = autoMatchService;
        _internalTransferService = internalTransferService;
    }

    public async Task<PagedResultDto<BankTransactionDto>> GetTransactionsAsync(GetBankTransactionsDto input)
    {
        // Per ERPNext PR #59081 / commit 970f32a342: validate date range
        if (input.DateFrom.HasValue && input.DateTo.HasValue && input.DateFrom.Value > input.DateTo.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid)
                .WithData("reason", "From Date cannot be greater than To Date");
        }

        var query = await _repository.GetQueryableAsync();
        query = query.Where(t => t.BankAccountId == input.BankAccountId);

        if (input.IsReconciled.HasValue)
            query = query.Where(t => t.IsReconciled == input.IsReconciled.Value);
        if (input.DateFrom.HasValue)
            query = query.Where(t => t.TransactionDate >= input.DateFrom.Value);
        if (input.DateTo.HasValue)
            query = query.Where(t => t.TransactionDate <= input.DateTo.Value);

        var totalCount = query.Count();
        var items = query
            .OrderByDescending(t => t.TransactionDate)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        return new PagedResultDto<BankTransactionDto>(
            totalCount,
            items.Select(ObjectMapper.Map<BankTransaction, BankTransactionDto>).ToList());
    }

    [Authorize(MyERPPermissions.PaymentEntries.Edit)]
    public async Task<BankTransactionDto> ReconcileAsync(ReconcileBankTransactionDto input)
    {
        var tx = await _repository.GetAsync(input.TransactionId);

        if (tx.IsReconciled)
            throw new Volo.Abp.BusinessException("MyERP:02048")
                .WithData("transactionId", tx.Id);

        if (input.PaymentEntryId.HasValue == input.JournalEntryId.HasValue)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Exactly one of PaymentEntryId or JournalEntryId must be set.");

        // Prevent the same voucher from being reconciled against more than one bank transaction —
        // MyERP's model links a voucher 1:1 to a bank transaction (no partial-allocation child
        // table like ERPNext's), so a second reconciliation of an already-linked voucher would
        // silently overwrite which statement line it's cleared against.
        var txQuery = await _repository.GetQueryableAsync();
        var alreadyAllocated = input.PaymentEntryId.HasValue
            ? txQuery.Any(t => t.Id != tx.Id && t.IsReconciled && t.PaymentEntryId == input.PaymentEntryId.Value)
            : txQuery.Any(t => t.Id != tx.Id && t.IsReconciled && t.JournalEntryId == input.JournalEntryId!.Value);
        if (alreadyAllocated)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "This voucher is already reconciled against another bank transaction.");

        // A statement-line match is the most authoritative "this cleared the bank" signal there
        // is — feed it into ClearanceDate so the Bank Reconciliation Statement (which reads
        // ClearanceDate, not BankTransaction.IsReconciled) actually reflects statement matches
        // instead of only entries separately marked cleared via BankClearanceAppService.
        // Authorize write permission on the underlying target voucher (ERPNext PR #59358).
        if (input.PaymentEntryId.HasValue)
        {
            await CheckPolicyAsync(MyERPPermissions.PaymentEntries.Edit);
            var pe = await _paymentEntryRepository.GetAsync(input.PaymentEntryId.Value);
            if (pe.Status != Core.DocumentStatus.Posted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                    .WithData("documentType", "PaymentEntry")
                    .WithData("status", pe.Status.ToString())
                    .WithData("detail", "Only posted Payment Entries can be reconciled against a bank transaction.");
            }
            if (tx.CompanyId != Guid.Empty && pe.CompanyId != Guid.Empty && pe.CompanyId != tx.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("paymentEntryCompany", pe.CompanyId)
                    .WithData("transactionCompany", tx.CompanyId);
            }
            if (tx.TransactionDate.Date < pe.PostingDate.Date)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Clearance date ({tx.TransactionDate:yyyy-MM-dd}) cannot be earlier than Payment Entry posting date ({pe.PostingDate:yyyy-MM-dd}).");
            }
            var oldDate = pe.ClearanceDate;
            tx.Reconcile(pe.Id, input.MatchedDocumentRef);
            pe.SetClearanceDate(tx.TransactionDate);
            await _paymentEntryRepository.UpdateAsync(pe);
            await RecordClearanceDateAuditAsync(
                "PaymentEntry", pe.Id, pe.CompanyId, pe.PaymentNumber ?? pe.Id.ToShortCode(),
                oldDate, tx.TransactionDate, $"BankTransaction {tx.ReferenceNumber ?? tx.Id.ToShortCode()}", pe.TenantId);
        }
        else
        {
            await CheckPolicyAsync(MyERPPermissions.JournalEntries.Post);
            var je = await _journalEntryRepository.GetAsync(input.JournalEntryId!.Value);
            if (je.Status != Core.DocumentStatus.Posted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                    .WithData("documentType", "JournalEntry")
                    .WithData("status", je.Status.ToString())
                    .WithData("detail", "Only posted Journal Entries can be reconciled against a bank transaction.");
            }
            if (tx.CompanyId != Guid.Empty && je.CompanyId != Guid.Empty && je.CompanyId != tx.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("journalEntryCompany", je.CompanyId)
                    .WithData("transactionCompany", tx.CompanyId);
            }
            if (tx.TransactionDate.Date < je.PostingDate.Date)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Clearance date ({tx.TransactionDate:yyyy-MM-dd}) cannot be earlier than Journal Entry posting date ({je.PostingDate:yyyy-MM-dd}).");
            }
            var oldDate = je.ClearanceDate;
            tx.ReconcileWithJournalEntry(je.Id, input.MatchedDocumentRef);
            je.SetClearanceDate(tx.TransactionDate);
            await _journalEntryRepository.UpdateAsync(je);
            await RecordClearanceDateAuditAsync(
                "JournalEntry", je.Id, je.CompanyId, je.EntryNumber ?? je.Id.ToShortCode(),
                oldDate, tx.TransactionDate, $"BankTransaction {tx.ReferenceNumber ?? tx.Id.ToShortCode()}", je.TenantId);
        }

        await _repository.UpdateAsync(tx);
        return ObjectMapper.Map<BankTransaction, BankTransactionDto>(tx);
    }

    [Authorize(MyERPPermissions.PaymentEntries.Edit)]
    public async Task<BankTransactionDto> UnreconcileAsync(Guid id)
    {
        var tx = await _repository.GetAsync(id);
        var previousPaymentEntryId = tx.PaymentEntryId;
        var previousJournalEntryId = tx.JournalEntryId;
        tx.Unreconcile();
        await _repository.UpdateAsync(tx);

        if (previousPaymentEntryId.HasValue)
        {
            await CheckPolicyAsync(MyERPPermissions.PaymentEntries.Edit);
            var pe = await _paymentEntryRepository.FindAsync(previousPaymentEntryId.Value);
            if (pe != null && pe.ClearanceDate == tx.TransactionDate)
            {
                var oldDate = pe.ClearanceDate;
                pe.SetClearanceDate(null);
                await _paymentEntryRepository.UpdateAsync(pe);
                await RecordClearanceDateAuditAsync(
                    "PaymentEntry", pe.Id, pe.CompanyId, pe.PaymentNumber ?? pe.Id.ToShortCode(),
                    oldDate, null, $"BankTransaction {tx.ReferenceNumber ?? tx.Id.ToShortCode()}", pe.TenantId);
            }
        }
        else if (previousJournalEntryId.HasValue)
        {
            await CheckPolicyAsync(MyERPPermissions.JournalEntries.Post);
            var je = await _journalEntryRepository.FindAsync(previousJournalEntryId.Value);
            if (je != null && je.ClearanceDate == tx.TransactionDate)
            {
                var oldDate = je.ClearanceDate;
                je.SetClearanceDate(null);
                await _journalEntryRepository.UpdateAsync(je);
                await RecordClearanceDateAuditAsync(
                    "JournalEntry", je.Id, je.CompanyId, je.EntryNumber ?? je.Id.ToShortCode(),
                    oldDate, null, $"BankTransaction {tx.ReferenceNumber ?? tx.Id.ToShortCode()}", je.TenantId);
            }
        }

        return ObjectMapper.Map<BankTransaction, BankTransactionDto>(tx);
    }

    /// <summary>
    /// Records clearance date changes from bank reconciliation in DocumentActivityLog.
    /// Per ERPNext PR #66579 (commit ea4f30df50): record clearance date changes in version history.
    /// </summary>
    private async Task RecordClearanceDateAuditAsync(
        string documentType,
        Guid documentId,
        Guid companyId,
        string documentNumber,
        DateTime? previousClearanceDate,
        DateTime? newClearanceDate,
        string updaterReference,
        Guid? tenantId)
    {
        if (previousClearanceDate == newClearanceDate)
            return;

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null)
            return;

        var oldText = previousClearanceDate.HasValue ? previousClearanceDate.Value.ToString("yyyy-MM-dd") : "(none)";
        var newText = newClearanceDate.HasValue ? newClearanceDate.Value.ToString("yyyy-MM-dd") : "(none)";
        var logId = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var userId = LazyServiceProvider != null ? CurrentUser?.Id : null;

        await activityLogRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            logId,
            documentType,
            documentId,
            "ClearanceDateUpdated",
            companyId,
            documentNumber,
            previousStatus: oldText,
            newStatus: newText,
            performedByUserId: userId,
            details: $"Clearance date changed from {oldText} to {newText} via {updaterReference}",
            tenantId: tenantId));
    }

    [Authorize(MyERPPermissions.PaymentEntries.Edit)]
    public async Task<BankTransactionDto> ImportTransactionAsync(ImportBankTransactionDto input)
    {
        if (input.Amount == 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(input.Amount))
                .WithData("detail", "Transaction amount must be non-zero.");
        }

        var bankAccount = await _bankAccountRepository.FindAsync(input.BankAccountId);
        if (bankAccount != null
            && input.CompanyId != Guid.Empty
            && bankAccount.CompanyId != Guid.Empty
            && bankAccount.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("bankAccountCompany", bankAccount.CompanyId)
                .WithData("documentCompany", input.CompanyId);
        }

        var tx = new BankTransaction(
            GuidGenerator.Create(),
            input.CompanyId,
            input.BankAccountId,
            input.TransactionDate,
            input.Description,
            input.Amount,
            CurrentTenant.Id)
        {
            ReferenceNumber = input.ReferenceNumber
        };

        await _repository.InsertAsync(tx);
        return ObjectMapper.Map<BankTransaction, BankTransactionDto>(tx);
    }

    [Authorize(MyERPPermissions.PaymentEntries.Edit)]
    public async Task<AutoMatchResultDto> AutoMatchAsync(Guid bankAccountId, Guid companyId)
    {
        var result = await _autoMatchService.AutoMatchAsync(bankAccountId, companyId);
        return new AutoMatchResultDto
        {
            MatchedCount = result.MatchedCount,
            PartiallyReconciledCount = result.PartiallyReconciledCount,
            UnmatchedCount = result.UnmatchedCount,
        };
    }

    public async Task<BankReconciliationSummaryDto> GetSummaryAsync(Guid bankAccountId)
    {
        var query = await _repository.GetQueryableAsync();
        var txs = query.Where(t => t.BankAccountId == bankAccountId).ToList();

        return new BankReconciliationSummaryDto
        {
            TotalTransactions = txs.Count,
            ReconciledCount = txs.Count(t => t.IsReconciled),
            UnreconciledCount = txs.Count(t => !t.IsReconciled),
            TotalDeposits = txs.Where(t => t.Amount > 0).Sum(t => t.Amount),
            TotalWithdrawals = txs.Where(t => t.Amount < 0).Sum(t => Math.Abs(t.Amount)),
            UnreconciledBalance = txs.Where(t => !t.IsReconciled).Sum(t => t.Amount),
        };
    }

    /// <summary>
    /// Returns ranked match candidates for manual reconciliation.
    /// Per ERPNext: manual matching shows all candidates sorted by composite rank.
    /// </summary>
    public async Task<List<MatchCandidateDto>> GetMatchCandidatesAsync(Guid bankTransactionId, Guid companyId, IEnumerable<string>? documentTypes = null)
    {
        var candidates = await _autoMatchService.GetMatchCandidatesAsync(bankTransactionId, companyId, documentTypes);
        return candidates.Select(c => new MatchCandidateDto
        {
            VoucherType = c.VoucherType,
            PaymentEntryId = c.PaymentEntryId,
            JournalEntryId = c.JournalEntryId,
            PaymentNumber = c.PaymentNumber,
            Amount = c.Amount,
            PostingDate = c.PostingDate,
            ReferenceNumber = c.ReferenceNumber,
            Rank = c.Rank,
        }).ToList();
    }

    /// <summary>
    /// Searches for a mirror bank transaction (opposite-sign in different bank account).
    /// Per ERPNext search_for_transfer_transaction: respects AccountsSettings.transfer_match_days (default 3).
    /// </summary>
    public async Task<MirrorTransactionDto?> SearchForMirrorTransactionAsync(Guid transactionId)
    {
        var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<AccountsSettings, Guid>>();
        var settings = (await settingsRepo.GetQueryableAsync()).FirstOrDefault();
        var matchDays = settings != null && settings.TransferMatchDays >= 0
            ? settings.TransferMatchDays
            : BankInternalTransferService.DefaultTransferMatchDays;

        var result = await _internalTransferService.SearchForMirrorTransactionAsync(transactionId, matchDays);
        if (result == null) return null;

        return new MirrorTransactionDto
        {
            TransactionId = result.TransactionId,
            BankAccountId = result.BankAccountId,
            ReferenceNumber = result.ReferenceNumber,
            TransactionDate = result.TransactionDate,
            Deposit = result.Deposit,
            Withdrawal = result.Withdrawal,
            CurrencyCode = result.CurrencyCode,
        };
    }

    /// <summary>
    /// Creates an Internal Transfer Payment Entry from a bank transaction.
    /// Per ERPNext create_internal_transfer: creates PE, reconciles source + mirror.
    /// </summary>
    [Authorize(MyERPPermissions.PaymentEntries.Create)]
    public async Task<InternalTransferResultDto> CreateInternalTransferAsync(CreateInternalTransferDto input)
    {
        var tx = await _repository.GetAsync(input.BankTransactionId);
        if (tx.IsReconciled)
        {
            throw new BusinessException("MyERP:02048")
                .WithData("transactionId", tx.Id);
        }

        // tx.BankAccountId is a BankAccount.Id, not a GL Account.Id — BankAccount has its own
        // separate AccountId linking it 1:1 to the real GL account.
        var sourceBankAccount = await _bankAccountRepository.GetAsync(tx.BankAccountId);
        if (input.CompanyId != Guid.Empty
            && sourceBankAccount.CompanyId != Guid.Empty
            && sourceBankAccount.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("bankAccountCompany", sourceBankAccount.CompanyId)
                .WithData("documentCompany", input.CompanyId);
        }
        var sourceBankGlId = sourceBankAccount.AccountId;

        // Caller may pass either a target BankAccount.Id (from UI dropdown) or its GL Account.Id.
        var targetBankAccount = await _bankAccountRepository.FindAsync(input.TargetBankAccountGlId);
        if (targetBankAccount != null
            && input.CompanyId != Guid.Empty
            && targetBankAccount.CompanyId != Guid.Empty
            && targetBankAccount.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("bankAccountCompany", targetBankAccount.CompanyId)
                .WithData("documentCompany", input.CompanyId);
        }
        var targetBankGlId = targetBankAccount != null
            ? targetBankAccount.AccountId
            : input.TargetBankAccountGlId;

        await ValidateAccountForCompanyAsync(input.CompanyId, sourceBankGlId);
        await ValidateAccountForCompanyAsync(input.CompanyId, targetBankGlId);

        var spec = _internalTransferService.BuildInternalTransfer(
            tx, sourceBankGlId, targetBankGlId, input.CompanyId);

        // Per ERPNext PR #58529: reject same-account internal transfers
        if (spec.PaidFromAccountId != Guid.Empty && spec.PaidFromAccountId == spec.PaidToAccountId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.SameAccountInternalTransfer);
        }

        // Create the Internal Transfer Payment Entry (preserve foreign currency & exchange rate when present)
        var transferCurrency = !string.IsNullOrWhiteSpace(tx.CurrencyCode) ? tx.CurrencyCode : "MYR";
        var transferRate = 1m;
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
        var company = companyRepo != null ? await companyRepo.FindAsync(spec.CompanyId) : null;
        var companyCurrency = !string.IsNullOrWhiteSpace(company?.CurrencyCode) ? company.CurrencyCode : "MYR";
        if (!string.Equals(transferCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var currencyExchangeService = LazyServiceProvider?.LazyGetService<MyERP.Accounting.DomainServices.CurrencyExchangeService>();
            if (currencyExchangeService != null)
            {
                var rate = await currencyExchangeService.GetExchangeRateAsync(transferCurrency, companyCurrency, spec.PostingDate);
                if (rate > 0m)
                {
                    transferRate = rate;
                }
            }
        }

        var pe = new PaymentEntry(
            GuidGenerator.Create(),
            spec.CompanyId,
            PaymentType.InternalTransfer,
            spec.PostingDate,
            spec.Amount,
            spec.PaidFromAccountId,
            spec.PaidToAccountId,
            CurrentTenant.Id)
        {
            CurrencyCode = transferCurrency,
            ExchangeRate = transferRate,
            SourceExchangeRate = transferRate,
            TargetExchangeRate = transferRate,
            ReferenceNumber = spec.ReferenceNumber,
            ReferenceDate = spec.PostingDate,
            PaymentNumber = await GenerateInternalTransferNumberAsync(spec.CompanyId),
        };

        pe.Submit();
        pe.Post();
        pe.SetClearanceDate(spec.PostingDate);
        await _paymentEntryRepository.InsertAsync(pe);

        // Post balanced GL Journal Entry (DR PaidToAccountId, CR PaidFromAccountId) when an open
        // FiscalYear is configured — previously CreateInternalTransferAsync flipped PE to Posted
        // without creating any GL entry, leaving both bank GL accounts permanently out of sync.
        await TryPostInternalTransferGlAsync(pe);

        // Reconcile both sides (source + mirror)
        await _internalTransferService.ReconcileBothSidesAsync(
            input.BankTransactionId,
            input.MirrorTransactionId,
            pe.Id,
            pe.PaymentNumber);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "PaymentEntry", pe.Id, "Posted",
                spec.CompanyId, pe.PaymentNumber, "Draft", "Posted",
                CurrentUser.Id, details: $"Internal transfer from bank transaction: {tx.Description}",
                tenantId: CurrentTenant.Id));
        }

        return new InternalTransferResultDto
        {
            PaymentEntryId = pe.Id,
            PaymentNumber = pe.PaymentNumber,
            SourceTransactionId = input.BankTransactionId,
            MirrorTransactionId = input.MirrorTransactionId,
        };
    }

    /// <summary>
    /// Creates a Payment Entry directly from a bank transaction and auto-reconciles it.
    /// Per ERPNext banking module (gotcha #784): sets reconciliation_type = "Voucher Created".
    /// Deposit transactions → Receive type PE (money in from customer).
    /// Withdrawal transactions → Pay type PE (money out to supplier).
    /// </summary>
    [Authorize(MyERPPermissions.PaymentEntries.Create)]
    public async Task<VoucherCreatedResultDto> CreatePaymentEntryFromTransactionAsync(CreatePEFromTransactionDto input)
    {
        var tx = await _repository.GetAsync(input.BankTransactionId);

        if (tx.IsReconciled)
        {
            throw new Volo.Abp.BusinessException("MyERP:02048")
                .WithData("transactionId", tx.Id);
        }

        // input.BankAccountId may be either the BankAccount entity Id (e.g. from UI) or the bank GL Account Id.
        var bankAccountEntity = await _bankAccountRepository.FindAsync(input.BankAccountId)
            ?? await _bankAccountRepository.FindAsync(tx.BankAccountId);
        if (bankAccountEntity != null
            && input.CompanyId != Guid.Empty
            && bankAccountEntity.CompanyId != Guid.Empty
            && bankAccountEntity.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("bankAccountCompany", bankAccountEntity.CompanyId)
                .WithData("documentCompany", input.CompanyId);
        }

        var bankGlAccountId = bankAccountEntity != null && input.BankAccountId == bankAccountEntity.Id
            ? bankAccountEntity.AccountId
            : input.BankAccountId;

        await ValidateAccountForCompanyAsync(input.CompanyId, bankGlAccountId);
        await ValidateAccountForCompanyAsync(input.CompanyId, input.PartyAccountId);

        // Positive amount / deposit = money received → Receive type
        // Negative amount / withdrawal = money paid → Pay type
        var isDeposit = tx.Deposit > 0 || (tx.Withdrawal == 0 && tx.Amount > 0);
        var paymentType = isDeposit ? PaymentType.Receive : PaymentType.Pay;
        var bankSideAmount = tx.Deposit > 0
            ? tx.Deposit
            : (tx.Withdrawal > 0 ? tx.Withdrawal : Math.Abs(tx.Amount));

        // Receive: paid_from = party account (customer), paid_to = bank GL account
        // Pay: paid_from = bank GL account, paid_to = party account (supplier)
        var paidFromAccountId = isDeposit ? input.PartyAccountId : bankGlAccountId;
        var paidToAccountId = isDeposit ? bankGlAccountId : input.PartyAccountId;

        // Per ERPNext #65814 (set_multi_currency_amounts): resolve bank GL & party GL currencies
        // and derive the rounded party-side amount from the authoritative bank-side amount.
        var amounts = await ResolveMultiCurrencyPaymentAmountsAsync(
            input.CompanyId, tx, bankAccountEntity, bankGlAccountId, input.PartyAccountId, isDeposit, bankSideAmount);

        var numberGenerator = LazyServiceProvider?.LazyGetService<Core.DomainServices.IDocumentNumberGenerator>();
        string peNumber;
        if (numberGenerator == null)
        {
            peNumber = $"PE-{tx.TransactionDate:yyyyMMdd}-{GuidGenerator.Create().ToShortCode()}";
        }
        else
        {
            try
            {
                peNumber = await numberGenerator.GenerateAsync("PaymentEntry", input.CompanyId, tx.TransactionDate);
            }
            catch (BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
            {
                try
                {
                    peNumber = await numberGenerator.GenerateAsync("PE", input.CompanyId, tx.TransactionDate);
                }
                catch (BusinessException innerEx) when (innerEx.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
                {
                    peNumber = $"PE-{tx.TransactionDate:yyyyMMdd}-{GuidGenerator.Create().ToShortCode()}";
                }
            }
        }

        var pe = new PaymentEntry(
            GuidGenerator.Create(),
            input.CompanyId,
            paymentType,
            tx.TransactionDate,
            amounts.PaidAmount,
            paidFromAccountId,
            paidToAccountId,
            CurrentTenant.Id)
        {
            PaymentNumber = peNumber,
            ReferenceNumber = tx.ReferenceNumber,
            PartyType = input.PartyType,
            PartyId = input.PartyId,
            ModeOfPaymentId = input.ModeOfPaymentId,
            CurrencyCode = amounts.PaidFromCurrency,
            ExchangeRate = amounts.SourceExchangeRate,
            SourceExchangeRate = amounts.SourceExchangeRate,
            TargetExchangeRate = amounts.TargetExchangeRate,
            ReceivedAmount = amounts.ReceivedAmount,
        };

        if (input.AgainstInvoiceId.HasValue)
        {
            pe.AgainstInvoiceId = input.AgainstInvoiceId.Value;
            pe.AgainstInvoiceType = input.PartyType == "Customer" ? "SalesInvoice" : "PurchaseInvoice";
            if (pe.AgainstInvoiceType == "SalesInvoice")
            {
                var discountingAccounts = LazyServiceProvider?.LazyGetService<InvoiceDiscountingAccountResolver>();
                if (discountingAccounts != null)
                    await discountingAccounts.ValidatePartyAccountAsync([input.AgainstInvoiceId.Value], input.PartyAccountId);
            }
        }

        // Submit + Post the PE atomically (bank reconciliation creates posted entries)
        pe.Submit();
        pe.Post();
        pe.SetClearanceDate(tx.TransactionDate);
        await _paymentEntryRepository.InsertAsync(pe);

        // Post GL + PLE when running with DI and an open FiscalYear is configured
        await TryPostCreatedPaymentEntryAsync(pe, input.PartyAccountId, amounts.PartyCurrency, amounts.PartySideAmount);

        // Auto-reconcile: link bank transaction to the newly created PE
        tx.Reconcile(pe.Id, pe.PaymentNumber);
        await _repository.UpdateAsync(tx);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "PaymentEntry", pe.Id, "Posted",
                input.CompanyId, peNumber, "Draft", "Posted",
                CurrentUser.Id, details: $"Created from bank transaction: {tx.Description}",
                tenantId: CurrentTenant.Id));
        }

        return new VoucherCreatedResultDto
        {
            PaymentEntryId = pe.Id,
            PaymentNumber = peNumber,
            Amount = bankSideAmount,
            BankCurrencyCode = amounts.BankCurrency,
            PaidAmount = pe.PaidAmount,
            PaidCurrencyCode = amounts.PaidFromCurrency,
            ReceivedAmount = pe.ReceivedAmount,
            ReceivedCurrencyCode = amounts.PaidToCurrency,
            PaymentType = paymentType.ToString(),
            BankTransactionId = tx.Id,
            IsReconciled = true,
        };
    }

    private async Task<(
        string BankCurrency,
        string PartyCurrency,
        string PaidFromCurrency,
        string PaidToCurrency,
        decimal SourceExchangeRate,
        decimal TargetExchangeRate,
        decimal PaidAmount,
        decimal ReceivedAmount,
        decimal PartySideAmount)> ResolveMultiCurrencyPaymentAmountsAsync(
        Guid companyId,
        BankTransaction tx,
        BankAccount? bankAccountEntity,
        Guid bankGlAccountId,
        Guid partyAccountId,
        bool isDeposit,
        decimal bankSideAmount)
    {
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
        var accountRepo = LazyServiceProvider?.LazyGetService<IRepository<Account, Guid>>();
        var fxService = LazyServiceProvider?.LazyGetService<CurrencyExchangeService>();

        var company = companyRepo != null ? await companyRepo.FindAsync(companyId) : null;
        var companyCurrency = company?.CurrencyCode ?? tx.CurrencyCode ?? "MYR";

        var bankGlAccount = accountRepo != null ? await accountRepo.FindAsync(bankGlAccountId) : null;
        var partyAccount = accountRepo != null ? await accountRepo.FindAsync(partyAccountId) : null;

        var bankCurrency = !string.IsNullOrWhiteSpace(bankGlAccount?.Currency)
            ? bankGlAccount!.Currency!
            : (!string.IsNullOrWhiteSpace(bankAccountEntity?.CurrencyCode)
                ? bankAccountEntity!.CurrencyCode
                : (!string.IsNullOrWhiteSpace(tx.CurrencyCode) ? tx.CurrencyCode! : companyCurrency));

        var partyCurrency = !string.IsNullOrWhiteSpace(partyAccount?.Currency)
            ? partyAccount!.Currency!
            : companyCurrency;

        var paidFromCurrency = isDeposit ? partyCurrency : bankCurrency;
        var paidToCurrency = isDeposit ? bankCurrency : partyCurrency;

        var sourceRate = string.Equals(paidFromCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase)
            ? 1m
            : (fxService != null ? await fxService.GetExchangeRateAsync(paidFromCurrency, companyCurrency, tx.TransactionDate) : 1m);
        var targetRate = string.Equals(paidToCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase)
            ? 1m
            : (fxService != null ? await fxService.GetExchangeRateAsync(paidToCurrency, companyCurrency, tx.TransactionDate) : 1m);

        if (sourceRate <= 0) sourceRate = 1m;
        if (targetRate <= 0) targetRate = 1m;

        decimal paidAmount;
        decimal receivedAmount;
        var sameCurrency = string.Equals(paidFromCurrency, paidToCurrency, StringComparison.OrdinalIgnoreCase);

        if (isDeposit)
        {
            receivedAmount = bankSideAmount;
            paidAmount = sameCurrency
                ? receivedAmount
                : Math.Round(receivedAmount * targetRate / sourceRate, 2, MidpointRounding.AwayFromZero);
        }
        else
        {
            paidAmount = bankSideAmount;
            receivedAmount = sameCurrency
                ? paidAmount
                : Math.Round(paidAmount * sourceRate / targetRate, 2, MidpointRounding.AwayFromZero);
        }

        var partySideAmount = isDeposit ? paidAmount : receivedAmount;
        return (bankCurrency, partyCurrency, paidFromCurrency, paidToCurrency, sourceRate, targetRate, paidAmount, receivedAmount, partySideAmount);
    }

    private async Task TryPostInternalTransferGlAsync(PaymentEntry pe)
    {
        var fyRepo = LazyServiceProvider?.LazyGetService<IRepository<FiscalYear, Guid>>();
        var jeRepo = LazyServiceProvider?.LazyGetService<IRepository<JournalEntry, Guid>>();
        if (fyRepo == null || jeRepo == null)
            return;

        var postingDay = pe.PostingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var fyQuery = await fyRepo.GetQueryableAsync();
        var matchingFy = fyQuery.FirstOrDefault(f => f.CompanyId == pe.CompanyId
            && f.StartDate < nextDay
            && f.EndDate >= postingDay);
        if (matchingFy != null && matchingFy.IsClosed)
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", pe.PostingDate.ToString("yyyy-MM-dd"))
                .WithData("fiscalYear", matchingFy.Name);
        var fy = matchingFy;
        if (fy == null)
            return;

        var postingOrchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        if (postingOrchestrator != null)
        {
            await postingOrchestrator.ValidatePostingPeriodAsync(pe.CompanyId, pe.PostingDate, "PaymentEntry");
        }

        var basePaid = Math.Round(pe.PaidAmount * (pe.SourceExchangeRate > 0 ? pe.SourceExchangeRate : pe.ExchangeRate), 2);
        var baseReceived = Math.Round(pe.ReceivedAmount * (pe.TargetExchangeRate > 0 ? pe.TargetExchangeRate : pe.ExchangeRate), 2);
        var amount = basePaid > 0 ? basePaid : pe.PaidAmount;
        var received = baseReceived > 0 ? baseReceived : amount;
        if (amount <= 0)
            return;

        var transferJe = new JournalEntry(
            GuidGenerator.Create(),
            pe.CompanyId,
            fy.Id,
            pe.PostingDate,
            pe.TenantId)
        {
            VoucherType = JournalEntryVoucherType.BankEntry,
            ReferenceType = "PaymentEntry",
            ReferenceId = pe.Id,
            Narration = $"Internal Transfer {pe.PaymentNumber}",
        };

        // CR Source Bank Account (funds outgoing), DR Destination Bank Account (funds incoming)
        var posting = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        transferJe.AddLineWithDimensions(pe.PaidFromAccountId, amount, false, pe.CostCenterId, pe.ProjectId, null, "Internal Transfer - Paid From");
        if (posting != null) await posting.TagAccountCurrencyAsync(pe.CompanyId, transferJe.Lines[^1], pe.PaidAmount);
        transferJe.AddLineWithDimensions(pe.PaidToAccountId, received, true, pe.CostCenterId, pe.ProjectId, null, "Internal Transfer - Paid To");
        if (posting != null) await posting.TagAccountCurrencyAsync(pe.CompanyId, transferJe.Lines[^1], pe.ReceivedAmount);

        var fxDiff = Math.Round(received - amount, 2, MidpointRounding.AwayFromZero);
        if (fxDiff != 0m)
        {
            var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
            var company = companyRepo != null ? await companyRepo.FindAsync(pe.CompanyId) : null;
            var fxAccountId = company?.GetExchangeGainLossAccountId(isGain: fxDiff > 0m);
            if (!fxAccountId.HasValue)
            {
                throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                    .WithData("reason", "Exchange Gain/Loss account is required for cross-currency internal transfers with exchange rate differences.");
            }

            transferJe.AddLineWithDimensions(
                fxAccountId.Value,
                Math.Abs(fxDiff),
                isDebit: fxDiff < 0m,
                pe.CostCenterId,
                pe.ProjectId,
                null,
                "Internal Transfer - Exchange Gain/Loss");
            if (posting != null) await posting.TagAccountCurrencyAsync(pe.CompanyId, transferJe.Lines[^1], Math.Abs(fxDiff));
        }

        transferJe.Post();
        await jeRepo.InsertAsync(transferJe);
    }

    private async Task TryPostCreatedPaymentEntryAsync(
        PaymentEntry pe,
        Guid partyAccountId,
        string partyCurrency,
        decimal partySideAmount)
    {
        var postingOrchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        var fyRepo = LazyServiceProvider?.LazyGetService<IRepository<FiscalYear, Guid>>();
        if (postingOrchestrator == null || fyRepo == null)
            return;

        var postingDay = pe.PostingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var fyQuery = await fyRepo.GetQueryableAsync();
        var matchingFy = fyQuery.FirstOrDefault(f => f.CompanyId == pe.CompanyId
            && f.StartDate < nextDay
            && f.EndDate >= postingDay);
        if (matchingFy != null && matchingFy.IsClosed)
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", pe.PostingDate.ToString("yyyy-MM-dd"))
                .WithData("fiscalYear", matchingFy.Name);
        if (matchingFy == null)
            return;

        var allocations = pe.AgainstInvoiceId.HasValue
            ? new[]
            {
                new PaymentAllocation
                {
                    VoucherType = pe.AgainstInvoiceType ?? (pe.PartyType == "Customer" ? "SalesInvoice" : "PurchaseInvoice"),
                    VoucherId = pe.AgainstInvoiceId.Value,
                    AllocatedAmount = partySideAmount,
                }
            }
            : Array.Empty<PaymentAllocation>();

        if (!string.IsNullOrWhiteSpace(pe.PartyType) && pe.PartyId.HasValue)
        {
            await postingOrchestrator.PostPaymentEntryAsync(
                pe,
                partyAccountId: partyAccountId,
                partyType: pe.PartyType,
                partyId: pe.PartyId.Value,
                accountCurrency: pe.CurrencyCode,
                exchangeRate: pe.ExchangeRate,
                allocations: allocations,
                paidFromAccountId: pe.PaidFromAccountId,
                paidToAccountId: pe.PaidToAccountId);
        }

        if (!pe.AgainstInvoiceId.HasValue)
            return;

        if (pe.AgainstInvoiceType == "SalesInvoice")
        {
            var siRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            if (siRepo != null)
            {
                var si = await siRepo.FindAsync(pe.AgainstInvoiceId.Value);
                if (si != null)
                {
                    si.AmountPaid = Math.Max(0, si.AmountPaid + partySideAmount);
                    await siRepo.UpdateAsync(si);
                }
            }
        }
        else if (pe.AgainstInvoiceType == "PurchaseInvoice")
        {
            var piRepo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            if (piRepo != null)
            {
                var pi = await piRepo.FindAsync(pe.AgainstInvoiceId.Value);
                if (pi != null)
                {
                    pi.AmountPaid = Math.Max(0, pi.AmountPaid + partySideAmount);
                    await piRepo.UpdateAsync(pi);
                }
            }
        }
    }

    /// <summary>
    /// Creates a Journal Entry directly from a bank transaction and auto-reconciles it.
    /// Per ERPNext: create_journal_entry_bts() in bank_reconciliation_tool.py.
    /// Used for booking bank charges, interest income, tax payments, contra entries, etc.
    /// Deposit: Debit Bank GL account, Credit Second account.
    /// Withdrawal: Debit Second account, Credit Bank GL account.
    /// </summary>
    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<JournalEntryCreatedResultDto> CreateJournalEntryFromTransactionAsync(CreateJEFromTransactionDto input)
    {
        var tx = await _repository.GetAsync(input.BankTransactionId);
        if (tx.IsReconciled)
        {
            throw new Volo.Abp.BusinessException("MyERP:02048")
                .WithData("transactionId", tx.Id);
        }

        var sourceBankAccount = await _bankAccountRepository.GetAsync(tx.BankAccountId);
        if (input.CompanyId != Guid.Empty
            && sourceBankAccount.CompanyId != Guid.Empty
            && sourceBankAccount.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("bankAccountCompany", sourceBankAccount.CompanyId)
                .WithData("documentCompany", input.CompanyId);
        }

        var bankGlAccountId = sourceBankAccount.AccountId;

        var isDeposit = tx.Deposit > 0 || tx.Amount > 0;
        var amount = tx.Deposit > 0 ? tx.Deposit : (tx.Withdrawal > 0 ? tx.Withdrawal : Math.Abs(tx.Amount));

        if (amount <= 0)
        {
            throw new Volo.Abp.BusinessException("MyERP:02001")
                .WithData("reason", "Amount must be greater than zero.");
        }

        // Validate bank account, second account, and cost center against company & leaf-node invariants
        await ValidateAccountForCompanyAsync(input.CompanyId, bankGlAccountId);
        await ValidateAccountForCompanyAsync(input.CompanyId, input.SecondAccountId);
        await ValidateCostCenterForCompanyAsync(input.CompanyId, input.CostCenterId);

        // Validate party if second account is Receivable or Payable
        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var secondAccount = await accountRepo.FindAsync(input.SecondAccountId);
        if (secondAccount != null && (secondAccount.AccountSubType == AccountSubType.AccountsReceivable || secondAccount.AccountSubType == AccountSubType.AccountsPayable))
        {
            if (string.IsNullOrWhiteSpace(input.PartyType) || !input.PartyId.HasValue)
            {
                throw new Volo.Abp.UserFriendlyException($"Party Type and Party are required for Receivable / Payable account {secondAccount.AccountName}");
            }
        }

        // Resolve active Fiscal Year (never fall back to CompanyId as FiscalYearId FK)
        var txDate = tx.TransactionDate.Date;
        var fyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<FiscalYear, Guid>>();
        var fyQuery = await fyRepo.GetQueryableAsync();
        var fy = fyQuery
            .Where(f => f.CompanyId == input.CompanyId)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= txDate && f.EndDate.Date >= txDate);
        if (fy == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"No active Fiscal Year found for transaction date {tx.TransactionDate:yyyy-MM-dd}.");
        }

        if (fy.IsClosed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("fiscalYear", fy.Name);
        }

        var postingOrchestrator = LazyServiceProvider.LazyGetService<DocumentPostingOrchestrator>();
        if (postingOrchestrator != null)
        {
            await postingOrchestrator.ValidatePostingPeriodAsync(input.CompanyId, tx.TransactionDate, "JournalEntry");
        }

        var fiscalYearId = fy.Id;

        // Generate Journal Entry Number
        string entryNumber;
        try
        {
            var numberGenerator = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.IDocumentNumberGenerator>();
            entryNumber = await numberGenerator.GenerateAsync("JournalEntry", input.CompanyId, tx.TransactionDate);
        }
        catch (BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
        {
            try
            {
                var numberGenerator = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.IDocumentNumberGenerator>();
                entryNumber = await numberGenerator.GenerateAsync("JE", input.CompanyId, tx.TransactionDate);
            }
            catch (BusinessException innerEx) when (innerEx.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
            {
                entryNumber = $"JE-{tx.TransactionDate:yyyyMMdd}-{GuidGenerator.Create().ToShortCode()}";
            }
        }

        var je = new JournalEntry(GuidGenerator.Create(), input.CompanyId, fiscalYearId, tx.TransactionDate, CurrentTenant.Id)
        {
            EntryNumber = entryNumber,
            VoucherType = input.VoucherType,
            ReferenceType = "BankTransaction",
            ReferenceId = tx.Id,
            ReferenceNumber = tx.ReferenceNumber,
            Narration = input.Narration ?? tx.Description,
        };

        // Bank GL account line: Debit on deposit, Credit on withdrawal
        je.AddFullLine(
            accountId: bankGlAccountId,
            amount: amount,
            isDebit: isDeposit,
            description: tx.Description,
            costCenterId: input.CostCenterId);

        // Second account line: Credit on deposit, Debit on withdrawal
        je.AddFullLine(
            accountId: input.SecondAccountId,
            amount: amount,
            isDebit: !isDeposit,
            description: input.Narration ?? tx.Description,
            partyId: input.PartyId,
            partyType: input.PartyType,
            costCenterId: input.CostCenterId);

        // Submit + Post atomically (bank reconciliation creates posted entries)
        je.Post();
        je.SetClearanceDate(tx.TransactionDate);
        await _journalEntryRepository.InsertAsync(je);

        // Keep Payment Ledger synced when bank reconciliation posts a JE directly to an AR/AP account
        if (secondAccount != null
            && (secondAccount.AccountSubType == AccountSubType.AccountsReceivable
                || secondAccount.AccountSubType == AccountSubType.AccountsPayable)
            && !string.IsNullOrWhiteSpace(input.PartyType)
            && input.PartyId.HasValue)
        {
            var pleService = LazyServiceProvider.LazyGetService<PaymentLedgerService>();
            if (pleService != null)
            {
                var pleAmount = !isDeposit ? amount : -amount;
                await pleService.CreateEntryAsync(
                    input.CompanyId,
                    tx.TransactionDate,
                    input.SecondAccountId,
                    input.PartyType,
                    input.PartyId.Value,
                    "JournalEntry",
                    je.Id,
                    "JournalEntry",
                    je.Id,
                    pleAmount,
                    pleAmount,
                    tx.CurrencyCode ?? "MYR",
                    null,
                    CurrentTenant.Id);
            }
        }

        // Auto-reconcile: link bank transaction to the newly created JE
        tx.ReconcileWithJournalEntry(je.Id, je.EntryNumber);
        await _repository.UpdateAsync(tx);

        // Audit log
        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "JournalEntry", je.Id, "Posted",
            input.CompanyId, entryNumber, "Draft", "Posted",
            CurrentUser.Id, details: $"Created from bank transaction: {tx.Description}",
            tenantId: CurrentTenant.Id));

        return new JournalEntryCreatedResultDto
        {
            JournalEntryId = je.Id,
            EntryNumber = entryNumber,
            Amount = amount,
            VoucherType = input.VoucherType.ToString(),
            BankTransactionId = tx.Id,
            IsReconciled = true,
        };
    }

    /// <summary>
    /// Bank Reconciliation Statement: GL balance - uncleared items = expected bank balance.
    /// Per ERPNext Bank Reconciliation Statement report logic.
    /// </summary>
    public async Task<BankReconciliationStatementDto> GetReconciliationStatementAsync(
        GetBankReconciliationStatementInput input)
    {
        ValidateBankReconciliationReportFilters(input);

        // Step 1: Get and validate bank/cash GL account and currencies (ERPNext PR #71534)
        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var account = await accountRepo.FindAsync(input.BankAccountId);
        ValidateBankOrCashAccountFilter(account, input.CompanyId, input.BankAccountId);
        var accountName = account!.AccountName ?? "Bank Account";

        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var company = await companyRepo.FindAsync(input.CompanyId);
        var companyCurrency = company?.CurrencyCode ?? "MYR";
        var bankCurrency = account?.Currency ?? companyCurrency;

        // Step 2: Calculate GL balance for the bank account as of report date
        // Sum all posted JE lines hitting this account up to report date
        var jeLineRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntryLine, Guid>>();
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();

        var postedJeIds = (await jeRepo.GetQueryableAsync())
            .Where(je => je.CompanyId == input.CompanyId
                && je.Status == Core.DocumentStatus.Posted
                && je.PostingDate <= input.ReportDate)
            .Select(je => je.Id)
            .ToList();

        var lines = (await jeLineRepo.GetQueryableAsync())
            .Where(l => postedJeIds.Contains(l.JournalEntryId)
                && l.AccountId == input.BankAccountId)
            .ToList()
            .Where(l => MatchesFinanceBook(l.FinanceBook, input.FinanceBook))
            .ToList();

        var totalDebit = lines.Where(l => l.IsDebit)
            .Sum(l => GetAmountInBankCurrency(bankCurrency, companyCurrency, l.AmountInAccountCurrency != 0 ? l.AmountInAccountCurrency : l.Amount, l.Amount));
        var totalCredit = lines.Where(l => !l.IsDebit)
            .Sum(l => GetAmountInBankCurrency(bankCurrency, companyCurrency, l.AmountInAccountCurrency != 0 ? l.AmountInAccountCurrency : l.Amount, l.Amount));
        var glBalance = totalDebit - totalCredit;

        // Step 3: Find uncleared entries (posted payments/journals that hit GL but have no
        // ClearanceDate yet or ClearanceDate > ReportDate).
        // Per ERPNext: outstanding = entries without clearance_date or cleared after report date.
        var peQuery = await _paymentEntryRepository.WithDetailsAsync(p => p.Taxes);
        var unclearedPEs = peQuery
            .Where(pe => pe.CompanyId == input.CompanyId
                && pe.Status == Core.DocumentStatus.Posted
                && pe.PostingDate <= input.ReportDate
                && (pe.ClearanceDate == null || pe.ClearanceDate > input.ReportDate)
                && (pe.PaidFromAccountId == input.BankAccountId || pe.PaidToAccountId == input.BankAccountId))
            .ToList();

        var unclearedEntries = new List<BankStatementEntryDto>();
        decimal outstandingDeposits = 0;
        decimal outstandingPayments = 0;

        foreach (var pe in unclearedPEs)
        {
            // Determine direction: money INTO bank (deposit) or OUT of bank (payment)
            // Per ERPNext PR #57740: match bank-side amount (ReceivedAmountAfterTax on deposit, PaidAmountAfterTax on withdrawal)
            // Per ERPNext PR #60024: pick base amount only when bank is in company currency, otherwise paid amount.
            var isDeposit = pe.PaidToAccountId == input.BankAccountId;
            var bankSideAmount = pe.GetBankSideAmount(isDeposit);
            var baseSideAmount = isDeposit ? pe.BaseReceivedAmountAfterTax : pe.BasePaidAmountAfterTax;
            var amount = GetAmountInBankCurrency(bankCurrency, companyCurrency, bankSideAmount, baseSideAmount);

            if (isDeposit)
                outstandingDeposits += amount;
            else
                outstandingPayments += amount;

            unclearedEntries.Add(new BankStatementEntryDto
            {
                PostingDate = pe.PostingDate,
                DocumentType = "Payment Entry",
                DocumentNumber = pe.PaymentNumber ?? pe.Id.ToShortCode(),
                DocumentId = pe.Id,
                Debit = isDeposit ? amount : 0,
                Credit = isDeposit ? 0 : amount,
                ReferenceNumber = pe.ReferenceNumber,
                ClearanceDate = pe.ClearanceDate,
                PartyName = null,
                AccountCurrency = bankCurrency
            });
        }

        // Uncleared Journal Entries touching this account.
        // Per ERPNext bank_clearance.py / bank_reconciliation_statement.py: opening entries excluded, lines aggregated per JE.
        // Includes any non-opening JE touching this account whose ClearanceDate is null or > ReportDate.
        var unclearedJEs = (await jeRepo.GetQueryableAsync())
            .Where(je => je.CompanyId == input.CompanyId
                && je.Status == Core.DocumentStatus.Posted
                && !je.IsOpening
                && (je.ClearanceDate == null || je.ClearanceDate > input.ReportDate)
                && je.PostingDate <= input.ReportDate)
            .ToList();

        if (unclearedJEs.Count > 0)
        {
            var unclearedJeIds = unclearedJEs.Select(je => je.Id).ToHashSet();
            var jeLinesOnAccount = (await jeLineRepo.GetQueryableAsync())
                .Where(l => l.AccountId == input.BankAccountId
                    && unclearedJeIds.Contains(l.JournalEntryId))
                .ToList()
                .Where(l => MatchesFinanceBook(l.FinanceBook, input.FinanceBook))
                .ToList();

            foreach (var group in jeLinesOnAccount.GroupBy(l => l.JournalEntryId))
            {
                var je = unclearedJEs.First(j => j.Id == group.Key);
                var debit = group.Where(l => l.IsDebit)
                    .Sum(l => GetAmountInBankCurrency(bankCurrency, companyCurrency, l.AmountInAccountCurrency != 0 ? l.AmountInAccountCurrency : l.Amount, l.Amount));
                var credit = group.Where(l => !l.IsDebit)
                    .Sum(l => GetAmountInBankCurrency(bankCurrency, companyCurrency, l.AmountInAccountCurrency != 0 ? l.AmountInAccountCurrency : l.Amount, l.Amount));

                if (debit == 0 && credit == 0) continue;

                outstandingDeposits += debit;
                outstandingPayments += credit;

                unclearedEntries.Add(new BankStatementEntryDto
                {
                    PostingDate = je.PostingDate,
                    DocumentType = "Journal Entry",
                    DocumentNumber = je.EntryNumber ?? je.Id.ToShortCode(),
                    DocumentId = je.Id,
                    Debit = debit,
                    Credit = credit,
                    ReferenceNumber = je.ReferenceNumber,
                    ClearanceDate = je.ClearanceDate,
                    PartyName = null,
                    AccountCurrency = bankCurrency
                });
            }
        }

        // Step 4: Amounts not reflected in system (Cheques and Deposits incorrectly cleared)
        // Per ERPNext get_amounts_not_reflected_in_system:
        // Entries posted AFTER ReportDate but cleared ON OR BEFORE ReportDate.
        var incorrectlyClearedEntries = await CollectIncorrectlyClearedEntriesAsync(
            input,
            bankCurrency,
            companyCurrency,
            peQuery.ToList(),
            jeRepo,
            jeLineRepo);
        var amountsNotReflectedInSystem = incorrectlyClearedEntries.Sum(e => e.Debit - e.Credit);

        return new BankReconciliationStatementDto
        {
            GlBalance = glBalance,
            OutstandingDeposits = outstandingDeposits,
            OutstandingPayments = outstandingPayments,
            AmountsNotReflectedInSystem = amountsNotReflectedInSystem,
            UnclearedEntries = unclearedEntries.OrderBy(e => e.PostingDate).ToList(),
            IncorrectlyClearedEntries = incorrectlyClearedEntries,
            CurrencyCode = bankCurrency,
            ReportDate = input.ReportDate,
            BankAccountName = accountName
        };
    }

    /// <summary>
    /// Cheques and Deposits Incorrectly Cleared report:
    /// Returns posted Payment Entries and non-opening Journal Entries touching the bank account
    /// where PostingDate &gt; ReportDate and ClearanceDate &lt;= ReportDate.
    /// Per ERPNext accounts/report/cheques_and_deposits_incorrectly_cleared (PR #71534 validates account filter).
    /// </summary>
    public async Task<List<BankStatementEntryDto>> GetIncorrectlyClearedEntriesAsync(
        GetBankReconciliationStatementInput input)
    {
        ValidateBankReconciliationReportFilters(input);

        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var account = await accountRepo.FindAsync(input.BankAccountId);
        ValidateBankOrCashAccountFilter(account, input.CompanyId, input.BankAccountId);

        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var company = await companyRepo.FindAsync(input.CompanyId);
        var companyCurrency = company?.CurrencyCode ?? "MYR";
        var bankCurrency = account!.Currency ?? companyCurrency;

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jeLineRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntryLine, Guid>>();
        var peQuery = await _paymentEntryRepository.WithDetailsAsync(p => p.Taxes);

        return await CollectIncorrectlyClearedEntriesAsync(
            input,
            bankCurrency,
            companyCurrency,
            peQuery.ToList(),
            jeRepo,
            jeLineRepo);
    }

    /// <summary>
    /// Validates mandatory server-side report filters for Bank Reconciliation Statement (PR #69784)
    /// and Cheques &amp; Deposits Incorrectly Cleared (PR #69786): Company, Bank/Cash Account, and Report Date.
    /// </summary>
    public static void ValidateBankReconciliationReportFilters(GetBankReconciliationStatementInput input)
    {
        if (input == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Report filters are required.");
        }

        if (input.CompanyId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "companyId")
                .WithData("detail", "Company is required.");
        }

        if (input.BankAccountId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "bankAccountId")
                .WithData("detail", "Bank Account is required.");
        }

        if (input.ReportDate == default)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "reportDate")
                .WithData("detail", "Report Date is required.");
        }
    }

    /// <summary>
    /// Validates that the account filter for Bank Reconciliation Statement and Cheques &amp; Deposits Incorrectly
    /// Cleared is an enabled, non-group Bank or Cash ledger belonging to the selected Company
    /// per ERPNext PR #71534 (<c>bank_reconciliation_statement.validate_account</c>).
    /// </summary>
    public static void ValidateBankOrCashAccountFilter(Account? account, Guid companyId, Guid accountId)
    {
        var isBankOrCash = account != null
            && (account.AccountSubType == AccountSubType.BankAccount || account.AccountSubType == AccountSubType.CashAccount);

        if (account == null
            || !isBankOrCash
            || account.IsGroup
            || !account.IsActive
            || (companyId != Guid.Empty && account.CompanyId != companyId))
        {
            var label = account?.AccountName ?? accountId.ToString();
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("accountId", accountId)
                .WithData("companyId", companyId)
                .WithData("detail", $"{label} must be an enabled Bank or Cash account of the selected Company that is not a group.");
        }
    }

    private async Task<List<BankStatementEntryDto>> CollectIncorrectlyClearedEntriesAsync(
        GetBankReconciliationStatementInput input,
        string bankCurrency,
        string companyCurrency,
        List<PaymentEntry> allPaymentEntries,
        IRepository<JournalEntry, Guid> jeRepo,
        IRepository<JournalEntryLine, Guid> jeLineRepo)
    {
        var entries = new List<BankStatementEntryDto>();

        var notReflectedPEs = allPaymentEntries
            .Where(pe => pe.CompanyId == input.CompanyId
                && pe.Status == Core.DocumentStatus.Posted
                && pe.PostingDate > input.ReportDate
                && pe.ClearanceDate != null
                && pe.ClearanceDate <= input.ReportDate
                && (pe.PaidFromAccountId == input.BankAccountId || pe.PaidToAccountId == input.BankAccountId))
            .ToList();

        foreach (var pe in notReflectedPEs)
        {
            var isDeposit = pe.PaidToAccountId == input.BankAccountId;
            var bankSideAmount = pe.GetBankSideAmount(isDeposit);
            var baseSideAmount = isDeposit ? pe.BaseReceivedAmountAfterTax : pe.BasePaidAmountAfterTax;
            var amount = GetAmountInBankCurrency(bankCurrency, companyCurrency, bankSideAmount, baseSideAmount);

            entries.Add(new BankStatementEntryDto
            {
                PostingDate = pe.PostingDate,
                DocumentType = "Payment Entry",
                DocumentNumber = pe.PaymentNumber ?? pe.Id.ToShortCode(),
                DocumentId = pe.Id,
                Debit = isDeposit ? amount : 0m,
                Credit = isDeposit ? 0m : amount,
                ReferenceNumber = pe.ReferenceNumber,
                ClearanceDate = pe.ClearanceDate,
                PartyName = null,
                AccountCurrency = bankCurrency
            });
        }

        var notReflectedJEs = (await jeRepo.GetQueryableAsync())
            .Where(je => je.CompanyId == input.CompanyId
                && je.Status == Core.DocumentStatus.Posted
                && !je.IsOpening
                && je.PostingDate > input.ReportDate
                && je.ClearanceDate != null
                && je.ClearanceDate <= input.ReportDate)
            .ToList();

        if (notReflectedJEs.Count > 0)
        {
            var notReflectedJeIds = notReflectedJEs.Select(je => je.Id).ToHashSet();
            var notReflectedLines = (await jeLineRepo.GetQueryableAsync())
                .Where(l => l.AccountId == input.BankAccountId
                    && notReflectedJeIds.Contains(l.JournalEntryId))
                .ToList()
                .Where(l => MatchesFinanceBook(l.FinanceBook, input.FinanceBook))
                .ToList();

            foreach (var group in notReflectedLines.GroupBy(l => l.JournalEntryId))
            {
                var je = notReflectedJEs.First(j => j.Id == group.Key);
                var debit = group.Where(l => l.IsDebit)
                    .Sum(l => GetAmountInBankCurrency(bankCurrency, companyCurrency, l.AmountInAccountCurrency != 0 ? l.AmountInAccountCurrency : l.Amount, l.Amount));
                var credit = group.Where(l => !l.IsDebit)
                    .Sum(l => GetAmountInBankCurrency(bankCurrency, companyCurrency, l.AmountInAccountCurrency != 0 ? l.AmountInAccountCurrency : l.Amount, l.Amount));

                if (debit == 0m && credit == 0m) continue;

                entries.Add(new BankStatementEntryDto
                {
                    PostingDate = je.PostingDate,
                    DocumentType = "Journal Entry",
                    DocumentNumber = je.EntryNumber ?? je.Id.ToShortCode(),
                    DocumentId = je.Id,
                    Debit = debit,
                    Credit = credit,
                    ReferenceNumber = je.ReferenceNumber,
                    ClearanceDate = je.ClearanceDate,
                    PartyName = null,
                    AccountCurrency = bankCurrency
                });
            }
        }

        return entries.OrderBy(e => e.PostingDate).ThenBy(e => e.ClearanceDate).ToList();
    }

    /// <summary>
    /// Matches ledger entries without a finance book, plus entries matching the selected finance book,
    /// mirroring General Ledger behavior per ERPNext PR #70058 (<c>get_finance_book_condition</c>).
    /// </summary>
    public static bool MatchesFinanceBook(string? lineFinanceBook, string? requestedFinanceBook)
    {
        if (string.IsNullOrWhiteSpace(lineFinanceBook))
            return true;

        if (string.IsNullOrWhiteSpace(requestedFinanceBook))
            return false;

        return string.Equals(
            lineFinanceBook.Trim(),
            requestedFinanceBook.Trim(),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Matches ledger amount for banks in a third currency per ERPNext PR #60024 / commit 48062658ed:
    /// "The bank ledger holds the base amount only when the bank is in company currency, otherwise the paid amount."
    /// </summary>
    public static decimal GetAmountInBankCurrency(string bankCurrency, string companyCurrency, decimal amount, decimal baseAmount)
    {
        return string.Equals(bankCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase)
            ? baseAmount
            : amount;
    }

    /// <summary>
    /// Returns the GL balance of the bank account up to the specified date, cleared or uncleared.
    /// Maps to ERPNext accounts/doctype/bank_reconciliation_tool get_account_opening_balance.
    /// Per ERPNext PR #60523 / commit 1fc15db869.
    /// </summary>
    public async Task<decimal> GetAccountOpeningBalanceAsync(Guid bankAccountId, DateTime tillDate)
    {
        var bankAccountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BankAccount, Guid>>();
        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var jeLineRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntryLine, Guid>>();
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();

        var bankAccount = await bankAccountRepo.FindAsync(bankAccountId);
        var glAccountId = bankAccount?.AccountId ?? bankAccountId;

        var account = await accountRepo.FindAsync(glAccountId);
        var companyId = bankAccount?.CompanyId ?? account?.CompanyId ?? Guid.Empty;
        var company = companyId != Guid.Empty ? await companyRepo.FindAsync(companyId) : null;
        var companyCurrency = company?.CurrencyCode ?? "MYR";
        var bankCurrency = account?.Currency ?? companyCurrency;

        var postedJeIds = (await jeRepo.GetQueryableAsync())
            .Where(je => (companyId == Guid.Empty || je.CompanyId == companyId)
                && je.Status == Core.DocumentStatus.Posted
                && je.PostingDate <= tillDate)
            .Select(je => je.Id)
            .ToList();

        var lines = (await jeLineRepo.GetQueryableAsync())
            .Where(l => postedJeIds.Contains(l.JournalEntryId)
                && l.AccountId == glAccountId
                && (l.FinanceBook == null || l.FinanceBook == ""))
            .ToList();

        var totalDebit = lines.Where(l => l.IsDebit)
            .Sum(l => GetAmountInBankCurrency(bankCurrency, companyCurrency, l.AmountInAccountCurrency != 0 ? l.AmountInAccountCurrency : l.Amount, l.Amount));
        var totalCredit = lines.Where(l => !l.IsDebit)
            .Sum(l => GetAmountInBankCurrency(bankCurrency, companyCurrency, l.AmountInAccountCurrency != 0 ? l.AmountInAccountCurrency : l.Amount, l.Amount));

        return totalDebit - totalCredit;
    }


    /// <summary>
    /// Regular Payment Entry number series when configured; otherwise a timestamp number with a random
    /// suffix. The bare per-second timestamp violated the unique (tenant, company, number) index when
    /// two transfers were reconciled within the same second.
    /// </summary>
    private async Task<string> GenerateInternalTransferNumberAsync(Guid companyId)
    {
        try
        {
            return await LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.IDocumentNumberGenerator>()
                .GenerateAsync("PaymentEntry", companyId);
        }
        catch (Volo.Abp.BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
        {
            return $"PE-IT-{MalaysiaTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
        }
    }

    private async Task ValidateAccountForCompanyAsync(Guid companyId, Guid accountId)
    {
        if (accountId == Guid.Empty || LazyServiceProvider == null)
            return;

        var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Account, Guid>>();
        if (accountRepo == null)
            return;

        var account = await accountRepo.FindAsync(accountId)
            ?? (await accountRepo.GetQueryableAsync())?.FirstOrDefault(a => a.Id == accountId);
        if (account == null)
            return;

        if (companyId != Guid.Empty && account.CompanyId != Guid.Empty && account.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("accountCompany", account.CompanyId)
                .WithData("documentCompany", companyId);
        }

        if (account.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                .WithData("accountCode", account.AccountCode)
                .WithData("accountName", account.AccountName);
        }
    }

    private async Task ValidateCostCenterForCompanyAsync(Guid companyId, Guid? costCenterId)
    {
        if (!costCenterId.HasValue || costCenterId.Value == Guid.Empty || LazyServiceProvider == null)
            return;

        var ccRepo = LazyServiceProvider.LazyGetService<IRepository<CostCenter, Guid>>();
        if (ccRepo == null)
            return;

        var cc = await ccRepo.FindAsync(costCenterId.Value)
            ?? (await ccRepo.GetQueryableAsync())?.FirstOrDefault(c => c.Id == costCenterId.Value);
        if (cc == null)
            return;

        if (companyId != Guid.Empty && cc.CompanyId != Guid.Empty && cc.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("costCenterCompany", cc.CompanyId)
                .WithData("documentCompany", companyId);
        }

        if (cc.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
        }
    }
}
