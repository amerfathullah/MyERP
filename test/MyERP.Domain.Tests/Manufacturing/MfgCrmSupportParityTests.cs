using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Support;
using MyERP.Support.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Manufacturing;

public class MfgCrmSupportParityTests
{
    [Fact]
    public async Task BomCostPropagation_RefreshesNonZeroRawMaterialRateFromLatestValuation()
    {
        var companyId = Guid.NewGuid();
        var fgId = Guid.NewGuid();
        var rmId = Guid.NewGuid();
        var whId = Guid.NewGuid();

        var bom = new BillOfMaterials(Guid.NewGuid(), companyId, "BOM-RM-1", fgId)
        {
            Quantity = 1m,
            SourceWarehouseId = whId,
        };
        bom.AddItem(new BomItem(Guid.NewGuid(), bom.Id, rmId, "Steel Sheet", 2m, 10m)); // Initial rate = 10 -> TotalMaterialCost = 20

        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.GetAsync(bom.Id, true, Arg.Any<CancellationToken>()).Returns(bom);
        bomRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { bom }.AsQueryable()));
        bomRepo.UpdateAsync(bom, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bom);

        var bin = new Bin(Guid.NewGuid(), rmId, whId)
        {
            ActualQty = 10m,
            ValuationRate = 15m,
            StockValue = 150m,
        };
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));

        var svc = new BomCostPropagationService(bomRepo, binRepository: binRepo);

        await svc.UpdateCostAndPropagateAsync(bom.Id);

        bom.Items.Single().Rate.ShouldBe(15m);
        bom.TotalMaterialCost.ShouldBe(30m);
        bom.TotalCost.ShouldBe(30m);
    }

    [Fact]
    public void Lead_ConvertToOpportunityThenCustomer_Succeeds_AndBlocksDoubleCustomerConversion()
    {
        var companyId = Guid.NewGuid();
        var oppId = Guid.NewGuid();
        var custId = Guid.NewGuid();

        var lead = new Lead(Guid.NewGuid(), companyId, "LEAD-001", "Acme Buyer");
        lead.MarkOpen();
        lead.Qualify();

        // Step 1: Lead -> Opportunity
        lead.ConvertToOpportunity(oppId);
        lead.Status.ShouldBe(LeadStatus.Converted);
        lead.ConvertedOpportunityId.ShouldBe(oppId);
        lead.ConvertedCustomerId.ShouldBeNull();

        // Step 2: Opportunity -> Customer (previously threw InvalidStatusTransition)
        lead.ConvertToCustomer(custId);
        lead.Status.ShouldBe(LeadStatus.Converted);
        lead.ConvertedCustomerId.ShouldBe(custId);

        // Step 3: Second customer conversion still blocked
        var ex = Should.Throw<BusinessException>(() => lead.ConvertToCustomer(Guid.NewGuid()));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }

    [Fact]
    public void Issue_ReopenFromClosedWithSla_ExtendsResolutionByDateByClosedDuration()
    {
        var companyId = Guid.NewGuid();
        var issue = new Issue(Guid.NewGuid(), companyId, "Server down");
        issue.ResponseByDate = DateTime.UtcNow.AddHours(-2);
        issue.ResolutionByDate = DateTime.UtcNow.AddHours(-1);

        // Simulate closed 3 hours ago (well before original ResolutionByDate)
        issue.Resolve("Fixed");
        typeof(Issue).GetProperty(nameof(Issue.ResolutionDate))!.SetValue(issue, DateTime.UtcNow.AddHours(-3));
        issue.ResolutionByDate = DateTime.UtcNow.AddHours(-1);
        issue.FirstRespondedOn = DateTime.UtcNow.AddHours(-4);

        var beforeReopenDeadline = issue.ResolutionByDate.Value;
        issue.Reopen();

        issue.Status.ShouldBe(IssueStatus.Open);
        issue.TotalHoldTime.ShouldBeGreaterThan(2.9m);
        issue.ResolutionByDate!.Value.ShouldBeGreaterThan(beforeReopenDeadline.AddHours(2.9));
        issue.IsSlaBreach.ShouldBeFalse();
        issue.AgreementStatus.ShouldBe(AgreementStatus.ResolutionDue);
    }

    [Fact]
    public async Task DocumentPdfService_GeneratesDebitNoteAndLhdnMyInvoisBlock()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var pdfService = new DocumentPdfService();
        var bytes = await pdfService.GenerateSalesInvoicePdfAsync(new SalesInvoicePdfData
        {
            CompanyName = "MyERP Sdn Bhd",
            InvoiceNumber = "DN-2026-0001",
            IssueDate = new DateTime(2026, 6, 15),
            IsDebitNote = true,
            LhdnUuid = "UUID-LHDN-123456",
            LhdnLongId = "LONGID-987654",
            LhdnValidationDate = new DateTime(2026, 6, 15, 10, 30, 0, DateTimeKind.Utc),
            QrCodeUrl = "https://preprod.myinvois.hasil.gov.my/UUID-LHDN-123456/share/LONGID-987654",
            CustomerName = "Buyer Sdn Bhd",
            Currency = "MYR",
            NetTotal = 100m,
            GrandTotal = 100m,
            Items = [new PdfLineItem { Description = "Supplementary Fee", Quantity = 1m, Rate = 100m }],
        });

        bytes.ShouldNotBeNull();
        bytes.Length.ShouldBeGreaterThan(1000);
    }
}
