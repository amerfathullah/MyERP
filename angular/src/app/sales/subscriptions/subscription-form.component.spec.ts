import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SubscriptionFormComponent } from './subscription-form.component';
import { SubscriptionService } from '../../proxy/sales/subscription.service';
import { CompanyService } from '../../proxy/core/company.service';
import { MasterDataService } from '../../proxy/core/master-data.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SubscriptionFormComponent', () => {
  function createComponent(editId?: string) {
    const subMock = {
      getPlanDimensions: vi.fn().mockReturnValue(of({ costCenterId: 'cc-sales' })),
      create: vi.fn().mockReturnValue(of({ id: 'sub-1' })),
      get: vi.fn().mockReturnValue(of({
        id: 'sub-1',
        companyId: 'comp-1',
        partyId: 'cust-1',
        partyType: 'Customer',
        partyName: 'Acme Corp',
        billingInterval: 'Monthly',
        billingIntervalCount: 2,
        startDate: '2026-01-01T00:00:00Z',
        endDate: '2026-12-31T00:00:00Z',
        trialPeriodDays: 14,
        daysUntilDue: 10,
        cancelAfterGraceDays: 7,
        isPrepaid: true,
        followCalendarMonths: true,
        cancelAtPeriodEnd: false,
        plans: [{ itemId: 'item-1', itemName: 'Pro Plan', qty: 1, rate: 99, costCenterId: 'cc-sales' }],
      })),
      update: vi.fn().mockReturnValue(of({ id: 'sub-1' })),
    };
    const masterDataMock = {
      getCostCenters: vi.fn().mockReturnValue(of([{ id: 'cc-sales', name: 'Sales Department' }])),
    };
    const companyMock = { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', name: 'Main Co' }] })) };
    const customerMock = { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cust-1', name: 'Acme Corp' }] })) };
    const supplierMock = { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'sup-1', name: 'Vendor X' }] })) };
    const itemMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [{ id: 'item-1', itemCode: 'SUB-PRO', itemName: 'Pro Plan', standardSellingPrice: 99, standardBuyingPrice: 40 }],
      })),
    };
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };

    const providers: any[] = [
      { provide: SubscriptionService, useValue: subMock },
      { provide: CompanyService, useValue: companyMock },
      { provide: MasterDataService, useValue: masterDataMock },
      { provide: CustomerService, useValue: customerMock },
      { provide: SupplierService, useValue: supplierMock },
      { provide: ItemService, useValue: itemMock },
      { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      { provide: ToasterService, useValue: toasterMock },
      { provide: Router, useValue: routerMock },
    ];
    if (editId) {
      providers.push({
        provide: ActivatedRoute,
        useValue: { snapshot: { paramMap: { get: (k: string) => (k === 'id' ? editId : null) } } },
      });
    }

    const injector = Injector.create({ providers });
    const comp = runInInjectionContext(injector, () => new SubscriptionFormComponent());
    return { comp, subMock, masterDataMock, routerMock, toasterMock };
  }

  it('loads cost centers via MasterDataService and resolves plan dimensions on item selection', () => {
    const { comp, subMock, masterDataMock } = createComponent();
    comp.ngOnInit();

    expect(masterDataMock.getCostCenters).toHaveBeenCalledWith('comp-1');
    comp.form.plans[0].itemId = 'item-1';
    comp.onPlanItemChange(0);

    expect(subMock.getPlanDimensions).toHaveBeenCalledWith('item-1', 'comp-1', 'Customer');
    expect(comp.form.plans[0].itemName).toBe('Pro Plan');
    expect(comp.form.plans[0].rate).toBe(99);
    expect(comp.form.plans[0].costCenterId).toBe('cc-sales');
    expect(comp.form.plans[0].costCenterName).toBe('Sales Department');
  });

  it('submits CreateSubscriptionDto with all billing configuration flags and plan items', () => {
    const { comp, subMock, routerMock, toasterMock } = createComponent();
    comp.ngOnInit();

    comp.form.partyId = 'cust-1';
    comp.onPartyChange();
    comp.form.billingIntervalCount = 2;
    comp.form.trialPeriodDays = 14;
    comp.form.daysUntilDue = 10;
    comp.form.cancelAfterGraceDays = 5;
    comp.form.isPrepaid = true;
    comp.form.followCalendarMonths = true;
    comp.form.endDate = '2026-12-31';
    comp.form.cancelAtPeriodEnd = true;
    comp.form.plans[0].itemId = 'item-1';
    comp.onPlanItemChange(0);

    expect(comp.isValid()).toBe(true);
    comp.save();

    expect(subMock.create).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      partyId: 'cust-1',
      partyType: 'Customer',
      partyName: 'Acme Corp',
      billingIntervalCount: 2,
      trialPeriodDays: 14,
      daysUntilDue: 10,
      cancelAfterGraceDays: 5,
      isPrepaid: true,
      followCalendarMonths: true,
      endDate: '2026-12-31',
      cancelAtPeriodEnd: true,
      plans: [{ itemId: 'item-1', itemName: 'Pro Plan', qty: 1, rate: 99 }],
    }));
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyCreated');
    expect(routerMock.navigate).toHaveBeenCalledWith(['/sales/subscriptions']);
  });

  it('loads existing subscription in edit mode and submits UpdateSubscriptionDto', () => {
    const { comp, subMock, routerMock, toasterMock } = createComponent('sub-1');
    comp.ngOnInit();

    expect(comp.isEditMode).toBe(true);
    expect(subMock.get).toHaveBeenCalledWith('sub-1');
    expect(comp.form.isPrepaid).toBe(true);
    expect(comp.form.daysUntilDue).toBe(10);

    comp.form.daysUntilDue = 15;
    comp.save();

    expect(subMock.update).toHaveBeenCalledWith('sub-1', expect.objectContaining({
      daysUntilDue: 15,
      isPrepaid: true,
      followCalendarMonths: true,
    }));
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyUpdated');
    expect(routerMock.navigate).toHaveBeenCalledWith(['/sales/subscriptions', 'sub-1']);
  });
});
