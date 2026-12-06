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
});
