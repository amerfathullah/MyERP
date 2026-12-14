import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LandedCostListComponent } from './landed-cost-list.component';
import { LandedCostVoucherService } from '../../proxy/inventory/landed-cost-voucher.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('LandedCostListComponent', () => {
  it('surfaces toaster error and clears loading when fetching landed cost vouchers fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const lcvMock = { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'LCV load failed' } } }))) };
    const injector = Injector.create({
      providers: [
        { provide: LandedCostVoucherService, useValue: lcvMock },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-lcv-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new LandedCostListComponent());
    comp.ngOnInit();

    expect(lcvMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-lcv-1', skipCount: 0, maxResultCount: 20 }));
    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('LCV load failed');
  });
});
