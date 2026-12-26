using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

public abstract class DocumentConversionAppService_Tests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private readonly IDocumentConversionAppService _conversionService;
    private readonly IQuotationAppService _quotationService;
    private readonly ISalesOrderAppService _salesOrderService;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<DocumentSeries, Guid> _seriesRepository;
    private readonly IRepository<Warehouse, Guid> _warehouseRepository;
    private readonly IRepository<SalesOrder, Guid> _salesOrderRepository;

    protected DocumentConversionAppService_Tests()
    {
        _conversionService = GetRequiredService<IDocumentConversionAppService>();
        _quotationService = GetRequiredService<IQuotationAppService>();
        _salesOrderService = GetRequiredService<ISalesOrderAppService>();
        _companyRepository = GetRequiredService<IRepository<Company, Guid>>();
        _customerRepository = GetRequiredService<IRepository<Customer, Guid>>();
        _seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        _warehouseRepository = GetRequiredService<IRepository<Warehouse, Guid>>();
        _salesOrderRepository = GetRequiredService<IRepository<SalesOrder, Guid>>();
    }

    private async Task<(Guid companyId, Guid customerId, Guid warehouseId)> SeedDataAsync()
    {
        var company = await _companyRepository.InsertAsync(
            new Company(Guid.NewGuid(), "Conversion Test Co"), autoSave: true);

        var customer = await _customerRepository.InsertAsync(
            new Customer(Guid.NewGuid(), company.Id, "Test Buyer"), autoSave: true);

        var warehouse = await _warehouseRepository.InsertAsync(
            new Warehouse(Guid.NewGuid(), company.Id, "Main Warehouse"), autoSave: true);

        await _seriesRepository.InsertAsync(
            new DocumentSeries(Guid.NewGuid(), company.Id, "QS", "Quotation", "QT-"), autoSave: true);
        await _seriesRepository.InsertAsync(
            new DocumentSeries(Guid.NewGuid(), company.Id, "SOS", "SalesOrder", "SO-"), autoSave: true);
        await _seriesRepository.InsertAsync(
            new DocumentSeries(Guid.NewGuid(), company.Id, "DNS", "DeliveryNote", "DN-"), autoSave: true);
        await _seriesRepository.InsertAsync(
            new DocumentSeries(Guid.NewGuid(), company.Id, "SIS", "SalesInvoice", "SI-"), autoSave: true);
        await _seriesRepository.InsertAsync(
            new DocumentSeries(Guid.NewGuid(), company.Id, "POS", "PurchaseOrder", "PO-"), autoSave: true);

        return (company.Id, customer.Id, warehouse.Id);
    }

    [Fact]
    public async Task Should_Convert_Quotation_To_SalesOrder()
    {
        // Arrange
        var (companyId, customerId, _) = await SeedDataAsync();

        var quotation = await _quotationService.CreateAsync(new CreateQuotationDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            IssueDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Widget", Quantity = 5, UnitPrice = 200m, TaxAmount = 60m }
            }
        });

        // Must submit before conversion
        await _quotationService.SubmitAsync(quotation.Id);

        // Act
        var salesOrder = await _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id);

        // Assert
        salesOrder.ShouldNotBeNull();
        salesOrder.OrderNumber.ShouldStartWith("SO-");
        salesOrder.CustomerId.ShouldBe(customerId);
        salesOrder.QuotationId.ShouldBe(quotation.Id);
        salesOrder.Items.Count.ShouldBe(1);
        salesOrder.Items[0].Quantity.ShouldBe(5);
        salesOrder.Items[0].UnitPrice.ShouldBe(200m);
        salesOrder.NetTotal.ShouldBe(1000m);
        salesOrder.Status.ShouldBe("Draft");
    }

    [Fact]
    public async Task Should_Carry_PriceListId_From_Quotation_To_SalesOrder()
    {
        // Regression test: ConvertQuotationToSalesOrderAsync used to drop PriceListId,
        // unlike every other Sales document clone/amend path (SalesOrderAmendmentAppService,
        // SalesInvoiceAppService), leaving the new Sales Order on the customer's default
        // price list instead of the one actually chosen on the quotation.
        var (companyId, customerId, _) = await SeedDataAsync();

        var priceListRepo = GetRequiredService<IRepository<PriceList, Guid>>();
        var priceList = await priceListRepo.InsertAsync(
            new PriceList(Guid.NewGuid(), "Wholesale", "MYR", isSelling: true, isBuying: false), autoSave: true);

        var quotation = await _quotationService.CreateAsync(new CreateQuotationDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            IssueDate = DateTime.Today,
            PriceListId = priceList.Id,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Widget", Quantity = 5, UnitPrice = 200m, TaxAmount = 60m }
            }
        });
        await _quotationService.SubmitAsync(quotation.Id);

        var salesOrder = await _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id);

        salesOrder.PriceListId.ShouldBe(priceList.Id);
    }

    [Fact]
    public async Task Should_Fail_Converting_Draft_Quotation()
    {
        // Arrange
        var (companyId, customerId, _) = await SeedDataAsync();

        var quotation = await _quotationService.CreateAsync(new CreateQuotationDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            IssueDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Item", Quantity = 1, UnitPrice = 100m }
            }
        });

        // Act & Assert: converting a Draft should fail
        await Assert.ThrowsAsync<Volo.Abp.BusinessException>(
            () => _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id));
    }

    [Fact]
    public async Task Should_Convert_SalesOrder_To_SalesInvoice()
    {
        // Arrange
        var (companyId, customerId, _) = await SeedDataAsync();

        var quotation = await _quotationService.CreateAsync(new CreateQuotationDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            IssueDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Service A", Quantity = 2, UnitPrice = 500m, TaxAmount = 60m },
                new() { ItemId = Guid.NewGuid(), Description = "Service B", Quantity = 1, UnitPrice = 300m, TaxAmount = 18m },
            }
        });
        await _quotationService.SubmitAsync(quotation.Id);

        var salesOrder = await _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id);
        await _salesOrderService.SubmitAsync(salesOrder.Id);

        // Act
        var invoice = await _conversionService.ConvertSalesOrderToSalesInvoiceAsync(salesOrder.Id);

        // Assert
        invoice.ShouldNotBeNull();
        invoice.InvoiceNumber.ShouldStartWith("SI-");
        invoice.CustomerId.ShouldBe(customerId);
        invoice.Items.Count.ShouldBe(2);
        invoice.NetTotal.ShouldBe(1300m); // 2*500 + 1*300
        invoice.TaxAmount.ShouldBe(78m);  // 60 + 18
        invoice.GrandTotal.ShouldBe(1378m);
        invoice.Status.ShouldBe("Draft");
    }

    [Fact]
    public async Task Should_Prevent_Double_Conversion_Of_Quotation()
    {
        // Arrange
        var (companyId, customerId, _) = await SeedDataAsync();

        var quotation = await _quotationService.CreateAsync(new CreateQuotationDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            IssueDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Item", Quantity = 1, UnitPrice = 100m }
            }
        });
        await _quotationService.SubmitAsync(quotation.Id);

        // First conversion succeeds
        await _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id);

        // Act & Assert: second conversion should fail
        await Assert.ThrowsAsync<Volo.Abp.BusinessException>(
            () => _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id));
    }

    [Fact]
    public async Task Should_Convert_SalesOrder_To_DeliveryNote()
    {
        // Arrange
        var (companyId, customerId, warehouseId) = await SeedDataAsync();

        var salesOrder = await _salesOrderService.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            OrderDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Product X", Quantity = 10, UnitPrice = 50m, TaxAmount = 30m, WarehouseId = warehouseId }
            }
        });
        await _salesOrderService.SubmitAsync(salesOrder.Id);

        // Act
        var deliveryNote = await _conversionService.ConvertSalesOrderToDeliveryNoteAsync(salesOrder.Id);

        // Assert
        deliveryNote.ShouldNotBeNull();
        deliveryNote.DeliveryNumber.ShouldStartWith("DN-");
        deliveryNote.CustomerId.ShouldBe(customerId);
        deliveryNote.SalesOrderId.ShouldBe(salesOrder.Id);
        deliveryNote.Items.Count.ShouldBe(1);
        deliveryNote.Items[0].Quantity.ShouldBe(10);
        deliveryNote.Status.ShouldBe("Draft");
    }

    [Fact]
    public async Task Should_Prevent_Over_Delivery_When_Selected_Items_Have_Duplicates()
    {
        // Arrange
        var (companyId, customerId, warehouseId) = await SeedDataAsync();

        var salesOrder = await _salesOrderService.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            OrderDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Product Y", Quantity = 5, UnitPrice = 50m, WarehouseId = warehouseId }
            }
        });
        await _salesOrderService.SubmitAsync(salesOrder.Id);

        var soItem = salesOrder.Items[0];

        // Act: Pass duplicate selected items each requesting 5 units (total 10 units requested for a 5 unit order)
        var selected = new System.Collections.Generic.List<PartialDeliveryItemDto>
        {
            new() { SalesOrderItemId = soItem.Id, Quantity = 5, WarehouseId = warehouseId },
            new() { SalesOrderItemId = soItem.Id, Quantity = 5, WarehouseId = warehouseId }
        };

        var deliveryNote = await _conversionService.ConvertSalesOrderToDeliveryNoteAsync(salesOrder.Id, selected);

        // Assert: only 1 row created, capped at 5 units (cannot map duplicate rows exceeding pending qty)
        deliveryNote.Items.Count.ShouldBe(1);
        deliveryNote.Items[0].Quantity.ShouldBe(5);
    }

    [Fact]
    public async Task Should_Prevent_Duplicate_Conversion_To_SalesInvoice_When_Draft_Invoice_Covers_Full_Qty()
    {
        // Arrange
        var (companyId, customerId, warehouseId) = await SeedDataAsync();

        var salesOrder = await _salesOrderService.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            OrderDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Widget Z", Quantity = 10, UnitPrice = 100m, WarehouseId = warehouseId }
            }
        });
        await _salesOrderService.SubmitAsync(salesOrder.Id);

        // First conversion creates a draft invoice covering 10 units
        var firstInvoice = await _conversionService.ConvertSalesOrderToSalesInvoiceAsync(salesOrder.Id);
        firstInvoice.Status.ShouldBe("Draft");

        // Act & Assert: second conversion should detect draft invoice and reject duplicate conversion
        await Assert.ThrowsAsync<Volo.Abp.BusinessException>(
            () => _conversionService.ConvertSalesOrderToSalesInvoiceAsync(salesOrder.Id));
    }

    [Fact]
    public async Task Should_Convert_SalesOrder_To_MaterialRequest_And_Link_SalesOrderItem()
    {
        // Arrange
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        await _seriesRepository.InsertAsync(
            new DocumentSeries(Guid.NewGuid(), companyId, "MRS", "MR", "MR-"), autoSave: true);

        var salesOrder = await _salesOrderService.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            OrderDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Widget MR", Quantity = 8, UnitPrice = 120m, WarehouseId = warehouseId }
            }
        });
        await _salesOrderService.SubmitAsync(salesOrder.Id);

        // Act: Convert SO to MR
        var mrId = await _conversionService.ConvertSalesOrderToMaterialRequestAsync(salesOrder.Id);

        // Assert
        mrId.ShouldNotBe(Guid.Empty);
        var mrRepo = GetRequiredService<IRepository<Purchasing.Entities.MaterialRequest, Guid>>();
        var mr = await mrRepo.GetAsync(mrId);
        mr.Items.Count.ShouldBe(1);
        mr.Items[0].SalesOrderId.ShouldBe(salesOrder.Id);
        mr.Items[0].SalesOrderItemId.ShouldBe(salesOrder.Items[0].Id);
        mr.Items[0].Quantity.ShouldBe(8);
        mr.Items[0].ConversionFactor.ShouldBe(1m);

        // Submit MR to update SalesOrderItem.RequestedQty
        var mrAppService = GetRequiredService<Purchasing.IMaterialRequestAppService>();
        await mrAppService.SubmitAsync(mrId);

        // Second conversion should throw because RequestedQty covers PendingDeliveryQty
        await Assert.ThrowsAsync<Volo.Abp.BusinessException>(
            () => _conversionService.ConvertSalesOrderToMaterialRequestAsync(salesOrder.Id));
    }

    [Fact]
    public async Task Should_Convert_DeliveryNote_With_Returned_Qty_Correctly()
    {
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        var dnRepo = GetRequiredService<IRepository<DeliveryNote, Guid>>();

        var dn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-CONV-001", DateTime.Today);
        dn.AddItem(Guid.NewGuid(), "Item Return Conv", 10m, 100m, 0m);
        dn.Submit();

        // 4 units returned
        dn.Items[0].ReturnedQty = 4m;
        await dnRepo.InsertAsync(dn, autoSave: true);

        // Act: Convert DN to SI
        var si = await _conversionService.ConvertDeliveryNoteToSalesInvoiceAsync(dn.Id);

        // Assert: invoice only bills the unreturned 6 units (10 - 4)
        si.Items.Count.ShouldBe(1);
        si.Items[0].Quantity.ShouldBe(6m);
    }

    [Fact]
    public async Task Should_Reject_Conversion_When_DeliveryNote_Fully_Returned()
    {
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        var dnRepo = GetRequiredService<IRepository<DeliveryNote, Guid>>();

        var dn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-CONV-002", DateTime.Today);
        dn.AddItem(Guid.NewGuid(), "Item Return Conv Full", 5m, 100m, 0m);
        dn.Submit();

        // All 5 units returned
        dn.Items[0].ReturnedQty = 5m;
        await dnRepo.InsertAsync(dn, autoSave: true);

        // Act & Assert: conversion fails because all items returned
        var ex = await Assert.ThrowsAsync<Volo.Abp.BusinessException>(
            () => _conversionService.ConvertDeliveryNoteToSalesInvoiceAsync(dn.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.DocumentAlreadyConverted);
    }

    private async Task<QuotationDto> CreateSubmittedAlternativeQuotationAsync()
    {
        var (companyId, customerId, _) = await SeedDataAsync();
        var quotation = await _quotationService.CreateAsync(new CreateQuotationDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            IssueDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Primary", Quantity = 1, UnitPrice = 100m },
                new() { ItemId = Guid.NewGuid(), Description = "Alternative", Quantity = 1, UnitPrice = 90m, IsAlternative = true },
            }
        });
        await _quotationService.SubmitAsync(quotation.Id);
        return await _quotationService.GetAsync(quotation.Id);
    }

    [Fact]
    public async Task Should_Skip_Alternative_Items_By_Default()
    {
        var quotation = await CreateSubmittedAlternativeQuotationAsync();
        quotation.NetTotal.ShouldBe(100m);

        var salesOrder = await _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id);

        salesOrder.Items.Count.ShouldBe(1);
        salesOrder.Items[0].Description.ShouldBe("Primary");
    }

    [Fact]
    public async Task Should_Order_Selected_Alternative_Item()
    {
        var quotation = await CreateSubmittedAlternativeQuotationAsync();
        var alternativeId = quotation.Items.Single(i => i.IsAlternative).Id;

        var salesOrder = await _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id, new List<Guid> { alternativeId });

        salesOrder.Items.Count.ShouldBe(1);
        salesOrder.Items[0].Description.ShouldBe("Alternative");
    }

    [Fact]
    public async Task Should_Reject_Selecting_Two_Items_Of_One_Alternatives_Set()
    {
        var quotation = await CreateSubmittedAlternativeQuotationAsync();

        await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
            _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id, quotation.Items.Select(i => i.Id).ToList()));
    }

    [Fact]
    public async Task Should_Auto_Fill_Addresses_From_Customer_Master_On_Quotation_Conversion()
    {
        // Per ERPNext PR #59336: quotation conversion to sales order auto-populates billing and shipping addresses
        var (companyId, customerId, _) = await SeedDataAsync();
        var addressRepo = GetRequiredService<IRepository<Core.Entities.Address, Guid>>();
        var billing = await addressRepo.InsertAsync(
            new Core.Entities.Address(Guid.NewGuid(), "Cust Billing", "Customer", customerId, "123 Main St", "Malaysia")
            {
                IsPrimaryAddress = true,
                AddressType = "Billing"
            }, autoSave: true);

        var quotation = await _quotationService.CreateAsync(new CreateQuotationDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            IssueDate = DateTime.Today,
            Items = new List<CreateQuotationItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Description = "Widget", Quantity = 1, UnitPrice = 100m }
            }
        });
        await _quotationService.SubmitAsync(quotation.Id);

        var salesOrderDto = await _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id);

        var soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
        var so = await soRepo.GetAsync(salesOrderDto.Id);
        so.BillingAddressId.ShouldBe(billing.Id);
    }

    [Fact]
    public async Task Should_Allow_Over_Delivery_When_Sales_Order_Fully_Delivered_And_Allowance_Configured()
    {
        // Per ERPNext PR #60140: honour over delivery allowance when Sales Order is fully delivered
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        var company = await _companyRepository.GetAsync(companyId);
        company.OverDeliveryReceiptAllowance = 50m;
        await _companyRepository.UpdateAsync(company, autoSave: true);

        var uomRepo = GetRequiredService<IRepository<Uom, Guid>>();
        await uomRepo.InsertAsync(new Uom(Guid.NewGuid(), "Box") { MustBeWholeNumber = true }, autoSave: true);

        var salesOrder = await _salesOrderService.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            OrderDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Whole UOM Item", Quantity = 3, Uom = "Box", UnitPrice = 100m, WarehouseId = warehouseId }
            }
        });
        await _salesOrderService.SubmitAsync(salesOrder.Id);

        // Mark SO line as fully delivered (3/3 delivered, PerDelivered = 100%)
        var so = await _salesOrderRepository.GetAsync(salesOrder.Id);
        var soItemRepo = GetRequiredService<IRepository<SalesOrderItem, Guid>>();
        var soItem = so.Items[0];
        soItem.DeliveredQty = 3;
        await soItemRepo.UpdateAsync(soItem, autoSave: true);

        // Act: map Delivery Note without explicit selection
        var deliveryNote = await _conversionService.ConvertSalesOrderToDeliveryNoteAsync(salesOrder.Id);

        // Assert: 3 * 1.5 = 4.5 floored to 4 max allowed, 4 - 3 delivered = 1 deliverable qty
        deliveryNote.ShouldNotBeNull();
        deliveryNote.Items.Count.ShouldBe(1);
        deliveryNote.Items[0].Quantity.ShouldBe(1);
    }

    [Fact]
    public async Task Should_Allow_Over_Delivery_For_Explicitly_Selected_Fully_Delivered_Row()
    {
        // Per ERPNext PR #60140: partially delivered order allows over-delivery for explicitly selected rows
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        var company = await _companyRepository.GetAsync(companyId);
        company.OverDeliveryReceiptAllowance = 50m;
        await _companyRepository.UpdateAsync(company, autoSave: true);

        var salesOrder = await _salesOrderService.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            OrderDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Item A", Quantity = 10, UnitPrice = 50m, WarehouseId = warehouseId },
                new() { ItemId = Guid.NewGuid(), Description = "Item B", Quantity = 10, UnitPrice = 50m, WarehouseId = warehouseId }
            }
        });
        await _salesOrderService.SubmitAsync(salesOrder.Id);

        // Deliver Row A completely (10/10), Row B untouched (0/10) -> PerDelivered = 50% (< 100%)
        var so = await _salesOrderRepository.GetAsync(salesOrder.Id);
        var soItemRepo = GetRequiredService<IRepository<SalesOrderItem, Guid>>();
        var itemA = so.Items.First(i => i.Description == "Item A");
        var itemB = so.Items.First(i => i.Description == "Item B");
        itemA.DeliveredQty = 10;
        await soItemRepo.UpdateAsync(itemA, autoSave: true);

        var rowAId = itemA.Id;
        var rowBId = itemB.Id;

        // Default mapping without selection should only map pending Row B (qty 10), omitting Row A
        var defaultDn = await _conversionService.ConvertSalesOrderToDeliveryNoteAsync(salesOrder.Id);
        defaultDn.Items.Count.ShouldBe(1);
        defaultDn.Items[0].Quantity.ShouldBe(10);
        defaultDn.Items[0].Description.ShouldBe("Item B");

        // Explicitly selected mapping with Row A (requesting 5 within 50% allowance: 15 - 10 = 5) and Row B (requesting 10)
        var selected = new List<PartialDeliveryItemDto>
        {
            new() { SalesOrderItemId = rowAId, Quantity = 5, WarehouseId = warehouseId },
            new() { SalesOrderItemId = rowBId, Quantity = 10, WarehouseId = warehouseId }
        };

        var selectedDn = await _conversionService.ConvertSalesOrderToDeliveryNoteAsync(salesOrder.Id, selected);
        selectedDn.Items.Count.ShouldBe(2);
        selectedDn.Items.First(i => i.Description == "Item A").Quantity.ShouldBe(5);
        selectedDn.Items.First(i => i.Description == "Item B").Quantity.ShouldBe(10);
    }

    [Fact]
    public async Task Should_Disallow_Over_Delivery_When_Allowance_Is_Zero()
    {
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        var company = await _companyRepository.GetAsync(companyId);
        company.OverDeliveryReceiptAllowance = 0m;
        await _companyRepository.UpdateAsync(company, autoSave: true);

        var salesOrder = await _salesOrderService.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            OrderDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = Guid.NewGuid(), Description = "Product Z", Quantity = 5, UnitPrice = 50m, WarehouseId = warehouseId }
            }
        });
        await _salesOrderService.SubmitAsync(salesOrder.Id);

        var so = await _salesOrderRepository.GetAsync(salesOrder.Id);
        var soItemRepo = GetRequiredService<IRepository<SalesOrderItem, Guid>>();
        var soItem = so.Items[0];
        soItem.DeliveredQty = 5;
        await soItemRepo.UpdateAsync(soItem, autoSave: true);

        // Attempting to convert fully delivered order with 0% allowance should throw DocumentAlreadyConverted
        await Should.ThrowAsync<Volo.Abp.BusinessException>(async () =>
        {
            await _conversionService.ConvertSalesOrderToDeliveryNoteAsync(salesOrder.Id);
        });
    }

    [Fact]
    public async Task Should_Create_PurchaseOrders_From_SalesOrder_Decomposing_Bundles_By_Supplier()
    {
        // Arrange (Per ERPNext PR #61966 / commit a26ae5639f & 901eddb0b9)
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        var supplierRepo = GetRequiredService<IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>();
        var bundleRepo = GetRequiredService<IRepository<ProductBundle, Guid>>();
        var poRepo = GetRequiredService<IRepository<MyERP.Purchasing.Entities.PurchaseOrder, Guid>>();

        var supplierA = await supplierRepo.InsertAsync(new MyERP.Purchasing.Entities.Supplier(Guid.NewGuid(), companyId, "Supplier A"), autoSave: true);
        var supplierB = await supplierRepo.InsertAsync(new MyERP.Purchasing.Entities.Supplier(Guid.NewGuid(), companyId, "Supplier B"), autoSave: true);

        var bundleItemA = Guid.NewGuid();
        var compA = Guid.NewGuid();
        var bundleA = new ProductBundle(Guid.NewGuid(), bundleItemA);
        bundleA.AddItem(compA, 2m, "Component A", "Nos");
        await bundleRepo.InsertAsync(bundleA, autoSave: true);

        var bundleItemB = Guid.NewGuid();
        var compB = Guid.NewGuid();
        var bundleB = new ProductBundle(Guid.NewGuid(), bundleItemB);
        bundleB.AddItem(compB, 3m, "Component B", "Nos");
        await bundleRepo.InsertAsync(bundleB, autoSave: true);

        var normalItem = Guid.NewGuid();

        var salesOrder = await _salesOrderService.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            OrderDate = DateTime.Today,
            Items = new()
            {
                new() { ItemId = bundleItemA, Description = "Bundle A", Quantity = 2, UnitPrice = 100m, WarehouseId = warehouseId },
                new() { ItemId = bundleItemB, Description = "Bundle B", Quantity = 1, UnitPrice = 150m, WarehouseId = warehouseId },
                new() { ItemId = normalItem, Description = "Normal Item", Quantity = 5, UnitPrice = 20m, WarehouseId = warehouseId }
            }
        });
        await _salesOrderService.SubmitAsync(salesOrder.Id);

        var so = await _salesOrderRepository.GetAsync(salesOrder.Id);
        var soItemBundleA = so.Items.First(i => i.ItemId == bundleItemA);
        var soItemBundleB = so.Items.First(i => i.ItemId == bundleItemB);
        var soItemNormal = so.Items.First(i => i.ItemId == normalItem);

        // Act: Map Bundle A and Normal Item to Supplier A; Bundle B to Supplier B
        var selections = new List<SalesOrderPurchaseItemSelectionDto>
        {
            new() { SalesOrderItemId = soItemBundleA.Id, SupplierId = supplierA.Id },
            new() { SalesOrderItemId = soItemNormal.Id, SupplierId = supplierA.Id },
            new() { SalesOrderItemId = soItemBundleB.Id, SupplierId = supplierB.Id }
        };

        var poIds = await _conversionService.ConvertSalesOrderToPurchaseOrdersAsync(salesOrder.Id, selections);

        // Assert: 2 Purchase Orders created (one per supplier)
        poIds.Count.ShouldBe(2);

        await WithUnitOfWorkAsync(async () =>
        {
            var currentPoRepo = GetRequiredService<IRepository<MyERP.Purchasing.Entities.PurchaseOrder, Guid>>();
            var poQueryable = await currentPoRepo.WithDetailsAsync(p => p.Items);
            var allPos = poQueryable.Where(p => poIds.Contains(p.Id)).ToList();
            var poA = allPos.First(p => p.SupplierId == supplierA.Id);
            var poB = allPos.First(p => p.SupplierId == supplierB.Id);

            // Supplier A: Component A (qty 2 * 2 = 4) and Normal Item (qty 5)
            poA.Items.Count.ShouldBe(2);
            var poAComp = poA.Items.First(i => i.ItemId == compA);
            poAComp.Quantity.ShouldBe(4m);
            var poANormal = poA.Items.First(i => i.ItemId == normalItem);
            poANormal.Quantity.ShouldBe(5m);

            // Supplier B: Component B (qty 1 * 3 = 3)
            poB.Items.Count.ShouldBe(1);
            var poBComp = poB.Items.First(i => i.ItemId == compB);
            poBComp.Quantity.ShouldBe(3m);
        });
    }

    [Fact]
    public async Task ConvertQuotationToSalesInvoiceAsync_Valid_Creates_Invoice()
    {
        var (companyId, customerId, _) = await SeedDataAsync();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "Q-SI-ITEM-1", "Quotation SI Item", ItemType.Goods) { MaintainStock = false }, autoSave: true);

        var qtn = await _quotationService.CreateAsync(new CreateQuotationDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            IssueDate = DateTime.UtcNow.Date,
            Items = new List<CreateQuotationItemDto>
            {
                new() { ItemId = item.Id, Description = "Item 1", Quantity = 5m, UnitPrice = 120m, Uom = "Unit" }
            }
        });
        await _quotationService.SubmitAsync(qtn.Id);

        var invoiceDto = await _conversionService.ConvertQuotationToSalesInvoiceAsync(qtn.Id);
        invoiceDto.ShouldNotBeNull();
        invoiceDto.CustomerId.ShouldBe(customerId);
        invoiceDto.CompanyId.ShouldBe(companyId);
        invoiceDto.Items.Count.ShouldBe(1);
        invoiceDto.Items[0].Quantity.ShouldBe(5m);
        invoiceDto.Items[0].UnitPrice.ShouldBe(120m);
    }

    [Fact]
    public async Task ConvertQuotationToSalesInvoiceAsync_LostOrExpired_Throws()
    {
        var (companyId, customerId, _) = await SeedDataAsync();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "Q-SI-ITEM-2", "Quotation SI Item 2", ItemType.Goods) { MaintainStock = false }, autoSave: true);

        var qtn = await _quotationService.CreateAsync(new CreateQuotationDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            IssueDate = DateTime.UtcNow.Date,
            Items = new List<CreateQuotationItemDto>
            {
                new() { ItemId = item.Id, Description = "Item 2", Quantity = 2m, UnitPrice = 50m, Uom = "Unit" }
            }
        });
        await _quotationService.SubmitAsync(qtn.Id);

        // Mark lost with valid reason
        var reasonRepo = GetRequiredService<IRepository<QuotationLostReason, Guid>>();
        var reason = await reasonRepo.InsertAsync(new QuotationLostReason(Guid.NewGuid(), "Price too high"), autoSave: true);
        await _quotationService.MarkLostAsync(qtn.Id, new MarkQuotationLostDto { LostReasonIds = new List<Guid> { reason.Id } });

        var ex = await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
            _conversionService.ConvertQuotationToSalesInvoiceAsync(qtn.Id));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Lost");
    }

    [Fact]
    public async Task MakeDeliveryNoteReturnAsync_CreatesReturnWithNegativeQty_AndDropsAlreadyReturnedQty()
    {
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var dnRepo = GetRequiredService<IRepository<DeliveryNote, Guid>>();

        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "ITEM-RET-1", "Return Test Item", ItemType.Goods) { MaintainStock = true }, autoSave: true);

        var originalDn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-ORIG-100", DateTime.UtcNow.Date);
        originalDn.AddItem(item.Id, "Item 1", 10m, 50m, 0m);
        originalDn.Submit();
        await dnRepo.InsertAsync(originalDn, autoSave: true);

        // First return: 10 units pending
        var ret1 = await _conversionService.MakeDeliveryNoteReturnAsync(originalDn.Id);
        ret1.ShouldNotBeNull();
        ret1.IsReturn.ShouldBeTrue();
        ret1.ReturnAgainstId.ShouldBe(originalDn.Id);
        ret1.Items.Count.ShouldBe(1);
        ret1.Items[0].Quantity.ShouldBe(-10m);

        // Adjust ret1 to return only 4 and submit it
        var ret1Entity = await dnRepo.GetAsync(ret1.Id, includeDetails: true);
        var dnItemRepo = GetRequiredService<IRepository<DeliveryNoteItem, Guid>>();
        var dnItem = ret1Entity.Items[0];
        dnItem.Quantity = -4m;
        await dnItemRepo.UpdateAsync(dnItem, autoSave: true);

        ret1Entity.Submit();
        await dnRepo.UpdateAsync(ret1Entity, autoSave: true);

        // Second return: remaining should be -6 (10 - 4)
        var ret2 = await _conversionService.MakeDeliveryNoteReturnAsync(originalDn.Id);
        ret2.ShouldNotBeNull();
        ret2.Items.Count.ShouldBe(1);
        ret2.Items[0].Quantity.ShouldBe(-6m);
    }

    [Fact]
    public async Task MakeSalesInvoiceReturnAsync_CreatesCreditNoteWithNegativeQty()
    {
        var (companyId, customerId, _) = await SeedDataAsync();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();

        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "ITEM-SI-RET", "Return SI Item", ItemType.Goods) { MaintainStock = false }, autoSave: true);

        var originalSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-ORIG-100", DateTime.UtcNow.Date);
        originalSi.AddItem(item.Id, "Item SI", 5m, 100m, 0m);
        originalSi.Submit();
        await siRepo.InsertAsync(originalSi, autoSave: true);

        var creditNote = await _conversionService.MakeSalesInvoiceReturnAsync(originalSi.Id);
        creditNote.ShouldNotBeNull();
        creditNote.IsReturn.ShouldBeTrue();
        creditNote.ReturnAgainstId.ShouldBe(originalSi.Id);
        creditNote.Items.Count.ShouldBe(1);
        creditNote.Items[0].Quantity.ShouldBe(-5m);
        creditNote.Items[0].UnitPrice.ShouldBe(100m);
    }

    [Fact]
    public async Task Quotation_WithBlanketOrder_ValidatesPartyAndCarriesToSalesOrder()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (companyId, customerId, _) = await SeedDataAsync();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var boRepo = GetRequiredService<IRepository<BlanketOrder, Guid>>();

            var otherCustomer = await _customerRepository.InsertAsync(
                new Customer(Guid.NewGuid(), companyId, "Other Customer"), autoSave: true);
            var item = await itemRepo.InsertAsync(
                new Item(Guid.NewGuid(), companyId, "ITEM-BO-QTN", "Blanket Item", ItemType.Goods) { MaintainStock = false }, autoSave: true);

            var bo = new BlanketOrder(
                Guid.NewGuid(), companyId, "BO-QTN-01", "Selling", customerId,
                DateTime.Today.AddDays(-5), DateTime.Today.AddDays(30));
            bo.AddItem(item.Id, 50m, 120m, item.ItemName);
            bo.Submit();
            await boRepo.InsertAsync(bo, autoSave: true);

            // Wrong customer cannot use another customer's Blanket Order on Quotation
            await Should.ThrowAsync<Volo.Abp.BusinessException>(() =>
                _quotationService.CreateAsync(new CreateQuotationDto
                {
                    CompanyId = companyId,
                    CustomerId = otherCustomer.Id,
                    IssueDate = DateTime.Today,
                    Items = new()
                    {
                        new() { ItemId = item.Id, Description = "Blanket Item", Quantity = 10m, UnitPrice = 120m, BlanketOrderId = bo.Id }
                    }
                }));

            // Valid customer quotation carries BlanketOrderId without deducting BlanketOrder OrderedQty
            var quotation = await _quotationService.CreateAsync(new CreateQuotationDto
            {
                CompanyId = companyId,
                CustomerId = customerId,
                IssueDate = DateTime.Today,
                Items = new()
                {
                    new() { ItemId = item.Id, Description = "Blanket Item", Quantity = 10m, UnitPrice = 120m, BlanketOrderId = bo.Id }
                }
            });
            quotation.Items[0].BlanketOrderId.ShouldBe(bo.Id);
            await _quotationService.SubmitAsync(quotation.Id);

            var boAfterQtn = await boRepo.GetAsync(bo.Id);
            boAfterQtn.Items[0].OrderedQty.ShouldBe(0m);

            // Converting to Sales Order carries BlanketOrderId
            var so = await _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id);
            so.Items[0].BlanketOrderId.ShouldBe(bo.Id);
        });
    }

    [Fact]
    public async Task ConvertSalesOrderToPurchaseOrdersAsync_OverdueSalesOrder_ClampsScheduleDateToToday()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (companyId, customerId, warehouseId) = await SeedDataAsync();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var supplierRepo = GetRequiredService<IRepository<Purchasing.Entities.Supplier, Guid>>();
            var poRepo = GetRequiredService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();

            var supplier = await supplierRepo.InsertAsync(
                new Purchasing.Entities.Supplier(Guid.NewGuid(), companyId, "Overdue SO Supplier"), autoSave: true);
            var item = await itemRepo.InsertAsync(
                new Item(Guid.NewGuid(), companyId, "ITEM-OVD-SO", "Overdue SO Item", ItemType.Goods) { MaintainStock = true }, autoSave: true);

            var pastOrderDate = DateTime.UtcNow.Date.AddDays(-10);
            var pastDeliveryDate = DateTime.UtcNow.Date.AddDays(-3);
            var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-OVD-1", pastOrderDate)
            {
                DeliveryDate = pastDeliveryDate
            };
            so.AddItem(item.Id, "Overdue SO Item", 5m, 100m, 0m, "Unit", pastDeliveryDate);
            so.Items[0].WarehouseId = warehouseId;
            so.Submit();
            await _salesOrderRepository.InsertAsync(so, autoSave: true);

            var poIds = await _conversionService.ConvertSalesOrderToPurchaseOrdersAsync(
                so.Id,
                new List<SalesOrderPurchaseItemSelectionDto>
                {
                    new()
                    {
                        SalesOrderItemId = so.Items[0].Id,
                        SupplierId = supplier.Id,
                    }
                });

            poIds.Count.ShouldBe(1);
            var po = await poRepo.GetAsync(poIds[0]);
            po.Items[0].ExpectedDeliveryDate.ShouldNotBeNull();
            po.Items[0].ExpectedDeliveryDate!.Value.Date.ShouldBeGreaterThanOrEqualTo(DateTime.UtcNow.Date);
        });
    }

    [Fact]
    public async Task ConvertSalesOrderToMaterialRequest_DecomposesInactiveStampedBundleComponents_PR72325()
    {
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        await _seriesRepository.InsertAsync(
            new DocumentSeries(Guid.NewGuid(), companyId, "MRS-BND", "MR", "MR-"), autoSave: true);
        await WithUnitOfWorkAsync(async () =>
        {
            var bundleRepo = GetRequiredService<IRepository<ProductBundle, Guid>>();
            var mrRepo = GetRequiredService<IRepository<Purchasing.Entities.MaterialRequest, Guid>>();

            var parentBundleItemId = Guid.NewGuid();
            var compAId = Guid.NewGuid();
            var compBId = Guid.NewGuid();

            var bundle = new ProductBundle(Guid.NewGuid(), parentBundleItemId)
            {
                ItemName = "Legacy Bundle",
                IsActive = false,
                IsDisabled = true,
            };
            bundle.AddItem(compAId, qty: 2m, itemName: "Component A", uom: "Nos");
            bundle.AddItem(compBId, qty: 3m, itemName: "Component B", uom: "Nos");
            await bundleRepo.InsertAsync(bundle, autoSave: true);

            var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-BND-MR-1", DateTime.UtcNow.Date);
            so.AddItem(parentBundleItemId, "Legacy Bundle", 4m, 200m, 0m, "Set", productBundleId: bundle.Id);
            so.Items[0].WarehouseId = warehouseId;
            so.Submit();
            await _salesOrderRepository.InsertAsync(so, autoSave: true);

            var mrId = await _conversionService.ConvertSalesOrderToMaterialRequestAsync(so.Id);
            var mr = await mrRepo.GetAsync(mrId);

            mr.Items.Count.ShouldBe(2);
            mr.Items.ShouldContain(i => i.ItemId == compAId && i.Quantity == 8m);
            mr.Items.ShouldContain(i => i.ItemId == compBId && i.Quantity == 12m);
            mr.Items.ShouldNotContain(i => i.ItemId == parentBundleItemId);
        });
    }

    [Fact]
    public async Task MakeSalesInvoiceReturnAsync_PreservesDimensionsLhdnAndItemTaxMetadata()
    {
        var (companyId, customerId, _) = await SeedDataAsync();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();

        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "ITEM-SI-META", "LHDN Item", ItemType.Goods) { MaintainStock = false }, autoSave: true);
        var costCenterId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var dnId = Guid.NewGuid();
        var taxCategoryId = Guid.NewGuid();

        var originalSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-META-100", DateTime.Today)
        {
            CostCenterId = costCenterId,
            ProjectId = projectId,
            DeliveryNoteId = dnId,
            BuyerTin = "C5555666677",
            IsSubmitToLhdn = true,
        };
        originalSi.AddItem(item.Id, "LHDN Item", 3m, 100m, 10m);
        originalSi.Items[0].TaxCategoryId = taxCategoryId;
        originalSi.Items[0].ClassificationCode = "022";
        originalSi.Submit();
        await siRepo.InsertAsync(originalSi, autoSave: true);

        var creditNoteDto = await _conversionService.MakeSalesInvoiceReturnAsync(originalSi.Id);
        await WithUnitOfWorkAsync(async () =>
        {
            var cn = await siRepo.GetAsync(creditNoteDto.Id, includeDetails: true);
            cn.EInvoiceDocType.ShouldBe(EInvoiceDocumentType.CreditNote);
            cn.CostCenterId.ShouldBe(costCenterId);
            cn.ProjectId.ShouldBe(projectId);
            cn.DeliveryNoteId.ShouldBe(dnId);
            cn.BuyerTin.ShouldBe("C5555666677");
            cn.IsSubmitToLhdn.ShouldBeTrue();
            cn.Items.Single().TaxCategoryId.ShouldBe(taxCategoryId);
            cn.Items.Single().ClassificationCode.ShouldBe("022");
            cn.Items.Single().TaxAmount.ShouldBe(-10m);
        });
    }

    [Fact]
    public async Task MakeDeliveryNoteReturnAsync_PreservesFxAddressesPickListAndExcludesPriorReturnedSerials()
    {
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var dnRepo = GetRequiredService<IRepository<DeliveryNote, Guid>>();
        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "ITEM-DN-RET-META", "Serialized Item", ItemType.Goods) { MaintainStock = true }, autoSave: true);

        var serial1 = Guid.NewGuid();
        var serial2 = Guid.NewGuid();
        var billingAddrId = Guid.NewGuid();
        var shippingAddrId = Guid.NewGuid();
        var pickListId = Guid.NewGuid();
        var pickListItemId = Guid.NewGuid();

        var origDn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-META-001", DateTime.Today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            BillingAddressId = billingAddrId,
            ShippingAddressId = shippingAddrId,
            ShippingAddress = "123 Export Way",
            PickListId = pickListId,
        };
        origDn.AddItem(item.Id, "Serialized A", 2m, 100m, 10m);
        origDn.Items[0].SerialNoId = serial1;
        origDn.Items[0].PickListItemId = pickListItemId;
        origDn.AddItem(item.Id, "Serialized B", 1m, 100m, 5m);
        origDn.Items[1].SerialNoId = serial2;
        origDn.Submit();
        await dnRepo.InsertAsync(origDn, autoSave: true);

        // Prior partial return already returned serial1 (1 of 2 units on row 0)
        var priorRet = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-META-RET-0", DateTime.Today)
        {
            IsReturn = true,
            ReturnAgainstId = origDn.Id,
        };
        priorRet.AddItem(item.Id, "Serialized A", -1m, 100m, -5m);
        priorRet.Items[0].SerialNoId = serial1;
        priorRet.Items[0].OriginalDeliveryNoteItemId = origDn.Items[0].Id;
        priorRet.Submit();
        await dnRepo.InsertAsync(priorRet, autoSave: true);

        var returnDto = await _conversionService.MakeDeliveryNoteReturnAsync(origDn.Id);
        await WithUnitOfWorkAsync(async () =>
        {
            var retDn = await dnRepo.GetAsync(returnDto.Id, includeDetails: true);
            retDn.CurrencyCode.ShouldBe("USD");
            retDn.ExchangeRate.ShouldBe(4.5m);
            retDn.BillingAddressId.ShouldBe(billingAddrId);
            retDn.ShippingAddressId.ShouldBe(shippingAddrId);
            retDn.ShippingAddress.ShouldBe("123 Export Way");
            retDn.PickListId.ShouldBe(pickListId);

            retDn.Items.Count.ShouldBe(2);
            // Row 0 had serial1 returned earlier -> serial1 must NOT be reassigned
            retDn.Items[0].Quantity.ShouldBe(-1m);
            retDn.Items[0].SerialNoId.ShouldBeNull();
            retDn.Items[0].PickListItemId.ShouldBe(pickListItemId);
            retDn.Items[0].TaxAmount.ShouldBe(-5m);
            // Row 1 still has unreturned serial2
            retDn.Items[1].Quantity.ShouldBe(-1m);
            retDn.Items[1].SerialNoId.ShouldBe(serial2);
        });
    }

    [Fact]
    public async Task ConvertSalesOrder_PreservesExchangeRateDimensionsAddressesAndTermsAcrossDnAndSi()
    {
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var dnRepo = GetRequiredService<IRepository<DeliveryNote, Guid>>();
        var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();

        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "ITEM-SO-FX-META", "Export Unit", ItemType.Goods) { MaintainStock = true }, autoSave: true);
        var costCenterId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var priceListId = Guid.NewGuid();
        var billingAddrId = Guid.NewGuid();
        var shippingAddrId = Guid.NewGuid();
        var contactId = Guid.NewGuid();
        var shipContactId = Guid.NewGuid();
        var termsId = Guid.NewGuid();
        var partnerId = Guid.NewGuid();

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-FX-META-001", DateTime.Today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.65m,
            CostCenterId = costCenterId,
            ProjectId = projectId,
            PriceListId = priceListId,
            BillingAddressId = billingAddrId,
            ShippingAddressId = shippingAddrId,
            ContactPersonId = contactId,
            ShippingContactPersonId = shipContactId,
            TermsAndConditionsId = termsId,
            Terms = "Net 30",
            SalesPartnerId = partnerId,
            CommissionRate = 5m,
            CustomerPoNumber = "CUST-PO-465",
        };
        so.AddItem(item.Id, "Export Unit", 4m, 100m, 24m);
        so.Items[0].WarehouseId = warehouseId;
        so.Submit();
        await _salesOrderRepository.InsertAsync(so, autoSave: true);

        // 1) SO -> DN preserves FX, addresses, contacts
        var dnDto = await _conversionService.ConvertSalesOrderToDeliveryNoteAsync(so.Id);
        await WithUnitOfWorkAsync(async () =>
        {
            var dn = await dnRepo.GetAsync(dnDto.Id, includeDetails: true);
            dn.CurrencyCode.ShouldBe("USD");
            dn.ExchangeRate.ShouldBe(4.65m);
            dn.BillingAddressId.ShouldBe(billingAddrId);
            dn.ShippingAddressId.ShouldBe(shippingAddrId);
            dn.ContactPersonId.ShouldBe(contactId);
            dn.ShippingContactPersonId.ShouldBe(shipContactId);

            // Submit DN so we can verify DN -> SI inherits addresses from DN and dimensions/terms from SO
            dn.Submit();
            await dnRepo.UpdateAsync(dn, autoSave: true);
        });

        var dnSiDto = await _conversionService.ConvertDeliveryNoteToSalesInvoiceAsync(dnDto.Id);
        await WithUnitOfWorkAsync(async () =>
        {
            var dnSi = await siRepo.GetAsync(dnSiDto.Id);
            dnSi.CurrencyCode.ShouldBe("USD");
            dnSi.ExchangeRate.ShouldBe(4.65m);
            dnSi.BillingAddressId.ShouldBe(billingAddrId);
            dnSi.ShippingAddressId.ShouldBe(shippingAddrId);
            dnSi.ContactPersonId.ShouldBe(contactId);
            dnSi.ShippingContactPersonId.ShouldBe(shipContactId);
            dnSi.CostCenterId.ShouldBe(costCenterId);
            dnSi.ProjectId.ShouldBe(projectId);
            dnSi.PriceListId.ShouldBe(priceListId);
            dnSi.TermsAndConditionsId.ShouldBe(termsId);
            dnSi.Terms.ShouldBe("Net 30");
            dnSi.CustomerPoNumber.ShouldBe("CUST-PO-465");

            // Clean up draft SI so SO -> SI can run on the same SO
            await siRepo.DeleteAsync(dnSi, autoSave: true);
        });

        // 2) SO -> SI directly preserves FX, dimensions, addresses, terms, partner
        var soSiDto = await _conversionService.ConvertSalesOrderToSalesInvoiceAsync(so.Id);
        await WithUnitOfWorkAsync(async () =>
        {
            var soSi = await siRepo.GetAsync(soSiDto.Id);
            soSi.CurrencyCode.ShouldBe("USD");
            soSi.ExchangeRate.ShouldBe(4.65m);
            soSi.CostCenterId.ShouldBe(costCenterId);
            soSi.ProjectId.ShouldBe(projectId);
            soSi.PriceListId.ShouldBe(priceListId);
            soSi.BillingAddressId.ShouldBe(billingAddrId);
            soSi.ShippingAddressId.ShouldBe(shippingAddrId);
            soSi.ContactPersonId.ShouldBe(contactId);
            soSi.ShippingContactPersonId.ShouldBe(shipContactId);
            soSi.TermsAndConditionsId.ShouldBe(termsId);
            soSi.Terms.ShouldBe("Net 30");
            soSi.SalesPartnerId.ShouldBe(partnerId);
            soSi.CommissionRate.ShouldBe(5m);
        });
    }

    [Fact]
    public async Task ConvertQuotation_PreservesTermsAndUomToSo_AndPopulatesLhdnDefaultsOnSi()
    {
        var (companyId, customerId, warehouseId) = await SeedDataAsync();
        var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var quotationRepo = GetRequiredService<IRepository<Quotation, Guid>>();
        var siRepo = GetRequiredService<IRepository<SalesInvoice, Guid>>();

        var customer = await customerRepo.GetAsync(customerId);
        customer.Tin = "C77788899900";
        await customerRepo.UpdateAsync(customer, autoSave: true);

        var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), companyId, "ITEM-Q-LHDN", "Boxed LHDN Item", ItemType.Goods)
        {
            MaintainStock = true,
            Uom = "Unit",
            LhdnClassificationCode = "022",
        }, autoSave: true);

        var termsId = Guid.NewGuid();
        var quotation = new Quotation(Guid.NewGuid(), companyId, customerId, "QTN-LHDN-001", DateTime.Today)
        {
            TermsAndConditionsId = termsId,
            Terms = "Standard Sales Terms",
            ValidUntil = DateTime.Today.AddDays(15),
        };
        quotation.AddItem(item.Id, "Boxed LHDN Item", 2m, 120m, 14.4m, "Box");
        quotation.Items[0].StockUom = "Unit";
        quotation.Items[0].ConversionFactor = 12m;
        quotation.Submit();
        await quotationRepo.InsertAsync(quotation, autoSave: true);

        // 1) Quotation -> SI populates TermsAndConditionsId, BuyerTin from Customer, ClassificationCode from Item
        var qSiDto = await _conversionService.ConvertQuotationToSalesInvoiceAsync(quotation.Id);
        await WithUnitOfWorkAsync(async () =>
        {
            var qSi = await siRepo.GetAsync(qSiDto.Id, includeDetails: true);
            qSi.TermsAndConditionsId.ShouldBe(termsId);
            qSi.BuyerTin.ShouldBe("C77788899900");
            qSi.Items.Single().ClassificationCode.ShouldBe("022");
            qSi.Items.Single().ConversionFactor.ShouldBe(12m);
        });

        // 2) Quotation -> SO preserves TermsAndConditionsId, StockUom, ConversionFactor
        var soDto = await _conversionService.ConvertQuotationToSalesOrderAsync(quotation.Id);
        await WithUnitOfWorkAsync(async () =>
        {
            var so = await _salesOrderRepository.GetAsync(soDto.Id, includeDetails: true);
            so.TermsAndConditionsId.ShouldBe(termsId);
            so.Items.Single().StockUom.ShouldBe("Unit");
            so.Items.Single().ConversionFactor.ShouldBe(12m);
            so.Items.Single().WarehouseId = warehouseId;
            so.Submit();
            await _salesOrderRepository.UpdateAsync(so, autoSave: true);
        });

        // 3) SO -> SI populates BuyerTin and Item ClassificationCode
        var soSiDto = await _conversionService.ConvertSalesOrderToSalesInvoiceAsync(soDto.Id);
        await WithUnitOfWorkAsync(async () =>
        {
            var soSi = await siRepo.GetAsync(soSiDto.Id, includeDetails: true);
            soSi.BuyerTin.ShouldBe("C77788899900");
            soSi.Items.Single().ClassificationCode.ShouldBe("022");
        });
    }
}
