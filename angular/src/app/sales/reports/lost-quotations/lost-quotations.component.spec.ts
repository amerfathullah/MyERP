import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LostQuotationsComponent } from './lost-quotations.component';
import { LostQuotationsService } from '../../../proxy/sales/lost-quotations.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('LostQuotationsComponent', () => {
  it('surfaces backend error via ToasterService when loadReport fails', () => {
    const serviceMock = {
      getReport: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Lost quotations failed' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: LostQuotationsService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LostQuotationsComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Lost quotations failed');
  });
});
