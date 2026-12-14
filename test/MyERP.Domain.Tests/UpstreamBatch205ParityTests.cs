using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice.Services;
using MyERP.HumanResources;
using MyERP.HumanResources.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 205):
/// - InvoiceDocumentSigner XML-escapes X.509 Issuer DNs containing '&amp;', skips leading XML declarations, and rejects blank XML / empty PFX
/// - TerritoryAppService, CustomerGroupAppService, SupplierGroupAppService, SalesPersonAppService, and DepartmentAppService enforce
///   parent group checks, cycle detection, child guards before ungrouping/deletion, and same-company parent/child checks on Department
/// </summary>
public class UpstreamBatch205ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider(Guid? tenantId = null)
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns(tenantId);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    [Fact]
    public void InvoiceDocumentSigner_EscapesAmpersandIssuerDn_HandlesXmlDeclaration_AndRejectsInvalidInputs()
    {
        var signer = new InvoiceDocumentSigner();

        Should.Throw<ArgumentException>(() => signer.Sign("   ", new byte[] { 1 }, "pw"));
        Should.Throw<ArgumentException>(() => signer.Sign("<Invoice/>", Array.Empty<byte>(), "pw"));

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            "CN=Trust & Assurance CA, O=MyERP & Partners, C=MY",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var pfx = cert.Export(X509ContentType.Pfx, "test-pw");

        const string rawXmlWithDecl =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<Invoice xmlns=\"urn:oasis:names:specification:ubl:schema:xsd:Invoice-2\" xmlns:cbc=\"urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2\"><cbc:ID>SI-205</cbc:ID></Invoice>";

        var signedXml = signer.Sign(rawXmlWithDecl, pfx, "test-pw");
        signedXml.ShouldContain("&amp;");

        // Must parse cleanly as well-formed XML with ext:UBLExtensions inside <Invoice>
        var doc = XDocument.Parse(signedXml);
        doc.Root.ShouldNotBeNull();
        doc.Root!.Name.LocalName.ShouldBe("Invoice");
        XNamespace ext = "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2";
        XNamespace ds = "http://www.w3.org/2000/09/xmldsig#";
        doc.Root.Element(ext + "UBLExtensions").ShouldNotBeNull();
        doc.Descendants(ds + "X509IssuerName").Single().Value.ShouldContain("Trust & Assurance CA");

        var (canonXml, _) = InvoiceDocumentSigner.ComputeCanonicalSignedPropertiesHash(
            "2026-12-14T10:00:00Z",
            "abc123==",
            "CN=Trust & Assurance CA,O=MyERP & Partners,C=MY",
            "12345");
        canonXml.ShouldContain("Trust &amp; Assurance CA, O=MyERP &amp; Partners, C=MY");
        XDocument.Parse(canonXml).Descendants(ds + "X509IssuerName").Single().Value
            .ShouldContain("Trust & Assurance CA");
    }

    [Fact]
    public async Task TerritoryAppService_EnforcesGroupParentCycleAndChildGuards()
    {
        var rootId = Guid.NewGuid();
        var childGroupId = Guid.NewGuid();
        var leafId = Guid.NewGuid();

        var root = new Territory(rootId, "All Territories", null, isGroup: true);
        var childGroup = new Territory(childGroupId, "APAC", rootId, isGroup: true);
        var leaf = new Territory(leafId, "Malaysia", childGroupId, isGroup: false);
        var all = new List<Territory> { root, childGroup, leaf };

        var repo = Substitute.For<IRepository<Territory, Guid>>();
        repo.GetQueryableAsync().Returns(Task.FromResult(all.AsQueryable()));
        repo.GetAsync(rootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(root);
        repo.GetAsync(childGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(childGroup);
        repo.FindAsync(rootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(root);
        repo.FindAsync(childGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(childGroup);
        repo.FindAsync(leafId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leaf);

        var service = new TerritoryAppService(repo) { LazyServiceProvider = CreateBaseLazyProvider() };

        // 1) Leaf parent rejected on CreateAsync
        (await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateTerritoryDto
        {
            Name = "Penang",
            ParentId = leafId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 2) Cycle rejected on UpdateAsync (root -> childGroup)
        (await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(rootId, new CreateUpdateTerritoryDto
        {
            Name = "All Territories",
            ParentId = childGroupId,
            IsGroup = true,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 3) Ungrouping with children rejected on UpdateAsync
        (await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(childGroupId, new CreateUpdateTerritoryDto
        {
            Name = "APAC",
            ParentId = rootId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 4) Deleting parent with children rejected on DeleteAsync
        (await Should.ThrowAsync<BusinessException>(() => service.DeleteAsync(childGroupId)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task CustomerGroupAndSupplierGroupAppServices_EnforceGroupParentCycleAndChildGuards()
    {
        // CustomerGroup
        var cgRootId = Guid.NewGuid();
        var cgChildGroupId = Guid.NewGuid();
        var cgLeafId = Guid.NewGuid();
        var cgRoot = new CustomerGroup(cgRootId, "All Customer Groups", null, isGroup: true);
        var cgChildGroup = new CustomerGroup(cgChildGroupId, "Commercial", cgRootId, isGroup: true);
        var cgLeaf = new CustomerGroup(cgLeafId, "SME", cgChildGroupId, isGroup: false);
        var cgAll = new List<CustomerGroup> { cgRoot, cgChildGroup, cgLeaf };

        var cgRepo = Substitute.For<IRepository<CustomerGroup, Guid>>();
        cgRepo.GetQueryableAsync().Returns(Task.FromResult(cgAll.AsQueryable()));
        cgRepo.GetAsync(cgRootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cgRoot);
        cgRepo.GetAsync(cgChildGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cgChildGroup);
        var cgService = new CustomerGroupAppService(cgRepo) { LazyServiceProvider = CreateBaseLazyProvider() };

        (await Should.ThrowAsync<BusinessException>(() => cgService.CreateAsync(new CreateUpdateCustomerGroupDto
        {
            Name = "Micro SME",
            ParentId = cgLeafId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => cgService.UpdateAsync(cgRootId, new CreateUpdateCustomerGroupDto
        {
            Name = "All Customer Groups",
            ParentId = cgChildGroupId,
            IsGroup = true,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => cgService.UpdateAsync(cgChildGroupId, new CreateUpdateCustomerGroupDto
        {
            Name = "Commercial",
            ParentId = cgRootId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => cgService.DeleteAsync(cgChildGroupId)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // SupplierGroup
        var sgRootId = Guid.NewGuid();
        var sgChildGroupId = Guid.NewGuid();
        var sgLeafId = Guid.NewGuid();
        var sgRoot = new SupplierGroup(sgRootId, "All Supplier Groups", null, isGroup: true);
        var sgChildGroup = new SupplierGroup(sgChildGroupId, "Raw Material", sgRootId, isGroup: true);
        var sgLeaf = new SupplierGroup(sgLeafId, "Steel", sgChildGroupId, isGroup: false);
        var sgAll = new List<SupplierGroup> { sgRoot, sgChildGroup, sgLeaf };

        var sgRepo = Substitute.For<IRepository<SupplierGroup, Guid>>();
        sgRepo.GetQueryableAsync().Returns(Task.FromResult(sgAll.AsQueryable()));
        sgRepo.GetAsync(sgRootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sgRoot);
        sgRepo.GetAsync(sgChildGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sgChildGroup);
        var sgService = new SupplierGroupAppService(sgRepo) { LazyServiceProvider = CreateBaseLazyProvider() };

        (await Should.ThrowAsync<BusinessException>(() => sgService.CreateAsync(new CreateUpdateSupplierGroupDto
        {
            Name = "Alloy Steel",
            ParentId = sgLeafId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => sgService.UpdateAsync(sgRootId, new CreateUpdateSupplierGroupDto
        {
            Name = "All Supplier Groups",
            ParentId = sgChildGroupId,
            IsGroup = true,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => sgService.UpdateAsync(sgChildGroupId, new CreateUpdateSupplierGroupDto
        {
            Name = "Raw Material",
            ParentId = sgRootId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => sgService.DeleteAsync(sgChildGroupId)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task DepartmentAndSalesPersonAppServices_EnforceHierarchyAndCompanyGuards()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var depRootId = Guid.NewGuid();
        var depChildGroupId = Guid.NewGuid();
        var depLeafId = Guid.NewGuid();
        var depForeignId = Guid.NewGuid();

        var depRoot = new Department(depRootId, "All Departments", companyA, isGroup: true, parentId: null);
        var depChildGroup = new Department(depChildGroupId, "Operations", companyA, isGroup: true, parentId: depRootId);
        var depLeaf = new Department(depLeafId, "Logistics", companyA, isGroup: false, parentId: depChildGroupId);
        var depForeign = new Department(depForeignId, "Foreign Ops", companyB, isGroup: true, parentId: null);
        var depAll = new List<Department> { depRoot, depChildGroup, depLeaf, depForeign };

        var depRepo = Substitute.For<IRepository<Department, Guid>>();
        depRepo.GetQueryableAsync().Returns(Task.FromResult(depAll.AsQueryable()));
        depRepo.GetAsync(depRootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(depRoot);
        depRepo.GetAsync(depChildGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(depChildGroup);

        var depService = new DepartmentAppService(depRepo) { LazyServiceProvider = CreateBaseLazyProvider() };

        // Cross-company parent rejected
        (await Should.ThrowAsync<BusinessException>(() => depService.CreateAsync(new CreateUpdateDepartmentDto
        {
            Name = "Warehouse Ops",
            CompanyId = companyA,
            ParentId = depForeignId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        // Non-group parent rejected
        (await Should.ThrowAsync<BusinessException>(() => depService.CreateAsync(new CreateUpdateDepartmentDto
        {
            Name = "Fleet",
            CompanyId = companyA,
            ParentId = depLeafId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Cycle rejected
        (await Should.ThrowAsync<BusinessException>(() => depService.UpdateAsync(depRootId, new CreateUpdateDepartmentDto
        {
            Name = "All Departments",
            CompanyId = companyA,
            ParentId = depChildGroupId,
            IsGroup = true,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Ungrouping with children rejected
        (await Should.ThrowAsync<BusinessException>(() => depService.UpdateAsync(depChildGroupId, new CreateUpdateDepartmentDto
        {
            Name = "Operations",
            CompanyId = companyA,
            ParentId = depRootId,
            IsGroup = false,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Changing company of parent with children rejected
        (await Should.ThrowAsync<BusinessException>(() => depService.UpdateAsync(depChildGroupId, new CreateUpdateDepartmentDto
        {
            Name = "Operations",
            CompanyId = companyB,
            ParentId = depForeignId,
            IsGroup = true,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        // Deleting parent with children rejected
        (await Should.ThrowAsync<BusinessException>(() => depService.DeleteAsync(depChildGroupId)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // SalesPerson hierarchy guards
        var spRootId = Guid.NewGuid();
        var spChildGroupId = Guid.NewGuid();
        var spLeafId = Guid.NewGuid();
        var spRoot = new SalesPerson(spRootId, "Sales Team", null) { IsGroup = true };
        var spChildGroup = new SalesPerson(spChildGroupId, "North Region", spRootId) { IsGroup = true };
        var spLeaf = new SalesPerson(spLeafId, "Rep Bob", spChildGroupId) { IsGroup = false };
        var spAll = new List<SalesPerson> { spRoot, spChildGroup, spLeaf };

        var spRepo = Substitute.For<IRepository<SalesPerson, Guid>>();
        spRepo.GetQueryableAsync().Returns(Task.FromResult(spAll.AsQueryable()));
        spRepo.GetAsync(spRootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(spRoot);
        spRepo.GetAsync(spChildGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(spChildGroup);

        var spService = new SalesPersonAppService(spRepo) { LazyServiceProvider = CreateBaseLazyProvider() };

        (await Should.ThrowAsync<BusinessException>(() => spService.CreateAsync(new CreateSalesPersonDto
        {
            Name = "Rep Junior",
            ParentSalesPersonId = spLeafId,
            IsGroup = false,
            CommissionRate = 5m,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => spService.UpdateAsync(spRootId, new UpdateSalesPersonDto
        {
            ParentSalesPersonId = spChildGroupId,
            IsGroup = true,
            CommissionRate = 0m,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => spService.UpdateAsync(spChildGroupId, new UpdateSalesPersonDto
        {
            ParentSalesPersonId = spRootId,
            IsGroup = false,
            CommissionRate = 0m,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => spService.DeleteAsync(spChildGroupId)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }
}
