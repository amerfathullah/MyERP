import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { StockClosingListComponent } from './stock-closing-list.component';
import { StockClosingService } from '../../proxy/inventory/stock-closing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('StockClosingListComponent', () => {
  it('sends toDate (matching CreateStockClosingDto) when generating a closing entry', () => {
    const generateSpy = vi.fn().mockReturnValue(of({ id: 'sc-1', toDate: '2026-12-01' }));
    const getListSpy = vi.fn().mockReturnValue(of({ items: [], totalCount: 0 }));

    const injector = Injector.create({
      providers: [
        { provide: StockClosingService, useValue: { generate: generateSpy, getList: getListSpy, submit: vi.fn(), cancel: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), warn: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockClosingListComponent());
    comp.createNew();

    expect(generateSpy).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      toDate: expect.stringMatching(/^\d{4}-\d{2}-\d{2}$/),
    }));
    expect(generateSpy.mock.calls[0][0]).not.toHaveProperty('postingDate');
  });
});
