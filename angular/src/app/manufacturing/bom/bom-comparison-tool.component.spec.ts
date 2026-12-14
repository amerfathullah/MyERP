import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { of, throwError } from 'rxjs';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { BomComparisonToolComponent } from './bom-comparison-tool.component';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('BomComparisonToolComponent', () => {
  it('extracts ABP nested error detail/message on compare failure', () => {
    const serviceMock = {
      getBomList: vi.fn().mockReturnValue(of({ items: [] })),
      getBomDiff: vi.fn().mockReturnValue(throwError(() => ({
        error: { error: { data: { detail: 'BOMs belong to different companies.' }, message: 'Validation failed' } },
      }))),
    };
    const toasterMock = { error: vi.fn(), success: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ManufacturingService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BomComparisonToolComponent());
    comp.form.patchValue({ bomId1: 'bom-1', bomId2: 'bom-2' });
    comp.compare();

    expect(toasterMock.error).toHaveBeenCalledWith('BOMs belong to different companies.');
    expect(comp.isSubmitting()).toBe(false);
  });
});
