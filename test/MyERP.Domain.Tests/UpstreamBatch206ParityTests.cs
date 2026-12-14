using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.BackgroundJobs;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Guids;
using Volo.Abp.Identity;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 206):
/// - LhdnConsolidationReminderJob treats LHDN generic consumer TINs (EI00000000010/20/30) as B2C
/// - LhdnPendingStatusSyncJob polls InProgress submissions; EInvoiceService persists Cancelled reason and allows cancelling InProgress
/// - LocationAppService and HierarchyMasterDataAppService enforce group parent, cycle, and child guards
/// </summary>
public class UpstreamBatch206ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider(Guid? tenantId = null)
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns(tenantId);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    [Fact]
    public async Task LhdnConsolidationReminderJob_IncludesGenericB2CTinInvoices_AndExcludesRealB2B()
    {
        var companyId = Guid.NewGuid();
        var walkInCustId = Guid.NewGuid();
        var b2bCustId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        var prevMonthDate = new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc);

        var itemId = Guid.NewGuid();
        var walkInInv = new SalesInvoice(Guid.NewGuid(), companyId, walkInCustId, "SI-B2C-01", prevMonthDate)
        {
            BuyerTin = "EI00000000010",
            ExchangeRate = 1m,
        };
        walkInInv.AddItem(itemId, "Retail 1", 1m, 125m, 0m);
        walkInInv.Submit();
        walkInInv.Post();

        var foreignWalkInInv = new SalesInvoice(Guid.NewGuid(), companyId, walkInCustId, "SI-B2C-02", prevMonthDate)
        {
            BuyerTin = "EI00000000020",
            ExchangeRate = 1m,
        };
        foreignWalkInInv.AddItem(itemId, "Retail 2", 1m, 75m, 0m);
        foreignWalkInInv.Submit();
        foreignWalkInInv.Post();

        var b2bInv = new SalesInvoice(Guid.NewGuid(), companyId, b2bCustId, "SI-B2B-01", prevMonthDate)
        {
            BuyerTin = "C25845632020",
            ExchangeRate = 1m,
        };
        b2bInv.AddItem(itemId, "B2B", 1m, 5000m, 0m);
        b2bInv.Submit();
        b2bInv.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { walkInInv, foreignWalkInInv, b2bInv }.AsQueryable()));

        var consRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        consRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<EInvoiceConsolidation>().AsQueryable()));

        var company = new Company(companyId, "Retail Sdn Bhd") { EnableLhdnInvoice = true };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var walkInCustomer = new Customer(walkInCustId, companyId, "General Public") { Tin = "EI00000000010" };
        var b2bCustomer = new Customer(b2bCustId, companyId, "Enterprise Bhd") { Tin = "C25845632020" };
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { walkInCustomer, b2bCustomer }.AsQueryable()));

        var financeUser = new IdentityUser(Guid.NewGuid(), "fin", "fin@example.com");
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { financeUser }.AsQueryable()));

        string? sentBody = null;
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync(
                "fin@example.com",
                Arg.Any<string>(),
                Arg.Do<string>(b => sentBody = b),
                Arg.Any<bool>(),
                Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(Task.CompletedTask);

        var job = new LhdnConsolidationReminderJob(
            siRepo,
            consRepo,
            companyRepo,
            userRepo,
            custRepo,
            emailSender,
            NullLogger<LhdnConsolidationReminderJob>.Instance);

        await job.ExecuteAsync(new LhdnConsolidationReminderJobArgs { CompanyId = companyId, AsOfDate = asOf });

        sentBody.ShouldNotBeNull();
        // Both generic-TIN B2C invoices (125 + 75 = 200) included; B2B 5000 excluded
        sentBody!.ShouldContain("MYR 200.00");
        sentBody.ShouldContain("2");
    }

    [Fact]
    public async Task LhdnPendingStatusSyncJob_PollsInProgress_AndEInvoiceServiceHandlesCancelAndReason()
    {
        var companyId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var subId = Guid.NewGuid();

        var sub = new EInvoiceSubmission(subId, companyId, "SalesInvoice", invoiceId)
        {
            SubmissionUid = "SUB-INPROG-01",
            DocumentUuid = "UUID-INPROG-01",
            Status = "InProgress",
            SubmittedAt = DateTime.UtcNow.AddHours(-1),
        };
        var invoice = new SalesInvoice(invoiceId, companyId, Guid.NewGuid(), "SI-INPROG-01", DateTime.UtcNow.Date)
        {
            EInvoiceStatus = EInvoiceStatus.Pending,
        };

        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        subRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sub }.AsQueryable()));
        subRepo.GetAsync(subId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sub);

        var logRepo = Substitute.For<IRepository<LhdnSuccessLog, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(invoiceId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(invoice);

        var lhdnClient = Substitute.For<ILhdnApiClient>();
        lhdnClient.GetAccessTokenAsync("cid", "csec", LhdnEnvironment.Sandbox).Returns("tok-1");
        lhdnClient.GetDocumentStatusAsync("tok-1", "SUB-INPROG-01", LhdnEnvironment.Sandbox)
            .Returns(new LhdnStatusResponse
            {
                IsSuccess = true,
                Status = "Cancelled",
                DocumentUuid = "UUID-INPROG-01",
                ErrorMessage = "Buyer rejected invoice",
            });
        lhdnClient.CancelDocumentAsync("tok-1", "UUID-INPROG-01", "Duplicate submission", LhdnEnvironment.Sandbox)
            .Returns(new LhdnCancelResponse { IsSuccess = true });

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync("EInvoice.ClientId").Returns("cid");
        settings.GetOrNullAsync("EInvoice.ClientSecret").Returns("csec");
        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");

        var eInvoiceService = new EInvoiceService(lhdnClient, subRepo, logRepo);

        // 1) InProgress submission can be cancelled directly via EInvoiceService.CancelAsync
        var cancelTargetId = Guid.NewGuid();
        var cancelTarget = new EInvoiceSubmission(cancelTargetId, companyId, "SalesInvoice", invoiceId)
        {
            SubmissionUid = "SUB-INPROG-02",
            DocumentUuid = "UUID-INPROG-01",
            Status = "InProgress",
            SubmittedAt = DateTime.UtcNow.AddHours(-1),
        };
        subRepo.GetAsync(cancelTargetId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cancelTarget);

        var cancelled = await eInvoiceService.CancelAsync(cancelTargetId, "Duplicate submission", "tok-1", LhdnEnvironment.Sandbox);
        cancelled.Status.ShouldBe("Cancelled");

        // 2) LhdnPendingStatusSyncJob polls InProgress submission and persists Cancelled reason + invoice status
        var syncJob = new LhdnPendingStatusSyncJob(
            subRepo,
            eInvoiceService,
            lhdnClient,
            settings,
            NullLogger<LhdnPendingStatusSyncJob>.Instance,
            siRepo,
            null);

        await syncJob.ExecuteAsync(new LhdnPendingStatusSyncJobArgs { CompanyId = companyId });

        sub.Status.ShouldBe("Cancelled");
        sub.Reason.ShouldBe("Buyer rejected invoice");
        invoice.EInvoiceStatus.ShouldBe(EInvoiceStatus.Cancelled);
    }

    [Fact]
    public async Task LocationAndHierarchyMasterDataAppServices_EnforceParentGroupCycleAndChildGuards()
    {
        // 1) LocationAppService
        var locRootId = Guid.NewGuid();
        var locChildGroupId = Guid.NewGuid();
        var locLeafId = Guid.NewGuid();
        var locRoot = new Location(locRootId, "HQ", null) { IsGroup = true };
        var locChildGroup = new Location(locChildGroupId, "Floor 1", locRootId) { IsGroup = true };
        var locLeaf = new Location(locLeafId, "Room 101", locChildGroupId) { IsGroup = false };
        var locAll = new List<Location> { locRoot, locChildGroup, locLeaf };

        var locRepo = Substitute.For<IRepository<Location, Guid>>();
        locRepo.GetQueryableAsync().Returns(Task.FromResult(locAll.AsQueryable()));
        locRepo.GetAsync(locRootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(locRoot);
        locRepo.GetAsync(locChildGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(locChildGroup);

        var locService = new LocationAppService(locRepo, new LocationMapper())
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        // Leaf parent rejected on create
        (await Should.ThrowAsync<BusinessException>(() => locService.CreateAsync(new CreateUpdateLocationDto
        {
            LocationName = "Desk A",
            ParentLocationId = locLeafId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Cycle rejected on update (HQ -> Floor 1)
        (await Should.ThrowAsync<BusinessException>(() => locService.UpdateAsync(locRootId, new CreateUpdateLocationDto
        {
            LocationName = "HQ",
            ParentLocationId = locChildGroupId,
            IsGroup = true,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Ungrouping with children rejected
        (await Should.ThrowAsync<BusinessException>(() => locService.UpdateAsync(locChildGroupId, new CreateUpdateLocationDto
        {
            LocationName = "Floor 1",
            ParentLocationId = locRootId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 2) HierarchyMasterDataAppService
        var tGroupId = Guid.NewGuid();
        var tLeafId = Guid.NewGuid();
        var tGroup = new Territory(tGroupId, "APAC", null, isGroup: true);
        var tLeaf = new Territory(tLeafId, "Malaysia", tGroupId, isGroup: false);
        var tRepo = Substitute.For<IRepository<Territory, Guid>>();
        tRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { tGroup, tLeaf }.AsQueryable()));

        var cgGroupId = Guid.NewGuid();
        var cgLeafId = Guid.NewGuid();
        var cgGroup = new CustomerGroup(cgGroupId, "Commercial", null, isGroup: true);
        var cgLeaf = new CustomerGroup(cgLeafId, "Retail", cgGroupId, isGroup: false);
        var cgRepo = Substitute.For<IRepository<CustomerGroup, Guid>>();
        cgRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { cgGroup, cgLeaf }.AsQueryable()));

        var sgGroupId = Guid.NewGuid();
        var sgLeafId = Guid.NewGuid();
        var sgGroup = new SupplierGroup(sgGroupId, "Materials", null, isGroup: true);
        var sgLeaf = new SupplierGroup(sgLeafId, "Steel", sgGroupId, isGroup: false);
        var sgRepo = Substitute.For<IRepository<SupplierGroup, Guid>>();
        sgRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sgGroup, sgLeaf }.AsQueryable()));

        var hierarchyService = new HierarchyMasterDataAppService(tRepo, cgRepo, sgRepo)
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        (await Should.ThrowAsync<BusinessException>(() => hierarchyService.CreateTerritoryAsync(
            new CreateHierarchyNodeDto { Name = "Penang", ParentId = tLeafId, IsGroup = false })))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (await Should.ThrowAsync<BusinessException>(() => hierarchyService.DeleteTerritoryAsync(tGroupId)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => hierarchyService.CreateCustomerGroupAsync(
            new CreateHierarchyNodeDto { Name = "Mini Retail", ParentId = cgLeafId, IsGroup = false })))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (await Should.ThrowAsync<BusinessException>(() => hierarchyService.DeleteCustomerGroupAsync(cgGroupId)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => hierarchyService.CreateSupplierGroupAsync(
            new CreateHierarchyNodeDto { Name = "Alloy Steel", ParentId = sgLeafId, IsGroup = false })))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (await Should.ThrowAsync<BusinessException>(() => hierarchyService.DeleteSupplierGroupAsync(sgGroupId)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }
}
