import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { PaymentRequestFormComponent } from './payment-request-form.component';
import { PaymentRequestService } from '../../proxy/accounting/payment-request.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('PaymentRequestFormComponent', () => {
  function setup(opts: { id?: string | null; queryParams?: Record<string, string>; prService?: any } = {}) {
    const router = { navigate: vi.fn() };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const prService = opts.prService ?? {
      get: vi.fn().mockReturnValue(of({
        id: 'pr-1',
        companyId: 'comp-1',
        referenceDoctype: 'SalesInvoice',
        referenceId: 'si-1',
        referenceNumber: 'SI-001',
        partyType: 'Customer',
        partyId: 'cust-1',
        partyName: 'Acme Corp',
        grandTotal: 400,
        currency: 'MYR',
        emailTo: 'billing@acme.test',
      })),
      getReferenceDefaults: vi.fn().mockReturnValue(of({
        companyId: 'comp-1',
        paymentRequestType: 'Inward',
        referenceDoctype: 'SalesInvoice',
        referenceId: 'si-1',
        referenceNumber: 'SI-001',
        partyType: 'Customer',
        partyId: 'cust-1',
        partyName: 'Acme Corp',
        emailTo: 'billing@acme.test',
        currency: 'MYR',
        referenceGrandTotal: 500,
        existingRequestedAmount: 100,
        remainingRequestableAmount: 400,
        defaultBankAccountId: 'ba-1',
        suggestedSubject: 'Payment Request for SI-001',
        suggestedMessage: 'Please pay MYR 400.00',
      })),
      create: vi.fn().mockReturnValue(of({ id: 'pr-new' })),
      update: vi.fn().mockReturnValue(of({ id: 'pr-1' })),
    };

    const route = {
      snapshot: {
        paramMap: { get: (k: string) => (k === 'id' ? (opts.id ?? null) : null) },
        queryParamMap: { get: (k: string) => opts.queryParams?.[k] ?? null },
      },
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ActivatedRoute, useValue: route },
        { provide: Router, useValue: router },
        { provide: PaymentRequestService, useValue: prService },
        {
          provide: BankAccountService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [
                { id: 'ba-1', accountName: 'Maybank', isCompanyAccount: true, isDisabled: false },
                { id: 'ba-2', accountName: 'Vendor CIMB', isCompanyAccount: false, partyId: 'sup-1', isDisabled: false },
              ],
            })),
          },
        },
        {
          provide: SalesInvoiceService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [{ id: 'si-1', invoiceNumber: 'SI-001', customerName: 'Acme Corp', status: 'Posted', outstandingAmount: 500, currencyCode: 'MYR' }],
            })),
          },
        },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentRequestFormComponent());
    comp.ngOnInit();
    return { comp, prService, router, toaster };
  }

  it('prefills form from query params via getReferenceDefaults and creates Payment Request', () => {
    const { comp, prService, router, toaster } = setup({
      queryParams: { referenceDoctype: 'SalesInvoice', referenceId: 'si-1' },
    });

    expect(prService.getReferenceDefaults).toHaveBeenCalledWith('SalesInvoice', 'si-1');
    expect(comp.form.get('partyName')?.value).toBe('Acme Corp');
    expect(comp.form.get('grandTotal')?.value).toBe(400);
    expect(comp.form.get('bankAccountId')?.value).toBe('ba-1');

    comp.save();
    expect(prService.create).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      referenceDoctype: 'SalesInvoice',
      referenceId: 'si-1',
      grandTotal: 400,
      bankAccountId: 'ba-1',
    }));
    expect(toaster.success).toHaveBeenCalled();
    expect(router.navigate).toHaveBeenCalledWith(['/accounting/payment-requests', 'pr-new']);
  });

  it('enforces mutual exclusivity between Bank Account and Payment Gateway', () => {
    const { comp } = setup({
      queryParams: { referenceDoctype: 'SalesInvoice', referenceId: 'si-1' },
    });

    comp.form.patchValue({ paymentGateway: 'Stripe', paymentUrl: 'https://pay.test/1' });
    comp.onGatewayChange();
    expect(comp.form.get('bankAccountId')?.value).toBe('');

    comp.form.patchValue({ bankAccountId: 'ba-1' });
    comp.onBankAccountChange();
    expect(comp.form.get('paymentGateway')?.value).toBe('');
    expect(comp.form.get('paymentUrl')?.value).toBe('');
  });

  it('loads existing draft in edit mode and submits update payload', () => {
    const { comp, prService, router } = setup({ id: 'pr-1' });

    expect(comp.isEditMode()).toBe(true);
    expect(comp.form.get('referenceDoctype')?.disabled).toBe(true);

    comp.form.patchValue({ grandTotal: 450, subject: 'Updated' });
    comp.save();

    expect(prService.update).toHaveBeenCalledWith('pr-1', expect.objectContaining({
      grandTotal: 450,
      subject: 'Updated',
    }));
    expect(router.navigate).toHaveBeenCalledWith(['/accounting/payment-requests', 'pr-1']);
  });

  it('surfaces backend error toast when create fails', () => {
    const { comp, toaster } = setup({
      queryParams: { referenceDoctype: 'SalesInvoice', referenceId: 'si-1' },
      prService: {
        getReferenceDefaults: vi.fn().mockReturnValue(of({
          companyId: 'comp-1',
          referenceDoctype: 'SalesInvoice',
          referenceId: 'si-1',
          partyType: 'Customer',
          partyId: 'cust-1',
          remainingRequestableAmount: 400,
          currency: 'MYR',
        })),
        create: vi.fn().mockReturnValue(
          throwError(() => ({ error: { error: { data: { detail: 'Select either a Bank Account or a Payment Gateway, not both.' } } } }))
        ),
      },
    });

    comp.save();
    expect(comp.saving()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Select either a Bank Account or a Payment Gateway, not both.');
  });
});
