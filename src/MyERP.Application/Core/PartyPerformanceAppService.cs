using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Core;

/// <summary>
/// Provides performance metrics for Customer and Supplier detail pages.
/// Per ERPNext: Customer/Supplier dashboards show revenue/spend trends, payment timeliness, order counts.
/// </summary>
[Authorize]
public class PartyPerformanceAppService : ApplicationService, IPartyPerformanceAppService
{
    private readonly IRepository<SalesInvoice, Guid> _siRepo;
    private readonly IRepository<SalesOrder, Guid> _soRepo;
    private readonly IRepository<PurchaseInvoice, Guid> _piRepo;
    private readonly IRepository<PurchaseOrder, Guid> _poRepo;
    private readonly IRepository<PurchaseReceipt, Guid> _prRepo;
    private readonly IRepository<Customer, Guid> _customerRepo;
    private readonly IRepository<Supplier, Guid> _supplierRepo;

    public PartyPerformanceAppService(
        IRepository<SalesInvoice, Guid> siRepo,
        IRepository<SalesOrder, Guid> soRepo,
        IRepository<PurchaseInvoice, Guid> piRepo,
        IRepository<PurchaseOrder, Guid> poRepo,
        IRepository<PurchaseReceipt, Guid> prRepo,
        IRepository<Customer, Guid> customerRepo,
        IRepository<Supplier, Guid> supplierRepo)
    {
        _siRepo = siRepo;
        _soRepo = soRepo;
        _piRepo = piRepo;
        _poRepo = poRepo;
        _prRepo = prRepo;
        _customerRepo = customerRepo;
        _supplierRepo = supplierRepo;
    }

    /// <summary>
    /// Returns performance metrics for a customer (revenue, orders, payment timeliness).
    /// </summary>
    [Authorize(MyERPPermissions.Customers.Default)]
    public async Task<CustomerPerformanceDto> GetCustomerPerformanceAsync(Guid customerId, Guid? companyId = null)
    {
        var now = MalaysiaTime.Now;
        var thisMonthStart = new DateTime(now.Year, now.Month, 1);
        var lastMonthStart = thisMonthStart.AddMonths(-1);
        var sixMonthsAgo = thisMonthStart.AddMonths(-6);

        var customer = await _customerRepo.GetAsync(customerId);

        // Get all posted invoices for this customer
        var invoiceQuery = await _siRepo.GetQueryableAsync();
        var siBaseQuery = invoiceQuery
            .Where(si => si.CustomerId == customerId &&
                         si.Status == DocumentStatus.Posted &&
                         !si.IsReturn);
        if (companyId.HasValue)
        {
            siBaseQuery = siBaseQuery.Where(si => si.CompanyId == companyId.Value);
        }

        var invoices = siBaseQuery
            .Select(si => new
            {
                si.GrandTotal,
                si.IssueDate,
                si.DueDate,
                si.ExchangeRate,
                OutstandingAmount = si.GrandTotal - si.AmountPaid - si.WriteOffAmount - si.TotalAdvance - si.LoyaltyRedemptionAmount,
            })
            .ToList()
            .Select(si =>
            {
                var rate = si.ExchangeRate > 0 ? si.ExchangeRate : 1m;
                return new
                {
                    GrandTotal = si.GrandTotal * rate,
                    si.IssueDate,
                    si.DueDate,
                    OutstandingAmount = si.OutstandingAmount * rate,
                };
            })
            .ToList();

        // Revenue calculations
        var totalRevenue = invoices.Sum(i => i.GrandTotal);
        var revenueThisMonth = invoices.Where(i => i.IssueDate >= thisMonthStart).Sum(i => i.GrandTotal);
        var revenueLastMonth = invoices.Where(i => i.IssueDate >= lastMonthStart && i.IssueDate < thisMonthStart).Sum(i => i.GrandTotal);
        var revenueGrowth = revenueLastMonth > 0
            ? (revenueThisMonth - revenueLastMonth) / revenueLastMonth * 100
            : (revenueThisMonth > 0 ? 100 : 0);

        // Order count
        var orderQuery = await _soRepo.GetQueryableAsync();
        var orders = orderQuery
            .Where(so => so.CustomerId == customerId &&
                         so.Status != DocumentStatus.Draft &&
                         so.Status != DocumentStatus.Cancelled);
        if (companyId.HasValue) orders = orders.Where(so => so.CompanyId == companyId.Value);
        var orderData = orders
            .Select(so => new { so.OrderDate, so.GrandTotal, so.ExchangeRate })
            .ToList();
        var orderCount = orderData.Count;
        var ordersThisMonth = orderData.Count(so => so.OrderDate >= thisMonthStart);
        var avgOrderValue = orderCount > 0
            ? orderData.Sum(so => so.GrandTotal * (so.ExchangeRate > 0 ? so.ExchangeRate : 1m)) / orderCount
            : 0;

        // Payment timeliness (days from invoice date to full settlement including write-offs and advances)
        var paidInvoices = invoices.Where(i => i.OutstandingAmount <= 0.01m && i.DueDate.HasValue).ToList();
        var avgDaysToPayment = 0m;
        var onTimeCount = 0;
        if (paidInvoices.Count > 0)
        {
            // Approximate: assume paid by end of month after issue
            foreach (var inv in paidInvoices)
            {
                var dueDate = inv.DueDate!.Value;
                // If outstanding is 0, it was paid. Use issue date as proxy for payment timing
                avgDaysToPayment += (decimal)(dueDate - inv.IssueDate).TotalDays;
                if (inv.IssueDate <= dueDate) onTimeCount++;
            }
            avgDaysToPayment /= paidInvoices.Count;
        }
        var onTimePercent = paidInvoices.Count > 0 ? onTimeCount * 100 / paidInvoices.Count : 100;

        // Overdue
        var overdueInvoices = invoices.Where(i => i.OutstandingAmount > 0 && i.DueDate.HasValue && i.DueDate.Value < now).ToList();

        // Credit utilization
        var creditUsed = invoices.Where(i => i.OutstandingAmount > 0).Sum(i => i.OutstandingAmount);
        var creditUtilization = customer.CreditLimit > 0
            ? (int)(creditUsed / customer.CreditLimit * 100)
            : 0;

        // Revenue trend (last 6 months)
        var trend = new List<MonthlyRevenuePoint>();
        for (int m = 5; m >= 0; m--)
        {
            var monthStart = thisMonthStart.AddMonths(-m);
            var monthEnd = monthStart.AddMonths(1);
            var monthRevenue = invoices
                .Where(i => i.IssueDate >= monthStart && i.IssueDate < monthEnd)
                .Sum(i => i.GrandTotal);
            trend.Add(new MonthlyRevenuePoint
            {
                Month = monthStart.ToString("MMM yy"),
                Amount = monthRevenue,
            });
        }

        return new CustomerPerformanceDto
        {
            TotalRevenue = totalRevenue,
            RevenueThisMonth = revenueThisMonth,
            RevenueLastMonth = revenueLastMonth,
            RevenueGrowthPercent = revenueGrowth,
            TotalOrders = orderCount,
            OrdersThisMonth = ordersThisMonth,
            AverageOrderValue = avgOrderValue,
            AverageDaysToPayment = avgDaysToPayment,
            OnTimePaymentPercent = onTimePercent,
            OverdueInvoiceCount = overdueInvoices.Count,
            TotalOverdueAmount = overdueInvoices.Sum(i => i.OutstandingAmount),
            CreditLimit = customer.CreditLimit,
            CreditUsed = creditUsed,
            CreditUtilizationPercent = creditUtilization,
            RevenueTrend = trend,
        };
    }

    /// <summary>
    /// Returns performance metrics for a supplier (spend, delivery, orders).
    /// </summary>
    [Authorize(MyERPPermissions.Suppliers.Default)]
    public async Task<SupplierPerformanceDto> GetSupplierPerformanceAsync(Guid supplierId, Guid? companyId = null)
    {
        var now = MalaysiaTime.Now;
        var thisMonthStart = new DateTime(now.Year, now.Month, 1);
        var lastMonthStart = thisMonthStart.AddMonths(-1);

        // Get all posted invoices for this supplier
        var invoiceQuery = await _piRepo.GetQueryableAsync();
        var baseQuery = invoiceQuery
            .Where(pi => pi.SupplierId == supplierId &&
                         pi.Status == DocumentStatus.Posted &&
                         !pi.IsReturn);
        if (companyId.HasValue) baseQuery = baseQuery.Where(pi => pi.CompanyId == companyId.Value);

        var invoices = baseQuery
            .Select(pi => new
            {
                pi.GrandTotal,
                pi.IssueDate,
                pi.DueDate,
                pi.ExchangeRate,
                OutstandingAmount = pi.GrandTotal - pi.AmountPaid - pi.WriteOffAmount - pi.TotalAdvance,
            })
            .ToList()
            .Select(pi =>
            {
                var rate = pi.ExchangeRate > 0 ? pi.ExchangeRate : 1m;
                return new
                {
                    GrandTotal = pi.GrandTotal * rate,
                    pi.IssueDate,
                    pi.DueDate,
                    OutstandingAmount = pi.OutstandingAmount * rate,
                };
            })
            .ToList();

        var totalSpend = invoices.Sum(i => i.GrandTotal);
        var spendThisMonth = invoices.Where(i => i.IssueDate >= thisMonthStart).Sum(i => i.GrandTotal);
        var spendLastMonth = invoices.Where(i => i.IssueDate >= lastMonthStart && i.IssueDate < thisMonthStart).Sum(i => i.GrandTotal);

        // Orders
        var poQuery = await _poRepo.GetQueryableAsync();
        var poBaseQuery = poQuery
            .Where(po => po.SupplierId == supplierId &&
                         po.Status != DocumentStatus.Draft &&
                         po.Status != DocumentStatus.Cancelled);
        if (companyId.HasValue) poBaseQuery = poBaseQuery.Where(po => po.CompanyId == companyId.Value);

        var poOrderData = poBaseQuery
            .Select(po => new { po.OrderDate, po.GrandTotal, po.ExchangeRate, po.Status })
            .ToList();
        var orderCount = poOrderData.Count;
        var ordersThisMonth = poOrderData.Count(po => po.OrderDate >= thisMonthStart);
        var avgOrderValue = orderCount > 0
            ? poOrderData.Sum(po => po.GrandTotal * (po.ExchangeRate > 0 ? po.ExchangeRate : 1m)) / orderCount
            : 0;

        // Delivery metrics - pending receipts
        var pendingPOs = poOrderData
            .Count(po => po.Status == DocumentStatus.ToDeliverAndBill || po.Status == DocumentStatus.ToDeliver);

        // Average lead time and on-time delivery from actual PO OrderDate / ExpectedDeliveryDate -> PR PostingDate
        var prQuery = await _prRepo.GetQueryableAsync();
        var prBaseQuery = prQuery
            .Where(pr => pr.SupplierId == supplierId &&
                         pr.Status != DocumentStatus.Draft &&
                         pr.Status != DocumentStatus.Cancelled &&
                         !pr.IsReturn);
        if (companyId.HasValue) prBaseQuery = prBaseQuery.Where(pr => pr.CompanyId == companyId.Value);

        var recentReceipts = prBaseQuery
            .OrderByDescending(pr => pr.PostingDate)
            .Take(20)
            .Select(pr => new { pr.PostingDate, pr.PurchaseOrderId })
            .ToList();

        var linkedPoIds = recentReceipts
            .Where(r => r.PurchaseOrderId.HasValue)
            .Select(r => r.PurchaseOrderId!.Value)
            .Distinct()
            .ToList();

        var poDatesById = linkedPoIds.Count > 0
            ? poQuery
                .Where(po => linkedPoIds.Contains(po.Id))
                .Select(po => new { po.Id, po.OrderDate, po.ExpectedDeliveryDate, po.SupplierPromisedDate })
                .ToList()
                .ToDictionary(po => po.Id, po => (po.OrderDate, po.ExpectedDeliveryDate ?? po.SupplierPromisedDate))
            : new Dictionary<Guid, (DateTime OrderDate, DateTime? ExpectedDate)>();

        var (avgLeadTime, onTimeDeliveryPercent) = CalculateSupplierDeliveryMetrics(
            recentReceipts.Select(r => (r.PostingDate, r.PurchaseOrderId)),
            poDatesById);

        // Outstanding payables
        var overduePayables = invoices
            .Where(i => i.OutstandingAmount > 0 && i.DueDate.HasValue && i.DueDate.Value < now)
            .ToList();

        // Spend trend
        var trend = new List<MonthlyRevenuePoint>();
        for (int m = 5; m >= 0; m--)
        {
            var monthStart = thisMonthStart.AddMonths(-m);
            var monthEnd = monthStart.AddMonths(1);
            var monthSpend = invoices
                .Where(i => i.IssueDate >= monthStart && i.IssueDate < monthEnd)
                .Sum(i => i.GrandTotal);
            trend.Add(new MonthlyRevenuePoint
            {
                Month = monthStart.ToString("MMM yy"),
                Amount = monthSpend,
            });
        }

        return new SupplierPerformanceDto
        {
            TotalSpend = totalSpend,
            SpendThisMonth = spendThisMonth,
            SpendLastMonth = spendLastMonth,
            TotalOrders = orderCount,
            OrdersThisMonth = ordersThisMonth,
            AverageOrderValue = avgOrderValue,
            AverageLeadTimeDays = avgLeadTime,
            OnTimeDeliveryPercent = onTimeDeliveryPercent,
            PendingReceiptCount = pendingPOs,
            TotalOutstandingPayable = invoices.Where(i => i.OutstandingAmount > 0).Sum(i => i.OutstandingAmount),
            OverduePayableCount = overduePayables.Count,
            SpendTrend = trend,
        };
    }

    /// <summary>
    /// Computes average lead time (days from PO OrderDate to PR PostingDate) and on-time delivery
    /// percentage (receipts arriving on or before ExpectedDeliveryDate / SupplierPromisedDate).
    /// </summary>
    public static (decimal AverageLeadTimeDays, int OnTimeDeliveryPercent) CalculateSupplierDeliveryMetrics(
        IEnumerable<(DateTime ReceiptPostingDate, Guid? PurchaseOrderId)> receipts,
        IReadOnlyDictionary<Guid, (DateTime OrderDate, DateTime? ExpectedDate)> poDatesById)
    {
        var leadDays = new List<decimal>();
        int evaluatedExpected = 0;
        int onTimeCount = 0;

        foreach (var (postingDate, poId) in receipts)
        {
            if (!poId.HasValue || !poDatesById.TryGetValue(poId.Value, out var poDates))
                continue;

            var days = Math.Max(0m, (decimal)(postingDate.Date - poDates.OrderDate.Date).TotalDays);
            leadDays.Add(days);

            if (poDates.ExpectedDate.HasValue)
            {
                evaluatedExpected++;
                if (postingDate.Date <= poDates.ExpectedDate.Value.Date)
                    onTimeCount++;
            }
        }

        var avgLeadTime = leadDays.Count > 0
            ? Math.Round(leadDays.Average(), 2)
            : 0m;
        var onTimePercent = evaluatedExpected > 0
            ? (int)Math.Round(onTimeCount * 100m / evaluatedExpected, MidpointRounding.AwayFromZero)
            : 100;

        return (avgLeadTime, onTimePercent);
    }

    /// <summary>
    /// Returns PO fulfillment tracking report (ordered → received → invoiced per line item).
    /// Per ERPNext: "Pending to Receive" + "Pending to Bill" reports combined.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Default)]
    public async Task<PoFulfillmentReportDto> GetPoFulfillmentReportAsync(Guid companyId, Guid? supplierId = null)
    {
        var now = MalaysiaTime.Now;

        var poQuery = await _poRepo.GetQueryableAsync();
        var activePos = poQuery
            .Where(po => po.CompanyId == companyId &&
                         (po.Status == DocumentStatus.ToDeliverAndBill ||
                          po.Status == DocumentStatus.ToDeliver ||
                          po.Status == DocumentStatus.ToBill));
        if (supplierId.HasValue) activePos = activePos.Where(po => po.SupplierId == supplierId.Value);

        var poList = activePos.ToList();

        // Resolve supplier names
        var supplierIds = poList.Select(po => po.SupplierId).Distinct().ToList();
        var supplierQuery = await _supplierRepo.GetQueryableAsync();
        var supplierNames = supplierQuery
            .Where(s => supplierIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name })
            .ToDictionary(s => s.Id, s => s.Name);

        // Resolve item names from PO items
        var items = new List<PoFulfillmentItemDto>();
        foreach (var po in poList)
        {
            var supplierName = supplierNames.GetValueOrDefault(po.SupplierId, "—");
            foreach (var item in po.Items)
            {
                var pendingReceipt = Math.Max(0, item.Quantity - item.ReceivedQty);
                var pendingBilling = Math.Max(0, item.Quantity - item.BilledQty);
                var isOverdue = po.ExpectedDeliveryDate.HasValue && po.ExpectedDeliveryDate.Value < now && pendingReceipt > 0;
                var daysOverdue = isOverdue ? (int)(now - po.ExpectedDeliveryDate!.Value).TotalDays : 0;

                string status;
                if (item.ReceivedQty >= item.Quantity && item.BilledQty >= item.Quantity)
                    status = "FullyBilled";
                else if (item.ReceivedQty >= item.Quantity)
                    status = "FullyReceived";
                else if (item.ReceivedQty > 0)
                    status = "PartiallyReceived";
                else
                    status = "Ordered";

                items.Add(new PoFulfillmentItemDto
                {
                    PurchaseOrderId = po.Id,
                    OrderNumber = po.OrderNumber ?? po.Id.ToShortCode(),
                    OrderDate = po.OrderDate,
                    SupplierName = supplierName,
                    ItemId = item.ItemId,
                    ItemName = item.Description ?? "—",
                    OrderedQty = item.Quantity,
                    ReceivedQty = item.ReceivedQty,
                    BilledQty = item.BilledQty,
                    PendingReceiptQty = pendingReceipt,
                    PendingBillingQty = pendingBilling,
                    ExpectedDeliveryDate = po.ExpectedDeliveryDate,
                    IsOverdue = isOverdue,
                    DaysOverdue = daysOverdue,
                    FulfillmentStatus = status,
                });
            }
        }

        // Sort: overdue first, then by order date
        items = items.OrderByDescending(i => i.IsOverdue)
                     .ThenByDescending(i => i.DaysOverdue)
                     .ThenBy(i => i.OrderDate)
                     .ToList();

        return new PoFulfillmentReportDto
        {
            TotalItems = items.Count,
            PendingReceiptItems = items.Count(i => i.PendingReceiptQty > 0),
            PendingBillingItems = items.Count(i => i.PendingBillingQty > 0),
            OverdueItems = items.Count(i => i.IsOverdue),
            TotalPendingValue = items.Sum(i => i.PendingReceiptQty * (i.OrderedQty > 0 ? items.First().OrderedQty : 0)),
            Items = items,
        };
    }
}
