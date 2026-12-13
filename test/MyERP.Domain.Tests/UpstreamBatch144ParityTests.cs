using System;
using System.Collections.Generic;
using MyERP.Accounting.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch144ParityTests
{
    [Fact]
    public void PosProfile_IsAllowedPrintFormatDocType_AcceptsBothPosAndSalesInvoice()
    {
        // Per ERPNext PR #67126: POS Profile print formats may target either POS Invoice or Sales Invoice.
        PosProfile.IsAllowedPrintFormatDocType("POS Invoice").ShouldBeTrue();
        PosProfile.IsAllowedPrintFormatDocType("PosInvoice").ShouldBeTrue();
        PosProfile.IsAllowedPrintFormatDocType("Sales Invoice").ShouldBeTrue();
        PosProfile.IsAllowedPrintFormatDocType("SalesInvoice").ShouldBeTrue();

        PosProfile.IsAllowedPrintFormatDocType("Delivery Note").ShouldBeFalse();
        PosProfile.IsAllowedPrintFormatDocType("").ShouldBeFalse();
        PosProfile.IsAllowedPrintFormatDocType(null).ShouldBeFalse();
    }

    [Fact]
    public void PosOpeningEntry_ValidateCanCreatePosInvoiceType_ThrowsClearMessageWhenDenied()
    {
        // Per ERPNext PR #71587: block opening entry creation upfront with a clear permission message
        // when the user cannot create the configured POS invoice doctype.
        Should.NotThrow(() => PosOpeningEntry.ValidateCanCreatePosInvoiceType("POS Invoice", canCreateInvoiceType: true));

        var ex = Should.Throw<BusinessException>(() =>
            PosOpeningEntry.ValidateCanCreatePosInvoiceType("Sales Invoice", canCreateInvoiceType: false));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldBe("You do not have permission to create Sales Invoice.");
    }

    [Fact]
    public void ModeOfPayment_ValidateBankCashAccountLookupPermissions_EnforcesModeAndAccountSelect()
    {
        // Per ERPNext PR #70638: require select permission on both Mode of Payment and resolved Account.
        Should.NotThrow(() => ModeOfPayment.ValidateBankCashAccountLookupPermissions(
            "Cash", canSelectModeOfPayment: true, "Petty Cash - CO", canSelectAccount: true));

        var mopEx = Should.Throw<BusinessException>(() =>
            ModeOfPayment.ValidateBankCashAccountLookupPermissions(
                "Cash", canSelectModeOfPayment: false, "Petty Cash - CO", canSelectAccount: true));
        mopEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (mopEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Mode of Payment Cash");

        var acctEx = Should.Throw<BusinessException>(() =>
            ModeOfPayment.ValidateBankCashAccountLookupPermissions(
                "Cash", canSelectModeOfPayment: true, "Petty Cash - CO", canSelectAccount: false));
        acctEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (acctEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Account Petty Cash - CO");
    }

    [Fact]
    public void StockRepostGuard_CollectPostDeliveryBilledInvoiceIds_UnionsDirectAndItemLinksAndDeduplicates()
    {
        // Per ERPNext PR #71545: collect deduplicated union of submitted Sales Invoices linked either
        // directly by DeliveryNoteId or indirectly via DeliveryNoteItemId, excluding already-tracked invoices.
        var dn1 = Guid.NewGuid();
        var dn2 = Guid.NewGuid();
        var dnItem2 = Guid.NewGuid();
        var siDirect = Guid.NewGuid();
        var siViaItem = Guid.NewGuid();
        var siBoth = Guid.NewGuid();
        var siDraft = Guid.NewGuid();
        var siAlreadyTracked = Guid.NewGuid();

        var links = new[]
        {
            new PostDeliveryBilledItemLink(siDirect, dn1, null, IsSubmitted: true),
            new PostDeliveryBilledItemLink(siViaItem, null, dnItem2, IsSubmitted: true),
            new PostDeliveryBilledItemLink(siBoth, dn1, dnItem2, IsSubmitted: true),
            new PostDeliveryBilledItemLink(siDraft, dn1, null, IsSubmitted: false),
            new PostDeliveryBilledItemLink(siAlreadyTracked, dn1, null, IsSubmitted: true),
        };
        var itemToDn = new Dictionary<Guid, Guid> { [dnItem2] = dn2 };

        var result = StockRepostGuardService.CollectPostDeliveryBilledInvoiceIds(
            new HashSet<Guid> { dn1, dn2 },
            links,
            itemToDn,
            existingInvoiceIds: new HashSet<Guid> { siAlreadyTracked });

        result.Count.ShouldBe(3);
        result.ShouldContain(siDirect);
        result.ShouldContain(siViaItem);
        result.ShouldContain(siBoth);
        result.ShouldNotContain(siDraft);
        result.ShouldNotContain(siAlreadyTracked);
    }
}
