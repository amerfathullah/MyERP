using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Core;

/// <summary>
/// Regression tests for Inter-Company invoicing currency preservation, multi-tenant propagation,
/// and same-company internal transfer guards.
/// </summary>
public class InterCompanyParityTests
{
    [Fact]
    public async Task CreateSalesInvoiceFromPurchaseInvoice_PreservesTenantId_AndSourceInvoiceCurrency()
    {
        var tenantId = Guid.NewGuid();
        var buyerCompanyId = Guid.NewGuid();
        var sellerCompanyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var piId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var buyerCompany = new Company(buyerCompanyId, "Buyer MYR Co") { CurrencyCode = "MYR" };
        var sellerCompany = new Company(sellerCompanyId, "Seller MYR Co") { CurrencyCode = "MYR" };
        var supplier = new Supplier(supplierId, buyerCompanyId, "Seller Internal") { RepresentsCompanyId = sellerCompanyId, IsActive = true };
        var customer = new Customer(customerId, sellerCompanyId, "Buyer Internal") { RepresentsCompanyId = buyerCompanyId, IsActive = true };

        var pi = new PurchaseInvoice(piId, buyerCompanyId, supplierId, "PI-USD-001", new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), tenantId)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        pi.AddItem(itemId, "USD Consulting", 2m, 100m, 0m);

        var insertedSis = new List<SalesInvoice>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new List<SalesInvoice>().AsQueryable()));
        siRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new List<SalesInvoice>().AsQueryable()));
        siRepo.InsertAsync(Arg.Any<SalesInvoice>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var s = ci.ArgAt<SalesInvoice>(0); insertedSis.Add(s); return Task.FromResult(s); });

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetAsync(piId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pi);
        piRepo.UpdateAsync(Arg.Any<PurchaseInvoice>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<PurchaseInvoice>(0)));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(buyerCompanyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(buyerCompany);
        companyRepo.GetAsync(sellerCompanyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sellerCompany);

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);

        var svc = new InterCompanyTransactionService(
            siRepo, piRepo,
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            companyRepo, customerRepo, supplierRepo);

        var createdSiId = await svc.CreateSalesInvoiceFromPurchaseInvoiceAsync(piId, sellerCompanyId, tenantId);

        insertedSis.Count.ShouldBe(1);
        var createdSi = insertedSis[0];
        createdSi.Id.ShouldBe(createdSiId);
        createdSi.TenantId.ShouldBe(tenantId);
        createdSi.CurrencyCode.ShouldBe("USD");
        createdSi.InterCompanyPurchaseInvoiceId.ShouldBe(piId);
        pi.InterCompanyInvoiceId.ShouldBe(createdSiId);
    }

    [Fact]
    public async Task CreatePurchaseInvoiceFromSalesInvoice_PreservesSourceInvoiceForeignCurrency()
    {
        var tenantId = Guid.NewGuid();
        var sellerCompanyId = Guid.NewGuid();
        var buyerCompanyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var siId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var sellerCompany = new Company(sellerCompanyId, "Seller MYR Co") { CurrencyCode = "MYR" };
        var buyerCompany = new Company(buyerCompanyId, "Buyer MYR Co") { CurrencyCode = "MYR" };
        var customer = new Customer(customerId, sellerCompanyId, "Buyer Internal") { RepresentsCompanyId = buyerCompanyId, IsActive = true };
        var supplier = new Supplier(supplierId, buyerCompanyId, "Seller Internal") { RepresentsCompanyId = sellerCompanyId, IsActive = true };

        var si = new SalesInvoice(siId, sellerCompanyId, customerId, "SI-SGD-001", new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), tenantId)
        {
            CurrencyCode = "SGD",
            ExchangeRate = 3.3m,
        };
        si.AddItem(itemId, "SGD Software", 1m, 500m, 0m);

        var insertedPis = new List<PurchaseInvoice>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(siId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(si);
        siRepo.UpdateAsync(Arg.Any<SalesInvoice>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<SalesInvoice>(0)));

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new List<PurchaseInvoice>().AsQueryable()));
        piRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<PurchaseInvoice, object>>[]>())
            .Returns(Task.FromResult(new List<PurchaseInvoice>().AsQueryable()));
        piRepo.InsertAsync(Arg.Any<PurchaseInvoice>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var p = ci.ArgAt<PurchaseInvoice>(0); insertedPis.Add(p); return Task.FromResult(p); });

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(sellerCompanyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sellerCompany);
        companyRepo.GetAsync(buyerCompanyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(buyerCompany);

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));

        var svc = new InterCompanyTransactionService(
            siRepo, piRepo,
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            companyRepo, customerRepo, supplierRepo);

        await svc.CreatePurchaseInvoiceFromSalesInvoiceAsync(siId, buyerCompanyId, tenantId);

        insertedPis.Count.ShouldBe(1);
        insertedPis[0].TenantId.ShouldBe(tenantId);
        insertedPis[0].CurrencyCode.ShouldBe("SGD");
    }

    [Fact]
    public void ValidateInternalTransferGuards_BlocksForeignCurrencyAndProductBundles()
    {
        // Same currency, no bundle -> allowed
        Should.NotThrow(() => InterCompanyTransactionService.ValidateInternalTransferGuards("MYR", "MYR", hasProductBundle: false));

        // Foreign currency on internal transfer -> blocked
        var fxEx = Should.Throw<BusinessException>(() =>
            InterCompanyTransactionService.ValidateInternalTransferGuards("USD", "MYR", hasProductBundle: false));
        fxEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (fxEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("default currency");

        // Product bundle on internal transfer -> blocked
        var bundleEx = Should.Throw<BusinessException>(() =>
            InterCompanyTransactionService.ValidateInternalTransferGuards("MYR", "MYR", hasProductBundle: true));
        bundleEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (bundleEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Product Bundles");
    }
}
