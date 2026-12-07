using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Authorization;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP;

public class UpstreamBatch118ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns((Guid?)null);

        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentTenant);
        return lazy;
    }

    private static void RegisterMapper<TSrc, TDst>(IAbpLazyServiceProvider lazy, TDst result)
    {
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<TSrc, TDst>(Arg.Any<TSrc>()).Returns(result);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
    }

    [Fact]
    public async Task Item_Update_LocksHasBatchNoAndEnablingHasSerialNoAfterStockTransactions_Commit8ad6e49938()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();

        var existing = new Item(itemId, companyId, "ITEM-118", "Resistor", ItemType.Goods)
        {
            Uom = "Unit",
            MaintainStock = true,
            IsActive = true,
            HasBatchNo = false,
            HasSerialNo = false,
        };

        var activeSle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, whId,
            new DateTime(2026, 12, 1), 10m, 5m, 10m, 50m);

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetAsync(itemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(existing);

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { activeSle }.AsQueryable()));

        var lazy = BuildLazy();
        lazy.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>().Returns(sleRepo);

        var svc = new ItemAppService(itemRepo) { LazyServiceProvider = lazy };

        // Case 1: Enabling HasBatchNo after active SLE -> rejected
        var batchEx = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(itemId, new CreateUpdateItemDto
        {
            CompanyId = companyId,
            ItemCode = "ITEM-118",
            ItemName = "Resistor",
            Uom = "Unit",
            MaintainStock = true,
            IsActive = true,
            HasBatchNo = true,
            HasSerialNo = false,
        }));
        batchEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        batchEx.Data["detail"]!.ToString()!.ShouldContain("Has Batch No");

        // Case 2: Enabling HasSerialNo after active SLE -> rejected
        var serialEx = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(itemId, new CreateUpdateItemDto
        {
            CompanyId = companyId,
            ItemCode = "ITEM-118",
            ItemName = "Resistor",
            Uom = "Unit",
            MaintainStock = true,
            IsActive = true,
            HasBatchNo = false,
            HasSerialNo = true,
        }));
        serialEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        serialEx.Data["detail"]!.ToString()!.ShouldContain("Has Serial No");

        // Case 3: Disabling HasBatchNo after active SLE -> rejected
        existing.HasBatchNo = true;
        var disableBatchEx = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(itemId, new CreateUpdateItemDto
        {
            CompanyId = companyId,
            ItemCode = "ITEM-118",
            ItemName = "Resistor",
            Uom = "Unit",
            MaintainStock = true,
            IsActive = true,
            HasBatchNo = false,
            HasSerialNo = false,
        }));
        disableBatchEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        disableBatchEx.Data["detail"]!.ToString()!.ShouldContain("Has Batch No");
    }

    [Fact]
    public async Task PaymentOrder_MakePaymentRecords_RequiresExchangeRateForForeignBankAccount_CommitE0001ab745()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var payableAcctId = Guid.NewGuid();
        var bankGlAcctId = Guid.NewGuid();
        var bankAcctId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 5);

        var company = new Company(companyId, "MYR Co") { CurrencyCode = "MYR" };
        var supplier = new Supplier(supplierId, companyId, "Global Supplier")
        {
            DefaultPayableAccountId = payableAcctId,
        };
        var bankAccount = new BankAccount(bankAcctId, companyId, "USD Bank", bankGlAcctId, "Maybank USD")
        {
            CurrencyCode = "USD",
        };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        var order = new PaymentOrder(orderId, companyId, PaymentOrderType.PaymentRequest, postingDate, bankAcctId)
        {
            OrderNumber = "PMO-118",
        };
        order.AddReference("PaymentRequest", Guid.NewGuid(), 1000m, supplierId, "Bank Transfer", bankAcctId, "REF-118");
        order.Submit();

        var orderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        orderRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { order }.AsQueryable()));

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);

        var bankRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        bankRepo.GetAsync(bankAcctId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bankAccount);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fy }.AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<JournalEntry>()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var fxList = new List<CurrencyExchange>();
        var fxRepo = Substitute.For<IRepository<CurrencyExchange, Guid>>();
        fxRepo.GetQueryableAsync().Returns(_ => Task.FromResult(fxList.AsQueryable()));
        var fxProvider = Substitute.For<ICurrencyExchangeProvider>();
        fxProvider.FetchRateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>())
            .Returns(Task.FromResult<decimal?>(null));
        var fxService = new CurrencyExchangeService(fxRepo, fxProvider, Substitute.For<ILogger<CurrencyExchangeService>>());

        var lazy = BuildLazy();
        lazy.LazyGetService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetService<CurrencyExchangeService>().Returns(fxService);

        var svc = new PaymentOrderAppService(
            orderRepo,
            supplierRepo,
            bankRepo,
            fyRepo,
            jeRepo,
            Substitute.For<IRepository<PaymentRequest, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        { LazyServiceProvider = lazy };

        // Case 1: USD bank account in MYR company with NO exchange rate -> throws ExchangeRateMissing
        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.MakePaymentRecordsAsync(orderId, new MakePaymentRecordsDto { SupplierId = supplierId }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ExchangeRateMissing);

        // Case 2: Add USD -> MYR exchange rate -> succeeds and creates Journal Entry
        fxList.Add(new CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 4.45m, new DateTime(2026, 12, 1)));
        var jeId = await svc.MakePaymentRecordsAsync(orderId, new MakePaymentRecordsDto { SupplierId = supplierId });
        jeId.ShouldNotBe(Guid.Empty);
    }
}
