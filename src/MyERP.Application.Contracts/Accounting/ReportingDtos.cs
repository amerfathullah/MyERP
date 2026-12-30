using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using System.Threading.Tasks;

namespace MyERP.Accounting;

// --- Trial Balance ---
public class TrialBalanceRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public DateTime AsOfDate { get; set; }
    public Guid? FiscalYearId { get; set; }
    public bool IncludeSubsidiaries { get; set; } = false;
    /// <summary>Finance book to show together with entries without a book. Empty covers the company's default book.</summary>
    public string? FinanceBook { get; set; }
}

public class TrialBalanceRowDto
{
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = null!;
    public string AccountName { get; set; } = null!;
    public string AccountType { get; set; } = null!;
    public bool IsGroup { get; set; }
    public int Level { get; set; }
    public decimal OpeningDebit { get; set; }
    public decimal OpeningCredit { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal ClosingDebit { get; set; }
    public decimal ClosingCredit { get; set; }
}

public class TrialBalanceReportDto
{
    public DateTime AsOfDate { get; set; }
    public Guid CompanyId { get; set; }
    public string? CurrencyCode { get; set; }
    public bool IsConsolidated { get; set; }
    public int ConsolidatedCompanyCount { get; set; } = 1;
    public List<TrialBalanceRowDto> Rows { get; set; } = new();
    public decimal TotalDebit { get; set; }
    public decimal TotalCredit { get; set; }
}

// --- Profit & Loss ---
public class ProfitLossRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public DateTime FromDate { get; set; }
    [Required] public DateTime ToDate { get; set; }
    /// <summary>When true, includes previous period data for comparison (same duration, immediately preceding).</summary>
    public bool IncludeComparison { get; set; }
    /// <summary>Finance book filter. When set, includes only entries for this book plus bookless entries per ERPNext PR #60003.</summary>
    public string? FinanceBook { get; set; }
    /// <summary>When true, also includes entries from the company's default finance book per ERPNext PR #60003.</summary>
    public bool IncludeDefaultBookEntries { get; set; }
}

public class ProfitLossRowDto
{
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = null!;
    public string AccountName { get; set; } = null!;
    public string AccountType { get; set; } = null!;
    public decimal Amount { get; set; }
    /// <summary>Amount from the previous comparison period (null when comparison not requested).</summary>
    public decimal? PreviousPeriodAmount { get; set; }
    /// <summary>Growth percentage vs previous period. Null when no comparison or previous was zero.</summary>
    public decimal? GrowthPercentage { get; set; }
    /// <summary>Margin percentage relative to TotalRevenue (100% base) per ERPNext PR #60012.</summary>
    public decimal? MarginPercentage { get; set; }
    public int Level { get; set; }
    public bool IsGroup { get; set; }
}

public class ProfitLossReportDto
{
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public Guid CompanyId { get; set; }
    public List<ProfitLossRowDto> RevenueRows { get; set; } = new();
    public List<ProfitLossRowDto> ExpenseRows { get; set; } = new();
    public decimal TotalRevenue { get; set; }
    public decimal TotalExpense { get; set; }
    public decimal NetProfitOrLoss { get; set; }
    /// <summary>Net profit margin percentage relative to TotalRevenue per ERPNext PR #60012.</summary>
    public decimal? NetProfitMarginPercentage { get; set; }
    /// <summary>Total expense margin percentage relative to TotalRevenue per ERPNext PR #60012.</summary>
    public decimal? TotalExpenseMarginPercentage { get; set; }
    /// <summary>Previous period totals (populated when IncludeComparison=true).</summary>
    public decimal? PreviousTotalRevenue { get; set; }
    public decimal? PreviousTotalExpense { get; set; }
    public decimal? PreviousNetProfitOrLoss { get; set; }
    /// <summary>Previous period date range for display.</summary>
    public DateTime? PreviousFromDate { get; set; }
    public DateTime? PreviousToDate { get; set; }
}

// --- Balance Sheet ---
public class BalanceSheetRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public DateTime AsOfDate { get; set; }
    /// <summary>Finance book to show together with entries without a book. Empty covers the company's default book.</summary>
    public string? FinanceBook { get; set; }
}

public class BalanceSheetRowDto
{
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = null!;
    public string AccountName { get; set; } = null!;
    public string AccountType { get; set; } = null!;
    public decimal Amount { get; set; }
    public int Level { get; set; }
    public bool IsGroup { get; set; }
}

public class BalanceSheetReportDto
{
    public DateTime AsOfDate { get; set; }
    public Guid CompanyId { get; set; }
    public List<BalanceSheetRowDto> AssetRows { get; set; } = new();
    public List<BalanceSheetRowDto> LiabilityRows { get; set; } = new();
    public List<BalanceSheetRowDto> EquityRows { get; set; } = new();
    public decimal TotalAssets { get; set; }
    public decimal TotalLiabilities { get; set; }
    public decimal TotalEquity { get; set; }
    public decimal ProvisionalProfitLoss { get; set; }
    public decimal UnclosedFiscalYearsProfitLoss { get; set; }
    public decimal TotalLiabilitiesAndEquity => TotalLiabilities + TotalEquity;
}

// --- Monthly P&L Columnar Report (12-month side-by-side) ---
public class MonthlyProfitLossRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public int Year { get; set; }
    public int StartMonth { get; set; } = 1;
}

public class MonthlyProfitLossRowDto
{
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = null!;
    public string AccountName { get; set; } = null!;
    public string AccountType { get; set; } = null!;
    public decimal[] MonthlyAmounts { get; set; } = new decimal[12];
    public decimal AnnualTotal { get; set; }
}

public class MonthlyProfitLossReportDto
{
    public int Year { get; set; }
    public Guid CompanyId { get; set; }
    public string[] MonthLabels { get; set; } = new string[12];
    public List<MonthlyProfitLossRowDto> RevenueRows { get; set; } = new();
    public List<MonthlyProfitLossRowDto> ExpenseRows { get; set; } = new();
    public decimal[] MonthlyRevenue { get; set; } = new decimal[12];
    public decimal[] MonthlyExpense { get; set; } = new decimal[12];
    public decimal[] MonthlyNetProfit { get; set; } = new decimal[12];
    public decimal AnnualRevenue { get; set; }
    public decimal AnnualExpense { get; set; }
    public decimal AnnualNetProfit { get; set; }
}

// --- Trial Balance for Party ---
public class PartyTrialBalanceRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public DateTime FromDate { get; set; }
    [Required] public DateTime ToDate { get; set; }
    public string PartyType { get; set; } = "Customer";
    public Guid? PartyId { get; set; }
    public Guid? AccountId { get; set; }
    public bool ExcludeZeroBalanceParties { get; set; } = false;
    public bool ShowZeroValues { get; set; } = false;
}

public class PartyTrialBalanceRowDto
{
    public Guid PartyId { get; set; }
    public string PartyName { get; set; } = null!;
    public string PartyType { get; set; } = null!;
    public decimal OpeningDebit { get; set; }
    public decimal OpeningCredit { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal ClosingDebit { get; set; }
    public decimal ClosingCredit { get; set; }
    public string Currency { get; set; } = null!;
}

public class PartyTrialBalanceReportDto
{
    public Guid CompanyId { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public string PartyType { get; set; } = null!;
    public string Currency { get; set; } = null!;
    public List<PartyTrialBalanceRowDto> Rows { get; set; } = new();
    public decimal TotalOpeningDebit { get; set; }
    public decimal TotalOpeningCredit { get; set; }
    public decimal TotalDebit { get; set; }
    public decimal TotalCredit { get; set; }
    public decimal TotalClosingDebit { get; set; }
    public decimal TotalClosingCredit { get; set; }
}

// --- Financial Ratios Report (ERPNext accounts/report/financial_ratios) ---
public class FinancialRatiosRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public DateTime FromDate { get; set; }
    [Required] public DateTime ToDate { get; set; }
    public bool IncludeComparison { get; set; } = true;
}

public class FinancialRatioRowDto
{
    public string Category { get; set; } = string.Empty;
    public string RatioName { get; set; } = string.Empty;
    public decimal? Value { get; set; }
    public decimal? PreviousValue { get; set; }
    public decimal? ChangePercentage { get; set; }
    public string Formula { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Unit { get; set; } = string.Empty; // "ratio", "%", "times"
}

public class FinancialRatiosReportDto
{
    public Guid CompanyId { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public DateTime? PreviousFromDate { get; set; }
    public DateTime? PreviousToDate { get; set; }
    public List<FinancialRatioRowDto> Rows { get; set; } = new();
}

// --- General and Payment Ledger Comparison (ERPNext accounts/report/general_and_payment_ledger_comparison, PR #60013 / commits faaae8f27fe, 2727084167) ---
public class GeneralPaymentLedgerComparisonRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    public DateTime? PeriodStartDate { get; set; }
    public DateTime? PeriodEndDate { get; set; }
    public Guid? AccountId { get; set; }
    public string? VoucherType { get; set; }
    public string? VoucherNo { get; set; }
    public string? PartyType { get; set; }
    public Guid? PartyId { get; set; }
}

public class GeneralPaymentLedgerComparisonRowDto
{
    public Guid CompanyId { get; set; }
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = string.Empty;
    public string AccountName { get; set; } = string.Empty;
    public string VoucherType { get; set; } = string.Empty;
    public Guid VoucherId { get; set; }
    public string VoucherNo { get; set; } = string.Empty;
    public string PartyType { get; set; } = string.Empty;
    public Guid PartyId { get; set; }
    public string? PartyName { get; set; }
    public string AgainstVoucherType { get; set; } = string.Empty;
    public Guid AgainstVoucherId { get; set; }
    public string AgainstVoucherNo { get; set; } = string.Empty;
    public decimal GLBalance { get; set; }
    public decimal PLBalance { get; set; }
    public decimal Difference => Math.Round(GLBalance - PLBalance, 2);
}

public class GeneralPaymentLedgerComparisonReportDto
{
    public Guid CompanyId { get; set; }
    public DateTime? PeriodStartDate { get; set; }
    public DateTime? PeriodEndDate { get; set; }
    public List<GeneralPaymentLedgerComparisonRowDto> Rows { get; set; } = new();
    public decimal TotalGLBalance { get; set; }
    public decimal TotalPLBalance { get; set; }
    public decimal TotalDifference { get; set; }
}

// --- Profitability Analysis (ERPNext accounts/report/profitability_analysis, PR #60003 / commits 9ba66b3b3f, 41818912bc) ---
public class ProfitabilityAnalysisRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public DateTime FromDate { get; set; }
    [Required] public DateTime ToDate { get; set; }
    /// <summary>Dimension to base the analysis on: "Cost Center" (default) or "Project".</summary>
    public string BasedOn { get; set; } = "Cost Center";
    /// <summary>Finance book filter. When set, includes only entries for this book plus bookless entries.</summary>
    public string? FinanceBook { get; set; }
    /// <summary>When true, also includes entries from the company's default finance book.</summary>
    public bool IncludeDefaultBookEntries { get; set; }
    /// <summary>Whether to show rows with zero income and zero expense.</summary>
    public bool ShowZeroValues { get; set; }
}

public class ProfitabilityAnalysisRowDto
{
    public Guid DimensionId { get; set; }
    public string DimensionName { get; set; } = string.Empty;
    public string? DimensionCode { get; set; }
    public Guid? ParentDimensionId { get; set; }
    public bool IsGroup { get; set; }
    public int Level { get; set; }
    public decimal Income { get; set; }
    public decimal Expense { get; set; }
    public decimal GrossProfitOrLoss { get; set; }
}

public class ProfitabilityAnalysisReportDto
{
    public Guid CompanyId { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public string BasedOn { get; set; } = "Cost Center";
    public string? FinanceBook { get; set; }
    public bool IncludeDefaultBookEntries { get; set; }
    public List<ProfitabilityAnalysisRowDto> Rows { get; set; } = new();
    public decimal TotalIncome { get; set; }
    public decimal TotalExpense { get; set; }
    public decimal TotalGrossProfitOrLoss { get; set; }
}

// --- Day Book (ERPNext accounts/report/day_book, PR #62896 / commit be89c1c68d) ---
public class DayBookRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    [Required] public DateTime FromDate { get; set; }
    [Required] public DateTime ToDate { get; set; }
    public string? VoucherType { get; set; }
    public bool Detailed { get; set; }
    public bool ShowRemarks { get; set; }
    public string? FinanceBook { get; set; }
    public bool IncludeDefaultBookEntries { get; set; } = true;
}

public class DayBookRowDto
{
    public string VoucherKey { get; set; } = string.Empty;
    public string? ParentVoucherKey { get; set; }
    public int Indent { get; set; }
    public DateTime? PostingDate { get; set; }
    public string Particulars { get; set; } = string.Empty;
    public string? VoucherType { get; set; }
    public Guid? VoucherId { get; set; }
    public string? VoucherNo { get; set; }
    public string? Account { get; set; }
    public decimal? Debit { get; set; }
    public decimal? Credit { get; set; }
    public string? Remarks { get; set; }
}

public class DayBookReportDto
{
    public Guid CompanyId { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public string? VoucherType { get; set; }
    public bool Detailed { get; set; }
    public bool ShowRemarks { get; set; }
    public List<DayBookRowDto> Rows { get; set; } = new();
    public int VoucherCount { get; set; }
    public decimal TotalDebit { get; set; }
    public decimal TotalCredit { get; set; }
}

// --- Voucher-wise Balance Report DTOs (ERPNext voucher_wise_balance) ---
public class VoucherWiseBalanceRequestDto
{
    public Guid CompanyId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public string? VoucherType { get; set; }
}

public class VoucherWiseBalanceRowDto
{
    public string VoucherType { get; set; } = string.Empty;
    public Guid VoucherId { get; set; }
    public string VoucherNo { get; set; } = string.Empty;
    public DateTime PostingDate { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal Difference => Debit - Credit;
}

public class VoucherWiseBalanceReportDto
{
    public Guid CompanyId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public string CurrencyCode { get; set; } = "MYR";
    public List<VoucherWiseBalanceRowDto> Rows { get; set; } = new();
    public int UnbalancedCount { get; set; }
    public decimal TotalDebit { get; set; }
    public decimal TotalCredit { get; set; }
}

// --- Payment Period Based On Invoice Date Report DTOs (ERPNext payment_period_based_on_invoice_date) ---
public class PaymentPeriodBasedOnInvoiceDateRequestDto
{
    public Guid CompanyId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    /// <summary>"Incoming" (Customer / SalesInvoice) or "Outgoing" (Supplier / PurchaseInvoice).</summary>
    public string PaymentType { get; set; } = "Incoming";
    public string? PartyType { get; set; }
    public Guid? PartyId { get; set; }
}

public class PaymentPeriodBasedOnInvoiceDateRowDto
{
    public string PaymentDocumentType { get; set; } = string.Empty;
    public Guid PaymentDocumentId { get; set; }
    public string PaymentDocumentNo { get; set; } = string.Empty;
    public string PartyType { get; set; } = string.Empty;
    public Guid PartyId { get; set; }
    public string PartyName { get; set; } = string.Empty;
    public DateTime PostingDate { get; set; }
    public string? InvoiceType { get; set; }
    public Guid? InvoiceId { get; set; }
    public string? InvoiceNo { get; set; }
    public DateTime? InvoicePostingDate { get; set; }
    public DateTime? DueDate { get; set; }
    public decimal Amount { get; set; }
    public string? Remarks { get; set; }
    public int Age { get; set; }
    public decimal Range0To30 { get; set; }
    public decimal Range31To60 { get; set; }
    public decimal Range61To90 { get; set; }
    public decimal Range90Above { get; set; }
    public int DelayInPaymentDays { get; set; }
}

public class PaymentPeriodBasedOnInvoiceDateReportDto
{
    public Guid CompanyId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public string PaymentType { get; set; } = "Incoming";
    public string CurrencyCode { get; set; } = "MYR";
    public List<PaymentPeriodBasedOnInvoiceDateRowDto> Rows { get; set; } = new();
    public decimal TotalAmount { get; set; }
    public decimal TotalRange0To30 { get; set; }
    public decimal TotalRange31To60 { get; set; }
    public decimal TotalRange61To90 { get; set; }
    public decimal TotalRange90Above { get; set; }
}

// --- Dimension-wise Accounts Balance Report ---
public class DimensionWiseAccountsBalanceRequestDto
{
    public Guid CompanyId { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    /// <summary>"Cost Center" or "Project".</summary>
    public string Dimension { get; set; } = "Cost Center";
    public string? FinanceBook { get; set; }
    public bool IncludeDefaultBookEntries { get; set; } = true;
    public bool ShowZeroValues { get; set; }
}

public class DimensionColumnDto
{
    public Guid DimensionId { get; set; }
    public string DimensionName { get; set; } = string.Empty;
}

public class DimensionWiseAccountBalanceRowDto
{
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = string.Empty;
    public string AccountName { get; set; } = string.Empty;
    public Guid? ParentAccountId { get; set; }
    public bool IsGroup { get; set; }
    public int Level { get; set; }
    public decimal[] DimensionBalances { get; set; } = Array.Empty<decimal>();
    public decimal Total { get; set; }
}

public class DimensionWiseAccountsBalanceReportDto
{
    public Guid CompanyId { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public string Dimension { get; set; } = "Cost Center";
    public string CurrencyCode { get; set; } = "MYR";
    public List<DimensionColumnDto> Dimensions { get; set; } = new();
    public List<DimensionWiseAccountBalanceRowDto> Rows { get; set; } = new();
    public decimal[] DimensionTotals { get; set; } = Array.Empty<decimal>();
    public decimal GrandTotal { get; set; }
}

public class GrossAndNetProfitRequestDto
{
    public Guid CompanyId { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public string Periodicity { get; set; } = "Yearly";
    public bool AccumulatedValues { get; set; }
    public Guid? CostCenterId { get; set; }
    public Guid? ProjectId { get; set; }
}

public class GrossAndNetProfitRowDto
{
    public Guid? AccountId { get; set; }
    public string AccountCode { get; set; } = string.Empty;
    public string AccountName { get; set; } = string.Empty;
    public string AccountType { get; set; } = string.Empty;
    public Guid? ParentAccountId { get; set; }
    public bool IsGroup { get; set; }
    public bool IncludeInGross { get; set; }
    public int Indent { get; set; }
    public string RowKind { get; set; } = "Account";
    public decimal[] PeriodAmounts { get; set; } = Array.Empty<decimal>();
    public decimal Total { get; set; }
}

public class GrossAndNetProfitReportDto
{
    public Guid CompanyId { get; set; }
    public string CurrencyCode { get; set; } = "MYR";
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public string[] PeriodLabels { get; set; } = Array.Empty<string>();
    public bool NothingIncludedInGross { get; set; }
    public decimal GrossIncomeTotal { get; set; }
    public decimal GrossExpenseTotal { get; set; }
    public decimal GrossProfit { get; set; }
    public decimal NonGrossIncomeTotal { get; set; }
    public decimal NonGrossExpenseTotal { get; set; }
    public decimal NetProfit { get; set; }
    public List<GrossAndNetProfitRowDto> Rows { get; set; } = new();
}

// --- Consolidated Financial Statement (ERPNext consolidated_financial_statement.py) ---
public class ConsolidatedFinancialStatementRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    /// <summary>"BalanceSheet", "ProfitAndLoss", or "CashFlow".</summary>
    public string ReportType { get; set; } = "BalanceSheet";
    [Required] public DateTime FromDate { get; set; }
    [Required] public DateTime ToDate { get; set; }
    public string? PresentationCurrency { get; set; }
    public string? FinanceBook { get; set; }
    public bool IncludeDefaultBookEntries { get; set; } = true;
    public bool AccumulatedInGroupCompany { get; set; } = false;
    public bool ShowZeroValues { get; set; } = false;
}

public class ConsolidatedCompanyColumnDto
{
    public Guid CompanyId { get; set; }
    public string CompanyName { get; set; } = null!;
    public string CurrencyCode { get; set; } = null!;
    public bool IsGroup { get; set; }
}

public class ConsolidatedStatementRowDto
{
    public string AccountKey { get; set; } = null!;
    public string AccountCode { get; set; } = null!;
    public string AccountName { get; set; } = null!;
    public string Section { get; set; } = null!;
    public bool IsGroup { get; set; }
    public bool IsTotalRow { get; set; }
    public int Level { get; set; }
    public Dictionary<Guid, decimal> CompanyAmounts { get; set; } = new();
    public decimal Total { get; set; }
}

public class ConsolidatedStatementSummaryItemDto
{
    public string Label { get; set; } = null!;
    public decimal Value { get; set; }
    public string CurrencyCode { get; set; } = null!;
}

public class ConsolidatedFinancialStatementDto
{
    public Guid RootCompanyId { get; set; }
    public string ReportType { get; set; } = "BalanceSheet";
    public string PresentationCurrency { get; set; } = null!;
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public bool AccumulatedInGroupCompany { get; set; }
    public List<ConsolidatedCompanyColumnDto> CompanyColumns { get; set; } = new();
    public List<ConsolidatedStatementRowDto> Rows { get; set; } = new();
    public List<ConsolidatedStatementSummaryItemDto> Summary { get; set; } = new();
}

// --- Sales Partners Commission (ERPNext accounts/report/sales_partners_commission) ---
public class SalesPartnersCommissionRequestDto
{
    [Required] public Guid CompanyId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
}

public class SalesPartnersCommissionRowDto
{
    public Guid SalesPartnerId { get; set; }
    public string SalesPartnerName { get; set; } = null!;
    public string CurrencyCode { get; set; } = null!;
    public int InvoiceCount { get; set; }
    public decimal InvoicedAmount { get; set; }
    public decimal AmountEligibleForCommission { get; set; }
    public decimal TotalCommission { get; set; }
    public decimal? AverageCommissionRate { get; set; }
}

public class SalesPartnersCommissionReportDto
{
    public Guid CompanyId { get; set; }
    public string CurrencyCode { get; set; } = null!;
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public decimal TotalInvoicedAmount { get; set; }
    public decimal TotalEligibleAmount { get; set; }
    public decimal TotalCommission { get; set; }
    public List<SalesPartnersCommissionRowDto> Rows { get; set; } = new();
}

// --- Service Interface ---
public interface IReportingAppService : IApplicationService
{
    Task<TrialBalanceReportDto> GetTrialBalanceAsync(TrialBalanceRequestDto input);
    Task<ProfitLossReportDto> GetProfitLossAsync(ProfitLossRequestDto input);
    Task<BalanceSheetReportDto> GetBalanceSheetAsync(BalanceSheetRequestDto input);
    Task<MonthlyProfitLossReportDto> GetMonthlyProfitLossAsync(MonthlyProfitLossRequestDto input);
    Task<PartyTrialBalanceReportDto> GetTrialBalanceForPartyAsync(PartyTrialBalanceRequestDto input);
    Task<FinancialRatiosReportDto> GetFinancialRatiosAsync(FinancialRatiosRequestDto input);
    Task<GeneralPaymentLedgerComparisonReportDto> GetGeneralAndPaymentLedgerComparisonAsync(GeneralPaymentLedgerComparisonRequestDto input);
    Task<ProfitabilityAnalysisReportDto> GetProfitabilityAnalysisAsync(ProfitabilityAnalysisRequestDto input);
    Task<DayBookReportDto> GetDayBookAsync(DayBookRequestDto input);
    Task<VoucherWiseBalanceReportDto> GetVoucherWiseBalanceAsync(VoucherWiseBalanceRequestDto input);
    Task<PaymentPeriodBasedOnInvoiceDateReportDto> GetPaymentPeriodBasedOnInvoiceDateAsync(PaymentPeriodBasedOnInvoiceDateRequestDto input);
    Task<DimensionWiseAccountsBalanceReportDto> GetDimensionWiseAccountsBalanceAsync(DimensionWiseAccountsBalanceRequestDto input);
    Task<GrossAndNetProfitReportDto> GetGrossAndNetProfitAsync(GrossAndNetProfitRequestDto input);
    Task<ConsolidatedFinancialStatementDto> GetConsolidatedFinancialStatementAsync(ConsolidatedFinancialStatementRequestDto input);
    Task<SalesPartnersCommissionReportDto> GetSalesPartnersCommissionAsync(SalesPartnersCommissionRequestDto input);
}


