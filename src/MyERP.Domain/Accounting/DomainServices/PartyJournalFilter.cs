using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Accounting.Entities;
using MyERP.Core;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Party reports that list invoices and payments themselves add only the journals that are not the ledger
/// of those documents; the ledger journal of an invoice or payment names its party too and would count the
/// same amount twice.
/// </summary>
public static class PartyJournalFilter
{
    private static readonly HashSet<string> SelfLedgerDocuments = new(StringComparer.OrdinalIgnoreCase)
    {
        "SalesInvoice", "PurchaseInvoice", "PaymentEntry",
    };

    /// <summary>
    /// Posted journals before <paramref name="before"/> that name the party, without the ledger of invoices
    /// and payments. Exchange gain/loss, write-off and common party journals stay: no document row shows them.
    /// </summary>
    public static List<JournalEntry> GetPartyAdjustments(
        IQueryable<JournalEntry> journals, Guid companyId, string partyType, Guid partyId, DateTime before)
    {
        var candidates = journals
            .Where(j => j.CompanyId == companyId
                && j.Status == DocumentStatus.Posted
                && j.PostingDate < before
                && j.Lines.Any(l => l.PartyType == partyType && l.PartyId == partyId))
            .ToList();
        var byId = candidates.ToDictionary(j => j.Id);

        return candidates
            .Where(j => !IsDocumentLedger(
                // A contra entry carries the same lines and posting date as its original and shares its fate.
                j.ReversalOfId is { } originalId && byId.TryGetValue(originalId, out var original) ? original : j))
            .ToList();
    }

    private static bool IsDocumentLedger(JournalEntry journal)
        => journal.ReferenceType != null
            && SelfLedgerDocuments.Contains(journal.ReferenceType)
            && string.IsNullOrEmpty(journal.EntryNumber)
            && journal.VoucherType != JournalEntryVoucherType.ExchangeGainOrLoss
            && journal.Narration?.StartsWith(CommonPartyAccountingService.JournalNarration, StringComparison.Ordinal) != true;
}
