import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { RepostAccountingLedgerComponent } from './repost-accounting-ledger.component';
import { RepostAccountingLedgerService } from '../../proxy/accounting/repost-accounting-ledger.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('RepostAccountingLedgerComponent', () => {
  it('stops loading and surfaces an error toast when loading repost entries fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Repost list failed' } } })),
      ),
      getAllowedVoucherTypes: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Voucher types failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: RepostAccountingLedgerService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new RepostAccountingLedgerComponent());
    comp.loadData();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Repost list failed');
  });

  it('surfaces nested ABP data.reason error when resolving a voucher fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const service = {
      resolveVoucher: vi.fn().mockReturnValue(
        throwError(() => ({
          error: { error: { message: 'Validation error', data: { reason: 'Voucher is in closed period' } } },
        })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: RepostAccountingLedgerService, useValue: service },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new RepostAccountingLedgerComponent());
    comp.pickType = 'SalesInvoice';
    comp.pickNumber = 'SINV-001';
    comp.addVoucher();

    expect(comp.resolving).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Voucher is in closed period');
  });
});
