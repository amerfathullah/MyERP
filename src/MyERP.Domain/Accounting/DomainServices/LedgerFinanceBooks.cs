using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Picks the ledger lines a report covers. Every finance book repeats the same cost in its own entries,
/// so a report that adds up all books counts it more than once.
/// </summary>
public static class LedgerFinanceBooks
{
    /// <summary>
    /// Books of a report without a finance book filter: lines without a book and those of the company's
    /// default book, as ERPNext reports do with "Include Default FB Entries" ticked.
    /// </summary>
    public static async Task<HashSet<string>> GetDefaultAsync(
        IRepository<FinanceBook, Guid>? financeBookRepository, Guid companyId)
    {
        var books = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { string.Empty };
        if (financeBookRepository == null)
            return books;

        var defaults = await financeBookRepository.GetListAsync(fb => fb.CompanyId == companyId && fb.IsDefault);
        var name = defaults?.FirstOrDefault()?.Name;
        if (!string.IsNullOrWhiteSpace(name))
            books.Add(name.Trim());

        return books;
    }

    /// <summary>
    /// Books of a report for one finance book: lines without a book and those of the given one, which takes the
    /// place of the default book. Covers the default book when none is given.
    /// </summary>
    public static async Task<HashSet<string>> GetAsync(
        IRepository<FinanceBook, Guid>? financeBookRepository, Guid companyId, string? financeBook) =>
        string.IsNullOrWhiteSpace(financeBook)
            ? await GetDefaultAsync(financeBookRepository, companyId)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { string.Empty, financeBook.Trim() };

    public static bool Includes(this HashSet<string> books, JournalEntryLine line) =>
        books.Contains(line.FinanceBook?.Trim() ?? string.Empty);
}
