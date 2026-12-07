import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProcurementTrackerComponent } from './procurement-tracker.component';
import { ProcurementTrackerService } from '../../../proxy/purchasing/procurement-tracker.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('ProcurementTrackerComponent', () => {
  it('surfaces backend error via ToasterService when loadReport fails', () => {
    const serviceMock = {
      getReport: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Procurement tracker query failed' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ProcurementTrackerService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProcurementTrackerComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Procurement tracker query failed');
  });
});
