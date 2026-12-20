import { Injector, runInInjectionContext } from '@angular/core';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { GlRepostComponent } from './gl-repost.component';
import { GlRepostService } from '../../proxy/accounting/gl-repost.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('GlRepostComponent Allowance Check', () => {
  function createComponent() {
    const repostServiceMock = {
      getAllowedVoucherTypes: vi.fn().mockReturnValue(of(['SalesInvoice', 'JournalEntry'])),
      isRepostAllowed: vi.fn().mockImplementation((type: string) => of(type !== 'JournalEntry')),
      repost: vi.fn(),
      repostBatch: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), warn: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: GlRepostService, useValue: repostServiceMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new GlRepostComponent());
    return { comp, repostServiceMock, toasterMock };
  }

  it('checks isRepostAllowed for initial and changed voucher types', () => {
    const { comp, repostServiceMock } = createComponent();
    expect(repostServiceMock.isRepostAllowed).toHaveBeenCalledWith('SalesInvoice');
    expect(comp.isVoucherTypeAllowed()).toBe(true);

    comp.checkRepostAllowed('JournalEntry');
    expect(repostServiceMock.isRepostAllowed).toHaveBeenCalledWith('JournalEntry');
    expect(comp.isVoucherTypeAllowed()).toBe(false);
  });

  it('trims voucherId and deduplicates batch additions', () => {
    const { comp } = createComponent();
    comp.batchVoucherType = 'SalesInvoice';
    comp.batchVoucherId = '  inv-1  ';
    comp.addToBatch();
    expect(comp.batchVouchers()).toEqual([{ voucherType: 'SalesInvoice', voucherId: 'inv-1' }]);

    comp.batchVoucherId = 'inv-1';
    comp.addToBatch();
    expect(comp.batchVouchers().length).toBe(1);
  });

  it('surfaces toaster errors and resets processing flag when repost fails', () => {
    const { comp, repostServiceMock, toasterMock } = createComponent();
    repostServiceMock.repost.mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Locked period' } } })));
    repostServiceMock.repostBatch.mockReturnValueOnce(throwError(() => ({})));

    comp.voucherId = 'inv-1';
    comp.repostSingle();
    expect(comp.isProcessing()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Locked period');

    comp.batchVouchers.set([{ voucherType: 'SalesInvoice', voucherId: 'inv-1' }]);
    comp.repostBatch();
    expect(comp.isProcessing()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });

  it('prefers nested ABP data.detail and data.reason on GL repost failures', () => {
    const { comp, repostServiceMock, toasterMock } = createComponent();
    repostServiceMock.repost.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Generic', data: { detail: 'Fiscal year is closed' } } } }))
    );
    repostServiceMock.repostBatch.mockReturnValueOnce(
      throwError(() => ({ error: { error: { message: 'Generic', data: { reason: 'Batch exceeds max voucher limit' } } } }))
    );

    comp.voucherId = 'inv-1';
    comp.repostSingle();
    expect(toasterMock.error).toHaveBeenCalledWith('Fiscal year is closed');

    comp.batchVouchers.set([{ voucherType: 'SalesInvoice', voucherId: 'inv-1' }]);
    comp.repostBatch();
    expect(toasterMock.error).toHaveBeenCalledWith('Batch exceeds max voucher limit');
  });
});
