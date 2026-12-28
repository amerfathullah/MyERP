import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { RoutingListComponent } from './routing-list.component';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';

describe('RoutingListComponent', () => {
  it('shows error toast when deleteRouting fails and sums operatingCost across operations', () => {
    const mfgMock = {
      getRoutingList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      deleteRouting: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Referenced by BOM' } } }))),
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

    const comp = runInInjectionContext(injector, () => new RoutingListComponent());
    comp.ngOnInit();

    expect(comp.totalCost({ operations: [{ operatingCost: 40 }, { operatingCost: 25.5 }] })).toBe(65.5);

    comp.delete({ id: 'rt-1', name: 'Main' });
    expect(toasterMock.error).toHaveBeenCalledWith('Referenced by BOM');
  });
});
