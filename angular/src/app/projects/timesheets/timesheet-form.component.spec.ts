import { describe, it, expect, vi } from 'vitest';
import { of, throwError } from 'rxjs';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { TimesheetFormComponent } from './timesheet-form.component';
import { TimesheetService } from '../../proxy/projects/timesheet.service';
import { CompanyService } from '../../proxy/core/company.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('TimesheetFormComponent', () => {
  it('resolves base currency labels from the selected Company currency (ERPNext PR #69400), scopes employee lookups by companyId, and auto-fills employeeName on selection', () => {
    const employeeMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'emp-1', employeeId: 'EMP-001', fullName: 'Aina Rahman' },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: TimesheetService, useValue: { create: vi.fn() } },
        {
          provide: CompanyService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [
                { id: 'comp-my', name: 'MY Corp', currencyCode: 'MYR' },
                { id: 'comp-sg', name: 'SG Corp', currencyCode: 'SGD' },
              ],
            })),
          },
        },
        {
          provide: EmployeeService,
          useValue: employeeMock,
        },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-sg' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TimesheetFormComponent());
    comp.ngOnInit();

    expect(comp.companyCurrency).toBe('SGD');
    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-sg' }));

    comp.form.patchValue({ companyId: 'comp-my' });
    expect(comp.companyCurrency).toBe('MYR');
    expect(employeeMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-my' }));

    comp.form.patchValue({ employeeId: 'emp-1' });
    comp.onEmployeeSelected();
    expect(comp.form.get('employeeName')?.value).toBe('Aina Rahman');
  });

  it('surfaces error toasts when company or employee lookup fails on init', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: TimesheetService, useValue: { create: vi.fn() } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Companies failed' } } }))) } },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Employees failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => '' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TimesheetFormComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Companies failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Employees failed');
  });

  function build(service: any, id: string | null = null, extra: any[] = []) {
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => id } } } },
        { provide: TimesheetService, useValue: service },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'c-1', currencyCode: 'MYR' }] })) } },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'c-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        ...extra,
      ],
    });
    const comp = runInInjectionContext(injector, () => new TimesheetFormComponent());
    comp.ngOnInit();
    return comp;
  }

  it('keeps hours, end time and billing hours in step', () => {
    const comp = build({ create: vi.fn() });
    const row = comp.rows[0];
    row.patchValue({ fromTime: '2026-03-02T22:30' });
    comp.onHoursFocus(row);
    row.patchValue({ hours: 3 });
    comp.onStartOrHoursChanged(row);
    expect(row.value.toTime).toBe('2026-03-03T01:30');
    expect(row.value.billingHours).toBe(3);

    // A typed billing figure stays when the hours change again
    row.patchValue({ billingHours: 2, billingRate: 100 });
    comp.onHoursFocus(row);
    row.patchValue({ toTime: '2026-03-03T02:30' });
    comp.onEndChanged(row);
    expect(row.value.hours).toBe(4);
    expect(row.value.billingHours).toBe(2);
    expect(comp.totalBillingAmount).toBe(200);

    comp.addRow();
    expect(comp.rows[1].value.fromTime).toBe('2026-03-03T02:30');
  });

  it('sends wall-clock times, row links and a date range taken from the logs', () => {
    const create = vi.fn().mockReturnValue(of({ id: 'ts-9' }));
    const comp = build({ create });
    comp.form.patchValue({ employeeId: 'emp-1' });
    comp.rows[0].patchValue({
      activityType: 'Development', fromTime: '2026-03-02T22:30', toTime: '2026-03-03T01:30', hours: 3, projectId: 'p-1', taskId: 't-1', isCompleted: true,
    });
    comp.save();

    const input = create.mock.calls[0][0];
    expect(input.startDate).toBe('2026-03-02');
    expect(input.endDate).toBe('2026-03-03');
    expect(input.exchangeRate).toBe(1);
    expect(input.details[0]).toMatchObject({
      fromTime: '2026-03-02T22:30', toTime: '2026-03-03T01:30', projectId: 'p-1', taskId: 't-1', isCompleted: true,
    });
  });

  it('locks billed logs on edit but still sends them back with their id', () => {
    const update = vi.fn().mockReturnValue(of({ id: 'ts-1' }));
    const getTasks = vi.fn().mockReturnValue(of([
      { id: 't-1', subject: 'Build', status: 0 },
      { id: 't-2', subject: 'Phase', status: 0, isGroup: true },
      { id: 't-3', subject: 'Dropped', status: 5 },
    ]));
    const log = { activityType: 'Development', fromTime: '2026-03-02T09:00:00', toTime: '2026-03-02T11:00:00', hours: 2, billingHours: 2, isBillable: true, billingRate: 100, projectId: 'p-1' };
    const comp = build({
      update,
      get: vi.fn().mockReturnValue(of({
        id: 'ts-1', companyId: 'c-1', employeeId: 'emp-1', currency: 'USD', exchangeRate: 4,
        details: [{ ...log, id: 'd-1', salesInvoiceId: 'si-1' }, { ...log, id: 'd-2' }],
      })),
    }, 'ts-1', [{ provide: ProjectService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })), getTasks } }]);

    expect(comp.hasBilledRows).toBe(true);
    expect(comp.rows[0].disabled).toBe(true);
    expect(comp.rows[1].enabled).toBe(true);
    expect(comp.form.get('currency')?.disabled).toBe(true);
    expect(getTasks).toHaveBeenCalledTimes(1);
    expect(comp.tasksOf(comp.rows[1]).map(t => t.id)).toEqual(['t-1']);

    comp.save();
    const [id, input] = update.mock.calls[0];
    expect(id).toBe('ts-1');
    expect(input.details.map((d: any) => d.id)).toEqual(['d-1', 'd-2']);
    expect(input.currency).toBe('USD');
    expect(input.exchangeRate).toBe(4);
  });
});
