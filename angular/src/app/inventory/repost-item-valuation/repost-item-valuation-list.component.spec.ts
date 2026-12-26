import { Injector, runInInjectionContext } from '@angular/core';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { RepostItemValuationListComponent } from './repost-item-valuation-list.component';
import { RepostItemValuationService } from '../../proxy/inventory/repost-item-valuation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('RepostItemValuationListComponent', () => {
  it('requires confirmation before cancelling a repost valuation entry', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      getPendingCount: vi.fn().mockReturnValue(of(0)),
      cancel: vi.fn().mockReturnValue(of({})),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: RepostItemValuationService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new RepostItemValuationListComponent());
    comp.cancel({ id: 'riv-1' } as any);
    expect(serviceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancel({ id: 'riv-1' } as any);
    expect(serviceMock.cancel).toHaveBeenCalledWith('riv-1');
  });

  it('extracts first non-empty failure line from repost errorLog (PR #72504)', () => {
    const injector = Injector.create({
      providers: [
        { provide: RepostItemValuationService, useValue: { getList: vi.fn(), getPendingCount: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new RepostItemValuationListComponent());

    expect(comp.getFailureSummary({ errorLog: '\nAccounts Frozen Till Date in Company Acme\nstack trace...' } as any))
      .toBe('Accounts Frozen Till Date in Company Acme');
    expect(comp.getFailureSummary({ errorLog: '   ' } as any)).toBe('');
    expect(comp.getFailureSummary({} as any)).toBe('');
  });
});
