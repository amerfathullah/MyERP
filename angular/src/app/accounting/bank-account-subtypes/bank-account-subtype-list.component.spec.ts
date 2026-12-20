import { describe, it, expect, vi, beforeEach } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { of, throwError } from 'rxjs';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { BankAccountSubtypeListComponent } from './bank-account-subtype-list.component';
import { BankAccountSubtypeService } from '../../proxy/accounting/bank-account-subtype.service';

describe('BankAccountSubtypeListComponent', () => {
  let serviceMock: any;
  let confirmationMock: any;
  let toasterMock: any;

  function createComponent(): BankAccountSubtypeListComponent {
    const injector = Injector.create({
      providers: [
        { provide: BankAccountSubtypeService, useValue: serviceMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });
    return runInInjectionContext(injector, () => new BankAccountSubtypeListComponent());
  }

  beforeEach(() => {
    serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
    toasterMock = { success: vi.fn(), error: vi.fn() };
  });

  it('surfaces nested ABP data.detail and data.reason errors on delete failure', () => {
    serviceMock.delete
      .mockReturnValueOnce(throwError(() => ({ error: { error: { data: { detail: 'Subtype referenced by bank accounts' }, message: 'Generic error' } } })))
      .mockReturnValueOnce(throwError(() => ({ error: { error: { data: { reason: 'Cannot delete system subtype' }, message: 'Delete failed' } } })));

    const comp = createComponent();
    comp.delete({ id: 'sub-1' } as any);
    comp.delete({ id: 'sub-2' } as any);

    expect(toasterMock.error).toHaveBeenCalledWith('Subtype referenced by bank accounts');
    expect(toasterMock.error).toHaveBeenCalledWith('Cannot delete system subtype');
  });
});
