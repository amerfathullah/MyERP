import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PaymentTermsTemplateListComponent } from './payment-terms-template-list.component';
import { PaymentTermsTemplateService } from '../../proxy/accounting/payment-terms-template.service';

describe('PaymentTermsTemplateListComponent', () => {
  it('surfaces error toasts when load, create, or delete fails', () => {
    const pttMock = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load failed' } } }))),
      create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Portions must total 100%' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Template in use' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: PaymentTermsTemplateService, useValue: pttMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentTermsTemplateListComponent());
    comp.ngOnInit();
    expect(toasterMock.error).toHaveBeenCalledWith('Load failed');

    comp.form.patchValue({ name: 'Net 30' });
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('Portions must total 100%');

    comp.remove('ptt-1');
    expect(toasterMock.error).toHaveBeenCalledWith('Template in use');
  });

  it('sends creditDays (not dueDateDays) on create and calls update when editing', () => {
    const pttMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: vi.fn().mockReturnValue(of({ id: 'ptt-new' })),
      update: vi.fn().mockReturnValue(of({ id: 'ptt-1' })),
      delete: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: PaymentTermsTemplateService, useValue: pttMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PaymentTermsTemplateListComponent());
    comp.openNewForm();
    comp.form.patchValue({ name: '  Net 45  ' });
    comp.termsArray.at(0).patchValue({ creditDays: 45, invoicePortion: 100, description: 'Net 45' });
    comp.save();

    expect(pttMock.create).toHaveBeenCalledWith({
      name: 'Net 45',
      terms: [{ creditDays: 45, invoicePortion: 100, description: 'Net 45' }],
    });

    comp.edit({
      id: 'ptt-1',
      name: 'Split',
      terms: [
        { creditDays: 0, invoicePortion: 50, description: 'Advance' },
        { creditDays: 30, invoicePortion: 50, description: 'Balance' },
      ],
    });
    expect(comp.totalPortion()).toBe(100);
    comp.save();
    expect(pttMock.update).toHaveBeenCalledWith('ptt-1', {
      name: 'Split',
      terms: [
        { creditDays: 0, invoicePortion: 50, description: 'Advance' },
        { creditDays: 30, invoicePortion: 50, description: 'Balance' },
      ],
    });
  });
});
