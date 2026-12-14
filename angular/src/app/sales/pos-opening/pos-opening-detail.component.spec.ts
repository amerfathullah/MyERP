import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PosOpeningDetailComponent } from './pos-opening-detail.component';
import { PosOpeningService } from '../../proxy/sales/pos-opening.service';

describe('PosOpeningDetailComponent', () => {
  it('surfaces error toast when cancelEntry fails after confirmation', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'poe-1', status: 'Open' })),
      cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Shift has closing entry' } } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { params: { id: 'poe-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: PosOpeningService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PosOpeningDetailComponent());
    comp.ngOnInit();
    comp.cancelEntry();

    expect(serviceMock.cancel).toHaveBeenCalledWith('poe-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Shift has closing entry');

    serviceMock.get.mockReturnValueOnce(
      throwError(() => ({ error: { error: { data: { detail: 'Opening entry not found' } } } }))
    );
    comp.loadEntry();
    expect(toasterMock.error).toHaveBeenLastCalledWith('Opening entry not found');
  });
});
