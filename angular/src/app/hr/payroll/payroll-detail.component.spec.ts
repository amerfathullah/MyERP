import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PayrollDetailComponent } from './payroll-detail.component';
import { PayrollService } from '../../proxy/human-resources/payroll.service';
import { AccountService } from '../../proxy/accounting/account.service';

describe('PayrollDetailComponent', () => {
  it('requires confirmation before cancelling a payroll entry', () => {
    const payrollServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'pay-1', status: 'Submitted' })),
      cancel: vi.fn().mockReturnValue(of({ id: 'pay-1', status: 'Cancelled' })),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'pay-1' } } } },
        { provide: PayrollService, useValue: payrollServiceMock },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PayrollDetailComponent());
    comp.entry = { id: 'pay-1', status: 'Submitted' } as any;
    comp.onWorkflowAction('cancel');
    expect(payrollServiceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.onWorkflowAction('cancel');
    expect(payrollServiceMock.cancel).toHaveBeenCalledWith('pay-1');
  });
});
