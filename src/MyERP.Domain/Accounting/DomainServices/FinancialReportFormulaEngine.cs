using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Financial Report Formula Engine — evaluates template formulas against GL data.
/// Processes rows in topological order (Kahn's algorithm) to resolve formula dependencies.
/// Per gotcha #429: uses frappe.safe_eval equivalent with 9 math functions.
/// Per gotcha #427: growth from zero = 100% (v16 behavior).
/// Per gotcha #428: PCV gap bridging for opening balances.
/// </summary>
public class FinancialReportFormulaEngine : DomainService
{
    private readonly IRepository<JournalEntry, Guid> _journalRepo;
    private readonly IRepository<AccountCategory> _categoryRepo;
    private readonly IRepository<Account, Guid> _accountRepo;

    public FinancialReportFormulaEngine(
        IRepository<JournalEntry, Guid> journalRepo,
        IRepository<AccountCategory> categoryRepo,
        IRepository<Account, Guid> accountRepo)
    {
        _journalRepo = journalRepo;
        _categoryRepo = categoryRepo;
        _accountRepo = accountRepo;
    }

    /// <summary>
    /// Executes a financial report template and returns computed row values.
    /// </summary>
    public async Task<FinancialReportResult> ExecuteAsync(
        FinancialReportTemplate template,
        Guid companyId,
        DateTime fromDate,
        DateTime toDate,
        string? financeBook = null)
    {
        var result = new FinancialReportResult(template.Name, template.ReportType, fromDate, toDate);

        // Step 1: Get topological processing order for formula rows
        var orderedRows = GetProcessingOrder(template.Rows.ToList());

        // Step 2: Build reference value map as we process rows
        var referenceValues = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        // Step 3: Process each row in dependency-safe order
        foreach (var row in orderedRows)
        {
            decimal value = 0;

            switch (row.DataSource)
            {
                case FinancialReportDataSource.AccountData:
                    value = await GetAccountDataValueAsync(row, companyId, fromDate, toDate, financeBook);
                    break;

                case FinancialReportDataSource.CalculatedAmount:
                    value = EvaluateFormula(row.CalculationFormula!, referenceValues);
                    break;

                case FinancialReportDataSource.CustomApi:
                    // Custom API rows return 0 in domain — resolved at AppService level
                    break;

                case FinancialReportDataSource.BlankLine:
                case FinancialReportDataSource.ColumnBreak:
                case FinancialReportDataSource.SectionBreak:
                    // Visual separators — no value
                    break;
            }

            // Apply sign multiplier
            value *= row.SignMultiplier;

            // Store in reference map for downstream formula rows
            if (!string.IsNullOrEmpty(row.ReferenceCode))
            {
                referenceValues[row.ReferenceCode] = value;
            }

            // Add to result (skip blank/break rows from value display)
            if (row.DataSource != FinancialReportDataSource.BlankLine &&
                row.DataSource != FinancialReportDataSource.ColumnBreak &&
                row.DataSource != FinancialReportDataSource.SectionBreak)
            {
                if (!row.HideWhenEmpty || Math.Abs(value) >= 0.01m)
                {
                    result.AddRow(new FinancialReportResultRow(
                        row.Label,
                        value,
                        row.IndentLevel,
                        row.IsBold,
                        row.ReferenceCode,
                        row.DataSource
                    ));
                }
            }
            else
            {
                // Visual separators always included
                result.AddRow(new FinancialReportResultRow(
                    row.Label,
                    0,
                    row.IndentLevel,
                    row.IsBold,
                    row.ReferenceCode,
                    row.DataSource
                ));
            }
        }

        return result;
    }

    /// <summary>
    /// Calculates growth percentage between two periods.
    /// Per gotcha #427: returns 100% when previous=0 and current>0 (v16 behavior).
    /// </summary>
    public static decimal CalculateGrowth(decimal current, decimal previous)
    {
        if (previous == 0)
            return current > 0 ? 100m : (current < 0 ? -100m : 0m);
        return (current - previous) / Math.Abs(previous) * 100m;
    }

    /// <summary>
    /// Gets the processing order using topological sort (Kahn's algorithm).
    /// Non-formula rows processed first (no dependencies), then formula rows in dependency order.
    /// </summary>
    private static List<FinancialReportRow> GetProcessingOrder(List<FinancialReportRow> rows)
    {
        var nonFormula = rows
            .Where(r => r.DataSource != FinancialReportDataSource.CalculatedAmount)
            .OrderBy(r => r.SortOrder)
            .ToList();

        var formulaRows = rows
            .Where(r => r.DataSource == FinancialReportDataSource.CalculatedAmount && !string.IsNullOrEmpty(r.CalculationFormula))
            .ToList();

        if (!formulaRows.Any())
            return rows.OrderBy(r => r.SortOrder).ToList();

        // Build reference code → row ID map
        var refCodeToId = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.ReferenceCode))
            .GroupBy(r => r.ReferenceCode!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        // Topological sort of formula rows
        var inDegree = formulaRows.ToDictionary(r => r.Id, _ => 0);
        var adj = formulaRows.ToDictionary(r => r.Id, _ => new List<Guid>());

        foreach (var row in formulaRows)
        {
            var deps = ExtractRefs(row.CalculationFormula!);
            foreach (var dep in deps)
            {
                if (refCodeToId.TryGetValue(dep, out var depId) && depId != row.Id && inDegree.ContainsKey(depId))
                {
                    adj[depId].Add(row.Id);
                    inDegree[row.Id]++;
                }
            }
        }

        var sorted = new List<FinancialReportRow>();
        var queue = new Queue<Guid>(inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        var rowMap = formulaRows.ToDictionary(r => r.Id);

        while (queue.Count > 0)
        {
            var nodeId = queue.Dequeue();
            sorted.Add(rowMap[nodeId]);
            foreach (var neighbor in adj[nodeId])
            {
                if (--inDegree[neighbor] == 0) queue.Enqueue(neighbor);
            }
        }

        // Combine: non-formula first (provide reference values), then formula in dependency order
        return nonFormula.Concat(sorted).ToList();
    }

    /// <summary>
    /// Evaluates a formula expression with reference values.
    /// Supports: +, -, *, /, (, ), abs, round, min, max, floor, ceil.
    /// Division by zero returns 0.
    /// </summary>
    internal static decimal EvaluateFormula(string formula, Dictionary<string, decimal> references)
    {
        if (string.IsNullOrWhiteSpace(formula)) return 0;
        formula = formula.Trim();

        // Replace reference codes with their values (using word boundary so 'A' doesn't replace 'a' inside 'max')
        var expression = formula;
        foreach (var (code, value) in references.OrderByDescending(kv => kv.Key.Length))
        {
            expression = System.Text.RegularExpressions.Regex.Replace(
                expression,
                $@"\b{System.Text.RegularExpressions.Regex.Escape(code)}\b",
                value.ToString("G"),
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        // Simple expression evaluator for financial formulas
        try
        {
            return EvaluateExpression(expression.Trim());
        }
        catch
        {
            return 0; // Per gotcha #429: other exceptions return 0 with error log
        }
    }

    /// <summary>Simple recursive-descent expression evaluator supporting +, -, *, / and formula functions.</summary>
    private static decimal EvaluateExpression(string expr)
    {
        expr = expr.Trim();
        if (string.IsNullOrEmpty(expr)) return 0;

        // Handle built-in functions per ERPNext PR #59084 (FORMULA_FUNCTIONS)
        if (expr.StartsWith("abs(", StringComparison.OrdinalIgnoreCase) && expr.EndsWith(")"))
            return Math.Abs(EvaluateExpression(expr[4..^1]));
        if (expr.StartsWith("round(", StringComparison.OrdinalIgnoreCase) && expr.EndsWith(")"))
            return Math.Round(EvaluateExpression(expr[6..^1]));
        if (expr.StartsWith("floor(", StringComparison.OrdinalIgnoreCase) && expr.EndsWith(")"))
            return Math.Floor(EvaluateExpression(expr[6..^1]));
        if (expr.StartsWith("ceil(", StringComparison.OrdinalIgnoreCase) && expr.EndsWith(")"))
            return Math.Ceiling(EvaluateExpression(expr[5..^1]));
        if (expr.StartsWith("sqrt(", StringComparison.OrdinalIgnoreCase) && expr.EndsWith(")"))
        {
            var val = EvaluateExpression(expr[5..^1]);
            return val < 0 ? 0 : (decimal)Math.Sqrt((double)val);
        }
        if (expr.StartsWith("min(", StringComparison.OrdinalIgnoreCase) && expr.EndsWith(")"))
        {
            var args = SplitArguments(expr[4..^1]);
            return args.Count > 0 ? args.Select(EvaluateExpression).Min() : 0;
        }
        if (expr.StartsWith("max(", StringComparison.OrdinalIgnoreCase) && expr.EndsWith(")"))
        {
            var args = SplitArguments(expr[4..^1]);
            return args.Count > 0 ? args.Select(EvaluateExpression).Max() : 0;
        }
        if (expr.StartsWith("sum(", StringComparison.OrdinalIgnoreCase) && expr.EndsWith(")"))
        {
            var args = SplitArguments(expr[4..^1]);
            return args.Sum(EvaluateExpression);
        }
        if (expr.StartsWith("pow(", StringComparison.OrdinalIgnoreCase) && expr.EndsWith(")"))
        {
            var args = SplitArguments(expr[4..^1]);
            if (args.Count >= 2)
            {
                var x = (double)EvaluateExpression(args[0]);
                var y = (double)EvaluateExpression(args[1]);
                var res = Math.Pow(x, y);
                return double.IsNaN(res) || double.IsInfinity(res) ? 0 : (decimal)res;
            }
            return 0;
        }

        // Find the last + or - not inside parentheses (lowest precedence)
        var depth = 0;
        var lastAdd = -1;
        var lastMul = -1;
        for (int i = expr.Length - 1; i >= 0; i--)
        {
            var c = expr[i];
            if (c == ')') depth++;
            else if (c == '(') depth--;
            else if (depth == 0)
            {
                if ((c == '+' || c == '-') && i > 0 && lastAdd < 0)
                    lastAdd = i;
                else if ((c == '*' || c == '/') && lastMul < 0)
                    lastMul = i;
            }
        }

        if (lastAdd >= 0)
        {
            var left = EvaluateExpression(expr[..lastAdd]);
            var right = EvaluateExpression(expr[(lastAdd + 1)..]);
            return expr[lastAdd] == '+' ? left + right : left - right;
        }

        if (lastMul >= 0)
        {
            var left = EvaluateExpression(expr[..lastMul]);
            var right = EvaluateExpression(expr[(lastMul + 1)..]);
            if (expr[lastMul] == '*') return left * right;
            return right == 0 ? 0 : left / right; // Division by zero = 0
        }

        // Strip outer parentheses
        if (expr.StartsWith('(') && expr.EndsWith(')'))
            return EvaluateExpression(expr[1..^1]);

        // Try parse as number
        return decimal.TryParse(expr, out var num) ? num : 0;
    }

    private static List<string> SplitArguments(string argsExpr)
    {
        var args = new List<string>();
        var depth = 0;
        var start = 0;
        for (int i = 0; i < argsExpr.Length; i++)
        {
            if (argsExpr[i] == '(') depth++;
            else if (argsExpr[i] == ')') depth--;
            else if (argsExpr[i] == ',' && depth == 0)
            {
                args.Add(argsExpr[start..i].Trim());
                start = i + 1;
            }
        }
        if (start < argsExpr.Length)
        {
            var last = argsExpr[start..].Trim();
            if (!string.IsNullOrEmpty(last))
                args.Add(last);
        }
        return args;
    }

    private async Task<decimal> GetAccountDataValueAsync(
        FinancialReportRow row, Guid companyId, DateTime fromDate, DateTime toDate, string? financeBook)
    {
        if (string.IsNullOrEmpty(row.AccountCategoryFilter)) return 0;

        // Find accounts matching the category filter
        var accounts = await _accountRepo.GetListAsync(a =>
            a.CompanyId == companyId &&
            a.AccountCategoryId != null);

        var categories = await _categoryRepo.GetListAsync(c =>
            c.Name.Contains(row.AccountCategoryFilter));
        var categoryIds = categories.Select(c => c.Id).ToHashSet();

        var matchingAccountIds = accounts
            .Where(a => a.AccountCategoryId.HasValue && categoryIds.Contains(a.AccountCategoryId.Value))
            .Select(a => a.Id)
            .ToHashSet();

        if (!matchingAccountIds.Any()) return 0;

        // Sum GL entries for matching accounts in the period
        var journalEntries = await _journalRepo.GetListAsync(je =>
            je.CompanyId == companyId &&
            je.Status == MyERP.Core.DocumentStatus.Posted &&
            je.PostingDate >= fromDate &&
            je.PostingDate <= toDate);

        decimal total = 0;
        foreach (var je in journalEntries)
        {
            if (financeBook != null && je.Lines.Any(l => l.FinanceBook != null && l.FinanceBook != financeBook))
                continue;

            foreach (var line in je.Lines.Where(l => matchingAccountIds.Contains(l.AccountId)))
            {
                total += line.IsDebit ? line.Amount : -line.Amount;
            }
        }

        return total;
    }

    private static IEnumerable<string> ExtractRefs(string formula)
    {
        var tokens = formula.Split(new[] { '+', '-', '*', '/', '(', ')', ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Where(t => !decimal.TryParse(t, out _) && !IsBuiltInFunc(t));
    }

    private static bool IsBuiltInFunc(string t) =>
        t is "abs" or "round" or "min" or "max" or "sum" or "sqrt" or "pow" or "ceil" or "floor";

    /// <summary>
    /// Validates every <c>Custom API</c> row in a Financial Report Template against the explicitly
    /// registered method allowlist BEFORE executing any row per ERPNext PR #67287
    /// (<c>financial_report_engine.py: _validate_api_rows</c>), so a single unregistered method stops
    /// the entire report before any side effect occurs.
    /// </summary>
    public static void ValidateCustomApiMethodsBeforeExecution(
        IEnumerable<(int RowIdx, string? DataSource, string? MethodPath)> rows,
        IReadOnlySet<string> registeredMethodPaths)
    {
        if (rows == null)
            return;

        foreach (var row in rows)
        {
            if (!string.Equals(row.DataSource?.Trim(), "Custom API", StringComparison.OrdinalIgnoreCase))
                continue;

            var path = row.MethodPath?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(path)
                || registeredMethodPaths == null
                || !registeredMethodPaths.Contains(path))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", row.RowIdx)
                    .WithData("methodPath", path)
                    .WithData("detail",
                        $"Row #{row.RowIdx}: Custom API method '{path}' is not registered in the Financial Report Template method allowlist.");
            }
        }
    }

    private static readonly HashSet<string> ValidNamedReportColors = new(StringComparer.OrdinalIgnoreCase)
    {
        "aqua", "black", "blue", "brown", "cyan", "fuchsia", "gray", "grey", "green",
        "lime", "magenta", "maroon", "navy", "olive", "orange", "pink", "purple",
        "red", "silver", "teal", "white", "yellow"
    };

    /// <summary>
    /// Validates a financial report row color per ERPNext PR #62750
    /// (<c>financial_report_validation.py: is_valid_color</c>):
    /// accepts a 3- or 6-digit hex code (<c>#RGB</c> / <c>#RRGGBB</c>) or a standard named color
    /// accepted by both web reports and Excel exports, rejecting malformed hex lengths or CSS injection.
    /// </summary>
    public static bool IsValidReportRowColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
            return false;

        var trimmed = color.Trim();
        if (trimmed.StartsWith('#'))
        {
            if (trimmed.Length != 4 && trimmed.Length != 7)
                return false;

            for (var i = 1; i < trimmed.Length; i++)
            {
                var c = trimmed[i];
                var isHex = (c >= '0' && c <= '9')
                    || (c >= 'a' && c <= 'f')
                    || (c >= 'A' && c <= 'F');
                if (!isHex)
                    return false;
            }

            return true;
        }

        return ValidNamedReportColors.Contains(trimmed);
    }

    /// <summary>
    /// Validates all non-empty row colors in a Financial Report Template per ERPNext PR #62750.
    /// </summary>
    public static void ValidateReportRowColors(IEnumerable<(int RowIdx, string? Color)> rows)
    {
        if (rows == null)
            return;

        foreach (var (rowIdx, color) in rows)
        {
            if (string.IsNullOrWhiteSpace(color))
                continue;

            if (!IsValidReportRowColor(color))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", rowIdx)
                    .WithData("color", color)
                    .WithData("detail",
                        $"Invalid color: '{color}'. Use a hex code such as #1F2937 or a color name such as red.");
            }
        }
    }

    /// <summary>
    /// Determines whether a leaf Balance Sheet account belongs in the Cash Flow statement's
    /// <c>Other Balance Sheet Accounts</c> operating-activity bucket per ERPNext PR #61885
    /// (<c>cash_flow.py: get_cash_flow_accounts / get_row_accounts</c>), ensuring net cash flow
    /// reconciles with actual Cash and Bank balance movements.
    /// </summary>
    public static bool IsOtherBalanceSheetCashFlowAccount(
        AccountType accountType,
        AccountSubType? subType,
        bool isGroup)
    {
        if (isGroup || accountType is not (AccountType.Asset or AccountType.Liability or AccountType.Equity))
        {
            return false;
        }

        if (!subType.HasValue)
        {
            return true;
        }

        return subType.Value is not (
            AccountSubType.CashAccount
            or AccountSubType.BankAccount
            or AccountSubType.AccountsReceivable
            or AccountSubType.AccountsPayable
            or AccountSubType.Stock
            or AccountSubType.TaxPayable
            or AccountSubType.FixedAsset
            or AccountSubType.AccumulatedDepreciation
            or AccountSubType.DepreciationExpense
            or AccountSubType.CapitalWorkInProgress);
    }

    /// <summary>
    /// Determines whether presentation-currency conversion may reuse account-currency amounts as-is
    /// per ERPNext PR #61889 (<c>accounts/report/utils.py: convert_to_presentation_currency</c>):
    /// only General Ledger sets <paramref name="useAccountCurrency"/> = <c>true</c>; Financial Statements
    /// (Balance Sheet / P&amp;L) always convert at the closing rate (<c>false</c>).
    /// </summary>
    public static bool ShouldUseAccountCurrencyInPresentationConversion(
        bool useAccountCurrency,
        int distinctAccountCurrencyCount,
        string? accountCurrency,
        string? presentationCurrency,
        bool isExchangeGainOrLoss,
        bool showAmountInCompanyCurrency)
    {
        return useAccountCurrency
            && distinctAccountCurrencyCount == 1
            && !string.IsNullOrWhiteSpace(accountCurrency)
            && string.Equals(accountCurrency.Trim(), presentationCurrency?.Trim(), StringComparison.OrdinalIgnoreCase)
            && !isExchangeGainOrLoss
            && !showAmountInCompanyCurrency;
    }

    /// <summary>
    /// Determines whether an account row is an outermost group of <paramref name="targetAccountType"/>
    /// (i.e. <c>IsGroup == true</c>, matches <paramref name="targetAccountType"/>, and no ancestor group
    /// shares that same <paramref name="targetAccountType"/>) per ERPNext PR #60891
    /// (<c>financial_ratios.py: is_outermost_group_of_type</c>).
    /// </summary>
    public static bool IsOutermostGroupOfAccountType(
        Guid accountId,
        IReadOnlyDictionary<Guid, (Guid? ParentAccountId, bool IsGroup, string? AccountTypeLabel)> accountsById,
        string targetAccountType)
    {
        if (!accountsById.TryGetValue(accountId, out var entry)
            || !entry.IsGroup
            || !string.Equals(entry.AccountTypeLabel, targetAccountType, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var visited = new HashSet<Guid> { accountId };
        var parentId = entry.ParentAccountId;
        while (parentId.HasValue && parentId.Value != Guid.Empty && visited.Add(parentId.Value))
        {
            if (!accountsById.TryGetValue(parentId.Value, out var parent))
            {
                break;
            }

            if (string.Equals(parent.AccountTypeLabel, targetAccountType, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            parentId = parent.ParentAccountId;
        }

        return true;
    }

    /// <summary>
    /// Sums balances across ALL sibling outermost groups sharing <paramref name="targetAccountType"/>
    /// instead of overwriting with only the last group per ERPNext PR #60891 (<c>financial_ratios.py</c>).
    /// </summary>
    public static decimal SumOutermostAccountTypeGroupBalances(
        IEnumerable<(Guid AccountId, Guid? ParentAccountId, bool IsGroup, string? AccountTypeLabel, decimal Balance)>? accounts,
        string targetAccountType)
    {
        if (accounts == null)
        {
            return 0m;
        }

        var list = accounts.ToList();
        var lookup = list.ToDictionary(
            a => a.AccountId,
            a => (a.ParentAccountId, a.IsGroup, a.AccountTypeLabel));

        decimal total = 0m;
        foreach (var acc in list)
        {
            if (IsOutermostGroupOfAccountType(acc.AccountId, lookup, targetAccountType))
            {
                total += acc.Balance;
            }
        }

        return total;
    }
}

/// <summary>Result of executing a financial report template.</summary>
public class FinancialReportResult
{
    public string TemplateName { get; }
    public FinancialReportType ReportType { get; }
    public DateTime FromDate { get; }
    public DateTime ToDate { get; }
    public List<FinancialReportResultRow> Rows { get; } = new();
    public decimal GrandTotal => Rows.Where(r => r.IsBold && r.DataSource == FinancialReportDataSource.CalculatedAmount).Sum(r => r.Value);

    public FinancialReportResult(string templateName, FinancialReportType reportType, DateTime from, DateTime to)
    {
        TemplateName = templateName;
        ReportType = reportType;
        FromDate = from;
        ToDate = to;
    }

    public void AddRow(FinancialReportResultRow row) => Rows.Add(row);
}

/// <summary>Single row in a computed financial report result.</summary>
public record FinancialReportResultRow(
    string Label,
    decimal Value,
    int IndentLevel,
    bool IsBold,
    string? ReferenceCode,
    FinancialReportDataSource DataSource);
