import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalarySlipDetailComponent } from './salary-slip-detail.component';
import { SalarySlipService } from '../../proxy/human-resources/salary-slip.service';

describe('SalarySlipDetailComponent', () => {
  function setup(getObs = of({ id: 'slip-1', status: 1, totalWorkingDays: 22, paymentDays: 20, leavesWithoutPay: 2 } as any)) {
    const salarySlipService = {
      get: vi.fn().mockReturnValue(getObs),
      submit: vi.fn().mockReturnValue(of({ id: 'slip-1', status: 1 })),
      cancel: vi.fn().mockReturnValue(of({ id: 'slip-1', status: 2 })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
    const router = { navigate: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'slip-1' } } } },
        { provide: Router, useValue: router },
        { provide: SalarySlipService, useValue: salarySlipService },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalarySlipDetailComponent());
    return { comp, salarySlipService, toaster, confirmation, router };
  }

  it('sets loadFailed and surfaces error toast when loading slip fails', () => {
    const { comp, toaster } = setup(
      throwError(() => ({ error: { error: { message: 'Slip not found' } } }))
    );

    comp.ngOnInit();

    expect(comp.loadFailed()).toBe(true);
    expect(comp.slip()).toBeNull();
    expect(toaster.error).toHaveBeenCalledWith('Slip not found');
  });

  it('loads working day metrics and cancels after confirmation', () => {
    const { comp, salarySlipService, toaster } = setup();

    comp.ngOnInit();
    expect(comp.loadFailed()).toBe(false);
    expect(comp.slip()?.totalWorkingDays).toBe(22);
    expect(comp.slip()?.paymentDays).toBe(20);
    expect(comp.slip()?.leavesWithoutPay).toBe(2);

    comp.cancelSlip();
    expect(salarySlipService.cancel).toHaveBeenCalledWith('slip-1');
    expect(toaster.success).toHaveBeenCalledWith('::SuccessfullyCancelled');
  });
});
