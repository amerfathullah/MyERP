import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CompanyFormComponent } from './company-form.component';
import { CompanyService } from '../proxy/core/company.service';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';
import { EInvoiceSettingsService } from '../proxy/einvoice/einvoice-settings.service';

describe('CompanyFormComponent LHDN TIN Lookup', () => {
  function createComponent(id: string | null = null) {
    const companyServiceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'comp-1', name: 'ACME Sdn Bhd', registrationNumber: '202001012345', isGroup: false, parentCompanyId: null })),
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'grp-1', name: 'ACME Holdings', currencyCode: 'MYR', isGroup: true },
          { id: 'comp-1', name: 'ACME Sdn Bhd', currencyCode: 'MYR', isGroup: false },
        ],
      })),
      create: vi.fn(),
      update: vi.fn().mockReturnValue(of({})),
      setupNewCompany: vi.fn(),
    };
    const einvoiceServiceMock = {
      searchTaxpayer: vi.fn().mockReturnValue(of({
        isSuccess: true,
        tin: 'C1234567890',
        name: 'ACME SDN BHD',
        isPersisted: false,
      })),
    };
    const einvoiceSettingsMock = {
      connect: vi.fn().mockReturnValue(of({ isSuccess: true, errorMessage: null })),
    };
    const toasterMock = { success: vi.fn(), warn: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: CompanyService, useValue: companyServiceMock },
        { provide: EInvoiceService, useValue: einvoiceServiceMock },
        { provide: EInvoiceSettingsService, useValue: einvoiceSettingsMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => id } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CompanyFormComponent());
    return { comp, companyServiceMock, einvoiceServiceMock, einvoiceSettingsMock, toasterMock };
  }

  it('calls searchTaxpayer with companyId and BRN and updates taxId form control', () => {
    const { comp, einvoiceServiceMock, toasterMock } = createComponent('comp-1');
    comp.isEditMode = true;
    comp.entityId = 'comp-1';
    comp.form.patchValue({ name: 'ACME Sdn Bhd', registrationNumber: '202001012345' });

    comp.verifyTaxpayer();

    expect(einvoiceServiceMock.searchTaxpayer).toHaveBeenCalledWith({
      idType: 'BRN',
      idValue: '202001012345',
      taxpayerName: 'ACME Sdn Bhd',
      companyId: 'comp-1',
    });
    expect(comp.form.get('taxId')?.value).toBe('C1234567890');
    expect(toasterMock.success).toHaveBeenCalled();
  });

  it('loads group companies on init and saves parentCompanyId and isGroup', () => {
    const { comp, companyServiceMock } = createComponent('comp-1');
    comp.ngOnInit();

    expect(comp.groupCompanies().map(c => c.id)).toEqual(['grp-1']);

    comp.form.patchValue({ parentCompanyId: 'grp-1', isGroup: false, enableLhdnInvoice: true, allowCreditNoteWithoutOriginalInvoice: true });
    comp.save();

    expect(companyServiceMock.update).toHaveBeenCalledWith(
      'comp-1',
      expect.objectContaining({
        parentCompanyId: 'grp-1',
        isGroup: false,
        enableLhdnInvoice: true,
        allowCreditNoteWithoutOriginalInvoice: true,
      }),
    );
  });

  it('calls EInvoiceSettingsService.connect on testTaxpayerLogin (MyInvois custom_taxpayer_login)', () => {
    const { comp, einvoiceSettingsMock, toasterMock } = createComponent('comp-1');
    comp.testTaxpayerLogin();

    expect(einvoiceSettingsMock.connect).toHaveBeenCalledTimes(1);
    expect(toasterMock.success).toHaveBeenCalledWith('::AccessTokenFetchedSuccessfully');
    expect(comp.testingLhdnLogin()).toBe(false);
  });

  it('surfaces error toasts when loading group companies or company detail fails', () => {
    const { comp, companyServiceMock, toasterMock } = createComponent('comp-1');
    companyServiceMock.getList.mockReturnValue(throwError(() => ({ error: { error: { message: 'Companies failed' } } })));
    companyServiceMock.get.mockReturnValue(throwError(() => ({ error: { error: { message: 'Company not found' } } })));

    comp.ngOnInit();

    expect(toasterMock.error).toHaveBeenCalledWith('Companies failed');
    expect(toasterMock.error).toHaveBeenCalledWith('Company not found');
  });

  it('surfaces nested ABP detail/reason on save, setupNewCompany, and LHDN login errors', () => {
    const { comp, companyServiceMock, einvoiceSettingsMock, toasterMock } = createComponent(null);
    comp.form.patchValue({ name: 'New Co', currencyCode: 'MYR' });
    companyServiceMock.create.mockReturnValue(of({ id: 'new-co-1' }));
    companyServiceMock.setupNewCompany.mockReturnValue(
      throwError(() => ({ error: { error: { data: { detail: 'Default CoA template missing' } } } })),
    );
    einvoiceSettingsMock.connect.mockReturnValue(
      throwError(() => ({ error: { error: { data: { reason: 'Client secret expired' } } } })),
    );

    comp.save();
    expect(toasterMock.warn).toHaveBeenCalledWith('Default CoA template missing');

    comp.testTaxpayerLogin();
    expect(toasterMock.error).toHaveBeenCalledWith('Client secret expired');
    expect(comp.testingLhdnLogin()).toBe(false);
  });
});
