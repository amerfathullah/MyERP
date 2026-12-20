import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CostCenterTreeComponent } from './cost-center-tree.component';

describe('CostCenterTreeComponent', () => {
  it('surfaces error toast and clears loading when loadData fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Cost centers unavailable' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: CostCenterService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CostCenterTreeComponent());
    comp.loadData();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Cost centers unavailable');
  });

  it('prefers nested ABP data.detail and data.reason on loadData and save failures', () => {
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic error', data: { detail: 'Company filter required' } } } }))
      ),
      create: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic error', data: { reason: 'Parent cost center must be a group' } } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: CostCenterService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CostCenterTreeComponent());
    comp.loadData();
    expect(toaster.error).toHaveBeenCalledWith('Company filter required');

    comp.formName = 'Operations';
    comp.save();
    expect(toaster.error).toHaveBeenCalledWith('Parent cost center must be a group');
  });
});
