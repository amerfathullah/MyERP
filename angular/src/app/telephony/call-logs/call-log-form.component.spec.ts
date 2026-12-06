import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CallLogFormComponent } from './call-log-form.component';
import { CallLogService } from '../../proxy/telephony/call-log.service';
import { TelephonyCallTypeService } from '../../proxy/telephony/telephony-call-type.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';

describe('CallLogFormComponent', () => {
  it('surfaces error toasts when customer or employee lookup fails on init', () => {
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: CallLogService, useValue: { get: vi.fn(), create: vi.fn(), update: vi.fn() } },
        { provide: TelephonyCallTypeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })), get: vi.fn() } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Customers failed' } } }))) } },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Employees failed' } } }))) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CallLogFormComponent());
    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Customers failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Employees failed');
  });
});
