using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.HumanResources;
using MyERP.HumanResources.BackgroundJobs;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Accounting;

/// <summary>
/// Creates and posts documents as a tenant, the way the UI does. Entity constructors take an optional
/// tenant and overwrite the ambient one with it, so a caller that leaves it out saves a row the tenant
/// cannot see and the host can. Every test therefore reads the journal back as the tenant, checks the
/// host does not see it, and then looks for any row at all that was saved without a tenant.
/// </summary>
public abstract class TenantLedgerPostingTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private readonly Guid _tenantId = Guid.NewGuid();

    /// <summary>Rows without a tenant, per entity type, across every multi-tenant table.</summary>
    protected abstract Task<Dictionary<string, int>> CountRowsWithoutTenantAsync();

    [Fact]
    public Task Company_Setup_Belongs_To_The_Tenant() => AsTenantAsync(async f =>
    {
        var rules = await GetRequiredService<IRepository<AccountingRule, Guid>>()
            .GetListAsync(r => r.CompanyId == f.Company.Id);
        rules.ShouldNotBeEmpty();
        rules.ShouldAllBe(r => r.TenantId == _tenantId);
    });

    [Fact]
    public Task Sales_Invoice_And_Its_Cancellation() => AsTenantAsync(async f =>
    {
        await ReceiveStockAsync(f);
        var invoice = await PostSalesInvoiceAsync(f, d =>
        {
            d.UpdateStock = true;
            d.WarehouseId = f.Warehouse.Id;
        });

        await ShouldBelongToTenantAsync(f, "SalesInvoice", invoice.Id);
        await ShouldHaveTenantRowsAsync<PaymentLedgerEntry>(e => e.VoucherId == invoice.Id);
        await ShouldHaveTenantRowsAsync<StockLedgerEntry>(e => e.VoucherId == invoice.Id);

        await RequestAsync(() => GetRequiredService<ISalesInvoiceAppService>().CancelAsync(invoice.Id));

        var journals = await ShouldBelongToTenantAsync(f, "SalesInvoice", invoice.Id);
        journals.ShouldContain(j => j.VoucherType == JournalEntryVoucherType.Reversal);
        await ShouldHaveTenantRowsAsync<PaymentLedgerEntry>(e => e.VoucherId == invoice.Id && e.IsReversal);
    });

    [Fact]
    public Task Purchase_Invoice() => AsTenantAsync(async f =>
    {
        var service = GetRequiredService<IPurchaseInvoiceAppService>();
        var draft = await RequestAsync(() => service.CreateAsync(new CreatePurchaseInvoiceDto
        {
            CompanyId = f.Company.Id,
            SupplierId = f.Supplier.Id,
            IssueDate = DateTime.Today,
            UpdateStock = true,
            WarehouseId = f.Warehouse.Id,
            Items = [new() { ItemId = f.Item.Id, Description = "Row", Quantity = 2m, UnitPrice = 50m }],
        }));
        await RequestAsync(() => service.SubmitAsync(draft.Id));
        await RequestAsync(() => service.PostAsync(draft.Id));

        await ShouldBelongToTenantAsync(f, "PurchaseInvoice", draft.Id);
        await ShouldHaveTenantRowsAsync<PaymentLedgerEntry>(e => e.VoucherId == draft.Id);
        await ShouldHaveTenantRowsAsync<StockLedgerEntry>(e => e.VoucherId == draft.Id);
    });

    [Fact]
    public Task Payment_And_Its_Cancellation() => AsTenantAsync(async f =>
    {
        var invoice = await PostSalesInvoiceAsync(f);
        // Pays the invoice and leaves 40 unallocated, so both kinds of payment ledger row are written.
        var payment = await PostReceiptAsync(f, 140m, d => d.References =
        [
            new() { ReferenceType = "SalesInvoice", ReferenceId = invoice.Id, AllocatedAmount = 100m },
        ]);

        await ShouldBelongToTenantAsync(f, "PaymentEntry", payment.Id);
        await ShouldHaveTenantRowsAsync<PaymentLedgerEntry>(e => e.VoucherId == payment.Id, count: 2);

        await RequestAsync(() => GetRequiredService<IPaymentEntryAppService>().CancelAsync(payment.Id));

        await ShouldBelongToTenantAsync(f, "PaymentEntry", payment.Id);
        await ShouldHaveTenantRowsAsync<PaymentLedgerEntry>(e => e.VoucherId == payment.Id && e.IsReversal);
    });

    [Fact]
    public Task Reconciling_A_Foreign_Currency_Advance() => AsTenantAsync(async f =>
    {
        var invoice = await PostSalesInvoiceAsync(f, d => d.CurrencyCode = "USD");
        var payment = await PostReceiptAsync(f, 100m, d =>
        {
            d.PaymentCurrency = "USD";
            d.ExchangeRate = 4.5m;
            d.SourceExchangeRate = 4.5m;
            d.TargetExchangeRate = 4.5m;
        });

        await RequestAsync(() => GetRequiredService<IPaymentReconciliationAppService>().ReconcileAsync(new ReconcilePaymentDto
        {
            CompanyId = f.Company.Id,
            PartyType = "Customer",
            PartyId = f.Customer.Id,
            AccountId = f.Company.DefaultReceivableAccountId,
            Allocations =
            [
                new()
                {
                    PaymentVoucherType = "PaymentEntry",
                    PaymentVoucherId = payment.Id,
                    InvoiceVoucherType = "SalesInvoice",
                    InvoiceVoucherId = invoice.Id,
                    AllocatedAmount = 100m,
                },
            ],
        }));

        var journals = await ShouldBelongToTenantAsync(f, "PaymentEntry", payment.Id);
        journals.ShouldContain(j => j.VoucherType == JournalEntryVoucherType.ExchangeGainOrLoss);
        await ShouldHaveTenantRowsAsync<PaymentLedgerEntry>(e =>
            e.VoucherId == payment.Id && e.AgainstVoucherId == invoice.Id);
    });

    [Fact]
    public Task Stock_Entry() => AsTenantAsync(async f =>
    {
        var entry = await ReceiveStockAsync(f);

        await ShouldBelongToTenantAsync(f, "StockEntry", entry.Id);
        await ShouldHaveTenantRowsAsync<StockLedgerEntry>(e => e.VoucherId == entry.Id);
        await ShouldHaveTenantRowsAsync<Bin>(b => b.ItemId == f.Item.Id);
    });

    [Fact]
    public Task Expense_Claim_Reimbursement() => AsTenantAsync(async f =>
    {
        var employee = await GetRequiredService<IRepository<Employee, Guid>>().InsertAsync(
            new Employee(Guid.NewGuid(), f.Company.Id, "EMP-1", "Aisyah", tenantId: _tenantId), autoSave: true);
        var service = GetRequiredService<IExpenseClaimAppService>();
        var claim = await RequestAsync(() => service.CreateAsync(new CreateExpenseClaimDto
        {
            CompanyId = f.Company.Id,
            EmployeeId = employee.Id,
            PostingDate = DateTime.UtcNow.Date,
            ExpenseType = "Travel",
            Expenses =
            [
                new()
                {
                    ExpenseDate = DateTime.UtcNow.Date,
                    Description = "Flight ticket",
                    Amount = 1000m,
                    ExpenseAccountId = f.Company.DefaultExpenseAccountId,
                },
            ],
        }));
        await RequestAsync(() => service.ApproveAsync(claim.Id));
        await RequestAsync(() => service.SubmitAsync(claim.Id));
        var paymentId = await RequestAsync(() => service.ReimburseAsync(claim.Id, Guid.Empty));

        await ShouldHaveTenantRowsAsync<PaymentEntry>(p => p.Id == paymentId);
        await ShouldBelongToTenantAsync(f, "PaymentEntry", paymentId);

        // The nightly job resets the claim to unpaid when it cannot see the payment.
        await RequestAsync(() => GetRequiredService<ExpenseClaimPaymentStatusJob>().ExecuteAsync(
            new ExpenseClaimPaymentStatusJobArgs { CompanyId = f.Company.Id, TenantId = _tenantId }));
        (await GetRequiredService<IRepository<ExpenseClaim, Guid>>().GetAsync(claim.Id))
            .TotalAmountReimbursed.ShouldBe(1000m);
    });

    [Fact]
    public Task Manual_Journal() => AsTenantAsync(async f =>
    {
        var service = GetRequiredService<IJournalEntryAppService>();
        var draft = await RequestAsync(() => service.CreateAsync(new CreateJournalEntryDto
        {
            CompanyId = f.Company.Id,
            FiscalYearId = f.FiscalYear.Id,
            PostingDate = DateTime.Today,
            Lines =
            [
                new() { AccountId = f.Company.DefaultExpenseAccountId!.Value, Amount = 25m, IsDebit = true, CostCenterId = f.Company.DefaultCostCenterId },
                new() { AccountId = f.Company.DefaultBankAccountId!.Value, Amount = 25m, IsDebit = false },
            ],
        }));
        await RequestAsync(() => service.PostAsync(draft.Id));

        (await RequestAsync(() => service.GetAsync(draft.Id))).Lines.Count.ShouldBe(2);
        await ShouldHaveTenantRowsAsync<JournalEntry>(j => j.Id == draft.Id);
        await ShouldHaveTenantRowsAsync<JournalEntryLine>(l => l.JournalEntryId == draft.Id, count: 2);
        using (GetRequiredService<ICurrentTenant>().Change(null))
            (await GetRequiredService<IRepository<JournalEntry, Guid>>().GetListAsync(j => j.Id == draft.Id)).ShouldBeEmpty("the host can read it");
    });

    /// <summary>Runs one service call in its own unit of work, as an HTTP request does.</summary>
    private Task<TResult> RequestAsync<TResult>(Func<Task<TResult>> call) => WithUnitOfWorkAsync(call);

    private Task RequestAsync(Func<Task> call) => WithUnitOfWorkAsync(call);

    private async Task AsTenantAsync(Func<Fixture, Task> test)
    {
        var before = await CountRowsWithoutTenantAsync();

        using (GetRequiredService<ICurrentTenant>().Change(_tenantId))
        {
            var company = await RequestAsync(() => GetRequiredService<ICompanyAppService>().CreateAsync(
                new CreateUpdateCompanyDto { Name = "Tenant Co", CurrencyCode = "MYR" }));
            await test(await RequestAsync(() => LoadFixtureAsync(company.Id)));
        }

        var added = (await CountRowsWithoutTenantAsync())
            .Where(x => x.Value > before.GetValueOrDefault(x.Key))
            .Select(x => $"{x.Key}: {x.Value - before.GetValueOrDefault(x.Key)}")
            .ToList();
        added.ShouldBeEmpty("rows were saved without a tenant");
    }

    private async Task<List<JournalEntry>> ShouldBelongToTenantAsync(Fixture f, string voucherType, Guid voucherId)
    {
        var listed = await RequestAsync(() => GetRequiredService<IJournalEntryAppService>().GetListAsync(
            new CompanyFilteredPagedRequestDto { CompanyId = f.Company.Id, MaxResultCount = 100 }));
        var visible = listed.Items.Where(j => j.ReferenceType == voucherType && j.ReferenceId == voucherId).ToList();
        visible.ShouldNotBeEmpty($"the tenant cannot read the {voucherType} journal");
        visible.ShouldAllBe(j => j.Lines.Count >= 2 && j.TotalDebit == j.TotalCredit);

        var repository = GetRequiredService<IRepository<JournalEntry, Guid>>();
        using (GetRequiredService<ICurrentTenant>().Change(null))
            (await repository.GetListAsync(j => j.ReferenceId == voucherId)).ShouldBeEmpty("the host can read it");

        var journals = await repository.GetListAsync(j => j.ReferenceId == voucherId, includeDetails: true);
        journals.ShouldAllBe(j => j.TenantId == _tenantId && j.Lines.All(l => l.TenantId == _tenantId));
        return journals;
    }

    private async Task ShouldHaveTenantRowsAsync<TEntity>(
        System.Linq.Expressions.Expression<Func<TEntity, bool>> predicate, int? count = null)
        where TEntity : class, Volo.Abp.Domain.Entities.IEntity<Guid>, IMultiTenant
    {
        var rows = await GetRequiredService<IRepository<TEntity, Guid>>().GetListAsync(predicate);
        rows.ShouldNotBeEmpty($"the tenant cannot read its {typeof(TEntity).Name} rows");
        rows.ShouldAllBe(r => r.TenantId == _tenantId);
        if (count.HasValue) rows.Count.ShouldBe(count.Value);
    }

    private async Task<StockEntryDto> ReceiveStockAsync(Fixture f)
    {
        var service = GetRequiredService<IStockEntryAppService>();
        var draft = await RequestAsync(() => service.CreateAsync(new CreateStockEntryDto
        {
            CompanyId = f.Company.Id,
            EntryType = StockEntryType.MaterialReceipt,
            PostingDate = DateTime.Today,
            Items = [new() { ItemId = f.Item.Id, Quantity = 10m, TargetWarehouseId = f.Warehouse.Id, ValuationRate = 12m }],
        }));
        await RequestAsync(() => service.SubmitAsync(draft.Id));
        return await RequestAsync(() => service.PostAsync(draft.Id));
    }

    private async Task<SalesInvoiceDto> PostSalesInvoiceAsync(Fixture f, Action<CreateSalesInvoiceDto>? configure = null)
    {
        var dto = new CreateSalesInvoiceDto
        {
            CompanyId = f.Company.Id,
            CustomerId = f.Customer.Id,
            IssueDate = DateTime.Today,
            Items = [new() { ItemId = f.Item.Id, Description = "Row", Quantity = 1m, UnitPrice = 100m }],
        };
        configure?.Invoke(dto);

        var service = GetRequiredService<ISalesInvoiceAppService>();
        var draft = await RequestAsync(() => service.CreateAsync(dto));
        await RequestAsync(() => service.SubmitAsync(draft.Id));
        return await RequestAsync(() => service.PostAsync(draft.Id));
    }

    private async Task<PaymentEntryDto> PostReceiptAsync(Fixture f, decimal amount, Action<CreatePaymentEntryDto> configure)
    {
        var dto = new CreatePaymentEntryDto
        {
            CompanyId = f.Company.Id,
            PaymentType = PaymentType.Receive,
            PostingDate = DateTime.Today,
            PaidAmount = amount,
            PaidFromAccountId = f.Company.DefaultReceivableAccountId!.Value,
            PaidToAccountId = f.Company.DefaultBankAccountId!.Value,
            PartyType = "Customer",
            PartyId = f.Customer.Id,
            ReferenceNumber = "TT-1",
            ReferenceDate = DateTime.Today,
        };
        configure(dto);

        var service = GetRequiredService<IPaymentEntryAppService>();
        var draft = await RequestAsync(() => service.CreateAsync(dto));
        await RequestAsync(() => service.SubmitAsync(draft.Id));
        return await RequestAsync(() => service.PostAsync(draft.Id));
    }

    private async Task<Fixture> LoadFixtureAsync(Guid companyId)
    {
        var company = await GetRequiredService<IRepository<Company, Guid>>().GetAsync(companyId);

        return new Fixture(
            company,
            await GetRequiredService<IRepository<FiscalYear, Guid>>().FirstAsync(y => y.CompanyId == company.Id),
            await GetRequiredService<IRepository<Warehouse, Guid>>().FirstAsync(w => w.CompanyId == company.Id && w.Name == "Stores"),
            await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Customer", tenantId: _tenantId), autoSave: true),
            await GetRequiredService<IRepository<Supplier, Guid>>().InsertAsync(
                new Supplier(Guid.NewGuid(), company.Id, "Supplier", tenantId: _tenantId), autoSave: true),
            await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "TEN-1", "Item", ItemType.Goods, tenantId: _tenantId), autoSave: true));
    }

    private sealed record Fixture(
        Company Company, FiscalYear FiscalYear, Warehouse Warehouse, Customer Customer, Supplier Supplier, Item Item);
}
