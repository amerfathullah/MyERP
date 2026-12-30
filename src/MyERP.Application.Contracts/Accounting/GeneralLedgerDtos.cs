using System;
using System.Collections.Generic;

namespace MyERP.Accounting;

public class GeneralLedgerLineDto
{
    public Guid Id { get; set; }
    public DateTime PostingDate { get; set; }
    public string? AccountCode { get; set; }
    public string? AccountName { get; set; }
    public string? VoucherType { get; set; }
    public Guid? VoucherId { get; set; }
    public string? VoucherNumber { get; set; }
    public decimal DebitAmount { get; set; }
    public decimal CreditAmount { get; set; }
    public decimal Balance { get; set; }
    public string? PartyType { get; set; }
    public string? PartyName { get; set; }
    public string? CostCenterName { get; set; }
    public string? Description { get; set; }
    public string? PresentationCurrency { get; set; }
    public decimal? AmountInAccountCurrency { get; set; }
    public string? AccountCurrency { get; set; }
    /// <summary>Marks summary/total rows (Opening, Total, Closing) per ERPNext PR #68272.</summary>
    public bool IsTotalRow { get; set; }
}

public class GeneralLedgerReportDto
{
    public List<GeneralLedgerLineDto> Entries { get; set; } = new();
    public decimal OpeningBalance { get; set; }
    public decimal TotalDebit { get; set; }
    public decimal TotalCredit { get; set; }
    public decimal Balance { get; set; }
    public int Count { get; set; }
    public string? PresentationCurrency { get; set; }
}

public class GeneralLedgerFilterDto
{
    public Guid CompanyId { get; set; }
    public Guid? AccountId { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public string? PartyType { get; set; }
    public Guid? PartyId { get; set; }
    public string? VoucherNumber { get; set; }
    public Guid? CostCenterId { get; set; }
    public Guid? ProjectId { get; set; }
    /// <summary>When true or CostCenterId == Guid.Empty, matches GL lines with unassigned cost center (ERPNext PR #58681 / commit 9b96b6d9d8).</summary>
    public bool IncludeUnassignedCostCenter { get; set; }
    /// <summary>When true or ProjectId == Guid.Empty, matches GL lines with unassigned project (ERPNext PR #58681 / commit 9b96b6d9d8).</summary>
    public bool IncludeUnassignedProject { get; set; }
    /// <summary>
    /// Convert company currency amounts to account currency at the exchange rate on ToDate (ERPNext PR #65016 / commit e8ae93e729).
    /// </summary>
    public bool ConvertAtReportingDateRate { get; set; }
    public string? PresentationCurrency { get; set; }
    /// <summary>
    /// Show debit / credit in company currency even when the ledger is filtered to a foreign
    /// currency account, which is otherwise presented in the account's own currency
    /// (ERPNext general ledger filter show_amount_in_company_currency).
    /// </summary>
    public bool ShowAmountInCompanyCurrency { get; set; }
    /// <summary>Finance book to show together with entries without a book. Empty covers the company's default book.</summary>
    public string? FinanceBook { get; set; }
}

public class VoucherLedgerEntryDto
{
    public DateTime PostingDate { get; set; }
    public string? AccountCode { get; set; }
    public string? AccountName { get; set; }
    public decimal DebitAmount { get; set; }
    public decimal CreditAmount { get; set; }
    public string? CostCenterName { get; set; }
    public string? Description { get; set; }
    public string? FinanceBook { get; set; }
}

public class VoucherLedgerDto
{
    public string VoucherType { get; set; } = null!;
    public Guid VoucherId { get; set; }
    public string? VoucherNumber { get; set; }
    public List<VoucherLedgerEntryDto> Entries { get; set; } = new();
    public decimal TotalDebit { get; set; }
    public decimal TotalCredit { get; set; }
    public bool IsBalanced => Math.Abs(TotalDebit - TotalCredit) < 0.01m;
}
