using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Settings;

namespace MyERP.Core.DomainServices;

public class DocumentNumberGenerator : DomainService, IDocumentNumberGenerator
{
    private readonly IRepository<DocumentSeries, Guid> _repository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<Company, Guid> _companyRepository;

    public DocumentNumberGenerator(
        IRepository<DocumentSeries, Guid> repository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<Company, Guid> companyRepository)
    {
        _repository = repository;
        _fiscalYearRepository = fiscalYearRepository;
        _companyRepository = companyRepository;
    }

    /// <summary>
    /// Generates the next document number. Retries up to 3 times on concurrency conflicts.
    /// When the series has ResetOnFiscalYear=true, includes the fiscal year and resets counter on year change.
    /// postingDate: when provided, used for fiscal year resolution and date-based naming tokens (per gotcha #1675).
    /// </summary>
    public async Task<string> GenerateAsync(string documentType, Guid companyId, DateTime? postingDate = null)
    {
        const int maxRetries = 3;
        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                var series = await _repository.FindAsync(s =>
                    s.DocumentType == documentType &&
                    s.CompanyId == companyId &&
                    s.IsActive);

                if (series == null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
                        .WithData("documentType", documentType);
                }

                var company = await _companyRepository.FindAsync(companyId);
                var companyAbbr = company?.ShortName ?? company?.Name;
                if (string.IsNullOrWhiteSpace(companyAbbr))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Company {companyId} does not exist or has no abbreviation configured for document naming.");
                }

                var settingProvider = LazyServiceProvider.LazyGetRequiredService<ISettingProvider>();
                var usePostingDateForNaming = await settingProvider.IsTrueAsync(
                    MyERP.Settings.MyERPSettings.Global.UsePostingDateTimeForNamingDocuments);
                var referenceDate = (usePostingDateForNaming && postingDate.HasValue) ? postingDate : postingDate;

                string nextNumber;
                if (series.ResetOnFiscalYear)
                {
                    var currentFy = await GetCurrentFiscalYearAsync(companyId, postingDate);
                    nextNumber = series.GenerateNextNumberForFiscalYear(currentFy, referenceDate, companyAbbr);
                }
                else
                {
                    nextNumber = series.GenerateNextNumber(referenceDate, companyAbbr);
                }

                await _repository.UpdateAsync(series);
                return nextNumber;
            }
            catch (Exception ex) when (attempt < maxRetries - 1 && IsConcurrencyException(ex))
            {
                await Task.Delay(10 * (attempt + 1));
            }
        }

        throw new BusinessException(MyERPDomainErrorCodes.DocumentNumberGenerationFailed)
            .WithData("documentType", documentType);
    }

    private async Task<int> GetCurrentFiscalYearAsync(Guid companyId, DateTime? postingDate = null)
    {
        var targetDay = (postingDate ?? MalaysiaTime.Now).Date;
        var nextDay = targetDay == DateTime.MaxValue.Date ? DateTime.MaxValue : targetDay.AddDays(1);
        var fyQuery = await _fiscalYearRepository.GetQueryableAsync();
        var fy = fyQuery
            .Where(f =>
                f.CompanyId == companyId &&
                f.StartDate < nextDay &&
                f.EndDate >= targetDay)
            .OrderBy(f => f.IsClosed)
            .ThenByDescending(f => f.StartDate)
            .FirstOrDefault();

        // If no FY found, fall back to calendar year
        return fy != null ? fy.StartDate.Year : targetDay.Year;
    }

    private static bool IsConcurrencyException(Exception ex)
    {
        return ex.GetType().Name.Contains("DbUpdateConcurrency")
            || ex.GetType().Name.Contains("DbUpdateException")
            || ex.InnerException?.Message?.Contains("duplicate key") == true
            || ex.InnerException?.Message?.Contains("unique constraint") == true;
    }
}
