using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.JournalEntries.Default)]
public class JournalEntryAppService : ApplicationService, IJournalEntryAppService
{
    private readonly IRepository<JournalEntry, Guid> _repository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<AccountingPeriod, Guid> _periodRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;

    public JournalEntryAppService(
        IRepository<JournalEntry, Guid> repository,
        IDocumentNumberGenerator numberGenerator,
        IRepository<Company, Guid> companyRepository,
        IRepository<AccountingPeriod, Guid> periodRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository)
    {
        _repository = repository;
        _numberGenerator = numberGenerator;
        _companyRepository = companyRepository;
        _periodRepository = periodRepository;
        _fiscalYearRepository = fiscalYearRepository;
    }

    public async Task<JournalEntryDto> GetAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        var dto = ObjectMapper.Map<JournalEntry, JournalEntryDto>(entry);

        // Resolve account names
        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var accountIds = dto.Lines.Select(l => l.AccountId).Distinct().ToList();
        var accountQuery = await accountRepo.GetQueryableAsync();
        var accounts = accountQuery.Where(a => accountIds.Contains(a.Id))
            .Select(a => new { a.Id, a.AccountCode, a.AccountName, a.Currency }).ToList()
            .ToDictionary(a => a.Id);
        var companyCurrency = (await _companyRepository.GetAsync(entry.CompanyId)).CurrencyCode;

        foreach (var line in dto.Lines)
        {
            if (accounts.TryGetValue(line.AccountId, out var acct))
            {
                line.AccountCode = acct.AccountCode;
                line.AccountName = acct.AccountName;
                // Lines on a company currency account carry no currency of their own.
                line.AccountCurrency ??= string.IsNullOrWhiteSpace(acct.Currency) ? companyCurrency : acct.Currency;
            }
        }

        if (entry.ReversalOfId.HasValue)
        {
            var source = await _repository.FindAsync(entry.ReversalOfId.Value);
            dto.ReversalOfEntryNumber = source?.EntryNumber;
        }
        var jeQuery = await _repository.GetQueryableAsync();
        dto.HasActiveReversal = jeQuery.Any(j => j.ReversalOfId == entry.Id && j.Status != Core.DocumentStatus.Cancelled);

        return dto;
    }

    public async Task<PagedResultDto<JournalEntryDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid)
                .WithData("detail", "From Date cannot be greater than To Date.");
        }

        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter;
            query = query.Where(x => x.EntryNumber != null && x.EntryNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<Core.DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            query = query.Where(x => x.PostingDate >= fromDate);
        }

        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            query = query.Where(x => x.PostingDate < toDateExclusive);
        }

        var totalCount = query.Count();
        var sorted = SortingHelper.ApplySorting(query, input.Sorting,
            q => q.OrderByDescending(x => x.PostingDate),
            ("entryNumber", x => (object)(x.EntryNumber ?? string.Empty)),
            ("postingDate", x => x.PostingDate),
            ("status", x => x.Status));
        var entries = sorted
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        return new PagedResultDto<JournalEntryDto>(
            totalCount,
            entries.Select(x => ObjectMapper.Map<JournalEntry, JournalEntryDto>(x)).ToList());
    }

    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<JournalEntryDto> CreateAsync(CreateJournalEntryDto input)
    {
        var entryNumber = await _numberGenerator.GenerateAsync("JournalEntry", input.CompanyId);

        var entry = new JournalEntry(
            GuidGenerator.Create(),
            input.CompanyId,
            input.FiscalYearId,
            input.PostingDate,
            CurrentTenant.Id);

        entry.EntryNumber = entryNumber;
        entry.VoucherType = input.VoucherType;
        entry.ReferenceType = input.ReferenceType;
        entry.ReferenceId = input.ReferenceId;
        entry.ReferenceNumber = input.ReferenceNumber;
        entry.Narration = input.Narration;

        await AddLinesAsync(entry, input);

        var accountIds = input.Lines.Select(l => l.AccountId).ToArray();
        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync("JournalEntry", input.CompanyId, accountIds: accountIds);

        // Validate double-entry balance before saving
        entry.Validate();

        await _repository.InsertAsync(entry, autoSave: true);
        return ObjectMapper.Map<JournalEntry, JournalEntryDto>(entry);
    }

    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<JournalEntryDto> UpdateAsync(Guid id, CreateJournalEntryDto input)
    {
        var entry = await _repository.GetAsync(id, includeDetails: true);
        if (entry.Status != Core.DocumentStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "JournalEntry")
                .WithData("status", entry.Status.ToString());
        }

        if (input.CompanyId != Guid.Empty && input.CompanyId != entry.CompanyId)
        {
            entry.SetCompany(input.CompanyId);
        }

        entry.PostingDate = input.PostingDate;
        entry.VoucherType = input.VoucherType;
        entry.ReferenceType = input.ReferenceType;
        entry.ReferenceId = input.ReferenceId;
        entry.ReferenceNumber = input.ReferenceNumber;
        entry.Narration = input.Narration;

        entry.ClearLines();
        await AddLinesAsync(entry, input);

        // Validate account heads belong to company on save (ERPNext PR #59655 / commit a7ee553218)
        var accountIds = input.Lines.Select(l => l.AccountId).ToArray();
        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync("JournalEntry", entry.CompanyId, accountIds: accountIds);

        // Validate double-entry balance before saving
        entry.Validate();

        await _repository.UpdateAsync(entry, autoSave: true);
        return ObjectMapper.Map<JournalEntry, JournalEntryDto>(entry);
    }

    /// <summary>
    /// Builds the entry's lines from the input. Port of ERPNext JournalEntry.validate_multi_currency(),
    /// set_exchange_rate() and set_amounts_in_company_currency():
    /// - a row's currency is its account's currency (company currency when the account has none);
    /// - a company currency row has rate 1 and one amount;
    /// - a foreign currency row needs the Multi Currency flag, takes the posting date rate when
    ///   none (or 1) is given, and its company amount is account amount x rate;
    /// - a row with no amount is rejected.
    /// A foreign row sent with only the company amount (clients that predate the account-currency
    /// fields) keeps that amount and gets its account amount from the rate.
    /// </summary>
    private async Task AddLinesAsync(JournalEntry entry, CreateJournalEntryDto input)
    {
        var company = await _companyRepository.GetAsync(entry.CompanyId);
        var companyCurrency = string.IsNullOrWhiteSpace(company.CurrencyCode) ? "MYR" : company.CurrencyCode;

        var accountIds = input.Lines.Select(l => l.AccountId).Distinct().ToList();
        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var accountInfos = (await accountRepo.GetQueryableAsync())
            .Where(a => accountIds.Contains(a.Id))
            .Select(a => new { a.Id, a.Currency, a.IsGroup, a.AccountName, a.AccountCode })
            .ToList();
        var groupAccount = accountInfos.FirstOrDefault(a => a.IsGroup);
        if (groupAccount != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                .WithData("accountCode", groupAccount.AccountCode)
                .WithData("accountName", groupAccount.AccountName);
        }
        var accountCurrencies = accountInfos.ToDictionary(a => a.Id, a => a.Currency);
        await ValidateLineCostCentersAsync(entry.CompanyId, input.Lines);

        var partyValidation = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>();
        var hasForeignCurrencyRow = false;
        var rowIdx = 0;
        foreach (var line in input.Lines)
        {
            rowIdx++;
            if (!string.IsNullOrWhiteSpace(line.PartyType))
            {
                await partyValidation.ValidatePartyTypeExistsAsync(line.PartyType.Trim(), $"Row {rowIdx}: ");
            }

            accountCurrencies.TryGetValue(line.AccountId, out var accountCurrency);
            if (string.IsNullOrWhiteSpace(accountCurrency)) accountCurrency = companyCurrency;

            if (string.Equals(accountCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
            {
                var amount = line.Amount > 0 ? line.Amount : line.AmountInAccountCurrency ?? 0m;
                if (amount <= 0)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.JournalLineAmountRequired).WithData("row", rowIdx);
                }

                entry.AddLine(
                    line.AccountId, amount, line.IsDebit, line.Description,
                    line.PartyId, line.PartyType, line.CostCenterId, line.ProjectId);
                continue;
            }

            hasForeignCurrencyRow = true;

            var isExchangeGainOrLossMultiCurrency =
                entry.VoucherType == JournalEntryVoucherType.ExchangeGainOrLoss && input.IsMultiCurrency;

            // Per ERPNext _set_row_exchange_rate: a missing rate, or 1, on a foreign currency row
            // means "not set" — take the rate for the posting date.
            var exchangeRate = line.ExchangeRate ?? 0m;
            if (exchangeRate <= 0 || exchangeRate == 1m)
            {
                var exchangeService = LazyServiceProvider.LazyGetRequiredService<CurrencyExchangeService>();
                exchangeRate = await exchangeService.GetExchangeRateAsync(accountCurrency, companyCurrency, entry.PostingDate);
            }
            if (exchangeRate <= 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.JournalLineExchangeRateMandatory).WithData("row", rowIdx);
            }

            decimal amountInAccountCurrency;
            decimal amountInCompanyCurrency;
            if (isExchangeGainOrLossMultiCurrency)
            {
                // Per ERPNext PR #65261 (commit eb610ea5a9): Exchange Gain Or Loss journals adjust
                // company-currency and account-currency amounts independently (e.g. zero foreign balance revaluation).
                amountInAccountCurrency = Math.Round(line.AmountInAccountCurrency ?? 0m, 2);
                amountInCompanyCurrency = line.Amount > 0m
                    ? Math.Round(line.Amount, 2)
                    : (amountInAccountCurrency > 0m ? Math.Round(amountInAccountCurrency * exchangeRate, 2) : 0m);

                if (amountInCompanyCurrency < 0m || amountInAccountCurrency < 0m ||
                    (amountInCompanyCurrency <= 0m && amountInAccountCurrency <= 0m))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.JournalLineAmountRequired).WithData("row", rowIdx);
                }
            }
            else if (line.AmountInAccountCurrency is > 0)
            {
                amountInAccountCurrency = Math.Round(line.AmountInAccountCurrency.Value, 2);
                amountInCompanyCurrency = Math.Round(amountInAccountCurrency * exchangeRate, 2);
            }
            else
            {
                amountInCompanyCurrency = line.Amount;
                amountInAccountCurrency = Math.Round(line.Amount / exchangeRate, 2);
            }

            if (!isExchangeGainOrLossMultiCurrency && (amountInCompanyCurrency <= 0 || amountInAccountCurrency <= 0))
            {
                throw new BusinessException(MyERPDomainErrorCodes.JournalLineAmountRequired).WithData("row", rowIdx);
            }

            entry.AddLine(new JournalEntryLine(
                GuidGenerator.Create(), entry.Id, line.AccountId, amountInCompanyCurrency, line.IsDebit,
                accountCurrency, amountInAccountCurrency, exchangeRate, line.Description)
            {
                PartyId = line.PartyId,
                PartyType = line.PartyType,
                CostCenterId = line.CostCenterId,
                ProjectId = line.ProjectId,
            });
        }

        if (hasForeignCurrencyRow && !input.IsMultiCurrency)
        {
            throw new BusinessException(MyERPDomainErrorCodes.JournalMultiCurrencyNotChecked);
        }

        entry.IsMultiCurrency = input.IsMultiCurrency;
    }

    /// <summary>
    /// Account currency, posting date exchange rate and party type for a row's account.
    /// Port of ERPNext get_account_details_and_party_type() with Account permission and company-scope check (PR #69179).
    /// </summary>
    [Authorize(MyERPPermissions.Accounts.Default)]
    public async Task<JournalEntryAccountDetailsDto> GetAccountDetailsAsync(Guid companyId, Guid accountId, DateTime postingDate)
    {
        var company = await _companyRepository.GetAsync(companyId);
        var companyCurrency = string.IsNullOrWhiteSpace(company.CurrencyCode) ? "MYR" : company.CurrencyCode;

        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var account = await accountRepo.GetAsync(accountId);
        if (account.CompanyId != Guid.Empty && account.CompanyId != companyId)
        {
            throw new Volo.Abp.Authorization.AbpAuthorizationException("No permission to access this account for the selected company.");
        }

        var accountCurrency = string.IsNullOrWhiteSpace(account.Currency) ? companyCurrency : account.Currency;

        var exchangeRate = 1m;
        if (!string.Equals(accountCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var exchangeService = LazyServiceProvider.LazyGetRequiredService<CurrencyExchangeService>();
            exchangeRate = await exchangeService.GetExchangeRateAsync(accountCurrency, companyCurrency, postingDate);
        }

        return new JournalEntryAccountDetailsDto
        {
            AccountCurrency = accountCurrency,
            CompanyCurrency = companyCurrency,
            ExchangeRate = exchangeRate,
            PartyType = account.AccountSubType switch
            {
                AccountSubType.AccountsReceivable => "Customer",
                AccountSubType.AccountsPayable => "Supplier",
                _ => null,
            },
        };
    }

    /// <summary>
    /// Copy of a line for a reversal or an amendment: same account, amounts in both currencies,
    /// rate, party and dimensions. Only the direction and the description may differ.
    /// </summary>
    private JournalEntryLine CopyLine(JournalEntry target, JournalEntryLine source, bool isDebit, string? description)
    {
        return new JournalEntryLine(GuidGenerator.Create(), target.Id, source.AccountId, source.Amount, isDebit, description)
        {
            AccountCurrency = source.AccountCurrency,
            AmountInAccountCurrency = source.AmountInAccountCurrency,
            ExchangeRate = source.ExchangeRate,
            PartyId = source.PartyId,
            PartyType = source.PartyType,
            CostCenterId = source.CostCenterId,
            ProjectId = source.ProjectId,
            FinanceBook = source.FinanceBook,
        };
    }

    [Authorize(MyERPPermissions.JournalEntries.Post)]
    public async Task<JournalEntryDto> PostAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        await ValidateBeforePostAsync(entry);

        entry.Post();
        await _repository.UpdateAsync(entry, autoSave: true);
        await SyncPartyPaymentLedgerAndOutstandingAsync(entry, isCancel: false);

        // Audit trail
        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "JournalEntry", entry.Id, "Posted",
            entry.CompanyId, entry.EntryNumber, "Draft", "Posted",
            CurrentUser.Id, tenantId: entry.TenantId));

        return ObjectMapper.Map<JournalEntry, JournalEntryDto>(entry);
    }

    private async Task ValidateBeforePostAsync(JournalEntry entry)
    {
        // Loan journals are booked by the Invoice Discounting itself. A reversal, amendment or hand-made
        // journal pointing at one would move the balances without moving the document's status.
        if (entry.ReferenceType == "InvoiceDiscounting")
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Journal Entries of an Invoice Discounting are posted from the Invoice Discounting. To undo one, cancel it.");
        }

        // ERPNext refuses to submit a document that links to a cancelled one.
        if (entry.ReferenceType == ExchangeRateRevaluationService.ReferenceType && entry.ReferenceId.HasValue)
        {
            var revaluationRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ExchangeRateRevaluation, Guid>>();
            var revaluation = await revaluationRepo.FindAsync(entry.ReferenceId.Value);
            if (revaluation?.Status == ExchangeRateRevaluationStatus.Cancelled)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot post this Journal Entry because its Exchange Rate Revaluation is cancelled.");
            }
        }

        // Validate accounting period is not closed/frozen
        var company = await _companyRepository.GetAsync(entry.CompanyId);
        if (company.AccountsFrozenTillDate.HasValue && entry.PostingDate.Date <= company.AccountsFrozenTillDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountingPeriodClosed)
                .WithData("frozenTill", company.AccountsFrozenTillDate.Value.ToString("yyyy-MM-dd"))
                .WithData("postingDate", entry.PostingDate.ToString("yyyy-MM-dd"));
        }

        // Check fiscal year exists and is open (date-only match so timestamped FY-end postings can't bypass closure)
        var postingDay = entry.PostingDate.Date;
        var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
        var fy = fyQuery
            .Where(f => f.CompanyId == entry.CompanyId)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= postingDay && f.EndDate.Date >= postingDay);
        if (fy != null && fy.IsClosed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", entry.PostingDate.ToString("yyyy-MM-dd"))
                .WithData("fiscalYear", fy.Name);
        }

        // Check closed accounting period (date-only match so timestamped period-end postings can't bypass closure)
        var periodQuery = await _periodRepository.GetQueryableAsync();
        var closedPeriod = periodQuery
            .Where(p => !p.IsDisabled && p.IsClosed && p.CompanyId == entry.CompanyId)
            .ToList()
            .FirstOrDefault(p => p.StartDate.Date <= postingDay && p.EndDate.Date >= postingDay);
        if (closedPeriod != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountingPeriodClosed)
                .WithData("period", closedPeriod.PeriodName)
                .WithData("postingDate", entry.PostingDate.ToString("yyyy-MM-dd"));
        }

        // Budget Level 3 validation: a manually-posted JE can debit an expense account
        // just as directly as an SI/PI/PO can — must be checked the same way (per
        // DocumentPostingOrchestrator.ValidateBudgetOnPostingAsync's own doc comment).
        // Per ERPNext PR #71700 / commit fa34ebea94: skip reversal JEs and net debit - credit
        // per (AccountId, CostCenterId, ProjectId) so refunds/reversals reducing expense pass.
        if (!entry.ReversalOfId.HasValue)
        {
            var budgetItems = entry.Lines
                .Where(l => l.Amount > 0 && l.AccountId != Guid.Empty)
                .GroupBy(l => (l.AccountId, l.CostCenterId, l.ProjectId))
                .Where(g => BudgetValidationService.ShouldValidateBudgetForGlRows(
                    g.Select(l => (l.IsDebit ? l.Amount : 0m, l.IsDebit ? 0m : l.Amount))))
                .Select(g => new BudgetCheckItem(
                    g.Key.AccountId,
                    g.Sum(l => l.IsDebit ? l.Amount : -l.Amount),
                    g.Key.CostCenterId,
                    g.Key.ProjectId))
                .ToList();
            if (budgetItems.Count > 0)
            {
                var postingOrchestrator = LazyServiceProvider.LazyGetRequiredService<DocumentPostingOrchestrator>();
                await postingOrchestrator.ValidateBudgetOnPostingAsync(
                    entry.CompanyId, entry.PostingDate, budgetItems, entry.TenantId);
            }
        }

        // Validate blocked purchase invoice references (PR #57825 / commit cbafa16fbc)
        if (string.Equals(entry.ReferenceType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase) && entry.ReferenceId.HasValue)
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var pi = await piRepo.FindAsync(entry.ReferenceId.Value);
            if (pi != null && pi.IsBlockedOnDate(entry.PostingDate))
            {
                throw new BusinessException(MyERPDomainErrorCodes.InvoiceOnHold)
                    .WithData("invoiceNumber", pi.InvoiceNumber)
                    .WithData("holdUntil", pi.ReleaseDate?.ToString("yyyy-MM-dd") ?? "indefinite");
            }
        }

        // Validate inter-company accounts and amounts (ERPNext PR #47241 / commit 5fe247557e)
        if (entry.VoucherType == JournalEntryVoucherType.InterCompanyJournalEntry && entry.InterCompanyJournalEntryId.HasValue)
        {
            var linkedJe = await _repository.FindAsync(entry.InterCompanyJournalEntryId.Value);
            if (linkedJe != null)
            {
                var entryCompany = await _companyRepository.GetAsync(entry.CompanyId);
                var linkedCompany = await _companyRepository.GetAsync(linkedJe.CompanyId);
                if (string.Equals(entryCompany.CurrencyCode, linkedCompany.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                {
                    var entryCredit = Math.Round(entry.TotalCredit, 2);
                    var entryDebit = Math.Round(entry.TotalDebit, 2);
                    var linkedCredit = Math.Round(linkedJe.TotalCredit, 2);
                    var linkedDebit = Math.Round(linkedJe.TotalDebit, 2);

                    if (entryCredit != linkedDebit || entryDebit != linkedCredit)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", "Total Credit/Debit Amount should be same as linked Journal Entry.");
                    }
                }
            }
        }

        // Per ERPNext PR #60804 (commit 91c731fff2): reject unregistered party types on journal lines
        // Cancellation / reversal bypass: allow reversing historical entries even if party type is now unregistered
        if (!entry.ReversalOfId.HasValue)
        {
            var postPartyValidation = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>();
            int postRowIdx = 1;
            foreach (var line in entry.Lines)
            {
                if (!string.IsNullOrWhiteSpace(line.PartyType))
                {
                    await postPartyValidation.ValidatePartyTypeExistsAsync(line.PartyType.Trim(), $"Row {postRowIdx}: ");
                }
                postRowIdx++;
            }
        }
    }

    [Authorize(MyERPPermissions.JournalEntries.Post)]
    public async Task<JournalEntryDto> CancelAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);

        // Validate posting period is not frozen/closed (reversals can't post to locked periods)
        var company = await _companyRepository.GetAsync(entry.CompanyId);
        var cancelPostingDay = entry.PostingDate.Date;
        if (company.AccountsFrozenTillDate.HasValue && cancelPostingDay <= company.AccountsFrozenTillDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountingPeriodClosed)
                .WithData("frozenTill", company.AccountsFrozenTillDate.Value.ToString("yyyy-MM-dd"))
                .WithData("postingDate", entry.PostingDate.ToString("yyyy-MM-dd"));
        }

        var cancelFyQuery = await _fiscalYearRepository.GetQueryableAsync();
        var cancelFy = cancelFyQuery
            .Where(f => f.CompanyId == entry.CompanyId)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= cancelPostingDay && f.EndDate.Date >= cancelPostingDay);
        if (cancelFy != null && cancelFy.IsClosed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", entry.PostingDate.ToString("yyyy-MM-dd"))
                .WithData("fiscalYear", cancelFy.Name);
        }

        var cancelPeriodQuery = await _periodRepository.GetQueryableAsync();
        var cancelClosedPeriod = cancelPeriodQuery
            .Where(p => !p.IsDisabled && p.IsClosed && p.CompanyId == entry.CompanyId)
            .ToList()
            .FirstOrDefault(p => p.StartDate.Date <= cancelPostingDay && p.EndDate.Date >= cancelPostingDay);
        if (cancelClosedPeriod != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountingPeriodClosed)
                .WithData("period", cancelClosedPeriod.PeriodName)
                .WithData("postingDate", entry.PostingDate.ToString("yyyy-MM-dd"));
        }

        // Check if linked to an active submitted Asset Value Adjustment (PR #51666 / commit 73b038084b)
        if (entry.ReferenceType == "AssetValueAdjustment" && entry.ReferenceId.HasValue)
        {
            var adjRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Assets.Entities.AssetValueAdjustment, Guid>>();
            var adj = await adjRepo.FindAsync(entry.ReferenceId.Value);
            if (adj != null && adj.Status == Core.DocumentStatus.Submitted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot cancel this document as it is linked with the submitted Asset Value Adjustment '{adj.AdjustmentNumber}'. Please cancel the Asset Value Adjustment to continue.");
            }
        }

        // Loan journal of an Invoice Discounting: step its status back (throws when that is not allowed).
        // Only a posted journal can be cancelled, so check that before touching the document.
        if (entry.ReferenceType == "InvoiceDiscounting" && entry.ReferenceId.HasValue
            && entry.Status == Core.DocumentStatus.Posted)
        {
            var discountingRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<InvoiceDiscounting, Guid>>();
            var discounting = await discountingRepo.FindAsync(entry.ReferenceId.Value);
            if (discounting != null)
            {
                discounting.RevertCancelledJournal(entry.Id);
                await discountingRepo.UpdateAsync(discounting);
            }
        }

        var wasPosted = entry.Status == Core.DocumentStatus.Posted;
        entry.Cancel();
        await _repository.UpdateAsync(entry, autoSave: true);

        if (wasPosted)
        {
            await SyncPartyPaymentLedgerAndOutstandingAsync(entry, isCancel: true);
        }

        // Audit trail
        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "JournalEntry", entry.Id, "Cancelled",
            entry.CompanyId, entry.EntryNumber, "Posted", "Cancelled",
            CurrentUser.Id, tenantId: entry.TenantId));

        return ObjectMapper.Map<JournalEntry, JournalEntryDto>(entry);
    }

    /// <summary>
    /// Creates a reversal Journal Entry from a posted JE.
    /// Per ERPNext JE→JE reversal: swaps debit↔credit on all lines, links via ReversalOfId.
    /// </summary>
    [Authorize(MyERPPermissions.JournalEntries.Post)]
    public async Task<JournalEntryDto> CreateReversalAsync(Guid sourceId)
    {
        var source = await _repository.GetAsync(sourceId);
        if (source.Status != Core.DocumentStatus.Posted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "JournalEntry")
                .WithData("status", source.Status.ToString());
        }

        // Per ERPNext PR #58092 / gotcha: cannot reverse a reversal entry (cancel it instead)
        if (source.ReversalOfId.HasValue || source.VoucherType == JournalEntryVoucherType.Reversal)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "JournalEntry")
                .WithData("detail", "Cannot reverse a Journal Entry that is already a reversal. Cancel it instead.");
        }

        // Check if an active reversal already exists for this entry
        var query = await _repository.GetQueryableAsync();
        var existingReversal = query.Any(x => x.ReversalOfId == sourceId && x.Status != Core.DocumentStatus.Cancelled);
        if (existingReversal)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "JournalEntry")
                .WithData("detail", "A reversal Journal Entry already exists for this entry.");
        }

        var number = await _numberGenerator.GenerateAsync("JournalEntry", source.CompanyId);
        var reversal = new JournalEntry(
            GuidGenerator.Create(), source.CompanyId, source.FiscalYearId,
            MalaysiaTime.Now, source.TenantId);

        reversal.EntryNumber = number;
        reversal.VoucherType = JournalEntryVoucherType.Reversal;
        reversal.ReversalOfId = source.Id;
        reversal.IsMultiCurrency = source.IsMultiCurrency;
        // PR #59262: carry reference fields into reverse journal entry
        reversal.ReferenceType = source.ReferenceType;
        reversal.ReferenceId = source.ReferenceId;
        reversal.ReferenceNumber = source.ReferenceNumber;
        reversal.Narration = $"Reversal of Journal Entry {source.EntryNumber}";

        // Swap debit↔credit for each line (per ERPNext reversal pattern)
        foreach (var line in source.Lines)
        {
            // Original debit → new credit; original credit → new debit
            reversal.AddLine(CopyLine(
                reversal, line, !line.IsDebit, // flip direction
                line.Description != null ? $"Reversal: {line.Description}" : "Reversal entry"));
        }

        await ValidateBeforePostAsync(reversal);
        reversal.Post();
        await _repository.InsertAsync(reversal, autoSave: true);

        // Audit trail
        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "JournalEntry", reversal.Id, "Converted",
            reversal.CompanyId, reversal.EntryNumber, "Draft", "Posted",
            CurrentUser.Id, $"Reversal of {source.EntryNumber}", tenantId: reversal.TenantId));

        return ObjectMapper.Map<JournalEntry, JournalEntryDto>(reversal);
    }

    /// <summary>
    /// Amend a cancelled Journal Entry — creates a new draft copy with amendment link.
    /// Per gotcha #11 / #265: clearance_date is cleared and NOT carried over into the amendment.
    /// </summary>
    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<JournalEntryDto> AmendAsync(Guid id)
    {
        var original = await _repository.GetAsync(id);
        var amendService = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.DocumentAmendmentService>();

        amendService.ValidateCanAmend(original.Status);
        var newNumber = amendService.GenerateAmendedNumber(original.EntryNumber ?? original.Id.ToShortCode(), original.AmendmentIndex + 1);

        var amended = new JournalEntry(
            GuidGenerator.Create(),
            original.CompanyId,
            original.FiscalYearId,
            MalaysiaTime.Today,
            original.TenantId)
        {
            EntryNumber = newNumber,
            AmendedFromId = original.Id,
            AmendmentIndex = original.AmendmentIndex + 1,
            VoucherType = original.VoucherType,
            ReferenceType = original.ReferenceType,
            ReferenceId = original.ReferenceId,
            ReferenceNumber = original.ReferenceNumber,
            Narration = original.Narration,
            IsOpening = original.IsOpening,
            IsMultiCurrency = original.IsMultiCurrency,
            // Do not carry cancelled inter-company link into a fresh draft amendment
            InterCompanyJournalEntryId = null
        };

        // Explicitly ensure ClearanceDate is null (stale clearance date prevention per gotcha #11/#265)
        amended.SetClearanceDate(null);

        foreach (var line in original.Lines)
        {
            amended.AddLine(CopyLine(amended, line, line.IsDebit, line.Description));
        }

        // Validate account heads belong to company on save (ERPNext PR #59655 / commit a7ee553218)
        var accountIds = amended.Lines.Select(l => l.AccountId).ToArray();
        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync("JournalEntry", amended.CompanyId, accountIds: accountIds);

        amended.Validate();
        await _repository.InsertAsync(amended, autoSave: true);
        return ObjectMapper.Map<JournalEntry, JournalEntryDto>(amended);
    }

    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<CreateJournalEntryDto> GetJournalEntryTemplateAsync(string documentType, Guid documentId)
    {
        Check.NotNullOrWhiteSpace(documentType, nameof(documentType));
        Check.NotDefaultOrNull<Guid>(documentId, nameof(documentId));

        switch (documentType)
        {
            case "SalesOrder":
            {
                await AuthorizationService.CheckAsync(MyERPPermissions.SalesOrders.Default);
                var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
                var so = await soRepo.GetAsync(documentId);

                if (so.Status is Core.DocumentStatus.Cancelled or Core.DocumentStatus.Closed)
                    throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

                if (so.PerBilled >= 100)
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Can only make payment against unbilled Sales Order.");

                var company = await _companyRepository.GetAsync(so.CompanyId);
                var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Customer, Guid>>();
                var customer = await customerRepo.GetAsync(so.CustomerId);

                var partyAccountId = customer.DefaultReceivableAccountId
                    ?? company.DefaultReceivableAccountId
                    ?? Guid.Empty;
                var bankAccountId = company.DefaultBankAccountId
                    ?? Guid.Empty;

                var outstanding = Math.Max(0, so.GrandTotal - so.AdvancePaid);
                var today = MalaysiaTime.Today;
                var tomorrow = today.AddDays(1);
                var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
                var fy = fyQuery
                    .Where(f => f.CompanyId == so.CompanyId && !f.IsClosed && f.StartDate < tomorrow && f.EndDate >= today)
                    .OrderByDescending(f => f.StartDate)
                    .FirstOrDefault()
                    ?? fyQuery.FirstOrDefault(f => f.CompanyId == so.CompanyId && !f.IsClosed)
                    ?? fyQuery.FirstOrDefault(f => f.CompanyId == so.CompanyId);

                return new CreateJournalEntryDto
                {
                    CompanyId = so.CompanyId,
                    FiscalYearId = fy?.Id ?? Guid.Empty,
                    PostingDate = MalaysiaTime.Today,
                    VoucherType = JournalEntryVoucherType.BankEntry,
                    ReferenceType = "SalesOrder",
                    ReferenceId = so.Id,
                    ReferenceNumber = so.OrderNumber,
                    Narration = $"Payment against Sales Order {so.OrderNumber}",
                    Lines = new List<CreateJournalEntryLineDto>
                    {
                        new()
                        {
                            AccountId = bankAccountId,
                            Amount = outstanding > 0 ? outstanding : 0.01m,
                            IsDebit = true,
                            Description = $"Payment against Sales Order {so.OrderNumber}"
                        },
                        new()
                        {
                            AccountId = partyAccountId,
                            Amount = outstanding > 0 ? outstanding : 0.01m,
                            IsDebit = false,
                            Description = $"Payment against Sales Order {so.OrderNumber}"
                        }
                    }
                };
            }
            case "PurchaseOrder":
            {
                await AuthorizationService.CheckAsync(MyERPPermissions.PurchaseOrders.Default);
                var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
                var po = await poRepo.GetAsync(documentId);

                if (po.Status is Core.DocumentStatus.Cancelled or Core.DocumentStatus.Closed)
                    throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

                if (po.PerBilled >= 100)
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Can only make payment against unbilled Purchase Order.");

                var company = await _companyRepository.GetAsync(po.CompanyId);
                var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.Supplier, Guid>>();
                var supplier = await supplierRepo.GetAsync(po.SupplierId);

                var partyAccountId = supplier.DefaultPayableAccountId
                    ?? company.DefaultPayableAccountId
                    ?? Guid.Empty;
                var bankAccountId = company.DefaultBankAccountId
                    ?? Guid.Empty;

                var outstanding = Math.Max(0, po.GrandTotal - po.AdvancePaid);
                var today = MalaysiaTime.Today;
                var tomorrow = today.AddDays(1);
                var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
                var fy = fyQuery
                    .Where(f => f.CompanyId == po.CompanyId && !f.IsClosed && f.StartDate < tomorrow && f.EndDate >= today)
                    .OrderByDescending(f => f.StartDate)
                    .FirstOrDefault()
                    ?? fyQuery.FirstOrDefault(f => f.CompanyId == po.CompanyId && !f.IsClosed)
                    ?? fyQuery.FirstOrDefault(f => f.CompanyId == po.CompanyId);

                return new CreateJournalEntryDto
                {
                    CompanyId = po.CompanyId,
                    FiscalYearId = fy?.Id ?? Guid.Empty,
                    PostingDate = MalaysiaTime.Today,
                    VoucherType = JournalEntryVoucherType.BankEntry,
                    ReferenceType = "PurchaseOrder",
                    ReferenceId = po.Id,
                    ReferenceNumber = po.OrderNumber,
                    Narration = $"Payment against Purchase Order {po.OrderNumber}",
                    Lines = new List<CreateJournalEntryLineDto>
                    {
                        new()
                        {
                            AccountId = partyAccountId,
                            Amount = outstanding > 0 ? outstanding : 0.01m,
                            IsDebit = true,
                            Description = $"Payment against Purchase Order {po.OrderNumber}"
                        },
                        new()
                        {
                            AccountId = bankAccountId,
                            Amount = outstanding > 0 ? outstanding : 0.01m,
                            IsDebit = false,
                            Description = $"Payment against Purchase Order {po.OrderNumber}"
                        }
                    }
                };
            }
            case "SalesInvoice":
            {
                await AuthorizationService.CheckAsync(MyERPPermissions.SalesInvoices.Default);
                var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
                var si = await siRepo.GetAsync(documentId);

                if (si.Status != Core.DocumentStatus.Submitted && si.Status != Core.DocumentStatus.Posted)
                    throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

                var company = await _companyRepository.GetAsync(si.CompanyId);
                var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Customer, Guid>>();
                var customer = await customerRepo.GetAsync(si.CustomerId);

                var partyAccountId = customer.DefaultReceivableAccountId
                    ?? company.DefaultReceivableAccountId
                    ?? Guid.Empty;
                var bankAccountId = company.DefaultBankAccountId
                    ?? Guid.Empty;

                var outstanding = Math.Max(0, si.GrandTotal - si.AmountPaid - si.WriteOffAmount - si.TotalAdvance - si.LoyaltyRedemptionAmount);
                var today = MalaysiaTime.Today;
                var tomorrow = today.AddDays(1);
                var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
                var fy = fyQuery
                    .Where(f => f.CompanyId == si.CompanyId && !f.IsClosed && f.StartDate < tomorrow && f.EndDate >= today)
                    .OrderByDescending(f => f.StartDate)
                    .FirstOrDefault()
                    ?? fyQuery.FirstOrDefault(f => f.CompanyId == si.CompanyId && !f.IsClosed)
                    ?? fyQuery.FirstOrDefault(f => f.CompanyId == si.CompanyId);

                return new CreateJournalEntryDto
                {
                    CompanyId = si.CompanyId,
                    FiscalYearId = fy?.Id ?? Guid.Empty,
                    PostingDate = MalaysiaTime.Today,
                    VoucherType = JournalEntryVoucherType.BankEntry,
                    ReferenceType = "SalesInvoice",
                    ReferenceId = si.Id,
                    ReferenceNumber = si.InvoiceNumber,
                    Narration = $"Payment against Sales Invoice {si.InvoiceNumber}",
                    Lines = new List<CreateJournalEntryLineDto>
                    {
                        new()
                        {
                            AccountId = bankAccountId,
                            Amount = outstanding > 0 ? outstanding : 0.01m,
                            IsDebit = true,
                            Description = $"Payment against Sales Invoice {si.InvoiceNumber}"
                        },
                        new()
                        {
                            AccountId = partyAccountId,
                            Amount = outstanding > 0 ? outstanding : 0.01m,
                            IsDebit = false,
                            PartyType = "Customer",
                            PartyId = si.CustomerId,
                            Description = $"Payment against Sales Invoice {si.InvoiceNumber}"
                        }
                    }
                };
            }
            case "PurchaseInvoice":
            {
                await AuthorizationService.CheckAsync(MyERPPermissions.PurchaseInvoices.Default);
                var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
                var pi = await piRepo.GetAsync(documentId);

                if (pi.Status != Core.DocumentStatus.Submitted && pi.Status != Core.DocumentStatus.Posted)
                    throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

                var company = await _companyRepository.GetAsync(pi.CompanyId);
                var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.Supplier, Guid>>();
                var supplier = await supplierRepo.GetAsync(pi.SupplierId);

                var partyAccountId = supplier.DefaultPayableAccountId
                    ?? company.DefaultPayableAccountId
                    ?? Guid.Empty;
                var bankAccountId = company.DefaultBankAccountId
                    ?? Guid.Empty;

                var outstanding = Math.Max(0, pi.GrandTotal - pi.AmountPaid - pi.WriteOffAmount - pi.TotalAdvance);
                var today = MalaysiaTime.Today;
                var tomorrow = today.AddDays(1);
                var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
                var fy = fyQuery
                    .Where(f => f.CompanyId == pi.CompanyId && !f.IsClosed && f.StartDate < tomorrow && f.EndDate >= today)
                    .OrderByDescending(f => f.StartDate)
                    .FirstOrDefault()
                    ?? fyQuery.FirstOrDefault(f => f.CompanyId == pi.CompanyId && !f.IsClosed)
                    ?? fyQuery.FirstOrDefault(f => f.CompanyId == pi.CompanyId);

                return new CreateJournalEntryDto
                {
                    CompanyId = pi.CompanyId,
                    FiscalYearId = fy?.Id ?? Guid.Empty,
                    PostingDate = MalaysiaTime.Today,
                    VoucherType = JournalEntryVoucherType.BankEntry,
                    ReferenceType = "PurchaseInvoice",
                    ReferenceId = pi.Id,
                    ReferenceNumber = pi.InvoiceNumber,
                    Narration = $"Payment against Purchase Invoice {pi.InvoiceNumber}",
                    Lines = new List<CreateJournalEntryLineDto>
                    {
                        new()
                        {
                            AccountId = partyAccountId,
                            Amount = outstanding > 0 ? outstanding : 0.01m,
                            IsDebit = true,
                            PartyType = "Supplier",
                            PartyId = pi.SupplierId,
                            Description = $"Payment against Purchase Invoice {pi.InvoiceNumber}"
                        },
                        new()
                        {
                            AccountId = bankAccountId,
                            Amount = outstanding > 0 ? outstanding : 0.01m,
                            IsDebit = false,
                            Description = $"Payment against Purchase Invoice {pi.InvoiceNumber}"
                        }
                    }
                };
            }
            default:
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                    .WithData("documentType", documentType);
        }
    }

    /// <summary>
    /// Creates a reverse Journal Entry with debits and credits swapped.
    /// Per ERPNext PR #58092 (commit 9dd37d5f32):
    /// - Disallows reversing an entry that is already a reverse entry (must cancel it instead).
    /// - Disallows creating duplicate active reverse entries.
    /// </summary>
    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<JournalEntryDto> CreateReverseJournalEntryAsync(Guid sourceId)
    {
        var source = await _repository.GetAsync(sourceId, includeDetails: true);

        // Disallow reversing an entry that is already a reverse journal entry
        if (source.ReversalOfId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Journal Entry {source.EntryNumber} is already a Reverse Journal Entry. Cancel it instead of reversing it.");
        }

        // Must not already have an active reverse JE
        var query = await _repository.GetQueryableAsync();
        var existingReverse = query.FirstOrDefault(j =>
            j.ReversalOfId == source.Id && j.Status != Core.DocumentStatus.Cancelled);

        if (existingReverse != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"A Reverse Journal Entry ({existingReverse.EntryNumber}) already exists for this entry.");
        }

        // Source must be posted/submitted
        if (source.Status != Core.DocumentStatus.Posted && source.Status != Core.DocumentStatus.Submitted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        }

        var entryNumber = await _numberGenerator.GenerateAsync("JournalEntry", source.CompanyId);
        var reverseEntry = new JournalEntry(
            GuidGenerator.Create(),
            source.CompanyId,
            source.FiscalYearId,
            MalaysiaTime.Today,
            CurrentTenant.Id)
        {
            EntryNumber = entryNumber,
            VoucherType = source.VoucherType,
            ReferenceType = source.ReferenceType,
            ReferenceId = source.ReferenceId,
            ReferenceNumber = source.ReferenceNumber,
            ReversalOfId = source.Id,
            IsMultiCurrency = source.IsMultiCurrency,
            Narration = $"Reversal of Journal Entry {source.EntryNumber}"
        };

        // Swap Debits and Credits
        foreach (var line in source.Lines)
        {
            reverseEntry.AddLine(CopyLine(reverseEntry, line, !line.IsDebit, $"Reversal of line: {line.Description}"));
        }

        await _repository.InsertAsync(reverseEntry, autoSave: true);
        return ObjectMapper.Map<JournalEntry, JournalEntryDto>(reverseEntry);
    }

    private async Task ValidateLineCostCentersAsync(Guid companyId, IReadOnlyCollection<CreateJournalEntryLineDto> lines)
    {
        if (LazyServiceProvider == null || lines.Count == 0)
            return;

        var ccIds = lines
            .Where(l => l.CostCenterId.HasValue && l.CostCenterId.Value != Guid.Empty)
            .Select(l => l.CostCenterId!.Value)
            .Distinct()
            .ToList();
        if (ccIds.Count == 0)
            return;

        var ccRepo = LazyServiceProvider.LazyGetService<IRepository<CostCenter, Guid>>();
        if (ccRepo == null)
            return;

        IQueryable<CostCenter>? queryable = null;
        foreach (var ccId in ccIds)
        {
            var cc = await ccRepo.FindAsync(ccId);
            if (cc == null)
            {
                queryable ??= await ccRepo.GetQueryableAsync();
                cc = queryable?.FirstOrDefault(c => c.Id == ccId);
            }
            if (cc == null) continue;

            if (companyId != Guid.Empty && cc.CompanyId != Guid.Empty && cc.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("costCenterCompany", cc.CompanyId)
                    .WithData("journalEntryCompany", companyId);
            }
            if (cc.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("costCenter", cc.Name)
                    .WithData("detail", $"Cost Center {cc.Name} is a group cost center and cannot be used on a Journal Entry.");
            }
        }
    }

    /// <summary>
    /// Synchronizes Payment Ledger Entries (PLE) and referenced invoice/order paid amounts when a
    /// Journal Entry touching Receivable/Payable party accounts is posted or cancelled.
    /// Mirrors ERPNext journal_entry.py make_gl_entries(update_outstanding="Yes") ->
    /// create_payment_ledger_entry + update_voucher_outstanding.
    /// </summary>
    private async Task SyncPartyPaymentLedgerAndOutstandingAsync(JournalEntry entry, bool isCancel)
    {
        if (entry.ReferenceType is "InvoiceDiscounting" or ExchangeRateRevaluationService.ReferenceType)
            return;

        if (isCancel)
        {
            var orchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
            if (orchestrator != null)
            {
                await orchestrator.ReversePleForDocumentAsync("JournalEntry", entry.Id);
            }
        }

        var partyLines = entry.Lines.Where(l => l.PartyId.HasValue && l.PartyId.Value != Guid.Empty).ToList();
        if (partyLines.Count == 0)
            return;

        var accountRepo = LazyServiceProvider?.LazyGetService<IRepository<Account, Guid>>();
        if (accountRepo == null)
            return;

        var accountIds = partyLines.Select(l => l.AccountId).Distinct().ToList();
        var accountMap = (await accountRepo.GetQueryableAsync())
            .Where(a => accountIds.Contains(a.Id))
            .ToDictionary(a => a.Id);
        if (accountMap.Count == 0)
            return;

        var pleService = isCancel ? null : LazyServiceProvider?.LazyGetService<PaymentLedgerService>();
        var companyCurrency = (await _companyRepository.FindAsync(entry.CompanyId))?.CurrencyCode ?? "MYR";
        var siDeltas = new Dictionary<Guid, decimal>();
        var piDeltas = new Dictionary<Guid, decimal>();
        var soDeltas = new Dictionary<Guid, decimal>();
        var poDeltas = new Dictionary<Guid, decimal>();
        var cancelSign = isCancel ? -1m : 1m;

        foreach (var line in partyLines)
        {
            if (!accountMap.TryGetValue(line.AccountId, out var account))
                continue;
            if (account.AccountSubType is not (AccountSubType.AccountsReceivable or AccountSubType.AccountsPayable))
                continue;

            var partyType = !string.IsNullOrWhiteSpace(line.PartyType)
                ? line.PartyType
                : (account.AccountSubType == AccountSubType.AccountsReceivable ? "Customer" : "Supplier");

            var againstType = !string.IsNullOrWhiteSpace(line.AgainstVoucherType)
                ? line.AgainstVoucherType
                : (entry.ReferenceType is "SalesInvoice" or "PurchaseInvoice" or "SalesOrder" or "PurchaseOrder" && entry.ReferenceId.HasValue
                    ? entry.ReferenceType
                    : "JournalEntry");
            var againstId = line.AgainstVoucherId
                ?? (againstType != "JournalEntry" && entry.ReferenceId.HasValue ? entry.ReferenceId.Value : entry.Id);

            var absTxnAmount = line.AmountInAccountCurrency > 0m ? line.AmountInAccountCurrency : line.Amount;
            var signedBase = line.IsDebit ? line.Amount : -line.Amount;
            var signedAcc = line.IsDebit ? absTxnAmount : -absTxnAmount;
            var accountCurrency = line.AccountCurrency ?? account.Currency ?? companyCurrency;

            if (!isCancel && pleService != null)
            {
                await pleService.CreateEntryAsync(
                    companyId: entry.CompanyId,
                    postingDate: entry.PostingDate,
                    accountId: line.AccountId,
                    partyType: partyType,
                    partyId: line.PartyId!.Value,
                    voucherType: "JournalEntry",
                    voucherId: entry.Id,
                    againstVoucherType: againstType,
                    againstVoucherId: againstId,
                    amount: signedBase,
                    amountInAccountCurrency: signedAcc,
                    accountCurrency: accountCurrency,
                    tenantId: entry.TenantId);
            }

            if (againstType == "SalesInvoice" && account.AccountSubType == AccountSubType.AccountsReceivable)
            {
                // Credit AR reduces customer receivable (increases AmountPaid); Debit AR reverses/increases receivable
                var delta = (line.IsDebit ? -absTxnAmount : absTxnAmount) * cancelSign;
                siDeltas[againstId] = siDeltas.GetValueOrDefault(againstId) + delta;
            }
            else if (againstType == "PurchaseInvoice" && account.AccountSubType == AccountSubType.AccountsPayable)
            {
                // Debit AP reduces supplier payable (increases AmountPaid); Credit AP increases payable
                var delta = (line.IsDebit ? absTxnAmount : -absTxnAmount) * cancelSign;
                piDeltas[againstId] = piDeltas.GetValueOrDefault(againstId) + delta;
            }
            else if (againstType == "SalesOrder" && account.AccountSubType == AccountSubType.AccountsReceivable)
            {
                var delta = (line.IsDebit ? -absTxnAmount : absTxnAmount) * cancelSign;
                soDeltas[againstId] = soDeltas.GetValueOrDefault(againstId) + delta;
            }
            else if (againstType == "PurchaseOrder" && account.AccountSubType == AccountSubType.AccountsPayable)
            {
                var delta = (line.IsDebit ? absTxnAmount : -absTxnAmount) * cancelSign;
                poDeltas[againstId] = poDeltas.GetValueOrDefault(againstId) + delta;
            }
        }

        if (siDeltas.Count > 0)
        {
            var siRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            if (siRepo != null)
            {
                foreach (var (siId, delta) in siDeltas.Where(kv => kv.Value != 0m))
                {
                    var si = await siRepo.FindAsync(siId);
                    if (si != null)
                    {
                        si.AmountPaid = Math.Max(0m, si.AmountPaid + delta);
                        await siRepo.UpdateAsync(si, autoSave: true);
                    }
                }
            }
        }

        if (piDeltas.Count > 0)
        {
            var piRepo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            if (piRepo != null)
            {
                foreach (var (piId, delta) in piDeltas.Where(kv => kv.Value != 0m))
                {
                    var pi = await piRepo.FindAsync(piId);
                    if (pi != null)
                    {
                        pi.AmountPaid = Math.Max(0m, pi.AmountPaid + delta);
                        await piRepo.UpdateAsync(pi, autoSave: true);
                    }
                }
            }
        }

        if (soDeltas.Count > 0)
        {
            var soRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            if (soRepo != null)
            {
                foreach (var (soId, delta) in soDeltas.Where(kv => kv.Value != 0m))
                {
                    var so = await soRepo.FindAsync(soId);
                    if (so != null)
                    {
                        so.AdvancePaid = Math.Max(0m, so.AdvancePaid + delta);
                        await soRepo.UpdateAsync(so, autoSave: true);
                    }
                }
            }
        }

        if (poDeltas.Count > 0)
        {
            var poRepo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
            if (poRepo != null)
            {
                foreach (var (poId, delta) in poDeltas.Where(kv => kv.Value != 0m))
                {
                    var po = await poRepo.FindAsync(poId);
                    if (po != null)
                    {
                        po.AdvancePaid = Math.Max(0m, po.AdvancePaid + delta);
                        await poRepo.UpdateAsync(po, autoSave: true);
                    }
                }
            }
        }
    }
}

