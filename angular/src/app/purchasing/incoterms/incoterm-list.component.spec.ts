import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { IncotermListComponent } from './incoterm-list.component';
import { IncotermService } from '../../proxy/purchasing/incoterm.service';

describe('IncotermListComponent', () => {
  it('surfaces backend errors via ToasterService on load and delete failures', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Incoterms load failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Incoterm in use' } } }))),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: IncotermService, useValue: serviceMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new IncotermListComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Incoterms load failed');

    comp.delete({ id: 'inc-1', code: 'FOB', title: 'Free On Board' } as any);
    expect(toasterMock.error).toHaveBeenCalledWith('Incoterm in use');
  });
});
