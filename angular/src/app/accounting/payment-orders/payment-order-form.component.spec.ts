import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import {
  PaymentOrderFormComponent,
  mapCandidateEntries,
  mapCandidateRequests,
} from './payment-order-form.component';
import { PaymentOrderService } from '../../proxy/accounting/payment-order.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PaymentOrderFormComponent', () => {
  it('maps candidate payment requests and payment entries to reference rows', () => {
    const reqs = mapCandidateRequests([
      {
        id: 'pr-1',
        referenceNumber: 'PREQ-001',
        partyId: 'sup-1',
        partyName: 'Vendor A',
        outstandingAmount: 250,
        grandTotal: 300,
      },
    ]);
    expect(reqs).toHaveLength(1);
    expect(reqs[0].amount).toBe(250);
    expect(reqs[0].referenceType).toBe('PaymentRequest');

    const entries = mapCandidateEntries([
      {
        id: 'pe-1',
        entryNumber: 'PAY-001',
        partyId: 'sup-2',
        partyName: 'Vendor B',
        paidAmount: 400,
        modeOfPayment: 'Cheque',
      },
    ]);
    expect(entries).toHaveLength(1);
    expect(entries[0].amount).toBe(400);
    expect(entries[0].modeOfPayment).toBe('Cheque');
    expect(entries[0].referenceType).toBe('PaymentEntry');
  });

  it('auto-loads reference picker options, auto-fills row on selection, and reloads on type switch', () => {
    const getReqs = vi.fn().mockReturnValue(of([
      { id: 'pr-1', referenceNumber: 'PREQ-001', partyId: 'sup-1', partyName: 'Vendor A', outstandingAmount: 250 },
    ]));
    const getEntries = vi.fn().mockReturnValue(of([
      { id: 'pe-1', entryNumber: 'PAY-001', partyId: 'sup-2', partyName: 'Vendor B', paidAmount: 400, modeOfPayment: 'Cheque' },
    ]));

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        {
          provide: PaymentOrderService,
          useValue: {
            getCandidatePaymentRequests: getReqs,
            getCandidatePaymentEntries: getEntries,
            create: vi.fn().mockReturnValue(of({ id: 'po-1' })),
          },
        },
        { provide: SupplierService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: BankAccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const component = runInInjectionContext(injector, () => new PaymentOrderFormComponent());
    component.ngOnInit();

    expect(getReqs).toHaveBeenCalledWith('comp-1');
    expect(component.availableReferences()).toHaveLength(1);

    component.references.at(0).get('referenceId')?.setValue('pr-1');
    component.onReferenceSelected(0);
    expect(component.references.at(0).get('supplierId')?.value).toBe('sup-1');
    expect(component.references.at(0).get('amount')?.value).toBe(250);

    // Switch to PaymentEntry type -> resets referenceId and reloads PaymentEntry candidates
    component.form.get('paymentOrderType')?.setValue(1);
    expect(getEntries).toHaveBeenCalledWith('comp-1');
    expect(component.references.at(0).get('referenceType')?.value).toBe('PaymentEntry');
    expect(component.references.at(0).get('referenceId')?.value).toBe('');
  });
});
