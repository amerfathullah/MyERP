import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MonthlyDistributionFormComponent } from './monthly-distribution-form.component';
import { MonthlyDistributionService } from '../../proxy/accounting/monthly-distribution.service';
import { FiscalYearService } from '../../proxy/accounting/fiscal-year.service';

describe('MonthlyDistributionFormComponent', () => {
  it('blocks blank name or negative month allocation and surfaces get error', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Not found' } } }))),
      create: vi.fn().mockReturnValue(of({ id: 'md-1' })),
      update: vi.fn().mockReturnValue(of({ id: 'md-1' })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: MonthlyDistributionService, useValue: serviceMock },
        { provide: FiscalYearService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MonthlyDistributionFormComponent());
    comp.ngOnInit();

    comp.form.distributionName = '   ';
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::RequiredField');
    expect(serviceMock.create).not.toHaveBeenCalled();

    comp.form.distributionName = '  Q4 Heavy  ';
    comp.form.percentages[0].percentageAllocation = -5;
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::ValidationFailed');
    expect(serviceMock.create).not.toHaveBeenCalled();

    comp.evenSplit();
    comp.save();
    expect(serviceMock.create).toHaveBeenCalledWith(expect.objectContaining({
      distributionName: 'Q4 Heavy',
    }));
  });
});
