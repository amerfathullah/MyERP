import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { BankGuaranteeDetailComponent } from './bank-guarantee-detail.component';
import { BankGuaranteeService } from '../../proxy/accounting/bank-guarantee.service';

describe('BankGuaranteeDetailComponent', () => {
  function setup() {
    const router = { navigate: vi.fn() };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(of({
        id: 'bg-1',
        status: 0,
        referenceDocType: 'SalesOrder',
        referenceDocId: 'so-1',
        bankGuaranteeNumber: 'BG-001',
      })),
      submit: vi.fn().mockReturnValue(of({ id: 'bg-1', status: 1 })),
      cancel: vi.fn().mockReturnValue(of({ id: 'bg-1', status: 4 })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'bg-1' } } } },
        { provide: Router, useValue: router },
        { provide: BankGuaranteeService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new BankGuaranteeDetailComponent());
    comp.ngOnInit();
    return { comp, service, router, toaster };
  }

  it('resolves order routes and runs submit, cancel, and delete transitions', () => {
    const { comp, service, router } = setup();

    expect(comp.referenceRoute({ referenceDocType: 'SalesOrder', referenceDocId: 'so-1' })).toEqual(['/sales/orders', 'so-1']);
    expect(comp.referenceRoute({ referenceDocType: 'PurchaseOrder', referenceDocId: 'po-1' })).toEqual(['/purchasing/orders', 'po-1']);

    comp.submit();
    expect(service.submit).toHaveBeenCalledWith('bg-1');
    expect(comp.entity()?.status).toBe(1);

    comp.cancel();
    expect(service.cancel).toHaveBeenCalledWith('bg-1');
    expect(comp.entity()?.status).toBe(4);

    comp.remove();
    expect(service.delete).toHaveBeenCalledWith('bg-1');
    expect(router.navigate).toHaveBeenCalledWith(['/accounting/bank-guarantees']);
  });
});
