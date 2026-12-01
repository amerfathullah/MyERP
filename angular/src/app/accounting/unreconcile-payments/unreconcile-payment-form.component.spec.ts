import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { UnreconcilePaymentFormComponent } from './unreconcile-payment-form.component';
import { UnreconcilePaymentService } from '../../proxy/accounting/unreconcile-payment.service';
import { PaymentEntryService } from '../../proxy/accounting/payment-entry.service';
import { JournalEntryService } from '../../proxy/accounting/journal-entry.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('UnreconcilePaymentFormComponent', () => {
  it('loads submitted/posted vouchers, resets selection on type change, and creates unreconcile doc', () => {
    const createSpy = vi.fn().mockReturnValue(of({ id: 'up-1' }));
    const navigateSpy = vi.fn();

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: navigateSpy } },
        { provide: UnreconcilePaymentService, useValue: { create: createSpy } },
        {
          provide: PaymentEntryService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [
                { id: 'pe-1', paymentNumber: 'PE-001', status: 'Submitted' },
                { id: 'pe-draft', paymentNumber: 'PE-002', status: 'Draft' },
              ],
            })),
          },
        },
        {
          provide: JournalEntryService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [
                { id: 'je-1', entryNumber: 'JE-001', status: 'Posted' },
                { id: 'je-draft', entryNumber: 'JE-002', status: 'Draft' },
              ],
            })),
          },
        },
        { provide: ToasterService, useValue: { error: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new UnreconcilePaymentFormComponent());
    comp.ngOnInit();

    expect(comp.paymentEntries().map(p => p.id)).toEqual(['pe-1']);
    expect(comp.journalEntries().map(j => j.id)).toEqual(['je-1']);

    comp.form.patchValue({ voucherType: 0, voucherId: 'pe-1' });
    comp.form.patchValue({ voucherType: 1 });
    comp.onVoucherTypeChange();
    expect(comp.form.get('voucherId')?.value).toBe('');

    comp.form.patchValue({ voucherId: 'je-1' });
    comp.save();

    expect(createSpy).toHaveBeenCalledWith({
      companyId: 'comp-1',
      voucherType: 1,
      voucherId: 'je-1',
    });
    expect(navigateSpy).toHaveBeenCalledWith(['/accounting/unreconcile-payments', 'up-1']);
  });
});
