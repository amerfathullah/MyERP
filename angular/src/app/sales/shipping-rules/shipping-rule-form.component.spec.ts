import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { FormBuilder } from '@angular/forms';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ShippingRuleFormComponent } from './shipping-rule-form.component';
import { ShippingRuleService } from '../../proxy/sales/shipping-rule.service';
import { CompanyService } from '../../proxy/core/company.service';
import { MasterDataService } from '../../proxy/core/master-data.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ShippingRuleFormComponent', () => {
  function setup(editId?: string) {
    const ruleService = {
      create: vi.fn().mockReturnValue(of({ id: 'sr-1' })),
      update: vi.fn().mockReturnValue(of({ id: 'sr-1' })),
      get: vi.fn().mockReturnValue(of({
        id: 'sr-1',
        companyId: 'comp-1',
        label: 'Express Shipping',
        accountId: 'acc-1',
        costCenterId: 'cc-1',
        projectId: 'proj-1',
        ruleType: 'Buying',
        calculationMode: 'BasedOnNetTotal',
        shippingAmount: 0,
        isEnabled: true,
        conditions: [{ fromValue: 0, toValue: 500, shippingAmount: 20 }],
        countries: ['MY'],
      })),
    };
    const companyService = { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', name: 'Main Co' }] })) };
    const accountService = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'acc-group', accountCode: '4000', accountName: 'Group', isGroup: true, isActive: true },
          { id: 'acc-1', accountCode: '4200', accountName: 'Freight Income', isGroup: false, isActive: true },
        ],
      })),
    };
    const masterDataService = { getCostCenters: vi.fn().mockReturnValue(of([{ id: 'cc-1', name: 'Logistics' }])) };
    const projectService = { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'proj-1', projectName: 'Delivery Ops' }] })) };
    const router = { navigate: vi.fn() };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const providers: any[] = [
      FormBuilder,
      { provide: ShippingRuleService, useValue: ruleService },
      { provide: CompanyService, useValue: companyService },
      { provide: MasterDataService, useValue: masterDataService },
      { provide: AccountService, useValue: accountService },
      { provide: ProjectService, useValue: projectService },
      { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      { provide: Router, useValue: router },
      { provide: ToasterService, useValue: toaster },
    ];
    if (editId) {
      providers.push({
        provide: ActivatedRoute,
        useValue: { snapshot: { paramMap: { get: (k: string) => (k === 'id' ? editId : null) } } },
      });
    }

    const injector = Injector.create({ providers });
    const comp = runInInjectionContext(injector, () => new ShippingRuleFormComponent());
    return { comp, ruleService, router, toaster };
  }

  it('loads leaf active accounts for company and submits CreateShippingRuleDto', () => {
    const { comp, ruleService, router, toaster } = setup();
    comp.ngOnInit();

    expect(comp.accounts().length).toBe(1);
    expect(comp.accounts()[0].id).toBe('acc-1');

    comp.form.patchValue({
      label: 'Flat Freight',
      accountId: 'acc-1',
      costCenterId: 'cc-1',
      projectId: 'proj-1',
      ruleType: 0,
      calculationMode: 0,
      fixedAmount: 25,
    });
    expect(comp.form.valid).toBe(true);
    comp.save();

    expect(ruleService.create).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      label: 'Flat Freight',
      accountId: 'acc-1',
      costCenterId: 'cc-1',
      projectId: 'proj-1',
      fixedAmount: 25,
    }));
    expect(toaster.success).toHaveBeenCalledWith('::SuccessfullyCreated');
    expect(router.navigate).toHaveBeenCalledWith(['/sales/shipping-rules']);
  });

  it('loads existing rule in edit mode and submits UpdateShippingRuleDto', () => {
    const { comp, ruleService, router, toaster } = setup('sr-1');
    comp.ngOnInit();

    expect(comp.isEditMode).toBe(true);
    expect(comp.form.getRawValue().ruleType).toBe(1);
    expect(comp.form.getRawValue().calculationMode).toBe(1);
    expect(comp.conditions.length).toBe(1);
    expect(comp.countries).toEqual(['MY']);

    comp.form.patchValue({ label: 'Updated Express' });
    comp.save();

    expect(ruleService.update).toHaveBeenCalledWith('sr-1', expect.objectContaining({
      label: 'Updated Express',
      accountId: 'acc-1',
      ruleType: 1,
      calculationMode: 1,
      countries: ['MY'],
    }));
    expect(toaster.success).toHaveBeenCalledWith('::SuccessfullyUpdated');
    expect(router.navigate).toHaveBeenCalledWith(['/sales/shipping-rules', 'sr-1']);
  });
});
