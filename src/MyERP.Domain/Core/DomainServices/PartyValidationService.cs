using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Users;

namespace MyERP.Core.DomainServices;

/// <summary>
/// Domain service executing the 6 standard party validations in order (Gotchas #1004, #1130).
/// 1. validate_party (frozen/disabled check with Employee=WARNING only)
/// 2. validate_party_accounts (item account != party account)
/// 3. validate_currency (GLE currency lock)
/// 4. validate_party_account_currency (3-way match: party account, advance account, party currency)
/// 5. validate_address_and_contact (linked to correct party)
/// 6. validate_company_linked_addresses (company address belongs to doc company)
/// </summary>
public class PartyValidationService : DomainService
{
    private ILogger SafeLogger => LazyServiceProvider != null ? Logger : NullLogger.Instance;

    /// <summary>
    /// Validates whether a party is disabled or frozen.
    /// Per gotcha #1130: Disabled employees issue a warning only, other parties hard-throw.
    /// </summary>
    public void ValidatePartyStatus(string partyType, bool isFrozen, bool isDisabled, string partyName)
    {
        if (string.Equals(partyType, "Employee", StringComparison.OrdinalIgnoreCase))
        {
            if (isDisabled)
            {
                SafeLogger.LogWarning("Employee {PartyName} is marked as disabled or inactive.", partyName);
            }
            return;
        }

        if (isDisabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PartyDisabled)
                .WithData("partyName", partyName);
        }

        if (isFrozen)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PartyFrozen)
                .WithData("partyName", partyName);
        }
    }

    /// <summary>
    /// ERPNext validate_party_frozen_disabled: a disabled party always blocks; a frozen party blocks
    /// unless the current user holds the company's role_allowed_for_frozen_entries.
    /// </summary>
    public async Task ValidatePartyForTransactionAsync(
        string partyType, bool isDisabled, bool isFrozen, string partyName, Guid companyId)
    {
        if (isFrozen && !isDisabled)
        {
            var company = await LazyServiceProvider.LazyGetRequiredService<IRepository<Company, Guid>>().FindAsync(companyId);
            var role = company?.RoleAllowedForFrozenEntries;
            if (!string.IsNullOrWhiteSpace(role) && LazyServiceProvider.LazyGetRequiredService<ICurrentUser>().IsInRole(role))
                isFrozen = false;
        }

        ValidatePartyStatus(partyType, isFrozen, isDisabled, partyName);
    }

    /// <summary>
    /// Validates that a customer is not on hold / blocked (ERPNext PR #59303 / commit d75b957ce0).
    /// Blocks saving or submitting Sales Orders, Delivery Notes, Sales Invoices and POS Invoices.
    /// Quotations are exempt.
    /// </summary>
    public void ValidateCustomerNotBlocked(bool onHold, DateTime? releaseDate, string customerName, DateTime? transactionDate = null)
    {
        if (!onHold) return;

        var asOf = (transactionDate ?? MalaysiaTime.Now).Date;
        var isBlocked = !releaseDate.HasValue || asOf <= releaseDate.Value.Date;
        if (isBlocked)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CustomerBlocked)
                .WithData("customerName", customerName)
                .WithData("detail", $"{customerName} is blocked so this transaction cannot proceed.");
        }
    }

    /// <summary>
    /// Validates that line item accounts (income/expense) do not match the party receivable/payable account.
    /// Per gotcha #1130 step 2: item account != party account.
    /// </summary>
    public void ValidatePartyAccounts(Guid partyAccountId, IEnumerable<Guid> itemAccountIds)
    {
        if (itemAccountIds != null && itemAccountIds.Contains(partyAccountId))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ItemAccountCannotBePartyAccount);
        }
    }

    /// <summary>
    /// Gets the account currency the server accepts for the party's billing currency.
    /// Per ERPNext PR #64936 / commit 9ecfac159f:
    /// The server allows only accounts in the party's billing currency, or in the company currency if no billing currency is specified.
    /// </summary>
    public static string GetPartyAccountCurrency(string? partyBillingCurrency, string companyCurrency)
    {
        return !string.IsNullOrWhiteSpace(partyBillingCurrency)
            ? partyBillingCurrency.Trim()
            : (companyCurrency ?? string.Empty).Trim();
    }

    /// <summary>
    /// Enforces 3-way mutual constraint between party account, advance account, and party currency.
    /// Per gotchas #1004, #1130:
    /// - Party account currency must match either party billing currency or company default currency.
    /// - Advance account currency must also match party billing currency or company default currency.
    /// - Advance account and party account must be the same currency.
    /// </summary>
    public void ValidatePartyAccountCurrency(
        string partyAccountCurrency,
        string? advanceAccountCurrency,
        string? partyBillingCurrency,
        string companyCurrency)
    {
        var validCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(partyBillingCurrency))
        {
            validCurrencies.Add(partyBillingCurrency.Trim());
        }
        if (!string.IsNullOrWhiteSpace(companyCurrency))
        {
            validCurrencies.Add(companyCurrency.Trim());
        }

        var effectivePartyCurrency = !string.IsNullOrWhiteSpace(partyBillingCurrency)
            ? partyBillingCurrency.Trim()
            : companyCurrency;

        if (!validCurrencies.Contains(partyAccountCurrency))
        {
            throw new BusinessException(MyERPDomainErrorCodes.PartyAccountCurrencyMismatch)
                .WithData("accountCurrency", partyAccountCurrency)
                .WithData("advanceCurrency", advanceAccountCurrency ?? "")
                .WithData("partyCurrency", effectivePartyCurrency);
        }

        if (!string.IsNullOrWhiteSpace(advanceAccountCurrency))
        {
            if (!validCurrencies.Contains(advanceAccountCurrency))
            {
                throw new BusinessException(MyERPDomainErrorCodes.PartyAccountCurrencyMismatch)
                    .WithData("accountCurrency", partyAccountCurrency)
                    .WithData("advanceCurrency", advanceAccountCurrency)
                    .WithData("partyCurrency", effectivePartyCurrency);
            }

            if (!string.Equals(partyAccountCurrency, advanceAccountCurrency, StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(MyERPDomainErrorCodes.PartyAccountCurrencyMismatch)
                    .WithData("accountCurrency", partyAccountCurrency)
                    .WithData("advanceCurrency", advanceAccountCurrency)
                    .WithData("partyCurrency", effectivePartyCurrency);
            }
        }
    }

    /// <summary>
    /// Validates that an address is linked to the expected party.
    /// </summary>
    public void ValidatePartyAddress(Address? address, string expectedPartyType, Guid expectedPartyId)
    {
        if (address == null) return;

        if (!string.Equals(address.PartyType, expectedPartyType, StringComparison.OrdinalIgnoreCase) ||
            address.PartyId != expectedPartyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Address does not belong to {expectedPartyType} (ID: {expectedPartyId}).");
        }
    }

    /// <summary>
    /// Validates that a company address belongs to the transaction's company.
    /// </summary>
    public void ValidateCompanyAddress(Address? address, Guid expectedCompanyId)
    {
        if (address == null) return;

        if (string.Equals(address.PartyType, "Company", StringComparison.OrdinalIgnoreCase) &&
            address.PartyId != expectedCompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Company address does not belong to company (ID: {expectedCompanyId}).");
        }
    }

    private static readonly Dictionary<string, PartyAccountType> StandardPartyTypeDefaults = new(StringComparer.OrdinalIgnoreCase)
    {
        { "Customer", PartyAccountType.Receivable },
        { "Supplier", PartyAccountType.Payable },
        { "Employee", PartyAccountType.Payable },
        { "Shareholder", PartyAccountType.Payable },
        { "Member", PartyAccountType.Receivable },
    };

    /// <summary>
    /// Validates that the specified partyType exists in the registered PartyType table.
    /// Maps to ERPNext PR #60804 (commits 91c731fff2, 86bfd5a633).
    /// </summary>
    public async Task<PartyType> ValidatePartyTypeExistsAsync(string partyType, string? contextPrefix = null)
    {
        Check.NotNullOrWhiteSpace(partyType, nameof(partyType));
        var trimmed = partyType.Trim();

        var partyTypeRepo = LazyServiceProvider?.LazyGetService<IRepository<PartyType, Guid>>();
        PartyType? pt = null;
        if (partyTypeRepo != null)
        {
            var query = await partyTypeRepo.GetQueryableAsync();
            pt = query.FirstOrDefault(p => p.Name.ToLower() == trimmed.ToLower());
        }

        if (pt == null)
        {
            if (partyTypeRepo != null)
            {
                var count = await partyTypeRepo.GetCountAsync();
                if (count == 0 && StandardPartyTypeDefaults.TryGetValue(trimmed, out var defaultAccountType))
                {
                    pt = new PartyType(Guid.NewGuid(), trimmed, defaultAccountType);
                }
            }
            else if (StandardPartyTypeDefaults.TryGetValue(trimmed, out var defaultAccountType))
            {
                pt = new PartyType(Guid.NewGuid(), trimmed, defaultAccountType);
            }
        }

        if (pt == null)
        {
            var prefix = contextPrefix ?? string.Empty;
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"{prefix}{trimmed} is not a valid Party Type");
        }

        return pt;
    }

    /// <summary>
    /// Validates that a party account matches the PartyType's configured account type (Receivable vs Payable).
    /// Maps to ERPNext PR #60804 (commit 86bfd5a633).
    /// Exemptions:
    /// 1. Employee party type (no restriction)
    /// 2. Shareholder with Equity account
    /// 3. BookAdvancePaymentsInSeparatePartyAccount enabled
    /// </summary>
    public void ValidatePartyAccountType(string partyType, PartyAccountType expectedAccountType, Account account, bool separateAdvance = false)
    {
        if (string.Equals(partyType, "Employee", StringComparison.OrdinalIgnoreCase))
            return;

        if (separateAdvance)
            return;

        if (string.Equals(partyType, "Shareholder", StringComparison.OrdinalIgnoreCase)
            && (account.AccountType == AccountType.Equity || account.AccountSubType is AccountSubType.ShareCapital or AccountSubType.RetainedEarnings))
        {
            return;
        }

        bool matches = false;
        if (expectedAccountType == PartyAccountType.Receivable)
        {
            matches = account.AccountSubType == AccountSubType.AccountsReceivable
                || (account.AccountType == AccountType.Asset && (account.AccountName.Contains("Receivable", StringComparison.OrdinalIgnoreCase) || account.AccountName.Contains("Debtor", StringComparison.OrdinalIgnoreCase)));
        }
        else if (expectedAccountType == PartyAccountType.Payable)
        {
            matches = account.AccountSubType == AccountSubType.AccountsPayable
                || (account.AccountType == AccountType.Liability && (account.AccountName.Contains("Payable", StringComparison.OrdinalIgnoreCase) || account.AccountName.Contains("Creditor", StringComparison.OrdinalIgnoreCase)));
        }

        if (!matches)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Account {account.AccountName} and Party Type {partyType} have different account types");
        }
    }

    /// <summary>
    /// Validates that the party record exists in its corresponding aggregate table.
    /// Maps to ERPNext PR #60804 (commit 86bfd5a633).
    /// </summary>
    public async Task ValidatePartyEntityExistsAsync(string partyType, Guid partyId)
    {
        if (LazyServiceProvider == null) return;

        bool exists = true;
        if (string.Equals(partyType, "Customer", StringComparison.OrdinalIgnoreCase))
        {
            var custRepo = LazyServiceProvider.LazyGetService<IRepository<Sales.Entities.Customer, Guid>>();
            if (custRepo != null) exists = await custRepo.FindAsync(partyId) != null;
        }
        else if (string.Equals(partyType, "Supplier", StringComparison.OrdinalIgnoreCase))
        {
            var suppRepo = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.Supplier, Guid>>();
            if (suppRepo != null) exists = await suppRepo.FindAsync(partyId) != null;
        }
        else if (string.Equals(partyType, "Employee", StringComparison.OrdinalIgnoreCase))
        {
            var empRepo = LazyServiceProvider.LazyGetService<IRepository<HumanResources.Entities.Employee, Guid>>();
            if (empRepo != null) exists = await empRepo.FindAsync(partyId) != null;
        }
        else if (string.Equals(partyType, "Shareholder", StringComparison.OrdinalIgnoreCase))
        {
            var shRepo = LazyServiceProvider.LazyGetService<IRepository<Shareholder, Guid>>();
            if (shRepo != null) exists = await shRepo.FindAsync(partyId) != null;
        }

        if (!exists)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"{partyType} {partyId} does not exist");
        }
    }

    /// <summary>
    /// Validates party accounts configured on a Customer Group (or Supplier Group) even when a company row specifies
    /// only <c>AdvanceAccount</c> without <c>Account</c> (or vice versa)
    /// per ERPNext commit c992ec3a95 (<c>customer_group.py</c>).
    /// </summary>
    public static void ValidatePartyGroupCompanyAccountRow(
        Guid RowCompanyId,
        Guid? ReceivableOrPayableAccountId,
        Guid? ReceivableOrPayableAccountCompanyId,
        Guid? AdvanceAccountId,
        Guid? AdvanceAccountCompanyId)
    {
        if (ReceivableOrPayableAccountId.HasValue
            && ReceivableOrPayableAccountId.Value != Guid.Empty
            && ReceivableOrPayableAccountCompanyId.HasValue
            && ReceivableOrPayableAccountCompanyId.Value != RowCompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Default Account does not belong to the specified Company.");
        }

        if (AdvanceAccountId.HasValue
            && AdvanceAccountId.Value != Guid.Empty
            && AdvanceAccountCompanyId.HasValue
            && AdvanceAccountCompanyId.Value != RowCompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Default Advance Account does not belong to the specified Company.");
        }
    }

    /// <summary>
    /// Determines whether a transaction field was explicitly sent by the caller on save/insert
    /// (ERPNext PR #70605 / <c>transaction_base.py:is_value_sent</c>):
    /// on update a field is sent iff it changed from <paramref name="previousValue"/>;
    /// on insert a field is sent iff it is non-empty and differs from <paramref name="defaultValue"/>.
    /// </summary>
    public static bool IsValueSentOnSave(
        bool isNew,
        string? currentValue,
        string? previousValue,
        string? defaultValue = null)
    {
        if (!isNew)
        {
            return !string.Equals(currentValue ?? string.Empty, previousValue ?? string.Empty, StringComparison.Ordinal);
        }

        return !string.IsNullOrWhiteSpace(currentValue)
            && !string.Equals(currentValue, defaultValue ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns the party's default address unless the caller lacks read permission and
    /// <paramref name="ignorePermissions"/> is <c>false</c>
    /// (ERPNext PR #70605 / <c>transaction_base.py:get_readable_default_address</c>).
    /// </summary>
    public static string? ResolveReadableDefaultAddress(
        string? defaultAddress,
        bool hasReadPermission,
        bool ignorePermissions = false)
    {
        if (string.IsNullOrWhiteSpace(defaultAddress))
        {
            return null;
        }

        return ignorePermissions || hasReadPermission ? defaultAddress : null;
    }

    /// <summary>
    /// Resolves party default address, rendered address display, default contact person, and
    /// contact display/email/mobile on save/insert without overwriting caller-sent values
    /// (ERPNext PR #70605 / <c>transaction_base.py:set_party_address_and_contact</c>).
    /// </summary>
    public static PartyAddressContactSaveResult ResolvePartyAddressAndContactOnSave(
        PartyAddressContactSaveContext context)
    {
        Check.NotNull(context, nameof(context));

        var resolvedAddress = context.CurrentAddress;
        var resolvedAddressDisplay = context.CurrentAddressDisplay;
        var resolvedContactPerson = context.CurrentContactPerson;
        var resolvedContactDisplay = context.CurrentContactDisplay;
        var resolvedContactEmail = context.CurrentContactEmail;
        var resolvedContactMobile = context.CurrentContactMobile;

        var partyChanged = !string.IsNullOrWhiteSpace(context.CurrentParty)
            && !string.Equals(context.CurrentParty, context.PreviousParty ?? string.Empty, StringComparison.Ordinal);

        if (partyChanged)
        {
            if (!IsValueSentOnSave(context.IsNew, resolvedAddress, context.PreviousAddress, context.DefaultAddressFieldValue))
            {
                resolvedAddress = ResolveReadableDefaultAddress(
                    context.PartyDefaultAddress,
                    context.CanReadPartyDefaultAddress,
                    context.IgnorePermissions);
            }

            if (!IsValueSentOnSave(context.IsNew, resolvedContactPerson, context.PreviousContactPerson, context.DefaultContactPersonFieldValue))
            {
                resolvedContactPerson = context.PartyDefaultContactPerson;
            }
        }

        var addressChanged = partyChanged
            || !string.Equals(resolvedAddress ?? string.Empty, context.PreviousAddress ?? string.Empty, StringComparison.Ordinal);

        if (addressChanged
            && !IsValueSentOnSave(context.IsNew, resolvedAddressDisplay, context.PreviousAddressDisplay, context.DefaultAddressDisplayFieldValue))
        {
            resolvedAddressDisplay = string.IsNullOrWhiteSpace(resolvedAddress)
                ? null
                : context.RenderAddress?.Invoke(resolvedAddress, !context.IgnorePermissions);
        }

        var contactChanged = !string.Equals(
            resolvedContactPerson ?? string.Empty,
            context.PreviousContactPerson ?? string.Empty,
            StringComparison.Ordinal);

        if (contactChanged)
        {
            var fetched = string.IsNullOrWhiteSpace(resolvedContactPerson)
                ? new ContactDetailsSnapshot(null, null, null)
                : (context.FetchContactDetails?.Invoke(resolvedContactPerson) ?? new ContactDetailsSnapshot(null, null, null));

            if (!IsValueSentOnSave(context.IsNew, resolvedContactDisplay, context.PreviousContactDisplay, context.DefaultContactDisplayFieldValue))
            {
                resolvedContactDisplay = fetched.Display;
            }

            if (!IsValueSentOnSave(context.IsNew, resolvedContactEmail, context.PreviousContactEmail, context.DefaultContactEmailFieldValue))
            {
                resolvedContactEmail = fetched.Email;
            }

            if (!IsValueSentOnSave(context.IsNew, resolvedContactMobile, context.PreviousContactMobile, context.DefaultContactMobileFieldValue))
            {
                resolvedContactMobile = fetched.Mobile;
            }
        }

        return new PartyAddressContactSaveResult(
            resolvedAddress,
            resolvedAddressDisplay,
            resolvedContactPerson,
            resolvedContactDisplay,
            resolvedContactEmail,
            resolvedContactMobile);
    }

    /// <summary>
    /// Computes the allowed currencies for a Customer or Supplier default advance account row
    /// (ERPNext PR #71351: <c>queries.py:get_party_advance_accounts</c>):
    /// party billing currency or company default currency, intersected with the row's primary
    /// receivable/payable account currency once one is set.
    /// </summary>
    public static IReadOnlyList<string> ResolveAllowedPartyAdvanceAccountCurrencies(
        string? partyCurrency,
        string? companyDefaultCurrency,
        string? rowAccountCurrency = null)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(partyCurrency))
            allowed.Add(partyCurrency.Trim());
        if (!string.IsNullOrWhiteSpace(companyDefaultCurrency))
            allowed.Add(companyDefaultCurrency.Trim());

        if (!string.IsNullOrWhiteSpace(rowAccountCurrency))
        {
            var rowCurrency = rowAccountCurrency.Trim();
            allowed.IntersectWith(new[] { rowCurrency });
        }

        return allowed.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Filters candidate accounts to valid default advance accounts for a Customer or Supplier row
    /// (ERPNext PR #71351: <c>queries.py:get_party_advance_accounts</c>).
    /// Customers require active non-group Liability/Receivable accounts; Suppliers require
    /// active non-group Asset/Payable accounts in one of the allowed currencies for the company.
    /// </summary>
    public static IReadOnlyList<PartyAdvanceAccountCandidate> FilterPartyAdvanceAccounts(
        string partyType,
        Guid companyId,
        string? partyCurrency,
        string? companyDefaultCurrency,
        string? rowAccountCurrency,
        IEnumerable<PartyAdvanceAccountCandidate> candidates)
    {
        var isCustomer = string.Equals(partyType, "Customer", StringComparison.OrdinalIgnoreCase);
        var isSupplier = string.Equals(partyType, "Supplier", StringComparison.OrdinalIgnoreCase);
        if (!isCustomer && !isSupplier)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Party Type must be Customer or Supplier");
        }

        var currencies = new HashSet<string>(
            ResolveAllowedPartyAdvanceAccountCurrencies(partyCurrency, companyDefaultCurrency, rowAccountCurrency),
            StringComparer.OrdinalIgnoreCase);
        if (currencies.Count == 0 || candidates == null)
            return Array.Empty<PartyAdvanceAccountCandidate>();

        var expectedRootType = isCustomer ? AccountType.Liability : AccountType.Asset;
        var expectedSubType = isCustomer ? AccountSubType.AccountsReceivable : AccountSubType.AccountsPayable;

        return candidates
            .Where(a => a.CompanyId == companyId
                && a.IsActive
                && !a.IsGroup
                && a.RootType == expectedRootType
                && a.AccountSubType == expectedSubType
                && !string.IsNullOrWhiteSpace(a.Currency)
                && currencies.Contains(a.Currency.Trim()))
            .ToList();
    }
}

public sealed record ContactDetailsSnapshot(string? Display, string? Email, string? Mobile);

public sealed record PartyAddressContactSaveContext(
    bool IsNew,
    string? CurrentParty,
    string? PreviousParty,
    string? CurrentAddress,
    string? PreviousAddress,
    string? CurrentAddressDisplay,
    string? PreviousAddressDisplay,
    string? CurrentContactPerson,
    string? PreviousContactPerson,
    string? CurrentContactDisplay,
    string? PreviousContactDisplay,
    string? CurrentContactEmail,
    string? PreviousContactEmail,
    string? CurrentContactMobile,
    string? PreviousContactMobile,
    string? PartyDefaultAddress,
    bool CanReadPartyDefaultAddress,
    string? PartyDefaultContactPerson,
    bool IgnorePermissions = false,
    string? DefaultAddressFieldValue = null,
    string? DefaultAddressDisplayFieldValue = null,
    string? DefaultContactPersonFieldValue = null,
    string? DefaultContactDisplayFieldValue = null,
    string? DefaultContactEmailFieldValue = null,
    string? DefaultContactMobileFieldValue = null,
    Func<string, bool, string?>? RenderAddress = null,
    Func<string, ContactDetailsSnapshot>? FetchContactDetails = null);

public sealed record PartyAddressContactSaveResult(
    string? Address,
    string? AddressDisplay,
    string? ContactPerson,
    string? ContactDisplay,
    string? ContactEmail,
    string? ContactMobile);

public sealed record PartyAdvanceAccountCandidate(
    Guid Id,
    Guid CompanyId,
    AccountType RootType,
    AccountSubType? AccountSubType,
    bool IsGroup,
    bool IsActive,
    string? Currency);
