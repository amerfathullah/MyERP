using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Core.Entities;
using MyERP.Core;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Purchasing;

[Authorize(MyERPPermissions.PurchaseInvoices.Default)]
public class PurchaseAnalyticsAppService : ApplicationService, IPurchaseAnalyticsAppService
{
    private readonly IRepository<PurchaseInvoice, Guid> _piRepo;
    private readonly IRepository<Supplier, Guid> _supplierRepo;
    private readonly IRepository<Item, Guid> _itemRepo;

    public PurchaseAnalyticsAppService(
        IRepository<PurchaseInvoice, Guid> piRepo,
        IRepository<Supplier, Guid> supplierRepo,
        IRepository<Item, Guid> itemRepo)
    {
        _piRepo = piRepo;
        _supplierRepo = supplierRepo;
        _itemRepo = itemRepo;
    }

    public async Task<PurchaseAnalyticsReportDto> GetReportAsync(PurchaseAnalyticsRequestDto input)
    {
        if (input.FromDate.Date > input.ToDate.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        var periods = GeneratePeriods(input.FromDate, input.ToDate, input.PeriodType);
        var useQty = string.Equals(input.ValueField, "Quantity", StringComparison.OrdinalIgnoreCase);

        var isBillingDate = string.Equals(input.PeriodBasedOn, "BillingDate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(input.PeriodBasedOn, "bill_date", StringComparison.OrdinalIgnoreCase);

        var piQuery = await _piRepo.GetQueryableAsync();
        var allInvoices = piQuery
            .Where(pi => pi.CompanyId == input.CompanyId
                && pi.Status == DocumentStatus.Posted
                && !pi.IsReturn
                && !pi.IsOpening)
            .ToList();

        // Effective date falls back to IssueDate (posting date) when bill date / FromDate is empty (ERPNext PR #60045 / commit 027e969735)
        var fromDay = input.FromDate.Date;
        var toDay = input.ToDate.Date;
        var invoices = allInvoices
            .Where(pi =>
            {
                var dt = (isBillingDate ? (pi.FromDate ?? pi.IssueDate) : pi.IssueDate).Date;
                return dt >= fromDay && dt <= toDay;
            })
            .ToList();

        var supplierNames = new Dictionary<Guid, string>();
        var itemNames = new Dictionary<Guid, string>();

        if (input.GroupBy == AnalyticsGroupBy.Customer)
        {
            var supplierIds = invoices.Select(pi => pi.SupplierId).Distinct().ToList();
            if (supplierIds.Count > 0)
            {
                var suppliers = (await _supplierRepo.GetQueryableAsync())
                    .Where(s => supplierIds.Contains(s.Id))
                    .Select(s => new { s.Id, s.Name })
                    .ToList();
                supplierNames = suppliers.ToDictionary(s => s.Id, s => s.Name);
            }
        }
        else if (input.GroupBy == AnalyticsGroupBy.Item)
        {
            var allItemIds = invoices.SelectMany(pi => pi.Items).Select(i => i.ItemId).Distinct().ToList();
            if (allItemIds.Count > 0)
            {
                var items = (await _itemRepo.GetQueryableAsync())
                    .Where(i => allItemIds.Contains(i.Id))
                    .Select(i => new { i.Id, i.ItemName })
                    .ToList();
                itemNames = items.ToDictionary(i => i.Id, i => i.ItemName);
            }
        }

        var rows = new List<PurchaseAnalyticsRowDto>();

        if (input.GroupBy == AnalyticsGroupBy.Customer)
        {
            var grouped = invoices.GroupBy(pi => pi.SupplierId);
            foreach (var g in grouped)
            {
                var row = BuildRow(g.Key.ToString(), supplierNames.GetValueOrDefault(g.Key, g.Key.ToString()[..8]),
                    g.ToList(), periods, useQty, isBillingDate);
                rows.Add(row);
            }
        }
        else if (input.GroupBy == AnalyticsGroupBy.Item)
        {
            var itemGroups = invoices
                .SelectMany(pi =>
                {
                    var invoiceDate = isBillingDate ? (pi.FromDate ?? pi.IssueDate) : pi.IssueDate;
                    var fx = pi.ExchangeRate > 0 ? pi.ExchangeRate : 1m;
                    return pi.Items.Select(item => new
                    {
                        InvoiceDate = invoiceDate,
                        item.ItemId,
                        item.Quantity,
                        Amount = item.Quantity * item.UnitPrice * fx
                    });
                })
                .GroupBy(x => x.ItemId);

            foreach (var g in itemGroups)
            {
                var periodValues = new List<decimal>();
                foreach (var period in periods)
                {
                    var periodItems = g.Where(x => x.InvoiceDate.Date >= period.From.Date && x.InvoiceDate.Date <= period.To.Date);
                    periodValues.Add(useQty ? periodItems.Sum(x => x.Quantity) : periodItems.Sum(x => x.Amount));
                }
                rows.Add(new PurchaseAnalyticsRowDto
                {
                    EntityId = g.Key.ToString(),
                    EntityName = itemNames.GetValueOrDefault(g.Key, g.Key.ToString()[..8]),
                    PeriodValues = periodValues,
                    Total = periodValues.Sum(),
                    Growth = CalculateGrowth(periodValues),
                });
            }
        }
        else if (input.GroupBy == AnalyticsGroupBy.ItemGroup)
        {
            var allItemIds = invoices.SelectMany(pi => pi.Items).Select(i => i.ItemId).Distinct().ToList();
            var itemGroupMap = new Dictionary<Guid, string>();
            if (allItemIds.Count > 0)
            {
                var items = (await _itemRepo.GetQueryableAsync())
                    .Where(i => allItemIds.Contains(i.Id))
                    .Select(i => new { i.Id, ItemGroup = !string.IsNullOrEmpty(i.ItemGroup) ? i.ItemGroup : "All Item Groups" })
                    .ToList();
                itemGroupMap = items.ToDictionary(i => i.Id, i => i.ItemGroup);
            }

            var itemGroups = invoices
                .SelectMany(pi =>
                {
                    var invoiceDate = isBillingDate ? (pi.FromDate ?? pi.IssueDate) : pi.IssueDate;
                    var fx = pi.ExchangeRate > 0 ? pi.ExchangeRate : 1m;
                    return pi.Items.Select(item => new
                    {
                        InvoiceDate = invoiceDate,
                        ItemGroup = itemGroupMap.GetValueOrDefault(item.ItemId, "All Item Groups"),
                        item.Quantity,
                        Amount = item.Quantity * item.UnitPrice * fx,
                    });
                })
                .GroupBy(x => x.ItemGroup);

            foreach (var g in itemGroups)
            {
                var periodValues = new List<decimal>();
                foreach (var period in periods)
                {
                    var periodItems = g.Where(x => x.InvoiceDate.Date >= period.From.Date && x.InvoiceDate.Date <= period.To.Date);
                    periodValues.Add(useQty ? periodItems.Sum(x => x.Quantity) : periodItems.Sum(x => x.Amount));
                }
                rows.Add(new PurchaseAnalyticsRowDto
                {
                    EntityId = g.Key,
                    EntityName = g.Key,
                    PeriodValues = periodValues,
                    Total = periodValues.Sum(),
                    Growth = CalculateGrowth(periodValues),
                });
            }
        }
        else
        {
            var grouped = invoices.GroupBy(pi => pi.SupplierId);
            foreach (var g in grouped)
            {
                var row = BuildRow(g.Key.ToString(), supplierNames.GetValueOrDefault(g.Key, g.Key.ToString()[..8]),
                    g.ToList(), periods, useQty, isBillingDate);
                rows.Add(row);
            }
        }

        // Filter by entity IDs if specified (ERPNext commit 3f29cdf8d2)
        if (input.EntityIds != null && input.EntityIds.Count > 0)
        {
            var entitySet = input.EntityIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            rows = rows.Where(r => entitySet.Contains(r.EntityId) || entitySet.Contains(r.EntityName)).ToList();
        }

        rows = rows.OrderByDescending(r => r.Total).ToList();

        var periodTotals = new List<decimal>();
        for (int i = 0; i < periods.Count; i++)
            periodTotals.Add(rows.Sum(r => r.PeriodValues.Count > i ? r.PeriodValues[i] : 0m));

        return new PurchaseAnalyticsReportDto
        {
            PeriodLabels = periods.Select(p => p.Label).ToList(),
            Rows = rows,
            GrandTotal = rows.Sum(r => r.Total),
            PeriodTotals = periodTotals,
        };
    }

    private static PurchaseAnalyticsRowDto BuildRow(string entityId, string entityName, List<PurchaseInvoice> invoices,
        List<PeriodRange> periods, bool useQty, bool isBillingDate)
    {
        var periodValues = new List<decimal>();
        foreach (var period in periods)
        {
            var periodInvoices = invoices.Where(pi =>
            {
                var dt = (isBillingDate ? (pi.FromDate ?? pi.IssueDate) : pi.IssueDate).Date;
                return dt >= period.From.Date && dt <= period.To.Date;
            });
            if (useQty)
                periodValues.Add(periodInvoices.SelectMany(pi => pi.Items).Sum(i => i.Quantity));
            else
                periodValues.Add(periodInvoices.Sum(pi => pi.GrandTotal * (pi.ExchangeRate > 0 ? pi.ExchangeRate : 1m)));
        }

        return new PurchaseAnalyticsRowDto
        {
            EntityId = entityId,
            EntityName = entityName,
            PeriodValues = periodValues,
            Total = periodValues.Sum(),
            Growth = CalculateGrowth(periodValues),
        };
    }

    private static decimal CalculateGrowth(List<decimal> values)
    {
        if (values.Count < 2) return 0;
        var first = values.First();
        var last = values.Last();
        if (first == 0 && last > 0) return 100;
        if (first == 0 && last < 0) return -100;
        if (first == 0) return 0;
        return Math.Round((last - first) / first * 100, 1);
    }

    private static List<PeriodRange> GeneratePeriods(DateTime from, DateTime to, AnalyticsPeriodType periodType)
    {
        var periods = new List<PeriodRange>();
        var current = from;

        while (current <= to)
        {
            DateTime periodStart = current;
            DateTime periodEnd;
            string label;

            switch (periodType)
            {
                case AnalyticsPeriodType.Monthly:
                    periodEnd = new DateTime(current.Year, current.Month, DateTime.DaysInMonth(current.Year, current.Month));
                    label = current.ToString("MMM yyyy");
                    current = periodEnd.AddDays(1);
                    break;
                case AnalyticsPeriodType.Quarterly:
                    int quarter = ((current.Month - 1) / 3) + 1;
                    int endMonth = quarter * 3;
                    periodEnd = new DateTime(current.Year, endMonth, DateTime.DaysInMonth(current.Year, endMonth));
                    label = $"Q{quarter} {current.Year}";
                    current = periodEnd.AddDays(1);
                    break;
                default:
                    periodEnd = new DateTime(current.Year, 12, 31);
                    label = current.Year.ToString();
                    current = periodEnd.AddDays(1);
                    break;
            }

            if (periodEnd > to) periodEnd = to;
            periods.Add(new PeriodRange(Start: periodStart, End: periodEnd, Label: label));
        }

        return periods;
    }

    private record PeriodRange(DateTime Start, DateTime End, string Label)
    {
        public DateTime From => Start;
        public DateTime To => End;
    }
}
