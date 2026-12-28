import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { LoyaltyProgramFormComponent } from './loyalty-program-form.component';
import { LoyaltyProgramService } from '../../proxy/sales/loyalty-program.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { HierarchyMasterDataService } from '../../proxy/core/hierarchy-master-data.service';

describe('LoyaltyProgramFormComponent', () => {
  const createDeps = (id: string | null) => {
    const lpMock = {
      get: vi.fn().mockReturnValue(of({
        id: 'lp-1',
        companyId: 'co-1',
        name: 'Rewards Plus',
        conversionFactor: 10,
        expiryDurationDays: 180,
        isEnabled: true,
        fromDate: '2026-01-01T00:00:00',
        toDate: '2026-12-31T00:00:00',
        autoOptIn: true,
        expenseAccountId: 'acc-1',
        costCenterId: 'cc-1',
        tiers: [
          { tierName: 'Bronze', minSpent: 0, collectionFactor: 1, redemptionFactor: 0.5 },
          { tierName: 'Gold', minSpent: 1000, collectionFactor: 2, redemptionFactor: 1 },
        ],
      })),
      create: vi.fn().mockReturnValue(of({ id: 'lp-new' })),
      update: vi.fn().mockReturnValue(of({ id: 'lp-1' })),
    };
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { success: vi.fn(), warn: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: LoyaltyProgramService, useValue: lpMock },
        { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CostCenterService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: HierarchyMasterDataService, useValue: { getCustomerGroups: vi.fn().mockReturnValue(of([])), getTerritories: vi.fn().mockReturnValue(of([])) } },
        { provide: Router, useValue: routerMock },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => id } } } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });
    return { injector, lpMock, routerMock, toasterMock };
  };

  it('loads existing program tiers and fields in edit mode and submits update', () => {
    const { injector, lpMock, routerMock, toasterMock } = createDeps('lp-1');
    const comp = runInInjectionContext(injector, () => new LoyaltyProgramFormComponent());
    comp.ngOnInit();

    expect(comp.isEditMode).toBe(true);
    expect(comp.form.get('name')?.value).toBe('Rewards Plus');
    expect(comp.form.get('fromDate')?.value).toBe('2026-01-01');
    expect(comp.form.get('autoOptIn')?.value).toBe(true);
    expect(comp.tiers.length).toBe(2);
    expect(comp.tiers.at(1).get('tierName')?.value).toBe('Gold');

    comp.save();
    expect(lpMock.update).toHaveBeenCalledWith('lp-1', expect.objectContaining({
      name: 'Rewards Plus',
      autoOptIn: true,
      tiers: expect.arrayContaining([
        expect.objectContaining({ tierName: 'Bronze', minSpent: 0 }),
        expect.objectContaining({ tierName: 'Gold', minSpent: 1000 }),
      ]),
    }));
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyUpdated');
    expect(routerMock.navigate).toHaveBeenCalledWith(['/sales/loyalty-programs', 'lp-1']);
  });

  it('starts with one default tier in create mode and calls create', () => {
    const { injector, lpMock, routerMock } = createDeps(null);
    const comp = runInInjectionContext(injector, () => new LoyaltyProgramFormComponent());
    comp.ngOnInit();

    expect(comp.isEditMode).toBe(false);
    expect(comp.tiers.length).toBe(1);
    comp.form.patchValue({ name: 'New Club' });
    comp.tiers.at(0).patchValue({ tierName: 'Base' });

    comp.save();
    expect(lpMock.create).toHaveBeenCalledWith(expect.objectContaining({ name: 'New Club', companyId: 'co-1' }));
    expect(routerMock.navigate).toHaveBeenCalledWith(['/sales/loyalty-programs', 'lp-new']);
  });

  it('blocks inverted validity dates and empty tiers before submitting', () => {
    const { injector, lpMock, toasterMock } = createDeps(null);
    const comp = runInInjectionContext(injector, () => new LoyaltyProgramFormComponent());
    comp.ngOnInit();

    comp.form.patchValue({ name: '  Club  ', fromDate: '2026-12-31', toDate: '2026-01-01' });
    comp.tiers.at(0).patchValue({ tierName: 'Base' });
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::MyERP:00011');
    expect(lpMock.create).not.toHaveBeenCalled();

    comp.form.patchValue({ fromDate: '2026-01-01', toDate: '2026-12-31' });
    comp.removeTier(0);
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::AddAtLeastOneTierHint');
    expect(lpMock.create).not.toHaveBeenCalled();
  });
});
