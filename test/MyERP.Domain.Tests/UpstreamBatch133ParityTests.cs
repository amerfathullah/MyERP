using System;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch133ParityTests
{
    private static TermsAndConditions CreateTerms(
        string title,
        bool isSelling = true,
        bool isBuying = true,
        bool isDisabled = false)
    {
        return new TermsAndConditions(Guid.NewGuid(), Guid.NewGuid(), title)
        {
            IsSelling = isSelling,
            IsBuying = isBuying,
            IsDisabled = isDisabled,
        };
    }

    [Fact]
    public void ResolveDefaultTermsTemplate_RequiresEnabledApplicableAndReadable()
    {
        var sellingTerms = CreateTerms("Standard Selling", isSelling: true, isBuying: false);
        var disabledTerms = CreateTerms("Disabled Selling", isSelling: true, isBuying: true, isDisabled: true);

        TermsAndConditions.ResolveDefaultTermsTemplate(sellingTerms, "selling", hasReadPermission: true)
            .ShouldBeSameAs(sellingTerms);
        TermsAndConditions.ResolveDefaultTermsTemplate(sellingTerms, "buying", hasReadPermission: true)
            .ShouldBeNull();
        TermsAndConditions.ResolveDefaultTermsTemplate(sellingTerms, "selling", hasReadPermission: false)
            .ShouldBeNull();
        TermsAndConditions.ResolveDefaultTermsTemplate(disabledTerms, "selling", hasReadPermission: true)
            .ShouldBeNull();
        TermsAndConditions.ResolveDefaultTermsTemplate(null, "selling", hasReadPermission: true)
            .ShouldBeNull();
    }

    [Fact]
    public void ResolveTermsOnSave_PicksCompanyDefaultOnInsertAndRendersReadableTemplate()
    {
        var defaultTemplate = CreateTerms("Default Selling Terms", isSelling: true, isBuying: false);

        var inserted = TermsAndConditions.ResolveTermsOnSave(
            isNew: true,
            currentTemplateName: null,
            currentTerms: null,
            previousTemplateName: null,
            previousTerms: null,
            companyDefaultTemplate: defaultTemplate,
            module: "selling",
            hasReadPermission: _ => true,
            renderTemplate: name => $"Rendered:{name}");

        inserted.TemplateName.ShouldBe("Default Selling Terms");
        inserted.Terms.ShouldBe("Rendered:Default Selling Terms");

        var withCustomTerms = TermsAndConditions.ResolveTermsOnSave(
            isNew: true,
            currentTemplateName: null,
            currentTerms: "Custom Terms",
            previousTemplateName: null,
            previousTerms: null,
            companyDefaultTemplate: defaultTemplate,
            module: "selling",
            hasReadPermission: _ => true,
            renderTemplate: name => $"Rendered:{name}");

        withCustomTerms.TemplateName.ShouldBeNull();
        withCustomTerms.Terms.ShouldBe("Custom Terms");
    }

    [Fact]
    public void ResolveTermsOnSave_ClearsStaleTermsOnTemplateChangeButPreservesUserEditsAndUnreadableTemplates()
    {
        var changedTemplateOnly = TermsAndConditions.ResolveTermsOnSave(
            isNew: false,
            currentTemplateName: "Terms B",
            currentTerms: "Rendered:Terms A",
            previousTemplateName: "Terms A",
            previousTerms: "Rendered:Terms A",
            companyDefaultTemplate: null,
            module: "selling",
            hasReadPermission: _ => true,
            renderTemplate: name => $"Rendered:{name}");

        changedTemplateOnly.TemplateName.ShouldBe("Terms B");
        changedTemplateOnly.Terms.ShouldBe("Rendered:Terms B");

        var editedTermsToo = TermsAndConditions.ResolveTermsOnSave(
            isNew: false,
            currentTemplateName: "Terms B",
            currentTerms: "Hand Edited Terms",
            previousTemplateName: "Terms A",
            previousTerms: "Rendered:Terms A",
            companyDefaultTemplate: null,
            module: "selling",
            hasReadPermission: _ => true,
            renderTemplate: name => $"Rendered:{name}");

        editedTermsToo.Terms.ShouldBe("Hand Edited Terms");

        var unreadableTemplate = TermsAndConditions.ResolveTermsOnSave(
            isNew: false,
            currentTemplateName: "Secret Terms",
            currentTerms: "Rendered:Terms A",
            previousTemplateName: "Terms A",
            previousTerms: "Rendered:Terms A",
            companyDefaultTemplate: null,
            module: "selling",
            hasReadPermission: name => name != "Secret Terms",
            renderTemplate: name => $"Rendered:{name}");

        unreadableTemplate.Terms.ShouldBe("Rendered:Terms A");
    }

    [Fact]
    public void ShouldAutoPopulateSecondaryItemsOnInsert_AllowsBothSaveAndSubmitActions()
    {
        SubcontractingReceipt.ShouldAutoPopulateSecondaryItemsOnInsert(isNew: true, action: "save")
            .ShouldBeTrue();
        SubcontractingReceipt.ShouldAutoPopulateSecondaryItemsOnInsert(isNew: true, action: "submit")
            .ShouldBeTrue();
        SubcontractingReceipt.ShouldAutoPopulateSecondaryItemsOnInsert(isNew: true, action: "cancel")
            .ShouldBeFalse();
        SubcontractingReceipt.ShouldAutoPopulateSecondaryItemsOnInsert(isNew: false, action: "submit")
            .ShouldBeFalse();
        SubcontractingReceipt.ShouldAutoPopulateSecondaryItemsOnInsert(isNew: true, action: "submit", isTestEnvironment: true)
            .ShouldBeFalse();

        SubcontractingReceipt.RequiresPostSecondaryItemDefaultsAndValidation(isNew: true, action: "submit", addedSecondaryItemCount: 2)
            .ShouldBeTrue();
        SubcontractingReceipt.RequiresPostSecondaryItemDefaultsAndValidation(isNew: true, action: "submit", addedSecondaryItemCount: 0)
            .ShouldBeFalse();
    }

    [Fact]
    public void IsValueSentOnSave_DistinguishesInsertDefaultsAndUpdateChanges()
    {
        PartyValidationService.IsValueSentOnSave(isNew: true, currentValue: null, previousValue: null).ShouldBeFalse();
        PartyValidationService.IsValueSentOnSave(isNew: true, currentValue: "DefaultVal", previousValue: null, defaultValue: "DefaultVal").ShouldBeFalse();
        PartyValidationService.IsValueSentOnSave(isNew: true, currentValue: "CustomVal", previousValue: null, defaultValue: "DefaultVal").ShouldBeTrue();

        PartyValidationService.IsValueSentOnSave(isNew: false, currentValue: "OldVal", previousValue: "OldVal").ShouldBeFalse();
        PartyValidationService.IsValueSentOnSave(isNew: false, currentValue: "NewVal", previousValue: "OldVal").ShouldBeTrue();
    }

    [Fact]
    public void ResolvePartyAddressAndContactOnSave_FillsUnsentDefaultsAndRespectsPermissionsAndOverrides()
    {
        // Party change fills readable default address, rendered display, default contact, and contact details
        var partyChanged = PartyValidationService.ResolvePartyAddressAndContactOnSave(new PartyAddressContactSaveContext(
            IsNew: false,
            CurrentParty: "CUST-2",
            PreviousParty: "CUST-1",
            CurrentAddress: "ADDR-1",
            PreviousAddress: "ADDR-1",
            CurrentAddressDisplay: "Old Address",
            PreviousAddressDisplay: "Old Address",
            CurrentContactPerson: "CONT-1",
            PreviousContactPerson: "CONT-1",
            CurrentContactDisplay: "Old Contact",
            PreviousContactDisplay: "Old Contact",
            CurrentContactEmail: "old@example.com",
            PreviousContactEmail: "old@example.com",
            CurrentContactMobile: "011-000",
            PreviousContactMobile: "011-000",
            PartyDefaultAddress: "ADDR-2",
            CanReadPartyDefaultAddress: true,
            PartyDefaultContactPerson: "CONT-2",
            RenderAddress: (addr, _) => $"Formatted:{addr}",
            FetchContactDetails: contact => new ContactDetailsSnapshot($"Name:{contact}", $"{contact}@example.com", "012-999")));

        partyChanged.Address.ShouldBe("ADDR-2");
        partyChanged.AddressDisplay.ShouldBe("Formatted:ADDR-2");
        partyChanged.ContactPerson.ShouldBe("CONT-2");
        partyChanged.ContactDisplay.ShouldBe("Name:CONT-2");
        partyChanged.ContactEmail.ShouldBe("CONT-2@example.com");
        partyChanged.ContactMobile.ShouldBe("012-999");

        // Unreadable default address is skipped unless ignorePermissions is true; caller-sent email is preserved
        var restrictedWithOverride = PartyValidationService.ResolvePartyAddressAndContactOnSave(new PartyAddressContactSaveContext(
            IsNew: true,
            CurrentParty: "CUST-2",
            PreviousParty: null,
            CurrentAddress: null,
            PreviousAddress: null,
            CurrentAddressDisplay: null,
            PreviousAddressDisplay: null,
            CurrentContactPerson: null,
            PreviousContactPerson: null,
            CurrentContactDisplay: null,
            PreviousContactDisplay: null,
            CurrentContactEmail: "override@example.com",
            PreviousContactEmail: null,
            CurrentContactMobile: null,
            PreviousContactMobile: null,
            PartyDefaultAddress: "SECRET-ADDR",
            CanReadPartyDefaultAddress: false,
            PartyDefaultContactPerson: "CONT-2",
            IgnorePermissions: false,
            RenderAddress: (addr, _) => $"Formatted:{addr}",
            FetchContactDetails: contact => new ContactDetailsSnapshot($"Name:{contact}", $"{contact}@example.com", "012-999")));

        restrictedWithOverride.Address.ShouldBeNull();
        restrictedWithOverride.AddressDisplay.ShouldBeNull();
        restrictedWithOverride.ContactPerson.ShouldBe("CONT-2");
        restrictedWithOverride.ContactDisplay.ShouldBe("Name:CONT-2");
        restrictedWithOverride.ContactEmail.ShouldBe("override@example.com");
        restrictedWithOverride.ContactMobile.ShouldBe("012-999");

        // Address change alone re-renders address display without overwriting explicit display override
        var addressOnlyChange = PartyValidationService.ResolvePartyAddressAndContactOnSave(new PartyAddressContactSaveContext(
            IsNew: false,
            CurrentParty: "CUST-1",
            PreviousParty: "CUST-1",
            CurrentAddress: "ADDR-NEW",
            PreviousAddress: "ADDR-OLD",
            CurrentAddressDisplay: "Old Display",
            PreviousAddressDisplay: "Old Display",
            CurrentContactPerson: "CONT-1",
            PreviousContactPerson: "CONT-1",
            CurrentContactDisplay: "Contact One",
            PreviousContactDisplay: "Contact One",
            CurrentContactEmail: "one@example.com",
            PreviousContactEmail: "one@example.com",
            CurrentContactMobile: "011-111",
            PreviousContactMobile: "011-111",
            PartyDefaultAddress: "ADDR-OLD",
            CanReadPartyDefaultAddress: true,
            PartyDefaultContactPerson: "CONT-1",
            RenderAddress: (addr, _) => $"Formatted:{addr}",
            FetchContactDetails: _ => new ContactDetailsSnapshot("Changed", "changed@example.com", "019-999")));

        addressOnlyChange.Address.ShouldBe("ADDR-NEW");
        addressOnlyChange.AddressDisplay.ShouldBe("Formatted:ADDR-NEW");
        addressOnlyChange.ContactDisplay.ShouldBe("Contact One");
    }
}
