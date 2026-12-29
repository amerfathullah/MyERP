namespace MyERP.Sales;

/// <summary>How often a customer is emailed their statement of accounts (ERPNext process_statement_of_accounts).</summary>
public enum StatementFrequency
{
    Daily = 0,
    Weekly = 1,
    Biweekly = 2,
    Monthly = 3,
    Quarterly = 4,
}
