using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Purchasing;

/// <summary>
/// Goods billed before they arrive: receipts made from the invoice, and the Billed Items To Be Received
/// report. The report cases mirror ERPNext test_billed_items_to_be_received.py.
/// </summary>
public abstract class PurchaseReceiptFromInvoiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime Today = DateTime.UtcNow.Date;

    private sealed record Fixture(
        Company Company, Supplier Supplier, Item Item, Warehouse Warehouse, Account Stock, Account Srbnb, Account Payable);

    private IPurchaseConversionAppService Conversion => GetRequiredService<IPurchaseConversionAppService>();
    private IPurchaseReceiptAppService Receipts => GetRequiredService<IPurchaseReceiptAppService>();
    private IPurchaseInvoiceAppService Invoices => GetRequiredService<IPurchaseInvoiceAppService>();

    private Task<Fixture> SeedAsync(string key, decimal allowance = 0m) => WithUnitOfWorkAsync(async () =>
    {
        var accounts = GetRequiredService<IRepository<Account, Guid>>();
        var companies = GetRequiredService<IRepository<Company, Guid>>();
        var rules = GetRequiredService<IRepository<AccountingRule, Guid>>();
        var series = GetRequiredService<IRepository<DocumentSeries, Guid>>();

        var company = await companies.InsertAsync(new Company(Guid.NewGuid(), $"Invoice First {key}"), autoSave: true);
        Task<Account> AddAccount(string code, string name, AccountType type) =>
            accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, code + key, name, type), autoSave: true);
        var stock = await AddAccount("11", "Stock", AccountType.Asset);
        var payable = await AddAccount("21", "Payable", AccountType.Liability);
        var srbnb = await AddAccount("22", "Stock Received But Not Billed", AccountType.Liability);
        var expense = await AddAccount("51", "Expense", AccountType.Expense);
        var adjustment = await AddAccount("52", "Stock Adjustment", AccountType.Expense);
        var costCenter = await GetRequiredService<IRepository<CostCenter, Guid>>()
            .InsertAsync(new CostCenter(Guid.NewGuid(), company.Id, $"CC {key}"), autoSave: true);

        company.DefaultInventoryAccountId = stock.Id;
        company.DefaultPayableAccountId = payable.Id;
        company.DefaultExpenseAccountId = expense.Id;
        company.DefaultStockAdjustmentAccountId = adjustment.Id;
        company.DefaultCostCenterId = costCenter.Id;
        company.OverDeliveryReceiptAllowance = allowance;
        await companies.UpdateAsync(company, autoSave: true);

        await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, $"FY {key}", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)), autoSave: true);

        async Task AddRule(string document, bool debit, AmountSource amount, Account account, int order) =>
            await rules.InsertAsync(new AccountingRule(
                    Guid.NewGuid(), company.Id, $"{document} {order} {key}", document, debit, AccountSource.FixedAccount, amount)
                { SortOrder = order, FixedAccountId = account.Id }, autoSave: true);
        await AddRule("PurchaseReceipt", true, AmountSource.NetTotal, stock, 1);
        await AddRule("PurchaseReceipt", false, AmountSource.NetTotal, srbnb, 2);
        await AddRule("PurchaseInvoice", true, AmountSource.NetTotal, srbnb, 1);
        await AddRule("PurchaseInvoice", false, AmountSource.GrandTotal, payable, 2);

        foreach (var (document, prefix) in new[] { ("PurchaseReceipt", "PR"), ("PurchaseInvoice", "PI"), ("JournalEntry", "JE") })
            await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"{document} {key}", document, $"{prefix}{key}-"), autoSave: true);

        var supplier = await GetRequiredService<IRepository<Supplier, Guid>>()
            .InsertAsync(new Supplier(Guid.NewGuid(), company.Id, $"Supplier {key}"), autoSave: true);
        var warehouse = await GetRequiredService<IRepository<Warehouse, Guid>>()
            .InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"WH {key}"), autoSave: true);
        var item = await AddItemAsync(company.Id, $"ITEM-{key}", ItemType.Goods);
        return new Fixture(company, supplier, item, warehouse, stock, srbnb, payable);
    });

    private async Task<Item> AddItemAsync(Guid companyId, string code, ItemType type) =>
        await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
            new Item(Guid.NewGuid(), companyId, code, code, type) { MaintainStock = type == ItemType.Goods }, autoSave: true);

    private async Task<PurchaseInvoiceDto> BillAsync(
        Fixture f, decimal qty, DateTime? date = null, Item? item = null, Action<CreatePurchaseInvoiceDto>? change = null)
    {
        var input = new CreatePurchaseInvoiceDto
        {
            CompanyId = f.Company.Id,
            SupplierId = f.Supplier.Id,
            IssueDate = date ?? Today,
            WarehouseId = f.Warehouse.Id,
            Items = { InvoiceRow(item ?? f.Item, qty) },
        };
        change?.Invoke(input);
        return await PostAsync((await Invoices.CreateAsync(input)).Id);
    }

    private static CreatePurchaseInvoiceItemDto InvoiceRow(Item item, decimal qty) => new()
    {
        ItemId = item.Id, Description = item.ItemName, Quantity = qty, UnitPrice = 10m, Uom = "Unit",
    };

    private async Task<PurchaseInvoiceDto> PostAsync(Guid invoiceId)
    {
        await Invoices.SubmitAsync(invoiceId);
        return await Invoices.PostAsync(invoiceId);
    }

    /// <summary>Makes a receipt from the invoice and sets its quantities, as a user would before submitting.</summary>
    private async Task<PurchaseReceiptDto> DraftReceiptAsync(Guid invoiceId, decimal? qty = null, decimal rejected = 0m, DateTime? date = null)
    {
        var draft = await Conversion.ConvertPurchaseInvoiceToReceiptAsync(invoiceId);
        return await SaveReceiptAsync(draft, qty, rejected, date);
    }

    private async Task<PurchaseReceiptDto> SaveReceiptAsync(
        PurchaseReceiptDto draft, decimal? qty = null, decimal rejected = 0m, DateTime? date = null, Guid? rejectedWarehouseId = null)
    {
        return await Receipts.UpdateAsync(draft.Id, new CreatePurchaseReceiptDto
        {
            CompanyId = draft.CompanyId,
            SupplierId = draft.SupplierId,
            WarehouseId = draft.WarehouseId,
            PostingDate = date ?? draft.PostingDate,
            CurrencyCode = draft.CurrencyCode,
            ExchangeRate = draft.ExchangeRate,
            IsReturn = draft.IsReturn,
            ReturnAgainstId = draft.ReturnAgainstId,
            Items = draft.Items.Select(i => new CreatePurchaseReceiptItemDto
            {
                ItemId = i.ItemId,
                Description = i.Description,
                Quantity = qty ?? i.Quantity,
                RejectedQty = rejected,
                RejectedWarehouseId = rejected != 0m ? rejectedWarehouseId ?? draft.WarehouseId : null,
                ReceivedQty = (qty ?? i.Quantity) + rejected,
                UnitPrice = i.UnitPrice,
                Uom = i.Uom,
                ConversionFactor = i.ConversionFactor,
                PurchaseInvoiceItemId = i.PurchaseInvoiceItemId,
                PurchaseReceiptItemId = i.PurchaseReceiptItemId,
            }).ToList(),
        });
    }

    private async Task<PurchaseReceiptDto> ReceiveAsync(Guid invoiceId, decimal? qty = null, DateTime? date = null)
        => await Receipts.SubmitAsync((await DraftReceiptAsync(invoiceId, qty, date: date)).Id);

    private async Task<PurchaseReceiptDto> SendBackAsync(Guid receiptId, decimal qty)
    {
        var draft = await Conversion.MakePurchaseReceiptReturnAsync(receiptId);
        return await Receipts.SubmitAsync((await SaveReceiptAsync(draft, -qty)).Id);
    }

    private async Task<PurchaseInvoiceDto> DebitNoteAsync(Fixture f, PurchaseInvoiceDto invoice, decimal qty, bool updateStock = false)
        => await BillAsync(f, -qty, change: input =>
        {
            input.IsReturn = true;
            input.ReturnAgainstId = invoice.Id;
            input.UpdateStock = updateStock;
            input.Items[0].PurchaseInvoiceItemId = invoice.Items[0].Id;
        });

    /// <summary>A receipt that did not come from an invoice.</summary>
    private async Task<PurchaseReceiptDto> ReceiveFirstAsync(Fixture f, decimal qty)
    {
        var draft = await Receipts.CreateAsync(new CreatePurchaseReceiptDto
        {
            CompanyId = f.Company.Id, SupplierId = f.Supplier.Id, WarehouseId = f.Warehouse.Id, PostingDate = Today,
            Items =
            {
                new CreatePurchaseReceiptItemDto
                {
                    ItemId = f.Item.Id, Description = f.Item.ItemName, Quantity = qty, ReceivedQty = qty, UnitPrice = 10m, Uom = "Unit",
                },
            },
        });
        return await Receipts.SubmitAsync(draft.Id);
    }

    private async Task<PurchaseInvoiceDto> BillReceiptAsync(Fixture f, PurchaseReceiptDto receipt, decimal qty)
        => await BillAsync(f, qty, change: input => input.Items[0].PurchaseReceiptItemId = receipt.Items[0].Id);

    /// <summary>What the report lists: (invoiced, received, returned) per row.</summary>
    private async Task<List<(decimal Invoiced, decimal Received, decimal Returned)>> ReportAsync(
        Fixture f, DateTime? date = null, Guid? invoiceId = null)
    {
        var report = await WithUnitOfWorkAsync(() => GetRequiredService<IBilledItemsToBeReceivedAppService>().GetReportAsync(
            new GetBilledItemsToBeReceivedInput { CompanyId = f.Company.Id, PostingDate = date ?? Today, PurchaseInvoiceId = invoiceId }));
        report.Rows.ShouldAllBe(r => r.PendingQty == r.InvoicedQty - r.ReceivedQty - r.ReturnedQty);
        return report.Rows.Select(r => (r.InvoicedQty, r.ReceivedQty, r.ReturnedQty)).ToList();
    }

    private async Task<decimal> StoredReceivedQtyAsync(Guid invoiceId)
        => (await Invoices.GetAsync(invoiceId)).Items.Sum(i => i.ReceivedQty);

    private Task<decimal> BalanceAsync(Account account) => WithUnitOfWorkAsync(async () =>
    {
        var journals = await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines);
        var lines = journals.Where(j => j.CompanyId == account.CompanyId && j.Status == DocumentStatus.Posted)
            .SelectMany(j => j.Lines).ToList();
        lines.Sum(l => l.IsDebit ? l.Amount : -l.Amount).ShouldBe(0m, "debits equal credits");
        return lines.Where(l => l.AccountId == account.Id).Sum(l => l.IsDebit ? l.Amount : -l.Amount);
    });

    [Fact]
    public async Task Receiving_In_Parts_Fills_The_Invoice_And_Clears_The_Clearing_Account()
    {
        var f = await SeedAsync("PART");
        var invoice = await BillAsync(f, 10m);
        invoice.PerReceived.ShouldBe(0m);
        (await ReportAsync(f)).ShouldBe(new[] { (10m, 0m, 0m) });
        (await BalanceAsync(f.Srbnb)).ShouldBe(100m);

        var first = await ReceiveAsync(invoice.Id, 4m);

        first.Items.Single().PurchaseInvoiceItemId.ShouldBe(invoice.Items.Single().Id);
        var reloaded = await Invoices.GetAsync(invoice.Id);
        reloaded.Items.Single().ReceivedQty.ShouldBe(4m);
        reloaded.PerReceived.ShouldBe(40m);
        (await ReportAsync(f)).ShouldBe(new[] { (10m, 4m, 0m) });
        (await BalanceAsync(f.Srbnb)).ShouldBe(60m);

        // The rest is offered, less what already sits on a draft
        var draft = await Conversion.ConvertPurchaseInvoiceToReceiptAsync(invoice.Id);
        draft.Items.Single().Quantity.ShouldBe(6m);
        (await Should.ThrowAsync<BusinessException>(() => Conversion.ConvertPurchaseInvoiceToReceiptAsync(invoice.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DocumentAlreadyConverted);
        await Receipts.SubmitAsync(draft.Id);

        (await Invoices.GetAsync(invoice.Id)).PerReceived.ShouldBe(100m);
        (await ReportAsync(f)).ShouldBeEmpty();
        (await BalanceAsync(f.Srbnb)).ShouldBe(0m);
        (await BalanceAsync(f.Stock)).ShouldBe(100m);
        (await BalanceAsync(f.Payable)).ShouldBe(-100m);
    }

    [Fact]
    public async Task Goods_Received_Against_An_Invoice_Are_Not_Billed_Again()
    {
        var f = await SeedAsync("BILLED");
        var invoice = await BillAsync(f, 10m);
        var receipt = await ReceiveAsync(invoice.Id);

        receipt.PerBilled.ShouldBe(100m);
        (await WithUnitOfWorkAsync(() => Invoices.GetUnbilledPurchaseReceiptItemsAsync(f.Supplier.Id, f.Company.Id))).ShouldBeEmpty();
        (await Should.ThrowAsync<BusinessException>(() => Conversion.ConvertPurchaseReceiptToInvoiceAsync(receipt.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DocumentAlreadyConverted);
    }

    [Fact]
    public async Task Returning_Goods_Reopens_The_Report_But_Not_The_Invoice()
    {
        var f = await SeedAsync("RETURN");
        var invoice = await BillAsync(f, 10m);
        var receipt = await ReceiveAsync(invoice.Id);

        var back = await SendBackAsync(receipt.Id, 4m);

        var row = back.Items.Single();
        row.PurchaseReceiptItemId.ShouldBe(receipt.Items.Single().Id);
        row.PurchaseInvoiceItemId.ShouldBeNull();
        (await StoredReceivedQtyAsync(invoice.Id)).ShouldBe(10m); // as ERPNext: a return leaves the invoice row alone
        (await ReportAsync(f)).ShouldBe(new[] { (10m, 6m, 0m) });

        // The receipt stays while the return stands
        (await Should.ThrowAsync<BusinessException>(() => Receipts.CancelAsync(receipt.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents);

        await Receipts.CancelAsync(back.Id);
        (await ReportAsync(f)).ShouldBeEmpty();

        await Receipts.CancelAsync(receipt.Id);
        (await StoredReceivedQtyAsync(invoice.Id)).ShouldBe(0m);
        (await ReportAsync(f)).ShouldBe(new[] { (10m, 0m, 0m) });
        (await BalanceAsync(f.Stock)).ShouldBe(0m);
        (await BalanceAsync(f.Srbnb)).ShouldBe(100m);
    }

    [Fact]
    public async Task Cancelling_One_Receipt_Leaves_The_Other_Counted()
    {
        var f = await SeedAsync("CANCEL");
        var invoice = await BillAsync(f, 10m);
        var first = await ReceiveAsync(invoice.Id, 3m);
        await ReceiveAsync(invoice.Id, 5m);
        (await StoredReceivedQtyAsync(invoice.Id)).ShouldBe(8m);

        await Receipts.CancelAsync(first.Id);

        (await StoredReceivedQtyAsync(invoice.Id)).ShouldBe(5m);
        (await ReportAsync(f)).ShouldBe(new[] { (10m, 5m, 0m) });

        // The amended copy receives the same row again
        var amended = await Receipts.AmendAsync(first.Id);
        amended.Items.Single().PurchaseInvoiceItemId.ShouldBe(invoice.Items.Single().Id);
        await Receipts.SubmitAsync(amended.Id);
        (await StoredReceivedQtyAsync(invoice.Id)).ShouldBe(8m);
    }

    [Fact]
    public async Task Receiving_More_Than_Invoiced_Is_Refused()
    {
        var f = await SeedAsync("OVER");
        var invoice = await BillAsync(f, 10m);
        await ReceiveAsync(invoice.Id, 7m);
        var draft = await DraftReceiptAsync(invoice.Id, 4m);

        var ex = await Should.ThrowAsync<BusinessException>(() => Receipts.SubmitAsync(draft.Id));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.OverReceiptAgainstInvoice);
        ex.Data["receivedQty"].ShouldBe("7");
        ex.Data["attemptedQty"].ShouldBe("4");
        (await StoredReceivedQtyAsync(invoice.Id)).ShouldBe(7m);

        await SaveReceiptAsync(draft, 3m);
        await Receipts.SubmitAsync(draft.Id);
        (await StoredReceivedQtyAsync(invoice.Id)).ShouldBe(10m);
    }

    [Fact]
    public async Task The_Company_Allowance_Lets_A_Little_More_In()
    {
        var f = await SeedAsync("ALLOW", allowance: 10m);
        var invoice = await BillAsync(f, 10m);
        var draft = await DraftReceiptAsync(invoice.Id, 12m);
        (await Should.ThrowAsync<BusinessException>(() => Receipts.SubmitAsync(draft.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.OverReceiptAgainstInvoice);

        await SaveReceiptAsync(draft, 11m);
        await Receipts.SubmitAsync(draft.Id);

        var reloaded = await Invoices.GetAsync(invoice.Id);
        reloaded.Items.Single().ReceivedQty.ShouldBe(11m);
        reloaded.PerReceived.ShouldBe(100m);
    }

    [Fact]
    public async Task Rejected_Goods_Count_As_Received()
    {
        var f = await SeedAsync("REJECT");
        var rejectedWarehouse = await WithUnitOfWorkAsync(() => GetRequiredService<IRepository<Warehouse, Guid>>()
            .InsertAsync(new Warehouse(Guid.NewGuid(), f.Company.Id, "Rejected"), autoSave: true));
        var invoice = await BillAsync(f, 10m);
        var draft = await Conversion.ConvertPurchaseInvoiceToReceiptAsync(invoice.Id);
        await SaveReceiptAsync(draft, 6m, rejected: 2m, rejectedWarehouseId: rejectedWarehouse.Id);

        await Receipts.SubmitAsync(draft.Id);

        (await StoredReceivedQtyAsync(invoice.Id)).ShouldBe(8m);
        (await ReportAsync(f)).ShouldBe(new[] { (10m, 8m, 0m) });
    }

    [Fact]
    public async Task An_Invoice_With_Received_Goods_Cannot_Be_Cancelled()
    {
        var f = await SeedAsync("GUARD");
        var invoice = await BillAsync(f, 10m);
        var receipt = await ReceiveAsync(invoice.Id, 5m);
        var draft = await Conversion.ConvertPurchaseInvoiceToReceiptAsync(invoice.Id);

        (await Should.ThrowAsync<BusinessException>(() => Invoices.CancelAsync(invoice.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents);

        await Receipts.CancelAsync(receipt.Id);
        await Invoices.CancelAsync(invoice.Id);

        // A draft made earlier cannot bring goods in against a cancelled invoice
        (await Should.ThrowAsync<BusinessException>(() => Receipts.SubmitAsync(draft.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task A_Receipt_Row_Must_Match_The_Invoice_Row_It_Receives()
    {
        var f = await SeedAsync("MATCH");
        var other = await SeedAsync("OTHER");
        var invoice = await BillAsync(f, 10m);
        var foreign = await BillAsync(other, 10m);
        var draftInvoice = await Invoices.CreateAsync(new CreatePurchaseInvoiceDto
        {
            CompanyId = f.Company.Id, SupplierId = f.Supplier.Id, IssueDate = Today, Items = { InvoiceRow(f.Item, 5m) },
        });
        var secondItem = await WithUnitOfWorkAsync(() => AddItemAsync(f.Company.Id, "ITEM-SECOND", ItemType.Goods));

        Task<BusinessException> Refuse(Guid rowId, Item item) => Should.ThrowAsync<BusinessException>(() =>
            Receipts.CreateAsync(new CreatePurchaseReceiptDto
            {
                CompanyId = f.Company.Id, SupplierId = f.Supplier.Id, WarehouseId = f.Warehouse.Id, PostingDate = Today,
                Items =
                {
                    new CreatePurchaseReceiptItemDto
                    {
                        ItemId = item.Id, Description = "x", Quantity = 1m, ReceivedQty = 1m, UnitPrice = 10m, Uom = "Unit", PurchaseInvoiceItemId = rowId,
                    },
                },
            }));

        (await Refuse(Guid.NewGuid(), f.Item)).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (await Refuse(foreign.Items[0].Id, f.Item)).Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
        (await Refuse(draftInvoice.Items[0].Id, f.Item)).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (await Refuse(invoice.Items[0].Id, secondItem)).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task Debit_Notes_Reduce_What_Is_Left_To_Receive()
    {
        var f = await SeedAsync("DEBIT");
        var invoice = await BillAsync(f, 10m);
        await ReceiveAsync(invoice.Id, 3m);

        var debitNote = await DebitNoteAsync(f, invoice, 4m);

        debitNote.Items.Single().PurchaseInvoiceItemId.ShouldBe(invoice.Items.Single().Id);
        (await ReportAsync(f)).ShouldBe(new[] { (10m, 3m, 4m) });
        var receipt = await Conversion.ConvertPurchaseInvoiceToReceiptAsync(invoice.Id);
        receipt.Items.Single().Quantity.ShouldBe(3m);
        await Receipts.SubmitAsync(receipt.Id);

        (await ReportAsync(f)).ShouldBeEmpty();
        (await Should.ThrowAsync<BusinessException>(() => Conversion.ConvertPurchaseInvoiceToReceiptAsync(invoice.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DocumentAlreadyConverted);

        await Invoices.CancelAsync(debitNote.Id);
        (await ReportAsync(f)).ShouldBe(new[] { (10m, 6m, 0m) });
    }

    [Fact]
    public async Task A_Debit_Note_In_Another_Unit_Is_Converted()
    {
        var f = await SeedAsync("UOM");
        var invoice = await WithUnitOfWorkAsync(async () =>
        {
            var repo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var boxes = new PurchaseInvoice(Guid.NewGuid(), f.Company.Id, f.Supplier.Id, "PI-BOX", Today) { WarehouseId = f.Warehouse.Id };
            boxes.AddItem(f.Item.Id, "Boxes", 1m, 100m, 0m, "Box", f.Warehouse.Id);
            boxes.Items[0].ConversionFactor = 10m;
            boxes.Submit();
            await repo.InsertAsync(boxes, autoSave: true);
            var note = new PurchaseInvoice(Guid.NewGuid(), f.Company.Id, f.Supplier.Id, "PI-BOX-DN", Today)
                { IsReturn = true, ReturnAgainstId = boxes.Id };
            note.AddItem(f.Item.Id, "Units", -1m, 10m, 0m, "Unit");
            note.Items[0].PurchaseInvoiceItemId = boxes.Items[0].Id;
            note.Submit();
            await repo.InsertAsync(note, autoSave: true);
            return boxes;
        });

        (await ReportAsync(f)).ShouldBe(new[] { (1m, 0m, 0.1m) });
        var receipt = await Conversion.ConvertPurchaseInvoiceToReceiptAsync(invoice.Id);
        receipt.Items.Single().Quantity.ShouldBe(0.9m);
        await Receipts.SubmitAsync(receipt.Id);

        (await StoredReceivedQtyAsync(invoice.Id)).ShouldBe(0.9m);
        (await ReportAsync(f)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_Debit_Note_That_Moves_Stock_Counts_Once()
    {
        var f = await SeedAsync("MOVES");
        var invoice = await BillAsync(f, 10m);
        await ReceiveAsync(invoice.Id, 6m);

        await DebitNoteAsync(f, invoice, 6m, updateStock: true);

        (await ReportAsync(f)).ShouldBe(new[] { (10m, 0m, 6m) });
    }

    [Fact]
    public async Task Each_Row_Of_The_Same_Item_Keeps_Its_Own_Quantity()
    {
        var f = await SeedAsync("ROWS");
        var invoice = await BillAsync(f, 5m, change: input => input.Items.Add(InvoiceRow(f.Item, 8m)));
        var receipt = await ReceiveAsync(invoice.Id);
        receipt.Items.Select(i => i.PurchaseInvoiceItemId).ShouldBe(invoice.Items.Select(i => (Guid?)i.Id));

        // Send back 2 of the second row only
        var second = receipt.Items[1];
        var back = await Receipts.CreateAsync(new CreatePurchaseReceiptDto
        {
            CompanyId = f.Company.Id, SupplierId = f.Supplier.Id, WarehouseId = f.Warehouse.Id, PostingDate = Today,
            IsReturn = true, ReturnAgainstId = receipt.Id,
            Items =
            {
                new CreatePurchaseReceiptItemDto
                {
                    ItemId = f.Item.Id, Description = "x", Quantity = -2m, ReceivedQty = -2m, UnitPrice = 10m, Uom = "Unit", PurchaseReceiptItemId = second.Id,
                },
            },
        });
        await Receipts.SubmitAsync(back.Id);

        (await ReportAsync(f)).ShouldBe(new[] { (8m, 6m, 0m) });
    }

    [Fact]
    public async Task The_Report_Can_Be_Read_Back_In_Time()
    {
        var f = await SeedAsync("DATES");
        var invoice = await BillAsync(f, 5m, Today.AddDays(-3));
        await ReceiveAsync(invoice.Id, date: Today);

        (await ReportAsync(f, Today.AddDays(-4))).ShouldBeEmpty();
        (await ReportAsync(f, Today.AddDays(-1))).ShouldBe(new[] { (5m, 0m, 0m) });
        (await ReportAsync(f, Today)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Only_Goods_That_Still_Have_To_Arrive_Are_Listed()
    {
        var f = await SeedAsync("SCOPE");
        var (service, asset) = await WithUnitOfWorkAsync(async () =>
            (await AddItemAsync(f.Company.Id, "SERVICE", ItemType.Service), await AddItemAsync(f.Company.Id, "LAPTOP", ItemType.FixedAsset)));
        await BillAsync(f, 5m, item: service);
        await BillAsync(f, 6m, change: input => input.UpdateStock = true);
        var laptops = await BillAsync(f, 2m, item: asset);
        var goods = await BillAsync(f, 7m);

        (await ReportAsync(f, invoiceId: laptops.Id)).ShouldBe(new[] { (2m, 0m, 0m) });
        (await ReportAsync(f, invoiceId: goods.Id)).ShouldBe(new[] { (7m, 0m, 0m) });
        (await ReportAsync(f)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task An_Invoice_Made_From_A_Receipt_Has_Nothing_Left_To_Receive()
    {
        var f = await SeedAsync("FIRST");
        var receipt = await ReceiveFirstAsync(f, 5m);
        var invoice = await PostAsync((await Conversion.ConvertPurchaseReceiptToInvoiceAsync(receipt.Id)).Id);

        invoice.PerReceived.ShouldBe(100m);
        (await ReportAsync(f)).ShouldBeEmpty();
        (await Should.ThrowAsync<BusinessException>(() => Conversion.ConvertPurchaseInvoiceToReceiptAsync(invoice.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DocumentAlreadyConverted);

        await SendBackAsync(receipt.Id, 2m);
        (await ReportAsync(f)).ShouldBe(new[] { (5m, 3m, 0m) });
    }

    [Fact]
    public async Task A_Return_Counts_Once_Across_Two_Invoices_Of_One_Receipt()
    {
        var f = await SeedAsync("SHARED");
        var receipt = await ReceiveFirstAsync(f, 10m);
        var first = await BillReceiptAsync(f, receipt, 5m);
        var second = await BillReceiptAsync(f, receipt, 5m);
        (await ReportAsync(f)).ShouldBeEmpty();

        await SendBackAsync(receipt.Id, 2m);

        (await ReportAsync(f, invoiceId: first.Id)).ShouldBeEmpty();
        (await ReportAsync(f, invoiceId: second.Id)).ShouldBe(new[] { (5m, 3m, 0m) });
    }

    [Fact]
    public async Task A_Receipt_Billed_Again_After_A_Full_Debit_Note_Is_Not_Listed()
    {
        var f = await SeedAsync("REBILL");
        var receipt = await ReceiveFirstAsync(f, 5m);
        var wrong = await BillReceiptAsync(f, receipt, 5m);
        await DebitNoteAsync(f, wrong, 5m);
        await BillReceiptAsync(f, receipt, 5m);

        (await ReportAsync(f)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Invoice_And_Receipt_List_Each_Other_As_Connections()
    {
        var f = await SeedAsync("LINKS");
        var invoice = await BillAsync(f, 10m);
        var receipt = await ReceiveAsync(invoice.Id);
        var connections = GetRequiredService<IDocumentConnectionsAppService>();

        var fromInvoice = await WithUnitOfWorkAsync(() => connections.GetConnectionsAsync("PurchaseInvoice", invoice.Id));
        var fromReceipt = await WithUnitOfWorkAsync(() => connections.GetConnectionsAsync("PurchaseReceipt", receipt.Id));

        fromInvoice.Groups.SelectMany(g => g.Items).SelectMany(i => i.Documents).ShouldContain(d => d.Id == receipt.Id);
        fromReceipt.Groups.SelectMany(g => g.Items).SelectMany(i => i.Documents).ShouldContain(d => d.Id == invoice.Id);
    }
}
