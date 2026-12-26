using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

public abstract class DeliveryNoteReturnCreditNoteTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private async Task<(Company Company, Customer Customer, Item Item, Warehouse Warehouse, Account ReceivableAccount, CostCenter CostCenter)>
        SeedFixtureAsync(string suffix)
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var costCenterRepo = GetRequiredService<IRepository<CostCenter, Guid>>();
        var fiscalYearRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var ruleRepo = GetRequiredService<IRepository<AccountingRule, Guid>>();
        var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var sleRepo = GetRequiredService<IRepository<StockLedgerEntry, Guid>>();

        var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), $"DN Return CN Co {suffix}"), autoSave: true);
        var stockAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"11{suffix}", "Stock", AccountType.Asset), autoSave: true);
        var receivableAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"12{suffix}", "Receivable", AccountType.Asset), autoSave: true);
        var revenueAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"41{suffix}", "Revenue", AccountType.Revenue), autoSave: true);
        var expenseAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"51{suffix}", "COGS", AccountType.Expense), autoSave: true);
        var taxAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"21{suffix}", "Sales Tax", AccountType.Liability), autoSave: true);
        var adjustmentAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"31{suffix}", "Adjustment", AccountType.Equity), autoSave: true);
        var costCenter = await costCenterRepo.InsertAsync(new CostCenter(Guid.NewGuid(), company.Id, $"CC {suffix}"), autoSave: true);

        company.DefaultInventoryAccountId = stockAccount.Id;
        company.DefaultReceivableAccountId = receivableAccount.Id;
        company.DefaultIncomeAccountId = revenueAccount.Id;
        company.DefaultExpenseAccountId = expenseAccount.Id;
        company.DefaultTaxPayableAccountId = taxAccount.Id;
        company.DefaultStockAdjustmentAccountId = adjustmentAccount.Id;
        company.DefaultCostCenterId = costCenter.Id;
        await companyRepo.UpdateAsync(company, autoSave: true);

        await fiscalYearRepo.InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{suffix}", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)),
            autoSave: true);

        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, $"DN DR COGS {suffix}", "DeliveryNote", true, AccountSource.ItemExpense, AmountSource.NetTotal) { SortOrder = 1 },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, $"DN CR Stock {suffix}", "DeliveryNote", false, AccountSource.FixedAccount, AmountSource.NetTotal) { SortOrder = 2, FixedAccountId = stockAccount.Id },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, $"SI DR AR {suffix}", "SalesInvoice", true, AccountSource.FixedAccount, AmountSource.GrandTotal) { SortOrder = 1, FixedAccountId = receivableAccount.Id },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, $"SI CR Rev {suffix}", "SalesInvoice", false, AccountSource.FixedAccount, AmountSource.NetTotal) { SortOrder = 2, FixedAccountId = revenueAccount.Id },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, $"SI CR Tax {suffix}", "SalesInvoice", false, AccountSource.FixedAccount, AmountSource.TaxAmount) { SortOrder = 3, FixedAccountId = taxAccount.Id },
            autoSave: true);

        await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"DN Series {suffix}", "DeliveryNote", $"DN{suffix}-"), autoSave: true);
        await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"SI Series {suffix}", "SalesInvoice", $"SI{suffix}-"), autoSave: true);
        await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"JE Series {suffix}", "JournalEntry", $"JE{suffix}-"), autoSave: true);

        var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, $"Cust {suffix}"), autoSave: true);
        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, $"ITEM-{suffix}", $"Item {suffix}", ItemType.Goods) { MaintainStock = true }, autoSave: true);
        var warehouse = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"WH {suffix}"), autoSave: true);

        await sleRepo.InsertAsync(new StockLedgerEntry(
            Guid.NewGuid(), company.Id, item.Id, warehouse.Id,
            DateTime.Today.AddDays(-2), quantityChange: 50m, valuationRate: 40m,
            balanceQuantity: 50m, balanceValue: 2000m)
        {
            StockQueue = "[[50,40]]",
        }, autoSave: true);

        return (company, customer, item, warehouse, receivableAccount, costCenter);
    }

    [Fact]
    public async Task ReturnDeliveryNote_NoGhostAutoCreditNote_ExplicitConversionLinksOriginalAndUpdatesBilling()
    {
        var (company, customer, item, warehouse, receivableAccount, costCenter) = await SeedFixtureAsync("CN1");
        var dnRepo = GetRequiredService<IRepository<DeliveryNote, Guid>>();
        var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
        var dnAppService = GetRequiredService<IDeliveryNoteAppService>();
        var siAppService = GetRequiredService<ISalesInvoiceAppService>();
        var conversionAppService = GetRequiredService<IDocumentConversionAppService>();

        // 1. Original DN (qty 4 @ 100 + tax 24 = 424 in USD)
        var origDn = new DeliveryNote(Guid.NewGuid(), company.Id, customer.Id, warehouse.Id, "DN-ORIG-001", DateTime.Today.AddDays(-1))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        origDn.AddItem(item.Id, "Widget", 4m, 100m, 24m);
        await dnRepo.InsertAsync(origDn, autoSave: true);
        var origDnItemId = origDn.Items.Single().Id;
        await dnAppService.SubmitAsync(origDn.Id);

        // 2. Convert original DN to Sales Invoice — verifies DeliveryNoteId + ExchangeRate are populated
        var origSiDto = await conversionAppService.ConvertDeliveryNoteToSalesInvoiceAsync(origDn.Id);
        await WithUnitOfWorkAsync(async () =>
        {
            var origSiEntity = await siRepo.GetAsync(origSiDto.Id, includeDetails: true);
            origSiEntity.DeliveryNoteId.ShouldBe(origDn.Id);
            origSiEntity.CurrencyCode.ShouldBe("USD");
            origSiEntity.ExchangeRate.ShouldBe(4.5m);
            origSiEntity.CostCenterId = costCenter.Id;
            origSiEntity.DebitToAccountId = receivableAccount.Id;
            origSiEntity.BuyerTin = "C1234567890";
            origSiEntity.IsSubmitToLhdn = true;
            origSiEntity.Items.Single().ClassificationCode = "022";
            await siRepo.UpdateAsync(origSiEntity, autoSave: true);
        });
        await siAppService.SubmitAsync(origSiDto.Id);
        await siAppService.PostAsync(origSiDto.Id);

        // 3. Submit Return DN for 2 units — must NOT auto-create a ghost Credit Note
        var returnDn = new DeliveryNote(Guid.NewGuid(), company.Id, customer.Id, warehouse.Id, "DN-RET-001", DateTime.Today)
        {
            IsReturn = true,
            ReturnAgainstId = origDn.Id,
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        returnDn.AddItem(item.Id, "Widget", -2m, 100m, 12m);
        returnDn.Items.Single().OriginalDeliveryNoteItemId = origDnItemId;
        await dnRepo.InsertAsync(returnDn, autoSave: true);
        var returnDnItemId = returnDn.Items.Single().Id;

        await dnAppService.SubmitAsync(returnDn.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var ghostCns = await siRepo.GetListAsync(i => i.DeliveryNoteId == returnDn.Id && i.IsReturn);
            ghostCns.ShouldBeEmpty();
        });

        // 4. Explicitly convert Return DN to Credit Note via DocumentConversionAppService
        var cnDto = await conversionAppService.ConvertDeliveryNoteToSalesInvoiceAsync(returnDn.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var cn = await siRepo.GetAsync(cnDto.Id, includeDetails: true);
            cn.IsReturn.ShouldBeTrue();
            cn.DeliveryNoteId.ShouldBe(returnDn.Id);
            cn.ReturnAgainstId.ShouldBe(origSiDto.Id);
            cn.NetTotal.ShouldBe(-200m);
            cn.TaxAmount.ShouldBe(-12m);
            cn.GrandTotal.ShouldBe(-212m);
            cn.CurrencyCode.ShouldBe("USD");
            cn.ExchangeRate.ShouldBe(4.5m);
            cn.CostCenterId.ShouldBe(costCenter.Id);
            cn.DebitToAccountId.ShouldBe(receivableAccount.Id);
            cn.BuyerTin.ShouldBe("C1234567890");
            cn.IsSubmitToLhdn.ShouldBeTrue();
            cn.EInvoiceDocType.ShouldBe(EInvoiceDocumentType.CreditNote);

            var cnLine = cn.Items.Single();
            cnLine.Quantity.ShouldBe(-2m);
            cnLine.TaxAmount.ShouldBe(-12m);
            cnLine.DeliveryNoteItemId.ShouldBe(returnDnItemId);
            cnLine.ClassificationCode.ShouldBe("022");
        });

        // 5. Submit & Post Credit Note => reduces original SI outstanding, marks return DN billed, blocks double-conversion & DN cancel
        await siAppService.SubmitAsync(cnDto.Id);
        await siAppService.PostAsync(cnDto.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var refreshedOrigSi = await siRepo.GetAsync(origSiDto.Id);
            refreshedOrigSi.AmountPaid.ShouldBe(212m);
            refreshedOrigSi.OutstandingAmount.ShouldBe(212m);

            var refreshedReturnDn = await dnRepo.GetAsync(returnDn.Id, includeDetails: true);
            refreshedReturnDn.Items.Single().BilledQty.ShouldBe(2m);
            refreshedReturnDn.PerBilled.ShouldBe(100m);
        });

        var dupEx = await Should.ThrowAsync<BusinessException>(() =>
            conversionAppService.ConvertDeliveryNoteToSalesInvoiceAsync(returnDn.Id));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DocumentAlreadyConverted);

        var cancelEx = await Should.ThrowAsync<BusinessException>(() => dnAppService.CancelAsync(returnDn.Id));
        cancelEx.Code.ShouldBe("MyERP:01010");

        // 6. Cancel Credit Note => cleanly reverses original SI AmountPaid & return DN BilledQty
        await siAppService.CancelAsync(cnDto.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var refreshedOrigSi = await siRepo.GetAsync(origSiDto.Id);
            refreshedOrigSi.AmountPaid.ShouldBe(0m);

            var refreshedReturnDn = await dnRepo.GetAsync(returnDn.Id, includeDetails: true);
            refreshedReturnDn.Items.Single().BilledQty.ShouldBe(0m);
        });
    }
}
