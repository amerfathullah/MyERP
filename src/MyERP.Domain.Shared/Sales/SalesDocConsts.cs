namespace MyERP.Sales;

public static class QuotationConsts
{
    public const int MaxQuotationNumberLength = 50;
    public const int MaxNoteLength = 1000;
    public const int MaxCurrencyCodeLength = 3;
    public const int MaxTermsLength = 2000;
}

public static class SalesOrderConsts
{
    public const int MaxOrderNumberLength = 50;
    public const int MaxNoteLength = 1000;
    public const int MaxCurrencyCodeLength = 3;
    public const int MaxTermsLength = 2000;
    public const int MaxCustomerPoLength = 50;
}

public enum SalesOrderType
{
    Sales = 0,
    Maintenance = 1,
    ShoppingCart = 2,
}

public static class DunningTypeConsts
{
    public const int MaxDunningTypeNameLength = 100;
    public const int MaxLanguageLength = 10;
    public const int MaxTextLength = 4000;
    /// <summary>Letter text on a notice, longer than the template once placeholders are filled in.</summary>
    public const int MaxRenderedTextLength = 8000;
}
