using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Registry of Company default accounts by semantic purpose.
/// Port of ERPNext PR #69257 (<c>erpnext/accounts/default_accounts.py</c> &amp;
/// <c>Company.get_default_account</c> / <c>validate_default_accounts</c> / <c>set_default_accounts</c>):
/// - Each purpose defines its label, allowed root/sub-types, Company field mapping, optional fallback purpose,
///   and optional auto-population account type / feature flag dependency (<c>EnablePerpetualInventory</c>).
/// - <see cref="ResolveDefaultAccountId"/> follows the fallback chain (e.g. <c>EXCHANGE_GAIN</c> -&gt; <c>EXCHANGE_GAIN_LOSS</c>)
///   and throws <see cref="MyERPDomainErrorCodes.DefaultAccountNotConfigured"/> when <c>required == true</c> and unset.
/// </summary>
public class CompanyDefaultAccountRegistry : DomainService
{
    public const string Bank = "BANK";
    public const string Cash = "CASH";
    public const string Receivable = "RECEIVABLE";
    public const string Payable = "PAYABLE";
    public const string WriteOff = "WRITE_OFF";
    public const string BankCharges = "BANK_CHARGES";
    public const string UnrealizedProfitLoss = "UNREALIZED_PROFIT_LOSS";
    public const string CostOfGoodsSold = "COST_OF_GOODS_SOLD";
    public const string Income = "INCOME";
    public const string PaymentDiscount = "PAYMENT_DISCOUNT";
    public const string ExchangeGainLoss = "EXCHANGE_GAIN_LOSS";
    public const string ExchangeGain = "EXCHANGE_GAIN";
    public const string ExchangeLoss = "EXCHANGE_LOSS";
    public const string UnrealizedExchangeGainLoss = "UNREALIZED_EXCHANGE_GAIN_LOSS";
    public const string RoundOff = "ROUND_OFF";
    public const string RoundOffForOpening = "ROUND_OFF_FOR_OPENING";
    public const string DeferredRevenue = "DEFERRED_REVENUE";
    public const string DeferredExpense = "DEFERRED_EXPENSE";
    public const string AdvanceReceived = "ADVANCE_RECEIVED";
    public const string AdvancePaid = "ADVANCE_PAID";
    public const string AccumulatedDepreciation = "ACCUMULATED_DEPRECIATION";
    public const string DepreciationExpense = "DEPRECIATION_EXPENSE";
    public const string AssetDisposal = "ASSET_DISPOSAL";
    public const string CapitalWorkInProgress = "CAPITAL_WORK_IN_PROGRESS";
    public const string AssetReceivedButNotBilled = "ASSET_RECEIVED_BUT_NOT_BILLED";
    public const string PurchaseExpense = "PURCHASE_EXPENSE";
    public const string ServiceExpense = "SERVICE_EXPENSE";
    public const string PurchaseExpenseContra = "PURCHASE_EXPENSE_CONTRA";
    public const string ExpensesAddedToStock = "EXPENSES_ADDED_TO_STOCK";
    public const string ExpensesAddedToStockContra = "EXPENSES_ADDED_TO_STOCK_CONTRA";
    public const string Inventory = "INVENTORY";
    public const string StockAdjustment = "STOCK_ADJUSTMENT";
    public const string PurchasePriceVariance = "PURCHASE_PRICE_VARIANCE";
    public const string ManufacturingVariance = "MANUFACTURING_VARIANCE";
    public const string StockReceivedButNotBilled = "STOCK_RECEIVED_BUT_NOT_BILLED";
    public const string StockDeliveredButNotBilled = "STOCK_DELIVERED_BUT_NOT_BILLED";
    public const string Provisional = "PROVISIONAL";
    public const string OperatingCost = "OPERATING_COST";

    private static readonly IReadOnlyList<DefaultAccountPurpose> OrderedPurposes = new[]
    {
        new DefaultAccountPurpose(
            Bank, "Default Bank Account", "default_bank_account",
            AllowedSubTypes: new[] { AccountSubType.BankAccount },
            AutoPopulateAccountType: "Bank",
            CompanyAccessor: c => c.DefaultBankAccountId),
        new DefaultAccountPurpose(
            Cash, "Default Cash Account", "default_cash_account",
            AllowedSubTypes: new[] { AccountSubType.CashAccount },
            AutoPopulateAccountType: "Cash"),
        new DefaultAccountPurpose(
            Receivable, "Default Receivable Account", "default_receivable_account",
            AllowedRootTypes: new[] { AccountType.Asset },
            AllowedSubTypes: new[] { AccountSubType.AccountsReceivable },
            CompanyAccessor: c => c.DefaultReceivableAccountId),
        new DefaultAccountPurpose(
            Payable, "Default Payable Account", "default_payable_account",
            AllowedRootTypes: new[] { AccountType.Liability },
            AllowedSubTypes: new[] { AccountSubType.AccountsPayable },
            CompanyAccessor: c => c.DefaultPayableAccountId),
        new DefaultAccountPurpose(
            WriteOff, "Write Off Account", "write_off_account",
            AllowedRootTypes: new[] { AccountType.Expense }),
        new DefaultAccountPurpose(
            BankCharges, "Bank Charges Account", "bank_charges_account",
            AllowedRootTypes: new[] { AccountType.Expense },
            CompanyAccessor: c => c.BankChargesAccountId),
        new DefaultAccountPurpose(
            UnrealizedProfitLoss, "Unrealized Profit / Loss Account", "unrealized_profit_loss_account",
            AllowedRootTypes: new[] { AccountType.Liability, AccountType.Asset }),
        new DefaultAccountPurpose(
            CostOfGoodsSold, "Default Cost of Goods Sold Account", "default_expense_account",
            AllowedRootTypes: new[] { AccountType.Expense },
            AutoPopulateAccountType: "Cost of Goods Sold",
            CompanyAccessor: c => c.DefaultExpenseAccountId),
        new DefaultAccountPurpose(
            Income, "Default Income Account", "default_income_account",
            AllowedRootTypes: new[] { AccountType.Revenue },
            CompanyAccessor: c => c.DefaultIncomeAccountId),
        new DefaultAccountPurpose(
            PaymentDiscount, "Default Payment Discount Account", "default_discount_account"),
        new DefaultAccountPurpose(
            ExchangeGainLoss, "Exchange Gain / Loss Account", "exchange_gain_loss_account",
            AllowedRootTypes: new[] { AccountType.Expense, AccountType.Revenue },
            CompanyAccessor: c => c.ExchangeGainLossAccountId),
        new DefaultAccountPurpose(
            ExchangeGain, "Exchange Gain Account", "exchange_gain_account",
            AllowedRootTypes: new[] { AccountType.Expense, AccountType.Revenue },
            FallbackKey: ExchangeGainLoss,
            CompanyAccessor: c => c.ExchangeGainAccountId),
        new DefaultAccountPurpose(
            ExchangeLoss, "Exchange Loss Account", "exchange_loss_account",
            AllowedRootTypes: new[] { AccountType.Expense, AccountType.Revenue },
            FallbackKey: ExchangeGainLoss,
            CompanyAccessor: c => c.ExchangeLossAccountId),
        new DefaultAccountPurpose(
            UnrealizedExchangeGainLoss, "Unrealized Exchange Gain/Loss Account", "unrealized_exchange_gain_loss_account",
            AllowedRootTypes: new[] { AccountType.Expense, AccountType.Revenue, AccountType.Equity, AccountType.Liability },
            CompanyAccessor: c => c.UnrealizedExchangeGainLossAccountId),
        new DefaultAccountPurpose(
            RoundOff, "Round Off Account", "round_off_account",
            AllowedRootTypes: new[] { AccountType.Expense, AccountType.Revenue },
            AutoPopulateAccountType: "Round Off",
            CompanyAccessor: c => c.RoundOffAccountId),
        new DefaultAccountPurpose(
            RoundOffForOpening, "Round Off for Opening", "round_off_for_opening",
            AllowedRootTypes: new[] { AccountType.Liability },
            CompanyAccessor: c => c.RoundOffForOpeningAccountId),
        new DefaultAccountPurpose(
            DeferredRevenue, "Default Deferred Revenue Account", "default_deferred_revenue_account"),
        new DefaultAccountPurpose(
            DeferredExpense, "Default Deferred Expense Account", "default_deferred_expense_account"),
        new DefaultAccountPurpose(
            AdvanceReceived, "Default Advance Received Account", "default_advance_received_account",
            AllowedRootTypes: new[] { AccountType.Liability },
            AllowedSubTypes: new[] { AccountSubType.AccountsReceivable },
            CompanyAccessor: c => c.DefaultAdvanceReceivedAccountId),
        new DefaultAccountPurpose(
            AdvancePaid, "Default Advance Paid Account", "default_advance_paid_account",
            AllowedRootTypes: new[] { AccountType.Asset },
            AllowedSubTypes: new[] { AccountSubType.AccountsPayable },
            CompanyAccessor: c => c.DefaultAdvancePaidAccountId),
        new DefaultAccountPurpose(
            AccumulatedDepreciation, "Accumulated Depreciation Account", "accumulated_depreciation_account",
            AllowedRootTypes: new[] { AccountType.Asset },
            AllowedSubTypes: new[] { AccountSubType.AccumulatedDepreciation },
            AutoPopulateAccountType: "Accumulated Depreciation",
            CompanyAccessor: c => c.AccumulatedDepreciationAccountId),
        new DefaultAccountPurpose(
            DepreciationExpense, "Depreciation Expense Account", "depreciation_expense_account",
            AllowedRootTypes: new[] { AccountType.Expense },
            AllowedSubTypes: new[] { AccountSubType.DepreciationExpense },
            AutoPopulateAccountType: "Depreciation",
            CompanyAccessor: c => c.DepreciationExpenseAccountId),
        new DefaultAccountPurpose(
            AssetDisposal, "Gain/Loss Account on Asset Disposal", "disposal_account",
            AllowedRootTypes: new[] { AccountType.Revenue, AccountType.Expense },
            RequiresProfitAndLossReportType: true,
            CompanyAccessor: c => c.DisposalAccountId),
        new DefaultAccountPurpose(
            CapitalWorkInProgress, "Capital Work In Progress Account", "capital_work_in_progress_account",
            AllowedSubTypes: new[] { AccountSubType.CapitalWorkInProgress },
            AutoPopulateAccountType: "Capital Work in Progress",
            CompanyAccessor: c => c.DefaultWipAccountId),
        new DefaultAccountPurpose(
            AssetReceivedButNotBilled, "Asset Received But Not Billed", "asset_received_but_not_billed",
            AutoPopulateAccountType: "Asset Received But Not Billed"),
        new DefaultAccountPurpose(
            PurchaseExpense, "Purchase Expense Account", "purchase_expense_account",
            AllowedRootTypes: new[] { AccountType.Expense }),
        new DefaultAccountPurpose(
            ServiceExpense, "Service Expense Account", "service_expense_account",
            AllowedRootTypes: new[] { AccountType.Expense },
            CompanyAccessor: c => c.ServiceExpenseAccountId),
        new DefaultAccountPurpose(
            PurchaseExpenseContra, "Purchase Expense Contra Account", "purchase_expense_contra_account",
            AllowedRootTypes: new[] { AccountType.Expense }),
        new DefaultAccountPurpose(
            ExpensesAddedToStock, "Expenses Added To Stock Account", "expenses_added_to_stock_account",
            AllowedRootTypes: new[] { AccountType.Expense },
            CompanyAccessor: c => c.ExpensesAddedToStockAccountId),
        new DefaultAccountPurpose(
            ExpensesAddedToStockContra, "Expenses Added To Stock Contra Account", "expenses_added_to_stock_contra_account",
            AllowedRootTypes: new[] { AccountType.Expense },
            CompanyAccessor: c => c.ExpensesAddedToStockContraAccountId),
        new DefaultAccountPurpose(
            Inventory, "Default Inventory Account", "default_inventory_account",
            AllowedSubTypes: new[] { AccountSubType.Stock },
            AutoPopulateAccountType: "Stock",
            RequiresPerpetualInventory: true,
            CompanyAccessor: c => c.DefaultInventoryAccountId),
        new DefaultAccountPurpose(
            StockAdjustment, "Stock Adjustment Account", "stock_adjustment_account",
            AllowedRootTypes: new[] { AccountType.Expense },
            AutoPopulateAccountType: "Stock Adjustment",
            RequiresPerpetualInventory: true,
            CompanyAccessor: c => c.DefaultStockAdjustmentAccountId),
        new DefaultAccountPurpose(
            PurchasePriceVariance, "Default Purchase Price Variance Account", "default_purchase_price_variance_account"),
        new DefaultAccountPurpose(
            ManufacturingVariance, "Default Manufacturing Variance Account", "default_manufacturing_variance_account"),
        new DefaultAccountPurpose(
            StockReceivedButNotBilled, "Stock Received But Not Billed", "stock_received_but_not_billed",
            AllowedRootTypes: new[] { AccountType.Liability },
            AutoPopulateAccountType: "Stock Received But Not Billed",
            RequiresPerpetualInventory: true,
            CompanyAccessor: c => c.StockReceivedButNotBilledAccountId),
        new DefaultAccountPurpose(
            StockDeliveredButNotBilled, "Stock Delivered But Not Billed", "stock_delivered_but_not_billed",
            AllowedRootTypes: new[] { AccountType.Asset },
            AutoPopulateAccountType: "Stock Delivered But Not Billed",
            RequiresPerpetualInventory: true,
            CompanyAccessor: c => c.StockDeliveredButNotBilledAccountId),
        new DefaultAccountPurpose(
            Provisional, "Default Provisional Account", "default_provisional_account",
            AllowedRootTypes: new[] { AccountType.Liability, AccountType.Asset }),
        new DefaultAccountPurpose(
            OperatingCost, "Default Operating Cost Account", "default_operating_cost_account",
            AllowedRootTypes: new[] { AccountType.Expense }),
    };

    private static readonly Dictionary<string, DefaultAccountPurpose> PurposeByKey =
        OrderedPurposes.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns all registered default account purposes in canonical Company form order.</summary>
    public static IReadOnlyList<DefaultAccountPurpose> GetPurposes() => OrderedPurposes;

    /// <summary>Returns the purpose definition for <paramref name="purposeKey"/>, or throws if unknown.</summary>
    public static DefaultAccountPurpose GetPurpose(string purposeKey)
    {
        if (string.IsNullOrWhiteSpace(purposeKey) || !PurposeByKey.TryGetValue(purposeKey.Trim(), out var purpose))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("purpose", purposeKey ?? string.Empty)
                .WithData("detail", $"{purposeKey} is not a valid default account purpose.");
        }

        return purpose;
    }

    /// <summary>
    /// Resolves the default account ID for <paramref name="purposeKey"/> on <paramref name="company"/>,
    /// walking <see cref="DefaultAccountPurpose.FallbackKey"/> when unset (ERPNext PR #69257).
    /// When <paramref name="company"/> is null and <paramref name="required"/> is false, returns null.
    /// </summary>
    public static Guid? ResolveDefaultAccountId(Company? company, string purposeKey, bool required = false)
    {
        if (company == null)
        {
            if (!required)
            {
                return null;
            }

            var reqPurpose = GetPurpose(purposeKey);
            throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("purpose", reqPurpose.Key)
                .WithData("detail", $"Please set {reqPurpose.Label} in Company.");
        }

        var purpose = GetPurpose(purposeKey);
        var accountId = ResolveRecursive(company, purpose, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (!accountId.HasValue && required)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("purpose", purpose.Key)
                .WithData("company", company.Name)
                .WithData("detail", $"Please set {purpose.Label} in Company {company.Name}.");
        }

        return accountId;
    }

    private static Guid? ResolveRecursive(Company company, DefaultAccountPurpose purpose, HashSet<string> visited)
    {
        if (!visited.Add(purpose.Key))
        {
            return null;
        }

        var direct = purpose.CompanyAccessor?.Invoke(company);
        if (direct.HasValue && direct.Value != Guid.Empty)
        {
            return direct.Value;
        }

        if (!string.IsNullOrWhiteSpace(purpose.FallbackKey))
        {
            return ResolveRecursive(company, GetPurpose(purpose.FallbackKey), visited);
        }

        return null;
    }

    /// <summary>
    /// Validates an account candidate against a registered default account purpose
    /// per ERPNext PR #69257 (<c>Company.validate_default_account</c>).
    /// </summary>
    public static void ValidateAccountForPurpose(
        string purposeKey,
        Guid accountCompanyId,
        Guid expectedCompanyId,
        string accountName,
        AccountType rootType,
        AccountSubType? subType,
        bool isGroup = false)
    {
        var purpose = GetPurpose(purposeKey);

        if (isGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("purpose", purpose.Key)
                .WithData("detail", $"{purpose.Label}: {accountName} cannot be a group account.");
        }

        if (accountCompanyId != expectedCompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("purpose", purpose.Key)
                .WithData("detail", $"Account {accountName} does not belong to the selected company.");
        }

        if (purpose.AllowedRootTypes != null && purpose.AllowedRootTypes.Count > 0
            && !purpose.AllowedRootTypes.Contains(rootType))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("purpose", purpose.Key)
                .WithData("detail", $"{purpose.Label}: {accountName} has an invalid root_type.");
        }

        if (purpose.RequiresProfitAndLossReportType
            && rootType != AccountType.Revenue
            && rootType != AccountType.Expense)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("purpose", purpose.Key)
                .WithData("detail", $"{purpose.Label}: {accountName} has an invalid report_type.");
        }

        if (purpose.AllowedSubTypes != null && purpose.AllowedSubTypes.Count > 0
            && (!subType.HasValue || !purpose.AllowedSubTypes.Contains(subType.Value)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("purpose", purpose.Key)
                .WithData("detail", $"{purpose.Label}: {accountName} has an invalid account_type.");
        }
    }

    /// <summary>
    /// Returns the default account purposes eligible for automatic setup during Company creation
    /// per ERPNext PR #69257 (<c>Company.set_default_accounts</c>), respecting <paramref name="enablePerpetualInventory"/>.
    /// </summary>
    public static IReadOnlyList<DefaultAccountPurpose> GetAutoPopulatePurposes(bool enablePerpetualInventory)
    {
        return OrderedPurposes
            .Where(p => !string.IsNullOrWhiteSpace(p.AutoPopulateAccountType)
                && !string.IsNullOrWhiteSpace(p.FieldName)
                && (!p.RequiresPerpetualInventory || enablePerpetualInventory))
            .ToList();
    }
}

public sealed record DefaultAccountPurpose(
    string Key,
    string Label,
    string? FieldName,
    IReadOnlyList<AccountType>? AllowedRootTypes = null,
    IReadOnlyList<AccountSubType>? AllowedSubTypes = null,
    string? FallbackKey = null,
    string? AutoPopulateAccountType = null,
    bool RequiresPerpetualInventory = false,
    bool RequiresProfitAndLossReportType = false,
    Func<Company, Guid?>? CompanyAccessor = null);
