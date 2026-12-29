using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.BackgroundJobs;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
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
using Volo.Abp.Modularity;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.EInvoice;

public abstract class LhdnWorkflowParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task SubmitConsolidatedAsync_RejectsPendingAndMergedChildInvoices_WithEfCore()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var subRepo = GetRequiredService<IRepository<EInvoiceSubmission, Guid>>();
            var consRepo = GetRequiredService<IRepository<EInvoiceConsolidation, Guid>>();
            var logRepo = GetRequiredService<IRepository<LhdnSuccessLog, Guid>>();

            var mockLhdn = Substitute.For<ILhdnApiClient>();
            var mockSettings = Substitute.For<ISettingProvider>();
            mockSettings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
            mockSettings.GetOrNullAsync("EInvoice.AccessToken").Returns("tok-ef");

            var eiService = new EInvoiceAppService(
                new EInvoiceService(mockLhdn, subRepo, logRepo),
                new InvoiceDocumentBuilder(),
                new InvoiceDocumentSigner(),
                new EInvoiceValidationService(companyRepo, customerRepo, supplierRepo, siRepo, piRepo, consRepo),
                new EInvoiceConsolidationService(siRepo, consRepo, customerRepo, GetRequiredService<IGuidGenerator>(), new MyERP.EInvoice.SequentialDocumentNumberGenerator()),
                new TaxpayerValidationService(mockLhdn, mockSettings),
                subRepo, consRepo, logRepo, siRepo, piRepo, customerRepo, supplierRepo, companyRepo, mockSettings, itemRepo)
            {
                LazyServiceProvider = GetRequiredService<IAbpLazyServiceProvider>(),
            };

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "EF LHDN Parity Co")
            {
                EnableLhdnInvoice = true,
                TaxId = "C2222222220",
                MsicCode = "62010",
                RegistrationNumber = "202001009999",
            }, autoSave: true);

            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "General Public"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "LHDN-SVC", "Retail Svc", ItemType.Service), autoSave: true);

            var pending = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "CONSOL-EF-PEND", DateTime.UtcNow.Date)
            {
                IsConsolidated = true,
                EInvoiceStatus = EInvoiceStatus.Pending,
            };
            pending.AddItem(item.Id, "Svc", 1m, 150m, 0m);
            pending.Submit();
            await siRepo.InsertAsync(pending, autoSave: true);

            var child = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SI-EF-CHILD", DateTime.UtcNow.Date)
            {
                ConsolidatedSalesInvoiceId = pending.Id,
                EInvoiceStatus = EInvoiceStatus.NotSubmitted,
            };
            child.AddItem(item.Id, "Svc", 1m, 150m, 0m);
            child.Submit();
            await siRepo.InsertAsync(child, autoSave: true);

            var exPending = await Should.ThrowAsync<BusinessException>(() => eiService.SubmitConsolidatedAsync(new SubmitEInvoiceDto
            {
                CompanyId = company.Id,
                SourceDocumentType = "SalesInvoice",
                SourceDocumentId = pending.Id,
            }));
            exPending.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);

            var exMerged = await Should.ThrowAsync<BusinessException>(() => eiService.SubmitConsolidatedAsync(new SubmitEInvoiceDto
            {
                CompanyId = company.Id,
                SourceDocumentType = "SalesInvoice",
                SourceDocumentId = child.Id,
            }));
            exMerged.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);
        });
    }

    [Fact]
    public async Task LhdnConsolidationReminderJob_CountsReleasedChildrenAndSubmittedInvoices_WithEfCore()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var consRepo = GetRequiredService<IRepository<EInvoiceConsolidation, Guid>>();

            var asOfDate = new DateTime(2026, 7, 5, 0, 0, 0, DateTimeKind.Utc);
            var prevDate = new DateTime(2026, 6, 18, 0, 0, 0, DateTimeKind.Utc);

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "EF LHDN Rem Co")
            {
                EnableLhdnInvoice = true,
            }, autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Walk-In"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "LHDN-REM", "Retail", ItemType.Service), autoSave: true);

            var cancelledParent = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "CONSOL-EF-CAN", prevDate)
            {
                IsConsolidated = true,
                EInvoiceStatus = EInvoiceStatus.Cancelled,
            };
            cancelledParent.AddItem(item.Id, "Retail", 1m, 120m, 0m);
            cancelledParent.Submit();
            await siRepo.InsertAsync(cancelledParent, autoSave: true);

            var releasedChild = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "SI-EF-REL", prevDate)
            {
                EInvoiceStatus = EInvoiceStatus.Cancelled,
            };
            releasedChild.AddItem(item.Id, "Retail", 1m, 120m, 0m);
            releasedChild.Submit();
            await siRepo.InsertAsync(releasedChild, autoSave: true);

            await consRepo.InsertAsync(new EInvoiceConsolidation(Guid.NewGuid(), company.Id, cancelledParent.Id, releasedChild.Id), autoSave: true);

            var user = new IdentityUser(Guid.NewGuid(), "fin-ef", "fin@ef.test");
            var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
            userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { user }.AsQueryable()));

            var bodies = new List<string>();
            var emailSender = Substitute.For<IEmailSender>();
            emailSender.SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Do<string>(b => bodies.Add(b)), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs?>())
                .Returns(Task.CompletedTask);

            var job = new LhdnConsolidationReminderJob(
                siRepo, consRepo, companyRepo, userRepo, customerRepo, emailSender,
                NullLogger<LhdnConsolidationReminderJob>.Instance);

            await job.ExecuteAsync(new LhdnConsolidationReminderJobArgs
            {
                CompanyId = company.Id,
                AsOfDate = asOfDate,
            });

            bodies.Count.ShouldBe(1);
            bodies[0].ShouldContain("Unconsolidated B2C Invoices:</strong> 1");
            bodies[0].ShouldContain("MYR 120.00");
        });
    }

    [Fact]
    public async Task EInvoiceAppService_GetListAsync_FiltersByCompanyStatusSearchAndPopulatesSourceNumber()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var subRepo = GetRequiredService<IRepository<EInvoiceSubmission, Guid>>();
            var appService = GetRequiredService<IEInvoiceAppService>();

            var coA = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "EInv List Co A"), autoSave: true);
            var coB = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "EInv List Co B"), autoSave: true);
            var custA = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), coA.Id, "Cust A"), autoSave: true);
            var custB = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), coB.Id, "Cust B"), autoSave: true);

            var siA1 = await siRepo.InsertAsync(new SalesInvoice(Guid.NewGuid(), coA.Id, custA.Id, "SI-LHDN-1001", DateTime.UtcNow.Date), autoSave: true);
            var siA2 = await siRepo.InsertAsync(new SalesInvoice(Guid.NewGuid(), coA.Id, custA.Id, "SI-LHDN-1002", DateTime.UtcNow.Date), autoSave: true);
            var siB1 = await siRepo.InsertAsync(new SalesInvoice(Guid.NewGuid(), coB.Id, custB.Id, "SI-LHDN-2001", DateTime.UtcNow.Date), autoSave: true);

            var s1 = new EInvoiceSubmission(Guid.NewGuid(), coA.Id, "SalesInvoice", siA1.Id);
            s1.MarkAccepted("SUB-A1", "UUID-A1", "LONG-A1", null, """{"ok":true}""");
            s1.Status = EInvoiceConsts.ValidStatus;
            await subRepo.InsertAsync(s1, autoSave: true);

            var s2 = new EInvoiceSubmission(Guid.NewGuid(), coA.Id, "SalesInvoice", siA2.Id);
            s2.MarkAccepted("SUB-A2", "UUID-A2", "LONG-A2", null, """{"pending":true}""");
            await subRepo.InsertAsync(s2, autoSave: true);

            var s3 = new EInvoiceSubmission(Guid.NewGuid(), coB.Id, "SalesInvoice", siB1.Id);
            s3.MarkAccepted("SUB-B1", "UUID-B1", "LONG-B1", null, """{"other":true}""");
            s3.Status = EInvoiceConsts.ValidStatus;
            await subRepo.InsertAsync(s3, autoSave: true);

            // Company + AwaitingValidation filter
            var awaiting = await appService.GetListAsync(new GetEInvoiceSubmissionListDto
            {
                CompanyId = coA.Id,
                Status = "AwaitingValidation",
                MaxResultCount = 20,
            });
            awaiting.TotalCount.ShouldBe(1);
            awaiting.Items[0].SourceDocumentNumber.ShouldBe("SI-LHDN-1002");
            awaiting.Items[0].RawResponse.ShouldBe("""{"pending":true}""");

            // Search by invoice number
            var byNumber = await appService.GetListAsync(new GetEInvoiceSubmissionListDto
            {
                CompanyId = coA.Id,
                Filter = "SI-LHDN-1001",
                MaxResultCount = 20,
            });
            byNumber.TotalCount.ShouldBe(1);
            byNumber.Items[0].DocumentUuid.ShouldBe("UUID-A1");
            byNumber.Items[0].SourceDocumentNumber.ShouldBe("SI-LHDN-1001");
        });
    }
}
