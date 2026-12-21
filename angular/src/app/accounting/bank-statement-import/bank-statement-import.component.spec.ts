import { describe, it, expect, vi, beforeEach } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { of, throwError } from 'rxjs';
import { ToasterService } from '@abp/ng.theme.shared';
import { BankStatementImportComponent } from './bank-statement-import.component';
import { BankStatementImportService } from '../../proxy/accounting/bank-statement-import.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { CompanyService } from '../../proxy/core/company.service';

describe('BankStatementImportComponent', () => {
  let importServiceMock: any;
  let toasterMock: any;

  function createComponent(): BankStatementImportComponent {
    const injector = Injector.create({
      providers: [
        { provide: BankStatementImportService, useValue: importServiceMock },
        { provide: BankAccountService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });
    return runInInjectionContext(injector, () => new BankStatementImportComponent());
  }

  beforeEach(() => {
    importServiceMock = {
      importFromCsv: vi.fn(),
      importFromMt940: vi.fn(),
    };
    toasterMock = { success: vi.fn(), error: vi.fn() };
  });

  it('surfaces nested ABP data.detail and data.reason errors on statement import failure', () => {
    importServiceMock.importFromCsv.mockReturnValueOnce(
      throwError(() => ({ error: { error: { data: { detail: 'Invalid CSV header row' }, message: 'Generic error' } } })),
    );
    importServiceMock.importFromMt940.mockReturnValueOnce(
      throwError(() => ({ error: { error: { data: { reason: 'Malformed MT940 :61: tag' }, message: 'Import failed' } } })),
    );

    const comp = createComponent();
    comp.companyId.set('comp-1');
    comp.bankAccountId.set('ba-1');
    comp.fileContent.set('date,amount');

    comp.format.set('csv');
    comp.importStatement();
    expect(toasterMock.error).toHaveBeenCalledWith('Invalid CSV header row');
    expect(comp.result()?.errors).toEqual(['Invalid CSV header row']);

    comp.format.set('mt940');
    comp.importStatement();
    expect(toasterMock.error).toHaveBeenCalledWith('Malformed MT940 :61: tag');
    expect(comp.result()?.errors).toEqual(['Malformed MT940 :61: tag']);
  });

  it('escapes HTML in imported CSV column headers and tracebacks as plain text (PR #71796)', () => {
    const comp = createComponent();

    expect(comp.formatColumnWarningHeader(2, '<img src=x onerror=alert(1)>')).toBe(
      'Column 2 (&lt;img src=x onerror=alert(1)&gt;)',
    );
    expect(comp.formatColumnWarningHeader(3, null)).toBe('Column 3 ()');
    expect(comp.escapeHtmlText('Error: <script>"bad"&\'x\'</script>')).toBe(
      'Error: &lt;script&gt;&quot;bad&quot;&amp;&#39;x&#39;&lt;/script&gt;',
    );
  });
});
