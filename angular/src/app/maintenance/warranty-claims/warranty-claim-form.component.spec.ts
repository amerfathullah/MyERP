import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { WarrantyClaimFormComponent } from './warranty-claim-form.component';
import { WarrantyClaimService } from '../../proxy/maintenance/warranty-claim.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { SerialNoService } from '../../proxy/inventory/serial-no.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('WarrantyClaimFormComponent', () => {
  function setup(editId: string | null = null) {
    const router = { navigate: vi.fn() };
    const toaster = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const claimService = {
      get: vi.fn().mockReturnValue(of({
        id: 'wc-1',
        companyId: 'co-1',
        claimNumber: 'WC-2026-001',
        customerId: 'cust-1',
        itemId: 'item-1',
        serialNoId: 'sn-1',
        complaintDate: '2026-03-01T00:00:00Z',
        warrantyExpiryDate: '2026-06-01T00:00:00Z',
        amcExpiryDate: '2026-12-31T00:00:00Z',
        complaint: 'No power',
        serialNoOwnershipWarning: 'Serial No SN-1 belongs to another customer.',
      })),
      getSerialNoDefaults: vi.fn().mockReturnValue(of({
        serialNoId: 'sn-1',
        serialNumber: 'SN-001',
        itemId: 'item-1',
        customerId: 'cust-2',
        warrantyExpiryDate: '2026-08-15T00:00:00Z',
        amcExpiryDate: '2027-01-15T00:00:00Z',
        warrantyAmcStatus: 'Under Warranty',
        serialNoOwnershipWarning: 'Serial No SN-001 is associated with Customer Beta, not Alpha.',
      })),
      create: vi.fn().mockReturnValue(of({ id: 'wc-new' })),
      update: vi.fn().mockReturnValue(of({ id: 'wc-1' })),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => editId } } } },
        { provide: Router, useValue: router },
        { provide: WarrantyClaimService, useValue: claimService },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SalesInvoiceService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SerialNoService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'sn-1', serialNumber: 'SN-001' }] })) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1', currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new WarrantyClaimFormComponent());
    comp.ngOnInit();
    return { comp, claimService, router, toaster };
  }

  it('auto-fills warranty/AMC dates and surfaces ownership warning when serial number changes', () => {
    const { comp, claimService, router } = setup();

    comp.form.patchValue({ customerId: 'cust-1', itemId: 'item-1', serialNoId: 'sn-1', complaintDate: '2026-05-01' });
    comp.onSerialNoChange();

    expect(claimService.getSerialNoDefaults).toHaveBeenCalledWith('sn-1', 'cust-1', '2026-05-01');
    expect(comp.form.get('warrantyExpiryDate')?.value).toBe('2026-08-15');
    expect(comp.form.get('amcExpiryDate')?.value).toBe('2027-01-15');
    expect(comp.serialOwnershipWarning()).toContain('Beta');
    expect(comp.computedWarrantyStatus()).toBe('Under Warranty');

    comp.save();
    expect(claimService.create).toHaveBeenCalledTimes(1);
    expect(router.navigate).toHaveBeenCalledWith(['/maintenance/warranty-claims', 'wc-new']);
  });

  it('loads existing claim in edit mode and submits via update', () => {
    const { comp, claimService, router } = setup('wc-1');

    expect(comp.isEditMode()).toBe(true);
    expect(comp.claimNumber()).toBe('WC-2026-001');
    expect(comp.serialOwnershipWarning()).toContain('another customer');

    comp.save();
    expect(claimService.update).toHaveBeenCalledWith('wc-1', expect.objectContaining({
      customerId: 'cust-1',
      itemId: 'item-1',
      serialNoId: 'sn-1',
    }));
    expect(router.navigate).toHaveBeenCalledWith(['/maintenance/warranty-claims', 'wc-1']);
  });
});
