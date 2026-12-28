import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { ShareTransferFormComponent } from './share-transfer-form.component';
import { ShareTransferService } from '../../proxy/accounting/share-transfer.service';
import { ShareholderService } from '../../proxy/accounting/shareholder.service';
import { ShareTypeService } from '../../proxy/accounting/share-type.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ShareTransferType } from '../../proxy/accounting/share-transfer-type.enum';

describe('ShareTransferFormComponent', () => {
  function setup(opts: { id?: string | null; serviceMock?: any } = {}) {
    const router = { navigate: vi.fn() };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = opts.serviceMock ?? {
      get: vi.fn().mockReturnValue(of({
        id: 'st-1',
        status: 1,
        transferType: ShareTransferType.Issue,
        date: '2026-06-01T00:00:00Z',
        toShareholderId: 'sh-1',
        toFolioNo: 'FN-001',
        shareTypeId: 'type-1',
        fromNo: 1,
        toNo: 50,
        rate: 10,
        equityOrLiabilityAccountId: 'eq-1',
        assetAccountId: 'as-1',
      })),
      create: vi.fn().mockReturnValue(of({ id: 'st-new' })),
      update: vi.fn().mockReturnValue(of({ id: 'st-1' })),
      submit: vi.fn().mockReturnValue(of({ id: 'st-1', status: 1 })),
      cancel: vi.fn().mockReturnValue(of({ id: 'st-1', status: 4 })),
      createJournalEntry: vi.fn().mockReturnValue(of({ id: 'je-99' })),
    };

    const injector = Injector.create({
      providers: [
        { provide: ShareTransferService, useValue: service },
        { provide: ShareholderService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'sh-1', title: 'Founder', folioNo: 'FN-001' }] })) } },
        { provide: ShareTypeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'type-1', title: 'Ordinary' }] })) } },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'eq-1', accountCode: '3000', accountName: 'Capital', isGroup: false }] })) } },
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: (k: string) => (k === 'id' ? (opts.id ?? null) : null) } } } },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShareTransferFormComponent());
    comp.ngOnInit();
    return { comp, service, router, toaster };
  }

  it('sends assetAccountId on Issue transfers and clears opposite shareholder on type switch', () => {
    const { comp, service, router } = setup();

    comp.form.transferType = ShareTransferType.Issue;
    comp.form.fromShareholderId = 'should-be-cleared';
    comp.form.toShareholderId = 'sh-1';
    comp.form.shareTypeId = 'type-1';
    comp.form.fromNo = 1;
    comp.form.toNo = 10;
    comp.form.rate = 5;
    comp.form.equityOrLiabilityAccountId = 'eq-1';
    comp.form.assetAccountId = 'as-1';

    comp.onTransferTypeChange();
    expect(comp.form.fromShareholderId).toBe('');

    comp.save();
    expect(service.create).toHaveBeenCalledWith(expect.objectContaining({
      transferType: ShareTransferType.Issue,
      fromShareholderId: null,
      toShareholderId: 'sh-1',
      assetAccountId: 'as-1',
    }));
    expect(router.navigate).toHaveBeenCalledWith(['/accounting/share-transfers', 'st-new']);
  });

  it('creates Journal Entry for submitted Issue/Purchase and navigates to JE detail', () => {
    const { comp, service, router, toaster } = setup({ id: 'st-1' });

    expect(comp.toFolioNo()).toBe('FN-001');
    comp.createJournalEntry();

    expect(service.createJournalEntry).toHaveBeenCalledWith('st-1');
    expect(toaster.success).toHaveBeenCalledWith('::JournalEntryCreated');
    expect(router.navigate).toHaveBeenCalledWith(['/accounting/journal-entries', 'je-99']);
  });

  it('surfaces error toast when createJournalEntry fails', () => {
    const { comp, toaster } = setup({
      id: 'st-1',
      serviceMock: {
        get: vi.fn().mockReturnValue(of({ id: 'st-1', status: 1, transferType: ShareTransferType.Issue })),
        createJournalEntry: vi.fn().mockReturnValue(
          throwError(() => ({ error: { error: { data: { detail: 'No fiscal year covers posting date' } } } }))
        ),
      },
    });

    comp.createJournalEntry();
    expect(comp.creatingJe()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('No fiscal year covers posting date');
  });
});
