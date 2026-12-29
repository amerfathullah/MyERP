import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PayrollListComponent } from './payroll-list.component';
import { PayrollStore } from '../store/payroll.store';
import { CompanyService } from '../../proxy/core/company.service';
import { PayrollService } from '../../proxy/human-resources/payroll.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PayrollListComponent', () => {
  it('surfaces error toast and clears isRunningPayroll when runPayroll fails', () => {
    const payrollService = {
      create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'No active employees' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: PayrollStore, useValue: { load: vi.fn() } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PayrollService, useValue: payrollService },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PayrollListComponent());
    comp.createForm.patchValue({ companyId: 'co-1', year: 2026, month: 6 });

    comp.runPayroll();

    expect(comp.isRunningPayroll).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('No active employees');
  });

  it('surfaces error toast and clears isLoadingPreview when previewEmployees fails', () => {
    const payrollService = {
      getEmployeePreview: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Preview failed' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: PayrollStore, useValue: { load: vi.fn() } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PayrollService, useValue: payrollService },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PayrollListComponent());
    comp.createForm.patchValue({ companyId: 'co-1', year: 2026, month: 6 });

    comp.previewEmployees();

    expect(comp.isLoadingPreview).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Preview failed');
  });

  it('scopes payroll list and defaults createForm companyId from CompanyContextService', () => {
    const storeMock = { load: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: PayrollStore, useValue: storeMock },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: PayrollService, useValue: {} },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-ctx-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PayrollListComponent());
    comp.ngOnInit();

    expect(comp.createForm.controls.companyId.value).toBe('co-ctx-1');
    expect(storeMock.load).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-ctx-1' }));
  });
});
