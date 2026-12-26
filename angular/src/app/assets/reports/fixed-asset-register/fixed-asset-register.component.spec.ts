import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetReportingService } from '../../../proxy/assets/asset-reporting.service';
import { CompanyService } from '../../../proxy/core/company.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';
import {
  FixedAssetRegisterComponent,
  aggregateFixedAssetChartPeriodsByDate,
  calculateFixedAssetTotals,
  filterFixedAssetRows,
} from './fixed-asset-register.component';
import type { FixedAssetRegisterRowDto } from '../../../proxy/assets/models';

describe('FixedAssetRegisterComponent', () => {
  const sampleRows: FixedAssetRegisterRowDto[] = [
    {
      assetNumber: 'AST-0001',
      assetName: 'CNC Lathe',
      assetCategoryName: 'Machinery',
      costCenterName: 'Production',
      location: 'Plant A',
      status: 'Submitted',
      grossPurchaseAmount: 50000,
      openingAccumulatedDepreciation: 5000,
      depreciatedAmount: 2500,
      revaluationAmount: 1000,
      assetValue: 43500,
    },
    {
      assetNumber: 'AST-0002',
      assetName: 'Office Laptop',
      assetCategoryName: 'IT Equipment',
      costCenterName: 'HQ',
      location: 'Floor 3',
      status: 'Submitted',
      grossPurchaseAmount: 6000,
      openingAccumulatedDepreciation: 1000,
      depreciatedAmount: 500,
      revaluationAmount: 0,
      assetValue: 4500,
    },
  ];

  it('filters rows across asset number, category, and location', () => {
    expect(filterFixedAssetRows(undefined, '')).toEqual([]);
    expect(filterFixedAssetRows(sampleRows, '')).toHaveLength(2);
    expect(filterFixedAssetRows(sampleRows, 'plant a')).toHaveLength(1);
    expect(filterFixedAssetRows(sampleRows, 'AST-0002')[0].assetName).toBe('Office Laptop');
  });

  it('calculates column totals accurately', () => {
    const totals = calculateFixedAssetTotals(sampleRows);
    expect(totals.grossPurchaseAmount).toBe(56000);
    expect(totals.openingAccumulatedDepreciation).toBe(6000);
    expect(totals.depreciatedAmount).toBe(3000);
    expect(totals.revaluationAmount).toBe(1000);
    expect(totals.assetValue).toBe(48000);
  });

  it('surfaces error toast and clears loading when loadReport fails', () => {
    const reporting = {
      getFixedAssetRegister: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Asset register query failed' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: AssetReportingService, useValue: reporting },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new FixedAssetRegisterComponent());
    comp.companyId = 'comp-1';
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Asset register query failed');
  });

  it('matches chart periods by inclusive date range for mid-month fiscal years (PR #72388)', () => {
    const periods = [
      { label: '15 Jan 2026 - 14 Feb 2026', fromDate: '2026-01-15', toDate: '2026-02-14' },
      { label: '15 Feb 2026 - 14 Mar 2026', fromDate: '2026-02-15', toDate: '2026-03-14' },
    ];
    const rows: FixedAssetRegisterRowDto[] = [
      { purchaseDate: '2026-02-05T00:00:00Z', assetValue: 1000, depreciatedAmount: 100 },
      { purchaseDate: '2026-02-20T00:00:00Z', assetValue: 2500, depreciatedAmount: 250 },
      { purchaseDate: undefined, assetValue: 9999, depreciatedAmount: 999 },
    ];

    const chart = aggregateFixedAssetChartPeriodsByDate(rows, periods, 'purchaseDate');
    expect(chart).toEqual([
      { label: '15 Jan 2026 - 14 Feb 2026', assetValue: 1000, depreciatedAmount: 100 },
      { label: '15 Feb 2026 - 14 Mar 2026', assetValue: 2500, depreciatedAmount: 250 },
    ]);
  });
});
