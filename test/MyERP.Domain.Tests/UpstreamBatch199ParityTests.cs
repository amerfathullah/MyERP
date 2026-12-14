using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Projects;
using MyERP.Projects.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 199):
/// - EInvoiceAppService.BatchSubmitAsync deduplicates DocumentIds, preserves invoice number on failure, and surfaces BusinessException detail/code
/// - EInvoiceService.SubmitAsync rejects blank XML or access token before persisting a Pending submission row
/// - ProjectAppService.DeleteAsync blocks deleting Completed projects or projects with linked tasks/timesheets
/// - BlanketOrderAppService.CreateAsync rejects invalid OrderType and empty items
/// </summary>
public class UpstreamBatch199ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    [Fact]
    public async Task EInvoiceAppService_BatchSubmitAsync_DeduplicatesIds_AndPreservesInvoiceNumberAndErrorDetail()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var foreignSiId = Guid.NewGuid();

        var compA = new Company(companyA, "Company A") { EnableLhdnInvoice = true };
        var foreignSi = new SalesInvoice(foreignSiId, companyB, Guid.NewGuid(), "SINV-FOREIGN-99", new DateTime(2026, 6, 15));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyA, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(compA);
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(foreignSiId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignSi);

        var service = new EInvoiceAppService(
            null!, null!, null!, null!, null!, null!,
            Substitute.For<IRepository<EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            companyRepo,
            Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        var result = await service.BatchSubmitAsync(new BatchSubmitEInvoiceDto
        {
            CompanyId = companyA,
            SourceDocumentType = "SalesInvoice",
            DocumentIds = new List<Guid> { foreignSiId, foreignSiId, Guid.Empty },
        });

        result.TotalRequested.ShouldBe(1);
        result.FailedCount.ShouldBe(1);
        result.Results.Count.ShouldBe(1);
        result.Results[0].DocumentNumber.ShouldBe("SINV-FOREIGN-99");
        result.Results[0].ErrorMessage.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        // Only Guid.Empty entries rejected upfront
        var exEmpty = await Should.ThrowAsync<BusinessException>(() => service.BatchSubmitAsync(new BatchSubmitEInvoiceDto
        {
            CompanyId = companyA,
            SourceDocumentType = "SalesInvoice",
            DocumentIds = new List<Guid> { Guid.Empty },
        }));
        exEmpty.Code.ShouldBe(MyERPDomainErrorCodes.DocumentMustHaveItems);
    }

    [Fact]
    public async Task EInvoiceService_SubmitAsync_RejectsBlankXmlOrTokenWithoutInsertingSubmission()
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        var logRepo = Substitute.For<IRepository<LhdnSuccessLog, Guid>>();

        var svc = new EInvoiceService(apiClient, subRepo, logRepo);

        var exXml = await Should.ThrowAsync<BusinessException>(() => svc.SubmitAsync(
            Guid.NewGuid(), "SalesInvoice", Guid.NewGuid(), "   ", "valid-tok", LhdnEnvironment.Sandbox));
        exXml.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);

        var exTok = await Should.ThrowAsync<BusinessException>(() => svc.SubmitAsync(
            Guid.NewGuid(), "SalesInvoice", Guid.NewGuid(), "<Invoice/>", "   ", LhdnEnvironment.Sandbox));
        exTok.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);

        await subRepo.DidNotReceive().InsertAsync(Arg.Any<EInvoiceSubmission>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProjectAppService_DeleteAsync_RejectsCompletedAndLinkedProjects_AllowsCleanOpenProject()
    {
        var companyId = Guid.NewGuid();
        var completedId = Guid.NewGuid();
        var taskedId = Guid.NewGuid();
        var timesheetedId = Guid.NewGuid();
        var cleanId = Guid.NewGuid();

        var completedProject = new Project(completedId, companyId, "PROJ-1", "Done");
        completedProject.Complete();
        var taskedProject = new Project(taskedId, companyId, "PROJ-2", "With Task");
        var timesheetedProject = new Project(timesheetedId, companyId, "PROJ-3", "With TS");
        var cleanProject = new Project(cleanId, companyId, "PROJ-4", "Clean");

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.FindAsync(completedId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(completedProject);
        projRepo.FindAsync(taskedId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(taskedProject);
        projRepo.FindAsync(timesheetedId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(timesheetedProject);
        projRepo.FindAsync(cleanId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cleanProject);

        var taskRepo = Substitute.For<IRepository<ProjectTask, Guid>>();
        taskRepo.GetQueryableAsync().Returns(Task.FromResult(
            new List<ProjectTask> { new ProjectTask(Guid.NewGuid(), taskedId, "TASK-1", "Task 1") }.AsQueryable()));

        var tsRepo = Substitute.For<IRepository<TimesheetDetail, Guid>>();
        var ts = new TimesheetDetail(Guid.NewGuid(), Guid.NewGuid(), "Development", DateTime.UtcNow.AddHours(-2), DateTime.UtcNow, 2m)
        {
            ProjectId = timesheetedId,
        };
        tsRepo.GetQueryableAsync().Returns(Task.FromResult(new List<TimesheetDetail> { ts }.AsQueryable()));

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<TimesheetDetail, Guid>>().Returns(tsRepo);

        var service = new ProjectAppService(
            projRepo,
            taskRepo,
            Substitute.For<IRepository<ProjectUser, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var exCompleted = await Should.ThrowAsync<BusinessException>(() => service.DeleteAsync(completedId));
        exCompleted.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        var exTasked = await Should.ThrowAsync<BusinessException>(() => service.DeleteAsync(taskedId));
        exTasked.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exTasked.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("existing tasks");

        var exTimesheeted = await Should.ThrowAsync<BusinessException>(() => service.DeleteAsync(timesheetedId));
        exTimesheeted.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exTimesheeted.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("timesheets");

        await service.DeleteAsync(cleanId);
        await projRepo.Received(1).DeleteAsync(cleanId, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BlanketOrderAppService_CreateAsync_RejectsInvalidOrderTypeAndEmptyItems()
    {
        var service = new BlanketOrderAppService(Substitute.For<IRepository<BlanketOrder, Guid>>())
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        var exType = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateBlanketOrderDto
        {
            CompanyId = Guid.NewGuid(),
            OrderType = "Internal",
            PartyId = Guid.NewGuid(),
            FromDate = new DateTime(2026, 6, 1),
            ToDate = new DateTime(2026, 12, 31),
            Items = new[] { new CreateBlanketOrderItemDto { ItemId = Guid.NewGuid(), Qty = 10, Rate = 50 } },
        }));
        exType.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var exItems = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateBlanketOrderDto
        {
            CompanyId = Guid.NewGuid(),
            OrderType = "Selling",
            PartyId = Guid.NewGuid(),
            FromDate = new DateTime(2026, 6, 1),
            ToDate = new DateTime(2026, 12, 31),
            Items = Array.Empty<CreateBlanketOrderItemDto>(),
        }));
        exItems.Code.ShouldBe(MyERPDomainErrorCodes.DocumentMustHaveItems);
    }
}
