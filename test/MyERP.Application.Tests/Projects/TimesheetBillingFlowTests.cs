using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Projects.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Projects;

/// <summary>
/// Follows employee time from timesheet to Sales Invoice and back: the hours count as billed only while a
/// submitted, uncredited invoice charges them. Per ERPNext timesheet_billing.py and test_timesheet.py.
/// </summary>
public abstract class TimesheetBillingFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime Day = new(MalaysiaTime.Today.Year - 1, 1, 15);

    [Fact]
    public async Task Time_Is_Billed_On_Submit_And_Released_On_Cancel()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSBILL");
            var ts = await SubmitTimesheetAsync(f, Log(9, 11, 100m), Log(11, 14, 100m), Log(14, 15, 80m, "Design"));

            var result = await BillAsync(f);
            result.TotalAmount.ShouldBe(580m);
            result.DetailCount.ShouldBe(3);

            // One line per activity and rate, charged as the chosen service item
            var draft = await Invoices.GetAsync(result.InvoiceId);
            draft.Items.Count.ShouldBe(2);
            draft.Items.ShouldAllBe(i => i.ItemId == f.Item.Id);
            draft.Items.Single(i => i.UnitPrice == 100m).Quantity.ShouldBe(5m);
            draft.ProjectId.ShouldBe(f.Project.Id);
            (await Invoices.GetTimesheetsAsync(draft.Id)).Select(r => r.BillingAmount).ShouldBe(new[] { 200m, 300m, 80m });

            // A draft invoice bills nothing yet
            var open = await Timesheets.GetAsync(ts.Id);
            open.Status.ShouldBe(TimesheetStatus.Submitted);
            (await ProjectAsync(f)).TotalBilledAmount.ShouldBe(0m);

            await Invoices.SubmitAsync(draft.Id);
            var billed = await Timesheets.GetAsync(ts.Id);
            billed.Status.ShouldBe(TimesheetStatus.Billed);
            billed.PerBilled.ShouldBe(100m);
            billed.TotalBilledHours.ShouldBe(6m);
            billed.Details.ShouldAllBe(d => d.SalesInvoiceNumber == draft.InvoiceNumber);
            (await ProjectAsync(f)).TotalBilledAmount.ShouldBe(580m);
            (await Timesheets.GetUnbilledSummaryAsync(f.Company.Id, f.Project.Id)).ShouldBeEmpty();
            (await Should.ThrowAsync<BusinessException>(() => Timesheets.CancelAsync(ts.Id)))
                .Code.ShouldBe(MyERPDomainErrorCodes.TimeLogAlreadyBilled);

            await Invoices.PostAsync(draft.Id);
            await Invoices.CancelAsync(draft.Id);
            var released = await Timesheets.GetAsync(ts.Id);
            released.Status.ShouldBe(TimesheetStatus.Submitted);
            released.PerBilled.ShouldBe(0m);
            released.Details.ShouldAllBe(d => d.SalesInvoiceId == null);
            (await ProjectAsync(f)).TotalBilledAmount.ShouldBe(0m);

            // The amended invoice charges the same time logs again
            var amended = await Invoices.AmendAsync(draft.Id);
            await Invoices.SubmitAsync(amended.Id);
            (await Timesheets.GetAsync(ts.Id)).Details.ShouldAllBe(d => d.SalesInvoiceId == amended.Id);
        });
    }

    [Fact]
    public async Task Second_Invoice_For_The_Same_Time_Cannot_Be_Submitted()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSDUP");
            await SubmitTimesheetAsync(f, Log(9, 11, 100m));
            var first = await BillAsync(f);
            var second = await BillAsync(f);

            await Invoices.SubmitAsync(first.InvoiceId);
            (await Should.ThrowAsync<BusinessException>(() => Invoices.SubmitAsync(second.InvoiceId)))
                .Code.ShouldBe(MyERPDomainErrorCodes.TimeLogAlreadyBilled);
        });
    }

    [Fact]
    public async Task Partly_Billed_Timesheet_Keeps_Billed_Rows_When_Edited()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSPART");
            var ts = await SubmitTimesheetAsync(f, Log(9, 12, 100m), Log(24 + 9, 24 + 10, 100m));

            var bill = await Timesheets.CreateInvoiceFromTimesheetsAsync(new CreateTimesheetInvoiceDto
            {
                CompanyId = f.Company.Id, CustomerId = f.Customer.Id, ItemId = f.Item.Id, TimesheetId = ts.Id,
                FromDate = Day, ToDate = Day,
            });
            await Invoices.SubmitAsync(bill.InvoiceId);

            var partly = await Timesheets.GetAsync(ts.Id);
            partly.Status.ShouldBe(TimesheetStatus.PartiallyBilled);
            partly.PerBilled.ShouldBe(75m);

            // Extending the unbilled log keeps the invoice link of the billed one
            var edit = ToInput(partly);
            edit.Details[1].ToTime = edit.Details[1].FromTime.AddHours(3);
            var edited = await Timesheets.UpdateAsync(ts.Id, edit);
            edited.PerBilled.ShouldBe(50m);
            edited.Details.Count(d => d.SalesInvoiceId == bill.InvoiceId).ShouldBe(1);
            edited.TotalBillableHours.ShouldBe(6m);

            // A billed log can be neither changed nor removed, nor handed to another customer
            var change = ToInput(await Timesheets.GetAsync(ts.Id));
            change.Details[0].BillingRate = 500m;
            (await Should.ThrowAsync<BusinessException>(() => Timesheets.UpdateAsync(ts.Id, change)))
                .Code.ShouldBe(MyERPDomainErrorCodes.TimeLogAlreadyBilled);
            var remove = ToInput(await Timesheets.GetAsync(ts.Id));
            remove.Details.RemoveAt(0);
            (await Should.ThrowAsync<BusinessException>(() => Timesheets.UpdateAsync(ts.Id, remove)))
                .Code.ShouldBe(MyERPDomainErrorCodes.TimeLogAlreadyBilled);
            var hand = ToInput(await Timesheets.GetAsync(ts.Id));
            hand.CustomerId = f.Customer.Id;
            (await Should.ThrowAsync<BusinessException>(() => Timesheets.UpdateAsync(ts.Id, hand)))
                .Code.ShouldBe(MyERPDomainErrorCodes.BilledTimesheetLocked);
        });
    }

    [Fact]
    public async Task Only_A_Full_Credit_Releases_The_Time()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSCRED");
            var ts = await SubmitTimesheetAsync(f, Log(9, 13, 100m));
            var bill = await BillAsync(f);
            await Invoices.SubmitAsync(bill.InvoiceId);
            await Invoices.PostAsync(bill.InvoiceId);

            await CreditAsync(f, bill.InvoiceId, 1m);
            (await Timesheets.GetAsync(ts.Id)).Status.ShouldBe(TimesheetStatus.Billed);
            (await ProjectAsync(f)).TotalBilledAmount.ShouldBe(300m);

            var rest = await CreditAsync(f, bill.InvoiceId, 3m);
            (await Timesheets.GetAsync(ts.Id)).Status.ShouldBe(TimesheetStatus.Submitted);
            (await ProjectAsync(f)).TotalBilledAmount.ShouldBe(0m);

            await Invoices.PostAsync(rest);
            await Invoices.CancelAsync(rest);
            (await Timesheets.GetAsync(ts.Id)).Status.ShouldBe(TimesheetStatus.Billed);
            (await ProjectAsync(f)).TotalBilledAmount.ShouldBe(300m);
        });
    }

    [Fact]
    public async Task Timesheet_Of_Another_Customer_Is_Not_Billed()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSCUST");
            var other = await Repo<Customer>().InsertAsync(new Customer(Guid.NewGuid(), f.Company.Id, "Other"), autoSave: true);
            var input = Input(f, Log(9, 11, 100m));
            input.CustomerId = other.Id;
            input.Details[0].ProjectId = null;
            var ts = await Timesheets.CreateAsync(input);
            await Timesheets.SubmitAsync(ts.Id);

            (await Should.ThrowAsync<BusinessException>(() => Timesheets.CreateInvoiceFromTimesheetsAsync(
                new CreateTimesheetInvoiceDto { CompanyId = f.Company.Id, CustomerId = f.Customer.Id, ItemId = f.Item.Id })))
                .Code.ShouldBe(MyERPDomainErrorCodes.NoUnbilledTimesheetEntries);
            (await Timesheets.GetUnbilledSummaryAsync(f.Company.Id, null, customerId: other.Id)).Single().TotalAmount.ShouldBe(200m);
            (await Timesheets.GetUnbilledSummaryAsync(f.Company.Id, null, customerId: f.Customer.Id)).ShouldBeEmpty();
        });
    }

    [Fact]
    public async Task Billing_Hours_Can_Differ_From_Hours_Worked()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSHOURS");
            var log = Log(9, 13, 100m);
            log.BillingHours = 3m;
            var ts = await SubmitTimesheetAsync(f, log);

            ts.TotalHours.ShouldBe(4m);
            ts.TotalBillableHours.ShouldBe(3m);
            ts.TotalBillingAmount.ShouldBe(300m);
            (await BillAsync(f)).TotalHours.ShouldBe(3m);
        });
    }

    [Fact]
    public async Task Foreign_Currency_Time_Rolls_Up_In_Company_Currency_And_Needs_A_Rate()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSFX");
            // What a draft looks like when no rate was found on save
            var unrated = new Timesheet(Guid.NewGuid(), f.Company.Id, f.Employee.Id, Day, Day) { Currency = "USD", ExchangeRate = 0m };
            unrated.AddDetail(new TimesheetDetail(Guid.NewGuid(), unrated.Id, "Support", Day.AddHours(1), Day.AddHours(2), 1m));
            await Repo<Timesheet>().InsertAsync(unrated, autoSave: true);
            await Should.ThrowAsync<BusinessException>(() => Timesheets.SubmitAsync(unrated.Id));

            await GetRequiredService<CurrencyExchangeService>().SetExchangeRateAsync("USD", "MYR", 4m, Day.AddDays(-1));
            await CurrentUnitOfWorkSaveAsync();
            var input = Input(f, Log(9, 11, 100m));
            input.Currency = "USD";
            var ts = await Timesheets.CreateAsync(input);
            ts.ExchangeRate.ShouldBe(4m);
            await Timesheets.SubmitAsync(ts.Id);

            (await ProjectAsync(f)).TotalBillingAmount.ShouldBe(800m);
            (await Timesheets.GetUnbilledSummaryAsync(f.Company.Id, f.Project.Id)).Single().TotalAmount.ShouldBe(800m);

            var usd = await Invoices.GetAsync((await BillAsync(f)).InvoiceId);
            usd.CurrencyCode.ShouldBe("USD");
            usd.NetTotal.ShouldBe(200m);

            var myr = await Timesheets.CreateInvoiceFromTimesheetsAsync(new CreateTimesheetInvoiceDto
            {
                CompanyId = f.Company.Id, CustomerId = f.Customer.Id, ItemId = f.Item.Id,
                ProjectId = f.Project.Id, CurrencyCode = "MYR",
            });
            myr.TotalAmount.ShouldBe(800m);
        });
    }

    [Fact]
    public async Task Time_Logs_Drive_Task_Hours_Dates_And_Status()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSTASK");
            var task = await Repo<ProjectTask>().InsertAsync(
                new ProjectTask(Guid.NewGuid(), f.Project.Id, "T-1", "Build"), autoSave: true);

            var log = Log(9, 12, 100m);
            log.ProjectId = null;
            log.TaskId = task.Id;
            var ts = await SubmitTimesheetAsync(f, log);
            ts.Details.Single().ProjectId.ShouldBe(f.Project.Id);

            var working = await Repo<ProjectTask>().GetAsync(task.Id);
            working.ActualHours.ShouldBe(3m);
            working.ActualStartDate.ShouldBe(Day.AddHours(9));
            working.Status.ShouldBe(ProjectTaskStatus.Working);

            await Timesheets.CancelAsync(ts.Id);
            var reopened = await Repo<ProjectTask>().GetAsync(task.Id);
            reopened.ActualHours.ShouldBe(0m);
            reopened.Status.ShouldBe(ProjectTaskStatus.Open);

            var done = Log(13, 15, 100m);
            done.TaskId = task.Id;
            done.IsCompleted = true;
            await SubmitTimesheetAsync(f, done);
            (await Repo<ProjectTask>().GetAsync(task.Id)).Status.ShouldBe(ProjectTaskStatus.Completed);
            (await ProjectAsync(f)).PercentComplete.ShouldBe(100m);
        });
    }

    [Fact]
    public async Task Task_Must_Be_Open_And_In_The_Chosen_Project()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSTASK2");
            var otherProject = await Repo<Project>().InsertAsync(
                new Project(Guid.NewGuid(), f.Company.Id, "TSTASK2-B", "Other"), autoSave: true);
            var foreign = await Repo<ProjectTask>().InsertAsync(
                new ProjectTask(Guid.NewGuid(), otherProject.Id, "T-1", "Foreign"), autoSave: true);
            var cancelled = new ProjectTask(Guid.NewGuid(), f.Project.Id, "T-2", "Dropped");
            cancelled.Cancel();
            await Repo<ProjectTask>().InsertAsync(cancelled, autoSave: true);

            var log = Log(9, 10, 100m);
            log.ProjectId = f.Project.Id;
            log.TaskId = foreign.Id;
            (await Should.ThrowAsync<BusinessException>(() => Timesheets.CreateAsync(Input(f, log))))
                .Code.ShouldBe(MyERPDomainErrorCodes.TaskNotInProject);
            log.TaskId = cancelled.Id;
            (await Should.ThrowAsync<BusinessException>(() => Timesheets.CreateAsync(Input(f, log))))
                .Code.ShouldBe(MyERPDomainErrorCodes.TimesheetTaskCancelled);
        });
    }

    [Fact]
    public async Task Missing_End_Time_And_Dates_Follow_The_Logs()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSTIME");
            var log = Log(22, 22, 100m);
            log.ToTime = default;
            log.Hours = 4m;
            var ts = await Timesheets.CreateAsync(Input(f, log));

            ts.Details.Single().ToTime.ShouldBe(Day.AddHours(26));
            ts.StartDate.ShouldBe(Day);
            ts.EndDate.ShouldBe(Day.AddDays(1));
        });
    }

    [Fact]
    public async Task Invoice_On_A_Project_Leaves_Unbilled_Time_Alone()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("TSPLAIN");
            await SubmitTimesheetAsync(f, Log(9, 11, 100m));

            var invoice = await Invoices.CreateAsync(new CreateSalesInvoiceDto
            {
                CompanyId = f.Company.Id, CustomerId = f.Customer.Id, IssueDate = MalaysiaTime.Today, ProjectId = f.Project.Id,
                Items = new List<CreateSalesInvoiceItemDto>
                {
                    new() { ItemId = f.Item.Id, Description = "Licence", Quantity = 1m, UnitPrice = 50m },
                },
            });
            invoice.Items.Count.ShouldBe(1);
            (await Timesheets.GetUnbilledSummaryAsync(f.Company.Id, f.Project.Id)).Single().TotalHours.ShouldBe(2m);
        });
    }

    private ITimesheetAppService Timesheets => GetRequiredService<ITimesheetAppService>();
    private ISalesInvoiceAppService Invoices => GetRequiredService<ISalesInvoiceAppService>();
    private IRepository<T, Guid> Repo<T>() where T : class, Volo.Abp.Domain.Entities.IEntity<Guid> =>
        GetRequiredService<IRepository<T, Guid>>();
    private Task<Project> ProjectAsync(Fixture f) => Repo<Project>().GetAsync(f.Project.Id);
    private Task CurrentUnitOfWorkSaveAsync() =>
        GetRequiredService<Volo.Abp.Uow.IUnitOfWorkManager>().Current!.SaveChangesAsync();

    private static CreateTimesheetDetailDto Log(int fromHour, int toHour, decimal rate, string activity = "Development") => new()
    {
        ActivityType = activity,
        FromTime = Day.AddHours(fromHour),
        ToTime = Day.AddHours(toHour),
        Hours = toHour - fromHour,
        IsBillable = true,
        BillingRate = rate,
        CostingRate = 40m,
    };

    private static CreateTimesheetDto Input(Fixture f, params CreateTimesheetDetailDto[] logs)
    {
        foreach (var log in logs.Where(l => l.TaskId == null)) log.ProjectId ??= f.Project.Id;
        return new CreateTimesheetDto
        {
            CompanyId = f.Company.Id,
            EmployeeId = f.Employee.Id,
            EmployeeName = f.Employee.FullName,
            StartDate = Day,
            EndDate = Day,
            Details = logs.ToList(),
        };
    }

    private static CreateTimesheetDto ToInput(TimesheetDto ts) => new()
    {
        CompanyId = ts.CompanyId,
        EmployeeId = ts.EmployeeId,
        EmployeeName = ts.EmployeeName,
        StartDate = ts.StartDate,
        EndDate = ts.EndDate,
        CustomerId = ts.CustomerId,
        Currency = ts.Currency,
        ExchangeRate = ts.ExchangeRate,
        Details = ts.Details.Select(d => new CreateTimesheetDetailDto
        {
            Id = d.Id,
            ActivityType = d.ActivityType,
            FromTime = d.FromTime,
            ToTime = d.ToTime,
            Hours = d.Hours,
            ProjectId = d.ProjectId,
            TaskId = d.TaskId,
            IsBillable = d.IsBillable,
            BillingHours = d.BillingHours,
            BillingRate = d.BillingRate,
            CostingRate = d.CostingRate,
            Description = d.Description,
        }).ToList(),
    };

    private async Task<TimesheetDto> SubmitTimesheetAsync(Fixture f, params CreateTimesheetDetailDto[] logs)
    {
        var ts = await Timesheets.CreateAsync(Input(f, logs));
        return await Timesheets.SubmitAsync(ts.Id);
    }

    private Task<TimesheetBillingResultDto> BillAsync(Fixture f) =>
        Timesheets.CreateInvoiceFromTimesheetsAsync(new CreateTimesheetInvoiceDto
        {
            CompanyId = f.Company.Id, CustomerId = f.Customer.Id, ItemId = f.Item.Id, ProjectId = f.Project.Id,
        });

    private async Task<Guid> CreditAsync(Fixture f, Guid invoiceId, decimal hours)
    {
        var note = await Invoices.CreateAsync(new CreateSalesInvoiceDto
        {
            CompanyId = f.Company.Id, CustomerId = f.Customer.Id, IssueDate = MalaysiaTime.Today, ProjectId = f.Project.Id,
            IsReturn = true, ReturnAgainstId = invoiceId,
            Items = new List<CreateSalesInvoiceItemDto>
            {
                new() { ItemId = f.Item.Id, Description = "Credit", Quantity = -hours, UnitPrice = 100m },
            },
        });
        await Invoices.SubmitAsync(note.Id);
        return note.Id;
    }

    private async Task<Fixture> ProvisionAsync(string code)
    {
        var companyDto = await GetRequiredService<ICompanyAppService>().CreateAsync(
            new CreateUpdateCompanyDto { Name = $"{code} Co", CurrencyCode = "MYR" });
        var company = await Repo<Company>().GetAsync(companyDto.Id);
        if (!await Repo<FiscalYear>().AnyAsync(y => y.CompanyId == company.Id))
        {
            await Repo<FiscalYear>().InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, $"{code} FY",
                new DateTime(MalaysiaTime.Today.Year - 1, 1, 1), new DateTime(MalaysiaTime.Today.Year, 12, 31)), autoSave: true);
        }

        var customer = await Repo<Customer>().InsertAsync(
            new Customer(Guid.NewGuid(), company.Id, $"{code} Customer"), autoSave: true);
        var item = await Repo<Item>().InsertAsync(
            new Item(Guid.NewGuid(), company.Id, $"{code}-SVC", "Consulting", ItemType.Service), autoSave: true);
        var employee = await Repo<Employee>().InsertAsync(
            new Employee(Guid.NewGuid(), company.Id, $"{code}-E1", "Aina"), autoSave: true);
        var project = await Repo<Project>().InsertAsync(
            new Project(Guid.NewGuid(), company.Id, $"{code}-P1", $"{code} Project") { CustomerId = customer.Id }, autoSave: true);
        return new Fixture(company, customer, item, employee, project);
    }

    private sealed record Fixture(Company Company, Customer Customer, Item Item, Employee Employee, Project Project);
}
