import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DunningService } from '../../proxy/sales/dunning.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { DunningListComponent } from './dunning-list.component';

describe('DunningListComponent', () => {
  function createComponent() {
    const service = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      autoGenerate: vi.fn(),
    };
    const toaster = { success: vi.fn(), warn: vi.fn(), info: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: DunningService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });
    const comp = runInInjectionContext(injector, () => new DunningListComponent());
    return { comp, service, toaster };
  }

  it('surfaces error toast and clears isLoading when load fails', () => {
    const { comp, service, toaster } = createComponent();
    service.getList.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Dunnings query failed' } } }))
    );

    comp.load();

    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Dunnings query failed');
  });

  it('surfaces backend error message when autoGenerate fails', () => {
    const { comp, service, toaster } = createComponent();
    service.autoGenerate.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Company closed' } } }))
    );

    comp.runAutoGenerate();

    // Blank charges leave the fee and rate to the default Dunning Type
    expect(service.autoGenerate).toHaveBeenCalledWith({
      companyId: 'comp-1', interestRatePerAnnum: null, dunningFeePerCustomer: null,
    });
    expect(comp.isGenerating()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Company closed');
  });
});
