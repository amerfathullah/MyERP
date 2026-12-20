import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { FinanceBookListComponent } from './finance-book-list.component';
import { FinanceBookService } from '../../proxy/accounting/finance-book.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('FinanceBookListComponent', () => {
  it('paginates with companyId and skipCount and surfaces load errors', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [], totalCount: 28 }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Book load failed' } } }))),
      create: vi.fn(),
      setDefault: vi.fn(),
      delete: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: FinanceBookService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new FinanceBookListComponent());
    comp.ngOnInit();
    expect(comp.totalCount()).toBe(28);

    comp.onPageChange({ pageIndex: 1, pageSize: 20 });
    expect(service.getList).toHaveBeenLastCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      skipCount: 20,
      maxResultCount: 20,
    }));
    expect(toaster.error).toHaveBeenCalledWith('Book load failed');
  });

  it('prefers nested ABP data.detail and data.reason on create and setDefault failures', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      create: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { detail: 'Finance book name already exists' } } } }))
      ),
      setDefault: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { reason: 'Finance book is disabled' } } } }))
      ),
      delete: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: FinanceBookService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new FinanceBookListComponent());
    comp.newBook = { name: 'Tax Book', description: '', isDefault: false };
    comp.create();
    expect(toaster.error).toHaveBeenCalledWith('Finance book name already exists');

    comp.setDefault('fb-1');
    expect(toaster.error).toHaveBeenCalledWith('Finance book is disabled');
  });
});
