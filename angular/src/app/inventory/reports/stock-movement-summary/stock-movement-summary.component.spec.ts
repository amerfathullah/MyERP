import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { StockMovementSummaryComponent } from './stock-movement-summary.component';
import { StockLedgerService } from '../../../proxy/inventory/stock-ledger.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('StockMovementSummaryComponent', () => {
  it('surfaces toaster error and clears loading when stock movement summary fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: StockLedgerService, useValue: { getStockMovementSummary: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Movement summary failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new StockMovementSummaryComponent());
    comp.ngOnInit();

    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Movement summary failed');
  });
});
