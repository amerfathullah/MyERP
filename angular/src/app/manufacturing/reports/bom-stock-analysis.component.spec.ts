import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BomStockAnalysisComponent } from './bom-stock-analysis.component';
import { BomStockAnalysisService } from '../../proxy/manufacturing/bom-stock-analysis.service';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BomStockAnalysisComponent', () => {
  it('surfaces error toasts when loading BOMs or running analysis fails and scopes BOM lookup to company', () => {
    const mfgMock = {
      getBomList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'BOMs unavailable' } } }))),
    };
    const analysisMock = {
      getAnalysis: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Analysis failed' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: BomStockAnalysisService, useValue: analysisMock },
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BomStockAnalysisComponent());
    comp.ngOnInit();
    expect(mfgMock.getBomList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(toasterMock.error).toHaveBeenCalledWith('BOMs unavailable');

    comp.selectedBomId = 'bom-1';
    comp.analyze();
    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Analysis failed');
  });
});
