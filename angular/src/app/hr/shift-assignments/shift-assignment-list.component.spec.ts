import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ShiftAssignmentListComponent } from './shift-assignment-list.component';
import { ShiftAssignmentService } from '../../proxy/human-resources/shift-assignment.service';
import { ShiftTypeService } from '../../proxy/human-resources/shift-type.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ShiftAssignmentListComponent', () => {
  it('surfaces error toasts when loading or deleting shift assignments fails', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Assignments load failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Shift in use' } } }))),
    };
    const employeeMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ShiftAssignmentService, useValue: serviceMock },
        { provide: ShiftTypeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShiftAssignmentListComponent());
    comp.ngOnInit();
    expect(comp.loading()).toBe(false);
    expect(serviceMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(toasterMock.error).toHaveBeenCalledWith('Assignments load failed');

    comp.deleteAssignment('sa-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Shift in use');
  });

  it('filters shift types to active company and blocks inverted endDate before startDate', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: vi.fn().mockReturnValue(of({})),
    };
    const shiftTypeMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'st-1', companyId: 'co-1', name: 'Day' },
          { id: 'st-2', companyId: 'co-2', name: 'Foreign' },
        ],
      })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ShiftAssignmentService, useValue: serviceMock },
        { provide: ShiftTypeService, useValue: shiftTypeMock },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShiftAssignmentListComponent());
    comp.ngOnInit();
    expect(comp.shiftTypes().map(s => s.id)).toEqual(['st-1']);

    comp.form.setValue({ employeeId: 'e-1', shiftTypeId: 'st-1', startDate: '2026-08-20', endDate: '2026-08-10' });
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::MyERP:00011');
    expect(serviceMock.create).not.toHaveBeenCalled();
  });
});
