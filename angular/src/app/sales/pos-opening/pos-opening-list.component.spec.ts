import { Injector, runInInjectionContext, signal } from '@angular/core';
import { ConfigStateService } from '@abp/ng.core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PosOpeningListComponent } from './pos-opening-list.component';
import { PosOpeningService } from '../../proxy/sales/pos-opening.service';
import { PosProfileService } from '../../proxy/sales/pos-profile.service';
import { ModeOfPaymentService } from '../../proxy/accounting/mode-of-payment.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PosOpeningListComponent', () => {
  it('scopes POS profile lookup to the active company', () => {
    const profileMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'prof-1', companyId: 'comp-pos-1', profileName: 'Counter 1' },
          { id: 'prof-2', companyId: 'comp-other', profileName: 'Other' },
        ],
      })),
    };

    const injector = Injector.create({
      providers: [
        { provide: PosOpeningService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })) } },
        { provide: PosProfileService, useValue: profileMock },
        { provide: ModeOfPaymentService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn(), warn: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-pos-1') } },
        { provide: ConfigStateService, useValue: { getOne: vi.fn().mockReturnValue({ id: 'user-1' }) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PosOpeningListComponent());
    comp.ngOnInit();

    expect(profileMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-pos-1' }));
    expect(comp.profiles().map(p => p.id)).toEqual(['prof-1']);
  });
});
