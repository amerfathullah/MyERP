using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Core;

/// <summary>
/// EF Core integration tests verifying AmendAsync preserves return flags (without throwing on negative qty),
/// FX rates, dimensions, addresses, LHDN TIN/classification, UOM conversions, deferred schedules, and links.
/// </summary>
public abstract class DocumentAmendmentParityTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task AmendAsync_CreditNoteAndPurchaseInvoice_PreservesReturnFlagsLhdnDimensionsAndDeferredMetadata()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var piRepo = GetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var siService = GetRequiredService<ISalesInvoiceAppService>();
            var piService = GetRequiredService<IPurchaseInvoiceAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Amend Inv Co") { CurrencyCode = "MYR" }, autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Amend Customer"), autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Amend Supplier"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-AMEND-1", "Amend Service", ItemType.Service) { MaintainStock = false, Uom = "Unit" }, autoSave: true);

            var costCenterId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            var taxCategoryId = Guid.NewGuid();
            var deferredAcctId = Guid.NewGuid();
            var returnAgainstSiId = Guid.NewGuid();
            var dnItemId = Guid.NewGuid();
            var poItemId = Guid.NewGuid();
            var prItemId = Guid.NewGuid();

            // 1) Cancelled Credit Note (negative qty) must amend without throwing and preserve all fields
            var cancelledCn = new SalesInvoice(Guid.NewGuid(), company.Id, customer.Id, "CN-AMEND-001", DateTime.Today)
            {
                IsReturn = true,
                ReturnAgainstId = returnAgainstSiId,
                CurrencyCode = "USD",
                ExchangeRate = 4.5m,
                CostCenterId = costCenterId,
                ProjectId = projectId,
                BuyerTin = "C1111222233",
                IsSubmitToLhdn = true,
                EInvoiceDocType = EInvoiceDocumentType.CreditNote,
                Notes = "Original CN note",
            };
            cancelledCn.AddItem(item.Id, "Credit Row", -2m, 100m, -12m, "Box");
            cancelledCn.Items[0].StockUom = "Unit";
            cancelledCn.Items[0].ConversionFactor = 12m;
            cancelledCn.Items[0].DeliveryNoteItemId = dnItemId;
            cancelledCn.Items[0].TaxCategoryId = taxCategoryId;
            cancelledCn.Items[0].ClassificationCode = "022";
            cancelledCn.Items[0].EnableDeferredRevenue = true;
            cancelledCn.Items[0].DeferredRevenueAccountId = deferredAcctId;
            cancelledCn.Items[0].ServiceStartDate = DateTime.Today;
            cancelledCn.Items[0].ServiceEndDate = DateTime.Today.AddMonths(2);
            cancelledCn.Submit();
            cancelledCn.Post();
            cancelledCn.Cancel();
            await siRepo.InsertAsync(cancelledCn, autoSave: true);

            var amendedSiDto = await siService.AmendAsync(cancelledCn.Id);
            var amendedSi = await siRepo.GetAsync(amendedSiDto.Id, includeDetails: true);
            amendedSi.AmendedFromId.ShouldBe(cancelledCn.Id);
            amendedSi.IsReturn.ShouldBeTrue();
            amendedSi.ReturnAgainstId.ShouldBe(returnAgainstSiId);
            amendedSi.CurrencyCode.ShouldBe("USD");
            amendedSi.ExchangeRate.ShouldBe(4.5m);
            amendedSi.CostCenterId.ShouldBe(costCenterId);
            amendedSi.ProjectId.ShouldBe(projectId);
            amendedSi.BuyerTin.ShouldBe("C1111222233");
            amendedSi.EInvoiceDocType.ShouldBe(EInvoiceDocumentType.CreditNote);
            amendedSi.Notes.ShouldBe("Original CN note");
            amendedSi.Items.Single().Quantity.ShouldBe(-2m);
            amendedSi.Items.Single().ConversionFactor.ShouldBe(12m);
            amendedSi.Items.Single().DeliveryNoteItemId.ShouldBe(dnItemId);
            amendedSi.Items.Single().TaxCategoryId.ShouldBe(taxCategoryId);
            amendedSi.Items.Single().ClassificationCode.ShouldBe("022");
            amendedSi.Items.Single().EnableDeferredRevenue.ShouldBeTrue();
            amendedSi.Items.Single().DeferredRevenueAccountId.ShouldBe(deferredAcctId);

            // 2) Cancelled Purchase Invoice preserves dimensions, TINs, PO/PR item links, and deferred expense
            var cancelledPi = new PurchaseInvoice(Guid.NewGuid(), company.Id, supplier.Id, "PI-AMEND-001", DateTime.Today)
            {
                CurrencyCode = "USD",
                ExchangeRate = 4.4m,
                CostCenterId = costCenterId,
                ProjectId = projectId,
                SupplierTin = "C9999888877",
                BuyerTin = "C1111222233",
                IsSubmitToLhdn = true,
                EInvoiceDocType = EInvoiceDocumentType.SelfBilledInvoice,
            };
            cancelledPi.AddItem(item.Id, "Expense Row", 3m, 50m, 9m, "Box");
            cancelledPi.Items[0].StockUom = "Unit";
            cancelledPi.Items[0].ConversionFactor = 6m;
            cancelledPi.Items[0].PurchaseOrderItemId = poItemId;
            cancelledPi.Items[0].PurchaseReceiptItemId = prItemId;
            cancelledPi.Items[0].TaxCategoryId = taxCategoryId;
            cancelledPi.Items[0].ClassificationCode = "036";
            cancelledPi.Items[0].EnableDeferredExpense = true;
            cancelledPi.Items[0].DeferredExpenseAccountId = deferredAcctId;
            cancelledPi.Items[0].ServiceStartDate = DateTime.Today;
            cancelledPi.Items[0].ServiceEndDate = DateTime.Today.AddMonths(3);
            cancelledPi.Submit();
            cancelledPi.Post();
            cancelledPi.Cancel();
            await piRepo.InsertAsync(cancelledPi, autoSave: true);

            var amendedPiDto = await piService.AmendAsync(cancelledPi.Id);
            var amendedPi = await piRepo.GetAsync(amendedPiDto.Id, includeDetails: true);
            amendedPi.AmendedFromId.ShouldBe(cancelledPi.Id);
            amendedPi.CostCenterId.ShouldBe(costCenterId);
            amendedPi.ProjectId.ShouldBe(projectId);
            amendedPi.SupplierTin.ShouldBe("C9999888877");
            amendedPi.BuyerTin.ShouldBe("C1111222233");
            amendedPi.EInvoiceDocType.ShouldBe(EInvoiceDocumentType.SelfBilledInvoice);
            amendedPi.Items.Single().ConversionFactor.ShouldBe(6m);
            amendedPi.Items.Single().PurchaseOrderItemId.ShouldBe(poItemId);
            amendedPi.Items.Single().PurchaseReceiptItemId.ShouldBe(prItemId);
            amendedPi.Items.Single().TaxCategoryId.ShouldBe(taxCategoryId);
            amendedPi.Items.Single().EnableDeferredExpense.ShouldBeTrue();
            amendedPi.Items.Single().DeferredExpenseAccountId.ShouldBe(deferredAcctId);
        });
    }

    [Fact]
    public async Task AmendAsync_ReturnDeliveryNoteReturnPurchaseReceiptAndOrders_PreservesReturnFlagsFxLinksAndUom()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var whRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var dnRepo = GetRequiredService<IRepository<DeliveryNote, Guid>>();
            var prRepo = GetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
            var poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var dnService = GetRequiredService<IDeliveryNoteAppService>();
            var prService = GetRequiredService<IPurchaseReceiptAppService>();
            var soAmendService = GetRequiredService<ISalesOrderAmendmentAppService>();
            var poService = GetRequiredService<IPurchaseOrderAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Amend Stock Co") { CurrencyCode = "MYR" }, autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Stock Customer"), autoSave: true);
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Stock Supplier"), autoSave: true);
            var wh = await whRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Amend WH") { WarehouseCode = "WH-AMEND" }, autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-AMEND-STK", "Boxed Goods", ItemType.Goods) { MaintainStock = true, Uom = "Unit" }, autoSave: true);

            var origDnId = Guid.NewGuid();
            var origPrId = Guid.NewGuid();
            var poItemId = Guid.NewGuid();
            var serialId = Guid.NewGuid();
            var costCenterId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            var billingAddrId = Guid.NewGuid();

            // 1) Cancelled Return DN
            var retDn = new DeliveryNote(Guid.NewGuid(), company.Id, customer.Id, wh.Id, "DN-RET-AMEND-1", DateTime.Today)
            {
                IsReturn = true,
                ReturnAgainstId = origDnId,
                CurrencyCode = "USD",
                ExchangeRate = 4.6m,
                BillingAddressId = billingAddrId,
            };
            retDn.AddItem(item.Id, "Returned Box", -2m, 80m, -9.6m, "Box");
            retDn.Items[0].StockUom = "Unit";
            retDn.Items[0].ConversionFactor = 6m;
            retDn.Items[0].SerialNoId = serialId;
            retDn.Submit();
            retDn.Cancel();
            await dnRepo.InsertAsync(retDn, autoSave: true);

            var amendedDnDto = await dnService.AmendAsync(retDn.Id);
            var amendedDn = await dnRepo.GetAsync(amendedDnDto.Id, includeDetails: true);
            amendedDn.IsReturn.ShouldBeTrue();
            amendedDn.ReturnAgainstId.ShouldBe(origDnId);
            amendedDn.CurrencyCode.ShouldBe("USD");
            amendedDn.ExchangeRate.ShouldBe(4.6m);
            amendedDn.BillingAddressId.ShouldBe(billingAddrId);
            amendedDn.Items.Single().Quantity.ShouldBe(-2m);
            amendedDn.Items.Single().ConversionFactor.ShouldBe(6m);
            amendedDn.Items.Single().SerialNoId.ShouldBe(serialId);

            // 2) Cancelled Return PR
            var retPr = new PurchaseReceipt(Guid.NewGuid(), company.Id, supplier.Id, wh.Id, "PR-RET-AMEND-1", DateTime.Today)
            {
                IsReturn = true,
                ReturnAgainstId = origPrId,
                CurrencyCode = "USD",
                ExchangeRate = 4.3m,
                IsSubcontracted = true,
            };
            retPr.AddItem(item.Id, "Returned Box", -3m, 50m, -9m, "Box", purchaseOrderItemId: poItemId, warehouseId: wh.Id);
            retPr.Items[0].StockUom = "Unit";
            retPr.Items[0].ConversionFactor = 10m;
            retPr.Submit();
            retPr.Cancel();
            await prRepo.InsertAsync(retPr, autoSave: true);

            var amendedPrDto = await prService.AmendAsync(retPr.Id);
            var amendedPr = await prRepo.GetAsync(amendedPrDto.Id, includeDetails: true);
            amendedPr.IsReturn.ShouldBeTrue();
            amendedPr.ReturnAgainstId.ShouldBe(origPrId);
            amendedPr.CurrencyCode.ShouldBe("USD");
            amendedPr.ExchangeRate.ShouldBe(4.3m);
            amendedPr.IsSubcontracted.ShouldBeTrue();
            amendedPr.Items.Single().Quantity.ShouldBe(-3m);
            amendedPr.Items.Single().PurchaseOrderItemId.ShouldBe(poItemId);
            amendedPr.Items.Single().ConversionFactor.ShouldBe(10m);

            // 3) Cancelled SO & PO preserve FX, dimensions, addresses, and UOM
            var so = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-AMEND-1", DateTime.Today)
            {
                CurrencyCode = "USD",
                ExchangeRate = 4.5m,
                CostCenterId = costCenterId,
                ProjectId = projectId,
                BillingAddressId = billingAddrId,
            };
            so.AddItem(item.Id, "Boxed Goods", 2m, 100m, 12m, "Box");
            so.Items[0].WarehouseId = wh.Id;
            so.Items[0].StockUom = "Unit";
            so.Items[0].ConversionFactor = 12m;
            so.Submit();
            so.Cancel();
            await soRepo.InsertAsync(so, autoSave: true);

            var amendedSoId = await soAmendService.AmendAsync(so.Id);
            var amendedSo = await soRepo.GetAsync(amendedSoId, includeDetails: true);
            amendedSo.ExchangeRate.ShouldBe(4.5m);
            amendedSo.CostCenterId.ShouldBe(costCenterId);
            amendedSo.ProjectId.ShouldBe(projectId);
            amendedSo.BillingAddressId.ShouldBe(billingAddrId);
            amendedSo.Items.Single().WarehouseId.ShouldBe(wh.Id);
            amendedSo.Items.Single().ConversionFactor.ShouldBe(12m);

            var po = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-AMEND-1", DateTime.Today)
            {
                CurrencyCode = "USD",
                ExchangeRate = 4.4m,
                CostCenterId = costCenterId,
                ProjectId = projectId,
                BillingAddressId = billingAddrId,
                IsSubcontracted = true,
            };
            po.AddItem(item.Id, "Boxed Goods", 4m, 60m, 14.4m, "Box", wh.Id);
            po.Items[0].StockUom = "Unit";
            po.Items[0].ConversionFactor = 8m;
            po.Submit();
            po.Cancel();
            await poRepo.InsertAsync(po, autoSave: true);

            var amendedPoDto = await poService.AmendAsync(po.Id);
            amendedPoDto.CurrencyCode.ShouldBe("USD");
            amendedPoDto.ExchangeRate.ShouldBe(4.4m);
            var amendedPo = await poRepo.GetAsync(amendedPoDto.Id, includeDetails: true);
            amendedPo.CostCenterId.ShouldBe(costCenterId);
            amendedPo.ProjectId.ShouldBe(projectId);
            amendedPo.BillingAddressId.ShouldBe(billingAddrId);
            amendedPo.IsSubcontracted.ShouldBeTrue();
            amendedPo.Items.Single().ConversionFactor.ShouldBe(8m);
        });
    }

    [Fact]
    public async Task AmendAsync_PaymentEntryAndJournalEntry_PreservesBankAccountsRemarksAndClearsInterCompanyAndClearance()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
            var acctRepo = GetRequiredService<IRepository<Account, Guid>>();
            var peRepo = GetRequiredService<IRepository<PaymentEntry, Guid>>();
            var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();
            var peService = GetRequiredService<IPaymentEntryAppService>();
            var jeService = GetRequiredService<IJournalEntryAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Amend Acct Co") { CurrencyCode = "MYR" }, autoSave: true);
            var fy = await fyRepo.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31)), autoSave: true);
            var bankA = await acctRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1110", "Bank A", AccountType.Asset) { AccountSubType = AccountSubType.BankAccount }, autoSave: true);
            var bankB = await acctRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1120", "Bank B", AccountType.Asset) { AccountSubType = AccountSubType.BankAccount }, autoSave: true);

            var fromBankAcctId = Guid.NewGuid();
            var toBankAcctId = Guid.NewGuid();

            var pe = new PaymentEntry(Guid.NewGuid(), company.Id, PaymentType.InternalTransfer, DateTime.Today, 500m, bankA.Id, bankB.Id)
            {
                PaymentNumber = "PE-AMEND-001",
                PaidFromBankAccountId = fromBankAcctId,
                PaidToBankAccountId = toBankAcctId,
                Remarks = "Treasury sweep",
            };
            pe.Submit();
            pe.Post();
            pe.SetClearanceDate(DateTime.Today);
            pe.Cancel();
            await peRepo.InsertAsync(pe, autoSave: true);

            var amendedPeDto = await peService.AmendAsync(pe.Id);
            var amendedPe = await peRepo.GetAsync(amendedPeDto.Id, includeDetails: true);
            amendedPe.AmendedFromId.ShouldBe(pe.Id);
            amendedPe.PaidFromBankAccountId.ShouldBe(fromBankAcctId);
            amendedPe.PaidToBankAccountId.ShouldBe(toBankAcctId);
            amendedPe.Remarks.ShouldBe("Treasury sweep");
            amendedPe.ClearanceDate.ShouldBeNull();

            var je = new JournalEntry(Guid.NewGuid(), company.Id, fy.Id, DateTime.Today)
            {
                EntryNumber = "JE-AMEND-001",
                Narration = "Inter-company transfer",
                VoucherType = JournalEntryVoucherType.InterCompanyJournalEntry,
                InterCompanyJournalEntryId = Guid.NewGuid(),
            };
            je.AddLine(bankA.Id, 250m, true, "DR Bank A");
            je.AddLine(bankB.Id, 250m, false, "CR Bank B");
            je.Post();
            je.SetClearanceDate(DateTime.Today);
            je.Cancel();
            await jeRepo.InsertAsync(je, autoSave: true);

            var amendedJeDto = await jeService.AmendAsync(je.Id);
            var amendedJe = await jeRepo.GetAsync(amendedJeDto.Id, includeDetails: true);
            amendedJe.AmendedFromId.ShouldBe(je.Id);
            amendedJe.InterCompanyJournalEntryId.ShouldBeNull();
            amendedJe.ClearanceDate.ShouldBeNull();
            amendedJe.Lines.Count.ShouldBe(2);
        });
    }

    [Fact]
    public async Task AmendAsync_PaymentOrder_And_SupplierQuotationCreate_PreservesReferencesNotesUomAndExchangeRate()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var acctRepo = GetRequiredService<IRepository<Account, Guid>>();
            var bankRepo = GetRequiredService<IRepository<BankAccount, Guid>>();
            var suppRepo = GetRequiredService<IRepository<Supplier, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var prRepo = GetRequiredService<IRepository<PaymentRequest, Guid>>();
            var poOrderService = GetRequiredService<IPaymentOrderAppService>();
            var sqService = GetRequiredService<ISupplierQuotationAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Amend PO SQ Co") { CurrencyCode = "MYR" }, autoSave: true);
            var fyRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
            var year = DateTime.Today.Year;
            await fyRepo.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, $"FY{year}", new DateTime(year, 1, 1), new DateTime(year, 12, 31)), autoSave: true);
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "PaymentOrder", "PaymentOrder", "PMO-AM-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "SQ", "SQ", "SQ-AM-"), autoSave: true);
            var bankGl = await acctRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1010-AM", "Main Bank", AccountType.Asset) { AccountSubType = AccountSubType.BankAccount }, autoSave: true);
            var bankAcct = await bankRepo.InsertAsync(new BankAccount(Guid.NewGuid(), company.Id, "Maybank Amend", bankGl.Id, "Maybank"), autoSave: true);
            var supplier = await suppRepo.InsertAsync(new Supplier(Guid.NewGuid(), company.Id, "Amend Vendor"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-SQ-AM", "Steel Rod", ItemType.Goods) { Uom = "Box" }, autoSave: true);

            // 1) PaymentOrder: Create -> Submit -> Cancel -> Amend preserves refs and links AmendedFromId
            var payReq = new PaymentRequest(Guid.NewGuid(), company.Id, "PurchaseInvoice", Guid.NewGuid(), supplier.Id, "Supplier", 300m);
            payReq.Submit();
            await prRepo.InsertAsync(payReq, autoSave: true);

            var paymentOrder = await poOrderService.CreateAsync(new CreatePaymentOrderDto
            {
                CompanyId = company.Id,
                PaymentOrderType = PaymentOrderType.PaymentRequest,
                PostingDate = DateTime.Today,
                CompanyBankAccountId = bankAcct.Id,
                PartyId = supplier.Id,
                References =
                [
                    new CreatePaymentOrderReferenceDto
                    {
                        ReferenceType = "PaymentRequest",
                        ReferenceId = payReq.Id,
                        Amount = 300m,
                        SupplierId = supplier.Id,
                        ModeOfPayment = "Bank Transfer",
                        BankAccountId = bankAcct.Id,
                        PaymentReference = "REF-AMEND-1",
                    }
                ],
            });

            // Non-cancelled PaymentOrder cannot be amended
            await Should.ThrowAsync<Volo.Abp.BusinessException>(() => poOrderService.AmendAsync(paymentOrder.Id));

            await poOrderService.SubmitAsync(paymentOrder.Id);
            await poOrderService.CancelAsync(paymentOrder.Id);

            var amendedOrder = await poOrderService.AmendAsync(paymentOrder.Id);
            amendedOrder.AmendedFromId.ShouldBe(paymentOrder.Id);
            amendedOrder.Status.ShouldBe((int)DocumentStatus.Draft);
            amendedOrder.OrderNumber.ShouldBe($"{paymentOrder.OrderNumber}-1");
            amendedOrder.PartyId.ShouldBe(supplier.Id);
            amendedOrder.CompanyBankAccountId.ShouldBe(bankAcct.Id);
            var amendedRef = amendedOrder.References.ShouldHaveSingleItem();
            amendedRef.ReferenceId.ShouldBe(payReq.Id);
            amendedRef.Amount.ShouldBe(300m);
            amendedRef.PaymentReference.ShouldBe("REF-AMEND-1");

            // 2) SupplierQuotation CreateAsync persists Notes, ExchangeRate, and item Uom
            var sqDto = await sqService.CreateAsync(new CreateSupplierQuotationDto
            {
                CompanyId = company.Id,
                SupplierId = supplier.Id,
                TransactionDate = DateTime.Today,
                ValidTill = DateTime.Today.AddDays(14),
                Currency = "USD",
                ExchangeRate = 4.45m,
                Notes = "Amended quote with faster delivery",
                Items =
                [
                    new CreateSQItemDto
                    {
                        ItemId = item.Id,
                        ItemName = "Steel Rod",
                        Uom = "Box",
                        Qty = 5m,
                        Rate = 120m,
                    }
                ],
            });

            var fetchedSq = await sqService.GetAsync(sqDto.Id);
            fetchedSq.Currency.ShouldBe("USD");
            fetchedSq.ExchangeRate.ShouldBe(4.45m);
            fetchedSq.Notes.ShouldBe("Amended quote with faster delivery");
            fetchedSq.Items.ShouldHaveSingleItem().Uom.ShouldBe("Box");
        });
    }

    [Fact]
    public async Task CreateAndUpdate_SalesOrderAndDeliveryNote_PersistsAndInheritsMultiCurrencyFx()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var whRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var soService = GetRequiredService<ISalesOrderAppService>();
            var dnService = GetRequiredService<IDeliveryNoteAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "FX Sales Co") { CurrencyCode = "MYR" }, autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "SalesOrder", "SalesOrder", "SO-FX-"), autoSave: true);
            await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "DeliveryNote", "DeliveryNote", "DN-FX-"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "USD Buyer"), autoSave: true);
            var wh = await whRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "FX WH") { WarehouseCode = "WH-FX" }, autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "ITEM-FX-1", "Widget", ItemType.Goods) { MaintainStock = true, Uom = "Unit" }, autoSave: true);

            // 1) SalesOrder CreateAsync + UpdateAsync persist CurrencyCode & ExchangeRate
            var soDto = await soService.CreateAsync(new CreateSalesOrderDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                OrderDate = DateTime.Today,
                DeliveryDate = DateTime.Today.AddDays(5),
                CurrencyCode = "usd",
                ExchangeRate = 4.55m,
                Items =
                [
                    new CreateSalesOrderItemDto
                    {
                        ItemId = item.Id,
                        Description = "Widget",
                        Quantity = 2m,
                        UnitPrice = 100m,
                        Uom = "Unit",
                        WarehouseId = wh.Id,
                    }
                ],
            });
            soDto.CurrencyCode.ShouldBe("USD");
            soDto.ExchangeRate.ShouldBe(4.55m);

            var updatedSoDto = await soService.UpdateAsync(soDto.Id, new CreateSalesOrderDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                OrderDate = DateTime.Today,
                DeliveryDate = DateTime.Today.AddDays(5),
                CurrencyCode = "eur",
                ExchangeRate = 4.85m,
                Items =
                [
                    new CreateSalesOrderItemDto
                    {
                        ItemId = item.Id,
                        Description = "Widget",
                        Quantity = 2m,
                        UnitPrice = 100m,
                        Uom = "Unit",
                        WarehouseId = wh.Id,
                    }
                ],
            });
            updatedSoDto.CurrencyCode.ShouldBe("EUR");
            updatedSoDto.ExchangeRate.ShouldBe(4.85m);

            // 2) DeliveryNote inherits CurrencyCode & ExchangeRate from linked SO when omitted
            var dnInherited = await dnService.CreateAsync(new CreateDeliveryNoteDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                WarehouseId = wh.Id,
                PostingDate = DateTime.Today,
                SalesOrderId = updatedSoDto.Id,
                Items =
                [
                    new CreateDeliveryNoteItemDto
                    {
                        ItemId = item.Id,
                        Description = "Widget",
                        Quantity = 1m,
                        UnitPrice = 100m,
                        Uom = "Unit",
                        SalesOrderItemId = updatedSoDto.Items.Single().Id,
                    }
                ],
            });
            dnInherited.CurrencyCode.ShouldBe("EUR");
            dnInherited.ExchangeRate.ShouldBe(4.85m);

            // 3) DeliveryNote UpdateAsync persists explicit CurrencyCode & ExchangeRate
            var dnUpdated = await dnService.UpdateAsync(dnInherited.Id, new CreateDeliveryNoteDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                WarehouseId = wh.Id,
                PostingDate = DateTime.Today,
                SalesOrderId = updatedSoDto.Id,
                CurrencyCode = "sgd",
                ExchangeRate = 3.45m,
                Items =
                [
                    new CreateDeliveryNoteItemDto
                    {
                        ItemId = item.Id,
                        Description = "Widget",
                        Quantity = 1m,
                        UnitPrice = 100m,
                        Uom = "Unit",
                        SalesOrderItemId = updatedSoDto.Items.Single().Id,
                    }
                ],
            });
            dnUpdated.CurrencyCode.ShouldBe("SGD");
            dnUpdated.ExchangeRate.ShouldBe(3.45m);
        });
    }
}
