using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Notification.Entities;
using MyERP.Purchasing.BackgroundJobs;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Identity;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 68:
/// - PaymentReminderJob converts FX overdue receivables and payables to company currency.
/// - UpcomingPaymentDueAlertJob converts FX due-soon payables and receivables to company currency.
/// - PurchaseOrderOverdueAlertJob converts FX overdue PO value to company currency.
/// - EmailDigestAppService converts FX overdue invoice amount to company currency.
/// </summary>
public class UpstreamBatch68ParityTests
{
    private static IdentityUser CreateActiveUserWithRole()
    {
        var user = new IdentityUser(Guid.NewGuid(), "acct", "acct@company.my");
        user.SetIsActive(true);
        user.AddRole(Guid.NewGuid());
        return user;
    }

    [Fact]
    public async Task PaymentReminderJob_FxOverdueInvoices_NotifiesInCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // 80 USD @ 4.5 = 360.00 MYR overdue receivable
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-REM-USD", today.AddDays(-20))
        {
            DueDate = today.AddDays(-5),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        // 150 USD @ 4.5 = 675.00 MYR overdue payable
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-REM-USD", today.AddDays(-20))
        {
            DueDate = today.AddDays(-3),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 50m,
        };
        usdPi.AddItem(itemId, "Import", 2m, 100m, 0m);
        usdPi.Submit();
        usdPi.Post();

        var inserted = new List<AppNotification>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));
        var notifRepo = Substitute.For<IRepository<AppNotification, Guid>>();
        notifRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<AppNotification>().AsQueryable()));
        notifRepo.InsertAsync(Arg.Do<AppNotification>(n => inserted.Add(n)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<AppNotification>()));
        var userRepo = Substitute.For<IIdentityUserRepository>();
        userRepo.GetListAsync(maxResultCount: 100, sorting: "UserName", includeDetails: true)
            .ReturnsForAnyArgs(Task.FromResult(new List<IdentityUser> { CreateActiveUserWithRole() }));

        var job = new PaymentReminderJob(siRepo, piRepo, notifRepo, userRepo, Substitute.For<ILogger<PaymentReminderJob>>());
        await job.ExecuteAsync(new PaymentReminderJobArgs { CompanyId = companyId, AsOfDate = today });

        inserted.Count.ShouldBe(2);
        inserted.Single(n => n.SourceDocumentType == "SalesInvoice").Subject.ShouldContain("360.00");
        inserted.Single(n => n.SourceDocumentType == "PurchaseInvoice").Subject.ShouldContain("675.00");
    }

    [Fact]
    public async Task UpcomingPaymentDueAlertJob_FxDueSoonInvoices_NotifiesInCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // 100 USD @ 4.5 = 450.00 MYR due in 2 days
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-DUE-USD", today.AddDays(-5))
        {
            DueDate = today.AddDays(2),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPi.AddItem(itemId, "Import", 1m, 100m, 0m);
        usdPi.Submit();
        usdPi.Post();

        // 80 USD @ 4.5 = 360.00 MYR due in 3 days
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-DUE-USD", today.AddDays(-5))
        {
            DueDate = today.AddDays(3),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var inserted = new List<AppNotification>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var notifRepo = Substitute.For<IRepository<AppNotification, Guid>>();
        notifRepo.InsertAsync(Arg.Do<AppNotification>(n => inserted.Add(n)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<AppNotification>()));
        var userRepo = Substitute.For<IIdentityUserRepository>();
        userRepo.GetListAsync(maxResultCount: 100, sorting: "UserName", includeDetails: true)
            .ReturnsForAnyArgs(Task.FromResult(new List<IdentityUser> { CreateActiveUserWithRole() }));

        var job = new UpcomingPaymentDueAlertJob(piRepo, siRepo, notifRepo, userRepo, Substitute.For<ILogger<UpcomingPaymentDueAlertJob>>());
        await job.ExecuteAsync(new UpcomingPaymentDueAlertJobArgs { CompanyId = companyId, AsOfDate = today });

        inserted.Count.ShouldBe(2);
        inserted.Single(n => n.SourceDocumentType == "PurchaseInvoice").Subject.ShouldContain("450.00");
        inserted.Single(n => n.SourceDocumentType == "SalesInvoice").Subject.ShouldContain("360.00");
    }

    [Fact]
    public async Task PurchaseOrderOverdueAlertJob_FxOverdueOrders_NotifiesInCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // 200 USD @ 4.5 = 900.00 MYR overdue PO (Submitted -> ToDeliverAndBill on Submit)
        var usdPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-OVD-USD", today.AddDays(-10))
        {
            ExpectedDeliveryDate = today.AddDays(-3),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPo.AddItem(itemId, "Import Equipment", 2m, 100m, 0m);
        usdPo.Submit();

        var inserted = new List<AppNotification>();
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPo }.AsQueryable()));
        var notifRepo = Substitute.For<IRepository<AppNotification, Guid>>();
        notifRepo.InsertAsync(Arg.Do<AppNotification>(n => inserted.Add(n)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<AppNotification>()));
        var userRepo = Substitute.For<IIdentityUserRepository>();
        userRepo.GetListAsync(maxResultCount: 100, sorting: "UserName", includeDetails: true)
            .ReturnsForAnyArgs(Task.FromResult(new List<IdentityUser> { CreateActiveUserWithRole() }));

        var job = new PurchaseOrderOverdueAlertJob(poRepo, notifRepo, userRepo, Substitute.For<ILogger<PurchaseOrderOverdueAlertJob>>());
        await job.ExecuteAsync(new PurchaseOrderOverdueAlertJobArgs { CompanyId = companyId, AsOfDate = today });

        inserted.ShouldHaveSingleItem();
        inserted[0].Subject.ShouldContain("900.00");
    }

    [Fact]
    public async Task EmailDigestAppService_SendNow_ConvertsFxOverdueAmountToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // 80 USD @ 4.5 = 360 MYR overdue
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-DIG-USD", today.AddDays(-20))
        {
            DueDate = today.AddDays(-5),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var settingsRepo = Substitute.For<IRepository<EmailDigestSettings, Guid>>();
        settingsRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<EmailDigestSettings>().AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesOrder>().AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Item>().AsQueryable()));
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Bin>().AsQueryable()));

        var svc = new EmailDigestAppService(settingsRepo, soRepo, siRepo, itemRepo, binRepo, null!);
        var result = await svc.SendNowAsync(new SendEmailDigestNowInput { CompanyId = companyId });

        result.OverdueInvoiceCount.ShouldBe(1);
        result.OverdueInvoiceAmount.ShouldBe(360m);
    }
}
