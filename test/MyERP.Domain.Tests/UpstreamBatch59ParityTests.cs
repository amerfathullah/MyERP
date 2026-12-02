using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.EInvoice.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Workflow.DomainServices;
using MyERP.Workflow.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Volo.Abp.Users;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 59:
/// - ERPNext PR #70296: SalesOrder over-order against Quotation emits non-blocking overflow warnings
///   on draft Create/Update and submitted UpdateItems without double-counting already-submitted rows.
/// - SalesOrderAppService overdue warning excludes return/write-off/advance-settled invoices and
///   converts FX overdue balances to company currency via ExchangeRate.
/// - PartyDetailsAppService.GetCustomerDetailsAsync computes company-currency net outstanding
///   excluding returns, write-offs, and allocated advances.
/// - DashboardAppService excludes returns, write-offs, and advances from OutstandingInvoices and
///   OldestUnpaidInvoiceDays.
/// </summary>
public class UpstreamBatch59ParityTests
{
    private static SalesOrderAppService CreateSalesOrderAppService(
        IRepository<SalesOrder, Guid> soRepo,
        IRepository<Customer, Guid> customerRepo,
        IRepository<Quotation, Guid> quotationRepo,
        IRepository<SalesInvoice, Guid>? siRepo = null)
    {
        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        numberGen.GenerateAsync("SalesOrder", Arg.Any<Guid>()).Returns("SO-0001");

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Bin>().AsQueryable()));
        var binService = new BinService(binRepo);

        var pricingRuleRepo = Substitute.For<IRepository<PricingRule, Guid>>();
        pricingRuleRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PricingRule>().AsQueryable()));
        var pricingRuleService = new PricingRuleApplicationService(
            pricingRuleRepo,
            new DiscountCeilingValidationService(Substitute.For<IRepository<Item, Guid>>()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item>()));
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Item>().AsQueryable()));
        var itemValidation = new ItemTransactionValidationService(itemRepo);

        var childItemUpdate = new ChildItemUpdateService();
        var salesTeamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        salesTeamRepo.GetListAsync(Arg.Any<Expression<Func<SalesTeamEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<SalesTeamEntry>()));
        var salesTeamService = new SalesTeamService(
            Substitute.For<IRepository<SalesPerson, Guid>>(),
            salesTeamRepo);

        var settingProvider = Substitute.For<ISettingProvider>();
        settingProvider.GetOrNullAsync(Arg.Any<string>()).Returns((string?)null);

        var partyValidation = new PartyValidationService();
        var termsRepo = Substitute.For<IRepository<TermsAndConditions, Guid>>();
        termsRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<TermsAndConditions>().AsQueryable()));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var termsResolution = new TermsResolutionService(termsRepo, companyRepo);

        var txValidation = new TransactionValidationService(
            companyRepo,
            Substitute.For<IRepository<MyERP.Projects.Entities.Project, Guid>>());

        var addressRepo = Substitute.For<IRepository<Address, Guid>>();
        addressRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Address>().AsQueryable()));
        var partyDefaults = new PartyDefaultsService(addressRepo);

        var bundleRepo = Substitute.For<IRepository<ProductBundle, Guid>>();
        bundleRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<ProductBundle>().AsQueryable()));

        var shippingRuleRepo = Substitute.For<IRepository<ShippingRule, Guid>>();
        shippingRuleRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<ShippingRule>()));

        var uomService = new UomConversionService(Substitute.For<IRepository<UomConversion, Guid>>());

        var activityLogRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();

        var objectMapper = Substitute.For<IObjectMapper>();
        objectMapper.Map<SalesOrder, SalesOrderDto>(Arg.Any<SalesOrder>()).Returns(ci =>
        {
            var so = ci.Arg<SalesOrder>();
            return new SalesOrderDto
            {
                Id = so.Id,
                CompanyId = so.CompanyId,
                CustomerId = so.CustomerId,
                OrderNumber = so.OrderNumber,
                QuotationId = so.QuotationId,
                GrandTotal = so.GrandTotal,
                Status = so.Status.ToString(),
                Items = so.Items.Select(i => new SalesOrderItemDto
                {
                    Id = i.Id,
                    ItemId = i.ItemId,
                    Description = i.Description,
                    Uom = i.Uom,
                    Quantity = i.Quantity,
                    UnitPrice = i.UnitPrice,
                    TaxAmount = i.TaxAmount,
                    LineTotal = i.LineTotal,
                }).ToList(),
            };
        });

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentUser = Substitute.For<ICurrentUser>();

        lazy.LazyGetRequiredService<ISettingProvider>().Returns(settingProvider);
        lazy.LazyGetService<ISettingProvider>().Returns(settingProvider);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(currentUser);
        lazy.LazyGetService<ICurrentUser>().Returns(currentUser);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(objectMapper);
        lazy.LazyGetService<IObjectMapper>().Returns(objectMapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(objectMapper);
        lazy.LazyGetRequiredService<IRepository<Quotation, Guid>>().Returns(quotationRepo);
        lazy.LazyGetRequiredService<IRepository<Bin, Guid>>().Returns(binRepo);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<IRepository<ProductBundle, Guid>>().Returns(bundleRepo);
        lazy.LazyGetRequiredService<IRepository<ShippingRule, Guid>>().Returns(shippingRuleRepo);
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(activityLogRepo);
        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CompanyRestrictionEntry>().AsQueryable()));
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo,
            itemRepo,
            customerRepo,
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        lazy.LazyGetRequiredService<PartyValidationService>().Returns(partyValidation);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<TermsResolutionService>().Returns(termsResolution);
        lazy.LazyGetRequiredService<TransactionValidationService>().Returns(txValidation);
        lazy.LazyGetRequiredService<PartyDefaultsService>().Returns(partyDefaults);
        lazy.LazyGetRequiredService<UomConversionService>().Returns(uomService);

        if (siRepo != null)
        {
            lazy.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);
        }

        return new SalesOrderAppService(
            soRepo,
            customerRepo,
            numberGen,
            binService,
            null!,
            pricingRuleService,
            itemValidation,
            childItemUpdate,
            salesTeamService)
        {
            LazyServiceProvider = lazy,
        };
    }

    [Fact]
    public async Task SalesOrder_CreateAgainstQuotation_WarnsOnCumulativeOverflow_AndUsesNetFxOverdue()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var customer = new Customer(customerId, companyId, "Acme Sdn Bhd");
        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);
        customerRepo.FindAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);

        var quotation = new Quotation(Guid.NewGuid(), companyId, customerId, "QTN-001", DateTime.UtcNow.Date);
        quotation.AddItem(itemId, "Widget A", quantity: 10m, unitPrice: 50m, taxAmount: 0m, uom: "Unit");
        quotation.Submit();
        // Another submitted SO already ordered 6 units
        quotation.Items[0].OrderedQty = 6m;
        var qItemId = quotation.Items[0].Id;

        var quotationRepo = Substitute.For<IRepository<Quotation, Guid>>();
        quotationRepo.GetAsync(quotation.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(quotation);
        quotationRepo.FindAsync(quotation.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(quotation);
        quotationRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { quotation }.AsQueryable()));

        // Invoices for overdue check:
        // 1) Fully settled via write-off + advance (must NOT count as overdue)
        var settledOverdue = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-SETTLED", DateTime.UtcNow.Date.AddDays(-40))
        {
            DueDate = DateTime.UtcNow.Date.AddDays(-10),
            AmountPaid = 50m,
            WriteOffAmount = 20m,
            TotalAdvance = 30m,
        };
        settledOverdue.AddItem(itemId, "Settled", 1m, 100m, 0m);
        settledOverdue.Submit();
        settledOverdue.Post();

        // 2) Return credit note with negative AmountPaid > GrandTotal (must NOT count as overdue because IsReturn == true)
        var returnNote = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-RET", DateTime.UtcNow.Date.AddDays(-30))
        {
            DueDate = DateTime.UtcNow.Date.AddDays(-5),
            IsReturn = true,
            AmountPaid = -200m,
        };
        returnNote.AddItem(itemId, "Return", -1m, 100m, 0m);
        returnNote.Submit();
        returnNote.Post();

        // 3) FX USD overdue invoice: 200 - 50 paid - 25 writeOff - 25 advance = 100 USD * 4.5 = 450 MYR
        var fxOverdue = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-FX", DateTime.UtcNow.Date.AddDays(-30))
        {
            DueDate = DateTime.UtcNow.Date.AddDays(-5),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 50m,
            WriteOffAmount = 25m,
            TotalAdvance = 25m,
        };
        fxOverdue.AddItem(itemId, "FX Goods", 2m, 100m, 0m);
        fxOverdue.Submit();
        fxOverdue.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { settledOverdue, returnNote, fxOverdue }.AsQueryable()));

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        var svc = CreateSalesOrderAppService(soRepo, customerRepo, quotationRepo, siRepo);

        // Draft SO orders 7 units: 6 (already ordered) + 7 (this draft) = 13 > 10 quoted -> over by 3
        var dto = await svc.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            OrderDate = DateTime.UtcNow.Date,
            CurrencyCode = "MYR",
            QuotationId = quotation.Id,
            Items = new List<CreateSalesOrderItemDto>
            {
                new()
                {
                    ItemId = itemId,
                    Description = "Widget A",
                    Quantity = 7m,
                    UnitPrice = 50m,
                    Uom = "Unit",
                    QuotationItemId = qItemId,
                },
            },
        });

        dto.QuotationOverflowWarnings.Count.ShouldBe(1);
        dto.QuotationOverflowWarnings[0].ShouldContain("QTN-001");
        dto.QuotationOverflowWarnings[0].ShouldContain("3 Unit");
        dto.OverdueWarning.ShouldNotBeNull();
        dto.OverdueWarning!.ShouldContain("1 overdue invoice(s)");
        dto.OverdueWarning!.ShouldContain("450.00");
    }

    [Fact]
    public async Task SalesOrder_UpdateItemsOnSubmittedOrder_WarnsWithoutDoubleCountingAlreadySubmittedQty()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var quotation = new Quotation(Guid.NewGuid(), companyId, customerId, "QTN-002", DateTime.UtcNow.Date);
        quotation.AddItem(itemId, "Widget B", quantity: 10m, unitPrice: 20m, taxAmount: 0m, uom: "Unit");
        quotation.Submit();
        // Submitted SO initially ordered 8 units
        quotation.Items[0].OrderedQty = 8m;
        var qItemId = quotation.Items[0].Id;

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-002", DateTime.UtcNow.Date)
        {
            QuotationId = quotation.Id,
        };
        so.AddItem(itemId, "Widget B", quantity: 8m, unitPrice: 20m, taxAmount: 0m, uom: "Unit", quotationItemId: qItemId);
        so.Submit();
        var soItemId = so.Items[0].Id;

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetAsync(so.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(so);
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { so }.AsQueryable()));

        var quotationRepo = Substitute.For<IRepository<Quotation, Guid>>();
        quotationRepo.FindAsync(quotation.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(quotation);
        quotationRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { quotation }.AsQueryable()));

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        var svc = CreateSalesOrderAppService(soRepo, customerRepo, quotationRepo);

        // Increase submitted SO qty from 8 to 10 (exact match to quoted 10) -> NO overflow warning
        var exactResult = await svc.UpdateItemsAsync(so.Id, new UpdateOrderItemsDto
        {
            Items = new List<UpdateOrderItemDto>
            {
                new() { ItemId = soItemId, Quantity = 10m, UnitPrice = 20m },
            },
        });
        quotation.Items[0].OrderedQty.ShouldBe(10m);
        exactResult.Warnings.ShouldBeEmpty();

        // Increase submitted SO qty from 10 to 14 -> over by 4 (NOT 14+4)
        var overResult = await svc.UpdateItemsAsync(so.Id, new UpdateOrderItemsDto
        {
            Items = new List<UpdateOrderItemDto>
            {
                new() { ItemId = soItemId, Quantity = 14m, UnitPrice = 20m },
            },
        });
        quotation.Items[0].OrderedQty.ShouldBe(14m);
        overResult.Warnings.Count.ShouldBe(1);
        overResult.Warnings[0].ShouldContain("QTN-002");
        overResult.Warnings[0].ShouldContain("4 Unit");
    }

    [Fact]
    public async Task PartyDetails_GetCustomerDetails_UsesNetFxOutstandingExcludingReturnsWriteOffAndAdvance()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var company = new Company(companyId, "My Co") { CurrencyCode = "MYR" };
        var customer = new Customer(customerId, companyId, "Global Buyer") { CreditLimit = 5000m };

        // 1) USD invoice: 1000 - 200 paid - 100 writeOff - 300 advance = 400 USD * 4.5 = 1800 MYR
        var fxSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-USD", DateTime.UtcNow.Date)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 200m,
            WriteOffAmount = 100m,
            TotalAdvance = 300m,
        };
        fxSi.AddItem(itemId, "Export", 10m, 100m, 0m);
        fxSi.Submit();
        fxSi.Post();

        // 2) Fully settled via advance + write-off (0 outstanding)
        var settledSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-ADV", DateTime.UtcNow.Date)
        {
            WriteOffAmount = 100m,
            TotalAdvance = 400m,
        };
        settledSi.AddItem(itemId, "Settled", 5m, 100m, 0m);
        settledSi.Submit();
        settledSi.Post();

        // 3) Return credit note (excluded even if GrandTotal - AmountPaid > 0)
        var retSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CN", DateTime.UtcNow.Date)
        {
            IsReturn = true,
            AmountPaid = -300m,
        };
        retSi.AddItem(itemId, "Return", -1m, 200m, 0m);
        retSi.Submit();
        retSi.Post();

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var addressRepo = Substitute.For<IRepository<Address, Guid>>();
        addressRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Address>().AsQueryable()));
        var priceListRepo = Substitute.For<IRepository<PriceList, Guid>>();
        priceListRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PriceList>().AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fxSi, settledSi, retSi }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);

        var svc = new PartyDetailsAppService(
            custRepo,
            Substitute.For<IRepository<Supplier, Guid>>(),
            addressRepo,
            Substitute.For<IRepository<PaymentTermsTemplate, Guid>>(),
            companyRepo,
            priceListRepo,
            Substitute.For<IRepository<CustomerGroup, Guid>>(),
            new PartyDefaultsService(addressRepo))
        {
            LazyServiceProvider = lazy,
        };

        var details = await svc.GetCustomerDetailsAsync(new GetPartyDetailsInput
        {
            PartyId = customerId,
            CompanyId = companyId,
        });

        details.Outstanding.ShouldBe(1800m);
    }

    [Fact]
    public async Task Dashboard_SummaryAndExecutiveMetrics_ExcludeSettledWriteOffAdvanceAndReturnInvoices()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var now = DateTime.UtcNow.Date;

        // Older invoice fully settled via write-off + advance (must NOT be counted or picked as oldest unpaid)
        var settledOld = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-OLD-SETTLED", now.AddDays(-90))
        {
            DueDate = now.AddDays(-60),
            AmountPaid = 100m,
            WriteOffAmount = 150m,
            TotalAdvance = 250m,
        };
        settledOld.AddItem(itemId, "Old Settled", 5m, 100m, 0m);
        settledOld.Submit();
        settledOld.Post();

        // Older return note (must NOT be counted or picked as oldest unpaid)
        var returnOld = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-OLD-RET", now.AddDays(-80))
        {
            DueDate = now.AddDays(-50),
            IsReturn = true,
            AmountPaid = -200m,
        };
        returnOld.AddItem(itemId, "Old Return", -1m, 100m, 0m);
        returnOld.Submit();
        returnOld.Post();

        // Newer genuinely unpaid invoice (due 10 days ago)
        var openNew = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-OPEN", now.AddDays(-20))
        {
            DueDate = now.AddDays(-10),
            AmountPaid = 100m,
        };
        openNew.AddItem(itemId, "Open", 5m, 100m, 0m);
        openNew.Submit();
        openNew.Post();

        var invoices = new[] { settledOld, returnOld, openNew };

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(invoices.AsQueryable()));
        siRepo.CountAsync(Arg.Any<Expression<Func<SalesInvoice, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(invoices.Count(ci.Arg<Expression<Func<SalesInvoice, bool>>>().Compile())));

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseInvoice>().AsQueryable()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item>()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();

        var svc = new DashboardAppService(
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            itemRepo,
            Substitute.For<IRepository<Bin, Guid>>(),
            siRepo,
            piRepo,
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<ApprovalRequest, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var summary = await svc.GetSummaryAsync();
        summary.OutstandingInvoices.ShouldBe(1);

        var metrics = await svc.GetOperationalMetricsAsync(companyId);
        metrics.TotalArOutstanding.ShouldBe(400m);
        metrics.OldestUnpaidInvoiceDays.ShouldBeGreaterThanOrEqualTo(9m);
        metrics.OldestUnpaidInvoiceDays.ShouldBeLessThan(20m);
    }
}
