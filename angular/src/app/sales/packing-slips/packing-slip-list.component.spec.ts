import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PackingSlipListComponent } from './packing-slip-list.component';
import { PackingSlipService } from '../../proxy/sales/packing-slip.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PackingSlipListComponent', () => {
  function createComponent() {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      submit: vi.fn().mockReturnValue(of(void 0)),
      cancel: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: PackingSlipService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-ps-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PackingSlipListComponent());
    return { comp, serviceMock, toasterMock };
  }

  it('surfaces error toast when submit or cancel fails', () => {
    const { comp, serviceMock, toasterMock } = createComponent();
    comp.loadData();
    expect(serviceMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-ps-1' }));
    serviceMock.submit.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Overpacked qty' } } })));
    serviceMock.cancel.mockReturnValueOnce(throwError(() => ({})));

    comp.submit({ id: 'ps-1' } as any);
    comp.cancel({ id: 'ps-1' } as any);

    expect(toasterMock.error).toHaveBeenCalledWith('Overpacked qty');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });
});
