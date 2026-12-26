using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Purchasing;

public abstract class PurchaseReceiptReturnDebitNoteTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private async Task<(Company Company, Supplier Supplier, Item Item, Warehouse Warehouse, Account PayableAccount, CostCenter CostCenter)>
        SeedFixtureAsync(string suffix)
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var costCenterRepo = GetRequiredService<IRepository<CostCenter, Guid>>();
        var fiscalYearRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var ruleRepo = GetRequiredService<IRepository<AccountingRule, Guid>>();
        var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();

        var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), $"PR Return DN Co {suffix}"), autoSave: true);
        var stockAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"11{suffix}", "Stock", AccountType.Asset), autoSave: true);
        var payableAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"21{suffix}", "Payable", AccountType.Liability), autoSave: true);
        var srbnbAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"22{suffix}", "SRBNB", AccountType.Liability), autoSave: true);
        var expenseAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"51{suffix}", "Expense", AccountType.Expense), autoSave: true);
        var taxAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"13{suffix}", "Input Tax", AccountType.Asset), autoSave: true);
        var adjustmentAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"31{suffix}", "Adjustment", AccountType.Equity), autoSave: true);
        var costCenter = await costCenterRepo.InsertAsync(new CostCenter(Guid.NewGuid(), company.Id, $"CC {suffix}"), autoSave: true);

        company.DefaultInventoryAccountId = stockAccount.Id;
        company.DefaultPayableAccountId = payableAccount.Id;
        company.DefaultExpenseAccountId = expenseAccount.Id;
        company.DefaultTaxPayableAccountId = taxAccount.Id;
        company.DefaultStockAdjustmentAccountId = adjustmentAccount.Id;
        company.DefaultCostCenterId = costCenter.Id;
        await companyRepo.UpdateAsync(company, autoSave: true);

        await fiscalYearRepo.InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{suffix}", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)),
            autoSave: true);

        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, $"PR DR Stock {suffix}", "PurchaseReceipt", true, AccountSource.FixedAccount, AmountSource.NetTotal) { SortOrder = 1, FixedAccountId = stockAccount.Id },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, $"PR CR SRBNB {suffix}", "PurchaseReceipt", false, AccountSource.FixedAccount, AmountSource.NetTotal) { SortOrder = 2, FixedAccountId = srbnbAccount.Id },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, $"PI DR SRBNB {suffix}", "PurchaseInvoice", true, AccountSource.FixedAccount, AmountSource.NetTotal) { SortOrder = 1, FixedAccountId = srbnbAccount.Id },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, $"PI DR Tax {suffix}", "PurchaseInvoice", true, AccountSource.FixedAccount, AmountSource.TaxAmount) { SortOrder = 2, FixedAccountId = taxAccount.Id },
            autoSave: true);
        await ruleRepo.InsertAsync(
            new AccountingRule(Guid.NewGuid(), company.Id, $"PI CR AP {suffix}", "PurchaseInvoice", false, AccountSource.FixedAccount, AmountSource.GrandTotal) { SortOrder = 3, FixedAccountId = payableAccount.Id },
            autoSave: true);

        await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"PR Series {suffix}", "PurchaseReceipt", $"PR{suffix}-"), autoSave: true);
        await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"PI Series {suffix}", "PurchaseInvoice", $"PI{suffix}-"), autoSave: true);
        await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"JE Series {suffix}", "JournalEntry", $"JE{suffix}-"), autoSave: true);

        var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, $"Supp {suffix}"), autoSave: true);
        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, $"ITEM-{suffix}", $"Item {suffix}", ItemType.Goods) { MaintainStock = true }, autoSave: true);
        var warehouse = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"WH {suffix}"), autoSave: true);

        return (company, supplier, item, warehouse, payableAccount, costCenter);
    }

    [Fact]
    public async Task ReturnPurchaseReceipt_ConvertsToReturnPurchaseInvoice_WithNegativeTaxLinksAndBillingSync()
    {
        var (company, supplier, item, warehouse, payableAccount, costCenter) = await SeedFixtureAsync("PRDN1");
        var prRepo = GetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
        var prAppService = GetRequiredService<IPurchaseReceiptAppService>();
        var piAppService = GetRequiredService<IPurchaseInvoiceAppService>();
        var conversionAppService = GetRequiredService<IPurchaseConversionAppService>();

        // 1. Original PR: 4 units @ 100 + tax 24 = 424 in USD
        var origPr = new PurchaseReceipt(Guid.NewGuid(), company.Id, supplier.Id, warehouse.Id, "PR-ORIG-001", DateTime.Today.AddDays(-1))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        origPr.AddItem(item.Id, "Component", 4m, 100m, 24m);
        await prRepo.InsertAsync(origPr, autoSave: true);
        await prAppService.SubmitAsync(origPr.Id);

        // 2. Convert original PR to PI, enrich metadata, submit & post
        var origPiDto = await conversionAppService.ConvertPurchaseReceiptToInvoiceAsync(origPr.Id);
        await WithUnitOfWorkAsync(async () =>
        {
            var origPi = await piRepo.GetAsync(origPiDto.Id, includeDetails: true);
            origPi.CostCenterId = costCenter.Id;
            origPi.CreditToAccountId = payableAccount.Id;
            origPi.SupplierTin = "C9876543210";
            origPi.IsSubmitToLhdn = true;
            origPi.Items.Single().ClassificationCode = "022";
            await piRepo.UpdateAsync(origPi, autoSave: true);
        });
        await piAppService.SubmitAsync(origPiDto.Id);
        await piAppService.PostAsync(origPiDto.Id);

        // 3. Create & submit Return PR for 2 units (tax 12)
        var returnPr = new PurchaseReceipt(Guid.NewGuid(), company.Id, supplier.Id, warehouse.Id, "PR-RET-001", DateTime.Today)
        {
            IsReturn = true,
            ReturnAgainstId = origPr.Id,
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        returnPr.AddItem(item.Id, "Component", -2m, 100m, 12m);
        await prRepo.InsertAsync(returnPr, autoSave: true);
        var returnPrItemId = returnPr.Items.Single().Id;
        await prAppService.SubmitAsync(returnPr.Id);

        // 4. Convert Return PR to Return PI (Debit Note / Self-Billed Credit Note)
        var returnPiDto = await conversionAppService.ConvertPurchaseReceiptToInvoiceAsync(returnPr.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var retPi = await piRepo.GetAsync(returnPiDto.Id, includeDetails: true);
            retPi.IsReturn.ShouldBeTrue();
            retPi.ReturnAgainstId.ShouldBe(origPiDto.Id);
            retPi.EInvoiceDocType.ShouldBe(EInvoiceDocumentType.SelfBilledCreditNote);
            retPi.CurrencyCode.ShouldBe("USD");
            retPi.ExchangeRate.ShouldBe(4.5m);
            retPi.CostCenterId.ShouldBe(costCenter.Id);
            retPi.CreditToAccountId.ShouldBe(payableAccount.Id);
            retPi.SupplierTin.ShouldBe("C9876543210");
            retPi.IsSubmitToLhdn.ShouldBeTrue();
            retPi.NetTotal.ShouldBe(-200m);
            retPi.TaxAmount.ShouldBe(-12m);
            retPi.GrandTotal.ShouldBe(-212m);

            var line = retPi.Items.Single();
            line.Quantity.ShouldBe(-2m);
            line.TaxAmount.ShouldBe(-12m);
            line.PurchaseReceiptItemId.ShouldBe(returnPrItemId);
            line.ClassificationCode.ShouldBe("022");
        });

        // Draft return PI already covers return PR => second conversion must be blocked
        var draftDupEx = await Should.ThrowAsync<BusinessException>(() =>
            conversionAppService.ConvertPurchaseReceiptToInvoiceAsync(returnPr.Id));
        draftDupEx.Code.ShouldBe(MyERPDomainErrorCodes.DocumentAlreadyConverted);

        // 5. Submit & Post Return PI => reduces origPi outstanding, marks return PR 100% billed, blocks PR cancel
        await piAppService.SubmitAsync(returnPiDto.Id);
        await piAppService.PostAsync(returnPiDto.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var refreshedOrigPi = await piRepo.GetAsync(origPiDto.Id);
            refreshedOrigPi.AmountPaid.ShouldBe(212m);
            refreshedOrigPi.OutstandingAmount.ShouldBe(212m);

            var refreshedRetPr = await prRepo.GetAsync(returnPr.Id, includeDetails: true);
            refreshedRetPr.Items.Single().BilledQty.ShouldBe(2m);
            refreshedRetPr.PerBilled.ShouldBe(100m);
        });

        var cancelEx = await Should.ThrowAsync<BusinessException>(() => prAppService.CancelAsync(returnPr.Id));
        cancelEx.Code.ShouldBe("MyERP:01010");

        // 6. Cancel Return PI => reverses origPi AmountPaid and return PR BilledQty
        await piAppService.CancelAsync(returnPiDto.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var refreshedOrigPi = await piRepo.GetAsync(origPiDto.Id);
            refreshedOrigPi.AmountPaid.ShouldBe(0m);

            var refreshedRetPr = await prRepo.GetAsync(returnPr.Id, includeDetails: true);
            refreshedRetPr.Items.Single().BilledQty.ShouldBe(0m);
        });
    }
}
