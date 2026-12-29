import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalaryStructureFormComponent } from './salary-structure-form.component';
import { SalaryStructureService, SalaryComponentService } from '../../proxy/human-resources';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SalaryStructureFormComponent', () => {
  it('passes active companyId from CompanyContextService when creating a salary structure', () => {
    const createMock = vi.fn().mockReturnValue(of({ id: 'ss-1' }));

    const injector = Injector.create({
      providers: [
        { provide: SalaryStructureService, useValue: { create: createMock } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalaryStructureFormComponent());
    comp.form.name = 'Standard Monthly';
    comp.save();

    expect(createMock).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      name: 'Standard Monthly',
    }));
  });

  it('loads existing salary structure on edit route, applies component selection, and calls update', () => {
    const getMock = vi.fn().mockReturnValue(of({
      id: 'ss-edit',
      companyId: 'comp-1',
      name: 'Executive Monthly',
      payrollFrequency: 'Monthly',
      isHourlyBased: false,
      isActive: true,
      details: [{ salaryComponentId: 'sc-1', componentName: 'EPF', componentType: 1, amount: 0, formula: 'B * 0.11' }],
    }));
    const updateMock = vi.fn().mockReturnValue(of({ id: 'ss-edit' }));
    const compListMock = vi.fn().mockReturnValue(of({
      items: [{ id: 'sc-1', name: 'EPF Employee', componentType: 1 }],
      totalCount: 1,
    }));

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'ss-edit' } } } },
        { provide: SalaryStructureService, useValue: { get: getMock, update: updateMock } },
        { provide: SalaryComponentService, useValue: { getList: compListMock } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalaryStructureFormComponent());
    comp.ngOnInit();

    expect(comp.editId).toBe('ss-edit');
    expect(comp.form.name).toBe('Executive Monthly');
    expect(comp.form.details[0].componentType).toBe(1);

    comp.onComponentSelected(comp.form.details[0], 'sc-1');
    expect(comp.form.details[0].componentName).toBe('EPF Employee');

    comp.save();
    expect(updateMock).toHaveBeenCalledWith('ss-edit', expect.objectContaining({
      name: 'Executive Monthly',
      details: [expect.objectContaining({
        salaryComponentId: 'sc-1',
        componentName: 'EPF Employee',
        componentType: 1,
        isFormulaBasedAmount: true,
      })],
    }));
  });
});
