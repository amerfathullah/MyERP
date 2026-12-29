import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalarySlipListComponent } from './salary-slip-list.component';
import { SalarySlipService } from '../../proxy/human-resources/salary-slip.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SalarySlipListComponent', () => {
  it('surfaces error toast and clears loading when loading salary slips fails', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Salary slips load failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: SalarySlipService, useValue: serviceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-ss-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalarySlipListComponent());
    comp.ngOnInit();

    expect(serviceMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-ss-1' }));
    expect(comp.isLoading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Salary slips load failed');
  });

  it('passes search filter and status filter to salarySlipService.getList', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
    };

    const injector = Injector.create({
      providers: [
        { provide: SalarySlipService, useValue: serviceMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-ss-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalarySlipListComponent());
    comp.currentPage = 2;
    comp.onStatusChange('Cancelled');
    expect(comp.currentPage).toBe(0);
    expect(serviceMock.getList).toHaveBeenLastCalledWith(
      expect.objectContaining({ companyId: 'comp-ss-1', status: 'Cancelled', skipCount: 0 })
    );

    comp.onSearch('Aisha');
    expect(serviceMock.getList).toHaveBeenLastCalledWith(
      expect.objectContaining({ companyId: 'comp-ss-1', status: 'Cancelled', filter: 'Aisha' })
    );
  });
});
