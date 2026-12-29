using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MyERP.Core.DomainServices;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP.EInvoice;

/// <summary>
/// Regression tests for LHDN MyInvois parity fixes:
/// - GetDocumentStatusAsync parses documentStatusReason and falls back to /documents/{uuid}/details for Invalid validation steps
/// - B2C Consolidation preserves source invoice document-level DiscountAmount
/// </summary>
public class LhdnParityFixesTests
{
    [Fact]
    public async Task GetDocumentStatusAsync_InvalidWithoutSummaryReason_FetchesDocumentDetailsValidationErrors()
    {
        var calls = new List<string>();
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            calls.Add(url);
            if (url.Contains("/documentsubmissions/SUB-INV-1"))
            {
                return JsonResponse("""
                {
                  "documentSummary": [
                    { "status": "Invalid", "uuid": "UUID-INV-1", "longId": "" }
                  ]
                }
                """);
            }
            if (url.Contains("/documents/UUID-INV-1/details"))
            {
                return JsonResponse("""
                {
                  "validationResults": {
                    "status": "Invalid",
                    "validationSteps": [
                      { "status": "Valid", "name": "Structure" },
                      {
                        "status": "Invalid",
                        "name": "Taxpayer",
                        "error": {
                          "message": "Step failed",
                          "innerError": [
                            { "message": "Invalid Buyer TIN format" },
                            { "message": "Missing MSIC code" }
                          ]
                        }
                      }
                    ]
                  }
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(LhdnApiOptions.HttpClientName).Returns(new HttpClient(handler));

        var client = new LhdnApiClient(
            factory,
            NullLogger<LhdnApiClient>.Instance,
            Options.Create(new LhdnApiOptions()));

        var res = await client.GetDocumentStatusAsync("tok-1", "SUB-INV-1", LhdnEnvironment.Sandbox);

        res.IsSuccess.ShouldBeTrue();
        res.Status.ShouldBe("Invalid");
        res.ErrorMessage.ShouldNotBeNull();
        res.ErrorMessage!.ShouldContain("Invalid Buyer TIN format");
        res.ErrorMessage!.ShouldContain("Missing MSIC code");
        calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task GetDocumentStatusAsync_ReadsDocumentStatusReasonField()
    {
        var handler = new StubHttpMessageHandler(_ => JsonResponse("""
        {
          "documentSummary": [
            { "status": "Invalid", "uuid": "UUID-DSR-1", "documentStatusReason": "Duplicate invoice number" }
          ]
        }
        """));

        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(LhdnApiOptions.HttpClientName).Returns(new HttpClient(handler));

        var client = new LhdnApiClient(
            factory,
            NullLogger<LhdnApiClient>.Instance,
            Options.Create(new LhdnApiOptions()));

        var res = await client.GetDocumentStatusAsync("tok-1", "SUB-DSR-1", LhdnEnvironment.Sandbox);

        res.IsSuccess.ShouldBeTrue();
        res.ErrorMessage.ShouldBe("Duplicate invoice number");
    }

    [Fact]
    public async Task ConsolidateAsync_PreservesSourceInvoiceDocumentDiscounts()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var issueDate = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var inv1 = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-B2C-1", issueDate)
        {
            BuyerTin = EInvoiceConsts.ConsolidatedBuyerTin,
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
        };
        inv1.AddItem(Guid.NewGuid(), "Coffee", 2m, 50m, 0m);
        inv1.DiscountAmount = 10m;
        inv1.ApplyDiscountOn = "Grand Total";
        inv1.RecalculateTotals();
        inv1.Submit();
        inv1.Post();

        var inv2 = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-B2C-2", issueDate)
        {
            BuyerTin = EInvoiceConsts.ConsolidatedBuyerTin,
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
        };
        inv2.AddItem(Guid.NewGuid(), "Pastry", 1m, 40m, 0m);
        inv2.DiscountAmount = 5m;
        inv2.ApplyDiscountOn = "Grand Total";
        inv2.RecalculateTotals();
        inv2.Submit();
        inv2.Post();

        var insertedInvoices = new List<SalesInvoice>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { inv1, inv2 }.AsQueryable()));
        siRepo.InsertAsync(Arg.Any<SalesInvoice>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var si = ci.ArgAt<SalesInvoice>(0); insertedInvoices.Add(si); return Task.FromResult(si); });
        siRepo.UpdateAsync(Arg.Any<SalesInvoice>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<SalesInvoice>(0)));

        var consolRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        consolRepo.GetQueryableAsync().Returns(Task.FromResult(new List<EInvoiceConsolidation>().AsQueryable()));

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("SalesInvoice", companyId, Arg.Any<DateTime>()).Returns("SI-CONS-001");

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Customer, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Customer>()));

        var svc = new EInvoiceConsolidationService(
            siRepo, consolRepo, customerRepo, SimpleGuidGenerator.Instance, numGen);

        await svc.ConsolidateInvoicesAsync(new List<Guid> { inv1.Id, inv2.Id }, companyId);

        insertedInvoices.Count.ShouldBe(1);
        var consolidated = insertedInvoices[0];
        consolidated.DiscountAmount.ShouldBe(15m);
        consolidated.GrandTotal.ShouldBe(125m); // (100 - 10) + (40 - 5) = 125, NOT 140
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
