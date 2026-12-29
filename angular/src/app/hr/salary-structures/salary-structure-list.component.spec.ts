import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalaryStructureListComponent } from './salary-structure-list.component';
import { SalaryStructureService } from '../../proxy/human-resources/salary-structure.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SalaryStructureListComponent', () => {
  it('surfaces error toast and clears loading when loading salary structures fails', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Structures load failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: SalaryStructureService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalaryStructureListComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Structures load failed');
  });

  it('passes active companyId, filter, and status to getList', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'ss-1', name: 'Exec' }], totalCount: 1 })),
    };

    const injector = Injector.create({
      providers: [
        { provide: SalaryStructureService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalaryStructureListComponent());
    comp.searchTerm = 'Exec';
    comp.statusFilter = 'Active';
    comp.load();

    expect(serviceMock.getList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'co-1',
      filter: 'Exec',
      status: 'Active',
    }));
    expect(comp.structures).toHaveLength(1);
  });
});
