using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using MyERP.Settings;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Settings;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Validates customer credit limit before allowing transaction submission.
/// Credit limit check is enforced at SO submit, DN submit, and SI submit (per ERPNext rules).
/// Resolution: per-company CustomerCreditLimit → fallback to Customer.CreditLimit (global).
/// Per DO-NOT: "Implement credit limit check only at SO — must also enforce at DN and SI submit"
/// </summary>
public class CreditLimitService : DomainService
{
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<SalesOrder, Guid> _orderRepository;
    private readonly IRepository<CustomerCreditLimit, Guid> _creditLimitRepository;
    private readonly ISettingProvider _settingProvider;

    public CreditLimitService(
        IRepository<Customer, Guid> customerRepository,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IRepository<SalesOrder, Guid> orderRepository,
        IRepository<CustomerCreditLimit, Guid> creditLimitRepository,
        ISettingProvider settingProvider)
    {
        _customerRepository = customerRepository;
        _invoiceRepository = invoiceRepository;
        _orderRepository = orderRepository;
        _creditLimitRepository = creditLimitRepository;
        _settingProvider = settingProvider;
    }

    /// <summary>
    /// Validates that the customer's credit limit is not exceeded by the new transaction amount.
    /// Resolution chain: per-company CustomerCreditLimit → Customer.CreditLimit (global fallback).
    /// Per-company bypass flag, and the configured Credit Controller role, both skip the check
    /// entirely (blanket bypass, enforced nowhere). Customer.BypassCreditLimitCheckAtSalesOrder
    /// is narrower — pass isAtSalesOrder=true only from the Sales Order submit call site; Delivery
    /// Note and Sales Invoice submit must keep calling this with isAtSalesOrder=false (the default)
    /// so they still enforce the limit even for a customer whose SO check is bypassed.
    /// Outstanding = sum of unpaid posted invoices for the company.
    /// </summary>
    public virtual async Task ValidateCreditLimitAsync(
        Guid customerId, decimal newTransactionAmount, Guid? companyId = null,
        string[]? currentUserRoles = null, bool isAtSalesOrder = false)
    {
        await ValidateCreditLimitAsync(
            customerId, newTransactionAmount, companyId, currentUserRoles,
            isAtSalesOrder, linkedSalesOrderIds: null, linkedSalesOrderItemIds: null, isDeliveryNote: false);
    }

    public virtual async Task ValidateCreditLimitAsync(
        Guid customerId, decimal newTransactionAmount, Guid? companyId,
        string[]? currentUserRoles, bool isAtSalesOrder,
        IReadOnlyCollection<Guid>? linkedSalesOrderIds,
        IReadOnlyCollection<Guid>? linkedSalesOrderItemIds = null,
        bool isDeliveryNote = false)
    {
        var customer = await _customerRepository.GetAsync(customerId);

        var controllerRole = await _settingProvider.GetOrNullAsync(MyERPSettings.Selling.CreditControllerRole);
        if (!string.IsNullOrWhiteSpace(controllerRole) && currentUserRoles != null
            && currentUserRoles.Contains(controllerRole, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        if (isAtSalesOrder && customer.BypassCreditLimitCheckAtSalesOrder)
            return;

        var (creditLimit, bypass) = await GetResolvedCreditLimitAsync(customerId, companyId);

        // Bypass flag = no limit check for this company
        if (bypass)
            return;

        // No limit set = unlimited credit (0 = no enforcement)
        if (creditLimit <= 0)
            return;

        var outstanding = await GetCustomerOutstandingAsync(customerId, companyId);

        // Avoid double-counting exposure already represented in GetCustomerOutstandingAsync via linked Sales Orders:
        // - When customer does NOT bypass SO credit check, linked SO unbilled exposure is already in outstanding.
        // - When customer DOES bypass SO credit check, linked SO exposure in outstanding is delivered-but-unbilled:
        //   for a new Delivery Note, its delivery is not yet reflected in SO DeliveredQty (covered = 0);
        //   for a Sales Invoice, delivered-but-unbilled SO exposure already covers the invoiced delivery.
        var incrementalAmount = newTransactionAmount;
        var hasLinkedSos = (linkedSalesOrderIds != null && linkedSalesOrderIds.Count > 0)
            || (linkedSalesOrderItemIds != null && linkedSalesOrderItemIds.Count > 0);
        if (hasLinkedSos && !(isDeliveryNote && customer.BypassCreditLimitCheckAtSalesOrder))
        {
            var coveredByLinkedSos = await GetSalesOrderExposureAsync(
                customerId, companyId, customer.BypassCreditLimitCheckAtSalesOrder,
                linkedSalesOrderIds, linkedSalesOrderItemIds);
            incrementalAmount = Math.Max(0m, newTransactionAmount - coveredByLinkedSos);
        }

        var totalExposure = outstanding + incrementalAmount;

        if (totalExposure > creditLimit)
        {
            throw new BusinessException("MyERP:03002")
                .WithData("customerName", customer.Name)
                .WithData("creditLimit", creditLimit)
                .WithData("outstanding", outstanding)
                .WithData("newAmount", incrementalAmount);
        }
    }

    /// <summary>
    /// Validates that the customer does not have overdue invoices exceeding the configured threshold.
    /// Per ERPNext check_overdue_billing_threshold(): blocks new SI when overdue amount exceeds threshold.
    /// Gated by Accounts Settings.EnableOverdueBillingThreshold — off by default, matching the
    /// pre-existing Angular toggle that (until this fix) had nothing behind it to actually gate.
    /// Role bypass via Accounts Settings.OverdueBillingBypassRole, mirroring the
    /// MaintainSameRate/RoleToOverrideStopAction bypass-role pattern used elsewhere in this codebase.
    /// Resolution: per-company CustomerCreditLimit.OverdueBillingThreshold → 0 = disabled.
    /// </summary>
    public virtual async Task ValidateOverdueBillingThresholdAsync(
        Guid customerId, Guid companyId, string[]? currentUserRoles = null)
    {
        var enabled = await _settingProvider.GetOrNullAsync(MyERPSettings.Accounts.EnableOverdueBillingThreshold);
        if (enabled != "true") return;

        var bypassRole = await _settingProvider.GetOrNullAsync(MyERPSettings.Accounts.OverdueBillingBypassRole);
        if (!string.IsNullOrWhiteSpace(bypassRole) && currentUserRoles != null
            && currentUserRoles.Contains(bypassRole, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        // Resolve per-company overdue threshold
        var perCompanyLimits = await _creditLimitRepository.GetQueryableAsync();
        var companyLimit = perCompanyLimits.FirstOrDefault(
            cl => cl.CustomerId == customerId && cl.CompanyId == companyId);

        var threshold = companyLimit?.OverdueBillingThreshold ?? 0;

        // 0 = disabled (no overdue enforcement)
        if (threshold <= 0)
            return;

        // Calculate overdue amount: posted invoices past due date with outstanding > 0
        // Per ERPNext PR #57786 (commit b5a3815a64): reads from Payment Ledger to reflect post-submit settlements
        var today = DateTime.UtcNow.Date;
        var pleService = LazyServiceProvider.LazyGetService<Accounting.DomainServices.PaymentLedgerService>();
        decimal overdueAmount = 0m;

        if (pleService != null)
        {
            overdueAmount = await pleService.GetOverdueAmountAsync("Customer", customerId, companyId, today);
        }

        if (overdueAmount == 0)
        {
            var invoiceQuery = await _invoiceRepository.GetQueryableAsync();
            var overdueInvoices = invoiceQuery
                .Where(i => i.CustomerId == customerId
                    && i.CompanyId == companyId
                    && i.Status == Core.DocumentStatus.Posted
                    && i.DueDate < today)
                .ToList();
            overdueAmount = overdueInvoices.Sum(i =>
                Math.Max(0m, i.GrandTotal - i.AmountPaid - i.WriteOffAmount - i.TotalAdvance - i.LoyaltyRedemptionAmount)
                * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));
        }

        if (overdueAmount > threshold)
        {
            var customer = await _customerRepository.GetAsync(customerId);
            throw new BusinessException("MyERP:03021")
                .WithData("customerName", customer.Name)
                .WithData("overdueAmount", overdueAmount)
                .WithData("threshold", threshold);
        }
    }

    /// <summary>
    /// Gets total outstanding amount for a customer (posted invoices with outstanding > 0,
    /// plus unbilled standalone submitted Delivery Note rows per ERPNext commit b462209445).
    /// Optionally scoped to a specific company.
    /// </summary>
    public virtual async Task<decimal> GetCustomerOutstandingAsync(Guid customerId, Guid? companyId = null)
    {
        var invoiceQuery = await _invoiceRepository.GetQueryableAsync();
        var query = invoiceQuery
            .Where(i => i.CustomerId == customerId
                && i.Status == Core.DocumentStatus.Posted);

        if (companyId.HasValue)
            query = query.Where(i => i.CompanyId == companyId.Value);

        // Convert to company currency and deduct write-offs & advances (matching ERPNext get_customer_outstanding)
        var outstanding = query
            .ToList()
            .Sum(i => Math.Max(0m, i.GrandTotal - i.AmountPaid - i.WriteOffAmount - i.TotalAdvance - i.LoyaltyRedemptionAmount)
                * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));

        // Include unbilled submitted Sales Order exposure (ERPNext customer.py: get_sales_order_outstanding & PR #63540)
        var customerForSo = await _customerRepository.FindAsync(customerId);
        var bypassAtSo = customerForSo?.BypassCreditLimitCheckAtSalesOrder ?? false;
        outstanding += await GetSalesOrderExposureAsync(customerId, companyId, bypassAtSo, onlySalesOrderIds: null);

        // Include unbilled standalone submitted Delivery Note rows (ERPNext commit b462209445)
        var dnRepo = LazyServiceProvider?.LazyGetService<IRepository<DeliveryNote, Guid>>();
        if (dnRepo != null)
        {
            var dnQuery = await dnRepo.GetQueryableAsync();
            if (dnQuery != null)
            {
                var standaloneDns = dnQuery
                    .Where(dn => dn.CustomerId == customerId
                        && (!companyId.HasValue || dn.CompanyId == companyId.Value)
                        && !dn.IsReturn
                        && dn.Status == Core.DocumentStatus.Submitted
                        && dn.NetTotal > 0
                        && !dn.SalesOrderId.HasValue)
                    .ToList();

                foreach (var dn in standaloneDns)
                {
                    var exchangeRate = dn.ExchangeRate > 0 ? dn.ExchangeRate : 1m;
                    foreach (var item in dn.Items)
                    {
                        // Deduct returned qty per ERPNext PR #62092 (commit 60ba2d388b)
                        var netUnbilledQty = item.Quantity - item.BilledQty - Math.Abs(item.ReturnedQty);
                        if (!item.IsClosed && !item.SalesOrderItemId.HasValue && item.Quantity > 0 && netUnbilledQty > 0)
                        {
                            var unbilledFraction = netUnbilledQty / item.Quantity;
                            var dnExposure = (item.LineTotal * unbilledFraction / dn.NetTotal) * dn.GrandTotal * exchangeRate;
                            outstanding += dnExposure;
                        }
                    }
                }
            }
        }

        return outstanding;
    }

    private async Task<decimal> GetSalesOrderExposureAsync(
        Guid customerId,
        Guid? companyId,
        bool bypassAtSalesOrder,
        IReadOnlyCollection<Guid>? onlySalesOrderIds,
        IReadOnlyCollection<Guid>? onlySalesOrderItemIds = null)
    {
        var orderQuery = await _orderRepository.GetQueryableAsync();
        if (orderQuery == null)
            return 0m;

        var filterBySo = onlySalesOrderIds != null && onlySalesOrderIds.Count > 0;
        var filterBySoItem = onlySalesOrderItemIds != null && onlySalesOrderItemIds.Count > 0;

        var activeOrders = orderQuery
            .Where(so => so.CustomerId == customerId
                && (!companyId.HasValue || so.CompanyId == companyId.Value)
                && (so.Status == Core.DocumentStatus.Submitted
                    || so.Status == Core.DocumentStatus.ToDeliverAndBill
                    || so.Status == Core.DocumentStatus.ToDeliver
                    || so.Status == Core.DocumentStatus.ToBill)
                && so.GrandTotal > 0m
                && so.NetTotal > 0m)
            .ToList();

        if (filterBySo || filterBySoItem)
        {
            activeOrders = activeOrders
                .Where(so => (filterBySo && onlySalesOrderIds!.Contains(so.Id))
                    || (filterBySoItem && so.Items.Any(i => onlySalesOrderItemIds!.Contains(i.Id))))
                .ToList();
        }

        decimal totalSoExposure = 0m;
        foreach (var so in activeOrders)
        {
            var exchangeRate = so.ExchangeRate > 0m ? so.ExchangeRate : 1m;
            if (bypassAtSalesOrder)
            {
                var baseGrandTotal = so.GrandTotal * exchangeRate;
                var baseNetTotal = so.NetTotal * exchangeRate;
                var deliveredUnbilled = CalculateSalesOrderDeliveredUnbilledOutstanding(
                    baseGrandTotal,
                    baseNetTotal,
                    so.Items
                        .Where(i => !i.IsClosed)
                        .Select(i => (
                            i.Quantity,
                            i.DeliveredQty,
                            i.LineTotal,
                            i.BilledQty * i.UnitPrice,
                            i.LineTotal * exchangeRate)));
                totalSoExposure += deliveredUnbilled;
            }
            else
            {
                decimal soUnbilled = 0m;
                foreach (var item in so.Items)
                {
                    if (item.IsClosed || item.Quantity <= 0m)
                        continue;

                    var unbilledQty = Math.Max(0m, item.Quantity - item.BilledQty);
                    if (unbilledQty <= 0m)
                        continue;

                    var unbilledFraction = unbilledQty / item.Quantity;
                    soUnbilled += (item.LineTotal * unbilledFraction / so.NetTotal) * so.GrandTotal * exchangeRate;
                }

                // Deduct advance already paid against this SO
                var advanceInBase = Math.Max(0m, so.AdvancePaid) * exchangeRate;
                totalSoExposure += Math.Max(0m, soUnbilled - advanceInBase);
            }
        }

        return totalSoExposure;
    }

    /// <summary>
    /// Resolves the effective credit limit and bypass flag for a customer and company.
    /// Hierarchy: per-company CustomerCreditLimit → Customer.CreditLimit → CustomerGroup.DefaultCreditLimit → Company.CreditLimit.
    /// (PR #59376 / commit 932ec6305c, PR #60286 / commit 56fdfcbbcd)
    /// </summary>
    public virtual async Task<(decimal CreditLimit, bool Bypass)> GetResolvedCreditLimitAsync(Guid customerId, Guid? companyId = null)
    {
        var customer = await _customerRepository.GetAsync(customerId);
        decimal creditLimit = customer.CreditLimit;
        bool bypass = false;

        if (companyId.HasValue)
        {
            var perCompanyLimits = await _creditLimitRepository.GetQueryableAsync();
            var companyLimit = perCompanyLimits.FirstOrDefault(
                cl => cl.CustomerId == customerId && cl.CompanyId == companyId.Value);

            if (companyLimit != null)
            {
                if (companyLimit.BypassCreditLimitCheck)
                {
                    bypass = true;
                }
                else if (companyLimit.CreditLimit > 0)
                {
                    creditLimit = companyLimit.CreditLimit;
                }
                // If companyLimit.CreditLimit == 0, keep customer.CreditLimit fallback (PR #59376 / commit 932ec6305c: "Set to 0 to use the Customer Group or Company credit limit, if set")
            }
        }

        // Fallback to CustomerGroup.DefaultCreditLimit if credit limit is not set
        if (!bypass && creditLimit <= 0 && customer.CustomerGroupId.HasValue)
        {
            var customerGroupRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.CustomerGroup, Guid>>();
            if (customerGroupRepo != null)
            {
                var group = await customerGroupRepo.FindAsync(customer.CustomerGroupId.Value);
                if (group != null && group.DefaultCreditLimit > 0)
                {
                    creditLimit = group.DefaultCreditLimit;
                }
            }
        }

        // Fallback to Company.CreditLimit if customer and group credit limits are not set (PR #59376 / commit 932ec6305c)
        if (!bypass && creditLimit <= 0 && companyId.HasValue)
        {
            var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Company, Guid>>();
            if (companyRepo != null)
            {
                var company = await companyRepo.FindAsync(companyId.Value);
                if (company != null && company.CreditLimit > 0)
                {
                    creditLimit = company.CreditLimit;
                }
            }
        }

        return (creditLimit, bypass);
    }

    /// <summary>
    /// Validates customer credit limit configuration (Gotcha #302):
    /// (1) Same company cannot appear twice in credit_limit list.
    /// (2) New credit limit cannot be set below current outstanding amount for that company.
    /// </summary>
    public virtual async Task ValidateCustomerCreditLimitsAsync(
        Guid customerId, IEnumerable<CustomerCreditLimit> creditLimits)
    {
        var list = creditLimits.ToList();
        var duplicates = list.GroupBy(cl => cl.CompanyId)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        if (duplicates.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("reason", "Same company cannot appear twice in customer credit limits");
        }

        foreach (var limit in list)
        {
            if (limit.CreditLimit > 0 && !limit.BypassCreditLimitCheck)
            {
                var outstanding = await GetCustomerOutstandingAsync(customerId, limit.CompanyId);
                if (limit.CreditLimit < outstanding)
                {
                    throw new BusinessException("MyERP:03002")
                        .WithData("reason", "Cannot set credit limit below current outstanding amount")
                        .WithData("creditLimit", limit.CreditLimit)
                        .WithData("outstanding", outstanding);
                }
            }
        }
    }

    /// <summary>
    /// Resolves effective credit limit and Sales Order bypass flag across Customer, Customer Group, and Company
    /// per ERPNext PR #63540 (<c>customer.py: get_credit_limit_settings</c>): enabling SO bypass does NOT clear
    /// the customer's credit limit (which remains enforced at Delivery Note and Sales Invoice), and when
    /// Customer has no limit, Customer Group's bypass flag is OR'd in alongside its limit.
    /// </summary>
    public static (decimal CreditLimit, bool BypassAtSalesOrder) ResolveCreditLimitSettingsWithBypass(
        decimal customerCreditLimit,
        bool customerBypassAtSalesOrder,
        decimal groupCreditLimit,
        bool groupBypassAtSalesOrder,
        decimal companyCreditLimit)
    {
        var creditLimit = customerCreditLimit > 0m ? customerCreditLimit : 0m;
        var bypass = customerBypassAtSalesOrder;

        if (creditLimit <= 0m)
        {
            if (groupCreditLimit > 0m)
            {
                creditLimit = groupCreditLimit;
            }
            bypass = bypass || groupBypassAtSalesOrder;
        }

        if (creditLimit <= 0m && companyCreditLimit > 0m)
        {
            creditLimit = companyCreditLimit;
        }

        return (creditLimit, bypass);
    }

    /// <summary>
    /// Computes Sales Order exposure attributable to delivered-but-unbilled quantities when the Sales Order
    /// credit limit check is bypassed per ERPNext PR #63540 (<c>customer.py: get_sales_order_outstanding</c>):
    /// <c>max(0, deliveredQty/qty - billedAmt/amount) * baseNetAmount / baseNetTotal * baseGrandTotal</c>.
    /// </summary>
    public static decimal CalculateSalesOrderDeliveredUnbilledOutstanding(
        decimal baseGrandTotal,
        decimal baseNetTotal,
        IEnumerable<(decimal Qty, decimal DeliveredQty, decimal Amount, decimal BilledAmt, decimal BaseNetAmount)>? items)
    {
        if (baseNetTotal <= 0m || baseGrandTotal <= 0m || items == null)
        {
            return 0m;
        }

        decimal total = 0m;
        foreach (var item in items)
        {
            if (item.Qty <= 0m || item.Amount <= 0m || item.DeliveredQty <= 0m)
                continue;

            var unbilledDeliveredShare = Math.Max(0m, (item.DeliveredQty / item.Qty) - (item.BilledAmt / item.Amount));
            total += unbilledDeliveredShare * item.BaseNetAmount * baseGrandTotal / baseNetTotal;
        }

        return total;
    }
}
