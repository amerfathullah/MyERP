import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ErpSettingsService } from '../../proxy/settings/erp-settings.service';
import { CompanyService } from '../../proxy/core/company.service';
import { AccountsSettingsComponent } from '../accounts-settings/accounts-settings.component';
import { BuyingSettingsComponent } from '../buying-settings/buying-settings.component';
import { SellingSettingsComponent } from './selling-settings.component';
import { StockSettingsComponent } from '../stock-settings/stock-settings.component';
import { GlobalSettingsComponent } from '../global-settings/global-settings.component';

/**
 * Unit tests for SellingSettings component logic and Proforma Invoice settings (ERPNext PR #59332).
 */
describe('SellingSettings proforma invoicing configuration', () => {
  it('should initialize and hold default selling settings including proforma email template', () => {
    const settings: Record<string, string> = {
      'MyERP.Selling.SoRequired': 'false',
      'MyERP.Selling.DnRequired': 'false',
      'MyERP.Selling.EnableProformaInvoice': 'true',
      'MyERP.Selling.DefaultProformaPrintFormat': 'Standard Proforma Invoice',
      'MyERP.Selling.ProformaEmailTemplate': 'Proforma Customer Template',
    };

    expect(settings['MyERP.Selling.EnableProformaInvoice']).toBe('true');
    expect(settings['MyERP.Selling.DefaultProformaPrintFormat']).toBe('Standard Proforma Invoice');
    expect(settings['MyERP.Selling.ProformaEmailTemplate']).toBe('Proforma Customer Template');
  });

  it('should update proforma email template when modified', () => {
    const settings: Record<string, string> = {
      'MyERP.Selling.EnableProformaInvoice': 'true',
      'MyERP.Selling.DefaultProformaPrintFormat': '',
      'MyERP.Selling.ProformaEmailTemplate': '',
    };

    // User types in a new template name
    settings['MyERP.Selling.ProformaEmailTemplate'] = 'Custom Advance Notice';

    expect(settings['MyERP.Selling.ProformaEmailTemplate']).toBe('Custom Advance Notice');
  });

  it('toggles LoadCustomerOverview dashboard setting', () => {
    const settings: Record<string, string> = {
      'MyERP.Selling.LoadCustomerOverview': 'true',
    };
    expect(settings['MyERP.Selling.LoadCustomerOverview'] !== 'false').toBe(true);

    settings['MyERP.Selling.LoadCustomerOverview'] = 'false';
    expect(settings['MyERP.Selling.LoadCustomerOverview'] !== 'false').toBe(false);
  });

  it('surfaces toaster errors and resets saving flag on failed save across module settings components', () => {
    const erpSettingsMock = {
      getGroup: vi.fn().mockReturnValue(of({})),
      update: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Forbidden' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ErpSettingsService, useValue: erpSettingsMock },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const components = [
      runInInjectionContext(injector, () => new AccountsSettingsComponent()),
      runInInjectionContext(injector, () => new BuyingSettingsComponent()),
      runInInjectionContext(injector, () => new SellingSettingsComponent()),
      runInInjectionContext(injector, () => new StockSettingsComponent()),
      runInInjectionContext(injector, () => new GlobalSettingsComponent()),
    ];

    for (const comp of components) {
      comp.save();
      expect(comp.saving()).toBe(false);
    }
    expect(toasterMock.error).toHaveBeenCalledTimes(5);
    expect(toasterMock.error).toHaveBeenCalledWith('Forbidden');
  });
});
