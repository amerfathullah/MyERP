using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.Accounts.Default)]
public class GeneralLedgerAppService : ApplicationService, IGeneralLedgerAppService
{
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<Account, Guid> _accountRepository;
    private readonly IRepository<Core.Entities.Company, Guid>? _companyRepository;
    private readonly IRepository<FiscalYear, Guid>? _fiscalYearRepository;
    private readonly IRepository<CostCenter, Guid>? _costCenterRepository;
    private readonly CurrencyExchangeService? _currencyExchangeService;

    public GeneralLedgerAppService(
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<Account, Guid> accountRepository,
        IRepository<Core.Entities.Company, Guid>? companyRepository = null,
        IRepository<FiscalYear, Guid>? fiscalYearRepository = null,
        IRepository<CostCenter, Guid>? costCenterRepository = null,
        CurrencyExchangeService? currencyExchangeService = null)
    {
        _journalRepository = journalRepository;
        _accountRepository = accountRepository;
        _companyRepository = companyRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _costCenterRepository = costCenterRepository;
        _currencyExchangeService = currencyExchangeService;
    }

    public async Task<GeneralLedgerReportDto> GetReportAsync(GeneralLedgerFilterDto input)
    {
        var from = input.FromDate ?? DateTime.UtcNow.AddMonths(-1).Date;
        var to = input.ToDate ?? DateTime.UtcNow.Date;
        // Per ERPNext PR #63602: validate report date range before querying.
        if (from.Date > to.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }
        var toExclusive = to.Date.AddDays(1);

        var jeQuery = await _journalRepository.GetQueryableAsync();
        var journalsQuery = jeQuery
            .Where(je => je.CompanyId == input.CompanyId
                      && je.PostingDate >= from
                      && je.PostingDate < toExclusive
                      && je.Status == Core.DocumentStatus.Posted);

        // Filter by voucher number if specified
        if (!string.IsNullOrWhiteSpace(input.VoucherNumber))
            journalsQuery = journalsQuery.Where(je => je.EntryNumber != null && je.EntryNumber.Contains(input.VoucherNumber));

        var journals = journalsQuery
            .OrderBy(je => je.PostingDate)
            .ThenBy(je => je.CreationTime)
            .ToList();

        // Build account lookup
        var accountQuery = await _accountRepository.GetQueryableAsync();
        var accounts = accountQuery
            .Where(a => a.CompanyId == input.CompanyId)
            .ToDictionary(a => a.Id, a => new { a.AccountCode, a.AccountName, a.AccountType, AccountCurrency = a.Currency });

        // Per ERPNext PR #65016 (commit e8ae93e729):
        // Resolve reporting date exchange rate for foreign currency accounts if ConvertAtReportingDateRate is enabled
        var companyRepo = _companyRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
        var company = companyRepo != null ? await companyRepo.FindAsync(input.CompanyId) : null;
        var companyCurrency = company?.CurrencyCode ?? "MYR";

        // Per ERPNext general_ledger.py set_account_currency(): a ledger filtered to one foreign
        // currency account is presented in that account's currency whether or not
        // ConvertAtReportingDateRate is on. The flag only picks how amounts get there — the
        // posted account-currency amounts (off) or company amounts at the reporting date rate (on).
        // ShowAmountInCompanyCurrency is the opt-out: amounts stay in company currency, and asking
        // for any other presentation currency alongside it is a contradiction (get_columns()).
        string? targetPresentationCurrency = input.PresentationCurrency;
        if (input.ShowAmountInCompanyCurrency)
        {
            if (!string.IsNullOrWhiteSpace(targetPresentationCurrency)
                && !string.Equals(targetPresentationCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(MyERPDomainErrorCodes.PresentationCurrencyNotCompanyCurrency)
                    .WithData("currency", targetPresentationCurrency);
            }

            targetPresentationCurrency = companyCurrency;
        }
        else if (string.IsNullOrWhiteSpace(targetPresentationCurrency)
            && input.AccountId.HasValue
            && accounts.TryGetValue(input.AccountId.Value, out var acctForCurrency))
        {
            if (!string.IsNullOrWhiteSpace(acctForCurrency.AccountCurrency)
                && !string.Equals(acctForCurrency.AccountCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
            {
                targetPresentationCurrency = acctForCurrency.AccountCurrency;
            }
        }

        decimal reportingRate = 1m;
        bool useReportingDateRate = input.ConvertAtReportingDateRate
            && !string.IsNullOrWhiteSpace(targetPresentationCurrency)
            && !string.Equals(targetPresentationCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase);

        if (useReportingDateRate)
        {
            var exchangeService = _currencyExchangeService ?? LazyServiceProvider?.LazyGetService<CurrencyExchangeService>();
            if (exchangeService != null)
            {
                reportingRate = await exchangeService.GetExchangeRateAsync(targetPresentationCurrency!, companyCurrency, to);
            }
        }

        // Per ERPNext PR #60251: compute opening balance before fromDate; exclude previous fiscal years for P&L accounts
        DateTime? fiscalYearStart = null;
        var fyRepo = _fiscalYearRepository ?? LazyServiceProvider?.LazyGetService<IRepository<FiscalYear, Guid>>();
        if (fyRepo != null)
        {
            var fromDay = from.Date;
            var fromNextDay = fromDay == DateTime.MaxValue.Date ? DateTime.MaxValue : fromDay.AddDays(1);
            var fyQuery = await fyRepo.GetQueryableAsync();
            var fy = fyQuery
                .Where(f => f.CompanyId == input.CompanyId && f.StartDate < fromNextDay && f.EndDate >= fromDay)
                .OrderBy(f => f.IsClosed)
                .ThenByDescending(f => f.StartDate)
                .FirstOrDefault();
            fiscalYearStart = fy?.StartDate.Date;
        }

        var priorJournals = jeQuery
            .Where(je => je.CompanyId == input.CompanyId
                      && je.PostingDate < from
                      && je.Status == Core.DocumentStatus.Posted)
            .ToList();

        // Looking up one voucher shows it whichever finance book it is in, unless a book is given.
        var financeBooks = string.IsNullOrWhiteSpace(input.VoucherNumber) || !string.IsNullOrWhiteSpace(input.FinanceBook)
            ? await LedgerFinanceBooks.GetAsync(
                LazyServiceProvider?.LazyGetService<IRepository<FinanceBook, Guid>>(), input.CompanyId, input.FinanceBook)
            : null;

        decimal openingBalance = 0m;
        foreach (var je in priorJournals)
        {
            foreach (var line in je.Lines)
            {
                if (financeBooks != null && !financeBooks.Includes(line))
                    continue;
                if (input.AccountId.HasValue && line.AccountId != input.AccountId.Value)
                    continue;
                if (input.CostCenterId.HasValue)
                {
                    if (input.CostCenterId.Value == Guid.Empty || input.IncludeUnassignedCostCenter)
                    {
                        if (line.CostCenterId.HasValue && line.CostCenterId.Value != Guid.Empty)
                            continue;
                    }
                    else if (line.CostCenterId != input.CostCenterId.Value)
                    {
                        continue;
                    }
                }
                if (input.ProjectId.HasValue)
                {
                    if (input.ProjectId.Value == Guid.Empty || input.IncludeUnassignedProject)
                    {
                        if (line.ProjectId.HasValue && line.ProjectId.Value != Guid.Empty)
                            continue;
                    }
                    else if (line.ProjectId != input.ProjectId.Value)
                    {
                        continue;
                    }
                }

                accounts.TryGetValue(line.AccountId, out var acctInfo);
                var isPlAccount = acctInfo != null && (acctInfo.AccountType == AccountType.Revenue || acctInfo.AccountType == AccountType.Expense);
                if (isPlAccount && fiscalYearStart.HasValue && je.PostingDate < fiscalYearStart.Value)
                    continue;

                var lineAmount = line.Amount;
                if (useReportingDateRate && reportingRate > 0)
                {
                    lineAmount = Math.Round(line.Amount / reportingRate, 2);
                }
                else if (!string.IsNullOrWhiteSpace(targetPresentationCurrency)
                    && acctInfo != null
                    && string.Equals(targetPresentationCurrency, acctInfo.AccountCurrency, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(acctInfo.AccountCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    lineAmount = line.AmountInAccountCurrency != 0m ? line.AmountInAccountCurrency : line.Amount;
                }

                openingBalance += line.IsDebit ? lineAmount : -lineAmount;
            }
        }

        // Build cost center lookup
        var costCenters = new Dictionary<Guid, string>();
        if (journals.Any(je => je.Lines.Any(l => l.CostCenterId.HasValue)))
        {
            var ccRepo = _costCenterRepository ?? LazyServiceProvider?.LazyGetService<IRepository<CostCenter, Guid>>();
            if (ccRepo != null)
            {
                var ccQuery = await ccRepo.GetQueryableAsync();
                costCenters = ccQuery
                    .Where(cc => cc.CompanyId == input.CompanyId)
                    .ToDictionary(cc => cc.Id, cc => cc.Name);
            }
        }

        var entries = new List<GeneralLedgerLineDto>();
        decimal runningBalance = openingBalance;

        foreach (var je in journals)
        {
            foreach (var line in je.Lines)
            {
                if (financeBooks != null && !financeBooks.Includes(line))
                    continue;

                // Apply account filter
                if (input.AccountId.HasValue && line.AccountId != input.AccountId.Value)
                    continue;

                // Apply cost center filter
                if (input.CostCenterId.HasValue)
                {
                    if (input.CostCenterId.Value == Guid.Empty || input.IncludeUnassignedCostCenter)
                    {
                        if (line.CostCenterId.HasValue && line.CostCenterId.Value != Guid.Empty)
                            continue;
                    }
                    else if (line.CostCenterId != input.CostCenterId.Value)
                    {
                        continue;
                    }
                }

                // Apply project filter
                if (input.ProjectId.HasValue)
                {
                    if (input.ProjectId.Value == Guid.Empty || input.IncludeUnassignedProject)
                    {
                        if (line.ProjectId.HasValue && line.ProjectId.Value != Guid.Empty)
                            continue;
                    }
                    else if (line.ProjectId != input.ProjectId.Value)
                    {
                        continue;
                    }
                }

                accounts.TryGetValue(line.AccountId, out var acct);
                string? costCenterName = null;
                if (line.CostCenterId.HasValue)
                    costCenters.TryGetValue(line.CostCenterId.Value, out costCenterName);

                var debit = line.IsDebit ? line.Amount : 0m;
                var credit = !line.IsDebit ? line.Amount : 0m;
                if (useReportingDateRate && reportingRate > 0)
                {
                    debit = Math.Round(debit / reportingRate, 2);
                    credit = Math.Round(credit / reportingRate, 2);
                }
                else if (!string.IsNullOrWhiteSpace(targetPresentationCurrency)
                    && acct != null
                    && string.Equals(targetPresentationCurrency, acct.AccountCurrency, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(acct.AccountCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
                {
                    var acctAmount = line.AmountInAccountCurrency != 0m ? line.AmountInAccountCurrency : line.Amount;
                    debit = line.IsDebit ? acctAmount : 0m;
                    credit = !line.IsDebit ? acctAmount : 0m;
                }
                runningBalance += debit - credit;

                entries.Add(new GeneralLedgerLineDto
                {
                    Id = line.Id,
                    PostingDate = je.PostingDate,
                    AccountCode = acct?.AccountCode,
                    AccountName = acct?.AccountName,
                    VoucherType = je.ReferenceType ?? "JournalEntry",
                    VoucherId = je.Id,
                    VoucherNumber = je.EntryNumber,
                    DebitAmount = debit,
                    CreditAmount = credit,
                    Balance = runningBalance,
                    PartyType = line.PartyType,
                    PartyName = null, // Party name resolution requires separate lookup
                    CostCenterName = costCenterName,
                    Description = line.Description,
                    PresentationCurrency = targetPresentationCurrency,
                    AmountInAccountCurrency = line.AmountInAccountCurrency,
                    AccountCurrency = line.AccountCurrency ?? acct?.AccountCurrency,
                    IsTotalRow = false,
                });
            }
        }

        return new GeneralLedgerReportDto
        {
            Entries = entries,
            OpeningBalance = openingBalance,
            TotalDebit = entries.Sum(e => e.DebitAmount),
            TotalCredit = entries.Sum(e => e.CreditAmount),
            Balance = entries.LastOrDefault()?.Balance ?? openingBalance,
            Count = entries.Count,
            PresentationCurrency = targetPresentationCurrency,
        };
    }

    /// <summary>
    /// Builds Opening, Total, and Closing summary rows marked with <see cref="GeneralLedgerLineDto.IsTotalRow"/> = true
    /// per ERPNext PR #68272 (<c>general_ledger.py: get_data_with_opening_closing</c>).
    /// </summary>
    public static List<GeneralLedgerLineDto> BuildSummaryRows(
        decimal openingBalance,
        decimal totalDebit,
        decimal totalCredit,
        string? presentationCurrency = null)
    {
        var closingBalance = openingBalance + totalDebit - totalCredit;
        return new List<GeneralLedgerLineDto>
        {
            new()
            {
                AccountName = "Opening",
                DebitAmount = openingBalance > 0m ? openingBalance : 0m,
                CreditAmount = openingBalance < 0m ? Math.Abs(openingBalance) : 0m,
                Balance = openingBalance,
                PresentationCurrency = presentationCurrency,
                IsTotalRow = true,
            },
            new()
            {
                AccountName = "Total",
                DebitAmount = totalDebit,
                CreditAmount = totalCredit,
                Balance = totalDebit - totalCredit,
                PresentationCurrency = presentationCurrency,
                IsTotalRow = true,
            },
            new()
            {
                AccountName = "Closing (Opening + Total)",
                DebitAmount = closingBalance > 0m ? closingBalance : 0m,
                CreditAmount = closingBalance < 0m ? Math.Abs(closingBalance) : 0m,
                Balance = closingBalance,
                PresentationCurrency = presentationCurrency,
                IsTotalRow = true,
            },
        };
    }

    /// <summary>
    /// Returns all GL entries posted by a specific source document (per ERPNext "Accounting Ledger" button).
    /// Used on SI/PI/PE/DN/PR/SE/JE detail pages to show what GL entries were created.
    /// </summary>
    public async Task<VoucherLedgerDto> GetForVoucherAsync(string voucherType, Guid voucherId)
    {
        var jeQuery = await _journalRepository.GetQueryableAsync();

        // JEs reference their source document via ReferenceType + ReferenceId (for auto-posted JEs)
        // OR via the JE's own Id when the voucher IS a Journal Entry
        var journals = jeQuery
            .Where(je => (je.ReferenceType == voucherType && je.ReferenceId == voucherId)
                      || (voucherType == "JournalEntry" && je.Id == voucherId))
            .Where(je => je.Status == Core.DocumentStatus.Posted)
            .OrderBy(je => je.PostingDate)
            .ThenBy(je => je.CreationTime)
            .ToList();

        if (!journals.Any())
            return new VoucherLedgerDto
            {
                VoucherType = voucherType,
                VoucherId = voucherId,
            };

        // Resolve account names
        var accountIds = journals.SelectMany(je => je.Lines).Select(l => l.AccountId).Distinct().ToList();
        var accountQuery = await _accountRepository.GetQueryableAsync();
        var accounts = accountQuery
            .Where(a => accountIds.Contains(a.Id))
            .ToDictionary(a => a.Id, a => new { a.AccountCode, a.AccountName });

        // Resolve cost center names
        var costCenters = new Dictionary<Guid, string>();
        var ccIds = journals.SelectMany(je => je.Lines)
            .Where(l => l.CostCenterId.HasValue)
            .Select(l => l.CostCenterId!.Value)
            .Distinct()
            .ToList();
        if (ccIds.Any())
        {
            var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenter, Guid>>();
            var ccQuery = await ccRepo.GetQueryableAsync();
            costCenters = ccQuery
                .Where(cc => ccIds.Contains(cc.Id))
                .ToDictionary(cc => cc.Id, cc => cc.Name);
        }

        var entries = new List<VoucherLedgerEntryDto>();
        foreach (var je in journals)
        {
            foreach (var line in je.Lines)
            {
                accounts.TryGetValue(line.AccountId, out var acct);
                string? ccName = null;
                if (line.CostCenterId.HasValue)
                    costCenters.TryGetValue(line.CostCenterId.Value, out ccName);

                entries.Add(new VoucherLedgerEntryDto
                {
                    PostingDate = je.PostingDate,
                    AccountCode = acct?.AccountCode,
                    AccountName = acct?.AccountName,
                    DebitAmount = line.IsDebit ? line.Amount : 0,
                    CreditAmount = !line.IsDebit ? line.Amount : 0,
                    CostCenterName = ccName,
                    Description = line.Description,
                    FinanceBook = line.FinanceBook,
                });
            }
        }

        return new VoucherLedgerDto
        {
            VoucherType = voucherType,
            VoucherId = voucherId,
            VoucherNumber = journals.First().EntryNumber,
            Entries = entries,
            TotalDebit = entries.Sum(e => e.DebitAmount),
            TotalCredit = entries.Sum(e => e.CreditAmount),
        };
    }
}
