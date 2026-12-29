import { Injector, runInInjectionContext } from '@angular/core';
import { describe, it, expect, vi } from 'vitest';
import { FormBuilder, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { CustomerFormComponent } from './customer-form.component';
import { CustomerService } from '../proxy/sales/customer.service';
import { CompanyService } from '../proxy/core/company.service';
import { PaymentReconciliationService } from '../proxy/accounting/payment-reconciliation.service';
import { HierarchyMasterDataService } from '../proxy/core/hierarchy-master-data.service';
import { MasterDataService } from '../proxy/core/master-data.service';
import { AccountService } from '../proxy/accounting/account.service';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';
import { PriceListService } from '../proxy/inventory/price-list.service';
import { StatementFrequency } from '../proxy/sales/statement-frequency.enum';
import type { CustomerDto } from '../proxy/sales/models';
import { CompanyContextService } from '../shared/services/company-context.service';

/**
 * Tests for Customer form validation and DTO mapping.
 * Covers: required fields, Malaysia-specific fields (TIN, SST, BRN), email validation.
 */
describe('Customer form logic', () => {
  const fb = new FormBuilder();

  function createCustomerForm() {
    return fb.group({
      companyId: ['', Validators.required],
      name: ['', [Validators.required, Validators.maxLength(200)]],
      customerCode: [''],
      tin: [''],
      registrationNumber: [''],
      sstRegistrationNumber: [''],
      idType: ['BRN'],
      idValue: [''],
      contactPerson: [''],
      phone: [''],
      email: ['', Validators.email],
      address: [''],
      city: [''],
      state: [''],
      postalCode: [''],
      country: ['MYS'],
      isActive: [true],
    });
  }

  describe('validation', () => {
    it('should require companyId', () => {
      const form = createCustomerForm();
      expect(form.get('companyId')?.valid).toBe(false);
    });

    it('should require name', () => {
      const form = createCustomerForm();
      expect(form.get('name')?.valid).toBe(false);
    });

    it('should reject name over 200 chars', () => {
      const form = createCustomerForm();
      form.patchValue({ name: 'A'.repeat(201) });
      expect(form.get('name')?.valid).toBe(false);
    });

    it('should accept valid name', () => {
      const form = createCustomerForm();
      form.patchValue({ name: 'ABC Trading Sdn Bhd' });
      expect(form.get('name')?.valid).toBe(true);
    });

    it('should validate email format', () => {
      const form = createCustomerForm();
      form.patchValue({ email: 'not-an-email' });
      expect(form.get('email')?.valid).toBe(false);
    });

    it('should accept valid email', () => {
      const form = createCustomerForm();
      form.patchValue({ email: 'contact@company.my' });
      expect(form.get('email')?.valid).toBe(true);
    });

    it('should accept empty email (optional)', () => {
      const form = createCustomerForm();
      expect(form.get('email')?.valid).toBe(true);
    });

    it('should be valid with required fields filled', () => {
      const form = createCustomerForm();
      form.patchValue({ companyId: 'comp-1', name: 'Test Customer' });
      expect(form.valid).toBe(true);
    });
  });

  describe('defaults', () => {
    it('should default country to MYS', () => {
      const form = createCustomerForm();
      expect(form.get('country')?.value).toBe('MYS');
    });

    it('should default idType to BRN', () => {
      const form = createCustomerForm();
      expect(form.get('idType')?.value).toBe('BRN');
    });

    it('should default isActive to true', () => {
      const form = createCustomerForm();
      expect(form.get('isActive')?.value).toBe(true);
    });
  });

  describe('Malaysia compliance fields', () => {
    it('should support TIN field', () => {
      const form = createCustomerForm();
      form.patchValue({ tin: 'C12345678910' });
      expect(form.get('tin')?.value).toBe('C12345678910');
    });

    it('should support SST registration', () => {
      const form = createCustomerForm();
      form.patchValue({ sstRegistrationNumber: 'W10-1234-56789012' });
      expect(form.get('sstRegistrationNumber')?.value).toBe('W10-1234-56789012');
    });

    it('should support business registration number', () => {
      const form = createCustomerForm();
      form.patchValue({ registrationNumber: '201901000123' });
      expect(form.get('registrationNumber')?.value).toBe('201901000123');
    });
  });

  describe('DTO mapping', () => {
    it('should produce complete DTO from form', () => {
      const form = createCustomerForm();
      form.patchValue({
        companyId: 'comp-1',
        name: 'XYZ Corp Sdn Bhd',
        tin: 'C12345678910',
        registrationNumber: '202001000456',
        sstRegistrationNumber: 'W10-1234-56789012',
        email: 'info@xyzcorp.my',
        phone: '+6012-3456789',
        country: 'MYS',
      });

      const dto = form.getRawValue();
      expect(dto.companyId).toBe('comp-1');
      expect(dto.name).toBe('XYZ Corp Sdn Bhd');
      expect(dto.tin).toBe('C12345678910');
      expect(dto.country).toBe('MYS');
      expect(dto.isActive).toBe(true);
    });

    it('should include empty optional fields as empty strings', () => {
      const form = createCustomerForm();
      form.patchValue({ companyId: 'comp-1', name: 'Test' });
      const dto = form.getRawValue();
      expect(dto.customerCode).toBe('');
      expect(dto.address).toBe('');
      expect(dto.city).toBe('');
    });
  });

  describe('Taxpayer verification and persistence', () => {
    it('should construct SearchTaxpayerDto with customerId when in edit mode', () => {
      const form = createCustomerForm();
      form.patchValue({ idType: 'BRN', idValue: '202001001234' });
      const customerId = 'cust-123';
      const isEditMode = true;

      const searchDto = {
        idType: form.get('idType')?.value,
        idValue: form.get('idValue')?.value,
        customerId: isEditMode && customerId ? customerId : undefined,
      };

      expect(searchDto.idType).toBe('BRN');
      expect(searchDto.idValue).toBe('202001001234');
      expect(searchDto.customerId).toBe('cust-123');
    });

    it('should omit customerId when in create mode', () => {
      const form = createCustomerForm();
      form.patchValue({ idType: 'BRN', idValue: '202001001234' });
      const customerId = null;
      const isEditMode = false;

      const searchDto = {
        idType: form.get('idType')?.value,
        idValue: form.get('idValue')?.value,
        customerId: isEditMode && customerId ? customerId : undefined,
      };

      expect(searchDto.customerId).toBeUndefined();
    });

    it('maps LHDN idType values to MyInvois registration/IC/passport labels', () => {
      const resolveLabel = (idType: string) => {
        switch (idType.trim().toLowerCase()) {
          case 'brn': return 'Business Registration Number';
          case 'nric':
          case 'mykad': return 'MyKad Number';
          case 'mykas': return 'MyKas Number';
          case 'army':
          case 'my tentera': return 'My Tentera Number';
          case 'passport': return 'Passport Number';
          default: return 'Registration / IC / Passport Number';
        }
      };

      expect(resolveLabel('BRN')).toBe('Business Registration Number');
      expect(resolveLabel('NRIC')).toBe('MyKad Number');
      expect(resolveLabel('MYKAS')).toBe('MyKas Number');
      expect(resolveLabel('ARMY')).toBe('My Tentera Number');
      expect(resolveLabel('PASSPORT')).toBe('Passport Number');
    });
  });

  describe('CustomerFormComponent company scoping', () => {
    it('scopes account lookup to active company, filters out group accounts, and reloads when companyId changes', () => {
      const accountMock = {
        getList: vi.fn().mockReturnValue(of({
          items: [
            { id: 'acc-leaf', accountCode: '1200', accountName: 'Debtors', isGroup: false },
            { id: 'acc-grp', accountCode: '1000', accountName: 'Assets', isGroup: true },
          ],
        })),
      };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: PaymentReconciliationService, useValue: { getOutstandingInvoices: vi.fn().mockReturnValue(of([])) } },
          {
            provide: HierarchyMasterDataService,
            useValue: {
              getCustomerGroups: vi.fn().mockReturnValue(of([])),
              getTerritories: vi.fn().mockReturnValue(of([])),
            },
          },
          { provide: MasterDataService, useValue: { getPaymentTerms: vi.fn().mockReturnValue(of([])) } },
          { provide: AccountService, useValue: accountMock },
          { provide: EInvoiceService, useValue: {} },
          { provide: CustomerService, useValue: {} },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: PriceListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new CustomerFormComponent());
      comp.ngOnInit();

      expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
      expect(comp.accounts().map((a: any) => a.id)).toEqual(['acc-leaf']);

      comp.form.patchValue({ companyId: 'comp-2' });
      expect(accountMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
    });

    it('allows TIN lookup by customer name alone when idType/idValue are empty', () => {
      const einvoiceMock = {
        searchTaxpayer: vi.fn().mockReturnValue(of({ isSuccess: true, tin: 'C9998887770', name: 'ACME SDN BHD', isPersisted: false })),
      };
      const toasterMock = { success: vi.fn(), warn: vi.fn(), error: vi.fn() };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: PaymentReconciliationService, useValue: { getOutstandingInvoices: vi.fn().mockReturnValue(of([])) } },
          { provide: HierarchyMasterDataService, useValue: { getCustomerGroups: vi.fn().mockReturnValue(of([])), getTerritories: vi.fn().mockReturnValue(of([])) } },
          { provide: MasterDataService, useValue: { getPaymentTerms: vi.fn().mockReturnValue(of([])) } },
          { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: EInvoiceService, useValue: einvoiceMock },
          { provide: CustomerService, useValue: {} },
          { provide: ToasterService, useValue: toasterMock },
          { provide: PriceListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new CustomerFormComponent());
      comp.form.patchValue({ name: 'ACME SDN BHD', idType: '', idValue: '' });
      comp.verifyTaxpayer();

      expect(einvoiceMock.searchTaxpayer).toHaveBeenCalledWith({
        idType: undefined,
        idValue: undefined,
        taxpayerName: 'ACME SDN BHD',
        customerId: undefined,
      });
      expect(comp.form.get('tin')?.value).toBe('C9998887770');
    });
  });

  describe('Scheduled statement emails', () => {
    function createComponent(customer?: Partial<CustomerDto>) {
      const service = {
        get: vi.fn().mockReturnValue(of(customer)),
        create: vi.fn().mockReturnValue(of({})),
        update: vi.fn().mockReturnValue(of({})),
      };
      const emptyList = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => customer?.id ?? null } } } },
          { provide: CompanyService, useValue: emptyList },
          { provide: PaymentReconciliationService, useValue: { getOutstandingInvoices: vi.fn().mockReturnValue(of([])) } },
          { provide: HierarchyMasterDataService, useValue: { getCustomerGroups: vi.fn().mockReturnValue(of([])), getTerritories: vi.fn().mockReturnValue(of([])) } },
          { provide: MasterDataService, useValue: { getPaymentTerms: vi.fn().mockReturnValue(of([])) } },
          { provide: AccountService, useValue: emptyList },
          { provide: EInvoiceService, useValue: {} },
          { provide: CustomerService, useValue: service },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: PriceListService, useValue: emptyList },
        ],
      });
      const comp = runInInjectionContext(injector, () => new CustomerFormComponent());
      comp.ngOnInit();
      return { comp, service };
    }

    it('is off for a new customer', () => {
      const { comp, service } = createComponent();
      comp.form.patchValue({ companyId: 'comp-1', name: 'Acme' });
      comp.save();

      expect(service.create).toHaveBeenCalledWith(
        expect.objectContaining({ statementFrequency: null, statementStartDate: null })
      );
    });

    it('asks for an email address and a start date only while it is on', () => {
      const { comp } = createComponent();
      comp.form.patchValue({ companyId: 'comp-1', name: 'Acme', statementFrequency: StatementFrequency.Monthly });

      expect(comp.form.get('statementStartDate')?.value).toMatch(/^\d{4}-\d{2}-\d{2}$/);
      expect(comp.form.get('email')?.hasError('required')).toBe(true);
      comp.form.patchValue({ email: 'buyer@acme.example' });
      expect(comp.form.valid).toBe(true);
      comp.form.patchValue({ statementStartDate: '' });
      expect(comp.form.valid).toBe(false);

      comp.form.patchValue({ email: '', statementFrequency: null });
      expect(comp.form.valid).toBe(true);
      expect(comp.form.get('statementStartDate')?.value).toBeNull();
    });

    it('keeps the saved schedule when the customer is edited', () => {
      const { comp, service } = createComponent({
        id: 'cust-1',
        companyId: 'comp-1',
        name: 'Acme',
        email: 'buyer@acme.example',
        statementFrequency: StatementFrequency.Daily,
        statementStartDate: '2026-01-31T00:00:00',
        lastStatementDate: '2026-02-01T00:00:00',
      });
      expect(comp.lastStatementDate()).toBe('2026-02-01T00:00:00');
      comp.save();

      expect(service.update).toHaveBeenCalledWith(
        'cust-1',
        expect.objectContaining({ statementFrequency: StatementFrequency.Daily, statementStartDate: '2026-01-31' })
      );
    });
  });
});
