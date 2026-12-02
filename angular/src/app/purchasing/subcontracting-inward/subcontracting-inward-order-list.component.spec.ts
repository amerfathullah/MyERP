import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SubcontractingInwardOrderListComponent } from './subcontracting-inward-order-list.component';
import { SubcontractingInwardOrderService } from '../../proxy/purchasing/subcontracting-inward-order.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SubcontractingInwardOrderListComponent', () => {
  function createComponent(confirmStatus = Confirmation.Status.reject) {
    const scioServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      submit: vi.fn().mockReturnValue(of({})),
      close: vi.fn().mockReturnValue(of({})),
      cancel: vi.fn().mockReturnValue(of({})),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(confirmStatus)) };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: SubcontractingInwardOrderService, useValue: scioServiceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubcontractingInwardOrderListComponent());
    return { comp, scioServiceMock, confirmationMock, toasterMock };
  }

  it('requires confirmation before cancelling or closing a subcontracting inward order', () => {
    const { comp, scioServiceMock, confirmationMock } = createComponent(Confirmation.Status.reject);
    comp.cancelEntry('scio-1');
    comp.close('scio-1');
    expect(scioServiceMock.cancel).not.toHaveBeenCalled();
    expect(scioServiceMock.close).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancelEntry('scio-1');
    expect(scioServiceMock.cancel).toHaveBeenCalledWith('scio-1');

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.close('scio-1');
    expect(scioServiceMock.close).toHaveBeenCalledWith('scio-1');
  });

  it('surfaces error toast when close fails', () => {
    const { comp, scioServiceMock, toasterMock } = createComponent(Confirmation.Status.confirm);
    scioServiceMock.close.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Pending receipts' } } })));
    comp.close('scio-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Pending receipts');
  });
});
