import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EInvoiceBatchSubmitComponent } from './einvoice-batch-submit.component';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';
import { SalesInvoiceService } from '../proxy/sales/sales-invoice.service';
import { PurchaseInvoiceService } from '../proxy/purchasing/purchase-invoice.service';
import { CompanyContextService } from '../shared/services/company-context.service';

describe('EInvoiceBatchSubmitComponent', () => {
  function createComponent(options?: { loadError?: boolean }) {
    const salesInvoices = [
      { id: 'si-posted', invoiceNumber: 'SI-1', status: 'Posted', eInvoiceStatus: 'NotSubmitted', isReturn: false, isDebitNote: false, customerName: 'Acme' },
      { id: 'si-valid', invoiceNumber: 'SI-2', status: 'Posted', eInvoiceStatus: 'Valid', isReturn: false, isDebitNote: false, customerName: 'Acme' },
      { id: 'si-draft', invoiceNumber: 'SI-3', status: 'Draft', eInvoiceStatus: 'NotSubmitted', isReturn: false, isDebitNote: false, customerName: 'Acme' },
      { id: 'si-cn', invoiceNumber: 'CN-1', status: 'Posted', eInvoiceStatus: 'Rejected', isReturn: true, isDebitNote: false, customerName: 'Acme' },
      { id: 'si-dn', invoiceNumber: 'DN-1', status: 'Submitted', eInvoiceStatus: 'Failed', isReturn: false, isDebitNote: true, customerName: 'Acme' },
      { id: 'si-cons', invoiceNumber: 'SI-4', status: 'Posted', eInvoiceStatus: 'NotSubmitted', isReturn: false, isDebitNote: false, consolidatedSalesInvoiceId: 'c-1' },
    ];
    const purchaseInvoices = [
      { id: 'pi-1', invoiceNumber: 'PI-1', status: 'Posted', eInvoiceStatus: 'NotSubmitted', supplierName: 'Vendor Sdn Bhd' },
      { id: 'pi-valid', invoiceNumber: 'PI-2', status: 'Posted', eInvoiceStatus: 'Valid', supplierName: 'Vendor Sdn Bhd' },
    ];

    const eiMock = {
      batchSubmit: vi.fn().mockReturnValue(of({ succeededCount: 1, failedCount: 0, skippedCount: 0, results: [] })),
    };
    const siMock = {
      getList: options?.loadError
        ? vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Server unavailable' } } })))
        : vi.fn().mockReturnValue(of({ items: salesInvoices })),
    };
    const piMock = {
      getList: vi.fn().mockReturnValue(of({ items: purchaseInvoices })),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: EInvoiceService, useValue: eiMock },
        { provide: SalesInvoiceService, useValue: siMock },
        { provide: PurchaseInvoiceService, useValue: piMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EInvoiceBatchSubmitComponent());
    return { comp, eiMock, siMock, piMock, toasterMock };
  }

  it('loads Posted and Submitted non-consolidated sales invoices and skips Draft', () => {
    const { comp, siMock } = createComponent();

    comp.loadInvoices();

    expect(siMock.getList).toHaveBeenCalledWith(expect.not.objectContaining({ status: 'Submitted' }));
    expect(comp.invoices().map(i => i.id)).toEqual(['si-posted', 'si-valid']);
  });

  it('selectAll selects only selectable invoices and skips Valid', () => {
    const { comp } = createComponent();
    comp.loadInvoices();

    comp.selectAll();

    expect(comp.selected()).toEqual(['si-posted']);
    expect(comp.allSelected()).toBe(true);
  });

  it('filters CreditNote rows and submits with SalesInvoice sourceDocumentType', () => {
    const { comp, eiMock } = createComponent();
    comp.docType = 'CreditNote';
    comp.loadInvoices();

    expect(comp.invoices().map(i => i.id)).toEqual(['si-cn']);

    comp.selectAll();
    comp.submitBatch();

    expect(eiMock.batchSubmit).toHaveBeenCalledWith({
      companyId: 'comp-1',
      sourceDocumentType: 'SalesInvoice',
      documentIds: ['si-cn'],
    });
  });

  it('loads and submits Self-Billed PurchaseInvoices via PurchaseInvoiceService', () => {
    const { comp, piMock, eiMock } = createComponent();
    comp.docType = 'PurchaseInvoice';
    comp.loadInvoices();

    expect(piMock.getList).toHaveBeenCalled();
    expect(comp.invoices().map(i => i.id)).toEqual(['pi-1', 'pi-valid']);

    comp.selectAll();
    comp.submitBatch();

    expect(comp.selected()).toEqual(['pi-1']);
    expect(eiMock.batchSubmit).toHaveBeenCalledWith({
      companyId: 'comp-1',
      sourceDocumentType: 'PurchaseInvoice',
      documentIds: ['pi-1'],
    });
  });

  it('shows toaster error when loading invoices fails', () => {
    const { comp, toasterMock } = createComponent({ loadError: true });

    comp.loadInvoices();

    expect(toasterMock.error).toHaveBeenCalledWith('Server unavailable');
    expect(comp.loadingInvoices()).toBe(false);
  });

  it('blocks inverted date ranges before calling invoice list API', () => {
    const { comp, siMock, toasterMock } = createComponent();
    comp.fromDate = '2026-08-20';
    comp.toDate = '2026-08-01';

    comp.loadInvoices();

    expect(toasterMock.error).toHaveBeenCalledWith('::MyERP:00011');
    expect(siMock.getList).not.toHaveBeenCalled();
  });

  it('surfaces nested ABP data.reason error when batch submit fails', () => {
    const { comp, eiMock, toasterMock } = createComponent();
    eiMock.batchSubmit.mockReturnValue(throwError(() => ({
      error: { error: { data: { reason: 'LHDN certificate expired' }, message: 'Batch failed' } },
    })));
    comp.loadInvoices();
    comp.selectAll();

    comp.submitBatch();

    expect(toasterMock.error).toHaveBeenCalledWith('LHDN certificate expired');
    expect(comp.submitting()).toBe(false);
  });

  it('excludes isSubmitToLhdn=false from selection, warns on all-skipped batch, and classifies skipped rows', () => {
    const { comp, eiMock, toasterMock } = createComponent();
    expect(comp.isSelectable({ eInvoiceStatus: 'NotSubmitted', isSubmitToLhdn: false })).toBe(false);
    expect(comp.isSelectable({ eInvoiceStatus: 'NotSubmitted', isSubmitToLhdn: true })).toBe(true);
    expect(comp.isSkippedResult({ success: false, status: 'NotSubmitted' })).toBe(true);
    expect(comp.isSkippedResult({ success: false, status: 'Valid' })).toBe(true);
    expect(comp.isSkippedResult({ success: false, status: 'Rejected' })).toBe(false);
    expect(comp.isSkippedResult({ success: false, status: 'Invalid' })).toBe(false);
    expect(comp.isSkippedResult({ success: false, status: 'Failed' })).toBe(false);
    expect(comp.isSkippedResult({ success: false, status: null })).toBe(false);
    expect(comp.isSkippedResult({ success: true, status: 'Valid' })).toBe(false);

    eiMock.batchSubmit.mockReturnValue(of({
      succeededCount: 0,
      failedCount: 0,
      skippedCount: 1,
      results: [{ documentId: 'si-posted', success: false, status: 'NotSubmitted', errorMessage: 'LHDN disabled' }],
    }));
    comp.loadInvoices();
    comp.selectAll();
    comp.submitBatch();

    expect(toasterMock.warn).toHaveBeenCalledWith('::LhdnSubmissionSkipped');
    expect(toasterMock.success).not.toHaveBeenCalled();
    expect(toasterMock.error).not.toHaveBeenCalled();
  });

  it('blocks Cancelled/InProgress/consolidated rows from selection and clears succeeded rows after batchSubmit', () => {
    const { comp, eiMock } = createComponent();
    expect(comp.isSelectable({ status: 'Cancelled', eInvoiceStatus: 'NotSubmitted' })).toBe(false);
    expect(comp.isSelectable({ status: 'Posted', eInvoiceStatus: 'Accepted' })).toBe(false);
    expect(comp.isSelectable({ status: 'Posted', eInvoiceStatus: 'InProgress' })).toBe(false);
    expect(comp.isSelectable({ status: 'Posted', eInvoiceStatus: 'NotSubmitted', isConsolidated: true })).toBe(false);

    eiMock.batchSubmit.mockReturnValue(of({
      succeededCount: 1,
      failedCount: 0,
      skippedCount: 0,
      results: [{ documentId: 'si-posted', success: true, status: 'Valid', lhdnUuid: 'UUID-1' }],
    }));

    comp.loadInvoices();
    comp.selectAll();
    expect(comp.selected()).toEqual(['si-posted']);

    comp.submitBatch();
    expect(comp.selected()).toEqual([]);
    expect(comp.invoices().find(i => i.id === 'si-posted')?.eInvoiceStatus).toBe('Valid');
  });

  it('filters RefundNote (04) and SelfBilledDebitNote (13) with exact LHDN codes and sourceDocumentType', () => {
    const { comp, siMock, piMock, eiMock } = createComponent();
    siMock.getList.mockReturnValue(of({
      items: [
        { id: 'si-rn', invoiceNumber: 'RN-1', status: 'Posted', eInvoiceStatus: 'NotSubmitted', isReturn: true, eInvoiceDocType: '04' },
        { id: 'si-cn', invoiceNumber: 'CN-1', status: 'Posted', eInvoiceStatus: 'NotSubmitted', isReturn: true, eInvoiceDocType: '02' },
      ],
    }));

    comp.docType = 'RefundNote';
    comp.loadInvoices();
    expect(comp.invoices().map(i => i.id)).toEqual(['si-rn']);
    expect(comp.resolveDocTypeCode(comp.invoices()[0])).toBe('04');

    piMock.getList.mockReturnValue(of({
      items: [
        { id: 'pi-sbdn', invoiceNumber: 'PDN-1', status: 'Posted', eInvoiceStatus: 'NotSubmitted', isDebitNote: true, eInvoiceDocType: '13' },
        { id: 'pi-std', invoiceNumber: 'PI-9', status: 'Posted', eInvoiceStatus: 'NotSubmitted', isDebitNote: false, eInvoiceDocType: '11' },
      ],
    }));
    comp.docType = 'SelfBilledDebitNote';
    comp.loadInvoices();
    expect(comp.invoices().map(i => i.id)).toEqual(['pi-sbdn']);
    expect(comp.resolveDocTypeCode(comp.invoices()[0])).toBe('13');

    comp.selectAll();
    comp.submitBatch();
    expect(eiMock.batchSubmit).toHaveBeenCalledWith({
      companyId: 'comp-1',
      sourceDocumentType: 'PurchaseInvoice',
      documentIds: ['pi-sbdn'],
    });
  });

  it('marks cancelled consolidated parent e-Invoice as non-selectable', () => {
    const { comp } = createComponent();
    expect(comp.isSelectable({
      id: 'cons-1',
      status: 'Submitted',
      isSubmitToLhdn: true,
      isEInvoiceOnly: true,
      eInvoiceStatus: 'Cancelled',
    })).toBe(false);
    expect(comp.isSelectable({
      id: 'si-1',
      status: 'Posted',
      isSubmitToLhdn: true,
      isEInvoiceOnly: false,
      eInvoiceStatus: 'Cancelled',
    })).toBe(true);
  });
});
