using System;
using System.Threading.Tasks;
using MyERP.Core.DomainServices;
using Volo.Abp.DependencyInjection;

namespace MyERP.EInvoice;

/// <summary>
/// Hands out DOC-1, DOC-2, … for services built by hand. Kept out of the container, where its name would make
/// it replace the real generator in every integration test.
/// </summary>
[DisableConventionalRegistration]
public class SequentialDocumentNumberGenerator : IDocumentNumberGenerator
{
    private int _last;

    public Task<string> GenerateAsync(string documentType, Guid companyId, DateTime? postingDate = null)
        => Task.FromResult($"DOC-{++_last}");
}
