using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Manufacturing.DomainServices;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch122ParityTests
{
    [Fact]
    public void WorkOrderManager_ComputeOperationBatchSize_SplitsOnSubAssemblyQtyOrIntegerWorkOrderUnits_PR70755()
    {
        // Semi-FG tracking with output_qty > 0: keeps sub-assembly BOM batch size directly
        WorkOrderManager.ComputeOperationBatchSize(
            bomOperationBatchSize: 8m,
            unitsPerFinishedGood: 3m,
            trackSemiFinishedGoods: true,
            operationOutputQty: 24m).ShouldBe(8m);

        // Non-semi-FG, exact integer divisor (e.g., 12 sub-assemblies at 3 per FG -> 4 FG units per Job Card)
        WorkOrderManager.ComputeOperationBatchSize(
            bomOperationBatchSize: 12m,
            unitsPerFinishedGood: 3m,
            trackSemiFinishedGoods: false,
            operationOutputQty: 0m).ShouldBe(4m);

        // Non-semi-FG, non-integer divisor (e.g., 8 sub-assemblies at 3 per FG -> keep 8)
        WorkOrderManager.ComputeOperationBatchSize(
            bomOperationBatchSize: 8m,
            unitsPerFinishedGood: 3m,
            trackSemiFinishedGoods: false,
            operationOutputQty: 0m).ShouldBe(8m);
    }

    [Fact]
    public async Task CurrencyExchangeService_ResolvePaymentJournalExchangeRate_UsesPaymentDateThenRefDateFallback_PR70446()
    {
        var fxList = new List<CurrencyExchange>
        {
            new(Guid.NewGuid(), "USD", "MYR", 4.40m, new DateTime(2026, 11, 1)),
            new(Guid.NewGuid(), "USD", "MYR", 4.55m, new DateTime(2026, 12, 1)),
        };

        var fxRepo = Substitute.For<IRepository<CurrencyExchange, Guid>>();
        fxRepo.GetQueryableAsync().Returns(_ => Task.FromResult(fxList.AsQueryable()));
        var fxProvider = Substitute.For<ICurrencyExchangeProvider>();
        fxProvider.FetchRateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>())
            .Returns(Task.FromResult<decimal?>(null));

        var service = new CurrencyExchangeService(fxRepo, fxProvider, Substitute.For<ILogger<CurrencyExchangeService>>());

        // Case 1: Order payment journal uses payment-date rate (Dec 5 -> 4.55, not Nov 10 -> 4.40)
        var paymentDateRate = await service.ResolvePaymentJournalExchangeRateAsync(
            "USD", "MYR",
            paymentDate: new DateTime(2026, 12, 5),
            referenceDocumentDate: new DateTime(2026, 11, 10));
        paymentDateRate.ShouldBe(4.55m);

        // Case 2: Invoice party row retains the invoice's own exchange rate (4.42)
        var invoiceRate = await service.ResolvePaymentJournalExchangeRateAsync(
            "USD", "MYR",
            paymentDate: new DateTime(2026, 12, 5),
            referenceDocumentDate: new DateTime(2026, 11, 10),
            invoiceExchangeRate: 4.42m);
        invoiceRate.ShouldBe(4.42m);

        // Case 3: No rate exists on paymentDate (Oct 15) -> falls back to referenceDocumentDate (Nov 10 -> 4.40)
        var fallbackRate = await service.ResolvePaymentJournalExchangeRateAsync(
            "USD", "MYR",
            paymentDate: new DateTime(2026, 10, 15),
            referenceDocumentDate: new DateTime(2026, 11, 10));
        fallbackRate.ShouldBe(4.40m);

        // Case 4: Same currency returns 1
        var sameCurrency = await service.ResolvePaymentJournalExchangeRateAsync(
            "MYR", "MYR",
            paymentDate: new DateTime(2026, 12, 5),
            referenceDocumentDate: new DateTime(2026, 11, 10));
        sameCurrency.ShouldBe(1m);
    }
}
