import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalaryStructureFormComponent } from './salary-structure-form.component';
import { SalaryStructureService } from '../../proxy/human-resources';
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
});
