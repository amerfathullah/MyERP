import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProcessDeferredAccountingDetailComponent } from './process-deferred-accounting-detail.component';
import { ProcessDeferredAccountingService } from '../../proxy/accounting/process-deferred-accounting.service';
import { CompanyService } from '../../proxy/core/company.service';
import { AccountService } from '../../proxy/accounting/account.service';

describe('ProcessDeferredAccountingDetailComponent', () => {
  it('requires confirmation before cancelling a deferred accounting process', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'pda-1', isSubmitted: true, isCancelled: false, postingDate: '2026-01-01', startDate: '2026-01-01', endDate: '2026-01-31' })),
      cancel: vi.fn().mockReturnValue(of({ id: 'pda-1', isSubmitted: true, isCancelled: true })),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: ActivatedRoute, useValue: { paramMap: of(new Map([['id', 'pda-1']])) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ProcessDeferredAccountingService, useValue: serviceMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProcessDeferredAccountingDetailComponent());
    comp.processId = 'pda-1';
    comp.cancel();
    expect(serviceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancel();
    expect(serviceMock.cancel).toHaveBeenCalledWith('pda-1');
  });

  it('scopes deferred accounts to non-group accounts of selected company and clears stale selection on switch', () => {
    const accountMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'def-c1-leaf', accountName: 'Deferred Rev C1', companyId: 'co-1', isGroup: false },
          { id: 'def-c1-group', accountName: 'Deferred Group C1', companyId: 'co-1', isGroup: true },
          { id: 'def-c2-leaf', accountName: 'Deferred Rev C2', companyId: 'co-2', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: ActivatedRoute, useValue: { paramMap: of(new Map([['id', 'new']])) } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ProcessDeferredAccountingService, useValue: {} },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'co-1' }, { id: 'co-2' }] })) } },
        { provide: AccountService, useValue: accountMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProcessDeferredAccountingDetailComponent());
    comp.ngOnInit();

    expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.accounts.map((a: any) => a.id)).toEqual(['def-c1-leaf']);

    comp.form.patchValue({ accountId: 'def-c1-leaf' });
    comp.form.patchValue({ companyId: 'co-2' });
    expect(accountMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'co-2' }));
    expect(comp.accounts.map((a: any) => a.id)).toEqual(['def-c2-leaf']);
    expect(comp.form.get('accountId')?.value).toBeNull();
  });
});
