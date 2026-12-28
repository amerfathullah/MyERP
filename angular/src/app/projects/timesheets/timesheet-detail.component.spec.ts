import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { TimesheetDetailComponent } from './timesheet-detail.component';
import { TimesheetService } from '../../proxy/projects/timesheet.service';
import { CompanyService } from '../../proxy/core/company.service';

describe('TimesheetDetailComponent', () => {
  it('surfaces backend error via ToasterService on submit and cancel failures', () => {
    const tsServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'ts-1', status: 0 })),
      submit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Overlapping time logs' } } }))),
      cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Already billed' } } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'ts-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: TimesheetService, useValue: tsServiceMock },
        { provide: CompanyService, useValue: { get: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TimesheetDetailComponent());
    comp.ngOnInit();

    comp.onAction('submit');
    expect(toasterMock.error).toHaveBeenCalledWith('Overlapping time logs');

    comp.onAction('cancel');
    expect(toasterMock.error).toHaveBeenCalledWith('Already billed');
  });

  it('surfaces error toasts when initial load or company currency lookup fails', () => {
    const tsServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'ts-1', companyId: 'comp-1', status: 0 })),
      submit: vi.fn(),
      cancel: vi.fn(),
    };
    const companyMock = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Company lookup failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'ts-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: TimesheetService, useValue: tsServiceMock },
        { provide: CompanyService, useValue: companyMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TimesheetDetailComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Company lookup failed');
  });

  it('offers billing and editing only while time is left to charge', () => {
    const actionsOf = (ts: any) => {
      const injector = Injector.create({
        providers: [
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'ts-1' } } } },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: TimesheetService, useValue: { get: vi.fn().mockReturnValue(of({ id: 'ts-1', ...ts })) } },
          { provide: ConfirmationService, useValue: { warn: vi.fn() } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        ],
      });
      const comp = runInInjectionContext(injector, () => new TimesheetDetailComponent());
      comp.ngOnInit();
      return comp.workflowActions.map(a => a.name);
    };

    expect(actionsOf({ status: 0, totalBillableHours: 4 })).toEqual(['submit', 'edit']);
    expect(actionsOf({ status: 1, totalBillableHours: 4, totalBilledHours: 0 })).toEqual(['bill', 'edit', 'cancel']);
    expect(actionsOf({ status: 1, totalBillableHours: 0, totalBilledHours: 0 })).toEqual(['edit', 'cancel']);
    expect(actionsOf({ status: 4, totalBillableHours: 4, totalBilledHours: 1 })).toEqual(['bill', 'edit']);
    expect(actionsOf({ status: 2, totalBillableHours: 4, totalBilledHours: 4 })).toEqual([]);
    expect(actionsOf({ status: 3, totalBillableHours: 4 })).toEqual([]);
  });
});
