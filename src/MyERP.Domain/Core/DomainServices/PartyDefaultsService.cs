using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Core.DomainServices;

/// <summary>
/// Resolves default values from party master data (Customer/Supplier).
/// Used during document creation to auto-fill address, payment terms, etc.
/// Per ERPNext: get_party_details → _set_missing_values pattern.
/// </summary>
public class PartyDefaultsService : DomainService
{
    private readonly IRepository<Address, Guid> _addressRepository;

    public PartyDefaultsService(IRepository<Address, Guid> addressRepository)
    {
        _addressRepository = addressRepository;
    }

    /// <summary>
    /// Gets the primary billing address for a party.
    /// Priority: IsPrimaryAddress=true > first available > null.
    /// Per gotcha #33: always ORDER BY is_primary_address DESC, creation DESC.
    /// </summary>
    public async Task<Address?> GetPrimaryAddressAsync(string partyType, Guid partyId)
    {
        var query = await _addressRepository.GetQueryableAsync();
        var address = query
            .Where(a => a.PartyType == partyType && a.PartyId == partyId && !a.IsDisabled)
            .OrderByDescending(a => a.IsPrimaryAddress)
            .ThenByDescending(a => a.CreationTime)
            .FirstOrDefault();

        return address;
    }

    /// <summary>
    /// Gets the shipping address for a party.
    /// Priority: IsShippingAddress=true > first available > null.
    /// </summary>
    public async Task<Address?> GetShippingAddressAsync(string partyType, Guid partyId)
    {
        var query = await _addressRepository.GetQueryableAsync();
        var address = query
            .Where(a => a.PartyType == partyType && a.PartyId == partyId
                     && !a.IsDisabled && a.IsShippingAddress)
            .OrderByDescending(a => a.CreationTime)
            .FirstOrDefault();

        return address ?? await GetPrimaryAddressAsync(partyType, partyId);
    }

    /// <summary>
    /// Resolves the canonical Country name for a regional address template filename by matching its
    /// <c>.html</c>-stripped stem against scrubbed (<c>snake_case</c>) Country records instead of naive
    /// title-casing per ERPNext PR #72052 (<c>regional/address_template/setup.py: get_address_templates</c>).
    /// Falls back to the stripped stem when no canonical country matches.
    /// </summary>
    public static string ResolveAddressTemplateCountryName(
        string fileName,
        IEnumerable<string>? canonicalCountries)
    {
        var stem = (fileName ?? string.Empty).Trim();
        if (stem.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^5];
        }

        if (canonicalCountries != null)
        {
            var scrubbedLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var country in canonicalCountries)
            {
                if (string.IsNullOrWhiteSpace(country)) continue;
                var scrubbed = ScrubCountryName(country);
                scrubbedLookup.TryAdd(scrubbed, country.Trim());
            }

            if (scrubbedLookup.TryGetValue(stem, out var exact))
            {
                return exact;
            }
        }

        return stem;
    }

    private static string ScrubCountryName(string country)
    {
        return Regex.Replace(country.Trim().ToLowerInvariant(), @"[\s-]+", "_");
    }

    /// <summary>
    /// Upserts a regional Address Template and enforces the single-default invariant per ERPNext PR #72054
    /// (<c>regional/address_template/setup.py: update_address_template</c>): when saving a template with
    /// <paramref name="isDefault"/> set to <c>true</c>, unsets <c>IsDefault</c> on all other templates so
    /// only one default Address Template remains active.
    /// </summary>
    public static IReadOnlyList<AddressTemplateEntry> UpsertAddressTemplateWithSingleDefault(
        IEnumerable<AddressTemplateEntry>? existingTemplates,
        string country,
        string templateHtml,
        bool isDefault)
    {
        var list = (existingTemplates ?? Enumerable.Empty<AddressTemplateEntry>()).ToList();
        var normalizedCountry = (country ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalizedCountry))
        {
            return list;
        }

        if (isDefault)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].IsDefault)
                {
                    list[i] = list[i] with { IsDefault = false };
                }
            }
        }

        var existingIndex = list.FindIndex(t =>
            string.Equals(t.Country, normalizedCountry, StringComparison.OrdinalIgnoreCase));
        var updated = new AddressTemplateEntry(normalizedCountry, templateHtml ?? string.Empty, isDefault);

        if (existingIndex >= 0)
        {
            list[existingIndex] = updated;
        }
        else
        {
            list.Add(updated);
        }

        return list;
    }

    /// <summary>
    /// Determines whether party dashboard billing/unpaid invoice totals may be shown to the caller
    /// per ERPNext PR #65349 (<c>accounts/party.py: get_dashboard_info</c>): requires doctype-level
    /// read permission (<c>ignore_share_permissions=True</c>) so a single shared invoice does not expose
    /// party-wide financial totals.
    /// </summary>
    public static bool CanViewPartyDashboardInvoiceTotals(bool hasDoctypeReadPermissionWithoutShare)
    {
        return hasDoctypeReadPermissionWithoutShare;
    }

    /// <summary>
    /// Indicates whether resolving a party's account currency should enforce Account doctype read
    /// permission per ERPNext PR #65349 (<c>accounts/party.py: get_party_account_currency</c>):
    /// returns <c>false</c> because internal party-account lookup must work for Stock Users saving
    /// Purchase Receipts without Account read permission.
    /// </summary>
    public static bool ShouldCheckAccountReadPermissionForPartyCurrency()
    {
        return false;
    }

    /// <summary>
    /// Resolves the Company Address lookup filter for a document per ERPNext PR #62703
    /// (<c>queries.js: company_address_query</c>): safely handles documents without an <c>items</c> table
    /// (such as Dunning) instead of throwing on null items, returning unfiltered (<c>null</c>) for drop-ship
    /// orders and filtering to <paramref name="companyId"/> otherwise.
    /// </summary>
    public static Guid? ResolveCompanyAddressQueryFilter(
        Guid? companyId,
        IEnumerable<bool>? itemDeliveredBySupplierFlags)
    {
        var isDropShip = itemDeliveredBySupplierFlags != null && itemDeliveredBySupplierFlags.Any(flag => flag);
        return isDropShip ? null : companyId;
    }
}

public sealed record AddressTemplateEntry(
    string Country,
    string TemplateHtml,
    bool IsDefault);
