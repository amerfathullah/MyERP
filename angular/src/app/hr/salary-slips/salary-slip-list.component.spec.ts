import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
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
});
