using System;

namespace MyERP.Assets;

/// <summary>Depreciation terms of one finance book row, as entered on a draft asset.</summary>
public record AssetFinanceBookTerms(
    Guid? FinanceBookId,
    DepreciationMethod Method,
    int UsefulLifeMonths,
    int FrequencyMonths,
    decimal Rate = 0m,
    DateTime? DepreciationStartDate = null,
    decimal ExpectedValueAfterUsefulLife = 0m);
