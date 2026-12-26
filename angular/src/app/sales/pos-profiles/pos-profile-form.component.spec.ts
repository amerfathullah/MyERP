import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { FormBuilder, FormArray, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { IdentityUserLookupService } from '@abp/ng.identity/proxy';
import { PosProfileFormComponent } from './pos-profile-form.component';
import { PosProfileService } from '../../proxy/sales/pos-profile.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { EmailTemplateService } from '../../proxy/core/email-template.service';
import { ModeOfPaymentService } from '../../proxy/accounting/mode-of-payment.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

/**
 * Unit tests for PosProfile form logic, validation, and email template support (ERPNext PR #59332).
 */
describe('PosProfile form logic and mapping', () => {
  const fb = new FormBuilder();

  function createPosProfileForm() {
    return fb.group({
      profileName: ['', Validators.required],
      warehouseId: ['', Validators.required],
      currencyCode: ['MYR'],
      invoiceType: ['POS Invoice'],
      validateStock: [true],
      writeOffLimit: [0],
      postChangeGlEntries: [false],
      projectId: [''],
      receiptEmailTemplateId: [''],
      paymentMethods: fb.array([]),
      users: fb.array([]),
    });
  }

  function addPaymentMethod(form: ReturnType<typeof createPosProfileForm>, data?: { modeOfPaymentId: string; accountId: string; isDefault?: boolean }) {
    const pms = form.get('paymentMethods') as FormArray;
    pms.push(fb.group({
      modeOfPaymentId: [data?.modeOfPaymentId || '', Validators.required],
      accountId: [data?.accountId || '', Validators.required],
      isDefault: [data?.isDefault || false],
    }));
  }

  function addUser(form: ReturnType<typeof createPosProfileForm>, data?: { userId: string; isDefault?: boolean }) {
    const users = form.get('users') as FormArray;
    users.push(fb.group({
      userId: [data?.userId || '', Validators.required],
      isDefault: [data?.isDefault || false],
    }));
  }

  it('should initialize with default values including receiptEmailTemplateId', () => {
    const form = createPosProfileForm();
    expect(form.get('receiptEmailTemplateId')?.value).toBe('');
    expect(form.get('currencyCode')?.value).toBe('MYR');
    expect(form.get('validateStock')?.value).toBe(true);
    expect(form.valid).toBe(false); // requires profileName & warehouseId
  });

  it('should be valid when required fields profileName and warehouseId are provided', () => {
    const form = createPosProfileForm();
    form.patchValue({
      profileName: 'Main Store POS',
      warehouseId: 'wh-123',
    });
    expect(form.valid).toBe(true);
  });

  it('should patch receiptEmailTemplateId from backend DTO', () => {
    const form = createPosProfileForm();
    const dto = {
      profileName: 'Outlet Counter',
      warehouseId: 'wh-outlet',
      currencyCode: 'MYR',
      invoiceType: 'POS Invoice',
      validateStock: true,
      writeOffLimit: 5,
      postChangeGlEntries: true,
      projectId: 'proj-1',
      receiptEmailTemplateId: 'tpl-receipt-001',
    };

    form.patchValue(dto);

    expect(form.get('receiptEmailTemplateId')?.value).toBe('tpl-receipt-001');
    expect(form.get('projectId')?.value).toBe('proj-1');
    expect(form.get('writeOffLimit')?.value).toBe(5);
  });

  it('should support adding payment methods and applicable users', () => {
    const form = createPosProfileForm();
    addPaymentMethod(form, { modeOfPaymentId: 'cash', accountId: 'acc-cash', isDefault: true });
    addUser(form, { userId: 'user-cashier-1', isDefault: true });

    const pms = form.get('paymentMethods') as FormArray;
    const users = form.get('users') as FormArray;

    expect(pms.length).toBe(1);
    expect(pms.at(0).get('modeOfPaymentId')?.value).toBe('cash');
    expect(pms.at(0).get('isDefault')?.value).toBe(true);

    expect(users.length).toBe(1);
    expect(users.at(0).get('userId')?.value).toBe('user-cashier-1');
    expect(users.at(0).get('isDefault')?.value).toBe(true);
  });

  it('loads lookup pickers and auto-fills payment method account from mode of payment defaultAccountId', () => {
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: PosProfileService, useValue: { create: vi.fn(), update: vi.fn(), get: vi.fn() } },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'wh-1', name: 'Main Store' }] })) } },
        { provide: ProjectService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'proj-1', projectName: 'Retail' }] })) } },
        { provide: EmailTemplateService, useValue: { getList: vi.fn().mockReturnValue(of([{ id: 'tpl-1', name: 'POS Receipt' }])) } },
        {
          provide: ModeOfPaymentService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [
                { id: 'mop-cash', name: 'Cash', isActive: true, defaultAccountId: 'acc-cash' },
                { id: 'mop-old', name: 'Disabled', isActive: false, defaultAccountId: 'acc-old' },
              ],
            })),
          },
        },
        {
          provide: AccountService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [
                { id: 'acc-grp', accountCode: '1100', accountName: 'Cash Group', isGroup: true },
                { id: 'acc-cash', accountCode: '1110', accountName: 'Cash Drawer', isGroup: false },
              ],
            })),
          },
        },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        {
          provide: IdentityUserLookupService,
          useValue: {
            search: vi.fn().mockReturnValue(of({
              items: [{ id: 'user-1', userName: 'cashier1', email: 'cashier1@acme.my' }],
            })),
          },
        },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PosProfileFormComponent());
    comp.ngOnInit();

    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-1']);
    expect(comp.projects().map(p => p.id)).toEqual(['proj-1']);
    expect(comp.emailTemplates().map(t => t.id)).toEqual(['tpl-1']);
    expect(comp.modesOfPayment().map(m => m.id)).toEqual(['mop-cash']);
    expect(comp.accounts().map(a => a.id)).toEqual(['acc-cash']);
    expect(comp.availableUsers().map(u => u.id)).toEqual(['user-1']);

    comp.paymentMethods.at(0).patchValue({ modeOfPaymentId: 'mop-cash', accountId: '' });
    comp.onModeOfPaymentChange(0);
    expect(comp.paymentMethods.at(0).get('accountId')?.value).toBe('acc-cash');
  });

  it('sends back settings the form does not show when an existing profile is saved', () => {
    const service = {
      get: vi.fn().mockReturnValue(of({
        id: 'prof-1', profileName: 'Counter', warehouseId: 'wh-1', invoiceType: 'POS Invoice',
        defaultCustomerId: 'cust-1', priceListId: 'pl-1', incomeAccountId: 'acc-1', hideUnavailableItems: true,
        itemGroups: [{ itemGroupId: 'ig-1' }], customerGroups: [{ customerGroupId: 'cg-1' }],
      })),
      update: vi.fn().mockReturnValue(of({})),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: PosProfileService, useValue: service },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'prof-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1', currentCurrency: () => 'MYR' } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new PosProfileFormComponent());
    comp.ngOnInit();

    comp.save();

    expect(service.update).toHaveBeenCalledWith('prof-1', expect.objectContaining({
      defaultCustomerId: 'cust-1',
      priceListId: 'pl-1',
      incomeAccountId: 'acc-1',
      hideUnavailableItems: true,
      itemGroupIds: ['ig-1'],
      customerGroupIds: ['cg-1'],
    }));
  });
});
