using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Chart of Accounts Import Service — creates hierarchical account structures from templates.
/// ERPNext equivalent: accounts/doctype/chart_of_accounts_importer/chart_of_accounts_importer.py
/// 
/// Used by:
/// 1. DefaultDataSeeder — seeding initial CoA for new companies
/// 2. CoA Importer API — admin bulk-import from CSV/JSON templates
/// 3. Root company account sync — copying CoA from parent to child company
/// 
/// Per DO-NOT: "Import Chart of Accounts if GL entries exist (data corruption)"
/// </summary>
public class ChartOfAccountsImportService : DomainService
{
    private readonly IRepository<Account, Guid> _accountRepository;
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<Core.Entities.Company, Guid>? _companyRepository;

    public ChartOfAccountsImportService(
        IRepository<Account, Guid> accountRepository,
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<Core.Entities.Company, Guid>? companyRepository = null)
    {
        _accountRepository = accountRepository;
        _journalRepository = journalRepository;
        _companyRepository = companyRepository;
    }

    /// <summary>
    /// Imports a full chart of accounts from a structured template.
    /// Creates accounts top-down (parents before children) with proper ID linkage.
    /// 
    /// Per DO-NOT & ERPNext PR #58065:
    /// - Blocked if GL entries exist for this company (data corruption).
    /// - Clears old company default accounts and removes existing accounts if no GL entries exist.
    /// - Auto-assigns standard company default accounts after import.
    /// </summary>
    /// <returns>Number of accounts created.</returns>
    public async Task<int> ImportAsync(
        Guid companyId,
        IReadOnlyList<CoaTemplateRow> rows,
        Guid? tenantId = null,
        bool validateCompleteness = false)
    {
        // Guard: cannot import if GL entries exist
        var hasGlEntries = await _journalRepository.AnyAsync(je =>
            je.CompanyId == companyId && je.Status == Core.DocumentStatus.Posted);

        if (hasGlEntries)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ChartOfAccountsImportBlocked)
                .WithData("companyId", companyId);
        }

        if (rows == null || rows.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "No data found. Seems like you uploaded a blank file.");
        }

        // Per ERPNext PR #62153 (commit 36ddeb4f5e): validate every row has an Account Name
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (string.IsNullOrWhiteSpace(row.AccountName))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row {i + 1}: Please enter Account Name");
            }
        }

        // Validate no duplicate codes in template
        var codes = rows.Select(r => r.AccountCode).ToList();
        var duplicates = codes.GroupBy(c => c, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateAccountCode)
                .WithData("codes", string.Join(", ", duplicates));
        }

        // Per ERPNext PR #60274 (commit 1f5fd7fc46): reject duplicate account names under the same parent
        var duplicateNames = rows
            .GroupBy(r => $"{r.ParentCode ?? string.Empty}::{r.AccountName.Trim()}", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.First().AccountName)
            .ToList();
        if (duplicateNames.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Account '{string.Join(", ", duplicateNames)}' is duplicated under the same parent. Use a different name or account number.");
        }

        var duplicateFullAccounts = rows
            .GroupBy(r => $"{r.AccountCode.Trim()} - {r.AccountName.Trim()}", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (duplicateFullAccounts.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Account '{string.Join(", ", duplicateFullAccounts)}' is duplicated. Use a different name or account number.");
        }

        // Per ERPNext PR #62153 (commit 36ddeb4f5e): validate hierarchy and circular references BEFORE modifying accounts
        var sortedRows = TopologicalSort(rows);

        // Per ERPNext PR #62153 (commit 9c9b82f7bb): validate roots and mandatory account types if full template import requested
        if (validateCompleteness)
        {
            ValidateRootTypes(rows);
            ValidateMandatoryAccountTypes(rows);
        }

        // Reset existing company default accounts before replacing (per ERPNext unset_existing_data / PR #62150)
        Core.Entities.Company? company = null;
        if (_companyRepository != null)
        {
            company = await _companyRepository.FindAsync(companyId);
            if (company != null)
            {
                company.DefaultReceivableAccountId = null;
                company.DefaultPayableAccountId = null;
                company.DefaultIncomeAccountId = null;
                company.DefaultExpenseAccountId = null;
                company.DefaultTaxPayableAccountId = null;
                company.DefaultBankAccountId = null;
                company.DefaultInventoryAccountId = null;
                company.DefaultStockAdjustmentAccountId = null;
                company.StockReceivedButNotBilledAccountId = null;
                company.StockDeliveredButNotBilledAccountId = null;
                company.ExchangeGainLossAccountId = null;
                company.UnrealizedExchangeGainLossAccountId = null;
                company.ExchangeGainAccountId = null;
                company.ExchangeLossAccountId = null;
                company.BankChargesAccountId = null;
                company.DepreciationExpenseAccountId = null;
                company.AccumulatedDepreciationAccountId = null;
                company.RoundOffAccountId = null;
                await _companyRepository.UpdateAsync(company);
            }
        }

        // Per ERPNext PR #72926 (commit f40d86cb4c): delete Sales/Purchase Tax Templates and
        // Item Tax Templates linked to this company before deleting accounts, so old templates
        // do not block account replacement or retain orphaned account references.
        var taxTemplateRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Tax.Entities.TaxChargesTemplate, Guid>>();
        if (taxTemplateRepo != null)
        {
            var existingTaxTemplates = await taxTemplateRepo.GetListAsync(t => t.CompanyId == companyId);
            if (existingTaxTemplates is { Count: > 0 })
            {
                await taxTemplateRepo.DeleteManyAsync(existingTaxTemplates);
            }
        }

        var itemTaxTemplateRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Tax.Entities.ItemTaxTemplate, Guid>>();
        if (itemTaxTemplateRepo != null)
        {
            var existingItemTaxTemplates = await itemTaxTemplateRepo.GetListAsync(t => t.CompanyId == companyId);
            if (existingItemTaxTemplates is { Count: > 0 })
            {
                await itemTaxTemplateRepo.DeleteManyAsync(existingItemTaxTemplates);
            }
        }

        // Remove existing un-posted accounts for this company before importing new ones
        // Per ERPNext PR #62150 (commit e70518742a): delete children before parents
        var existingAccounts = await _accountRepository.GetListAsync(a => a.CompanyId == companyId);
        if (existingAccounts != null && existingAccounts.Count > 0)
        {
            var orderedToDelete = existingAccounts
                .OrderByDescending(a => a.ParentAccountId.HasValue ? 1 : 0)
                .ToList();
            await _accountRepository.DeleteManyAsync(orderedToDelete);
        }

        // Build parent code → ID map for hierarchical linking
        var codeToIdMap = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);

        var createdAccounts = new List<Account>();
        foreach (var row in sortedRows)
        {
            Guid? parentId = null;
            if (!string.IsNullOrWhiteSpace(row.ParentCode))
            {
                if (!codeToIdMap.TryGetValue(row.ParentCode, out var pid))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                        .WithData("message", $"Parent account '{row.ParentCode}' not found for '{row.AccountCode}'.");
                }
                parentId = pid;
            }

            var accountId = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
            var account = new Account(
                accountId,
                companyId,
                row.AccountCode,
                row.AccountName,
                row.AccountType,
                tenantId);

            account.ParentAccountId = parentId;
            account.IsGroup = row.IsGroup;
            account.AccountSubType = row.AccountSubType;
            account.BalanceMustBe = row.BalanceMustBe;
            account.Currency = !string.IsNullOrWhiteSpace(row.Currency)
                ? row.Currency
                : (company?.CurrencyCode ?? "MYR");

            await _accountRepository.InsertAsync(account);
            codeToIdMap[row.AccountCode] = account.Id;
            createdAccounts.Add(account);
        }

        // Per ERPNext PR #71467 (company.py create_round_off_account): add a Round Off leaf account
        // under the Expense root when the imported chart has none so GL round-off never lacks an account.
        var hasRoundOffAccount = createdAccounts.Any(a =>
            !a.IsGroup && a.AccountName.Contains("Round Off", StringComparison.OrdinalIgnoreCase));
        if (!hasRoundOffAccount)
        {
            var expenseRoot = createdAccounts.FirstOrDefault(a =>
                a.AccountType == AccountType.Expense && a.IsGroup && !a.ParentAccountId.HasValue);
            if (expenseRoot != null)
            {
                var roundOffCode = GenerateUniqueRoundOffCode(codeToIdMap);
                var roundOffId = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
                var roundOffAccount = new Account(
                    roundOffId,
                    companyId,
                    roundOffCode,
                    "Round Off",
                    AccountType.Expense,
                    tenantId)
                {
                    ParentAccountId = expenseRoot.Id,
                    IsGroup = false,
                    AccountSubType = AccountSubType.OperatingExpense,
                    Currency = company?.CurrencyCode ?? "MYR"
                };

                await _accountRepository.InsertAsync(roundOffAccount);
                codeToIdMap[roundOffCode] = roundOffAccount.Id;
                createdAccounts.Add(roundOffAccount);
            }
        }

        // Auto-assign default accounts on company based on created accounts (per ERPNext set_default_accounts & PR #62557)
        if (company != null && _companyRepository != null)
        {
            var leafAccounts = createdAccounts.Where(a => !a.IsGroup).ToList();
            var companyCurrency = company.CurrencyCode ?? "MYR";

            company.DefaultReceivableAccountId = SelectDefaultAccountInCompanyCurrency(
                leafAccounts, companyCurrency, AccountSubType.AccountsReceivable, "Receivable");
            company.DefaultPayableAccountId = SelectDefaultAccountInCompanyCurrency(
                leafAccounts, companyCurrency, AccountSubType.AccountsPayable, "Payable");
            company.DefaultIncomeAccountId = leafAccounts.FirstOrDefault(a => a.AccountType == AccountType.Revenue && (a.AccountName.Contains("Sales", StringComparison.OrdinalIgnoreCase) || a.AccountName.Contains("Revenue", StringComparison.OrdinalIgnoreCase)))?.Id;
            company.DefaultExpenseAccountId = leafAccounts.FirstOrDefault(a => a.AccountType == AccountType.Expense && (a.AccountName.Contains("Cost of Goods", StringComparison.OrdinalIgnoreCase) || a.AccountName.Contains("Operating", StringComparison.OrdinalIgnoreCase)))?.Id;
            company.DefaultTaxPayableAccountId = leafAccounts.FirstOrDefault(a => a.AccountSubType == AccountSubType.TaxPayable || a.AccountName.Contains("SST", StringComparison.OrdinalIgnoreCase))?.Id;
            company.DefaultBankAccountId = leafAccounts.FirstOrDefault(a => a.AccountSubType == AccountSubType.BankAccount || a.AccountName.Contains("Bank", StringComparison.OrdinalIgnoreCase))?.Id;
            company.DefaultInventoryAccountId = leafAccounts.FirstOrDefault(a => a.AccountSubType == AccountSubType.Stock || a.AccountName.Contains("Inventory", StringComparison.OrdinalIgnoreCase))?.Id;
            company.DefaultStockAdjustmentAccountId = leafAccounts.FirstOrDefault(a => a.AccountName.Contains("Stock Adjustment", StringComparison.OrdinalIgnoreCase))?.Id;
            company.StockReceivedButNotBilledAccountId = leafAccounts.FirstOrDefault(a => a.AccountName.Contains("Stock Received But Not Billed", StringComparison.OrdinalIgnoreCase))?.Id;
            company.ExchangeGainLossAccountId = leafAccounts.FirstOrDefault(a => a.AccountName.Contains("Exchange Gain", StringComparison.OrdinalIgnoreCase))?.Id;
            company.BankChargesAccountId = leafAccounts.FirstOrDefault(a => a.AccountName.Contains("Bank Charges", StringComparison.OrdinalIgnoreCase) || a.AccountName.Contains("Bank Fee", StringComparison.OrdinalIgnoreCase))?.Id;
            company.DepreciationExpenseAccountId = leafAccounts.FirstOrDefault(a => a.AccountSubType == AccountSubType.DepreciationExpense || a.AccountName.Contains("Depreciation Expense", StringComparison.OrdinalIgnoreCase))?.Id;
            company.AccumulatedDepreciationAccountId = leafAccounts.FirstOrDefault(a => a.AccountSubType == AccountSubType.AccumulatedDepreciation || a.AccountName.Contains("Accumulated Depreciation", StringComparison.OrdinalIgnoreCase))?.Id;
            company.RoundOffAccountId = leafAccounts.FirstOrDefault(a => a.AccountName.Contains("Round Off", StringComparison.OrdinalIgnoreCase))?.Id;

            await _companyRepository.UpdateAsync(company);
        }

        return createdAccounts.Count;
    }

    /// <summary>
    /// Selects a default Receivable or Payable leaf account matching the company's currency
    /// per ERPNext PR #62557 (<c>chart_of_accounts_importer.py: set_default_accounts</c>),
    /// avoiding selection of foreign-currency Receivable/Payable accounts as company defaults.
    /// </summary>
    public static Guid? SelectDefaultAccountInCompanyCurrency(
        IEnumerable<Account>? leafAccounts,
        string companyCurrency,
        AccountSubType subType,
        string fallbackNameToken)
    {
        if (leafAccounts == null)
        {
            return null;
        }

        var currency = (companyCurrency ?? string.Empty).Trim();
        return leafAccounts
            .FirstOrDefault(a => !a.IsGroup
                && string.Equals((a.Currency ?? string.Empty).Trim(), currency, StringComparison.OrdinalIgnoreCase)
                && (a.AccountSubType == subType
                    || (!string.IsNullOrWhiteSpace(fallbackNameToken)
                        && a.AccountName.Contains(fallbackNameToken, StringComparison.OrdinalIgnoreCase))))
            ?.Id;
    }

    /// <summary>
    /// Creates the standard Malaysian Chart of Accounts template.
    /// Based on ERPNext's verified/standard_chart_of_accounts.py for Malaysia.
    /// </summary>
    public static List<CoaTemplateRow> GetMalaysianTemplate()
    {
        return new List<CoaTemplateRow>
        {
            // Root accounts
            new("1000", "Assets", AccountType.Asset, isGroup: true),
            new("2000", "Liabilities", AccountType.Liability, isGroup: true),
            new("3000", "Equity", AccountType.Equity, isGroup: true),
            new("4000", "Revenue", AccountType.Revenue, isGroup: true),
            new("5000", "Expenses", AccountType.Expense, isGroup: true),

            // Assets - Current
            new("1100", "Current Assets", AccountType.Asset, isGroup: true, parentCode: "1000"),
            new("1110", "Cash and Cash Equivalents", AccountType.Asset, isGroup: true, parentCode: "1100"),
            new("1111", "Petty Cash", AccountType.Asset, parentCode: "1110", subType: AccountSubType.CashAccount),
            new("1112", "Cash at Bank", AccountType.Asset, parentCode: "1110", subType: AccountSubType.BankAccount),
            new("1120", "Bank Accounts", AccountType.Asset, isGroup: true, parentCode: "1100"),
            new("1121", "Maybank Current Account", AccountType.Asset, parentCode: "1120", subType: AccountSubType.BankAccount),
            new("1130", "Accounts Receivable", AccountType.Asset, parentCode: "1100", subType: AccountSubType.AccountsReceivable),
            new("1140", "Inventory", AccountType.Asset, parentCode: "1100", subType: AccountSubType.Stock),
            new("1150", "Prepaid Expenses", AccountType.Asset, parentCode: "1100"),
            new("1160", "Stock Received But Not Billed", AccountType.Asset, parentCode: "1100"),
            new("1170", "Assets Received But Not Billed", AccountType.Asset, parentCode: "1100"),

            // Assets - Non-Current
            new("1200", "Non-Current Assets", AccountType.Asset, isGroup: true, parentCode: "1000"),
            new("1210", "Property, Plant & Equipment", AccountType.Asset, isGroup: true, parentCode: "1200"),
            new("1211", "Office Equipment", AccountType.Asset, parentCode: "1210", subType: AccountSubType.FixedAsset),
            new("1212", "Computer Equipment", AccountType.Asset, parentCode: "1210", subType: AccountSubType.FixedAsset),
            new("1213", "Motor Vehicles", AccountType.Asset, parentCode: "1210", subType: AccountSubType.FixedAsset),
            new("1220", "Accumulated Depreciation", AccountType.Asset, parentCode: "1200", subType: AccountSubType.AccumulatedDepreciation),
            new("1230", "Capital Work in Progress", AccountType.Asset, parentCode: "1200", subType: AccountSubType.CapitalWorkInProgress),

            // Liabilities - Current
            new("2100", "Current Liabilities", AccountType.Liability, isGroup: true, parentCode: "2000"),
            new("2110", "Accounts Payable", AccountType.Liability, parentCode: "2100", subType: AccountSubType.AccountsPayable),
            new("2120", "SST Payable", AccountType.Liability, parentCode: "2100", subType: AccountSubType.TaxPayable),
            new("2130", "Accrued Expenses", AccountType.Liability, parentCode: "2100"),
            new("2140", "Short-Term Loans", AccountType.Liability, parentCode: "2100"),
            new("2150", "Net Salary Payable", AccountType.Liability, parentCode: "2100"),
            new("2160", "EPF Payable", AccountType.Liability, parentCode: "2100", subType: AccountSubType.TaxPayable),
            new("2170", "SOCSO Payable", AccountType.Liability, parentCode: "2100", subType: AccountSubType.TaxPayable),
            new("2180", "EIS Payable", AccountType.Liability, parentCode: "2100", subType: AccountSubType.TaxPayable),
            new("2190", "PCB/MTD Payable", AccountType.Liability, parentCode: "2100", subType: AccountSubType.TaxPayable),

            // Liabilities - Non-Current
            new("2200", "Non-Current Liabilities", AccountType.Liability, isGroup: true, parentCode: "2000"),
            new("2210", "Long-Term Loans", AccountType.Liability, parentCode: "2200"),

            // Equity
            new("3100", "Share Capital", AccountType.Equity, parentCode: "3000", subType: AccountSubType.ShareCapital),
            new("3200", "Retained Earnings", AccountType.Equity, parentCode: "3000", subType: AccountSubType.RetainedEarnings),
            new("3300", "Current Year Profit/Loss", AccountType.Equity, parentCode: "3000"),

            // Revenue
            new("4100", "Sales Revenue", AccountType.Revenue, parentCode: "4000"),
            new("4200", "Service Revenue", AccountType.Revenue, parentCode: "4000"),
            new("4300", "Other Income", AccountType.Revenue, parentCode: "4000"),
            new("4900", "Exchange Gain/Loss", AccountType.Revenue, parentCode: "4000"),

            // Expenses
            new("5100", "Cost of Goods Sold", AccountType.Expense, parentCode: "5000"),
            new("5200", "Operating Expenses", AccountType.Expense, isGroup: true, parentCode: "5000"),
            new("5210", "Salary & Wages", AccountType.Expense, parentCode: "5200"),
            new("5220", "Employer EPF Contribution", AccountType.Expense, parentCode: "5200"),
            new("5230", "Employer SOCSO Contribution", AccountType.Expense, parentCode: "5200"),
            new("5240", "Employer EIS Contribution", AccountType.Expense, parentCode: "5200"),
            new("5250", "Rent Expense", AccountType.Expense, parentCode: "5200"),
            new("5260", "Utilities", AccountType.Expense, parentCode: "5200"),
            new("5270", "Office Supplies", AccountType.Expense, parentCode: "5200"),
            new("5280", "Professional Fees", AccountType.Expense, parentCode: "5200"),
            new("5290", "Marketing & Advertising", AccountType.Expense, parentCode: "5200"),
            new("5300", "Travel & Transport", AccountType.Expense, parentCode: "5200"),
            new("5400", "Insurance", AccountType.Expense, parentCode: "5200"),
            new("5500", "Depreciation Expense", AccountType.Expense, parentCode: "5000"),
            new("5600", "Stock Adjustment", AccountType.Expense, parentCode: "5000"),
            new("5700", "Write-Off", AccountType.Expense, parentCode: "5000"),
            new("5800", "Round Off", AccountType.Expense, parentCode: "5000"),
        };
    }

    /// <summary>
    /// Creates the standard United States Chart of Accounts template.
    /// Loaded from verified us_chart_of_accounts.json (ERPNext PR #57279 / commit 6369f7fd5a).
    /// </summary>
    public static List<CoaTemplateRow> GetUsTemplate()
    {
        var assembly = typeof(ChartOfAccountsImportService).Assembly;
        var resourceName = "MyERP.Accounting.ChartOfAccounts.Templates.us_chart_of_accounts.json";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        return ChartOfAccountsTemplateParser.Parse(reader.ReadToEnd());
    }

    /// <summary>
    /// Gets a Chart of Accounts template for the specified ISO country code.
    /// </summary>
    public static List<CoaTemplateRow> GetTemplateByCountry(string countryCode)
    {
        if (string.Equals(countryCode, "my", StringComparison.OrdinalIgnoreCase))
            return GetMalaysianTemplate();

        if (string.Equals(countryCode, "us", StringComparison.OrdinalIgnoreCase))
            return GetUsTemplate();

        var assembly = typeof(ChartOfAccountsImportService).Assembly;
        var resourceName = $"MyERP.Accounting.ChartOfAccounts.Templates.{countryCode.ToLowerInvariant()}_chart_of_accounts.json";
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream != null)
        {
            using var reader = new StreamReader(stream);
            return ChartOfAccountsTemplateParser.Parse(reader.ReadToEnd());
        }

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("detail", $"Chart of Accounts template for country '{countryCode}' not found.");
    }

    /// <summary>
    /// Validates that root accounts cover all 5 accounting root types (Asset, Liability, Equity, Revenue, Expense).
    /// Maps to ERPNext chart_of_accounts_importer validate_missing_roots.
    /// </summary>
    public static void ValidateRootTypes(IReadOnlyList<CoaTemplateRow> rows)
    {
        var rootTypesPresent = rows
            .Where(r => string.IsNullOrWhiteSpace(r.ParentCode))
            .Select(r => r.AccountType)
            .ToHashSet();

        var missing = Enum.GetValues<AccountType>()
            .Where(t => !rootTypesPresent.Contains(t))
            .Select(t => t.ToString())
            .ToList();

        if (missing.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Please add root accounts for the following types: {string.Join(", ", missing)}");
        }
    }

    /// <summary>
    /// Validates that accounts for mandatory account types are present in the template.
    /// Per ERPNext PR #62153 / commit 9c9b82f7bb: requires Bank, Cash, Receivable, Payable, Stock, Fixed Asset, Cost of Goods Sold, Depreciation, Stock Adjustment.
    /// </summary>
    public static void ValidateMandatoryAccountTypes(IReadOnlyList<CoaTemplateRow> rows)
    {
        var missing = new List<string>();

        bool hasBank = rows.Any(r => r.SubType == AccountSubType.BankAccount || r.AccountName.Contains("Bank", StringComparison.OrdinalIgnoreCase));
        if (!hasBank) missing.Add("Bank");

        bool hasCash = rows.Any(r => r.SubType == AccountSubType.CashAccount || r.AccountName.Contains("Cash", StringComparison.OrdinalIgnoreCase));
        if (!hasCash) missing.Add("Cash");

        bool hasReceivable = rows.Any(r => r.SubType == AccountSubType.AccountsReceivable || r.AccountName.Contains("Receivable", StringComparison.OrdinalIgnoreCase));
        if (!hasReceivable) missing.Add("Receivable");

        bool hasPayable = rows.Any(r => r.SubType == AccountSubType.AccountsPayable || r.AccountName.Contains("Payable", StringComparison.OrdinalIgnoreCase));
        if (!hasPayable) missing.Add("Payable");

        bool hasStock = rows.Any(r => r.SubType == AccountSubType.Stock || r.AccountName.Contains("Stock", StringComparison.OrdinalIgnoreCase) || r.AccountName.Contains("Inventory", StringComparison.OrdinalIgnoreCase));
        if (!hasStock) missing.Add("Stock");

        bool hasFixedAsset = rows.Any(r => r.SubType == AccountSubType.FixedAsset || r.AccountName.Contains("Fixed Asset", StringComparison.OrdinalIgnoreCase) || r.AccountName.Contains("Equipment", StringComparison.OrdinalIgnoreCase) || r.AccountName.Contains("Property", StringComparison.OrdinalIgnoreCase));
        if (!hasFixedAsset) missing.Add("Fixed Asset");

        bool hasCogs = rows.Any(r => r.SubType == AccountSubType.CostOfGoodsSold || r.AccountName.Contains("Cost of Goods", StringComparison.OrdinalIgnoreCase));
        if (!hasCogs) missing.Add("Cost of Goods Sold");

        bool hasDepreciation = rows.Any(r => r.SubType == AccountSubType.DepreciationExpense || r.SubType == AccountSubType.AccumulatedDepreciation || r.AccountName.Contains("Depreciation", StringComparison.OrdinalIgnoreCase));
        if (!hasDepreciation) missing.Add("Depreciation");

        bool hasStockAdjustment = rows.Any(r => r.AccountName.Contains("Stock Adjustment", StringComparison.OrdinalIgnoreCase));
        if (!hasStockAdjustment) missing.Add("Stock Adjustment");

        if (missing.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Please add accounts for the following Account Types: {string.Join(", ", missing)}");
        }
    }

    /// <summary>
    /// Topological sort: parents before children based on ParentCode chain.
    /// </summary>
    private static List<CoaTemplateRow> TopologicalSort(IReadOnlyList<CoaTemplateRow> rows)
    {
        var result = new List<CoaTemplateRow>();
        var processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var codeToRow = rows.ToDictionary(r => r.AccountCode, StringComparer.OrdinalIgnoreCase);

        void Visit(CoaTemplateRow row)
        {
            if (processed.Contains(row.AccountCode)) return;

            // Per ERPNext PR #62153 (commit 36ddeb4f5e): detect circular reference
            if (visiting.Contains(row.AccountCode))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Circular reference found for account '{row.AccountCode}' ({row.AccountName}).");
            }

            visiting.Add(row.AccountCode);

            // Process parent first if it exists
            if (!string.IsNullOrWhiteSpace(row.ParentCode))
            {
                if (!codeToRow.TryGetValue(row.ParentCode, out var parent))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"The parent account '{row.ParentCode}' does not exist in the uploaded template.");
                }
                Visit(parent);
            }

            visiting.Remove(row.AccountCode);
            processed.Add(row.AccountCode);
            result.Add(row);
        }

        foreach (var row in rows)
            Visit(row);

        return result;
    }

    private static string GenerateUniqueRoundOffCode(Dictionary<string, Guid> existingCodes)
    {
        if (!existingCodes.ContainsKey("5800"))
            return "5800";

        var suffix = 1;
        while (existingCodes.ContainsKey($"5800-{suffix}"))
            suffix++;
        return $"5800-{suffix}";
    }

    /// <summary>
    /// Builds an imported Chart of Accounts parent-to-children forest in O(N), placing each account once
    /// while detecting self-parent and multi-node circular references per ERPNext PR #72115
    /// (<c>chart_of_accounts_importer.py: build_forest</c>).
    /// </summary>
    public static Dictionary<string, List<string>> BuildAccountForestOnce(
        IReadOnlyList<CoaTemplateRow>? rows)
    {
        var childrenByParent = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (rows == null || rows.Count == 0)
        {
            return childrenByParent;
        }

        var parentByCode = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            parentByCode[row.AccountCode] = string.IsNullOrWhiteSpace(row.ParentCode) ? null : row.ParentCode.Trim();
        }

        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string RootKey = "";

        foreach (var row in rows)
        {
            var path = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? current = row.AccountCode;

            while (!string.IsNullOrEmpty(current) && !placed.Contains(current))
            {
                if (!seen.Add(current))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("accountCode", current)
                        .WithData("detail", $"Circular reference found for account {current}.");
                }

                path.Add(current);
                if (!parentByCode.TryGetValue(current, out var parent))
                {
                    break;
                }

                if (!string.IsNullOrEmpty(parent) && string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("accountCode", current)
                        .WithData("detail", $"Circular reference found for account {current}.");
                }

                current = parent;
            }

            for (int i = path.Count - 1; i >= 0; i--)
            {
                var node = path[i];
                var parent = parentByCode.TryGetValue(node, out var p) && !string.IsNullOrEmpty(p) && placed.Contains(p)
                    ? p
                    : RootKey;

                if (!childrenByParent.TryGetValue(parent, out var siblings))
                {
                    siblings = new List<string>();
                    childrenByParent[parent] = siblings;
                }

                siblings.Add(node);
                placed.Add(node);
            }
        }

        return childrenByParent;
    }

    /// <summary>
    /// Rebuilds NestedSet (<c>Lft</c>/<c>Rgt</c>) boundaries ONLY for <paramref name="targetCompanyId"/>,
    /// starting at <c>max(other companies' Rgt) + 1</c> (or <c>1</c> when no other company accounts exist)
    /// and leaving all other companies' nodes untouched per ERPNext PR #71365
    /// (<c>chart_of_accounts.py: rebuild_company_accounts_tree</c>).
    /// </summary>
    public static IReadOnlyList<AccountNestedSetNode> RebuildCompanyAccountsTree(
        Guid targetCompanyId,
        IReadOnlyList<AccountNestedSetNode>? allAccounts)
    {
        if (allAccounts == null || allAccounts.Count == 0)
        {
            return Array.Empty<AccountNestedSetNode>();
        }

        var lastOtherRgt = allAccounts
            .Where(a => a.CompanyId != targetCompanyId)
            .Select(a => a.Rgt)
            .DefaultIfEmpty(0)
            .Max();

        var nextLeft = lastOtherRgt + 1;

        var targetAccounts = allAccounts.Where(a => a.CompanyId == targetCompanyId).ToList();
        var targetIds = targetAccounts.Select(a => a.Id).ToHashSet();
        var childrenByParent = new Dictionary<Guid, List<AccountNestedSetNode>>();
        var roots = new List<AccountNestedSetNode>();

        foreach (var account in targetAccounts)
        {
            if (account.ParentAccountId.HasValue && targetIds.Contains(account.ParentAccountId.Value))
            {
                if (!childrenByParent.TryGetValue(account.ParentAccountId.Value, out var children))
                {
                    children = new List<AccountNestedSetNode>();
                    childrenByParent[account.ParentAccountId.Value] = children;
                }
                children.Add(account);
            }
            else
            {
                roots.Add(account);
            }
        }

        roots.Sort((a, b) => string.Compare(a.AccountName, b.AccountName, StringComparison.Ordinal));
        foreach (var children in childrenByParent.Values)
        {
            children.Sort((a, b) => string.Compare(a.AccountName, b.AccountName, StringComparison.Ordinal));
        }

        var updatedBounds = new Dictionary<Guid, (int Lft, int Rgt)>();

        void RebuildNode(AccountNestedSetNode node)
        {
            var lft = nextLeft++;
            if (childrenByParent.TryGetValue(node.Id, out var children))
            {
                foreach (var child in children)
                {
                    RebuildNode(child);
                }
            }
            var rgt = nextLeft++;
            updatedBounds[node.Id] = (lft, rgt);
        }

        foreach (var root in roots)
        {
            RebuildNode(root);
        }

        return allAccounts
            .Select(a => updatedBounds.TryGetValue(a.Id, out var bounds)
                ? a with { Lft = bounds.Lft, Rgt = bounds.Rgt }
                : a)
            .ToList();
    }
}

/// <summary>
/// Lightweight account node used for company-scoped NestedSet tree rebuilds (ERPNext PR #71365).
/// </summary>
public readonly record struct AccountNestedSetNode(
    Guid Id,
    Guid CompanyId,
    string AccountName,
    Guid? ParentAccountId,
    int Lft,
    int Rgt);

/// <summary>
/// A single row in a Chart of Accounts import template.
/// </summary>
public record CoaTemplateRow(
    string AccountCode,
    string AccountName,
    AccountType AccountType,
    bool IsGroup = false,
    string? ParentCode = null,
    AccountSubType? SubType = null,
    BalanceDirection? BalanceMustBe = null,
    string? Currency = null)
{
    // Convenience: allow setting AccountSubType via constructor alias
    public AccountSubType? AccountSubType => SubType;

    public CoaTemplateRow(string code, string name, AccountType type, bool isGroup = false, string? parentCode = null, AccountSubType? subType = null)
        : this(code, name, type, isGroup, parentCode, subType, null, null) { }
}
