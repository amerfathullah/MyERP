import { Injector, runInInjectionContext } from '@angular/core';
import { describe, it, expect, vi } from 'vitest';
import { FormBuilder, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { SupplierFormComponent } from './supplier-form.component';
import { SupplierService } from '../proxy/purchasing/supplier.service';
import { CompanyService } from '../proxy/core/company.service';
import { PaymentReconciliationService } from '../proxy/accounting/payment-reconciliation.service';
import { HierarchyMasterDataService } from '../proxy/core/hierarchy-master-data.service';
import { MasterDataService } from '../proxy/core/master-data.service';
import { AccountService } from '../proxy/accounting/account.service';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';
import { TaxWithholdingCategoryService } from '../proxy/tax/tax-withholding-category.service';
import { PriceListService } from '../proxy/inventory/price-list.service';
import { CompanyContextService } from '../shared/services/company-context.service';

/**
 * Tests for Supplier form validation and DTO mapping.
 * Covers: required fields, Malaysia-specific fields (TIN, SST, BRN), email validation,
 * and taxpayer verification persistence.
 */
describe('Supplier form logic', () => {
  const fb = new FormBuilder();

  function createSupplierForm() {
    return fb.group({
      companyId: ['', Validators.required],
      name: ['', [Validators.required, Validators.maxLength(200)]],
      supplierCode: [''],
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
      const form = createSupplierForm();
      expect(form.get('companyId')?.valid).toBe(false);
    });

    it('should require name', () => {
      const form = createSupplierForm();
      expect(form.get('name')?.valid).toBe(false);
    });

    it('should reject name over 200 chars', () => {
      const form = createSupplierForm();
      form.patchValue({ name: 'A'.repeat(201) });
      expect(form.get('name')?.valid).toBe(false);
    });

    it('should accept valid name', () => {
      const form = createSupplierForm();
      form.patchValue({ name: 'Supplier Enterprise Sdn Bhd' });
      expect(form.get('name')?.valid).toBe(true);
    });

    it('should validate email format', () => {
      const form = createSupplierForm();
      form.patchValue({ email: 'not-an-email' });
      expect(form.get('email')?.valid).toBe(false);
    });

    it('should accept valid email', () => {
      const form = createSupplierForm();
      form.patchValue({ email: 'sales@supplier.com.my' });
      expect(form.get('email')?.valid).toBe(true);
    });

    it('should accept empty email (optional)', () => {
      const form = createSupplierForm();
      expect(form.get('email')?.valid).toBe(true);
    });

    it('should be valid with required fields filled', () => {
      const form = createSupplierForm();
      form.patchValue({ companyId: 'comp-1', name: 'Supplier Enterprise' });
      expect(form.valid).toBe(true);
    });
  });

  describe('defaults', () => {
    it('should default country to MYS', () => {
      const form = createSupplierForm();
      expect(form.get('country')?.value).toBe('MYS');
    });

    it('should default idType to BRN', () => {
      const form = createSupplierForm();
      expect(form.get('idType')?.value).toBe('BRN');
    });

    it('should default isActive to true', () => {
      const form = createSupplierForm();
      expect(form.get('isActive')?.value).toBe(true);
    });
  });

  describe('Malaysia compliance fields', () => {
    it('should support TIN field', () => {
      const form = createSupplierForm();
      form.patchValue({ tin: 'C98765432100' });
      expect(form.get('tin')?.value).toBe('C98765432100');
    });

    it('should support SST registration', () => {
      const form = createSupplierForm();
      form.patchValue({ sstRegistrationNumber: 'B10-9876-54321098' });
      expect(form.get('sstRegistrationNumber')?.value).toBe('B10-9876-54321098');
    });

    it('should support business registration number', () => {
      const form = createSupplierForm();
      form.patchValue({ registrationNumber: '202101009999' });
      expect(form.get('registrationNumber')?.value).toBe('202101009999');
    });
  });

  describe('Taxpayer verification and persistence', () => {
    it('should construct SearchTaxpayerDto with supplierId when in edit mode', () => {
      const form = createSupplierForm();
      form.patchValue({ idType: 'BRN', idValue: '202101009999' });
      const supplierId = 'supp-456';
      const isEditMode = true;

      const searchDto = {
        idType: form.get('idType')?.value,
        idValue: form.get('idValue')?.value,
        supplierId: isEditMode && supplierId ? supplierId : undefined,
      };

      expect(searchDto.idType).toBe('BRN');
      expect(searchDto.idValue).toBe('202101009999');
      expect(searchDto.supplierId).toBe('supp-456');
    });

    it('should omit supplierId when in create mode', () => {
      const form = createSupplierForm();
      form.patchValue({ idType: 'BRN', idValue: '202101009999' });
      const supplierId = null;
      const isEditMode = false;

      const searchDto = {
        idType: form.get('idType')?.value,
        idValue: form.get('idValue')?.value,
        supplierId: isEditMode && supplierId ? supplierId : undefined,
      };

      expect(searchDto.supplierId).toBeUndefined();
    });
  });

  describe('SupplierFormComponent company scoping', () => {
    it('scopes account lookup to active company, filters out group accounts, and reloads when companyId changes', () => {
      const accountMock = {
        getList: vi.fn().mockReturnValue(of({
          items: [
            { id: 'acc-leaf', accountCode: '2100', accountName: 'Creditors', isGroup: false },
            { id: 'acc-grp', accountCode: '2000', accountName: 'Liabilities', isGroup: true },
          ],
        })),
      };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
          { provide: SupplierService, useValue: {} },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: PaymentReconciliationService, useValue: { getOutstandingInvoices: vi.fn().mockReturnValue(of([])) } },
          { provide: HierarchyMasterDataService, useValue: { getSupplierGroups: vi.fn().mockReturnValue(of([])) } },
          { provide: MasterDataService, useValue: { getPaymentTerms: vi.fn().mockReturnValue(of([])) } },
          { provide: AccountService, useValue: accountMock },
          { provide: EInvoiceService, useValue: {} },
          { provide: TaxWithholdingCategoryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
          { provide: PriceListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new SupplierFormComponent());
      comp.ngOnInit();

      expect(accountMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
      expect(comp.accounts().map((a: any) => a.id)).toEqual(['acc-leaf']);

      comp.form.patchValue({ companyId: 'comp-2' });
      expect(accountMock.getList).toHaveBeenLastCalledWith(expect.objectContaining({ companyId: 'comp-2' }));
    });

    it('allows TIN lookup by supplier name alone when idType/idValue are empty', () => {
      const einvoiceMock = {
        searchTaxpayer: vi.fn().mockReturnValue(of({ isSuccess: true, tin: 'C1112223330', name: 'VENDOR SDN BHD', isPersisted: false })),
      };
      const toasterMock = { success: vi.fn(), warn: vi.fn(), error: vi.fn() };
      const injector = Injector.create({
        providers: [
          { provide: FormBuilder, useValue: new FormBuilder() },
          { provide: Router, useValue: { navigate: vi.fn() } },
          { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
          { provide: SupplierService, useValue: {} },
          { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: PaymentReconciliationService, useValue: { getOutstandingInvoices: vi.fn().mockReturnValue(of([])) } },
          { provide: HierarchyMasterDataService, useValue: { getSupplierGroups: vi.fn().mockReturnValue(of([])) } },
          { provide: MasterDataService, useValue: { getPaymentTerms: vi.fn().mockReturnValue(of([])) } },
          { provide: AccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: EInvoiceService, useValue: einvoiceMock },
          { provide: TaxWithholdingCategoryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: ToasterService, useValue: toasterMock },
          { provide: PriceListService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
          { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        ],
      });

      const comp = runInInjectionContext(injector, () => new SupplierFormComponent());
      comp.form.patchValue({ name: 'VENDOR SDN BHD', idType: '', idValue: '' });
      comp.verifyTaxpayer();

      expect(einvoiceMock.searchTaxpayer).toHaveBeenCalledWith({
        idType: undefined,
        idValue: undefined,
        taxpayerName: 'VENDOR SDN BHD',
        supplierId: undefined,
      });
      expect(comp.form.get('tin')?.value).toBe('C1112223330');
    });
  });
});
