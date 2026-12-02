import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SubcontractingInwardOrderListComponent } from './subcontracting-inward-order-list.component';
import { SubcontractingInwardOrderService } from '../../proxy/purchasing/subcontracting-inward-order.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SubcontractingInwardOrderListComponent', () => {
  it('requires confirmation before cancelling a subcontracting inward order', () => {
    const scioServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      cancel: vi.fn().mockReturnValue(of({})),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: SubcontractingInwardOrderService, useValue: scioServiceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubcontractingInwardOrderListComponent());
    comp.cancelEntry('scio-1');
    expect(scioServiceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancelEntry('scio-1');
    expect(scioServiceMock.cancel).toHaveBeenCalledWith('scio-1');
  });
});
