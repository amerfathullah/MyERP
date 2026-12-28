using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MyERP.BackgroundWorkers;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice.BackgroundJobs;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.Data;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Volo.Abp.Uow;
using Xunit;

namespace MyERP.EInvoice;

public abstract class EInvoiceConsolidationLifecycleTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private IRepository<SalesInvoice, Guid> Invoices => GetRequiredService<IRepository<SalesInvoice, Guid>>();

    private Task SaveAsync() => GetRequiredService<IUnitOfWorkManager>().Current!.SaveChangesAsync();

    private async Task<(Company Company, SalesInvoice Mixed, SalesInvoice Small)> SeedAsync()
    {
        var company = await GetRequiredService<IRepository<Company, Guid>>().InsertAsync(
            new Company(Guid.NewGuid(), "Consolidation Co")
            {
                EnableLhdnInvoice = true, TaxId = "C1", MsicCode = "46900", RegistrationNumber = "2020",
            }, autoSave: true);
        await GetRequiredService<IRepository<DocumentSeries, Guid>>().InsertAsync(
            new DocumentSeries(Guid.NewGuid(), company.Id, "SI", "SalesInvoice", "SINV-"), autoSave: true);
        var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(
            new Customer(Guid.NewGuid(), company.Id, "Walk-In"), autoSave: true);

        var mixed = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "B2C-1", DateTime.Today);
        mixed.AddItem(Guid.NewGuid(), "Crane", 1m, 12000m, 0m);
        mixed.AddItem(Guid.NewGuid(), "Rope", 1m, 100m, 0m);
        var small = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "B2C-2", DateTime.Today);
        small.AddItem(Guid.NewGuid(), "Hook", 1m, 50m, 0m);
        foreach (var invoice in new[] { mixed, small })
        {
            invoice.Submit();
            invoice.Post();
            await Invoices.InsertAsync(invoice, autoSave: true);
        }

        return (company, mixed, small);
    }

    [Fact]
    public async Task Consolidated_and_split_documents_are_numbered_and_stay_out_of_the_ledger_and_reports()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, mixed, small) = await SeedAsync();
            var ids = await GetRequiredService<EInvoiceConsolidationService>()
                .ConsolidateInvoicesAsync(new List<Guid> { mixed.Id, small.Id }, company.Id);
            await SaveAsync();

            var created = await Invoices.GetListAsync(i => ids.Contains(i.Id));
            created.Count.ShouldBe(2);
            created.ShouldAllBe(i => i.IsEInvoiceOnly && i.InvoiceNumber.StartsWith("SINV-"));
            created.Select(i => i.InvoiceNumber).Distinct().Count().ShouldBe(2);

            var sales = GetRequiredService<ISalesInvoiceAppService>();
            foreach (var id in ids)
            {
                (await Should.ThrowAsync<BusinessException>(() => sales.PostAsync(id)))
                    .Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceOnlyDocument);
            }

            var candidates = await GetRequiredService<IEInvoiceAppService>().GetConsolidationCandidatesAsync(
                new GetConsolidationCandidatesInputDto { CompanyId = company.Id, MaxAmount = 1000000m });
            candidates.ShouldNotContain(c => ids.Contains(c.InvoiceId));

            var analytics = (await Invoices.GetListAsync(i => i.CompanyId == company.Id && !i.IsEInvoiceOnly)).Sum(i => i.GrandTotal);
            analytics.ShouldBe(12150m);
        });
    }

    [Fact]
    public async Task Cancelling_the_consolidated_documents_frees_the_originals()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, mixed, small) = await SeedAsync();
            var consolidation = GetRequiredService<EInvoiceConsolidationService>();
            var ids = await consolidation.ConsolidateInvoicesAsync(new List<Guid> { mixed.Id, small.Id }, company.Id);
            await SaveAsync();

            var validation = GetRequiredService<EInvoiceValidationService>();
            (await validation.ValidateForSubmissionAsync(mixed, company.Id)).ShouldContain(e => e.Contains("merged into a consolidated"));

            var sales = GetRequiredService<ISalesInvoiceAppService>();
            foreach (var id in ids)
            {
                (await sales.CancelAsync(id)).Status.ShouldBe(DocumentStatus.Cancelled.ToString());
            }
            await SaveAsync();

            (await Invoices.GetAsync(mixed.Id)).ConsolidatedSalesInvoiceId.ShouldBeNull();
            (await validation.ValidateForSubmissionAsync(mixed, company.Id)).ShouldNotContain(e => e.Contains("merged into a consolidated"));

            (await consolidation.ConsolidateInvoicesAsync(new List<Guid> { mixed.Id, small.Id }, company.Id)).Count.ShouldBe(2);
        });
    }

    [Fact]
    public async Task Invoice_awaiting_lhdn_validation_cannot_be_cancelled()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (_, _, small) = await SeedAsync();
            small.EInvoiceStatus = EInvoiceStatus.Pending;
            await Invoices.UpdateAsync(small, autoSave: true);

            (await Should.ThrowAsync<BusinessException>(
                () => GetRequiredService<ISalesInvoiceAppService>().CancelAsync(small.Id)))
                .Code.ShouldBe(MyERPDomainErrorCodes.CannotCancelInvoiceWithValidEInvoice);
        });
    }

    [Fact]
    public async Task Poller_enqueues_one_sync_per_company_with_undecided_submissions_in_every_tenant()
    {
        var tenantId = Guid.NewGuid();
        var hostCompany = Guid.NewGuid();
        var tenantCompany = Guid.NewGuid();
        var jobs = Substitute.For<IBackgroundJobManager>();

        await WithUnitOfWorkAsync(async () =>
        {
            var repository = GetRequiredService<IRepository<EInvoiceSubmission, Guid>>();
            async Task AddAsync(Guid company, Guid? tenant, string status)
            {
                var submission = new EInvoiceSubmission(Guid.NewGuid(), company, "SalesInvoice", Guid.NewGuid(), tenant);
                submission.MarkAccepted("SUB", "UUID", null, null, null);
                submission.Status = status;
                await repository.InsertAsync(submission, autoSave: true);
            }

            await AddAsync(hostCompany, null, EInvoiceConsts.SubmittedStatus);
            await AddAsync(hostCompany, null, EInvoiceConsts.InProgressStatus);
            await AddAsync(tenantCompany, tenantId, EInvoiceConsts.SubmittedStatus);
            await AddAsync(Guid.NewGuid(), null, EInvoiceConsts.ValidStatus);

            var services = Substitute.For<IServiceProvider>();
            services.GetService(typeof(IRepository<EInvoiceSubmission, Guid>)).Returns(repository);
            services.GetService(typeof(IDataFilter)).Returns(GetRequiredService<IDataFilter>());
            services.GetService(typeof(IBackgroundJobManager)).Returns(jobs);
            await LhdnStatusPollingWorker.EnqueueSyncJobsAsync(services);
        });

        var enqueued = jobs.ReceivedCalls().Select(c => c.GetArguments()[0]).OfType<LhdnPendingStatusSyncJobArgs>()
            .Where(a => a.CompanyId == hostCompany || a.CompanyId == tenantCompany || a.TenantId == tenantId).ToList();
        enqueued.Count.ShouldBe(2);
        enqueued.ShouldContain(a => a.CompanyId == tenantCompany && a.TenantId == tenantId);
        jobs.ReceivedCalls().Count().ShouldBe(2);
    }

    /// <summary>
    /// The job server calls jobs with no unit of work around them. A job that reads through a queryable without
    /// opening its own throws every time, which tests that wrap the call in a unit of work cannot see.
    /// </summary>
    [Fact]
    public async Task Lhdn_jobs_run_without_a_surrounding_unit_of_work()
    {
        var companyId = await WithUnitOfWorkAsync(async () =>
        {
            var (company, _, _) = await SeedAsync();
            var submission = new EInvoiceSubmission(Guid.NewGuid(), company.Id, "SalesInvoice", Guid.NewGuid());
            submission.MarkAccepted("SUB-JOB", "UUID-JOB", null, null, null);
            await GetRequiredService<IRepository<EInvoiceSubmission, Guid>>().InsertAsync(submission, autoSave: true);
            return company.Id;
        });

        await Should.NotThrowAsync(() => GetRequiredService<LhdnPendingStatusSyncJob>()
            .ExecuteAsync(new LhdnPendingStatusSyncJobArgs { CompanyId = companyId }));
        await Should.NotThrowAsync(() => GetRequiredService<LhdnConsolidationReminderJob>()
            .ExecuteAsync(new LhdnConsolidationReminderJobArgs
            {
                CompanyId = companyId,
                AsOfDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1).AddMonths(1),
            }));
    }
}
