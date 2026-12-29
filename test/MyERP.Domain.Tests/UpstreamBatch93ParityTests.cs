using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 93:
/// - Asset.ApplyRepairCapitalization syncs header ValueAfterDepreciation from default finance book (ERPNext PR #70631).
/// - AssetAppService.CreateAsync/UpdateAsync requires AvailableForUseDate on save when CalculateDepreciation is enabled (ERPNext PR #70038).
/// - SalesInvoiceTrendsAppService enforces negative sign on return credit notes while converting FX amounts.
/// - PurchaseRegisterAppService.GetItemWiseReportAsync excludes Cancelled Purchase Receipts and enforces ItemCode filter even when item master is missing.
/// </summary>
public class UpstreamBatch93ParityTests
{
    [Fact]
    public void Asset_ApplyRepairCapitalization_SyncsHeaderValueAfterDepreciationFromDefaultFinanceBook_PR70631()
    {
        var companyId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asset = new Asset(assetId, companyId, "AST-REP-SYNC", "CNC Mill", new DateTime(2026, 1, 1), 10000m)
        {
            CalculateDepreciation = true,
            UsefulLifeMonths = 24,
            FrequencyMonths = 12,
            AvailableForUseDate = new DateTime(2026, 1, 1),
        };

        var defaultBook = new AssetDepreciationDetail(
            Guid.NewGuid(), assetId, DepreciationMethod.StraightLine,
            totalDepreciations: 2, frequencyMonths: 12, netPurchaseAmount: 10000m)
        {
            FinanceBookId = null,
            ValueAfterDepreciation = 8000m,
        };
        var taxBook = new AssetDepreciationDetail(
            Guid.NewGuid(), assetId, DepreciationMethod.StraightLine,
            totalDepreciations: 2, frequencyMonths: 12, netPurchaseAmount: 10000m)
        {
            FinanceBookId = Guid.NewGuid(),
            ValueAfterDepreciation = 6500m,
        };
        asset.DepreciationDetails.Add(defaultBook);
        asset.DepreciationDetails.Add(taxBook);

        // Simulate stale header value before capitalized repair
        asset.ValueAfterDepreciation = 10000m;

        asset.ApplyRepairCapitalization(500m, 0);

        defaultBook.ValueAfterDepreciation.ShouldBe(8500m);
        taxBook.ValueAfterDepreciation.ShouldBe(7000m);
        asset.ValueAfterDepreciation.ShouldBe(8500m);
    }

    [Fact]
    public async Task AssetAppService_CreateAndUpdate_RequiresAvailableForUseDateWhenCalculateDepreciationEnabled_PR70038()
    {
        var companyId = Guid.NewGuid();
        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        var catRepo = Substitute.For<IRepository<AssetCategory, Guid>>();
        var actRepo = Substitute.For<IRepository<AssetActivity, Guid>>();
        var locRepo = Substitute.For<IRepository<Location, Guid>>();
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("Asset", companyId, Arg.Any<DateTime?>()).Returns("AST-001");

        var appService = new AssetAppService(
            assetRepo, catRepo, actRepo, locRepo,
            numGen, null!,
            new AssetMapper(), new AssetCategoryMapper());

        var createEx = await Should.ThrowAsync<BusinessException>(() =>
            appService.CreateAsync(new CreateAssetDto
            {
                CompanyId = companyId,
                AssetName = "CNC Lathe",
                PurchaseDate = new DateTime(2026, 1, 10),
                PurchaseAmount = 12000m,
                CalculateDepreciation = true,
                UsefulLifeMonths = 24,
                FrequencyMonths = 12,
                AvailableForUseDate = null,
            }));

        createEx.Code.ShouldBe(MyERPDomainErrorCodes.AssetMissingRequiredField);
        (createEx.Data["fieldName"]?.ToString() ?? string.Empty).ShouldBe("AvailableForUseDate");

        var existingDraft = new Asset(Guid.NewGuid(), companyId, "AST-002", "Forklift", new DateTime(2026, 1, 10), 8000m);
        assetRepo.GetAsync(existingDraft.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(existingDraft));

        var updateEx = await Should.ThrowAsync<BusinessException>(() =>
            appService.UpdateAsync(existingDraft.Id, new UpdateAssetDto
            {
                AssetName = "Forklift",
                PurchaseDate = existingDraft.PurchaseDate,
                PurchaseAmount = existingDraft.PurchaseAmount,
                CalculateDepreciation = true,
                UsefulLifeMonths = 24,
                FrequencyMonths = 12,
                AvailableForUseDate = null,
            }));

        updateEx.Code.ShouldBe(MyERPDomainErrorCodes.AssetMissingRequiredField);
        (updateEx.Data["fieldName"]?.ToString() ?? string.Empty).ShouldBe("AvailableForUseDate");
    }

    [Fact]
    public async Task SalesInvoiceTrendsAppService_NegatesPositiveReturnLinesAndConvertsFx()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 6, 15);

        // 2 units * 100 USD @ 4.5 = 900 MYR
        var saleSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-TREND-1", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        saleSi.AddItem(itemId, "Widget", 2m, 100m, 0m);
        saleSi.Submit();
        saleSi.Post();

        // Legacy return credit note with positive qty/amount: 1 * 100 USD @ 4.5 => must subtract -450 MYR & -1 qty
        var legacyPositiveReturnSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "CN-TREND-1", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        legacyPositiveReturnSi.AddItem(itemId, "Widget", 1m, 100m, 0m);
        legacyPositiveReturnSi.Submit();
        legacyPositiveReturnSi.Post();
        legacyPositiveReturnSi.IsReturn = true;
        legacyPositiveReturnSi.EInvoiceDocType = Sales.EInvoiceDocumentType.CreditNote;

        // Standard negative-qty credit note: -0.5 * 100 USD @ 4.5 => must NOT double-negate (-225 MYR & -0.5 qty)
        var negQtyReturnSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "CN-TREND-2", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            IsReturn = true,
            EInvoiceDocType = Sales.EInvoiceDocumentType.CreditNote,
        };
        negQtyReturnSi.AddItem(itemId, "Widget", -0.5m, 100m, 0m);
        negQtyReturnSi.Submit();
        negQtyReturnSi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { saleSi, legacyPositiveReturnSi, negQtyReturnSi }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Customer(customerId, companyId, "Acme") }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Item(itemId, companyId, "WDG-1", "Widget", ItemType.Goods) }.AsQueryable()));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(new Company(companyId, "MY Co") { CurrencyCode = "MYR" }));

        var svc = new SalesInvoiceTrendsAppService(siRepo, custRepo, itemRepo, fyRepo, compRepo);

        var report = await svc.GetReportAsync(new SalesInvoiceTrendsRequestDto
        {
            CompanyId = companyId,
            Period = "Yearly",
            BasedOn = "Item",
            IncludeReturns = true,
            FromDate = new DateTime(2026, 1, 1),
            ToDate = new DateTime(2026, 12, 31),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].TotalQty.ShouldBe(0.5m);
        report.Rows[0].TotalAmount.ShouldBe(225m);
        report.TotalRow.TotalQty.ShouldBe(0.5m);
        report.TotalRow.TotalAmount.ShouldBe(225m);
    }

    [Fact]
    public async Task PurchaseRegister_ItemWiseReport_ExcludesCancelledReceiptsAndEnforcesItemCodeFilter()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var knownItemId = Guid.NewGuid();
        var orphanItemId = Guid.NewGuid();
        var poItemId = Guid.NewGuid();
        var today = new DateTime(2026, 8, 10);

        var activePr = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, Guid.NewGuid(), "PR-ACTIVE", today);
        activePr.AddItem(knownItemId, "Steel Rod", 5m, 100m, 0m, "Unit", Guid.NewGuid());
        activePr.Items.Last().PurchaseOrderItemId = poItemId;
        activePr.Submit();

        var cancelledPr = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, Guid.NewGuid(), "PR-CANCELLED", today);
        cancelledPr.AddItem(knownItemId, "Steel Rod", 5m, 100m, 0m, "Unit", Guid.NewGuid());
        cancelledPr.Items.Last().PurchaseOrderItemId = poItemId;
        cancelledPr.Submit();
        cancelledPr.Cancel();

        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-REG-1", today);
        pi.AddItem(knownItemId, "Steel Rod", 5m, 100m, 0m);
        pi.Items.First().PurchaseOrderItemId = poItemId;
        pi.AddItem(orphanItemId, "Deleted Item", 2m, 50m, 0m);
        pi.Submit();
        pi.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { pi }.AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Supplier(supplierId, companyId, "Steel Corp") }.AsQueryable()));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseReceipt, object>>[]>())
            .Returns(Task.FromResult(new[] { activePr, cancelledPr }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Item(knownItemId, companyId, "STL-01", "Steel Rod", ItemType.Goods) }.AsQueryable()));

        var svc = new PurchaseRegisterAppService(
            piRepo, peRepo,
            supplierRepository: suppRepo,
            purchaseReceiptRepository: prRepo,
            itemRepository: itemRepo);

        var report = await svc.GetItemWiseReportAsync(new ItemWiseRegisterFilterDto
        {
            CompanyId = companyId,
            ItemCode = "  STL-01  ",
            FromDate = today.AddDays(-1),
            ToDate = today.AddDays(1),
        });

        report.Items.ShouldHaveSingleItem();
        report.Items[0].ItemCode.ShouldBe("STL-01");
        report.Items[0].PurchaseReceiptNumber.ShouldBe("PR-ACTIVE");
    }
}
