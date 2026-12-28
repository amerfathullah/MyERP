import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { ShareTransferListComponent } from './share-transfer-list.component';
import { ShareTransferService } from '../../proxy/accounting/share-transfer.service';
import { ShareholderService } from '../../proxy/accounting/shareholder.service';
import { ShareTypeService } from '../../proxy/accounting/share-type.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ShareTransferListComponent', () => {
  it('loads transfers with filter/status and resolves shareholder and share type labels', () => {
    const service = {
      getList: vi.fn().mockReturnValue(of({
        items: [{ id: 'st-1', transferType: 0, shareTypeId: 'type-1', toShareholderId: 'sh-1', fromNo: 1, toNo: 10, noOfShares: 10, amount: 100, status: 0 }],
        totalCount: 1,
      })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ShareTransferService, useValue: service },
        { provide: ShareholderService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'sh-1', title: 'Founder' }] })) } },
        { provide: ShareTypeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'type-1', title: 'Ordinary' }] })) } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShareTransferListComponent());
    comp.ngOnInit();

    expect(comp.shareholderName('sh-1')).toBe('Founder');
    expect(comp.shareTypeName('type-1')).toBe('Ordinary');

    comp.searchTerm = 'Issue';
    comp.statusFilter = 'Submitted';
    comp.onFilterChange();
    expect(service.getList).toHaveBeenLastCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      filter: 'Issue',
      status: 'Submitted',
      skipCount: 0,
    }));

    comp.remove({ id: 'st-1' });
    expect(service.delete).toHaveBeenCalledWith('st-1');
  });
});
