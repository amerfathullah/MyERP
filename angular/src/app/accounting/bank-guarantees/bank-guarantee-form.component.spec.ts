import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { BankGuaranteeFormComponent } from './bank-guarantee-form.component';
import { BankGuaranteeService } from '../../proxy/accounting/bank-guarantee.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { PurchaseOrderService } from '../../proxy/purchasing/purchase-order.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { BankGuaranteeType } from '../../proxy/accounting/bank-guarantee-type.enum';

describe('BankGuaranteeFormComponent', () => {
  function setup(opts: { id?: string; bgService?: any } = {}) {
    const router = { navigate: vi.fn() };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const bgService = opts.bgService ?? {
      get: vi.fn().mockReturnValue(of({
        id: 'bg-1',
        companyId: 'comp-1',
        bgType: BankGuaranteeType.Receiving,
        customerId: 'cust-1',
        customerName: 'Mega Construction',
        bankGuaranteeNumber: 'BG-001',
        nameOfBeneficiary: 'My Co',
        amount: 50000,
        startDate: '2026-06-01T00:00:00Z',
        validityDays: 90,
        bank: 'Maybank',
      })),
      getVoucherDetails: vi.fn().mockReturnValue(of({
        companyId: 'comp-1',
        referenceDocType: 'SalesOrder',
        referenceDocId: 'so-1',
        referenceDocName: 'SO-001',
        amount: 50000,
        customerId: 'cust-1',
        customerName: 'Mega Construction',
        projectId: 'prj-1',
        projectName: 'Bridge Phase 1',
        suggestedBeneficiaryName: 'My Co',
      })),
      create: vi.fn().mockReturnValue(of({ id: 'bg-new' })),
      update: vi.fn().mockReturnValue(of({ id: 'bg-1' })),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { params: opts.id ? { id: opts.id } : {} } } },
        { provide: BankGuaranteeService, useValue: bgService },
        {
          provide: BankAccountService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [{ id: 'ba-1', accountName: 'Maybank BG', bankName: 'Maybank', bankAccountNo: '5140-11', iban: 'MY01', branchCode: 'B1', swiftCode: 'MBBEMYKL', isDisabled: false }],
            })),
          },
        },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cust-1', name: 'Mega Construction' }] })) } },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'sup-1', name: 'Steel Works' }] })) } },
        { provide: SalesOrderService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'so-1', orderNumber: 'SO-001', customerName: 'Mega Construction', status: 'ToDeliverAndBill' }] })) } },
        { provide: PurchaseOrderService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'po-1', orderNumber: 'PO-001', supplierName: 'Steel Works', status: 'ToReceiveAndBill' }] })) } },
        { provide: ProjectService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'prj-1', projectName: 'Bridge Phase 1' }] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new BankGuaranteeFormComponent());
    comp.ngOnInit();
    return { comp, bgService, router, toaster };
  }

  it('fetches voucher details on reference order selection and bank account details on selection', () => {
    const { comp, bgService, router } = setup();

    comp.form.patchValue({ referenceDocId: 'so-1' });
    comp.onReferenceOrderChange();

    expect(bgService.getVoucherDetails).toHaveBeenCalledWith(BankGuaranteeType.Receiving, 'so-1');
    expect(comp.form.get('customerId')?.value).toBe('cust-1');
    expect(comp.form.get('amount')?.value).toBe(50000);
    expect(comp.form.get('projectId')?.value).toBe('prj-1');
    expect(comp.hasValidParty()).toBe(true);

    comp.form.patchValue({ bankAccountId: 'ba-1', bankGuaranteeNumber: 'BG-001' });
    comp.onBankAccountChange();
    expect(comp.form.get('bank')?.value).toBe('Maybank');
    expect(comp.form.get('swiftNumber')?.value).toBe('MBBEMYKL');

    comp.save();
    expect(bgService.create).toHaveBeenCalledWith(expect.objectContaining({
      bgType: BankGuaranteeType.Receiving,
      customerId: 'cust-1',
      supplierId: null,
      referenceDocType: 'SalesOrder',
      referenceDocId: 'so-1',
      bankAccountId: 'ba-1',
    }));
    expect(router.navigate).toHaveBeenCalledWith(['/accounting/bank-guarantees', 'bg-new']);
  });

  it('clears party and reference when switching BgType and blocks save without matching party', () => {
    const { comp, bgService } = setup();

    comp.form.patchValue({ bgType: BankGuaranteeType.Providing });
    comp.onBgTypeChange();
    expect(comp.isReceiving()).toBe(false);
    expect(comp.hasValidParty()).toBe(false);

    comp.save();
    expect(bgService.create).not.toHaveBeenCalled();
  });

  it('surfaces backend error toast on save failure', () => {
    const { comp, toaster } = setup({
      bgService: {
        create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Company mismatch' } } } }))),
      },
    });

    comp.form.patchValue({
      customerId: 'cust-1',
      bankGuaranteeNumber: 'BG-999',
      nameOfBeneficiary: 'My Co',
      amount: 1000,
      bank: 'Maybank',
    });
    comp.save();

    expect(comp.isSaving).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Company mismatch');
  });
});
