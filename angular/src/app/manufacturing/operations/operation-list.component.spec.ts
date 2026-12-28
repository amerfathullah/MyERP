import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { OperationListComponent } from './operation-list.component';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';

describe('OperationListComponent', () => {
  it('shows error toast when deleteOperation fails', () => {
    const mfgMock = {
      getOperationList: vi.fn().mockReturnValue(of({ items: [{ id: 'op-1', name: 'Cut', isActive: true }], totalCount: 1 })),
      deleteOperation: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'In use by routing' } } }))),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ManufacturingService, useValue: mfgMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new OperationListComponent());
    comp.ngOnInit();
    comp.delete({ id: 'op-1', name: 'Cut' });

    expect(toasterMock.error).toHaveBeenCalledWith('In use by routing');
  });
});
