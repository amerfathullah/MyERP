using System;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch306ParityTests
{
    #region PRs #65594 & #65632 — Refuse unrenderable Terms and Conditions and still open drafts

    [Fact]
    public void ValidateTemplateSyntax_RejectsUnbalancedAndUnsafeTemplates()
    {
        // Valid template passes
        Should.NotThrow(() => TermsResolutionService.ValidateTemplateSyntax(
            "Payment due within {{ payment_days }} days {% if is_urgent %}immediately{% endif %}.",
            "Standard Terms"));

        // Unbalanced expression delimiter throws
        Should.Throw<BusinessException>(() => TermsResolutionService.ValidateTemplateSyntax(
            "Payment due within {{ payment_days days.",
            "Broken Terms"));

        // Unbalanced block delimiter throws
        Should.Throw<BusinessException>(() => TermsResolutionService.ValidateTemplateSyntax(
            "{% if is_urgent %}Pay now.",
            "Broken Block"));

        // Disallowed dunder introspection throws
        Should.Throw<BusinessException>(() => TermsResolutionService.ValidateTemplateSyntax(
            "{{ doc.__class__.__mro__ }}",
            "Unsafe Terms"));
    }

    [Fact]
    public void RenderTermsForDocument_ThrowsOnSaveButAllowsDraftDisplayWithWarning()
    {
        // On save/submit (raiseOnError: true), template error throws BusinessException
        Should.Throw<BusinessException>(() => TermsResolutionService.RenderTermsForDocument(
            templateName: "Bad Terms",
            currentTerms: null,
            renderTerms: () => throw new FormatException("Unknown filter"),
            raiseOnError: true));

        // On draft display/print (raiseOnError: false), returns empty terms + warning so draft stays openable
        var (draftTerms, warning) = TermsResolutionService.RenderTermsForDocument(
            templateName: "Bad Terms",
            currentTerms: null,
            renderTerms: () => throw new FormatException("Unknown filter"),
            raiseOnError: false);

        draftTerms.ShouldBeNull();
        warning.ShouldNotBeNull();
        warning!.ShouldContain("Bad Terms");

        // On permission failure during draft display/print, returns empty terms + permission warning (PR #65632)
        var (permTerms, permWarning) = TermsResolutionService.RenderTermsForDocument(
            templateName: "Restricted Terms",
            currentTerms: null,
            renderTerms: () => throw new UnauthorizedAccessException(),
            raiseOnError: false);

        permTerms.ShouldBeNull();
        permWarning.ShouldNotBeNull();
        permWarning!.ShouldContain("missing permissions");

        // Existing terms are preserved without invoking renderer
        var called = false;
        var (existing, existingWarning) = TermsResolutionService.RenderTermsForDocument(
            templateName: "Standard",
            currentTerms: "Already rendered",
            renderTerms: () => { called = true; return "Should not run"; },
            raiseOnError: true);

        called.ShouldBeFalse();
        existing.ShouldBe("Already rendered");
        existingWarning.ShouldBeNull();
    }

    #endregion

    #region PRs #65732 & #65499 — Round stock qty before auto-pick & use Default Sales UOM fallback

    [Fact]
    public void RoundStockQtyForAutoPick_RoundsFloatingArtifactsToPrecision()
    {
        ItemDetailsResolverService.RoundStockQtyForAutoPick(2.9999999m, stockQtyPrecision: 4)
            .ShouldBe(3.0000m);
        ItemDetailsResolverService.RoundStockQtyForAutoPick(1.23456m, stockQtyPrecision: 3)
            .ShouldBe(1.235m);
    }

    [Fact]
    public void ResolveSalesRowStockQty_UsesDefaultSalesUomWhenRowUomOmitted()
    {
        // Row inserted via API without stock_qty or uom -> uses item's Default Sales UOM ("Box" = 12 Nos)
        var stockQty = ItemDetailsResolverService.ResolveSalesRowStockQty(
            qty: 3m,
            explicitStockQty: null,
            conversionFactor: null,
            rowUom: null,
            itemDefaultSalesUom: "Box",
            getUomConversionFactor: uom => uom == "Box" ? 12m : 1m);

        stockQty.ShouldBe(36m);

        // Explicit row UOM takes precedence over item Default Sales UOM
        var explicitUomQty = ItemDetailsResolverService.ResolveSalesRowStockQty(
            qty: 2m,
            explicitStockQty: null,
            conversionFactor: null,
            rowUom: "Carton",
            itemDefaultSalesUom: "Box",
            getUomConversionFactor: uom => uom == "Carton" ? 24m : 12m);

        explicitUomQty.ShouldBe(48m);

        // Explicit non-zero stock_qty is returned directly
        ItemDetailsResolverService.ResolveSalesRowStockQty(
            qty: 2m,
            explicitStockQty: 15m,
            conversionFactor: null,
            rowUom: null,
            itemDefaultSalesUom: "Box",
            getUomConversionFactor: _ => 12m).ShouldBe(15m);
    }

    #endregion
}
