import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService, PermissionService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DunningDetailComponent } from './dunning-detail.component';
import { DunningService } from '../../proxy/sales/dunning.service';

describe('DunningDetailComponent Unpaid Overdue Payments', () => {
  function createComponent(confirmationStatus: Confirmation.Status = Confirmation.Status.confirm) {
    const dunningServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'dun-1', status: 1, customerName: 'Acme' })),
      delete: vi.fn().mockReturnValue(of(undefined)),
      cancel: vi.fn().mockReturnValue(of({ id: 'dun-1', status: 4 })),
      getUnpaidOverduePayments: vi.fn().mockReturnValue(of([
        { salesInvoiceId: 'si-1', invoiceNumber: 'SI-001', overdueDays: 14, outstandingAmount: 500 },
      ])),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'dun-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: DunningService, useValue: dunningServiceMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(confirmationStatus)) } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: PermissionService, useValue: { getGrantedPolicy: () => true } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DunningDetailComponent());
    comp.ngOnInit();
    return { comp, dunningServiceMock };
  }

  it('fetches live unpaid overdue payments and reloads on currency toggle', () => {
    const { comp, dunningServiceMock } = createComponent();
    expect(dunningServiceMock.getUnpaidOverduePayments).toHaveBeenCalledWith('dun-1', false);
    expect(comp.overduePayments()).toHaveLength(1);

    comp.toggleAccountCurrency(true);
    expect(dunningServiceMock.getUnpaidOverduePayments).toHaveBeenCalledWith('dun-1', true);
  });

  it('surfaces toaster error when loading dunning or overdue payments fails', () => {
    const dunningServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'dun-1', status: 1, customerName: 'Acme' })),
      getUnpaidOverduePayments: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Overdue query failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'dun-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: DunningService, useValue: dunningServiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: PermissionService, useValue: { getGrantedPolicy: () => true } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DunningDetailComponent());
    comp.ngOnInit();

    expect(comp.overduePayments()).toEqual([]);
    expect(toasterMock.error).toHaveBeenCalledWith('Overdue query failed');
  });

  it('requires confirmation before cancelling a dunning notice', () => {
    const dismissed = createComponent(Confirmation.Status.reject);
    dismissed.comp.action('cancel');
    expect(dismissed.dunningServiceMock.cancel).not.toHaveBeenCalled();

    const confirmed = createComponent(Confirmation.Status.confirm);
    confirmed.comp.action('cancel');
    expect(confirmed.dunningServiceMock.cancel).toHaveBeenCalledWith('dun-1');
  });

  it('requires confirmation before deleting a draft', () => {
    const dismissed = createComponent(Confirmation.Status.reject);
    dismissed.comp.deleteDraft();
    expect(dismissed.dunningServiceMock.delete).not.toHaveBeenCalled();

    const confirmed = createComponent(Confirmation.Status.confirm);
    confirmed.comp.deleteDraft();
    expect(confirmed.dunningServiceMock.delete).toHaveBeenCalledWith('dun-1');
  });

  it('reloads dunning when route paramMap id changes so actions target the displayed dunning', async () => {
    const { BehaviorSubject } = await import('rxjs');
    const paramMap$ = new BehaviorSubject<{ get: (k: string) => string | null }>({ get: (k: string) => (k === 'id' ? 'dun-old' : null) });
    const dunningServiceMock = {
      get: vi.fn((id: string) => of({ id, status: 1, customerName: `Customer ${id}` })),
      getUnpaidOverduePayments: vi.fn().mockReturnValue(of([])),
      resolve: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { paramMap: paramMap$.asObservable() } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: DunningService, useValue: dunningServiceMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: PermissionService, useValue: { getGrantedPolicy: () => true } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DunningDetailComponent());
    comp.ngOnInit();
    expect(comp.d?.id).toBe('dun-old');

    paramMap$.next({ get: (k: string) => (k === 'id' ? 'dun-new' : null) });
    expect(comp.d?.id).toBe('dun-new');
    expect(dunningServiceMock.get).toHaveBeenCalledWith('dun-new');

    comp.action('resolve');
    expect(dunningServiceMock.resolve).toHaveBeenCalledWith('dun-new');
    comp.ngOnDestroy();
  });
});
