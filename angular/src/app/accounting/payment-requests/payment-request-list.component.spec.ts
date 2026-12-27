import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { PaymentRequestListComponent } from './payment-request-list.component';
import { PaymentRequestService } from '../../proxy/accounting/payment-request.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PaymentRequestListComponent', () => {
  it('surfaces error toast when loading payment requests fails', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Load payment requests failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: PaymentRequestService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentRequestListComponent());
    comp.ngOnInit();

    expect(service.getList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      skipCount: 0,
      maxResultCount: 20,
    }));
    expect(toaster.error).toHaveBeenCalledWith('Load payment requests failed');
  });

  it('surfaces nested ABP data.detail error when loading payment requests fails', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({
          error: { error: { message: 'Generic failure', data: { detail: 'Company payment gateway disabled' } } },
        })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: PaymentRequestService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentRequestListComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Company payment gateway disabled');
  });

  it('paginates with skipCount and resets page on filter change', () => {
    const service = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 45 })),
    };
    const injector = Injector.create({
      providers: [
        { provide: PaymentRequestService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-2' } },
        { provide: ToasterService, useValue: { error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentRequestListComponent());
    comp.ngOnInit();
    expect(comp.totalCount()).toBe(45);

    comp.onPageChange({ pageIndex: 2, pageSize: 20 });
    expect(service.getList).toHaveBeenLastCalledWith(expect.objectContaining({
      companyId: 'comp-2',
      skipCount: 40,
      maxResultCount: 20,
    }));

    comp.statusFilter = 'Initiated';
    comp.onFilterChange();
    expect(comp.currentPage).toBe(0);
    expect(service.getList).toHaveBeenLastCalledWith(expect.objectContaining({
      companyId: 'comp-2',
      status: 'Initiated',
      skipCount: 0,
      maxResultCount: 20,
    }));
  });

  it('maps Failed status label/class and deletes draft after confirmation', () => {
    const service = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'pr-1', status: 0 }], totalCount: 1 })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: PaymentRequestService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentRequestListComponent());
    expect(comp.getStatusLabel(4)).toBe('Failed');
    expect(comp.getStatusClass(4)).toContain('bg-warning');

    comp.deleteDraft({ id: 'pr-1', status: 0 });
    expect(service.delete).toHaveBeenCalledWith('pr-1');
    expect(toaster.success).toHaveBeenCalled();
  });
});
