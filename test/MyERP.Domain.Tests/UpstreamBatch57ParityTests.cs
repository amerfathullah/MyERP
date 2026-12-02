using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Settings;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 57:
/// - CreditLimitService converts posted SalesInvoice outstanding to company currency via ExchangeRate
///   and deducts WriteOffAmount and TotalAdvance (both GetCustomerOutstandingAsync and
///   ValidateOverdueBillingThresholdAsync).
/// </summary>
public class UpstreamBatch57ParityTests
{
    private static (CreditLimitService Service, Guid CompanyId, Guid CustomerId, IRepository<SalesInvoice, Guid> InvoiceRepo, IRepository<CustomerCreditLimit, Guid> LimitRepo, ISettingProvider Settings) CreateCreditLimitService(decimal globalCreditLimit = 5000m)
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var customer = new Customer(customerId, companyId, "Global Export Buyer")
        {
            CreditLimit = globalCreditLimit,
        };

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetAsync(customerId).Returns(customer);
        var invoiceRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var orderRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        var limitRepo = Substitute.For<IRepository<CustomerCreditLimit, Guid>>();
        limitRepo.GetQueryableAsync().Returns(Task.FromResult(Enumerable.Empty<CustomerCreditLimit>().AsQueryable()));
        var settings = Substitute.For<ISettingProvider>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<DeliveryNote, Guid>>().Returns((IRepository<DeliveryNote, Guid>?)null);
        lazy.LazyGetService<Accounting.DomainServices.PaymentLedgerService>().Returns((Accounting.DomainServices.PaymentLedgerService?)null);

        var svc = new CreditLimitService(customerRepo, invoiceRepo, orderRepo, limitRepo, settings)
        {
            LazyServiceProvider = lazy,
        };

        return (svc, companyId, customerId, invoiceRepo, limitRepo, settings);
    }

    [Fact]
    public async Task GetCustomerOutstanding_ConvertsForeignCurrencyAndDeductsWriteOffAndAdvance()
    {
        var (svc, companyId, customerId, invoiceRepo, _, _) = CreateCreditLimitService(5000m);
        var itemId = Guid.NewGuid();

        // USD 1,000 @ 4.50, with USD 100 paid, USD 50 written off, USD 50 advance => USD 800 * 4.50 = MYR 3,600
        var usdInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-USD-01", new DateTime(2026, 6, 1))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 100m,
            WriteOffAmount = 50m,
            TotalAdvance = 50m,
        };
        usdInv.AddItem(itemId, "Export Goods", 10m, 100m, 0m);
        usdInv.Submit();
        usdInv.Post();

        // Fully written-off MYR invoice => 0 outstanding
        var writtenOffInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-WO-01", new DateTime(2026, 6, 2))
        {
            WriteOffAmount = 500m,
        };
        writtenOffInv.AddItem(itemId, "Small Fee", 1m, 500m, 0m);
        writtenOffInv.Submit();
        writtenOffInv.Post();

        invoiceRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdInv, writtenOffInv }.AsQueryable()));

        var outstanding = await svc.GetCustomerOutstandingAsync(customerId, companyId);
        outstanding.ShouldBe(3600m);

        // 3,600 outstanding + 1,500 new = 5,100 > 5,000 credit limit => throws MyERP:03002
        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.ValidateCreditLimitAsync(customerId, 1500m, companyId));
        ex.Code.ShouldBe("MyERP:03002");
    }

    [Fact]
    public async Task ValidateOverdueBillingThreshold_UsesCompanyCurrencyAndNetOutstanding()
    {
        var (svc, companyId, customerId, invoiceRepo, limitRepo, settings) = CreateCreditLimitService(10000m);
        var itemId = Guid.NewGuid();

        settings.GetOrNullAsync(MyERPSettings.Accounts.EnableOverdueBillingThreshold).Returns("true");
        var limit = new CustomerCreditLimit(Guid.NewGuid(), customerId, companyId, 10000m)
        {
            OverdueBillingThreshold = 2000m,
        };
        limitRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { limit }.AsQueryable()));

        // Overdue USD 600 @ 4.50 = MYR 2,700 > MYR 2,000 threshold
        var overdueUsd = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-OVR-01", DateTime.UtcNow.Date.AddDays(-60))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            DueDate = DateTime.UtcNow.Date.AddDays(-30),
        };
        overdueUsd.AddItem(itemId, "Consulting", 6m, 100m, 0m);
        overdueUsd.Submit();
        overdueUsd.Post();

        invoiceRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { overdueUsd }.AsQueryable()));

        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.ValidateOverdueBillingThresholdAsync(customerId, companyId));
        ex.Code.ShouldBe("MyERP:03021");
        ex.Data["overdueAmount"].ShouldBe(2700m);
    }
}
