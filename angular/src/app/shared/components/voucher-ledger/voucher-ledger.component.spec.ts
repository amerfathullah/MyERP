import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { VoucherLedgerComponent } from './voucher-ledger.component';
import { GeneralLedgerService } from '../../../proxy/accounting/general-ledger.service';
import { StockLedgerService } from '../../../proxy/inventory/stock-ledger.service';

describe('VoucherLedgerComponent', () => {
  it('surfaces error toast and clears loading when GL ledger load fails', () => {
    const toaster = { error: vi.fn() };
    const glService = { getForVoucher: vi.fn(() => throwError(() => new Error('network'))) };
    const slService = { getForVoucher: vi.fn(() => throwError(() => new Error('network'))) };

    const injector = Injector.create({
      providers: [
        { provide: GeneralLedgerService, useValue: glService },
        { provide: StockLedgerService, useValue: slService },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new VoucherLedgerComponent());
    component.voucherType = 'SalesInvoice';
    component.voucherId = 'si-1';
    component.activeTab.set('gl');
    (component as any).loadGlEntries();

    expect(component.loading()).toBe(false);
    expect(component.glEntries()).toEqual([]);
    expect(toaster.error).toHaveBeenCalledWith('::FailedToLoadData');
  });
});
