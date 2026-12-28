import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { WarrantyClaimListComponent } from './warranty-claim-list.component';
import { WarrantyClaimService } from '../../proxy/maintenance/warranty-claim.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('WarrantyClaimListComponent', () => {
  function setup() {
    const toaster = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(of({
        totalCount: 1,
        items: [{
          id: 'wc-1',
          claimNumber: 'WC-001',
          customerName: 'Acme',
          itemName: 'Router',
          serialNumber: 'SN-1',
          status: 0,
          warrantyAmcStatus: 'Out of Warranty',
          linkedMaintenanceVisitCount: 0,
        }],
      })),
      startWork: vi.fn().mockReturnValue(of(void 0)),
      close: vi.fn().mockReturnValue(of(void 0)),
      reopen: vi.fn().mockReturnValue(of(void 0)),
      cancel: vi.fn().mockReturnValue(of(void 0)),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };

    const injector = Injector.create({
      providers: [
        { provide: WarrantyClaimService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new WarrantyClaimListComponent());
    comp.ngOnInit();
    return { comp, service, toaster };
  }

  it('opens resolution panel on close and executes close, reopen, and delete actions', () => {
    const { comp, service } = setup();

    expect(comp.claims.length).toBe(1);
    expect(comp.getWarrantyBadgeClass(comp.claims[0])).toBe('bg-warning text-dark');

    comp.close(comp.claims[0]);
    expect(comp.showResolutionInput()).toBe(true);
    expect(comp.closingClaimNumber).toBe('WC-001');

    comp.resolutionText = 'Replaced board';
    comp.confirmClose();
    expect(service.close).toHaveBeenCalledWith('wc-1', 'Replaced board');
    expect(comp.showResolutionInput()).toBe(false);

    comp.reopen(comp.claims[0]);
    expect(service.reopen).toHaveBeenCalledWith('wc-1');

    comp.deleteClaim(comp.claims[0]);
    expect(service.delete).toHaveBeenCalledWith('wc-1');
  });
});
