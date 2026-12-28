import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { WarrantyClaimDetailComponent } from './warranty-claim-detail.component';
import { WarrantyClaimService } from '../../proxy/maintenance/warranty-claim.service';

describe('WarrantyClaimDetailComponent', () => {
  function setup() {
    const router = { navigate: vi.fn() };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(of({
        id: 'wc-1',
        claimNumber: 'WC-001',
        status: 2,
        isUnderWarranty: true,
        warrantyAmcStatus: 'Under AMC',
        serialNoId: 'sn-1',
        serialNumber: 'SN-900',
        serialNoOwnershipWarning: 'Serial No SN-900 is in Warehouse Main.',
        linkedMaintenanceVisitCount: 0,
      })),
      startWork: vi.fn().mockReturnValue(of(void 0)),
      close: vi.fn().mockReturnValue(of(void 0)),
      reopen: vi.fn().mockReturnValue(of(void 0)),
      cancel: vi.fn().mockReturnValue(of(void 0)),
      delete: vi.fn().mockReturnValue(of(void 0)),
      createMaintenanceVisit: vi.fn().mockReturnValue(of('"mv-123"')),
    };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'wc-1' } } } },
        { provide: Router, useValue: router },
        { provide: WarrantyClaimService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new WarrantyClaimDetailComponent());
    comp.ngOnInit();
    return { comp, service, router, toaster };
  }

  it('displays 4-state warranty badge and executes reopen, delete, and createMaintenanceVisit', () => {
    const { comp, service, router } = setup();

    expect(comp.getWarrantyStatusLabel(comp.claim()!)).toBe('Under AMC');
    expect(comp.getWarrantyBadgeClass(comp.claim()!)).toBe('bg-info');
    expect(comp.claim()?.serialNoOwnershipWarning).toContain('Warehouse Main');

    comp.reopenClaim();
    expect(service.reopen).toHaveBeenCalledWith('wc-1');

    comp.createMaintenanceVisit();
    expect(router.navigate).toHaveBeenCalledWith(['/maintenance/visits', 'mv-123']);

    comp.deleteClaim();
    expect(service.delete).toHaveBeenCalledWith('wc-1');
    expect(router.navigate).toHaveBeenCalledWith(['/maintenance/warranty-claims']);
  });
});
