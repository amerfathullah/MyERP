import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PoFulfillmentComponent } from './po-fulfillment.component';
import { PartyPerformanceService } from '../../proxy/core/party-performance.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PoFulfillmentComponent', () => {
  it('surfaces error toasts when loading suppliers or report fails', () => {
    const perfMock = {
      getPoFulfillmentReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Report failed' } } }))),
    };
    const suppMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Suppliers failed' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: PartyPerformanceService, useValue: perfMock },
        { provide: SupplierService, useValue: suppMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PoFulfillmentComponent());
    comp.ngOnInit();

    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Suppliers failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Report failed');
  });
});
