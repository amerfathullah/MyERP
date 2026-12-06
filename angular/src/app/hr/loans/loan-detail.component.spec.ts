import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LoanDetailComponent } from './loan-detail.component';
import { LoanService } from '../../proxy/human-resources/loan.service';

describe('LoanDetailComponent', () => {
  it('surfaces error toasts when sanction, disburse, or recordRepayment fails', () => {
    const loanServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'loan-1', emi: 500 })),
      sanction: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Exceeds limit' } } }))),
      disburse: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'No bank account' } } } }))),
      recordRepayment: vi.fn().mockReturnValue(throwError(() => ({}))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'loan-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: LoanService, useValue: loanServiceMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LoanDetailComponent());
    comp.ngOnInit();

    comp.sanction();
    comp.disburse();
    comp.recordRepayment();

    expect(toasterMock.error).toHaveBeenCalledWith('Exceeds limit');
    expect(toasterMock.error).toHaveBeenCalledWith('No bank account');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });

  it('surfaces error toast and clears loading when loading loan fails', () => {
    const loanServiceMock = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Loan load failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'loan-404' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: LoanService, useValue: loanServiceMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LoanDetailComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Loan load failed');
  });
});
