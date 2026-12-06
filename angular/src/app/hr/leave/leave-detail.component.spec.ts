import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LeaveDetailComponent } from './leave-detail.component';
import { LeaveService } from '../../proxy/human-resources/leave.service';

describe('LeaveDetailComponent', () => {
  it('surfaces backend errors via ToasterService on approve, reject, and cancel', () => {
    const leaveServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'lv-1', status: 0 })),
      approve: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Insufficient leave balance' } } }))),
      reject: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Already processed' } } }))),
      cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Payroll locked' } } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'lv-1' } } } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: LeaveService, useValue: leaveServiceMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LeaveDetailComponent());
    comp.ngOnInit();

    comp.approve();
    expect(toasterMock.error).toHaveBeenCalledWith('Insufficient leave balance');

    comp.reject();
    expect(toasterMock.error).toHaveBeenCalledWith('Already processed');

    comp.cancelLeave();
    expect(toasterMock.error).toHaveBeenCalledWith('Payroll locked');
  });

  it('surfaces error toast and clears loading when loading leave detail fails', () => {
    const leaveServiceMock = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Leave not found' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'lv-404' } } } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: LeaveService, useValue: leaveServiceMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LeaveDetailComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Leave not found');
  });
});
