import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { BomStockAnalysisComponent } from './bom-stock-analysis.component';
import { BomStockAnalysisService } from '../../proxy/manufacturing/bom-stock-analysis.service';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';

describe('BomStockAnalysisComponent', () => {
  it('surfaces error toasts when loading BOMs or running analysis fails', () => {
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
      ],
    });

    const comp = runInInjectionContext(injector, () => new BomStockAnalysisComponent());
    comp.ngOnInit();
    expect(toasterMock.error).toHaveBeenCalledWith('BOMs unavailable');

    comp.selectedBomId = 'bom-1';
    comp.analyze();
    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Analysis failed');
  });
});
