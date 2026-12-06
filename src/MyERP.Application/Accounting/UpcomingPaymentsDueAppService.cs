using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.PurchaseInvoices.Default)]
public class UpcomingPaymentsDueAppService : ApplicationService, IUpcomingPaymentsDueAppService
{
    private readonly IRepository<PurchaseInvoice, Guid> _piRepo;
    private readonly IRepository<Supplier, Guid> _supplierRepo;

    public UpcomingPaymentsDueAppService(
        IRepository<PurchaseInvoice, Guid> piRepo,
        IRepository<Supplier, Guid> supplierRepo)
    {
        _piRepo = piRepo;
        _supplierRepo = supplierRepo;
    }

    public async Task<UpcomingPaymentsDueReportDto> GetReportAsync(GetUpcomingPaymentsDueInput input)
    {
        var today = DateTime.UtcNow.Date;
        var endDateExclusive = DateRangeHelper.ExclusiveNextDay(today.AddDays(input.DaysAhead));

        // Get posted invoices with outstanding balance, due within window (or overdue)
        var queryable = await _piRepo.GetQueryableAsync();
        var invoices = queryable
            .Where(pi => pi.CompanyId == input.CompanyId
                         && pi.Status == Core.DocumentStatus.Posted
                         && !pi.IsReturn
                         && (pi.GrandTotal - pi.AmountPaid - pi.WriteOffAmount - pi.TotalAdvance) > 0.01m
                         && pi.DueDate != null
                         && pi.DueDate < endDateExclusive)
            .Select(pi => new
            {
                pi.Id,
                pi.InvoiceNumber,
                pi.SupplierId,
                pi.DueDate,
                pi.GrandTotal,
                pi.AmountPaid,
                pi.WriteOffAmount,
                pi.TotalAdvance,
                pi.CurrencyCode,
                pi.ExchangeRate,
            })
            .ToList();

        if (input.SupplierId.HasValue)
        {
            invoices = invoices.Where(i => i.SupplierId == input.SupplierId.Value).ToList();
        }

        // Resolve supplier names
        var supplierIds = invoices.Select(i => i.SupplierId).Distinct().ToList();
        var supplierQueryable = await _supplierRepo.GetQueryableAsync();
        var supplierNames = supplierQueryable
            .Where(s => supplierIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name })
            .ToList()
            .ToDictionary(s => s.Id, s => s.Name);

        // Map to DTOs with week grouping
        var endOfThisWeek = today.AddDays(7 - (int)today.DayOfWeek);
        var endOfNextWeek = endOfThisWeek.AddDays(7);
        var next30DaysCutoff = today.AddDays(30);

        var result = new UpcomingPaymentsDueReportDto();
        var items = new List<UpcomingPaymentDueDto>();

        foreach (var inv in invoices.OrderBy(i => i.DueDate))
        {
            var outstanding = inv.GrandTotal - inv.AmountPaid - inv.WriteOffAmount - inv.TotalAdvance;
            var fx = inv.ExchangeRate > 0 ? inv.ExchangeRate : 1m;
            var baseOutstanding = Math.Round(outstanding * fx, 2, MidpointRounding.AwayFromZero);
            var dueDate = inv.DueDate!.Value;
            var daysUntilDue = (dueDate - today).Days;
            var isOverdue = dueDate < today;

            string weekLabel;
            if (isOverdue)
            {
                weekLabel = "Overdue";
                result.TotalOverdue += baseOutstanding;
            }
            else if (dueDate <= endOfThisWeek)
            {
                weekLabel = "This Week";
                result.TotalDueThisWeek += baseOutstanding;
            }
            else if (dueDate <= endOfNextWeek)
            {
                weekLabel = "Next Week";
                result.TotalDueNextWeek += baseOutstanding;
            }
            else
            {
                weekLabel = $"Week of {dueDate.AddDays(-(int)dueDate.DayOfWeek):dd MMM}";
            }

            if (dueDate.Date <= next30DaysCutoff)
            {
                result.TotalDueNext30Days += baseOutstanding;
            }

            items.Add(new UpcomingPaymentDueDto
            {
                InvoiceId = inv.Id,
                InvoiceNumber = inv.InvoiceNumber ?? inv.Id.ToString()[..8],
                SupplierId = inv.SupplierId,
                SupplierName = supplierNames.GetValueOrDefault(inv.SupplierId, "—"),
                DueDate = dueDate,
                OutstandingAmount = outstanding,
                GrandTotal = inv.GrandTotal,
                CurrencyCode = inv.CurrencyCode,
                DaysUntilDue = daysUntilDue,
                WeekLabel = weekLabel,
                IsOverdue = isOverdue,
            });
        }

        result.Invoices = items;
        result.InvoiceCount = items.Count;
        result.SupplierCount = supplierIds.Count;

        return result;
    }
}
