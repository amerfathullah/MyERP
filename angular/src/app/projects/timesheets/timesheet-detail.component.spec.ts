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
});
