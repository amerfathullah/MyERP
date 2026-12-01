import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { AuthorizationRuleFormComponent } from './authorization-rule-form.component';
import { AuthorizationRuleService } from '../../proxy/core/authorization-rule.service';
import { AuthorizationBasedOn } from '../../proxy/core/authorization-based-on.enum';
import { CompanyService } from '../../proxy/core/company.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AuthorizationRuleFormComponent', () => {
  function createComponent(routeId: string | null = null) {
    const createSpy = vi.fn().mockReturnValue(of({ id: 'rule-1' }));
    const updateSpy = vi.fn().mockReturnValue(of({ id: 'rule-1' }));
    const getSpy = vi.fn().mockReturnValue(of({
      id: 'rule-1',
      companyId: 'comp-1',
      transactionType: 'SalesInvoice',
      basedOn: 'CustomerwiseDiscount',
      thresholdValue: 15,
      systemRole: 'Sales User',
      approvingRole: 'Sales Manager',
      customerId: 'cust-1',
    }));
    const navigateSpy = vi.fn();

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => routeId } } } },
        { provide: Router, useValue: { navigate: navigateSpy } },
        { provide: AuthorizationRuleService, useValue: { create: createSpy, update: updateSpy, get: getSpy } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'comp-1', name: 'Acme' }] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cust-1', customerCode: 'C-01', name: 'Beta Corp' }] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AuthorizationRuleFormComponent());
    return { comp, createSpy, updateSpy, getSpy, navigateSpy };
  }

  it('enforces ERPNext discount/purchase & role validation and creates rule', () => {
    const { comp, createSpy, navigateSpy } = createComponent(null);
    comp.ngOnInit();

    expect(comp.form.get('companyId')?.value).toBe('comp-1');

    // Purchase docs restrict basedOn to GrandTotal only
    comp.form.patchValue({ transactionType: 'PurchaseOrder', basedOn: AuthorizationBasedOn.AverageDiscount });
    comp.onTransactionTypeChange();
    expect(comp.form.get('basedOn')?.value).toBe(AuthorizationBasedOn.GrandTotal);
    expect(comp.availableBasedOnOptions().map(o => o.value)).toEqual([AuthorizationBasedOn.GrandTotal]);

    // Same systemRole & approvingRole blocked
    comp.form.patchValue({
      transactionType: 'SalesOrder',
      basedOn: AuthorizationBasedOn.GrandTotal,
      thresholdValue: 5000,
      systemRole: 'Manager',
      approvingRole: 'manager',
    });
    comp.save();
    expect(comp.validationError()).toContain('cannot be the same');
    expect(createSpy).not.toHaveBeenCalled();

    // Valid rule submits cleanly
    comp.form.patchValue({ systemRole: 'Sales User', approvingRole: 'Sales Manager' });
    comp.save();
    expect(createSpy).toHaveBeenCalledWith({
      companyId: 'comp-1',
      transactionType: 'SalesOrder',
      basedOn: AuthorizationBasedOn.GrandTotal,
      thresholdValue: 5000,
      systemRole: 'Sales User',
      approvingRole: 'Sales Manager',
      customerId: null,
    });
    expect(navigateSpy).toHaveBeenCalledWith(['/settings/authorization-rules']);
  });

  it('loads existing rule in edit mode and calls update', () => {
    const { comp, updateSpy, navigateSpy } = createComponent('rule-1');
    comp.ngOnInit();

    expect(comp.isEdit).toBe(true);
    expect(comp.isCustomerwiseDiscount).toBe(true);
    expect(comp.form.get('transactionType')?.disabled).toBe(true);
    expect(comp.form.get('basedOn')?.disabled).toBe(true);

    comp.form.patchValue({ thresholdValue: 20 });
    comp.save();

    expect(updateSpy).toHaveBeenCalledWith('rule-1', {
      thresholdValue: 20,
      systemRole: 'Sales User',
      approvingRole: 'Sales Manager',
      customerId: 'cust-1',
    });
    expect(navigateSpy).toHaveBeenCalledWith(['/settings/authorization-rules']);
  });
});
